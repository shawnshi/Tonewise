/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayDelegatingAudioSink.kt is part of Tonewise.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

package com.shawnshi.tonewise.playback.audio.airplay

import android.media.AudioDeviceInfo
import android.os.SystemClock
import android.util.Log
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.AuxEffectInfo
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.PlaybackParameters
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.util.Clock
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.analytics.PlayerId
import androidx.media3.exoplayer.audio.AudioCapabilities
import androidx.media3.exoplayer.audio.AudioOffloadSupport
import androidx.media3.exoplayer.audio.AudioOutputProvider
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.AudioSink.AudioSinkConfig
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Delegating Media3 [AudioSink] sitting in front of [Uac2DelegatingAudioSink] / [DefaultAudioSink].
 * When AirPlay 2 output is selected and connected, audio is processed through Tonewise's
 * 64-bit DSP + Rust Sinc resampler (to 44.1 kHz) via [processor], dithered to 16-bit stereo PCM,
 * and pushed non-blockingly into [session] with a retained processed-PCM buffer so backpressure
 * never drops frames.
 *
 * Normal track-to-track [reset] keeps [session] alive for gapless switching; only explicit
 * disconnect or playback service release closes the RTSP connection.
 */
@OptIn(UnstableApi::class)
class AirPlayDelegatingAudioSink(
    private val delegate: AudioSink,
    private val processor: ReplayGainAudioProcessor,
    private val isAirPlaySelected: () -> Boolean,
    private val session: AirPlayOutputSession,
    private val onAirPlayActiveChanged: ((Boolean) -> Unit)? = null,
    private val onAirPlayError: ((String) -> Unit)? = null,
) : AudioSink {
    @Volatile var isAirPlayActive: Boolean = false
        private set

    private var activeFormat: Format? = null
    private var outputFormat: AudioProcessor.AudioFormat = AudioProcessor.AudioFormat.NOT_SET
    private var sinkListener: AudioSink.Listener? = null
    private var framesWritten: Long = 0L
    private var ended: Boolean = false
    private var pendingProcessedBuf: ByteBuffer? = null
    private var pendingScratch: ByteArray = ByteArray(0)
    private var startMediaTimeUs: Long = C.TIME_UNSET
    private var playing: Boolean = false
    private var reportedPositionAdvancing: Boolean = false
    private var lastClockAnchorPosUs: Long = C.TIME_UNSET
    private var lastClockAnchorNano: Long = 0L
    private var lastReturnedPosUs: Long = C.TIME_UNSET
    private var lastTelemetryLogMs: Long = 0L

    override fun setListener(listener: AudioSink.Listener) {
        sinkListener = listener
        delegate.setListener(listener)
    }

    override fun setPlayerId(playerId: PlayerId?) = delegate.setPlayerId(playerId)

    override fun setClock(clock: Clock) = delegate.setClock(clock)

    override fun supportsFormat(format: Format): Boolean = delegate.supportsFormat(format)

    override fun getFormatSupport(format: Format): Int = delegate.getFormatSupport(format)

    override fun getFormatOffloadSupport(format: Format): AudioOffloadSupport =
        delegate.getFormatOffloadSupport(format)

    override fun getCurrentPositionUs(sourceEnded: Boolean): Long {
        if (!isAirPlayActive) return delegate.getCurrentPositionUs(sourceEnded)
        val result =
            computeSmoothedPositionUs(
                startMediaTimeUs = startMediaTimeUs,
                sampleRateHz = outputFormat.sampleRate,
                framesWritten = framesWritten,
                queuedFrames = session.queuedFrames,
                playing = playing,
                nowNano = SystemClock.elapsedRealtimeNanos(),
                lastAnchorPosUs = lastClockAnchorPosUs,
                lastAnchorNano = lastClockAnchorNano,
                lastReturnedPosUs = lastReturnedPosUs,
                reportedPositionAdvancing = reportedPositionAdvancing,
            ) ?: return AudioSink.CURRENT_POSITION_NOT_SET
        lastClockAnchorPosUs = result.anchorPosUs
        lastClockAnchorNano = result.anchorNano
        lastReturnedPosUs = result.positionUs
        if (result.shouldNotifyAdvancing) {
            reportedPositionAdvancing = true
            sinkListener?.onPositionAdvancing(System.currentTimeMillis())
        }
        return result.positionUs
    }

    override fun configure(audioSinkConfig: AudioSinkConfig) {
        val fmt = audioSinkConfig.format
        activeFormat = fmt
        resetClockState()
        ended = false
        pendingProcessedBuf = null
        if (isAirPlaySelected() && session.isOpen && configureProcessorForFormat(fmt)) {
            setAirPlayActive(true)
            session.setPaused(!playing)
        } else {
            setAirPlayActive(false)
            delegate.configure(audioSinkConfig)
        }
    }

    @Deprecated("Deprecated in Java")
    override fun configure(inputFormat: Format, specifiedBufferSize: Int, outputChannels: IntArray?) {
        activeFormat = inputFormat
        resetClockState()
        ended = false
        pendingProcessedBuf = null
        if (isAirPlaySelected() && session.isOpen && configureProcessorForFormat(inputFormat)) {
            setAirPlayActive(true)
            session.setPaused(!playing)
        } else {
            setAirPlayActive(false)
            @Suppress("DEPRECATION")
            delegate.configure(inputFormat, specifiedBufferSize, outputChannels)
        }
    }

    private fun configureProcessorForFormat(fmt: Format): Boolean {
        if (fmt.sampleRate <= 0 || fmt.channelCount <= 0) return false
        val inEnc =
            when (fmt.pcmEncoding) {
                C.ENCODING_PCM_16BIT,
                C.ENCODING_PCM_24BIT,
                C.ENCODING_PCM_32BIT,
                C.ENCODING_PCM_FLOAT -> fmt.pcmEncoding
                else -> return false
            }
        return runCatching {
                // Guarantee 44.1 kHz resampling for AirPlay regardless of listener ordering.
                processor.setActiveOutputRoute(
                    OutputRouteType.AIRPLAY,
                    AirPlayOutputSession.WIRE_SAMPLE_RATE_HZ,
                )
                val configured =
                    processor.configure(
                        AudioProcessor.AudioFormat(fmt.sampleRate, fmt.channelCount, inEnc)
                    )
                processor.flush()
                outputFormat = configured
                true
            }
            .getOrDefault(false)
    }

    override fun play() {
        if (isAirPlayActive) {
            playing = true
            lastClockAnchorNano = SystemClock.elapsedRealtimeNanos()
            session.setPaused(false)
        } else {
            delegate.play()
        }
    }

    override fun handleDiscontinuity() {
        if (isAirPlayActive) {
            startMediaTimeUs = C.TIME_UNSET
            lastClockAnchorPosUs = C.TIME_UNSET
            lastClockAnchorNano = 0L
            lastReturnedPosUs = C.TIME_UNSET
        } else {
            delegate.handleDiscontinuity()
        }
    }

    override fun handleBuffer(
        buffer: ByteBuffer,
        presentationTimeUs: Long,
        encodedAccessUnitCount: Int,
    ): Boolean {
        if (!isAirPlayActive) {
            return delegate.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
        }
        if (!isAirPlaySelected() || !session.isOpen) {
            return fallbackToDelegate(buffer, presentationTimeUs, encodedAccessUnitCount, null)
        }

        if (startMediaTimeUs == C.TIME_UNSET && presentationTimeUs != C.TIME_UNSET && outputFormat.sampleRate > 0) {
            val alreadyWrittenUs = (framesWritten * 1_000_000L) / outputFormat.sampleRate.toLong()
            startMediaTimeUs = presentationTimeUs - alreadyWrittenUs
        }

        logTelemetryIfDue()

        // 1. Drain any pending native or processed PCM before feeding more samples into the DSP.
        val preDrain = drainPendingToSession()
        if (preDrain is AirPlayOutputSession.WriteResult.Error) {
            return fallbackToDelegate(buffer, presentationTimeUs, encodedAccessUnitCount, preDrain.message)
        }
        if (preDrain is AirPlayOutputSession.WriteResult.Backpressure || pendingProcessedBuf != null) {
            return false
        }

        // 2. Feed incoming PCM in bounded low-latency slices (~32 ms) through Tonewise's 64-bit DSP
        // + Rust Sinc resampler so large 16k-frame decoder blocks never bloat pendingProcessedBuf.
        val inFrameBytes = inputFrameBytesFor(activeFormat)
        val maxSliceBytes =
            if (inFrameBytes > 0) MAX_INPUT_SLICE_FRAMES * inFrameBytes else Int.MAX_VALUE
        while (buffer.hasRemaining()) {
            val origLimit = buffer.limit()
            if (buffer.remaining() > maxSliceBytes) {
                buffer.limit(buffer.position() + maxSliceBytes)
            }
            try {
                processor.queueInput(buffer)
            } finally {
                buffer.limit(origLimit)
            }
            retainProcessorOutput()
            val postDrain = drainPendingToSession()
            if (postDrain is AirPlayOutputSession.WriteResult.Error) {
                return fallbackToDelegate(buffer, presentationTimeUs, encodedAccessUnitCount, postDrain.message)
            }
            if (postDrain is AirPlayOutputSession.WriteResult.Backpressure || pendingProcessedBuf != null) {
                break
            }
        }

        return !buffer.hasRemaining()
    }

    private fun retainProcessorOutput() {
        val out = processor.output
        val remaining = out.remaining()
        if (remaining <= 0) {
            pendingProcessedBuf = null
            return
        }
        // Copy out of BaseAudioProcessor's reusable internal buffer so future calls can never overwrite it.
        if (pendingScratch.size < remaining) {
            pendingScratch = ByteArray(maxOf(remaining, 16_384))
        }
        out.get(pendingScratch, 0, remaining)
        pendingProcessedBuf =
            ByteBuffer.wrap(pendingScratch, 0, remaining).order(ByteOrder.LITTLE_ENDIAN)
    }

    private fun drainPendingToSession(): AirPlayOutputSession.WriteResult {
        if (session.hasPendingBytes) {
            val res = session.drainPending()
            when (res) {
                is AirPlayOutputSession.WriteResult.Consumed -> framesWritten += res.framesWritten
                AirPlayOutputSession.WriteResult.Backpressure -> return res
                is AirPlayOutputSession.WriteResult.Error -> {
                    pendingProcessedBuf = null
                    return res
                }
            }
        }
        val buf = pendingProcessedBuf ?: return AirPlayOutputSession.WriteResult.Consumed(0)
        while (buf.hasRemaining()) {
            val res =
                session.writePcm(
                    src = buf,
                    encoding = outputFormat.encoding,
                    channels = outputFormat.channelCount,
                )
            when (res) {
                is AirPlayOutputSession.WriteResult.Consumed -> {
                    framesWritten += res.framesWritten
                    if (res.framesWritten == 0 && buf.hasRemaining()) {
                        return AirPlayOutputSession.WriteResult.Backpressure
                    }
                }
                AirPlayOutputSession.WriteResult.Backpressure -> return res
                is AirPlayOutputSession.WriteResult.Error -> {
                    pendingProcessedBuf = null
                    return res
                }
            }
        }
        pendingProcessedBuf = null
        return AirPlayOutputSession.WriteResult.Consumed(0)
    }

    private fun fallbackToDelegate(
        buffer: ByteBuffer,
        presentationTimeUs: Long,
        encodedAccessUnitCount: Int,
        errorMessage: String?,
    ): Boolean {
        pendingProcessedBuf = null
        processor.reset()
        setAirPlayActive(false)
        if (!errorMessage.isNullOrBlank()) {
            onAirPlayError?.invoke(errorMessage)
        }
        activeFormat?.let {
            @Suppress("DEPRECATION")
            delegate.configure(it, 0, null)
        }
        delegate.play()
        return delegate.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
    }

    override fun playToEndOfStream() {
        if (isAirPlayActive) {
            val pre = drainPendingToSession()
            if (pre !is AirPlayOutputSession.WriteResult.Error) {
                processor.queueEndOfStream()
                retainProcessorOutput()
                drainPendingToSession()
            }
            ended = true
        } else {
            delegate.playToEndOfStream()
        }
    }

    override fun isEnded(): Boolean {
        if (!isAirPlayActive) return delegate.isEnded
        if (ended && pendingProcessedBuf != null) {
            val res = drainPendingToSession()
            if (res is AirPlayOutputSession.WriteResult.Error) {
                pendingProcessedBuf = null
                setAirPlayActive(false)
                if (!res.message.isNullOrBlank()) {
                    onAirPlayError?.invoke(res.message)
                }
                return true
            }
        }
        return ended && pendingProcessedBuf == null && !session.hasBufferedAudio
    }

    override fun hasPendingData(): Boolean {
        if (!isAirPlayActive) return delegate.hasPendingData()
        if (ended && pendingProcessedBuf != null) {
            val res = drainPendingToSession()
            if (res is AirPlayOutputSession.WriteResult.Error) {
                pendingProcessedBuf = null
                setAirPlayActive(false)
                if (!res.message.isNullOrBlank()) {
                    onAirPlayError?.invoke(res.message)
                }
                return false
            }
        }
        return pendingProcessedBuf != null || session.hasBufferedAudio
    }

    override fun setPlaybackParameters(playbackParameters: PlaybackParameters) =
        delegate.setPlaybackParameters(playbackParameters)

    override fun getPlaybackParameters(): PlaybackParameters = delegate.playbackParameters

    override fun setSkipSilenceEnabled(skipSilenceEnabled: Boolean) =
        delegate.setSkipSilenceEnabled(skipSilenceEnabled)

    override fun getSkipSilenceEnabled(): Boolean = delegate.skipSilenceEnabled

    override fun setAudioAttributes(audioAttributes: AudioAttributes) =
        delegate.setAudioAttributes(audioAttributes)

    override fun getAudioAttributes(): AudioAttributes? = delegate.audioAttributes

    override fun getAudioCapabilities(): AudioCapabilities? = delegate.audioCapabilities

    override fun setAudioSessionId(audioSessionId: Int) = delegate.setAudioSessionId(audioSessionId)

    override fun setAuxEffectInfo(auxEffectInfo: AuxEffectInfo) =
        delegate.setAuxEffectInfo(auxEffectInfo)

    override fun setPreferredDevice(audioDeviceInfo: AudioDeviceInfo?) =
        delegate.setPreferredDevice(audioDeviceInfo)

    override fun setVirtualDeviceId(virtualDeviceId: Int) =
        delegate.setVirtualDeviceId(virtualDeviceId)

    override fun setOutputStreamOffsetUs(outputStreamOffsetUs: Long) =
        delegate.setOutputStreamOffsetUs(outputStreamOffsetUs)

    override fun getAudioTrackBufferSizeUs(): Long =
        if (isAirPlayActive) AUDIO_TRACK_BUFFER_HINT_US else delegate.audioTrackBufferSizeUs

    override fun enableTunnelingV21() = delegate.enableTunnelingV21()

    override fun disableTunneling() = delegate.disableTunneling()

    override fun setOffloadMode(offloadMode: Int) = delegate.setOffloadMode(offloadMode)

    override fun setOffloadDelayPadding(delayInFrames: Int, paddingInFrames: Int) =
        delegate.setOffloadDelayPadding(delayInFrames, paddingInFrames)

    override fun setAudioOutputProvider(audioOutputProvider: AudioOutputProvider) =
        delegate.setAudioOutputProvider(audioOutputProvider)

    override fun setVolume(volume: Float) {
        if (!isAirPlayActive) delegate.setVolume(volume)
    }

    override fun pause() {
        // Halt RTP transmission & immediately flush speaker buffer while keeping queued frames intact.
        if (isAirPlayActive) {
            val pos = getCurrentPositionUs(false)
            if (pos != AudioSink.CURRENT_POSITION_NOT_SET) {
                lastClockAnchorPosUs = pos
                lastReturnedPosUs = pos
            }
            playing = false
            session.setPaused(true)
        } else {
            delegate.pause()
        }
    }

    override fun flush() {
        resetClockState()
        ended = false
        pendingProcessedBuf = null
        if (isAirPlayActive) {
            processor.flush()
            session.flush()
            session.setPaused(!playing)
        } else {
            delegate.flush()
        }
    }

    override fun reset() {
        resetClockState()
        playing = false
        ended = false
        pendingProcessedBuf = null
        if (isAirPlayActive) {
            processor.reset()
            session.flush()
            session.setPaused(false)
            setAirPlayActive(false)
        }
        delegate.reset()
    }

    override fun release() {
        resetClockState()
        playing = false
        pendingProcessedBuf = null
        if (isAirPlayActive) {
            processor.reset()
            session.flush()
            session.setPaused(false)
            setAirPlayActive(false)
        }
        delegate.release()
    }

    private fun resetClockState() {
        framesWritten = 0L
        startMediaTimeUs = C.TIME_UNSET
        reportedPositionAdvancing = false
        lastClockAnchorPosUs = C.TIME_UNSET
        lastClockAnchorNano = 0L
        lastReturnedPosUs = C.TIME_UNSET
    }

    private fun logTelemetryIfDue() {
        val nowMs = SystemClock.elapsedRealtime()
        if (nowMs - lastTelemetryLogMs < TELEMETRY_INTERVAL_MS) return
        lastTelemetryLogMs = nowMs
        val st = session.status()
        val inRate = activeFormat?.sampleRate ?: 0
        val outRate = outputFormat.sampleRate
        val qf = session.queuedFrames
        Log.i(
            LOG_TAG,
            "stream in=${inRate}Hz out=${outRate}Hz queued=${qf}f pkts=${st?.packetsSent ?: 0} " +
                "audio=${st?.audioPacketsSent ?: 0} silence=${st?.silencePacketsSent ?: 0} " +
                "retrans=${st?.retransmitsSent ?: 0} ntp=${st?.ntpPackets ?: 0} err=${st?.lastError ?: "none"}",
        )
    }

    private fun setAirPlayActive(active: Boolean) {
        if (isAirPlayActive != active) {
            isAirPlayActive = active
            onAirPlayActiveChanged?.invoke(active)
        }
    }

    internal data class PositionComputation(
        val positionUs: Long,
        val anchorPosUs: Long,
        val anchorNano: Long,
        val shouldNotifyAdvancing: Boolean,
    )

    internal companion object {
        private const val LOG_TAG = "TonewiseAirPlay"
        private const val AUDIO_TRACK_BUFFER_HINT_US = 40_000L
        private const val MAX_INPUT_SLICE_FRAMES = 1_408
        private const val TELEMETRY_INTERVAL_MS = 5_000L
        private const val POSITION_SMOOTH_WINDOW_US = 60_000L

        internal fun inputFrameBytesFor(fmt: Format?): Int {
            if (fmt == null || fmt.channelCount <= 0) return 0
            val bps =
                when (fmt.pcmEncoding) {
                    C.ENCODING_PCM_16BIT -> 2
                    C.ENCODING_PCM_24BIT -> 3
                    C.ENCODING_PCM_32BIT, C.ENCODING_PCM_FLOAT -> 4
                    else -> 0
                }
            return bps * fmt.channelCount
        }

        internal fun computeSmoothedPositionUs(
            startMediaTimeUs: Long,
            sampleRateHz: Int,
            framesWritten: Long,
            queuedFrames: Long,
            playing: Boolean,
            nowNano: Long,
            lastAnchorPosUs: Long,
            lastAnchorNano: Long,
            lastReturnedPosUs: Long,
            reportedPositionAdvancing: Boolean,
        ): PositionComputation? {
            if (sampleRateHz <= 0 || startMediaTimeUs == C.TIME_UNSET || framesWritten <= 0L) {
                return null
            }
            val clampedQueued = queuedFrames.coerceIn(0L, framesWritten)
            val playedFrames = (framesWritten - clampedQueued).coerceAtLeast(0L)
            val hardwarePosUs = startMediaTimeUs + (playedFrames * 1_000_000L) / sampleRateHz.toLong()
            val maxPosUs = startMediaTimeUs + (framesWritten * 1_000_000L) / sampleRateHz.toLong()
            var nextAnchorPos = lastAnchorPosUs
            var nextAnchorNano = lastAnchorNano
            var smoothedPosUs = hardwarePosUs
            if (playing) {
                if (nextAnchorPos == C.TIME_UNSET || nextAnchorNano == 0L) {
                    nextAnchorPos = hardwarePosUs
                    nextAnchorNano = nowNano
                } else {
                    val elapsedUs = ((nowNano - nextAnchorNano).coerceAtLeast(0L)) / 1_000L
                    val projectedPosUs = nextAnchorPos + elapsedUs
                    val driftUs = projectedPosUs - hardwarePosUs
                    smoothedPosUs =
                        when {
                            driftUs > POSITION_SMOOTH_WINDOW_US -> hardwarePosUs + POSITION_SMOOTH_WINDOW_US
                            driftUs < -POSITION_SMOOTH_WINDOW_US -> hardwarePosUs - POSITION_SMOOTH_WINDOW_US
                            else -> projectedPosUs
                        }
                    if (kotlin.math.abs(driftUs) > POSITION_SMOOTH_WINDOW_US) {
                        nextAnchorPos = smoothedPosUs
                        nextAnchorNano = nowNano
                    }
                }
            } else {
                if (lastReturnedPosUs != C.TIME_UNSET) {
                    smoothedPosUs = lastReturnedPosUs
                }
                nextAnchorPos = smoothedPosUs
                nextAnchorNano = nowNano
            }
            val clampedPosUs = smoothedPosUs.coerceIn(startMediaTimeUs, maxPosUs)
            val monotonicPosUs =
                if (lastReturnedPosUs != C.TIME_UNSET) maxOf(lastReturnedPosUs, clampedPosUs)
                else clampedPosUs
            val notifyAdvancing = playing && !reportedPositionAdvancing && playedFrames > 0L
            return PositionComputation(
                positionUs = monotonicPosUs,
                anchorPosUs = nextAnchorPos,
                anchorNano = nextAnchorNano,
                shouldNotifyAdvancing = notifyAdvancing,
            )
        }
    }
}

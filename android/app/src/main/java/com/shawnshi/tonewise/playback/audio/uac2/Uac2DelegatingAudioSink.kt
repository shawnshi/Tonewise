/*
 * Copyright (c) 2026 Tonewise Project
 * Uac2DelegatingAudioSink.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio.uac2

import android.media.AudioDeviceInfo
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.AuxEffectInfo
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.PlaybackParameters
import androidx.media3.common.util.Clock
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.analytics.PlayerId
import androidx.media3.exoplayer.audio.AudioCapabilities
import androidx.media3.exoplayer.audio.AudioOffloadSupport
import androidx.media3.exoplayer.audio.AudioOutputProvider
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.AudioSink.AudioSinkConfig
import java.nio.ByteBuffer

/**
 * Tier-1 opt-in UAC2 delegating [AudioSink] sitting in front of [DefaultAudioSink].
 * Routes directly to user-space [Uac2UsbSession] only when enabled and a permitted UAC2 DAC accepts
 * the stream format; transparently falls back to [delegate] (Tier 2/3/4) on any failure or unplug.
 */
@OptIn(UnstableApi::class)
class Uac2DelegatingAudioSink(
    private val delegate: AudioSink,
    private val isUac2Enabled: () -> Boolean,
    private val tryOpenUac2: (sampleRateHz: Int, channels: Int, pcmEncoding: Int) -> Boolean,
    private val writeUac2: (ByteBuffer) -> Int,
    private val closeUac2: () -> Unit,
    private val onUac2StateChanged: ((Boolean) -> Unit)? = null,
) : AudioSink {
    @Volatile var isUac2Active: Boolean = false
        private set

    private var activeFormat: Format? = null
    private var lastAudioSinkConfig: AudioSinkConfig? = null
    private var isPlayingState: Boolean = false
    private var bytesWritten: Long = 0L
    private var ended: Boolean = false

    override fun setListener(listener: AudioSink.Listener) = delegate.setListener(listener)

    override fun setPlayerId(playerId: PlayerId?) = delegate.setPlayerId(playerId)

    override fun setClock(clock: Clock) = delegate.setClock(clock)

    override fun supportsFormat(format: Format): Boolean = delegate.supportsFormat(format)

    override fun getFormatSupport(format: Format): Int = delegate.getFormatSupport(format)

    override fun getFormatOffloadSupport(format: Format): AudioOffloadSupport =
        delegate.getFormatOffloadSupport(format)

    override fun getCurrentPositionUs(sourceEnded: Boolean): Long {
        if (!isUac2Active) return delegate.getCurrentPositionUs(sourceEnded)
        val fmt = activeFormat ?: return C.TIME_UNSET
        val bps = bytesPerFrame(fmt)
        if (bps <= 0 || fmt.sampleRate <= 0) return C.TIME_UNSET
        val frames = bytesWritten / bps
        return (frames * 1_000_000L) / fmt.sampleRate
    }

    override fun configure(audioSinkConfig: AudioSinkConfig) {
        val fmt = audioSinkConfig.format
        activeFormat = fmt
        lastAudioSinkConfig = audioSinkConfig
        bytesWritten = 0L
        ended = false
        val opened =
            if (isUac2Enabled() && fmt.sampleRate > 0 && fmt.channelCount > 0) {
                runCatching { tryOpenUac2(fmt.sampleRate, fmt.channelCount, fmt.pcmEncoding) }.getOrDefault(false)
            } else {
                false
            }
        if (opened) {
            isUac2Active = true
            onUac2StateChanged?.invoke(true)
        } else {
            if (isUac2Active) {
                closeUac2()
                isUac2Active = false
                onUac2StateChanged?.invoke(false)
            }
            delegate.configure(audioSinkConfig)
        }
    }

    @Deprecated("Deprecated in Java")
    override fun configure(inputFormat: Format, specifiedBufferSize: Int, outputChannels: IntArray?) {
        activeFormat = inputFormat
        lastAudioSinkConfig = null
        bytesWritten = 0L
        ended = false
        val opened =
            if (isUac2Enabled() && inputFormat.sampleRate > 0 && inputFormat.channelCount > 0) {
                runCatching { tryOpenUac2(inputFormat.sampleRate, inputFormat.channelCount, inputFormat.pcmEncoding) }
                    .getOrDefault(false)
            } else {
                false
            }
        if (opened) {
            isUac2Active = true
            onUac2StateChanged?.invoke(true)
        } else {
            if (isUac2Active) {
                closeUac2()
                isUac2Active = false
                onUac2StateChanged?.invoke(false)
            }
            @Suppress("DEPRECATION")
            delegate.configure(inputFormat, specifiedBufferSize, outputChannels)
        }
    }

    override fun play() {
        isPlayingState = true
        if (!isUac2Active) delegate.play()
    }

    override fun handleDiscontinuity() {
        if (!isUac2Active) delegate.handleDiscontinuity()
    }

    override fun handleBuffer(buffer: ByteBuffer, presentationTimeUs: Long, encodedAccessUnitCount: Int): Boolean {
        if (!isUac2Active) {
            return delegate.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
        }
        val written = runCatching { writeUac2(buffer) }.getOrDefault(-1)
        if (written < 0) {
            // Unplug or URB error: drop back to Tier 2/3/4 DefaultAudioSink transparently.
            closeUac2()
            isUac2Active = false
            onUac2StateChanged?.invoke(false)
            val savedCfg = lastAudioSinkConfig
            if (savedCfg != null) {
                delegate.configure(savedCfg)
            } else {
                activeFormat?.let {
                    @Suppress("DEPRECATION")
                    delegate.configure(it, 0, null)
                }
            }
            if (isPlayingState) {
                delegate.play()
            }
            return delegate.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
        }
        bytesWritten += written
        return !buffer.hasRemaining()
    }

    override fun playToEndOfStream() {
        if (isUac2Active) {
            ended = true
        } else {
            delegate.playToEndOfStream()
        }
    }

    override fun isEnded(): Boolean = if (isUac2Active) ended else delegate.isEnded

    override fun hasPendingData(): Boolean = if (isUac2Active) false else delegate.hasPendingData()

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
        if (isUac2Active) 20_000L else delegate.audioTrackBufferSizeUs

    override fun enableTunnelingV21() = delegate.enableTunnelingV21()

    override fun disableTunneling() = delegate.disableTunneling()

    override fun setOffloadMode(offloadMode: Int) = delegate.setOffloadMode(offloadMode)

    override fun setOffloadDelayPadding(delayInFrames: Int, paddingInFrames: Int) =
        delegate.setOffloadDelayPadding(delayInFrames, paddingInFrames)

    override fun setAudioOutputProvider(audioOutputProvider: AudioOutputProvider) =
        delegate.setAudioOutputProvider(audioOutputProvider)

    override fun setVolume(volume: Float) = delegate.setVolume(volume)

    override fun pause() {
        isPlayingState = false
        if (!isUac2Active) delegate.pause()
    }

    override fun flush() {
        bytesWritten = 0L
        ended = false
        if (!isUac2Active) delegate.flush()
    }

    override fun reset() {
        if (isUac2Active) {
            closeUac2()
            isUac2Active = false
            onUac2StateChanged?.invoke(false)
        }
        bytesWritten = 0L
        ended = false
        delegate.reset()
    }

    override fun release() {
        if (isUac2Active) {
            closeUac2()
            isUac2Active = false
            onUac2StateChanged?.invoke(false)
        }
        delegate.release()
    }

    private fun bytesPerFrame(fmt: Format): Int {
        val bps =
            when (fmt.pcmEncoding) {
                C.ENCODING_PCM_16BIT -> 2
                C.ENCODING_PCM_24BIT -> 3
                C.ENCODING_PCM_32BIT, C.ENCODING_PCM_FLOAT -> 4
                else -> 4
            }
        return bps * fmt.channelCount.coerceAtLeast(1)
    }
}

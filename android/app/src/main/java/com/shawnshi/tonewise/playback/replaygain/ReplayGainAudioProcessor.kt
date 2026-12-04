/*
 * Copyright (c) 2022 Auxio Project
 * ReplayGainAudioProcessor.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.playback.replaygain

import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.Player
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.audio.BaseAudioProcessor
import androidx.media3.common.util.UnstableApi
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicBoolean
import javax.inject.Inject
import kotlin.math.abs
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlin.math.tanh
import com.shawnshi.tonewise.music.ClassicalWorkKey
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.dsp.DspChainConfig
import com.shawnshi.tonewise.playback.dsp.DspConfigSource
import com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine
import com.shawnshi.tonewise.playback.dsp.softLimitSample
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import com.shawnshi.tonewise.playback.state.QueueChange
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import timber.log.Timber as L

/**
 * An [AudioProcessor] that handles ReplayGain values and their amplification of the audio stream.
 * Instead of leveraging the volume attribute like other implementations, this system manipulates
 * the bitstream itself to modify the volume, which allows the use of positive ReplayGain values.
 *
 * Note: This audio processor must be attached to a respective [Player] instance as a
 * [Player.Listener] to function properly.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
@OptIn(markerClass = [UnstableApi::class])
class ReplayGainAudioProcessor
@Inject
constructor(
    private val playbackManager: PlaybackStateManager,
    private val playbackSettings: PlaybackSettings,
    private val dspConfigSource: DspConfigSource? = null,
) : BaseAudioProcessor(), PlaybackStateManager.Listener, PlaybackSettings.Listener {
    private data class GainState(val volume: Float, val adjustmentDb: Float)

    private val dspEngine = TonewiseDspEngine()
    private val defaultDspConfig = DspChainConfig()
    @Volatile private var lastObservedDspConfig: DspChainConfig? = null
    @Volatile private var lastObservedNonIdentityDsp: Boolean = false
    private var workBuffer = DoubleArray(0)
    private val pendingDspReset = AtomicBoolean(false)
    @Volatile private var gainState = GainState(1f, 0f)

    @Volatile
    var isBypassed: Boolean = false
        private set

    val currentAdjustmentDb: Float
        get() = gainState.adjustmentDb

    @Volatile
    var configuredEncoding: Int = C.ENCODING_INVALID
        private set

    fun setBypassed(bypassed: Boolean) {
        if (isBypassed != bypassed) {
            isBypassed = bypassed
            pendingDspReset.set(true)
        }
    }

    fun attach() {
        playbackManager.addListener(this)
        playbackSettings.registerListener(this)
    }

    /** Remove this instance from the components required for it to function correctly. */
    fun release() {
        playbackManager.removeListener(this)
        playbackSettings.unregisterListener(this)
    }

    // --- OVERRIDES ---

    override fun onIndexMoved(index: Int) {
        L.d("Index moved, updating current song")
        applyReplayGain(playbackManager.currentSong)
    }

    override fun onQueueChanged(queue: List<Song>, index: Int, change: QueueChange) {
        if (change.type == QueueChange.Type.SONG ||
            playbackSettings.replayGainMode == ReplayGainMode.DYNAMIC) {
            applyReplayGain(playbackManager.currentSong)
        }
    }

    override fun onQueueReordered(queue: List<Song>, index: Int, isShuffled: Boolean) {
        applyReplayGain(playbackManager.currentSong)
    }

    override fun onNewPlayback(
        parent: MusicParent?,
        queue: List<Song>,
        index: Int,
        isShuffled: Boolean,
    ) {
        L.d("New playback started, updating playback information")
        applyReplayGain(playbackManager.currentSong)
    }

    override fun onReplayGainSettingsChanged() {
        // ReplayGain config changed, we need to set it up again.
        applyReplayGain(playbackManager.currentSong)
    }

    // --- REPLAYGAIN PARSING ---

    /**
     * Updates the volume adjustment based on the given [Format].
     *
     * @param song The [Format] of the currently playing track, or null if nothing is playing.
     */
    private fun applyReplayGain(song: Song?) {
        if (song == null || playbackSettings.replayGainMode == ReplayGainMode.OFF) {
            L.d("Nothing playing or ReplayGain off, disabling adjustment")
            gainState = GainState(1f, 0f)
            return
        }

        L.d("Applying ReplayGain adjustment for $song")

        val gain = song.replayGainAdjustment
        val preAmp = playbackSettings.replayGainPreAmp

        // ReplayGain is configurable, so determine what to do based off of the mode.
        val resolvedAdjustment =
            when (playbackSettings.replayGainMode) {
                // User wants no adjustment.
                ReplayGainMode.OFF -> {
                    L.d("ReplayGain is off")
                    null
                }
                // User wants track gain to be preferred. Default to album gain only if
                // there is no track gain.
                ReplayGainMode.TRACK -> {
                    L.d("Using track strategy")
                    gain.track ?: gain.album
                }
                // User wants album gain to be preferred. Default to track gain only if
                // here is no album gain.
                ReplayGainMode.ALBUM -> {
                    L.d("Using album strategy")
                    gain.album ?: gain.track
                }
                // User wants album gain to be used when in an album, track gain otherwise.
                ReplayGainMode.DYNAMIC -> {
                    L.d("Using dynamic strategy")
                    val isSingleAlbumParent =
                        playbackManager.parent is Album && song.album == playbackManager.parent
                    val hasExplicitNonMatchingParent =
                        playbackManager.parent != null && !isSingleAlbumParent
                    val useAlbum =
                        shouldUseAlbumGainDynamic(
                            queue = playbackManager.queue,
                            currentIndex = playbackManager.index,
                            currentSong = song,
                            isSingleAlbumParent = isSingleAlbumParent,
                            isShuffled = playbackManager.isShuffled,
                            hasExplicitNonMatchingParent = hasExplicitNonMatchingParent,
                        )
                    if (useAlbum) {
                        gain.album ?: gain.track
                    } else {
                        gain.track ?: gain.album
                    }
                }
            }

        val amplifiedAdjustment =
            if (resolvedAdjustment != null) {
                // Successfully resolved an adjustment, apply the corresponding pre-amp
                L.d("Applying with pre-amp")
                resolvedAdjustment + preAmp.with
            } else {
                // No adjustment found, use the corresponding user-defined pre-amp
                L.d("Applying without pre-amp")
                preAmp.without
            }

        L.d("Applying ReplayGain adjustment ${amplifiedAdjustment}db")

        // Final adjustment published atomically alongside dB adjustment.
        gainState = GainState(10f.pow(amplifiedAdjustment / 20f), amplifiedAdjustment)
    }

    // --- AUDIO PROCESSOR IMPLEMENTATION ---

    override fun onConfigure(
        inputAudioFormat: AudioProcessor.AudioFormat
    ): AudioProcessor.AudioFormat {
        return when (inputAudioFormat.encoding) {
            C.ENCODING_PCM_16BIT,
            C.ENCODING_PCM_24BIT,
            C.ENCODING_PCM_32BIT,
            C.ENCODING_PCM_FLOAT -> {
                configuredEncoding = inputAudioFormat.encoding
                dspEngine.configure(inputAudioFormat.sampleRate, inputAudioFormat.channelCount)
                inputAudioFormat
            }
            else -> throw AudioProcessor.UnhandledAudioFormatException(inputAudioFormat)
        }
    }

    override fun onFlush() {
        dspEngine.resetState()
    }

    override fun onReset() {
        dspEngine.resetState()
        workBuffer = DoubleArray(0)
    }

    override fun queueInput(inputBuffer: ByteBuffer) {
        val pos = inputBuffer.position()
        val limit = inputBuffer.limit()
        val size = limit - pos
        val prevOrder = inputBuffer.order()
        inputBuffer.order(ByteOrder.LITTLE_ENDIAN)
        val buffer = replaceOutputBuffer(size).order(ByteOrder.LITTLE_ENDIAN)

        try {
            if (pendingDspReset.getAndSet(false)) {
                dspEngine.resetState()
            }
            val dspCfg = dspConfigSource?.config?.value ?: defaultDspConfig
            if (dspCfg !== lastObservedDspConfig) {
                dspEngine.updateConfig(dspCfg)
                lastObservedNonIdentityDsp = dspCfg.hasNonIdentityProcessing()
                lastObservedDspConfig = dspCfg
            }
            val nonIdentityDsp = lastObservedNonIdentityDsp

            val gs = gainState
            val volume = gs.volume
            val adjustmentDb = gs.adjustmentDb
            if (isBypassed || (!nonIdentityDsp && volume == 1f)) {
                buffer.put(inputBuffer.slice())
            } else if (!nonIdentityDsp) {
                val scale = volume.toDouble()
                val useSoftLimiter = volume > 1f && dspCfg.limiterEnabled
                val ceiling =
                    if (useSoftLimiter) {
                        10.0.pow(dspCfg.limiterCeilingDb.coerceIn(-3.0, -0.05) / 20.0)
                    } else {
                        1.0
                    }
                when (inputAudioFormat.encoding) {
                    C.ENCODING_PCM_16BIT -> {
                        if (useSoftLimiter) {
                            for (i in pos until limit step 2) {
                                val limited = softLimit((inputBuffer.getShort(i) / 32768.0) * scale, ceiling)
                                val sample =
                                    (limited * 32768.0)
                                        .roundToInt()
                                        .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                                        .toShort()
                                buffer.putShort(sample)
                            }
                        } else {
                            for (i in pos until limit step 2) {
                                val sample =
                                    (inputBuffer.getShort(i) * scale)
                                        .toInt()
                                        .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                                        .toShort()
                                buffer.putShort(sample)
                            }
                        }
                    }
                    C.ENCODING_PCM_24BIT -> {
                        if (useSoftLimiter) {
                            for (i in pos until limit step 3) {
                                val limited = softLimit((inputBuffer.getLeInt24(i) / 8388608.0) * scale, ceiling)
                                val sample =
                                    (limited * 8388608.0)
                                        .roundToInt()
                                        .coerceIn(MIN_INT24, MAX_INT24)
                                buffer.putLeInt24(sample)
                            }
                        } else {
                            for (i in pos until limit step 3) {
                                val sample =
                                    (inputBuffer.getLeInt24(i) * scale)
                                        .toInt()
                                        .coerceIn(MIN_INT24, MAX_INT24)
                                buffer.putLeInt24(sample)
                            }
                        }
                    }
                    C.ENCODING_PCM_32BIT -> {
                        if (useSoftLimiter) {
                            for (i in pos until limit step 4) {
                                val limited = softLimit((inputBuffer.getInt(i) / 2147483648.0) * scale, ceiling)
                                val sample =
                                    (limited * 2147483648.0)
                                        .roundToLong()
                                        .coerceIn(Int.MIN_VALUE.toLong(), Int.MAX_VALUE.toLong())
                                        .toInt()
                                buffer.putInt(sample)
                            }
                        } else {
                            for (i in pos until limit step 4) {
                                val sample =
                                    (inputBuffer.getInt(i) * scale)
                                        .coerceIn(Int.MIN_VALUE.toDouble(), Int.MAX_VALUE.toDouble())
                                        .toInt()
                                buffer.putInt(sample)
                            }
                        }
                    }
                    C.ENCODING_PCM_FLOAT -> {
                        if (useSoftLimiter) {
                            for (i in pos until limit step 4) {
                                val bits = inputBuffer.getInt(i)
                                val limited = softLimit(Float.fromBits(bits).toDouble() * scale, ceiling)
                                buffer.putInt(limited.toFloat().toRawBits())
                            }
                        } else {
                            for (i in pos until limit step 4) {
                                val bits = inputBuffer.getInt(i)
                                val sample = Float.fromBits(bits)
                                val scaled = (sample * scale).toFloat()
                                buffer.putInt(scaled.toRawBits())
                            }
                        }
                    }
                    else -> buffer.put(inputBuffer.slice())
                }
            } else {
                val bytesPerSample =
                    when (inputAudioFormat.encoding) {
                        C.ENCODING_PCM_16BIT -> 2
                        C.ENCODING_PCM_24BIT -> 3
                        C.ENCODING_PCM_32BIT,
                        C.ENCODING_PCM_FLOAT -> 4
                        else -> 0
                    }
                val ch = inputAudioFormat.channelCount.coerceAtLeast(1)
                val totalSamples = if (bytesPerSample > 0) size / bytesPerSample else 0
                val frameCount = totalSamples / ch
                if (frameCount <= 0) {
                    buffer.put(inputBuffer.slice())
                } else {
                    val usedSamples = frameCount * ch
                    if (workBuffer.size < usedSamples) {
                        workBuffer = DoubleArray(usedSamples)
                    }
                    when (inputAudioFormat.encoding) {
                        C.ENCODING_PCM_16BIT -> {
                            var offset = pos
                            for (s in 0 until usedSamples) {
                                workBuffer[s] = inputBuffer.getShort(offset) / 32768.0
                                offset += 2
                            }
                        }
                        C.ENCODING_PCM_24BIT -> {
                            var offset = pos
                            for (s in 0 until usedSamples) {
                                workBuffer[s] = inputBuffer.getLeInt24(offset) / 8388608.0
                                offset += 3
                            }
                        }
                        C.ENCODING_PCM_32BIT -> {
                            var offset = pos
                            for (s in 0 until usedSamples) {
                                workBuffer[s] = inputBuffer.getInt(offset) / 2147483648.0
                                offset += 4
                            }
                        }
                        C.ENCODING_PCM_FLOAT -> {
                            var offset = pos
                            for (s in 0 until usedSamples) {
                                workBuffer[s] = Float.fromBits(inputBuffer.getInt(offset)).toDouble()
                                offset += 4
                            }
                        }
                    }

                    dspEngine.processInterleaved(
                        samples = workBuffer,
                        frameCount = frameCount,
                        replayGainDb = adjustmentDb.toDouble(),
                    )

                    encodeDoubleBufferToOutput(workBuffer, usedSamples, inputAudioFormat.encoding, buffer)
                }
            }
        } finally {
            inputBuffer.order(prevOrder)
        }

        inputBuffer.position(limit)
        buffer.flip()
    }

    override fun onQueueEndOfStream() {
        val pendingFrames = dspEngine.pendingLimiterFrames()
        if (pendingFrames <= 0 || isBypassed) return
        val ch = inputAudioFormat.channelCount.coerceAtLeast(1)
        val neededSamples = pendingFrames * ch
        if (workBuffer.size < neededSamples) {
            workBuffer = DoubleArray(neededSamples)
        }
        val drainedFrames = dspEngine.drainLimiterTail(workBuffer)
        if (drainedFrames <= 0) return
        val usedSamples = drainedFrames * ch
        val bytesPerSample =
            when (inputAudioFormat.encoding) {
                C.ENCODING_PCM_16BIT -> 2
                C.ENCODING_PCM_24BIT -> 3
                C.ENCODING_PCM_32BIT,
                C.ENCODING_PCM_FLOAT -> 4
                else -> 0
            }
        if (bytesPerSample <= 0) return
        val buffer = replaceOutputBuffer(usedSamples * bytesPerSample).order(ByteOrder.LITTLE_ENDIAN)
        encodeDoubleBufferToOutput(workBuffer, usedSamples, inputAudioFormat.encoding, buffer)
        buffer.flip()
    }

    private fun encodeDoubleBufferToOutput(
        src: DoubleArray,
        usedSamples: Int,
        encoding: Int,
        buffer: ByteBuffer,
    ) {
        when (encoding) {
            C.ENCODING_PCM_16BIT -> {
                for (s in 0 until usedSamples) {
                    val v =
                        (src[s] * 32768.0)
                            .roundToInt()
                            .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                            .toShort()
                    buffer.putShort(v)
                }
            }
            C.ENCODING_PCM_24BIT -> {
                for (s in 0 until usedSamples) {
                    val v = (src[s] * 8388608.0).roundToInt().coerceIn(MIN_INT24, MAX_INT24)
                    buffer.putLeInt24(v)
                }
            }
            C.ENCODING_PCM_32BIT -> {
                for (s in 0 until usedSamples) {
                    val v =
                        (src[s] * 2147483648.0)
                            .roundToLong()
                            .coerceIn(Int.MIN_VALUE.toLong(), Int.MAX_VALUE.toLong())
                            .toInt()
                    buffer.putInt(v)
                }
            }
            C.ENCODING_PCM_FLOAT -> {
                for (s in 0 until usedSamples) {
                    buffer.putInt(src[s].toFloat().toRawBits())
                }
            }
        }
    }

    private fun softLimit(normalized: Double, ceiling: Double): Double =
        softLimitSample(normalized, ceiling)

    private fun ByteBuffer.getLeInt24(at: Int): Int {
        val b0 = get(at).toInt() and 0xFF
        val b1 = get(at + 1).toInt() and 0xFF
        val b2 = get(at + 2).toInt() // keep sign bit
        return (b2 shl 16) or (b1 shl 8) or b0
    }

    private fun ByteBuffer.putLeInt24(value: Int) {
        put(value.toByte())
        put((value shr 8).toByte())
        put((value shr 16).toByte())
    }

    internal companion object {
        private const val MIN_INT24 = -8_388_608
        private const val MAX_INT24 = 8_388_607

        internal fun buildWorkBlockKey(song: Song): String? = ClassicalWorkKey.workBlockKey(song)

        internal fun shouldUseAlbumGainDynamic(
            queue: List<Song>,
            currentIndex: Int,
            currentSong: Song,
            isSingleAlbumParent: Boolean,
            isShuffled: Boolean,
            hasExplicitNonMatchingParent: Boolean = false,
        ): Boolean {
            val currentWorkKey = buildWorkBlockKey(currentSong)
            if (currentWorkKey != null) {
                if (currentIndex in queue.indices) {
                    val prevSame =
                        currentIndex > 0 && buildWorkBlockKey(queue[currentIndex - 1]) == currentWorkKey
                    val nextSame =
                        currentIndex + 1 < queue.size && buildWorkBlockKey(queue[currentIndex + 1]) == currentWorkKey
                    if (prevSame || nextSame) return true
                } else {
                    var sameWorkCount = 0
                    val cap = minOf(queue.size, 256)
                    for (i in 0 until cap) {
                        if (buildWorkBlockKey(queue[i]) == currentWorkKey) {
                            sameWorkCount++
                            if (sameWorkCount >= 2) return true
                        }
                    }
                }
            }

            if (isShuffled) return false
            if (isSingleAlbumParent) return true

            if (!hasExplicitNonMatchingParent && queue.size > 1) {
                val curAlbum = currentSong.album
                val cap = minOf(queue.size, 256)
                var sameAlbum = true
                for (i in 0 until cap) {
                    if (queue[i].album != curAlbum) {
                        sameAlbum = false
                        break
                    }
                }
                if (sameAlbum) return true
            }
            return false
        }
    }
}

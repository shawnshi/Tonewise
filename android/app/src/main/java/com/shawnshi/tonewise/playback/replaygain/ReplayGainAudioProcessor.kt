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
import org.oxycblt.musikr.core.TonewiseCore
import javax.inject.Inject
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlin.math.tanh
import com.shawnshi.tonewise.music.ClassicalWorkKey
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.dsp.DspChainConfig
import com.shawnshi.tonewise.playback.dsp.DspConfigSource
import com.shawnshi.tonewise.playback.dsp.DspTelemetrySnapshot
import com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine
import com.shawnshi.tonewise.playback.dsp.TpdfDitherProcessor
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
    private val ditherProcessor = TpdfDitherProcessor()
    private val defaultDspConfig = DspChainConfig()
    @Volatile private var lastObservedDspConfig: DspChainConfig? = null
    @Volatile private var lastObservedNonIdentityDsp: Boolean = false
    private val resamplerLock = Any()
    @Volatile private var isReleased = false
    private var workBuffer = DoubleArray(0)
    @Volatile private var resamplerHandle: Long = 0L
    private var resamplerInRate: Int = 0
    private var resamplerOutRate: Int = 0
    private var resamplerChannels: Int = 0
    private var resamplerPhaseMode: Int = 0
    @Volatile private var pendingResamplerHandle: Long = 0L
    private var pendingResampleInRate: Int = 0
    private var pendingResampleOutRate: Int = 0
    private var pendingResampleChannels: Int = 0
    private var pendingResamplePhaseMode: Int = 0
    private var resamplerInDirect: ByteBuffer? = null
    private var resamplerOutDirect: ByteBuffer? = null
    private var resamplerOutWork = DoubleArray(0)
    @Volatile private var resamplerStateListener: ((Boolean) -> Unit)? = null
    @Volatile private var lastNotifiedResamplerActive: Boolean = false
    @Volatile private var activeRouteType: OutputRouteType = OutputRouteType.UNKNOWN
    @Volatile private var lockedMixerSampleRateHz: Int? = null
    @Volatile private var activeOutputSampleRateHz: Int = 0
    private var lastConfiguredOutputSampleRateHz: Int = 0
    @Volatile private var leadingSilenceFramesRemaining: Int = 0
    private val pendingDspReset = AtomicBoolean(false)

    private enum class TransportFadeState {
        STEADY_FULL,
        FADING_OUT,
        HOLDING_SILENCE,
        FADING_IN,
    }

    private val fadeLock = Any()
    @Volatile private var transportFadeState: TransportFadeState = TransportFadeState.STEADY_FULL
    private var fadePosFrames: Int = 0
    private var fadeTotalFrames: Int = 0
    private var fadeStartGain: Double = 1.0
    private var fadeCurrentGain: Double = 1.0
    private var pendingFadeRequest: Pair<TransportFadeState, Double>? = null
    private var pendingTailDrain: Boolean = false
    private var currentFastGain: Double = 1.0
    private var hasFastGainInitialized: Boolean = false
    @Volatile private var hasProcessedAnyFrames: Boolean = false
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
            if (!bypassed && hasProcessedAnyFrames) {
                requestSmoothFadeIn()
            } else if (bypassed) {
                resetTransportFadeFull()
            }
        }
    }

    fun requestSmoothFadeOut(durationMs: Double = 15.0) {
        synchronized(fadeLock) {
            if (transportFadeState == TransportFadeState.HOLDING_SILENCE) return
            val safeMs = if (durationMs.isFinite()) durationMs.coerceIn(2.0, 100.0) else 15.0
            pendingFadeRequest = TransportFadeState.FADING_OUT to safeMs
            transportFadeState = TransportFadeState.FADING_OUT
        }
    }

    fun requestSmoothFadeIn(durationMs: Double = 12.0) {
        synchronized(fadeLock) {
            val safeMs = if (durationMs.isFinite()) durationMs.coerceIn(2.0, 100.0) else 12.0
            pendingFadeRequest = TransportFadeState.FADING_IN to safeMs
            transportFadeState = TransportFadeState.FADING_IN
        }
    }

    fun resetTransportFadeFull() {
        synchronized(fadeLock) {
            pendingFadeRequest = null
            transportFadeState = TransportFadeState.STEADY_FULL
            fadePosFrames = 0
            fadeTotalFrames = 0
            fadeStartGain = 1.0
            fadeCurrentGain = 1.0
        }
    }

    val isHoldingSilence: Boolean
        get() = transportFadeState == TransportFadeState.HOLDING_SILENCE

    fun setIso226VolumeAttenuationDb(attenDb: Double) = dspEngine.setIso226VolumeAttenuationDb(attenDb)

    fun loadFirImpulse(
        left: DoubleArray,
        right: DoubleArray,
        irSampleRateHz: Int,
        dryWetMix: Double = 1.0,
    ): Boolean = dspEngine.loadFirImpulse(left, right, irSampleRateHz, dryWetMix)

    fun clearFirImpulse() = dspEngine.clearFirImpulse()

    fun setFirDryWetMix(mix: Double) = dspEngine.setFirDryWetMix(mix)

    fun setResamplerStateListener(listener: ((Boolean) -> Unit)?) {
        resamplerStateListener = listener
        val active = isInternalResamplerActive
        lastNotifiedResamplerActive = active
        listener?.invoke(active)
    }

    private fun notifyResamplerStateIfChanged() {
        val active = isInternalResamplerActive
        if (active != lastNotifiedResamplerActive) {
            lastNotifiedResamplerActive = active
            resamplerStateListener?.invoke(active)
        }
    }

    fun readAndResetTelemetry(): DspTelemetrySnapshot = dspEngine.readAndResetTelemetry()

    fun resetTruePeakClipCount() = dspEngine.resetTruePeakClipCount()

    fun attach() {
        playbackManager.addListener(this)
        playbackSettings.registerListener(this)
        applyReplayGain(playbackManager.currentSong)
    }

    /** Remove this instance from the components required for it to function correctly. */
    val isInternalResamplerActive: Boolean
        get() =
            (resamplerHandle != 0L && activeOutputSampleRateHz > 0 && activeOutputSampleRateHz != inputAudioFormat.sampleRate) ||
                (pendingResamplerHandle != 0L && pendingResampleOutRate > 0 && pendingResampleOutRate != pendingResampleInRate)

    val isBluetoothLimiterGuardActive: Boolean
        get() = activeRouteType == OutputRouteType.BLUETOOTH

    fun setActiveOutputRoute(routeType: OutputRouteType, targetResampleRateHz: Int?) {
        activeRouteType = routeType
        lockedMixerSampleRateHz = targetResampleRateHz?.takeIf { it >= 8000 }
        val ceilingOverride = if (routeType == OutputRouteType.BLUETOOTH) -1.0 else null
        dspEngine.setLimiterCeilingOverrideDb(ceilingOverride)
    }

    fun release() {
        isReleased = true
        playbackManager.removeListener(this)
        playbackSettings.unregisterListener(this)
        releaseResampler()
        dspEngine.release()
    }

    private fun releasePendingResampler() = synchronized(resamplerLock) {
        if (pendingResamplerHandle != 0L) {
            runCatching { TonewiseCore.resamplerDestroy(pendingResamplerHandle) }
            pendingResamplerHandle = 0L
        }
        pendingResampleInRate = 0
        pendingResampleOutRate = 0
        pendingResampleChannels = 0
        pendingResamplePhaseMode = 0
    }

    private fun releaseResampler() {
        synchronized(resamplerLock) {
            releasePendingResampler()
            if (resamplerHandle != 0L) {
                runCatching { TonewiseCore.resamplerDestroy(resamplerHandle) }
                resamplerHandle = 0L
                resamplerInRate = 0
                resamplerOutRate = 0
                resamplerChannels = 0
                resamplerPhaseMode = 0
            }
        }
        notifyResamplerStateIfChanged()
    }

    private fun preparePendingResampler(inRate: Int, outRate: Int, channels: Int, phaseMode: Int): Boolean {
        val safePhase = phaseMode.coerceIn(0, 2)
        val ok = synchronized(resamplerLock) {
            if (isReleased || inRate <= 0 || outRate <= 0 || inRate == outRate) {
                releasePendingResampler()
                return@synchronized false
            }
            if (resamplerHandle != 0L &&
                resamplerInRate == inRate &&
                resamplerOutRate == outRate &&
                resamplerChannels == channels &&
                resamplerPhaseMode == safePhase
            ) {
                releasePendingResampler()
                pendingResampleInRate = inRate
                pendingResampleOutRate = outRate
                pendingResampleChannels = channels
                pendingResamplePhaseMode = safePhase
                return@synchronized true
            }
            if (pendingResamplerHandle != 0L &&
                pendingResampleInRate == inRate &&
                pendingResampleOutRate == outRate &&
                pendingResampleChannels == channels &&
                pendingResamplePhaseMode == safePhase
            ) {
                return@synchronized true
            }
            releasePendingResampler()
            val created = runCatching { TonewiseCore.resamplerCreate(inRate, outRate, channels, safePhase) }.getOrDefault(0L)
            if (created != 0L) {
                pendingResamplerHandle = created
                pendingResampleInRate = inRate
                pendingResampleOutRate = outRate
                pendingResampleChannels = channels
                pendingResamplePhaseMode = safePhase
                return@synchronized true
            }
            false
        }
        notifyResamplerStateIfChanged()
        return ok
    }

    private fun applyPendingResamplerOnFlush() {
        synchronized(resamplerLock) {
            if (isReleased) {
                releaseResampler()
                activeOutputSampleRateHz = inputAudioFormat.sampleRate
                return
            }
            val targetIn = pendingResampleInRate
            val targetOut = pendingResampleOutRate
            val targetCh = pendingResampleChannels
            val targetPhase = pendingResamplePhaseMode.coerceIn(0, 2)
            if (targetIn <= 0 || targetOut <= 0 || targetIn == targetOut) {
                releaseResampler()
                activeOutputSampleRateHz = inputAudioFormat.sampleRate
                return
            }
            if (pendingResamplerHandle != 0L) {
                if (resamplerHandle != 0L) {
                    runCatching { TonewiseCore.resamplerDestroy(resamplerHandle) }
                }
                resamplerHandle = pendingResamplerHandle
                pendingResamplerHandle = 0L
                resamplerInRate = targetIn
                resamplerOutRate = targetOut
                resamplerChannels = targetCh
                resamplerPhaseMode = targetPhase
                activeOutputSampleRateHz = targetOut
                runCatching { TonewiseCore.resamplerReset(resamplerHandle) }
                return@synchronized
            }
            if (resamplerHandle != 0L &&
                resamplerInRate == targetIn &&
                resamplerOutRate == targetOut &&
                resamplerChannels == targetCh &&
                resamplerPhaseMode == targetPhase
            ) {
                activeOutputSampleRateHz = targetOut
                runCatching { TonewiseCore.resamplerReset(resamplerHandle) }
                return@synchronized
            }
            val created = runCatching { TonewiseCore.resamplerCreate(targetIn, targetOut, targetCh, targetPhase) }.getOrDefault(0L)
            if (resamplerHandle != 0L) {
                runCatching { TonewiseCore.resamplerDestroy(resamplerHandle) }
            }
            if (created != 0L) {
                resamplerHandle = created
                resamplerInRate = targetIn
                resamplerOutRate = targetOut
                resamplerChannels = targetCh
                resamplerPhaseMode = targetPhase
                activeOutputSampleRateHz = targetOut
            } else {
                resamplerHandle = 0L
                resamplerInRate = 0
                resamplerOutRate = 0
                resamplerChannels = 0
                resamplerPhaseMode = 0
                activeOutputSampleRateHz = inputAudioFormat.sampleRate
            }
        }
        notifyResamplerStateIfChanged()
    }

    private fun ensureResamplerBuffers(inSamples: Int, outSamples: Int): Pair<ByteBuffer, ByteBuffer> {
        val inBytes = inSamples * 8
        var inBuf = resamplerInDirect
        if (inBuf == null || inBuf.capacity() < inBytes) {
            inBuf = ByteBuffer.allocateDirect(maxOf(inBytes, 4096 * 8)).order(ByteOrder.nativeOrder())
            resamplerInDirect = inBuf
        }
        val outBytes = outSamples * 8
        var outBuf = resamplerOutDirect
        if (outBuf == null || outBuf.capacity() < outBytes) {
            outBuf = ByteBuffer.allocateDirect(maxOf(outBytes, 4096 * 8)).order(ByteOrder.nativeOrder())
            resamplerOutDirect = outBuf
        }
        return inBuf to outBuf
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
        val (resolvedAdjustment, resolvedPeak) =
            when (playbackSettings.replayGainMode) {
                // User wants no adjustment.
                ReplayGainMode.OFF -> {
                    L.d("ReplayGain is off")
                    null to null
                }
                // User wants track gain to be preferred. Default to album gain only if
                // there is no track gain.
                ReplayGainMode.TRACK -> {
                    L.d("Using track strategy")
                    if (gain.track != null) {
                        gain.track to (gain.trackPeak ?: gain.albumPeak)
                    } else {
                        gain.album to (gain.albumPeak ?: gain.trackPeak)
                    }
                }
                // User wants album gain to be preferred. Default to track gain only if
                // here is no album gain.
                ReplayGainMode.ALBUM -> {
                    L.d("Using album strategy")
                    if (gain.album != null) {
                        gain.album to (gain.albumPeak ?: gain.trackPeak)
                    } else {
                        gain.track to (gain.trackPeak ?: gain.albumPeak)
                    }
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
                        if (gain.album != null) {
                            gain.album to (gain.albumPeak ?: gain.trackPeak)
                        } else {
                            gain.track to (gain.trackPeak ?: gain.albumPeak)
                        }
                    } else {
                        if (gain.track != null) {
                            gain.track to (gain.trackPeak ?: gain.albumPeak)
                        } else {
                            gain.album to (gain.albumPeak ?: gain.trackPeak)
                        }
                    }
                }
            }

        val targetOffsetDb = playbackSettings.replayGainTargetLufs - (-18f)
        val amplifiedAdjustment =
            if (resolvedAdjustment != null) {
                // Successfully resolved an adjustment, apply the corresponding pre-amp + target LUFS offset
                L.d("Applying with pre-amp and LUFS target offset $targetOffsetDb")
                resolvedAdjustment + preAmp.with + targetOffsetDb
            } else {
                // No adjustment found, use the corresponding user-defined pre-amp
                L.d("Applying without pre-amp")
                preAmp.without
            }

        var safeAdjustment =
            if (amplifiedAdjustment.isFinite()) amplifiedAdjustment.coerceIn(-36f, 24f) else 0f
        val effectivePeak = resolvedPeak ?: gain.trackPeak ?: gain.albumPeak
        if (playbackSettings.replayGainPreventClipping &&
            effectivePeak != null &&
            effectivePeak.isFinite() &&
            effectivePeak > 1e-6f
        ) {
            val maxSafeDb = (-20.0 * log10(effectivePeak.toDouble())).toFloat()
            if (maxSafeDb.isFinite() && safeAdjustment > maxSafeDb) {
                L.d("Peak-aware ReplayGain clamp: ${safeAdjustment}dB -> ${maxSafeDb}dB (peak=$effectivePeak)")
                safeAdjustment = maxSafeDb.coerceIn(-36f, 24f)
            }
        }
        L.d("Applying ReplayGain adjustment ${safeAdjustment}db")

        // Final adjustment published atomically alongside dB adjustment.
        gainState = GainState(10f.pow(safeAdjustment / 20f), safeAdjustment)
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
                ditherProcessor.targetBitDepth =
                    when (inputAudioFormat.encoding) {
                        C.ENCODING_PCM_16BIT -> 16
                        C.ENCODING_PCM_32BIT -> 32
                        else -> 24
                    }
                ditherProcessor.sampleRateHz = inputAudioFormat.sampleRate.coerceAtLeast(8000)
                // Do NOT destroy active native DSP state inside onConfigure() before the old track drains;
                // state resets happen cleanly in onFlush()/onReset().
                pendingTailDrain = false
                if (!hasProcessedAnyFrames) {
                    dspEngine.configure(inputAudioFormat.sampleRate, inputAudioFormat.channelCount)
                }
                val lockedRate = lockedMixerSampleRateHz
                val forceResampleForAirPlay = activeRouteType == OutputRouteType.AIRPLAY && lockedRate != null
                val shouldResample =
                    !isReleased &&
                        (playbackSettings.internalResamplerEnabled || forceResampleForAirPlay) &&
                        !isBypassed &&
                        lockedRate != null &&
                        lockedRate >= 8000 &&
                        lockedRate != inputAudioFormat.sampleRate &&
                        inputAudioFormat.channelCount in 1..8
                val phaseMode = playbackSettings.resamplerPhaseMode.coerceIn(0, 2)
                val outFormat =
                    if (shouldResample && lockedRate != null &&
                        preparePendingResampler(inputAudioFormat.sampleRate, lockedRate, inputAudioFormat.channelCount, phaseMode)
                    ) {
                        AudioProcessor.AudioFormat(lockedRate, inputAudioFormat.channelCount, inputAudioFormat.encoding)
                    } else {
                        releasePendingResampler()
                        notifyResamplerStateIfChanged()
                        if (!hasProcessedAnyFrames) {
                            activeOutputSampleRateHz = inputAudioFormat.sampleRate
                        }
                        inputAudioFormat
                    }
                val delayMs = playbackSettings.sampleRateResyncDelayMs.coerceIn(0, 500)
                if (lastConfiguredOutputSampleRateHz > 0 &&
                    lastConfiguredOutputSampleRateHz != outFormat.sampleRate &&
                    delayMs > 0
                ) {
                    leadingSilenceFramesRemaining =
                        ((delayMs / 1000.0) * outFormat.sampleRate).roundToInt().coerceAtLeast(1)
                }
                lastConfiguredOutputSampleRateHz = outFormat.sampleRate
                outFormat
            }
            else -> throw AudioProcessor.UnhandledAudioFormatException(inputAudioFormat)
        }
    }

    override fun onFlush() {
        dspEngine.configure(inputAudioFormat.sampleRate.coerceAtLeast(8000), inputAudioFormat.channelCount.coerceAtLeast(1))
        dspEngine.resetState()
        applyPendingResamplerOnFlush()
        ditherProcessor.reset()
        hasFastGainInitialized = false
        pendingTailDrain = false
        synchronized(fadeLock) {
            if (transportFadeState == TransportFadeState.FADING_OUT ||
                transportFadeState == TransportFadeState.HOLDING_SILENCE
            ) {
                pendingFadeRequest = null
                transportFadeState = TransportFadeState.STEADY_FULL
                fadePosFrames = 0
                fadeTotalFrames = 0
                fadeStartGain = 1.0
                fadeCurrentGain = 1.0
            }
        }
    }

    override fun onReset() {
        dspEngine.resetState()
        releaseResampler()
        activeOutputSampleRateHz = 0
        lastConfiguredOutputSampleRateHz = 0
        leadingSilenceFramesRemaining = 0
        ditherProcessor.reset()
        hasFastGainInitialized = false
        pendingTailDrain = false
        resetTransportFadeFull()
        workBuffer = DoubleArray(0)
        resamplerOutWork = DoubleArray(0)
    }

    override fun queueInput(inputBuffer: ByteBuffer) {
        val pos = inputBuffer.position()
        val limit = inputBuffer.limit()
        val size = limit - pos
        if (size <= 0 || isReleased) {
            return
        }
        val prevOrder = inputBuffer.order()
        inputBuffer.order(ByteOrder.LITTLE_ENDIAN)

        val chCount = inputAudioFormat.channelCount.coerceAtLeast(1)
        val sr = inputAudioFormat.sampleRate.coerceAtLeast(8000)
        val bytesPerSample =
            when (inputAudioFormat.encoding) {
                C.ENCODING_PCM_16BIT -> 2
                C.ENCODING_PCM_24BIT -> 3
                C.ENCODING_PCM_32BIT,
                C.ENCODING_PCM_FLOAT -> 4
                else -> 0
            }
        val silenceFramesToPrepend =
            if (leadingSilenceFramesRemaining > 0 && bytesPerSample > 0) {
                minOf(leadingSilenceFramesRemaining, 4096).also {
                    leadingSilenceFramesRemaining = (leadingSilenceFramesRemaining - it).coerceAtLeast(0)
                }
            } else {
                0
            }
        val silenceBytes = silenceFramesToPrepend * chCount * bytesPerSample
        val buffer = replaceOutputBuffer(size + silenceBytes).order(ByteOrder.LITTLE_ENDIAN)

        try {
            if (silenceBytes > 0) {
                repeat(silenceBytes) { buffer.put(0.toByte()) }
            }
            if (pendingDspReset.getAndSet(false)) {
                dspEngine.resetState()
                ditherProcessor.reset()
            }
            val dspCfg = dspConfigSource?.config?.value ?: defaultDspConfig
            if (dspCfg !== lastObservedDspConfig) {
                dspEngine.updateConfig(dspCfg)
                lastObservedNonIdentityDsp = dspCfg.hasNonIdentityProcessing()
                lastObservedDspConfig = dspCfg
            }
            ditherProcessor.noiseShapingMode = dspCfg.resolvedNoiseShapingMode()
            val nonIdentityDsp = lastObservedNonIdentityDsp

            val gs = gainState
            val volume = gs.volume
            val adjustmentDb = gs.adjustmentDb
            val fastGainSettling = hasFastGainInitialized && abs(currentFastGain - volume.toDouble()) > 1e-6
            val dspSettling = dspEngine.hasSettlingState()
            consumePendingFadeRequestLocked(sr)
            val fadeActive = !isBypassed && transportFadeState != TransportFadeState.STEADY_FULL
            // Route boosted RG signals with limiter ON through the full 4x lookahead true-peak limiter
            // (instead of zero-lookahead softLimitSample fast path).
            val needsLookaheadLimiter = volume > 1f && dspCfg.limiterEnabled
            val needsResampler = resamplerHandle != 0L && activeOutputSampleRateHz != inputAudioFormat.sampleRate
            val canBypassDirectly =
                isBypassed ||
                    (!nonIdentityDsp &&
                        !needsResampler &&
                        volume == 1f &&
                        !fastGainSettling &&
                        !dspSettling &&
                        !fadeActive)
            if (canBypassDirectly) {
                if (isBypassed) resetTransportFadeFull()
                if (buffer !== inputBuffer) buffer.put(inputBuffer)
            } else if (!nonIdentityDsp && !needsResampler && !dspSettling && !needsLookaheadLimiter) {
                hasProcessedAnyFrames = true
                val scale = volume.toDouble()
                if (!hasFastGainInitialized) {
                    currentFastGain = scale
                    hasFastGainInitialized = true
                }
                val gainRamp = 1.0 - kotlin.math.exp(-1.0 / (0.012 * sr))
                val useSoftLimiter = volume > 1f && dspCfg.limiterEnabled
                val ceiling =
                    if (useSoftLimiter) {
                        10.0.pow(dspCfg.limiterCeilingDb.coerceIn(-3.0, -0.05) / 20.0)
                    } else {
                        1.0
                    }
                var sampleIdx = 0
                when (inputAudioFormat.encoding) {
                    C.ENCODING_PCM_16BIT -> {
                        for (i in pos until limit step 2) {
                            val ch = sampleIdx % chCount
                            val g = nextFastSampleGain(ch, scale, gainRamp)
                            var norm = (inputBuffer.getShort(i) / 32768.0) * g
                            if (useSoftLimiter) norm = softLimitSample(norm, ceiling)
                            val dithered = ditherProcessor.processSample(norm, ch)
                            val sample =
                                (dithered * 32768.0)
                                    .roundToInt()
                                    .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                                    .toShort()
                            buffer.putShort(sample)
                            sampleIdx++
                        }
                    }
                    C.ENCODING_PCM_24BIT -> {
                        for (i in pos until limit step 3) {
                            val ch = sampleIdx % chCount
                            val g = nextFastSampleGain(ch, scale, gainRamp)
                            var norm = (inputBuffer.getLeInt24(i) / 8388608.0) * g
                            if (useSoftLimiter) norm = softLimitSample(norm, ceiling)
                            val dithered = ditherProcessor.processSample(norm, ch)
                            val sample =
                                (dithered * 8388608.0)
                                    .roundToInt()
                                    .coerceIn(MIN_INT24, MAX_INT24)
                            buffer.putLeInt24(sample)
                            sampleIdx++
                        }
                    }
                    C.ENCODING_PCM_32BIT -> {
                        for (i in pos until limit step 4) {
                            val ch = sampleIdx % chCount
                            val g = nextFastSampleGain(ch, scale, gainRamp)
                            var norm = (inputBuffer.getInt(i) / 2147483648.0) * g
                            if (useSoftLimiter) norm = softLimitSample(norm, ceiling)
                            val dithered = ditherProcessor.processSample(norm, ch)
                            val sample =
                                (dithered * 2147483648.0)
                                    .roundToLong()
                                    .coerceIn(Int.MIN_VALUE.toLong(), Int.MAX_VALUE.toLong())
                                    .toInt()
                            buffer.putInt(sample)
                            sampleIdx++
                        }
                    }
                    C.ENCODING_PCM_FLOAT -> {
                        for (i in pos until limit step 4) {
                            val ch = sampleIdx % chCount
                            val g = nextFastSampleGain(ch, scale, gainRamp)
                            val bits = inputBuffer.getInt(i)
                            val raw = Float.fromBits(bits).toDouble()
                            var norm = (if (raw.isFinite()) raw else 0.0) * g
                            if (useSoftLimiter) norm = softLimitSample(norm, ceiling)
                            buffer.putInt(norm.toFloat().toRawBits())
                            sampleIdx++
                        }
                    }
                    else -> if (buffer !== inputBuffer) buffer.put(inputBuffer)
                }
            } else {
                hasProcessedAnyFrames = true
                currentFastGain = volume.toDouble()
                hasFastGainInitialized = true
                val ch = chCount
                val totalSamples = if (bytesPerSample > 0) size / bytesPerSample else 0
                val frameCount = totalSamples / ch
                if (frameCount <= 0) {
                    if (buffer !== inputBuffer) buffer.put(inputBuffer)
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
                                val raw = Float.fromBits(inputBuffer.getInt(offset)).toDouble()
                                workBuffer[s] = if (raw.isFinite()) raw else 0.0
                                offset += 4
                            }
                        }
                    }

                    // Apply bidirectional transport micro-fade PRE-limiter so it shapes actual audio.
                    if (transportFadeState != TransportFadeState.STEADY_FULL) {
                        for (f in 0 until frameCount) {
                            val fade = nextTransportFadeGain(0)
                            val base = f * ch
                            for (c in 0 until ch) {
                                workBuffer[base + c] *= fade
                            }
                            if (fade >= 1.0 && transportFadeState == TransportFadeState.STEADY_FULL) break
                        }
                    }

                    dspEngine.processInterleaved(
                        samples = workBuffer,
                        frameCount = frameCount,
                        replayGainDb = adjustmentDb.toDouble(),
                    )

                    if (needsResampler && resamplerHandle != 0L && !isReleased) {
                        val outRate = activeOutputSampleRateHz
                        val maxOutFrames = ((frameCount.toLong() * outRate) / sr.coerceAtLeast(1)).toInt() + 128
                        val maxOutSamples = maxOutFrames * ch
                        val (inDir, outDir) = ensureResamplerBuffers(usedSamples, maxOutSamples)
                        inDir.clear()
                        outDir.clear()
                        val inDv = inDir.asDoubleBuffer()
                        inDv.clear()
                        inDv.put(workBuffer, 0, usedSamples)
                        val outFrames =
                            synchronized(resamplerLock) {
                                val h = resamplerHandle
                                if (isReleased || h == 0L) {
                                    -1
                                } else {
                                    runCatching {
                                        TonewiseCore.resamplerProcessDirect(h, inDir, frameCount, outDir, maxOutFrames)
                                    }.getOrDefault(-1)
                                }
                            }
                        if (outFrames > 0) {
                            val outSamples = outFrames * ch
                            if (resamplerOutWork.size < outSamples) resamplerOutWork = DoubleArray(outSamples)
                            val outDv = outDir.asDoubleBuffer()
                            outDv.clear()
                            outDv.get(resamplerOutWork, 0, outSamples)
                            val resized = replaceOutputBuffer(silenceBytes + outSamples * bytesPerSample).order(ByteOrder.LITTLE_ENDIAN)
                            if (silenceBytes > 0) {
                                repeat(silenceBytes) { resized.put(0.toByte()) }
                            }
                            encodeDoubleBufferToOutput(resamplerOutWork, outSamples, ch, inputAudioFormat.encoding, resized)
                            inputBuffer.position(limit)
                            resized.flip()
                            return
                        } else if (outFrames == 0) {
                            val empty = replaceOutputBuffer(silenceBytes).order(ByteOrder.LITTLE_ENDIAN)
                            if (silenceBytes > 0) {
                                repeat(silenceBytes) { empty.put(0.toByte()) }
                            }
                            empty.flip()
                            inputBuffer.position(limit)
                            return
                        } else {
                            android.util.Log.w(
                                "TonewisePlayback",
                                "Resampler process failed ($outFrames); falling back to passthrough rate",
                            )
                            releaseResampler()
                            activeOutputSampleRateHz = inputAudioFormat.sampleRate
                        }
                    }

                    encodeDoubleBufferToOutput(workBuffer, usedSamples, ch, inputAudioFormat.encoding, buffer)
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
        val needsResampler = resamplerHandle != 0L && activeOutputSampleRateHz != inputAudioFormat.sampleRate
        if ((pendingFrames <= 0 && !needsResampler) || isBypassed) {
            pendingTailDrain = false
            return
        }
        // Defer draining the limiter/resampler tail until any unconsumed output buffer has been read by Media3
        // so we never overwrite audio samples in-flight via replaceOutputBuffer().
        pendingTailDrain = true
    }

    override fun getOutput(): ByteBuffer {
        val out = super.getOutput()
        if (!out.hasRemaining() && pendingTailDrain && !isBypassed) {
            pendingTailDrain = false
            val ch = inputAudioFormat.channelCount.coerceAtLeast(1)
            val sr = inputAudioFormat.sampleRate.coerceAtLeast(8000)
            val bytesPerSample =
                when (inputAudioFormat.encoding) {
                    C.ENCODING_PCM_16BIT -> 2
                    C.ENCODING_PCM_24BIT -> 3
                    C.ENCODING_PCM_32BIT,
                    C.ENCODING_PCM_FLOAT -> 4
                    else -> 0
                }
            if (bytesPerSample > 0) {
                val pendingFrames = dspEngine.pendingLimiterFrames()
                var drainedFrames = 0
                if (pendingFrames > 0) {
                    val neededSamples = pendingFrames * ch
                    if (workBuffer.size < neededSamples) {
                        workBuffer = DoubleArray(neededSamples)
                    }
                    drainedFrames = dspEngine.drainLimiterTail(workBuffer)
                }
                val needsResampler = resamplerHandle != 0L && activeOutputSampleRateHz != inputAudioFormat.sampleRate
                if (needsResampler && resamplerHandle != 0L) {
                    val outRate = activeOutputSampleRateHz
                    val procMaxFrames =
                        if (drainedFrames > 0) {
                            ((drainedFrames.toLong() * outRate) / sr.coerceAtLeast(1)).toInt() + 128
                        } else {
                            0
                        }
                    val flushMaxFrames = ((512L * outRate) / sr.coerceAtLeast(1)).toInt() + 128
                    val maxInSamples = maxOf(drainedFrames * ch, 1)
                    val maxOutSamples = (maxOf(procMaxFrames, flushMaxFrames)) * ch
                    val (inDir, outDir) = ensureResamplerBuffers(maxInSamples, maxOutSamples)

                    var totalOutFrames = 0
                    var procFrames = 0
                    if (drainedFrames > 0) {
                        inDir.clear()
                        outDir.clear()
                        val inDv = inDir.asDoubleBuffer()
                        inDv.clear()
                        inDv.put(workBuffer, 0, drainedFrames * ch)
                        procFrames =
                            synchronized(resamplerLock) {
                                val h = resamplerHandle
                                if (isReleased || h == 0L) {
                                    0
                                } else {
                                    runCatching {
                                        TonewiseCore.resamplerProcessDirect(h, inDir, drainedFrames, outDir, procMaxFrames)
                                    }.getOrDefault(-1).coerceAtLeast(0)
                                }
                            }
                        if (procFrames > 0) {
                            val procSamples = procFrames * ch
                            if (resamplerOutWork.size < procSamples) resamplerOutWork = DoubleArray(procSamples)
                            val outDv = outDir.asDoubleBuffer()
                            outDv.clear()
                            outDv.get(resamplerOutWork, 0, procSamples)
                            totalOutFrames += procFrames
                        }
                    }

                    outDir.clear()
                    val flushedFrames =
                        synchronized(resamplerLock) {
                            val h = resamplerHandle
                            if (isReleased || h == 0L) {
                                0
                            } else {
                                runCatching {
                                    TonewiseCore.resamplerFlushDirect(h, outDir, flushMaxFrames)
                                }.getOrDefault(-1).coerceAtLeast(0)
                            }
                        }
                    if (flushedFrames > 0) {
                        val totalSamples = (procFrames + flushedFrames) * ch
                        if (resamplerOutWork.size < totalSamples) {
                            resamplerOutWork = resamplerOutWork.copyOf(totalSamples)
                        }
                        val outDv = outDir.asDoubleBuffer()
                        outDv.clear()
                        outDv.get(resamplerOutWork, procFrames * ch, flushedFrames * ch)
                        totalOutFrames += flushedFrames
                    }

                    if (totalOutFrames > 0) {
                        val totalSamples = totalOutFrames * ch
                        val buffer = replaceOutputBuffer(totalSamples * bytesPerSample).order(ByteOrder.LITTLE_ENDIAN)
                        encodeDoubleBufferToOutput(resamplerOutWork, totalSamples, ch, inputAudioFormat.encoding, buffer)
                        buffer.flip()
                        return super.getOutput()
                    }
                } else if (drainedFrames > 0) {
                    val usedSamples = drainedFrames * ch
                    val buffer = replaceOutputBuffer(usedSamples * bytesPerSample).order(ByteOrder.LITTLE_ENDIAN)
                    encodeDoubleBufferToOutput(workBuffer, usedSamples, ch, inputAudioFormat.encoding, buffer)
                    buffer.flip()
                    return super.getOutput()
                }
            }
        }
        return out
    }

    private inline fun nextFastSampleGain(frameCh: Int, targetScale: Double, gainRamp: Double): Double {
        if (frameCh == 0) {
            currentFastGain += (targetScale - currentFastGain) * gainRamp
            if (abs(targetScale - currentFastGain) < 1e-7) currentFastGain = targetScale
        }
        return currentFastGain * nextTransportFadeGain(frameCh)
    }

    private fun consumePendingFadeRequestLocked(sampleRateHz: Int) {
        synchronized(fadeLock) {
            val req = pendingFadeRequest ?: return
            pendingFadeRequest = null
            val (state, ms) = req
            val frames = ((ms / 1000.0) * sampleRateHz.coerceAtLeast(8000)).roundToInt().coerceAtLeast(16)
            fadeStartGain =
                if (state == TransportFadeState.FADING_IN && transportFadeState != TransportFadeState.FADING_OUT) {
                    0.0
                } else {
                    fadeCurrentGain.coerceIn(0.0, 1.0)
                }
            fadePosFrames = 0
            fadeTotalFrames = frames
            transportFadeState = state
        }
    }

    private fun nextTransportFadeGain(frameChannel: Int): Double {
        val state = transportFadeState
        if (state == TransportFadeState.STEADY_FULL) return 1.0
        if (state == TransportFadeState.HOLDING_SILENCE) {
            fadeCurrentGain = 0.0
            return 0.0
        }
        if (frameChannel != 0) {
            return fadeCurrentGain
        }
        synchronized(fadeLock) {
            val st = transportFadeState
            if (st == TransportFadeState.STEADY_FULL) return 1.0
            if (st == TransportFadeState.HOLDING_SILENCE) {
                fadeCurrentGain = 0.0
                return 0.0
            }
            val total = fadeTotalFrames.coerceAtLeast(1)
            fadePosFrames++
            val t = (fadePosFrames.toDouble() / total.toDouble()).coerceIn(0.0, 1.0)
            val gain =
                if (st == TransportFadeState.FADING_OUT) {
                    fadeStartGain * 0.5 * (1.0 + cos(PI * t))
                } else {
                    fadeStartGain + (1.0 - fadeStartGain) * 0.5 * (1.0 - cos(PI * t))
                }
            fadeCurrentGain = gain.coerceIn(0.0, 1.0)
            if (fadePosFrames >= total) {
                fadePosFrames = 0
                fadeTotalFrames = 0
                if (st == TransportFadeState.FADING_OUT) {
                    fadeCurrentGain = 0.0
                    transportFadeState = TransportFadeState.HOLDING_SILENCE
                } else {
                    fadeCurrentGain = 1.0
                    transportFadeState = TransportFadeState.STEADY_FULL
                }
            }
            return fadeCurrentGain
        }
    }

    private fun encodeDoubleBufferToOutput(
        src: DoubleArray,
        usedSamples: Int,
        channels: Int,
        encoding: Int,
        buffer: ByteBuffer,
    ) {
        when (encoding) {
            C.ENCODING_PCM_16BIT -> {
                for (s in 0 until usedSamples) {
                    val dithered = ditherProcessor.processSample(src[s], s % channels)
                    val v =
                        (dithered * 32768.0)
                            .roundToInt()
                            .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                            .toShort()
                    buffer.putShort(v)
                }
            }
            C.ENCODING_PCM_24BIT -> {
                for (s in 0 until usedSamples) {
                    val dithered = ditherProcessor.processSample(src[s], s % channels)
                    val v = (dithered * 8388608.0).roundToInt().coerceIn(MIN_INT24, MAX_INT24)
                    buffer.putLeInt24(v)
                }
            }
            C.ENCODING_PCM_32BIT -> {
                for (s in 0 until usedSamples) {
                    val dithered = ditherProcessor.processSample(src[s], s % channels)
                    val v =
                        (dithered * 2147483648.0)
                            .roundToLong()
                            .coerceIn(Int.MIN_VALUE.toLong(), Int.MAX_VALUE.toLong())
                            .toInt()
                    buffer.putInt(v)
                }
            }
            C.ENCODING_PCM_FLOAT -> {
                for (s in 0 until usedSamples) {
                    val v = if (src[s].isFinite()) src[s] else 0.0
                    buffer.putInt(v.toFloat().toRawBits())
                }
            }
        }
    }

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

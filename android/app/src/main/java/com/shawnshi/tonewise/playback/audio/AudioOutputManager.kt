/*
 * Copyright (c) 2026 Tonewise Project
 * AudioOutputManager.kt is part of Tonewise.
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
 
package com.shawnshi.tonewise.playback.audio

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.media.AudioAttributes
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.media.AudioMixerAttributes
import android.os.Build
import android.os.Handler
import android.os.Looper
import androidx.annotation.RequiresApi
import androidx.core.content.ContextCompat
import androidx.media3.common.C
import dagger.hilt.android.qualifiers.ApplicationContext
import javax.inject.Inject
import javax.inject.Singleton
import kotlin.math.abs
import kotlin.math.log10
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayDevice
import com.shawnshi.tonewise.playback.dsp.CrossfeedModel
import com.shawnshi.tonewise.playback.dsp.DspRepository
import com.shawnshi.tonewise.playback.dsp.NoiseShapingMode
import org.oxycblt.musikr.Song
import timber.log.Timber as L

enum class OutputRouteType {
    AIRPLAY,
    USB_DAC,
    BLUETOOTH,
    WIRED,
    SPEAKER,
    UNKNOWN,
}

enum class SignalQualityTier {
    BIT_PERFECT,
    HIGH_RES_FLOAT,
    SYSTEM_MIXER,
}

data class SignalPathState(
    val qualityTier: SignalQualityTier = SignalQualityTier.HIGH_RES_FLOAT,
    val sourceCodec: String? = null,
    val sourceSampleRateHz: Int = 0,
    val sourceBitrateKbps: Int = 0,
    val decoderName: String? = null,
    val pcmEncoding: Int = C.ENCODING_INVALID,
    val floatPipelineEnabled: Boolean = true,
    val dspBypassed: Boolean = false,
    val replayGainDb: Float = 0f,
    val mixerBehaviorLabel: String = "AudioFlinger",
    val outputDeviceName: String = "System Output",
    val outputRouteType: OutputRouteType = OutputRouteType.UNKNOWN,
    val outputSampleRateHz: Int? = null,
    val activeProfileName: String = "Default",
    val dspSummaryLabel: String = "Flat",
    val romConflictHint: String? = null,
    val usbVolumeProtectionNeeded: Boolean = false,
    val peakTruePeakDb: Double = -120.0,
    val limiterGrDb: Double = 0.0,
    val underrunCount: Long = 0L,
    val ditherModeLabel: String = "32-bit Float",
    val truePeakLimiterActive: Boolean = false,
    val truePeakClipCount: Long = 0L,
    val trackChannelCount: Int = 0,
    val hardwareMixerVerified: Boolean = false,
    val bluetoothLimiterGuardActive: Boolean = false,
    val internalResamplerActive: Boolean = false,
    val uac2DirectActive: Boolean = false,
    val airPlayActive: Boolean = false,
    val airPlayTimingProtocol: String? = null,
    val activeEndpointKey: String = "",
    val rememberedEndpointCount: Int = 0,
)

data class OutputPipelineTarget(
    val enableFloatOutput: Boolean,
    val enableIntegerHighResPassthrough: Boolean,
    val preferredIntegerEncoding: Int,
    val sampleRateHz: Int = 0,
    val airPlayDeviceId: String? = null,
)

@Singleton
class AudioOutputManager
@Inject
constructor(
    @ApplicationContext private val context: Context,
    private val playbackSettings: PlaybackSettings,
    private val dspRepository: DspRepository,
    private val endpointSettingsRepository: EndpointSettingsRepository,
) {
    private val audioManager = context.getSystemService(AudioManager::class.java)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val mediaAttributes =
        AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .apply {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S_V2) {
                    setSpatializationBehavior(AudioAttributes.SPATIALIZATION_BEHAVIOR_NEVER)
                }
            }
            .build()

    @Volatile private var activeFloatPipeline: Boolean = shouldUseFloatPipeline()
    @Volatile private var activeIntegerPassthrough: Boolean = false
    @Volatile private var activePreferredIntEncoding: Int = C.ENCODING_INVALID
    private var activeUsbDevice: AudioDeviceInfo? = null
    private var lastUsbSampleRateHz: Int? = null
    private var lastUsbEncoding: Int? = null
    private var lastSong: Song? = null
    private var lastDecoderName: String? = null
    private var lastPcmEncoding: Int = C.ENCODING_INVALID
    private var lastAudioTrackEncoding: Int = C.ENCODING_INVALID
    private var lastAudioTrackSampleRateHz: Int = 0
    private var lastAudioTrackChannelCount: Int = 0
    private var lastReplayGainDb: Float = 0f
    @Volatile private var lastPeakTruePeakDb: Double = -120.0
    @Volatile private var lastLimiterGrDb: Double = 0.0
    @Volatile private var lastUnderrunCount: Long = 0L
    @Volatile private var lastTruePeakClipCount: Long = 0L
    private var routeListener: ((Boolean) -> Unit)? = null
    private var routeDetailListener: ((OutputRouteType, Int?) -> Unit)? = null
    private var volumeAttenuationListener: ((Double) -> Unit)? = null
    private var pipelineTargetListener: ((OutputPipelineTarget) -> Unit)? = null
    private var clipResetCallback: (() -> Unit)? = null
    private var volumeReceiverRegistered: Boolean = false
    @Volatile private var uac2DirectActive: Boolean = false
    @Volatile private var internalResamplerActive: Boolean = false
    @Volatile private var activeAirPlayDevice: AirPlayDevice? = null
    @Volatile private var activeAirPlayTimingProtocol: String? = null

    fun setActiveAirPlayDevice(device: AirPlayDevice?, timingProtocol: String? = null) {
        val prev = activeAirPlayDevice
        val changed = prev?.id != device?.id || activeAirPlayTimingProtocol != timingProtocol
        activeAirPlayDevice = device
        activeAirPlayTimingProtocol = if (device != null) timingProtocol ?: "NTP" else null
        if (changed) {
            refreshRoute()
        }
    }

    private val volumeChangeReceiver =
        object : BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (intent?.action == VOLUME_CHANGED_ACTION) {
                    volumeAttenuationListener?.invoke(computeCurrentSystemVolumeAttenuationDb())
                }
            }
        }

    fun registerVolumeAttenuationListener(listener: (Double) -> Unit) {
        volumeAttenuationListener = listener
        listener(computeCurrentSystemVolumeAttenuationDb())
    }

    fun computeCurrentSystemVolumeAttenuationDb(): Double {
        val manager = audioManager ?: return 0.0
        val maxVol = manager.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
        if (maxVol <= 0) return 0.0
        val curVol = manager.getStreamVolume(AudioManager.STREAM_MUSIC).coerceIn(0, maxVol)
        if (curVol <= 0) return -60.0
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            val deviceType =
                runCatching {
                    val outputs = manager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
                    selectPrimaryDevice(outputs)?.type ?: AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
                }.getOrDefault(AudioDeviceInfo.TYPE_BUILTIN_SPEAKER)
            val curDb = runCatching { manager.getStreamVolumeDb(AudioManager.STREAM_MUSIC, curVol, deviceType) }.getOrNull()
            val maxDb = runCatching { manager.getStreamVolumeDb(AudioManager.STREAM_MUSIC, maxVol, deviceType) }.getOrNull()
            if (curDb != null && maxDb != null && curDb.isFinite() && maxDb.isFinite()) {
                return (curDb - maxDb).toDouble().coerceIn(-60.0, 0.0)
            }
        }
        return (20.0 * log10(curVol.toDouble() / maxVol.toDouble())).coerceIn(-60.0, 0.0)
    }

    fun setUac2DirectActive(active: Boolean) {
        if (uac2DirectActive != active) {
            uac2DirectActive = active
            refreshRoute()
        }
    }

    fun setInternalResamplerActive(active: Boolean) {
        if (internalResamplerActive != active) {
            internalResamplerActive = active
            refreshRoute()
        }
    }

    fun registerRouteDetailListener(listener: (OutputRouteType, Int?) -> Unit) {
        routeDetailListener = listener
        val cur = _signalPath.value
        val outputs = audioManager?.getDevices(AudioManager.GET_DEVICES_OUTPUTS) ?: emptyArray()
        val primary = selectPrimaryDevice(outputs)
        val targetRate = resolveTargetResampleRate(cur.outputRouteType, cur.hardwareMixerVerified, cur.dspBypassed, primary)
        listener(cur.outputRouteType, targetRate)
    }

    private fun resolveTargetResampleRate(
        routeType: OutputRouteType,
        hardwareMixerVerified: Boolean,
        isBitPerfectActive: Boolean,
        primaryDevice: AudioDeviceInfo?,
    ): Int? {
        if (routeType == OutputRouteType.AIRPLAY) {
            return 44_100
        }
        if (!hardwareMixerVerified && !uac2DirectActive && routeType != OutputRouteType.UNKNOWN) {
            return 48_000
        }
        val upsampleMode = playbackSettings.upsamplingMode
        val srcRate = lastSong?.sampleRateHz ?: 0
        if (routeType == OutputRouteType.USB_DAC && !isBitPerfectActive && upsampleMode > 0 && srcRate > 0) {
            val deviceRates =
                primaryDevice?.sampleRates?.takeIf { it.isNotEmpty() }
                    ?: if (uac2DirectActive) STANDARD_UAC2_RATES else IntArray(0)
            val target = resolveIntegerUpsampleTargetRate(srcRate, upsampleMode, deviceRates)
            if (target > srcRate) return target
        }
        return null
    }

    fun setActiveFloatPipeline(enabled: Boolean) {
        activeFloatPipeline = enabled
        refreshRoute()
    }

    fun registerPipelineTargetListener(listener: (OutputPipelineTarget) -> Unit) {
        pipelineTargetListener = listener
        listener(resolveCurrentPipelineTarget())
    }

    fun registerClipResetCallback(callback: () -> Unit) {
        clipResetCallback = callback
    }

    @Synchronized
    fun resetTruePeakClipCount() {
        lastTruePeakClipCount = 0L
        runCatching { clipResetCallback?.invoke() }
        _signalPath.value = _signalPath.value.copy(truePeakClipCount = 0L)
    }

    @Synchronized
    fun updateAudioTrackConfig(encoding: Int, sampleRateHz: Int, channelCount: Int) {
        if (encoding != C.ENCODING_INVALID && encoding != androidx.media3.common.Format.NO_VALUE) {
            lastAudioTrackEncoding = encoding
        }
        if (sampleRateHz > 0) {
            lastAudioTrackSampleRateHz = sampleRateHz
        }
        if (channelCount > 0) {
            lastAudioTrackChannelCount = channelCount
        }
        refreshRoute()
    }

    @Synchronized
    fun resolveCurrentPipelineTarget(): OutputPipelineTarget {
        val airPlay = activeAirPlayDevice
        if (airPlay != null) {
            return OutputPipelineTarget(
                enableFloatOutput = playbackSettings.floatOutput,
                enableIntegerHighResPassthrough = false,
                preferredIntegerEncoding = C.ENCODING_INVALID,
                sampleRateHz = 44_100,
                airPlayDeviceId = airPlay.id,
            )
        }
        val manager = audioManager
        val outputs = manager?.getDevices(AudioManager.GET_DEVICES_OUTPUTS) ?: emptyArray()
        val routedDevice =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && manager != null) {
                try {
                    manager.getAudioDevicesForAttributes(mediaAttributes).firstOrNull()
                } catch (_: Exception) {
                    null
                }
            } else {
                null
            }
        val primaryDevice = routedDevice ?: selectPrimaryDevice(outputs)
        val routeType = primaryDevice?.let(::classifyDevice) ?: OutputRouteType.UNKNOWN
        val usbActive =
            routeType == OutputRouteType.USB_DAC &&
                playbackSettings.usbBitPerfect &&
                dspRepository.usbBitPerfectConfirmed.value &&
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE
        if (usbActive && primaryDevice != null && manager != null) {
            val preferredInt = resolvePreferredIntegerBitPerfectEncoding(manager, primaryDevice, lastSong)
            if (preferredInt != C.ENCODING_INVALID) {
                return OutputPipelineTarget(
                    enableFloatOutput = false,
                    enableIntegerHighResPassthrough = true,
                    preferredIntegerEncoding = preferredInt,
                    sampleRateHz = lastSong?.sampleRateHz ?: 0,
                )
            }
        }
        return OutputPipelineTarget(
            enableFloatOutput = playbackSettings.floatOutput,
            enableIntegerHighResPassthrough = false,
            preferredIntegerEncoding = C.ENCODING_INVALID,
            sampleRateHz = 0,
        )
    }

    private val _signalPath = MutableStateFlow(SignalPathState())
    val signalPath: StateFlow<SignalPathState> = _signalPath

    private val deviceCallback =
        object : AudioDeviceCallback() {
            override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>) {
                refreshRoute()
            }

            override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>) {
                refreshRoute()
            }
        }

    fun shouldUseFloatPipeline(): Boolean =
        resolveEnableFloatOutput(
            floatOutput = playbackSettings.floatOutput,
            usbBitPerfect = playbackSettings.usbBitPerfect,
            apiLevel = Build.VERSION.SDK_INT,
        )

    fun start(onBitPerfectChanged: (Boolean) -> Unit) {
        routeListener = onBitPerfectChanged
        audioManager?.registerAudioDeviceCallback(deviceCallback, mainHandler)
        if (!volumeReceiverRegistered) {
            runCatching {
                ContextCompat.registerReceiver(
                    context,
                    volumeChangeReceiver,
                    IntentFilter(VOLUME_CHANGED_ACTION),
                    ContextCompat.RECEIVER_EXPORTED,
                )
                volumeReceiverRegistered = true
            }
        }
        volumeAttenuationListener?.invoke(computeCurrentSystemVolumeAttenuationDb())
        refreshRoute()
    }

    fun stop() {
        routeListener = null
        routeDetailListener = null
        volumeAttenuationListener = null
        pipelineTargetListener = null
        clipResetCallback = null
        if (volumeReceiverRegistered) {
            runCatching { context.unregisterReceiver(volumeChangeReceiver) }
            volumeReceiverRegistered = false
        }
        mainHandler.removeCallbacksAndMessages(null)
        audioManager?.unregisterAudioDeviceCallback(deviceCallback)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            activeUsbDevice?.let { clearBitPerfectMixer(it) }
        }
        activeUsbDevice = null
    }

    fun updatePlaybackMetadata(
        song: Song?,
        decoderName: String?,
        pcmEncoding: Int,
        replayGainDb: Float,
    ): Boolean {
        lastSong = song
        lastDecoderName = decoderName ?: lastDecoderName
        if (pcmEncoding != C.ENCODING_INVALID) {
            lastPcmEncoding = pcmEncoding
        }
        lastReplayGainDb = replayGainDb
        return refreshRoute()
    }

    @Synchronized
    fun updateAudioHealth(
        peakTruePeakDb: Double,
        limiterGrDb: Double,
        underrunCount: Long,
        truePeakClipCount: Long = lastTruePeakClipCount,
    ) {
        lastPeakTruePeakDb = peakTruePeakDb
        lastLimiterGrDb = limiterGrDb
        lastUnderrunCount = underrunCount
        lastTruePeakClipCount = truePeakClipCount
        _signalPath.value =
            _signalPath.value.copy(
                peakTruePeakDb = peakTruePeakDb,
                limiterGrDb = limiterGrDb,
                underrunCount = underrunCount,
                truePeakClipCount = truePeakClipCount,
            )
    }

    @Synchronized
    fun refreshRoute(): Boolean {
        val manager = audioManager ?: return false
        val airPlay = activeAirPlayDevice
        val outputs = manager.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
        val routedDevice =
            if (airPlay == null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                try {
                    manager.getAudioDevicesForAttributes(mediaAttributes).firstOrNull()
                } catch (_: Exception) {
                    null
                }
            } else {
                null
            }
        val primaryDevice = if (airPlay == null) (routedDevice ?: selectPrimaryDevice(outputs)) else null
        val routeType =
            if (airPlay != null) OutputRouteType.AIRPLAY
            else primaryDevice?.let(::classifyDevice) ?: OutputRouteType.UNKNOWN
        val deviceName =
            if (airPlay != null) airPlay.name
            else primaryDevice?.productName?.toString()?.takeIf { it.isNotBlank() }
                ?: defaultDeviceLabel(routeType)
        val endpointKey =
            if (airPlay != null) airPlay.endpointKey
            else "${routeType.name}:${deviceName.trim().lowercase()}"

        // Restore per-endpoint settings BEFORE evaluating pipeline target & USB bit-perfect state.
        endpointSettingsRepository.switchActiveEndpoint(
            endpointKey = endpointKey,
            routeType = routeType,
            friendlyName = deviceName,
            playbackSettings = playbackSettings,
        )

        var isBitPerfectActive = false
        var hardwareMixerVerified = false
        var mixerLabel =
            if (airPlay != null) {
                "AirPlay 2 ALAC · 16-bit / 44.1 kHz (${activeAirPlayTimingProtocol ?: "NTP"})"
            } else {
                "AudioFlinger"
            }
        var outputSampleRateHz: Int? =
            if (airPlay != null) 44_100 else lastAudioTrackSampleRateHz.takeIf { it > 0 }
        val target = resolveCurrentPipelineTarget()
        activeFloatPipeline = target.enableFloatOutput
        activeIntegerPassthrough = target.enableIntegerHighResPassthrough
        activePreferredIntEncoding = target.preferredIntegerEncoding
        // Notify routeDetailListener BEFORE pipelineTargetListener so ReplayGainAudioProcessor
        // knows AIRPLAY / 44_100 Hz before ExoPlayer re-prepares and calls configure().
        val preTargetRate =
            resolveTargetResampleRate(routeType, hardwareMixerVerified, isBitPerfectActive, primaryDevice)
        routeDetailListener?.invoke(routeType, preTargetRate)
        pipelineTargetListener?.invoke(target)

        val groundTruthEncoding =
            lastAudioTrackEncoding.takeIf {
                it != C.ENCODING_INVALID && it != androidx.media3.common.Format.NO_VALUE
            }
        val actualTrackEncoding =
            groundTruthEncoding
                ?: if (lastPcmEncoding != C.ENCODING_INVALID && lastPcmEncoding != androidx.media3.common.Format.NO_VALUE) {
                    lastPcmEncoding
                } else if (activeIntegerPassthrough && activePreferredIntEncoding != C.ENCODING_INVALID) {
                    activePreferredIntEncoding
                } else if (activeFloatPipeline) {
                    C.ENCODING_PCM_FLOAT
                } else {
                    C.ENCODING_PCM_16BIT
                }
        val usbEarConfirmed = dspRepository.usbBitPerfectConfirmed.value
        var usbVolumeProtectionNeeded = false

        dspRepository.onDeviceRouteChanged(
            routeTypeName = routeType.name,
            deviceName = deviceName,
            stableId = airPlay?.id,
        )

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            val usbDevice = if (routeType == OutputRouteType.USB_DAC) primaryDevice else null
            val previousUsb = activeUsbDevice
            if (previousUsb != null && previousUsb.id != usbDevice?.id) {
                clearBitPerfectMixer(previousUsb)
            }
            activeUsbDevice = usbDevice

            if (usbDevice != null && playbackSettings.usbBitPerfect && !usbEarConfirmed) {
                clearBitPerfectMixer(usbDevice)
                lastUsbSampleRateHz = null
                lastUsbEncoding = null
                usbVolumeProtectionNeeded = true
                mixerLabel = "AudioFlinger (等待 USB 耳保确认)"
            } else if (usbDevice != null && playbackSettings.usbBitPerfect) {
                val desiredRate = lastSong?.sampleRateHz
                if ((desiredRate != null && lastUsbSampleRateHz != null && lastUsbSampleRateHz != desiredRate) ||
                    (lastUsbEncoding != null &&
                        lastUsbEncoding != media3ToAudioFormatEncoding(actualTrackEncoding))
                ) {
                    clearBitPerfectMixer(usbDevice)
                }
                val applied = applyBitPerfectMixer(usbDevice, desiredRate, actualTrackEncoding)
                if (applied != null) {
                    val actualOsMixer =
                        runCatching<AudioMixerAttributes?> {
                            manager.getPreferredMixerAttributes(mediaAttributes, usbDevice)
                        }.getOrNull()
                    hardwareMixerVerified =
                        actualOsMixer?.mixerBehavior == AudioMixerAttributes.MIXER_BEHAVIOR_BIT_PERFECT
                    // Never treat null getPreferredMixerAttributes() as proof of bit-perfect passthrough.
                    isBitPerfectActive = hardwareMixerVerified
                    mixerLabel =
                        if (hardwareMixerVerified) {
                            "MIXER_BEHAVIOR_BIT_PERFECT (Verified)"
                        } else {
                            "AudioFlinger (Bit-Perfect Unverified)"
                        }
                    outputSampleRateHz = actualOsMixer?.format?.sampleRate ?: applied.format.sampleRate
                    lastUsbSampleRateHz = outputSampleRateHz
                    lastUsbEncoding = actualOsMixer?.format?.encoding ?: applied.format.encoding
                } else {
                    clearBitPerfectMixer(usbDevice)
                    lastUsbSampleRateHz = null
                    lastUsbEncoding = null
                    mixerLabel = "AudioFlinger (USB DSP mode)"
                }
            } else if (usbDevice != null) {
                clearBitPerfectMixer(usbDevice)
                lastUsbSampleRateHz = null
                lastUsbEncoding = null
                mixerLabel = "AudioFlinger (USB DSP mode)"
            } else {
                lastUsbSampleRateHz = null
                lastUsbEncoding = null
            }
        } else if (routeType == OutputRouteType.USB_DAC) {
            mixerLabel = "AudioFlinger (API < 34)"
        }

        val floatEnabled = activeFloatPipeline
        val tier =
            when {
                isBitPerfectActive -> SignalQualityTier.BIT_PERFECT
                routeType == OutputRouteType.AIRPLAY -> SignalQualityTier.HIGH_RES_FLOAT
                floatEnabled &&
                    (routeType == OutputRouteType.WIRED ||
                        routeType == OutputRouteType.USB_DAC ||
                        routeType == OutputRouteType.SPEAKER) -> SignalQualityTier.HIGH_RES_FLOAT
                else -> SignalQualityTier.SYSTEM_MIXER
            }

        val dspCfg = dspRepository.config.value
        val deviceCfg = dspRepository.deviceConfig.value
        val autoPolicy = dspRepository.autoEqPolicy.value
        val autoRes = dspRepository.activeContentResolution.value
        val autoLabel =
            if (autoPolicy.enabled && autoRes.applied) {
                if (!autoRes.hasNonZeroEq && autoRes.enableCrossfeed) {
                    "Auto:${autoRes.displayLabel}(Flat+Crossfeed)"
                } else {
                    "Auto:${autoRes.displayLabel}"
                }
            } else {
                null
            }
        val dspSummary =
            when {
                isBitPerfectActive -> "Bypassed (BIT-PERFECT)"
                dspCfg.externalBridgeMode -> "External AudioSession Bridge"
                dspCfg.gainMatchedBypass -> "Gain-Matched A/B Bypass"
                dspCfg.hasNonIdentityProcessing() ->
                    buildString {
                        append("64-bit ${deviceCfg.presetId.name}")
                        if (autoLabel != null) append(" + $autoLabel")
                        if (abs(dspCfg.headroomDb) > 1e-4) {
                            append(String.format(java.util.Locale.US, " + Headroom %.1fdB", dspCfg.headroomDb))
                        }
                        if (dspCfg.enabled && dspCfg.crossfeedEnabled && lastAudioTrackChannelCount == 2) {
                            val modelName =
                                when (dspCfg.crossfeedModel) {
                                    CrossfeedModel.BAUER -> "Bauer"
                                    CrossfeedModel.BS2B_CMOY -> "BS2B Cmoy"
                                    CrossfeedModel.BS2B_JMEIER -> "BS2B Jmeier"
                                    CrossfeedModel.LINKWITZ -> "Linkwitz"
                                }
                            append(" + $modelName")
                        }
                        if (dspCfg.nightDrcStrength in 1..3) {
                            append(" + Night DRC")
                        }
                        if (dspCfg.iso226Enabled) {
                            append(" + ISO 226")
                        }
                        if (!dspCfg.firWavPath.isNullOrBlank()) {
                            append(" + FIR")
                        }
                        if (dspCfg.limiterEnabled) append(" + 4× True Peak")
                    }
                else -> if (autoLabel != null) "64-bit Flat ($autoLabel)" else "64-bit Flat"
            }
        val ditherModeLabel =
            when {
                isBitPerfectActive -> "Bypassed (Bit-Exact)"
                actualTrackEncoding == C.ENCODING_PCM_16BIT ->
                    when (dspCfg.resolvedNoiseShapingMode()) {
                        NoiseShapingMode.ATH_5TH -> "16-bit TPDF + 5阶 ATH"
                        NoiseShapingMode.LIPSHITZ_2 -> "16-bit TPDF + 2阶 Lipshitz"
                        NoiseShapingMode.OFF -> "16-bit Flat TPDF"
                    }
                actualTrackEncoding == C.ENCODING_PCM_24BIT ||
                    actualTrackEncoding == C.ENCODING_PCM_32BIT -> "24-bit Flat TPDF"
                else -> "32-bit Float (64-bit DSP)"
            }
        val truePeakLimiterActive =
            !isBitPerfectActive && !dspCfg.externalBridgeMode && dspCfg.limiterEnabled

        val song = lastSong
        _signalPath.value =
            SignalPathState(
                qualityTier = tier,
                sourceCodec = song?.format?.resolve(context),
                sourceSampleRateHz = song?.sampleRateHz ?: 0,
                sourceBitrateKbps = song?.bitrateKbps ?: 0,
                decoderName = lastDecoderName,
                pcmEncoding = actualTrackEncoding,
                floatPipelineEnabled = floatEnabled,
                dspBypassed = isBitPerfectActive,
                replayGainDb = lastReplayGainDb,
                mixerBehaviorLabel = mixerLabel,
                outputDeviceName = deviceName,
                outputRouteType = routeType,
                outputSampleRateHz = outputSampleRateHz,
                activeProfileName = dspRepository.activeProfileLabel.value,
                dspSummaryLabel = dspSummary,
                romConflictHint =
                    dspRepository.romConflictHint.value?.takeIf {
                        !isBitPerfectActive && !dspCfg.externalBridgeMode
                    },
                usbVolumeProtectionNeeded = usbVolumeProtectionNeeded,
                peakTruePeakDb = lastPeakTruePeakDb,
                limiterGrDb = lastLimiterGrDb,
                underrunCount = lastUnderrunCount,
                ditherModeLabel = ditherModeLabel,
                truePeakLimiterActive = truePeakLimiterActive,
                truePeakClipCount = lastTruePeakClipCount,
                trackChannelCount = lastAudioTrackChannelCount,
                hardwareMixerVerified = hardwareMixerVerified,
                bluetoothLimiterGuardActive = routeType == OutputRouteType.BLUETOOTH && !isBitPerfectActive,
                internalResamplerActive = internalResamplerActive && !isBitPerfectActive && !uac2DirectActive,
                uac2DirectActive = uac2DirectActive,
                airPlayActive = airPlay != null,
                airPlayTimingProtocol = if (airPlay != null) activeAirPlayTimingProtocol else null,
                activeEndpointKey = endpointKey,
                rememberedEndpointCount = endpointSettingsRepository.savedEndpointCount.value,
            )

        val detailListener = routeDetailListener
        if (detailListener != null) {
            val targetRate = resolveTargetResampleRate(routeType, hardwareMixerVerified, isBitPerfectActive, primaryDevice)
            detailListener.invoke(routeType, targetRate)
        }

        val listener = routeListener
        if (listener != null) {
            if (Looper.myLooper() == Looper.getMainLooper()) {
                listener.invoke(isBitPerfectActive)
            } else {
                mainHandler.post { listener.invoke(isBitPerfectActive) }
            }
        }
        return isBitPerfectActive
    }

    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private fun applyBitPerfectMixer(
        device: AudioDeviceInfo,
        targetSampleRateHz: Int?,
        sourceMedia3PcmEncoding: Int,
    ): AudioMixerAttributes? {
        val manager = audioManager ?: return null
        return try {
            val supported =
                manager.getSupportedMixerAttributes(device).filter {
                    it.mixerBehavior == AudioMixerAttributes.MIXER_BEHAVIOR_BIT_PERFECT
                }
            if (supported.isEmpty()) return null

            val candidates =
                supported.map { BitPerfectCandidate(it.format.sampleRate, it.format.encoding) }
            val chosenCandidate =
                selectBestBitPerfectCandidate(
                    candidates = candidates,
                    targetSampleRateHz = targetSampleRateHz,
                    sourceMedia3PcmEncoding = sourceMedia3PcmEncoding,
                    preferIntegerPcm = !activeFloatPipeline,
                ) ?: return null
            if (!isExactBitPerfectMatch(chosenCandidate, targetSampleRateHz, sourceMedia3PcmEncoding)) {
                L.w(
                    "Rejecting USB BIT_PERFECT mixer mismatch: candidate=${chosenCandidate.sampleRateHz}Hz enc=${chosenCandidate.audioFormatEncoding} vs trackEnc=$sourceMedia3PcmEncoding targetRate=$targetSampleRateHz"
                )
                return null
            }
            val chosen =
                supported.firstOrNull {
                    it.format.sampleRate == chosenCandidate.sampleRateHz &&
                        it.format.encoding == chosenCandidate.audioFormatEncoding
                } ?: supported.first()

            val ok = manager.setPreferredMixerAttributes(mediaAttributes, device, chosen)
            if (ok) {
                L.d(
                    "Activated USB BIT_PERFECT mixer: ${chosen.format.sampleRate}Hz enc=${chosen.format.encoding} on ${device.productName}"
                )
                chosen
            } else {
                L.w("setPreferredMixerAttributes returned false for ${device.productName}")
                null
            }
        } catch (e: Exception) {
            L.w(e, "Failed to apply USB BIT_PERFECT mixer attributes")
            null
        }
    }

    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private fun clearBitPerfectMixer(device: AudioDeviceInfo) {
        try {
            audioManager?.clearPreferredMixerAttributes(mediaAttributes, device)
        } catch (e: Exception) {
            L.w(e, "Failed to clear preferred mixer attributes")
        }
    }

    private fun selectPrimaryDevice(devices: Array<AudioDeviceInfo>): AudioDeviceInfo? {
        return devices.maxByOrNull { devicePriority(classifyDevice(it)) }
    }

    private fun classifyDevice(device: AudioDeviceInfo): OutputRouteType =
        when (device.type) {
            AudioDeviceInfo.TYPE_USB_DEVICE,
            AudioDeviceInfo.TYPE_USB_HEADSET -> OutputRouteType.USB_DAC
            AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
            AudioDeviceInfo.TYPE_BLE_HEADSET,
            AudioDeviceInfo.TYPE_BLE_SPEAKER -> OutputRouteType.BLUETOOTH
            AudioDeviceInfo.TYPE_WIRED_HEADSET,
            AudioDeviceInfo.TYPE_WIRED_HEADPHONES,
            AudioDeviceInfo.TYPE_LINE_ANALOG,
            AudioDeviceInfo.TYPE_LINE_DIGITAL -> OutputRouteType.WIRED
            AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> OutputRouteType.SPEAKER
            else -> OutputRouteType.UNKNOWN
        }

    private fun devicePriority(type: OutputRouteType): Int =
        when (type) {
            OutputRouteType.AIRPLAY -> 6
            OutputRouteType.USB_DAC -> 5
            OutputRouteType.WIRED -> 4
            OutputRouteType.BLUETOOTH -> 3
            OutputRouteType.SPEAKER -> 2
            OutputRouteType.UNKNOWN -> 1
        }

    private fun defaultDeviceLabel(type: OutputRouteType): String =
        when (type) {
            OutputRouteType.AIRPLAY -> "AirPlay 2 Speaker"
            OutputRouteType.USB_DAC -> "USB DAC"
            OutputRouteType.BLUETOOTH -> "Bluetooth Audio"
            OutputRouteType.WIRED -> "Wired Headphones"
            OutputRouteType.SPEAKER -> "Device Speaker"
            OutputRouteType.UNKNOWN -> "System Output"
        }

    data class BitPerfectCandidate(val sampleRateHz: Int, val audioFormatEncoding: Int)

    companion object {
        private const val VOLUME_CHANGED_ACTION = "android.media.VOLUME_CHANGED_ACTION"
        private val STANDARD_UAC2_RATES = intArrayOf(44_100, 48_000, 88_200, 96_000, 176_400, 192_000, 352_800, 384_000)

        /**
         * Selects the highest same-family integer multiple output sample rate supported by the endpoint.
         * Keeps 44.1 kHz and 48 kHz clock families strictly isolated (mirrors PC `HighPrecisionResamplerProvider`).
         */
        fun resolveIntegerUpsampleTargetRate(
            sourceRateHz: Int,
            upsamplingMode: Int,
            supportedRates: IntArray,
        ): Int {
            if (upsamplingMode <= 0 || sourceRateHz <= 0 || supportedRates.isEmpty()) return sourceRateHz
            val maxFactor =
                when (upsamplingMode) {
                    1 -> 2
                    2 -> 4
                    3 -> 16
                    else -> 1
                }
            if (maxFactor <= 1) return sourceRateHz
            val candidates =
                when {
                    sourceRateHz % 44_100 == 0 -> intArrayOf(352_800, 176_400, 88_200)
                    sourceRateHz % 48_000 == 0 -> intArrayOf(384_000, 192_000, 96_000)
                    else -> return sourceRateHz
                }
            val maxAllowed = sourceRateHz.toLong() * maxFactor
            val supportedSet = supportedRates.toHashSet()
            for (cand in candidates) {
                if (cand > sourceRateHz && cand.toLong() <= maxAllowed && cand in supportedSet) {
                    return cand
                }
            }
            return sourceRateHz
        }

        const val PCM_ENCODING_INVALID = 0
        const val PCM_ENCODING_16BIT = 2 // AudioFormat.ENCODING_PCM_16BIT
        const val PCM_ENCODING_FLOAT = 4 // AudioFormat.ENCODING_PCM_FLOAT
        const val PCM_ENCODING_24BIT_PACKED = 21 // AudioFormat.ENCODING_PCM_24BIT_PACKED
        const val PCM_ENCODING_32BIT = 22 // AudioFormat.ENCODING_PCM_32BIT

        fun resolveEnableFloatOutput(
            floatOutput: Boolean,
            usbBitPerfect: Boolean,
            apiLevel: Int,
        ): Boolean = floatOutput && !(usbBitPerfect && apiLevel >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE)

        fun resolveRouteEnableFloatOutput(
            floatOutput: Boolean,
            usbBitPerfect: Boolean,
            usbDacActive: Boolean,
            apiLevel: Int,
        ): Boolean = floatOutput && !(usbBitPerfect && usbDacActive && apiLevel >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE)

        @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
        private fun resolvePreferredIntegerBitPerfectEncoding(
            manager: AudioManager,
            device: AudioDeviceInfo,
            song: Song?,
        ): Int {
            val supported =
                runCatching {
                    manager.getSupportedMixerAttributes(device).filter {
                        it.mixerBehavior == AudioMixerAttributes.MIXER_BEHAVIOR_BIT_PERFECT
                    }
                }.getOrDefault(emptyList())
            if (supported.isEmpty()) return C.ENCODING_INVALID
            val candidates =
                supported.map { BitPerfectCandidate(it.format.sampleRate, it.format.encoding) }
            val chosen =
                selectBestBitPerfectCandidate(
                    candidates = candidates,
                    targetSampleRateHz = song?.sampleRateHz,
                    sourceMedia3PcmEncoding = C.ENCODING_PCM_24BIT,
                    preferIntegerPcm = true,
                ) ?: return C.ENCODING_INVALID
            return audioFormatToMedia3Encoding(chosen.audioFormatEncoding)
        }

        fun audioFormatToMedia3Encoding(audioFormatEncoding: Int): Int =
            when (audioFormatEncoding) {
                PCM_ENCODING_16BIT -> C.ENCODING_PCM_16BIT
                PCM_ENCODING_24BIT_PACKED -> C.ENCODING_PCM_24BIT
                PCM_ENCODING_32BIT -> C.ENCODING_PCM_32BIT
                PCM_ENCODING_FLOAT -> C.ENCODING_PCM_FLOAT
                else -> C.ENCODING_INVALID
            }

        fun media3ToAudioFormatEncoding(media3Encoding: Int): Int =
            when (media3Encoding) {
                C.ENCODING_PCM_16BIT -> PCM_ENCODING_16BIT
                C.ENCODING_PCM_24BIT -> PCM_ENCODING_24BIT_PACKED
                C.ENCODING_PCM_32BIT -> PCM_ENCODING_32BIT
                C.ENCODING_PCM_FLOAT -> PCM_ENCODING_FLOAT
                else -> PCM_ENCODING_INVALID
            }

        private fun integerBitDepthRank(audioFormatEncoding: Int): Int =
            when (audioFormatEncoding) {
                PCM_ENCODING_16BIT -> 16
                PCM_ENCODING_24BIT_PACKED -> 24
                PCM_ENCODING_32BIT -> 32
                else -> -1
            }

        fun isExactBitPerfectMatch(
            candidate: BitPerfectCandidate,
            targetSampleRateHz: Int?,
            actualTrackMedia3Encoding: Int,
        ): Boolean {
            val expectedEncoding = media3ToAudioFormatEncoding(actualTrackMedia3Encoding)
            if (expectedEncoding == PCM_ENCODING_INVALID) return false
            if (candidate.audioFormatEncoding != expectedEncoding) return false
            if (targetSampleRateHz != null && targetSampleRateHz > 0 && candidate.sampleRateHz != targetSampleRateHz) {
                return false
            }
            return true
        }

        fun selectBestBitPerfectCandidate(
            candidates: List<BitPerfectCandidate>,
            targetSampleRateHz: Int?,
            sourceMedia3PcmEncoding: Int,
            preferIntegerPcm: Boolean = true,
        ): BitPerfectCandidate? {
            if (candidates.isEmpty()) return null
            val sameRate =
                if (targetSampleRateHz != null && targetSampleRateHz > 0) {
                    candidates.filter { it.sampleRateHz == targetSampleRateHz }
                } else {
                    emptyList()
                }
            val ratePool =
                if (sameRate.isNotEmpty()) {
                    sameRate
                } else {
                    val maxRate = candidates.maxOf { it.sampleRateHz }
                    candidates.filter { it.sampleRateHz == maxRate }
                }

            val encodingPool =
                if (preferIntegerPcm) {
                    val integerOnly = ratePool.filter { it.audioFormatEncoding != PCM_ENCODING_FLOAT }
                    integerOnly.ifEmpty { ratePool }
                } else {
                    ratePool
                }

            val desiredEncoding = media3ToAudioFormatEncoding(sourceMedia3PcmEncoding)
            if (desiredEncoding != PCM_ENCODING_INVALID) {
                encodingPool.firstOrNull { it.audioFormatEncoding == desiredEncoding }?.let {
                    return it
                }
            }

            val desiredRank = integerBitDepthRank(desiredEncoding)
            val integerRanked =
                encodingPool
                    .map { it to integerBitDepthRank(it.audioFormatEncoding) }
                    .filter { it.second > 0 }
            if (integerRanked.isNotEmpty()) {
                if (desiredRank > 0) {
                    integerRanked
                        .filter { it.second >= desiredRank }
                        .minByOrNull { it.second }
                        ?.first
                        ?.let { return it }
                }
                return integerRanked.maxByOrNull { it.second }?.first
            }

            return encodingPool.firstOrNull()
        }
    }
}

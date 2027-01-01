/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayAndPerEndpointAndroidTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio

import android.content.SharedPreferences
import androidx.media3.common.C
import com.shawnshi.tonewise.playback.ActionMode
import com.shawnshi.tonewise.playback.PlaySong
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayDelegatingAudioSink
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayDevice
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayOutputSession
import com.shawnshi.tonewise.playback.audio.airplay.AirPlaySessionStatus
import com.shawnshi.tonewise.playback.dsp.DspRepository
import com.shawnshi.tonewise.playback.dsp.NoiseShapingMode
import com.shawnshi.tonewise.playback.dsp.TpdfDitherProcessor
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.SignalPathPurityTier
import java.nio.ByteBuffer
import java.nio.ByteOrder
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AirPlayAndPerEndpointAndroidTest {
    private class InMemorySharedPreferences : SharedPreferences {
        private val map = LinkedHashMap<String, Any?>()

        override fun getAll(): MutableMap<String, *> = map.toMutableMap()

        override fun getString(key: String?, defValue: String?): String? =
            (map[key] as? String) ?: defValue

        @Suppress("UNCHECKED_CAST")
        override fun getStringSet(key: String?, defValues: MutableSet<String>?): MutableSet<String>? =
            (map[key] as? MutableSet<String>) ?: defValues

        override fun getInt(key: String?, defValue: Int): Int =
            (map[key] as? Int) ?: defValue

        override fun getLong(key: String?, defValue: Long): Long =
            (map[key] as? Long) ?: defValue

        override fun getFloat(key: String?, defValue: Float): Float =
            (map[key] as? Float) ?: defValue

        override fun getBoolean(key: String?, defValue: Boolean): Boolean =
            (map[key] as? Boolean) ?: defValue

        override fun contains(key: String?): Boolean = map.containsKey(key)

        override fun edit(): SharedPreferences.Editor =
            object : SharedPreferences.Editor {
                private val pending = LinkedHashMap<String, Any?>()
                private val removals = HashSet<String>()
                private var clearAll = false

                override fun putString(key: String?, value: String?) = apply {
                    if (key != null) pending[key] = value
                }

                override fun putStringSet(key: String?, values: MutableSet<String>?) = apply {
                    if (key != null) pending[key] = values
                }

                override fun putInt(key: String?, value: Int) = apply {
                    if (key != null) pending[key] = value
                }

                override fun putLong(key: String?, value: Long) = apply {
                    if (key != null) pending[key] = value
                }

                override fun putFloat(key: String?, value: Float) = apply {
                    if (key != null) pending[key] = value
                }

                override fun putBoolean(key: String?, value: Boolean) = apply {
                    if (key != null) pending[key] = value
                }

                override fun remove(key: String?) = apply {
                    if (key != null) removals.add(key)
                }

                override fun clear() = apply { clearAll = true }

                override fun commit(): Boolean {
                    apply()
                    return true
                }

                override fun apply() {
                    if (clearAll) map.clear()
                    removals.forEach { map.remove(it) }
                    map.putAll(pending)
                }
            }

        override fun registerOnSharedPreferenceChangeListener(
            listener: SharedPreferences.OnSharedPreferenceChangeListener?
        ) {}

        override fun unregisterOnSharedPreferenceChangeListener(
            listener: SharedPreferences.OnSharedPreferenceChangeListener?
        ) {}
    }

    private class FakePlaybackSettings : PlaybackSettings {
        override val barAction: ActionMode = ActionMode.NEXT
        override val headsetAutoplay: Boolean = false
        override val replayGainMode: ReplayGainMode = ReplayGainMode.OFF
        override var replayGainPreAmp: ReplayGainPreAmp = ReplayGainPreAmp(0f, 0f)
        override val playInListWith: PlaySong = PlaySong.FromAll
        override val inParentPlaybackMode: PlaySong? = null
        override val keepShuffle: Boolean = true
        override val rewindWithPrev: Boolean = true
        override val pauseOnRepeat: Boolean = false
        override val rememberPause: Boolean = false
        override val exitOnTaskRemoval: Boolean = false
        private var _floatOutput = true
        private var _usbBitPerfect = true
        private var _usbUac2Direct = false
        private var _internalResampler = true
        private var _resamplerPhase = 0
        private var _upsampling = 0
        private var _resyncDelay = 0
        private var _dsdCutoff = 30
        private var _dsdRate = 176_400

        override val floatOutput: Boolean get() = _floatOutput
        override fun setFloatOutput(enabled: Boolean) { _floatOutput = enabled }
        override val usbBitPerfect: Boolean get() = _usbBitPerfect
        override fun setUsbBitPerfect(enabled: Boolean) { _usbBitPerfect = enabled }
        override val usbUac2Direct: Boolean get() = _usbUac2Direct
        override fun setUsbUac2Direct(enabled: Boolean) { _usbUac2Direct = enabled }
        override val internalResamplerEnabled: Boolean get() = _internalResampler
        override fun setInternalResamplerEnabled(enabled: Boolean) { _internalResampler = enabled }
        override val resamplerPhaseMode: Int get() = _resamplerPhase
        override fun setResamplerPhaseMode(mode: Int) { _resamplerPhase = mode }
        override val upsamplingMode: Int get() = _upsampling
        override fun setUpsamplingMode(mode: Int) { _upsampling = mode }
        override val sampleRateResyncDelayMs: Int get() = _resyncDelay
        override fun setSampleRateResyncDelayMs(ms: Int) { _resyncDelay = ms }
        override val dsdLowPassCutoffKhz: Int get() = _dsdCutoff
        override fun setDsdLowPassCutoffKhz(khz: Int) { _dsdCutoff = khz }
        override val dsdTargetPcmRateHz: Int get() = _dsdRate
        override fun setDsdTargetPcmRateHz(rateHz: Int) { _dsdRate = rateHz }

        override fun registerListener(listener: PlaybackSettings.Listener) {}
        override fun unregisterListener(listener: PlaybackSettings.Listener) {}
        override fun migrate() {}
    }

    @Test
    fun endpoint_output_settings_roundtrip_and_zero_bleedover_across_devices() {
        val prefs = InMemorySharedPreferences()
        val repo = EndpointSettingsRepository(prefs)
        val settings = FakePlaybackSettings()

        // 1. USB DAC gets bit-perfect + 4x upsampling + minimum phase
        repo.switchActiveEndpoint("USB_DAC:fiio k7", OutputRouteType.USB_DAC, "FiiO K7", settings)
        assertTrue(settings.usbBitPerfect)
        settings.setUpsamplingMode(2)
        settings.setResamplerPhaseMode(2)
        settings.setSampleRateResyncDelayMs(150)
        settings.setDsdTargetPcmRateHz(352_800)
        repo.saveFromPlaybackSettings(settings)

        // 2. Switch to AirPlay speaker -> clean defaults, ZERO bleed-over from USB DAC
        repo.switchActiveEndpoint(
            "AIRPLAY:5c:02:14:2a:6a:02",
            OutputRouteType.AIRPLAY,
            "Xiaomi Sound-2980",
            settings,
        )
        assertFalse(settings.usbBitPerfect)
        assertFalse(settings.usbUac2Direct)
        assertEquals(0, settings.upsamplingMode)
        assertEquals(0, settings.resamplerPhaseMode)
        assertEquals(0, settings.sampleRateResyncDelayMs)
        assertEquals(88_200, settings.dsdTargetPcmRateHz)

        // Customize AirPlay independently
        settings.setResamplerPhaseMode(1)
        settings.setDsdLowPassCutoffKhz(50)
        repo.saveFromPlaybackSettings(settings)

        // 3. Switch to Bluetooth -> clean Bluetooth defaults
        repo.switchActiveEndpoint("BLUETOOTH:sony wf-1000xm5", OutputRouteType.BLUETOOTH, "Sony WF-1000XM5", settings)
        assertFalse(settings.usbBitPerfect)
        assertEquals(0, settings.upsamplingMode)
        assertEquals(0, settings.resamplerPhaseMode)
        assertEquals(30, settings.dsdLowPassCutoffKhz)

        // 4. Reload repo from same prefs and switch back to USB DAC -> exact restore
        val reloaded = EndpointSettingsRepository(prefs)
        reloaded.switchActiveEndpoint("USB_DAC:fiio k7", OutputRouteType.USB_DAC, "FiiO K7", settings)
        assertTrue(settings.usbBitPerfect)
        assertEquals(2, settings.upsamplingMode)
        assertEquals(2, settings.resamplerPhaseMode)
        assertEquals(150, settings.sampleRateResyncDelayMs)
        assertEquals(352_800, settings.dsdTargetPcmRateHz)

        // 5. Friendly-name fallback re-keys AirPlay entry when id changes
        reloaded.switchActiveEndpoint(
            "AIRPLAY:manual:192.168.8.114:7000",
            OutputRouteType.AIRPLAY,
            "Xiaomi Sound-2980",
            settings,
        )
        assertEquals(1, settings.resamplerPhaseMode)
        assertEquals(50, settings.dsdLowPassCutoffKhz)

        // 6. Reset active endpoint restores route defaults
        reloaded.resetActiveEndpointToDefaults(settings)
        assertEquals(0, settings.resamplerPhaseMode)
        assertEquals(30, settings.dsdLowPassCutoffKhz)
    }

    @Test
    fun endpoint_defaults_disable_usb_and_upsampling_for_airplay_and_bluetooth() {
        val ap = EndpointOutputSettings.defaultsFor(OutputRouteType.AIRPLAY, "Xiaomi Sound-2980")
        assertFalse(ap.usbBitPerfect)
        assertFalse(ap.usbUac2Direct)
        assertEquals(0, ap.upsamplingMode)
        assertTrue(ap.internalResamplerEnabled)

        val bt = EndpointOutputSettings.defaultsFor(OutputRouteType.BLUETOOTH, "Headphones")
        assertFalse(bt.usbBitPerfect)
        assertFalse(bt.usbUac2Direct)
        assertEquals(0, bt.upsamplingMode)
        assertTrue(bt.internalResamplerEnabled)
    }

    @Test
    fun dsp_repository_isolates_airplay_by_stable_id_with_clean_defaults() {
        val prefs = InMemorySharedPreferences()
        val repo = DspRepository(context = null, prefs = prefs, checkRomConflict = false)

        repo.onDeviceRouteChanged("BLUETOOTH", "OpenEar BT")
        repo.updateConfig { it.copy(enabled = true, crossfeedEnabled = true, iso226Enabled = true) }
        assertTrue(repo.deviceConfig.value.crossfeedEnabled)
        assertTrue(repo.deviceConfig.value.iso226Enabled)

        repo.onDeviceRouteChanged("AIRPLAY", "Xiaomi Sound-2980", "5C:02:14:2A:6A:02")
        assertEquals("AIRPLAY:5c:02:14:2a:6a:02", repo.activeDeviceFingerprint.value)
        assertFalse(repo.deviceConfig.value.enabled)
        assertFalse(repo.deviceConfig.value.crossfeedEnabled)
        assertFalse(repo.deviceConfig.value.iso226Enabled)
        assertTrue(repo.deviceConfig.value.limiterEnabled)
    }

    @Test
    fun airplay_device_and_status_json_roundtrip() {
        val devices =
            listOf(
                AirPlayDevice("manual:192.168.8.114:7000", "Xiaomi Sound-2980", "192.168.8.114", 7000, "L16A", true)
            )
        val encoded = AirPlayDevice.encodeListJson(devices)
        val decoded = AirPlayDevice.decodeListJson(encoded)
        assertEquals(1, decoded.size)
        assertEquals("Xiaomi Sound-2980", decoded[0].name)
        assertEquals("192.168.8.114", decoded[0].host)
        assertEquals(7000, decoded[0].port)
        assertEquals("AIRPLAY:manual:192.168.8.114:7000", decoded[0].endpointKey)

        val status =
            AirPlaySessionStatus.fromJson(
                """{"connected":true,"timing_protocol":"NTP","ptp_locked":false,"ptp_packets":0,"ntp_packets":4,"packets_sent":405,"audio_packets_sent":400,"silence_packets_sent":5,"queued_packets":12,"retransmits_sent":1,"last_error":null}"""
            )
        assertNotNull(status)
        assertTrue(status!!.connected)
        assertEquals("NTP", status.timingProtocol)
        assertEquals(4L, status.ntpPackets)
        assertEquals(405L, status.packetsSent)
        assertEquals(400L, status.audioPacketsSent)
        assertEquals(5L, status.silencePacketsSent)
        assertEquals(12L, status.queuedPackets)
        assertEquals(1L, status.retransmitsSent)
    }

    @Test
    fun airplay_smoothed_position_respects_seek_and_queued_frames() {
        val sr = 44_100
        val startUs = 30_000_000L // seeked to 30s
        val fullBufferFrames = (sr * 500L) / 1_000L // 500 ms filled ahead

        // Unset before startMediaTimeUs or framesWritten is known
        assertEquals(
            null,
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = C.TIME_UNSET,
                sampleRateHz = sr,
                framesWritten = fullBufferFrames,
                queuedFrames = fullBufferFrames,
                playing = true,
                nowNano = 1_000_000_000L,
                lastAnchorPosUs = C.TIME_UNSET,
                lastAnchorNano = 0L,
                lastReturnedPosUs = C.TIME_UNSET,
                reportedPositionAdvancing = false,
            ),
        )

        // Immediately after filling 500 ms into queue: playedFrames == 0, must NOT jump to 30.5s
        val p0 =
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = startUs,
                sampleRateHz = sr,
                framesWritten = fullBufferFrames,
                queuedFrames = fullBufferFrames,
                playing = true,
                nowNano = 1_000_000_000L,
                lastAnchorPosUs = C.TIME_UNSET,
                lastAnchorNano = 0L,
                lastReturnedPosUs = C.TIME_UNSET,
                reportedPositionAdvancing = false,
            )!!
        assertEquals(startUs, p0.positionUs)
        assertFalse(p0.shouldNotifyAdvancing)

        // 200 ms elapsed wall time while queue drained by 200 ms -> hardwarePosUs = 30.2s
        val drained200MsFrames = fullBufferFrames - (sr * 200L) / 1_000L
        val p1 =
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = startUs,
                sampleRateHz = sr,
                framesWritten = fullBufferFrames,
                queuedFrames = drained200MsFrames,
                playing = true,
                nowNano = 1_200_000_000L,
                lastAnchorPosUs = p0.anchorPosUs,
                lastAnchorNano = p0.anchorNano,
                lastReturnedPosUs = p0.positionUs,
                reportedPositionAdvancing = false,
            )!!
        assertTrue("Expected ~30.2s, got ${p1.positionUs}", p1.positionUs in 30_195_000L..30_205_000L)
        assertTrue("Should notify onPositionAdvancing once playedFrames > 0", p1.shouldNotifyAdvancing)

        // Wall time leaps far ahead of written frames -> clamped to maxPosUs (30.5s)
        val p2 =
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = startUs,
                sampleRateHz = sr,
                framesWritten = fullBufferFrames,
                queuedFrames = 0L,
                playing = true,
                nowNano = 3_000_000_000L,
                lastAnchorPosUs = p1.anchorPosUs,
                lastAnchorNano = p1.anchorNano,
                lastReturnedPosUs = p1.positionUs,
                reportedPositionAdvancing = true,
            )!!
        val maxUs = startUs + (fullBufferFrames * 1_000_000L) / sr.toLong()
        assertEquals(maxUs, p2.positionUs)
        assertTrue(p2.positionUs >= p1.positionUs)
        assertFalse(p2.shouldNotifyAdvancing)
    }

    @Test
    fun airplay_pcm_converter_handles_float32_int24_int16_and_mono_to_stereo16() {
        val dither = TpdfDitherProcessor(deterministicSeed = 42).apply {
            isEnabled = false
            targetBitDepth = 16
        }
        val dst = ByteArray(64)

        // 1. Float32 stereo (0.5, -0.5)
        val f32 = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
        f32.putFloat(0.5f).putFloat(-0.5f).flip()
        val f32Frames = AirPlayOutputSession.convertPcmToStereo16(f32, C.ENCODING_PCM_FLOAT, 2, dither, dst)
        assertEquals(1, f32Frames)
        val outF = ByteBuffer.wrap(dst, 0, 4).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(16384, outF.short.toInt())
        assertEquals(-16384, outF.short.toInt())

        // 2. Int16 stereo passthrough
        val i16 = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN)
        i16.putShort(1234).putShort(-5678).flip()
        val i16Frames = AirPlayOutputSession.convertPcmToStereo16(i16, C.ENCODING_PCM_16BIT, 2, dither, dst)
        assertEquals(1, i16Frames)
        val out16 = ByteBuffer.wrap(dst, 0, 4).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(1234, out16.short.toInt())
        assertEquals(-5678, out16.short.toInt())

        // 3. Int24 mono duplicated to L/R
        val i24 = ByteBuffer.allocate(3).order(ByteOrder.LITTLE_ENDIAN)
        val val24 = 0x200000 // +0.25 full scale
        i24.put((val24 and 0xFF).toByte())
            .put(((val24 ushr 8) and 0xFF).toByte())
            .put(((val24 ushr 16) and 0xFF).toByte())
            .flip()
        val i24Frames = AirPlayOutputSession.convertPcmToStereo16(i24, C.ENCODING_PCM_24BIT, 1, dither, dst)
        assertEquals(1, i24Frames)
        val out24 = ByteBuffer.wrap(dst, 0, 4).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(8192, out24.short.toInt())
        assertEquals(8192, out24.short.toInt())

        // 4. Flat dither enabled stays bounded
        dither.isEnabled = true
        dither.noiseShapingMode = NoiseShapingMode.ATH_5TH
        val loud = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
        loud.putFloat(1.5f).putFloat(-1.5f).flip()
        val loudFrames = AirPlayOutputSession.convertPcmToStereo16(loud, C.ENCODING_PCM_FLOAT, 2, dither, dst)
        assertEquals(1, loudFrames)
        val outLoud = ByteBuffer.wrap(dst, 0, 4).order(ByteOrder.LITTLE_ENDIAN)
        assertTrue(outLoud.short.toInt() in 32700..32767)
        assertTrue(outLoud.short.toInt() in -32768..-32700)
    }

    @Test
    fun signal_path_nodes_report_airplay_lossless_pipeline() {
        val nodes =
            MobileUiExperienceLogic.buildSignalPathNodes(
                sourceCodec = "FLAC",
                sourceSampleRateHz = 96_000,
                sourceBitrateKbps = 2900,
                decoderName = "FFmpeg",
                pcmLabel = "32-bit Float PCM",
                dspBypassed = true,
                dspSummaryLabel = "Bypassed",
                replayGainDb = 0f,
                uac2DirectActive = false,
                mixerBehaviorLabel = "AirPlay 2 ALAC",
                outputDeviceName = "Xiaomi Sound-2980",
                outputRouteLabel = "AirPlay 2",
                outputSampleRateHz = 44_100,
                trackChannelCount = 2,
                activeProfileName = "Xiaomi Sound-2980 (AIRPLAY)",
                isBitPerfect = false,
                isFloatPipeline = true,
                internalResamplerActive = true,
                airPlayActive = true,
            )
        assertEquals(5, nodes.size)
        assertEquals("AirPlay 2 ALAC · 16-bit / 44.1 kHz", nodes[3].headline)
        assertEquals("Lossless Wi-Fi AirPlay 2 stream", nodes[3].detail)
        assertEquals(SignalPathPurityTier.LOSSLESS, nodes[3].tier)
    }

    @Test
    fun audio_preference_uses_int_list_and_airplay_picker_follows_rectilinear_standard() {
        var dir: java.io.File? = java.io.File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null && !java.io.File(dir, "android/app/src/main").isDirectory) {
            dir = dir.parentFile
        }
        val repoRoot = requireNotNull(dir) { "Could not locate repo root" }

        val audioPrefKt =
            java.io.File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/settings/categories/AudioPreferenceFragment.kt",
                )
                .readText(Charsets.UTF_8)
        assertFalse("Must not cast IntListPreference to ListPreference", audioPrefKt.contains("androidx.preference.ListPreference"))
        assertFalse("Must not use findPreference<ListPreference>", audioPrefKt.contains("findPreference<ListPreference>"))
        assertTrue("Must use IntListPreference.syncPersistedValue", audioPrefKt.contains("findPreference<IntListPreference>"))
        assertFalse("Must not use TextButton in AudioPreferenceFragment header", audioPrefKt.contains("TextButton("))

        val pickerKt =
            java.io.File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/playback/audio/airplay/AirPlayPickerDialog.kt",
                )
                .readText(Charsets.UTF_8)
        assertFalse("Must not hardcode RoundedCornerShape(12.dp)", pickerKt.contains("RoundedCornerShape(12.dp)"))
        assertFalse("Must not hardcode RoundedCornerShape(14.dp)", pickerKt.contains("RoundedCornerShape(14.dp)"))
        assertFalse("Must not use rounded MaterialTheme.shapes.medium", pickerKt.contains("MaterialTheme.shapes.medium"))
        assertFalse("Must not use TextButton in AirPlayPickerDialog", pickerKt.contains("TextButton("))
        assertTrue("Must bind roundMode & dynamicAccentArgb", pickerKt.contains("dynamicAccentArgb ="))
    }

    @Test
    fun airplay_low_latency_defaults_and_paused_position_freeze_hold() {
        assertEquals(250, AirPlayOutputSession.DEFAULT_LATENCY_MS)

        val fmtFloat =
            androidx.media3.common.Format.Builder()
                .setSampleRate(96_000)
                .setChannelCount(2)
                .setPcmEncoding(C.ENCODING_PCM_FLOAT)
                .build()
        val fmt24 =
            androidx.media3.common.Format.Builder()
                .setSampleRate(44_100)
                .setChannelCount(2)
                .setPcmEncoding(C.ENCODING_PCM_24BIT)
                .build()
        assertEquals(8, AirPlayDelegatingAudioSink.inputFrameBytesFor(fmtFloat))
        assertEquals(6, AirPlayDelegatingAudioSink.inputFrameBytesFor(fmt24))
        assertEquals(0, AirPlayDelegatingAudioSink.inputFrameBytesFor(null))

        val sr = 44_100
        val startUs = 10_000_000L
        val writtenFrames = 22_050L // 500 ms written
        val queuedBeforePause = 11_025L // 250 ms queued -> 10.25s audible position

        val playingSnap =
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = startUs,
                sampleRateHz = sr,
                framesWritten = writtenFrames,
                queuedFrames = queuedBeforePause,
                playing = true,
                nowNano = 2_000_000_000L,
                lastAnchorPosUs = C.TIME_UNSET,
                lastAnchorNano = 0L,
                lastReturnedPosUs = C.TIME_UNSET,
                reportedPositionAdvancing = true,
            )!!
        assertEquals(10_250_000L, playingSnap.positionUs)

        // While paused, even if speaker buffer flushes or wall clock advances by 5 seconds,
        // reported position must remain frozen at 10.25s without jumping to 10.50s.
        val pausedSnap =
            AirPlayDelegatingAudioSink.computeSmoothedPositionUs(
                startMediaTimeUs = startUs,
                sampleRateHz = sr,
                framesWritten = writtenFrames,
                queuedFrames = 0L,
                playing = false,
                nowNano = 7_000_000_000L,
                lastAnchorPosUs = playingSnap.anchorPosUs,
                lastAnchorNano = playingSnap.anchorNano,
                lastReturnedPosUs = playingSnap.positionUs,
                reportedPositionAdvancing = true,
            )!!
        assertEquals(10_250_000L, pausedSnap.positionUs)
    }
}

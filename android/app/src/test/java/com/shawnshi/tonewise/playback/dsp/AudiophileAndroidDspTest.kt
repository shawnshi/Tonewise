/*
 * Copyright (c) 2026 Tonewise Project
 * AudiophileAndroidDspTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.dsp

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.util.UnstableApi
import com.shawnshi.tonewise.playback.ActionMode
import com.shawnshi.tonewise.playback.PlaySong
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.playback.state.PlaybackCommand
import com.shawnshi.tonewise.playback.state.PlaybackStateHolder
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import com.shawnshi.tonewise.playback.state.Progression
import com.shawnshi.tonewise.playback.state.RepeatMode
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID
import com.shawnshi.tonewise.playback.audio.AudioOutputManager
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.log10
import kotlin.math.sin
import kotlin.math.sqrt
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.covers.Cover
import org.oxycblt.musikr.covers.CoverCollection
import org.oxycblt.musikr.fs.Format
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.tag.Date
import org.oxycblt.musikr.tag.Disc
import org.oxycblt.musikr.tag.Name
import org.oxycblt.musikr.tag.ReleaseType
import org.oxycblt.musikr.tag.ReplayGainAdjustment

@OptIn(UnstableApi::class)
class AudiophileAndroidDspTest {

    @Test
    fun peakAwareReplayGain_clampsPositiveGainByTrackPeak_whenEnabled() {
        val fullScaleHotSong = FakeSong(ReplayGainAdjustment(track = 6.0f, album = null, trackPeak = 1.0f))
        val clampedSettings = FakeSettings(ReplayGainMode.TRACK, preventClip = true)
        val clampedProc = ReplayGainAudioProcessor(FakeStateManager(fullScaleHotSong), clampedSettings)
        clampedProc.onIndexMoved(0)
        assertEquals(0.0f, clampedProc.currentAdjustmentDb, 1e-4f)

        val unclampedSettings = FakeSettings(ReplayGainMode.TRACK, preventClip = false)
        val unclampedProc = ReplayGainAudioProcessor(FakeStateManager(fullScaleHotSong), unclampedSettings)
        unclampedProc.onIndexMoved(0)
        assertEquals(6.0f, unclampedProc.currentAdjustmentDb, 1e-4f)

        val halfPeakSong = FakeSong(ReplayGainAdjustment(track = 9.0f, album = null, trackPeak = 0.5f))
        val halfProc = ReplayGainAudioProcessor(FakeStateManager(halfPeakSong), clampedSettings)
        halfProc.onIndexMoved(0)
        // -20*log10(0.5) ~= +6.0206 dB
        assertEquals(6.0206f, halfProc.currentAdjustmentDb, 0.02f)

        val negativeSong = FakeSong(ReplayGainAdjustment(track = -4.5f, album = null, trackPeak = 1.0f))
        val negProc = ReplayGainAudioProcessor(FakeStateManager(negativeSong), clampedSettings)
        negProc.onIndexMoved(0)
        assertEquals(-4.5f, negProc.currentAdjustmentDb, 1e-4f)
    }

    @Test
    fun headroom_runsStandaloneEvenWithPeqOff_andPrevents4xIspClipping() {
        val sr = 44100
        val frames = 1024
        // Bipolar Fs/4 square-like quarter-rate wave: +0.85, +0.85, -0.85, -0.85 -> 4x ISP ~ +1.18 (> 0 dBTP, and -3 dB lands < -0.5 dBTP)
        fun buildBipolarIspSignal(): DoubleArray {
            val buf = DoubleArray(frames * 2)
            for (f in 0 until frames) {
                val v = if ((f and 2) == 0) 0.85 else -0.85
                buf[f * 2] = v
                buf[f * 2 + 1] = v
            }
            return buf
        }

        val flatEngine = TonewiseDspEngine()
        flatEngine.configure(sr, 2)
        flatEngine.updateConfig(
            DspChainConfig(
                enabled = false,
                limiterEnabled = false,
                headroomDb = 0.0,
            )
        )
        flatEngine.processInterleaved(buildBipolarIspSignal(), frames, 0.0)
        val hotSnap = flatEngine.readAndResetTelemetry()
        assertTrue(
            "Expected 4x ISP clip count > 0 for 0 dB headroom bipolar Fs/4 wave, got ${hotSnap.truePeakClipCount}",
            hotSnap.truePeakClipCount > 0L,
        )

        val headroomCfg = DspChainConfig(enabled = false, limiterEnabled = false, headroomDb = -3.0)
        assertTrue(headroomCfg.hasNonIdentityProcessing())
        val protectedEngine = TonewiseDspEngine()
        protectedEngine.configure(sr, 2)
        protectedEngine.updateConfig(headroomCfg)
        protectedEngine.processInterleaved(buildBipolarIspSignal(), frames, 0.0)
        val cleanSnap = protectedEngine.readAndResetTelemetry()
        assertEquals(0L, cleanSnap.truePeakClipCount)
        assertTrue("Expected < -0.5 dBTP with -3 dB headroom, got ${cleanSnap.peakTruePeakDb}", cleanSnap.peakTruePeakDb < -0.5)
    }

    @Test
    fun bs2bAndLinkwitzCrossfeed_injectBleedAndLinkwitzSteeperHighCut() {
        val sr = 48000
        val frames = 2048

        fun measureRightBleedEnergy(model: CrossfeedModel, freqHz: Double): Double {
            val engine = TonewiseDspEngine()
            engine.configure(sr, 2)
            engine.updateConfig(
                DspChainConfig(
                    enabled = true,
                    crossfeedEnabled = true,
                    crossfeedModel = model,
                    crossfeedCutoffHz = 700.0,
                    crossfeedFeedDb = 4.5,
                    crossfeedDelayMs = 0.30,
                    limiterEnabled = false,
                )
            )
            val buf = DoubleArray(frames * 2)
            for (f in 0 until frames) {
                buf[f * 2] = 0.5 * sin(2.0 * PI * freqHz * f / sr)
                buf[f * 2 + 1] = 0.0
            }
            engine.processInterleaved(buf, frames, 0.0)
            var sumSq = 0.0
            for (f in frames / 2 until frames) {
                val r = buf[f * 2 + 1]
                assertTrue(r.isFinite())
                sumSq += r * r
            }
            return sumSq / (frames / 2)
        }

        for (model in listOf(CrossfeedModel.BS2B_CMOY, CrossfeedModel.BS2B_JMEIER, CrossfeedModel.LINKWITZ)) {
            val lowBleed = measureRightBleedEnergy(model, 250.0)
            assertTrue("Expected finite crossfeed bleed for $model, got $lowBleed", lowBleed > 1e-4)
        }

        val bauerHfBleed = measureRightBleedEnergy(CrossfeedModel.BAUER, 6000.0)
        val linkwitzHfBleed = measureRightBleedEnergy(CrossfeedModel.LINKWITZ, 6000.0)
        assertTrue(
            "Linkwitz 2-pole ($linkwitzHfBleed) should roll off 6 kHz steeper than 1-pole Bauer ($bauerHfBleed)",
            linkwitzHfBleed < bauerHfBleed * 0.35,
        )
    }

    @Test
    fun nightDrc_compressesDynamicRangeMonotonicallyAcrossStrengths() {
        val sr = 48000
        val burstFrames = 2400

        fun runBurstRmsRatio(strength: Int): Double {
            val engine = TonewiseDspEngine()
            engine.configure(sr, 2)
            engine.updateConfig(
                DspChainConfig(
                    enabled = false,
                    nightDrcStrength = strength,
                    limiterEnabled = false,
                )
            )
            fun rmsAtAmp(amp: Double): Double {
                val buf = DoubleArray(burstFrames * 2)
                for (f in 0 until burstFrames) {
                    val s = amp * sin(2.0 * PI * 1000.0 * f / sr)
                    buf[f * 2] = s
                    buf[f * 2 + 1] = s
                }
                engine.processInterleaved(buf, burstFrames, 0.0)
                var sum = 0.0
                for (f in burstFrames / 2 until burstFrames) {
                    val s = buf[f * 2]
                    assertTrue(s.isFinite())
                    sum += s * s
                }
                return sqrt(sum / (burstFrames / 2))
            }
            val quietRms = rmsAtAmp(0.015) // ~ -36.5 dBFS
            val loudRms = rmsAtAmp(0.50) // ~ -6 dBFS
            return loudRms / quietRms
        }

        val r0 = runBurstRmsRatio(0)
        val r1 = runBurstRmsRatio(1)
        val r2 = runBurstRmsRatio(2)
        val r3 = runBurstRmsRatio(3)
        assertTrue("Expected DRC ratios to decrease: r0=$r0, r1=$r1, r2=$r2, r3=$r3", r0 > r1 && r1 > r2 && r2 > r3)
    }

    @Test
    fun notchFilterAndRewParser_workAccurately() {
        val apo =
            """
            * REW Export V5.30
            Preamp: -2.0 dB
            Filter  1: ON PK Fc 100Hz Gain -3.5dB Q 2.00
            Filter  2: ON NO Fc 1000Hz Q 8.0
            Filter  3: ON PEQ Fc 4000 Hz Gain +1.5 dB Q 1.2
            Filter  4: ON LSC 6 dB Fc 80 Hz Gain 2.5 dB
            Filter  5: ON None
            Filter  6: OFF PK Fc 500 Hz Gain 6.0 dB Q 1.0
            """.trimIndent()
        val parsed = TonewiseDspEngine.parseEqualizerApo(apo)
        assertEquals(-2.0, parsed.preampDb, 1e-6)
        assertEquals(4, parsed.bands.size)
        assertEquals(BiquadType.PEAKING, parsed.bands[0].type)
        assertEquals(100.0, parsed.bands[0].freqHz, 1e-3)
        assertEquals(-3.5, parsed.bands[0].gainDb, 1e-3)
        assertEquals(BiquadType.NOTCH, parsed.bands[1].type)
        assertEquals(1000.0, parsed.bands[1].freqHz, 1e-3)
        assertEquals(8.0, parsed.bands[1].q, 1e-3)
        assertEquals(BiquadType.PEAKING, parsed.bands[2].type)
        assertEquals(BiquadType.LOW_SHELF, parsed.bands[3].type)
        assertEquals(80.0, parsed.bands[3].freqHz, 1e-3)
        assertEquals(2.5, parsed.bands[3].gainDb, 1e-3)
        assertTrue(parsed.hasNonIdentityProcessing())

        // Verify Notch biquad attenuation at 1 kHz vs passband at 200 Hz & 5 kHz
        val engine = TonewiseDspEngine()
        val sr = 48000
        engine.configure(sr, 1)
        engine.updateConfig(
            DspChainConfig(
                enabled = true,
                bands = listOf(BiquadBand(BiquadType.NOTCH, 1000.0, 0.0, q = 8.0, enabled = true)),
                limiterEnabled = false,
            )
        )
        fun steadyGainDb(freqHz: Double): Double {
            engine.resetState()
            val frames = 4096
            val buf = DoubleArray(frames)
            for (f in 0 until frames) {
                buf[f] = 0.5 * sin(2.0 * PI * freqHz * f / sr)
            }
            engine.processInterleaved(buf, frames, 0.0)
            var outSq = 0.0
            for (f in frames / 2 until frames) {
                outSq += buf[f] * buf[f]
            }
            val rmsOut = sqrt(outSq / (frames / 2))
            val rmsIn = 0.5 / sqrt(2.0)
            return 20.0 * log10(rmsOut / rmsIn)
        }

        val gain1k = steadyGainDb(1000.0)
        val gain200 = steadyGainDb(200.0)
        val gain5k = steadyGainDb(5000.0)
        assertTrue("Expected > 25 dB notch cut at 1 kHz, got $gain1k", gain1k < -25.0)
        assertEquals(0.0, gain200, 0.5)
        assertEquals(0.0, gain5k, 0.5)
    }

    @Test
    fun fifthOrderAthNoiseShaping_isStableAcrossRates_andDrops2to5kHzFloor() {
        for (sr in listOf(44100, 48000, 96000, 192000)) {
            val dither = TpdfDitherProcessor(deterministicSeed = 42)
            dither.targetBitDepth = 16
            dither.noiseShapingMode = NoiseShapingMode.ATH_5TH
            dither.sampleRateHz = sr
            var maxAbs = 0.0
            for (i in 0 until 4096) {
                val input = 0.25 * sin(2.0 * PI * 997.0 * i / sr)
                val out = dither.processSample(input, i and 1)
                assertTrue("Non-finite sample at $sr Hz", out.isFinite())
                if (abs(out) > maxAbs) maxAbs = abs(out)
            }
            assertTrue("Expected bounded output at $sr Hz, got $maxAbs", maxAbs < 1.0)
        }

        val n = 4096
        val sr = 44100
        fun measure2To5kHzBandDb(mode: NoiseShapingMode): Double {
            val proc = TpdfDitherProcessor(deterministicSeed = 1234)
            proc.targetBitDepth = 16
            proc.noiseShapingMode = mode
            proc.sampleRateHz = sr
            val re = DoubleArray(n)
            val im = DoubleArray(n)
            // Tiny dithered silence + Hann window to evaluate quantization noise floor cleanly
            for (i in 0 until n) {
                val q = proc.processSample(0.0, 0)
                val w = 0.5 * (1.0 - cos(2.0 * PI * i / (n - 1)))
                re[i] = q * w
            }
            fftInPlace(re, im)
            val binLo = (2000.0 * n / sr).toInt()
            val binHi = (5000.0 * n / sr).toInt()
            var power = 0.0
            for (k in binLo..binHi) {
                power += re[k] * re[k] + im[k] * im[k]
            }
            return 10.0 * log10(power / (binHi - binLo + 1))
        }

        val flatDb = measure2To5kHzBandDb(NoiseShapingMode.OFF)
        val athDb = measure2To5kHzBandDb(NoiseShapingMode.ATH_5TH)
        val improvement = flatDb - athDb
        assertTrue(
            "Expected >= 11.5 dB 2-5 kHz noise reduction with 5th ATH, got ${improvement}dB (flat=$flatDb, ath=$athDb)",
            improvement >= 11.5,
        )
    }

    @Test
    fun dspChainConfig_jsonRoundTripAndLegacyNoiseShapingMigration() {
        val legacyJson =
            """{"preset_id":"FLAT","enabled":true,"noise_shaping_enabled":false}"""
        val migratedOff = DspChainConfig.fromJsonString(legacyJson)
        assertFalse(migratedOff.noiseShapingEnabled)
        assertEquals(NoiseShapingMode.OFF, migratedOff.noiseShapingMode)

        val cfg =
            DspChainConfig(
                enabled = true,
                headroomDb = -2.5,
                crossfeedEnabled = true,
                crossfeedModel = CrossfeedModel.LINKWITZ,
                nightDrcStrength = 2,
                noiseShapingMode = NoiseShapingMode.LIPSHITZ_2,
            )
        val roundTripped = DspChainConfig.fromJsonString(cfg.toJsonString())
        assertEquals(-2.5, roundTripped.headroomDb, 1e-6)
        assertEquals(CrossfeedModel.LINKWITZ, roundTripped.crossfeedModel)
        assertEquals(2, roundTripped.nightDrcStrength)
        assertEquals(NoiseShapingMode.LIPSHITZ_2, roundTripped.noiseShapingMode)
        assertTrue(roundTripped.noiseShapingEnabled)
    }

    @Test
    fun replayGainProcessor_attachAppliesInitialSongAndHonorsLimiterOffTransparency() {
        val song = FakeSong(ReplayGainAdjustment(track = -6.0f, album = null, trackPeak = 1.0f))
        val settings = FakeSettings(ReplayGainMode.TRACK, preventClip = false)
        val dspSource = object : DspConfigSource {
            private val flow = kotlinx.coroutines.flow.MutableStateFlow(
                DspChainConfig(enabled = false, limiterEnabled = false)
            )
            override val config: kotlinx.coroutines.flow.StateFlow<DspChainConfig> = flow
        }
        val proc = ReplayGainAudioProcessor(FakeStateManager(song), settings, dspSource)
        proc.attach()
        assertEquals(-6.0f, proc.currentAdjustmentDb, 1e-4f)

        // When gain = 0 dB & limiter OFF, 0.985f must pass through Float32 without hidden 0.995 clipping
        val zeroSong = FakeSong(ReplayGainAdjustment(track = null, album = null, trackPeak = null))
        val zeroProc = ReplayGainAudioProcessor(FakeStateManager(zeroSong), settings, dspSource)
        zeroProc.attach()
        zeroProc.configure(AudioProcessor.AudioFormat(48000, 2, C.ENCODING_PCM_FLOAT))
        zeroProc.flush()

        val inBuf = ByteBuffer.allocateDirect(64 * 4).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until 64) {
            inBuf.putFloat(0.985f)
        }
        inBuf.flip()
        zeroProc.queueInput(inBuf)
        val outBuf = zeroProc.getOutput().order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(64 * 4, outBuf.remaining())
        while (outBuf.hasRemaining()) {
            assertEquals(0.985f, outBuf.float, 1e-5f)
        }
        proc.release()
        zeroProc.release()
    }

    @Test
    fun rustBackedDspEngine_bs2bDirectShelfIsFlatInMonoAndCloseable() {
        val sr = 48000
        TonewiseDspEngine().use { engine ->
            engine.configure(sr, 2)
            engine.updateConfig(
                DspChainConfig(
                    enabled = true,
                    crossfeedEnabled = true,
                    crossfeedModel = CrossfeedModel.BS2B_CMOY,
                    limiterEnabled = false,
                )
            )

            fun monoSumRms(freqHz: Double): Double {
                val frames = 2048
                val buf = DoubleArray(frames * 2)
                for (f in 0 until frames) {
                    val s = 0.25 * sin(2.0 * PI * freqHz * f / sr)
                    buf[f * 2] = s
                    buf[f * 2 + 1] = s
                }
                engine.processInterleaved(buf, frames, 0.0)
                var sq = 0.0
                for (f in frames / 2 until frames) {
                    val m = 0.5 * (buf[f * 2] + buf[f * 2 + 1])
                    sq += m * m
                }
                return sqrt(sq / (frames / 2))
            }

            val rmsLow = monoSumRms(100.0)
            val rmsHigh = monoSumRms(4000.0)
            val tiltDb = 20.0 * log10(rmsHigh / rmsLow)
            assertTrue("Expected BS2B mono shelf tilt within +/- 1.5 dB, got $tiltDb dB", abs(tiltDb) < 1.5)
        }
    }

    @Test
    fun audioOutputManager_decouplesFloatOnBluetoothWhileKeepingUsbBitPerfectAtApi34() {
        assertTrue(
            AudioOutputManager.resolveRouteEnableFloatOutput(
                floatOutput = true,
                usbBitPerfect = true,
                usbDacActive = false,
                apiLevel = 34,
            )
        )
        assertFalse(
            AudioOutputManager.resolveRouteEnableFloatOutput(
                floatOutput = true,
                usbBitPerfect = true,
                usbDacActive = true,
                apiLevel = 34,
            )
        )
    }

    private fun fftInPlace(re: DoubleArray, im: DoubleArray) {
        val n = re.size
        var j = 0
        for (i in 1 until n) {
            var bit = n shr 1
            while ((j and bit) != 0) {
                j = j xor bit
                bit = bit shr 1
            }
            j = j xor bit
            if (i < j) {
                val tr = re[i]
                val ti = im[i]
                re[i] = re[j]
                im[i] = im[j]
                re[j] = tr
                im[j] = ti
            }
        }
        var len = 2
        while (len <= n) {
            val ang = -2.0 * PI / len
            val wLenRe = cos(ang)
            val wLenIm = sin(ang)
            var i = 0
            while (i < n) {
                var wRe = 1.0
                var wIm = 0.0
                for (k in 0 until len / 2) {
                    val uRe = re[i + k]
                    val uIm = im[i + k]
                    val vRe = re[i + k + len / 2] * wRe - im[i + k + len / 2] * wIm
                    val vIm = re[i + k + len / 2] * wIm + im[i + k + len / 2] * wRe
                    re[i + k] = uRe + vRe
                    im[i + k] = uIm + vIm
                    re[i + k + len / 2] = uRe - vRe
                    im[i + k + len / 2] = uIm - vIm
                    val nextWRe = wRe * wLenRe - wIm * wLenIm
                    wIm = wRe * wLenIm + wIm * wLenRe
                    wRe = nextWRe
                }
                i += len
            }
            len = len shl 1
        }
    }

    private class FakeSettings(
        override val replayGainMode: ReplayGainMode,
        preventClip: Boolean,
        override var replayGainPreAmp: ReplayGainPreAmp = ReplayGainPreAmp(0f, 0f),
    ) : PlaybackSettings {
        private var preventClipState: Boolean = preventClip
        override val replayGainPreventClipping: Boolean
            get() = preventClipState
        override val barAction = ActionMode.NEXT
        override val headsetAutoplay = false
        override val playInListWith = PlaySong.FromAll
        override val inParentPlaybackMode: PlaySong? = null
        override val keepShuffle = true
        override val rewindWithPrev = true
        override val pauseOnRepeat = false
        override val rememberPause = false
        override val exitOnTaskRemoval = false
        override val floatOutput = true
        override val usbBitPerfect = false
        override fun setReplayGainPreventClipping(enabled: Boolean) {
            preventClipState = enabled
        }
        override fun migrate() {}
        override fun registerListener(listener: PlaybackSettings.Listener) {}
        override fun unregisterListener(listener: PlaybackSettings.Listener) {}
    }

    private class FakeStateManager(override var currentSong: Song?) : PlaybackStateManager {
        override val progression: Progression get() = error("unused")
        override val repeatMode = RepeatMode.NONE
        override val queue: List<Song> get() = listOfNotNull(currentSong)
        override val index = 0
        override val isShuffled = false
        override val parent: MusicParent? = null
        override val isClassicalShuffleLocked = false
        override val currentAudioSessionId: Int? = null
        override fun addListener(listener: PlaybackStateManager.Listener) {}
        override fun removeListener(listener: PlaybackStateManager.Listener) {}
        override fun registerStateHolder(stateHolder: PlaybackStateHolder) {}
        override fun unregisterStateHolder(stateHolder: PlaybackStateHolder) {}
        override fun play(command: PlaybackCommand) {}
        override fun next() {}
        override fun prev() {}
        override fun goto(index: Int) {}
        override fun playNext(songs: List<Song>) {}
        override fun addToQueue(songs: List<Song>) {}
        override fun moveQueueItem(src: Int, dst: Int) {}
        override fun removeQueueItem(at: Int) {}
        override fun playing(playing: Boolean) {}
        override fun seekTo(positionMs: Long) {}
        override fun repeatMode(repeatMode: RepeatMode) {}
        override fun shuffled(shuffled: Boolean) {}
        override fun playDeferred(action: com.shawnshi.tonewise.playback.state.DeferredPlayback) {}
        override fun requestAction(stateHolder: PlaybackStateHolder) {}
        override fun ack(stateHolder: PlaybackStateHolder, ack: com.shawnshi.tonewise.playback.state.StateAck) {}
        override fun endSession() {}
        override fun toSavedState(): PlaybackStateManager.SavedState? = null
        override fun applySavedState(savedState: PlaybackStateManager.SavedState, destructive: Boolean) {}
    }

    private class FakeSong(override val replayGainAdjustment: ReplayGainAdjustment) : Song {
        override val uid: Music.UID get() = error("unused")
        override val name: Name.Known = org.oxycblt.musikr.tag.interpret.Naming.simple().name("Test", null)
        override val track: Int? = null
        override val disc: Disc? = null
        override val date: Date? = null
        override val uri: Uri get() = error("unused")
        override val path: Path get() = error("unused")
        override val format: Format get() = error("unused")
        override val size: Long = 0L
        override val durationMs: Long = 10_000L
        override val bitrateKbps: Int = 1000
        override val sampleRateHz: Int = 44100
        override val modifiedMs: Long = 0L
        override val addedMs: Long = 0L
        override val cover: Cover? = null
        override val album: Album get() = error("unused")
        override val artists: List<Artist> = emptyList()
        override val genres: List<Genre> = emptyList()
        override val composers: List<String> = emptyList()
        override val conductors: List<String> = emptyList()
    }
}

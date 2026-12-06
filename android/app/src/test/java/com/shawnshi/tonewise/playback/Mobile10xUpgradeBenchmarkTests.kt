/*
 * Copyright (c) 2026 Tonewise Project
 * Mobile10xUpgradeBenchmarkTests.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.util.UnstableApi
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.dsp.BiquadBand
import com.shawnshi.tonewise.playback.dsp.BiquadFilter64
import com.shawnshi.tonewise.playback.dsp.BiquadType
import com.shawnshi.tonewise.playback.dsp.DspChainConfig
import com.shawnshi.tonewise.playback.dsp.DspConfigSource
import com.shawnshi.tonewise.playback.dsp.DspPresetId
import com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine
import com.shawnshi.tonewise.playback.dsp.TpdfDitherProcessor
import com.shawnshi.tonewise.playback.dsp.softLimitSample
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.playback.state.DeferredPlayback
import com.shawnshi.tonewise.playback.state.PlaybackCommand
import com.shawnshi.tonewise.playback.state.PlaybackStateHolder
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import com.shawnshi.tonewise.playback.state.Progression
import com.shawnshi.tonewise.playback.state.RepeatMode
import com.shawnshi.tonewise.playback.state.StateAck
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.round
import kotlin.math.sin
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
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
import org.oxycblt.musikr.fs.Format
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.tag.Date
import org.oxycblt.musikr.tag.Disc
import org.oxycblt.musikr.tag.Name
import org.oxycblt.musikr.tag.ReplayGainAdjustment

@OptIn(UnstableApi::class)
class Mobile10xUpgradeBenchmarkTests {
    @Test
    fun dspTruePeakLimiter_catchesInterSamplePeaks_andKeeps097KneeTransparent() {
        val ceiling = 10.0.pow(-0.2 / 20.0) // ~0.9772
        val clean = 0.90 // below 0.97 * ceiling (~0.9479)
        assertEquals(clean, softLimitSample(clean, ceiling), 1e-12)
        assertTrue(softLimitSample(1.8, ceiling) <= ceiling)

        // Fs/4 sine at 45° phase with +2.0 dB gain: sample values are ±0.8902 (< ceiling),
        // while analog inter-sample True Peak is +2.0 dBTP (1.2589 > ceiling).
        val frames = 1024
        val buf = DoubleArray(frames * 2)
        for (f in 0 until frames) {
            val s = sin(PI * 0.5 * f + PI * 0.25)
            buf[f * 2] = s
            buf[f * 2 + 1] = s
        }

        val engine =
            TonewiseDspEngine().apply {
                configure(48000, 2)
                updateConfig(
                    DspChainConfig(
                        presetId = DspPresetId.CUSTOM,
                        enabled = true,
                        preampDb = 0.0,
                        bands = emptyList(),
                        limiterEnabled = true,
                        limiterCeilingDb = -0.2,
                    )
                )
            }
        engine.processInterleaved(buf, frames, replayGainDb = 2.0)

        var steadyMaxSample = 0.0
        for (f in 400 until 950) {
            val a = abs(buf[f * 2])
            if (a > steadyMaxSample) steadyMaxSample = a
        }
        assertTrue(
            "Expected 4x True Peak limiter to attenuate +2 dBTP ISP below 0.75, got $steadyMaxSample",
            steadyMaxSample < 0.75,
        )

        val telemetry = engine.readAndResetTelemetry()
        assertTrue("Expected Peak True Peak <= 0.1 dBTP, got ${telemetry.peakTruePeakDb}", telemetry.peakTruePeakDb <= 0.1)
        assertTrue("Expected active limiter gain reduction < -0.5 dB, got ${telemetry.limiterGrDb}", telemetry.limiterGrDb < -0.5)
    }

    @Test
    fun tpdfDither16BitNoiseShaping_reducesAudibleBandNoise_andResistsNaN() {
        val n = 4096
        val flat =
            TpdfDitherProcessor(deterministicSeed = 42).apply {
                isEnabled = true
                targetBitDepth = 16
                noiseShapingEnabled = false
            }
        val shaped =
            TpdfDitherProcessor(deterministicSeed = 42).apply {
                isEnabled = true
                targetBitDepth = 16
                noiseShapingEnabled = true
            }
        assertFalse(flat.isNoiseShapingActive)
        assertTrue(shaped.isNoiseShapingActive)

        val flatOut = DoubleArray(n)
        val shapedOut = DoubleArray(n)
        val scale16 = 32768.0
        for (i in 0 until n) {
            val x = 0.001 * sin(2.0 * PI * 93.0 * i / n)
            flatOut[i] = round(flat.processSample(x, 0) * scale16) / scale16
            shapedOut[i] = round(shaped.processSample(x, 0) * scale16) / scale16
        }

        val flatBand = measureBandPower(flatOut, 100, 360)
        val shapedBand = measureBandPower(shapedOut, 100, 360)
        val reductionDb = 10.0 * log10(flatBand / shapedBand.coerceAtLeast(1e-20))
        assertTrue("Expected >= 6 dB 1–4 kHz noise reduction, got $reductionDb dB", reductionDb >= 6.0)

        // NaN guard: must not poison subsequent samples in channel 0 or affect channel 1
        val afterNan = shaped.processSample(Double.NaN, 0)
        assertTrue(afterNan.isFinite())
        val recovered = shaped.processSample(0.25, 0)
        assertTrue(recovered.isFinite() && recovered in 0.24..0.26)

        shaped.targetBitDepth = 24
        assertFalse(shaped.isNoiseShapingActive)
    }

    private fun measureBandPower(samples: DoubleArray, startBin: Int, endBin: Int): Double {
        val n = samples.size
        var total = 0.0
        for (k in startBin..endBin step 4) {
            var re = 0.0
            var im = 0.0
            val w = 2.0 * PI * k / n
            for (i in 0 until n) {
                re += samples[i] * cos(w * i)
                im -= samples[i] * sin(w * i)
            }
            total += (re * re + im * im) / (n.toDouble() * n)
        }
        return total
    }

    @Test
    fun biquadAndCrossfeed_denormalFlushAndSmoothTogglePreventClicks() {
        val biquad =
            BiquadFilter64(
                BiquadBand(BiquadType.PEAKING, 1000.0, 6.0, 4.0, enabled = true),
                sampleRateHz = 48000,
                channels = 2,
            )
        biquad.processSample(1.0, 0)
        var last = 1.0
        for (i in 0 until 120_000) {
            last = biquad.processSample(0.0, 0)
        }
        assertEquals(0.0, last, 0.0)

        val engine =
            TonewiseDspEngine().apply {
                configure(48000, 2)
                updateConfig(DspChainConfig(enabled = true, crossfeedEnabled = false, limiterEnabled = false))
            }
        val blockA = DoubleArray(512 * 2) { idx -> if (idx % 2 == 0) 0.5 else 0.0 }
        engine.processInterleaved(blockA, 512, 0.0)
        val beforeR = blockA[(511 * 2) + 1]

        // Enable crossfeed mid-stream: R channel must ramp gently rather than jumping hard on sample 0
        engine.updateConfig(DspChainConfig(enabled = true, crossfeedEnabled = true, limiterEnabled = false))
        val blockB = DoubleArray(1024 * 2) { idx -> if (idx % 2 == 0) 0.5 else 0.0 }
        engine.processInterleaved(blockB, 1024, 0.0)
        val step0R = abs(blockB[1] - beforeR)
        assertTrue("Expected smooth crossfeed onset without click, step0R=$step0R", step0R < 0.02)
        assertTrue("Expected crossfeed R channel settled signal", abs(blockB[(1023 * 2) + 1]) > 0.05)

        val snap = engine.readAndResetTelemetry()
        assertTrue("Expected fast/non-limiter telemetry peak > -10 dBFS, got ${snap.peakTruePeakDb}", snap.peakTruePeakDb > -10.0)
    }

    @Test
    fun replayGainProcessor_seekMicroFadeIn_and16BitDitherQuantizationWorkCleanly() {
        val cfg = DspChainConfig(enabled = true, noiseShapingEnabled = true, limiterEnabled = false)
        val song = LocalFakeSong(ReplayGainAdjustment(track = -3.0f, album = null))
        val processor =
            ReplayGainAudioProcessor(
                LocalFakePlaybackManager(song),
                LocalFakeSettings(ReplayGainMode.TRACK),
                object : DspConfigSource {
                    override val config: StateFlow<DspChainConfig> = MutableStateFlow(cfg)
                },
            ).apply { onIndexMoved(0) }

        processor.configure(AudioProcessor.AudioFormat(48000, 1, C.ENCODING_PCM_16BIT))
        processor.flush()

        // Steady block before seek
        val frames = 1024
        val steadyIn = ByteBuffer.allocateDirect(frames * 2).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until frames) steadyIn.putShort(20000)
        steadyIn.flip()
        processor.queueInput(steadyIn)

        // Trigger explicit seek micro fade-in BEFORE flush() (matches ExoPlaybackStateHolder.seekTo)
        processor.requestSmoothFadeIn()
        processor.flush()
        val seekIn = ByteBuffer.allocateDirect(frames * 2).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until frames) seekIn.putShort(20000)
        seekIn.flip()
        processor.queueInput(seekIn)
        val out = processor.output.order(ByteOrder.LITTLE_ENDIAN)
        val firstSample = abs(out.getShort().toInt())
        var endSample = 0
        for (i in 1 until frames) {
            endSample = abs(out.getShort().toInt())
        }
        assertTrue("Expected near-zero fade-in start (< 1500), got $firstSample", firstSample < 1500)
        assertTrue("Expected recovered amplitude after 10ms (> 10000), got $endSample", endSample > 10000)
    }

    @Test
    fun replayGainProcessor_floatStereoPath_sanitizesNonFiniteAndTracksTelemetry() {
        val cfg =
            DspChainConfig(
                enabled = true,
                preampDb = -1.5,
                bands = listOf(BiquadBand(BiquadType.PEAKING, 1000.0, 2.0, 1.0, enabled = true)),
                limiterEnabled = true,
                limiterCeilingDb = -0.2,
                noiseShapingEnabled = true,
            )
        val song = LocalFakeSong(ReplayGainAdjustment(track = -1.0f, album = null))
        val processor =
            ReplayGainAudioProcessor(
                LocalFakePlaybackManager(song),
                LocalFakeSettings(ReplayGainMode.TRACK),
                object : DspConfigSource {
                    override val config: StateFlow<DspChainConfig> = MutableStateFlow(cfg)
                },
            ).apply { onIndexMoved(0) }

        processor.configure(AudioProcessor.AudioFormat(48000, 2, C.ENCODING_PCM_FLOAT))
        processor.requestSmoothFadeIn()
        processor.flush()

        val frames = 1024
        val floatIn = ByteBuffer.allocateDirect(frames * 2 * 4).order(ByteOrder.LITTLE_ENDIAN)
        for (f in 0 until frames) {
            if (f < 2) {
                floatIn.putFloat(Float.NaN)
                floatIn.putFloat(Float.POSITIVE_INFINITY)
            } else {
                val s = (0.4 * sin(2.0 * PI * 440.0 * f / 48000.0)).toFloat()
                floatIn.putFloat(s)
                floatIn.putFloat(-s)
            }
        }
        floatIn.flip()
        processor.queueInput(floatIn)

        val out = processor.output.order(ByteOrder.LITTLE_ENDIAN)
        var maxTail = 0f
        for (f in 0 until frames) {
            val l = out.getFloat()
            val r = out.getFloat()
            assertTrue("Expected finite L sample at frame $f, got $l", l.isFinite())
            assertTrue("Expected finite R sample at frame $f, got $r", r.isFinite())
            if (f >= 700) {
                maxTail = maxOf(maxTail, abs(l), abs(r))
            }
        }
        assertTrue("Expected recovered finite stereo audio in tail (> 0.1), got $maxTail", maxTail > 0.1f)

        val telemetry = processor.readAndResetTelemetry()
        assertTrue(telemetry.peakTruePeakDb.isFinite() && telemetry.peakTruePeakDb > -30.0)
        assertTrue(telemetry.limiterGrDb.isFinite() && telemetry.limiterGrDb <= 0.0)

        val signalState = SignalPathState(peakTruePeakDb = telemetry.peakTruePeakDb, limiterGrDb = telemetry.limiterGrDb, underrunCount = 0L)
        assertEquals(telemetry.peakTruePeakDb, signalState.peakTruePeakDb, 1e-6)
        assertEquals(0L, signalState.underrunCount)
    }

    @Test
    fun mobile10xUiUxContracts_holdAcrossAllUpgradedComponents() {
        val repoRoot = findRepoRoot()

        val vinyl = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/VinylTurntableView.kt").readText()
        assertTrue(vinyl.contains("onTogglePlayPause"))
        assertTrue(vinyl.contains("onSingleTapConfirmed"))
        assertTrue(vinyl.contains("angularVelocityDegPerSec"))
        assertTrue(vinyl.contains("fun setTrackProgress("))
        assertTrue(vinyl.contains("OvershootInterpolator"))
        assertTrue(vinyl.contains("labelCrossfadeAlpha"))

        val mosaic = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/ZuneMosaicBackdropView.kt").readText()
        assertTrue(mosaic.contains("ambientSecondaryPaint"))
        assertTrue(mosaic.contains("hsl[0] + 28f"))

        val panel = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt").readText()
        assertTrue(panel.contains("b.playbackActionDsp?.setBackgroundResource(bgRes)"))
        assertTrue(panel.contains("setTrackProgress"))
        assertFalse(panel.contains("4×TP"))
        assertTrue(panel.contains("b.playbackBitPerfectBadge?.isVisible = state.dspBypassed"))

        val bar = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackBarFragment.kt").readText()
        assertTrue(bar.contains("setSwipeVisualOffset"))
        assertTrue(bar.contains("requestDisallowInterceptTouchEvent(true)"))
        assertTrue(bar.contains("suppressNextClick"))
        assertTrue(bar.contains("MotionEvent.ACTION_CANCEL"))

        val signalDialog = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/audio/SignalPathDialog.kt").readText()
        assertTrue(signalDialog.contains("AudioHealthAuditCard"))
        assertTrue(signalDialog.contains("lbl_signal_health_title"))
        assertTrue(signalDialog.contains("isDarkSurface"))
        assertTrue(signalDialog.contains("0xFF046C4E"))

        val dspDialog = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt").readText()
        assertTrue(dspDialog.contains("lbl_dsp_limiter_ceiling"))
        assertTrue(dspDialog.contains("lbl_dsp_noise_shaping"))
        assertTrue(dspDialog.contains("48.dp"))
        assertTrue(dspDialog.contains("progressBarRangeInfo"))

        val panorama = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/ZunePanoramaHeaderView.kt").readText()
        assertTrue(panorama.contains("LAYOUT_DIRECTION_RTL"))

        val slider = File(repoRoot, "android/app/src/main/java/com/google/android/material/slider/WavySlider.kt").readText()
        assertTrue(slider.contains("LAYOUT_DIRECTION_RTL"))

        val hub = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/collection/CollectionHubFragment.kt").readText()
        assertTrue(hub.contains("canScrollHorizontally"))

        val quickplay = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt").readText()
        assertTrue(quickplay.contains("LocalLayoutDirection"))
    }

    private fun findRepoRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "protocol/schemas/manifest.sql").isFile && File(dir, "android").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        error("Could not locate repo root")
    }

    private class LocalFakeSettings(override val replayGainMode: ReplayGainMode) : PlaybackSettings {
        override val barAction = ActionMode.NEXT
        override var replayGainPreAmp = ReplayGainPreAmp(0f, 0f)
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
        override fun setUsbBitPerfect(enabled: Boolean) {}
        override fun migrate() {}
        override fun registerListener(listener: PlaybackSettings.Listener) {}
        override fun unregisterListener(listener: PlaybackSettings.Listener) {}
    }

    private class LocalFakePlaybackManager(override var currentSong: Song?) : PlaybackStateManager {
        override val parent: MusicParent? = null
        override val progression: Progression get() = error("unused")
        override val repeatMode = RepeatMode.NONE
        override val isShuffled = false
        override val queue: List<Song> get() = listOfNotNull(currentSong)
        override val index = 0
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
        override fun playDeferred(action: DeferredPlayback) {}
        override fun requestAction(stateHolder: PlaybackStateHolder) {}
        override fun ack(stateHolder: PlaybackStateHolder, ack: StateAck) {}
        override fun endSession() {}
        override fun toSavedState(): PlaybackStateManager.SavedState? = null
        override fun applySavedState(savedState: PlaybackStateManager.SavedState, destructive: Boolean) {}
    }

    private class LocalFakeSong(override val replayGainAdjustment: ReplayGainAdjustment) : Song {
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
        override val sampleRateHz: Int = 48000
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

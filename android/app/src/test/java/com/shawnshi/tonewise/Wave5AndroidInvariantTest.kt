package com.shawnshi.tonewise

import android.net.Uri
import com.shawnshi.tonewise.home.quickplay.QuickplayAggregator
import com.shawnshi.tonewise.home.quickplay.QuickplayTrackCandidate
import com.shawnshi.tonewise.music.ClassicalWorkKey
import com.shawnshi.tonewise.playback.dsp.AutoEqResolverBridge
import com.shawnshi.tonewise.playback.dsp.BiquadBand
import com.shawnshi.tonewise.playback.dsp.BiquadFilter64
import com.shawnshi.tonewise.playback.dsp.BiquadType
import com.shawnshi.tonewise.playback.dsp.DspChainConfig
import com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine
import com.shawnshi.tonewise.playback.dsp.softLimitSample
import com.shawnshi.tonewise.playback.service.WorkShuffleOrder
import com.shawnshi.tonewise.playback.sleep.SleepTimerController
import com.shawnshi.tonewise.playback.sleep.SleepTimerMode
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.AutoDjTrackCandidate
import com.shawnshi.tonewise.sync.ManagedSyncStorage
import com.shawnshi.tonewise.sync.SessionSlotStore
import java.io.File
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import kotlin.random.Random
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.core.TonewiseCore
import org.oxycblt.musikr.covers.Cover
import org.oxycblt.musikr.covers.CoverCollection
import org.oxycblt.musikr.fs.Format
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.tag.Date
import org.oxycblt.musikr.tag.Disc
import org.oxycblt.musikr.tag.Name
import org.oxycblt.musikr.tag.ReleaseType
import org.oxycblt.musikr.tag.ReplayGainAdjustment
import org.oxycblt.musikr.tag.interpret.Naming

class Wave5AndroidInvariantTest {
    private class FakeAlbum(title: String) : Album {
        override val uid: Music.UID =
            requireNotNull(Music.UID.fromString("uaa${UUID.nameUUIDFromBytes(title.toByteArray())}"))
        override val name: Name = Naming.simple().name(title, null)
        override val songs: Collection<Song> = emptyList()
        override val dates: Date.Range? = null
        override val releaseType: ReleaseType = ReleaseType.Album(null)
        override val covers: CoverCollection = CoverCollection.from(emptyList())
        override val durationMs: Long = 0L
        override val addedMs: Long = 0L
        override val artists: List<Artist> = emptyList()
    }

    private class FakeSong(
        override val album: Album,
        override val workName: String?,
        override val movementName: String?,
        override val movementNumber: Int?,
        override val track: Int?,
        rawTitleOverride: String? = null,
        private val composersList: List<String> = emptyList(),
        private val conductorsList: List<String> = emptyList(),
    ) : Song {
        override val uid: Music.UID =
            requireNotNull(
                Music.UID.fromString(
                    "uas${UUID.nameUUIDFromBytes("${album.uid}:$workName:$movementName:$track:$rawTitleOverride".toByteArray())}"
                )
            )
        override val name: Name.Known =
            Naming.simple().name(rawTitleOverride ?: movementName ?: workName ?: "Track", null)
        override val disc: Disc? = Disc(1, null)
        override val date: Date? = null
        override val uri: Uri get() = error("unused")
        override val path: Path get() = error("unused")
        override val format: Format get() = error("unused")
        override val size: Long = 0L
        override val durationMs: Long = 180_000L
        override val bitrateKbps: Int = 1000
        override val sampleRateHz: Int = 44100
        override val replayGainAdjustment = ReplayGainAdjustment(null, null)
        override val modifiedMs: Long = 0L
        override val addedMs: Long = 0L
        override val cover: Cover? = null
        override val artists: List<Artist> = emptyList()
        override val genres: List<Genre> = emptyList()
        override val composers: List<String> = composersList
        override val conductors: List<String> = conductorsList
    }

    private fun tryLoadNativeLib(): Boolean {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            val dll = File(dir, "core/target/release/tonewise_core.dll")
            val so = File(dir, "core/target/release/libtonewise_core.so")
            val chosen =
                when {
                    dll.isFile -> dll
                    so.isFile -> so
                    else -> null
                }
            if (chosen != null) {
                TonewiseCore.loadNativeFromPath(chosen.absolutePath)
                return true
            }
            dir = dir.parentFile
        }
        return false
    }

    @Test
    fun tonewiseDspEngine_guardsNonFiniteSoftLimiterApoCascadedPeakAndMonoRightRamp() {
        assertEquals(0.0, softLimitSample(Double.NaN, 0.98), 0.0)
        assertEquals(0.98, softLimitSample(Double.POSITIVE_INFINITY, 0.98), 1e-12)
        assertEquals(-0.98, softLimitSample(Double.NEGATIVE_INFINITY, 0.98), 1e-12)

        val apoCfg =
            TonewiseDspEngine.parseEqualizerApo(
                """
                Preamp: NaN dB
                Filter: ON PK Fc NaN Hz Gain 3.0 dB Q 1.0
                Filter: ON PK Fc 1000 Hz Gain NaN dB Q 1.0
                Filter: ON PK Fc 1000 Hz Gain 3.0 dB Q Infinity
                Filter: ON PK Fc 500 Hz Gain 4.0 dB Q 1.2
                """.trimIndent()
            )
        assertEquals(0.0, apoCfg.preampDb, 1e-9)
        assertEquals(1, apoCfg.bands.size)
        assertEquals(500.0, apoCfg.bands[0].freqHz, 1e-6)

        // Cascaded peak boost across two overlapping +6 dB bands yields ~12 dB attenuation, not 6 dB
        val stackedCfg =
            DspChainConfig(
                enabled = true,
                bands =
                    listOf(
                        BiquadBand(BiquadType.PEAKING, freqHz = 100.0, gainDb = 6.0, q = 1.0, enabled = true),
                        BiquadBand(BiquadType.PEAKING, freqHz = 100.0, gainDb = 6.0, q = 1.0, enabled = true),
                    ),
            )
        val effDb = TonewiseDspEngine.computeEffectivePreampDb(stackedCfg, 0.0)
        assertTrue("Expected ~ -12.0 dB cascaded attenuation, got $effDb", effDb < -11.5 && effDb > -12.5)

        // Resonant LP contributes positive peak boost
        val resLp =
            DspChainConfig(
                enabled = true,
                bands = listOf(BiquadBand(BiquadType.LOW_PASS, freqHz = 2000.0, gainDb = 0.0, q = 5.0, enabled = true)),
            )
        assertTrue(TonewiseDspEngine.computeCascadedPeakBoostDb(resLp.bands, 48000) > 10.0)

        // Disabling EQ keeps limiter delay buffer alive for clickless drain until explicit resetState()
        val eng = TonewiseDspEngine().apply {
            configure(48000, 2)
            updateConfig(DspChainConfig(enabled = true, limiterEnabled = true))
        }
        eng.processInterleaved(DoubleArray(64) { 0.2 }, 32, 0.0)
        assertTrue(eng.pendingLimiterFrames() > 0)
        eng.updateConfig(DspChainConfig(enabled = false, limiterEnabled = true))
        assertTrue(eng.pendingLimiterFrames() > 0)
        eng.resetState()
        assertEquals(0, eng.pendingLimiterFrames())

        // Mono CHANNEL_RIGHT filter settles isSteadyIdentity rather than hanging mid-ramp
        val monoRight =
            BiquadFilter64(
                BiquadBand(BiquadType.PEAKING, freqHz = 1000.0, gainDb = 6.0, q = 1.0, enabled = true, channelMask = BiquadBand.CHANNEL_RIGHT),
                sampleRateHz = 48000,
                channels = 1,
            )
        monoRight.updateCoefficients(
            BiquadBand(BiquadType.PEAKING, freqHz = 1000.0, gainDb = 0.0, q = 1.0, enabled = true, channelMask = BiquadBand.CHANNEL_RIGHT),
            48000,
        )
        assertFalse(monoRight.isSteadyIdentity)
        repeat(4800) { monoRight.processSample(0.1, 0) }
        assertTrue(monoRight.isSteadyIdentity)

        // Balance settles back to unity when EQ disables
        val balEng = TonewiseDspEngine().apply {
            configure(48000, 2)
            updateConfig(DspChainConfig(enabled = true, balanceDb = -6.0, limiterEnabled = false))
        }
        balEng.processInterleaved(DoubleArray(200) { 0.5 }, 100, 0.0)
        balEng.updateConfig(DspChainConfig(enabled = false, balanceDb = -6.0, limiterEnabled = false))
        val settleBuf = DoubleArray(4800 * 2) { 0.5 }
        balEng.processInterleaved(settleBuf, 4800, 0.0)
        assertEquals(0.5, settleBuf[settleBuf.lastIndex - 1], 1e-3)
        assertEquals(0.5, settleBuf[settleBuf.lastIndex], 1e-3)
    }

    @Test
    fun autoEqComposeDsp_preservesPerBandChannelMask() {
        val devBands =
            listOf(
                BiquadBand(BiquadType.PEAKING, 120.0, 3.0, 1.0, enabled = true, channelMask = BiquadBand.CHANNEL_LEFT)
            )
        val contentBands =
            listOf(
                BiquadBand(BiquadType.PEAKING, 2500.0, -2.0, 1.2, enabled = true, channelMask = BiquadBand.CHANNEL_RIGHT)
            )
        val (_, composed) = AutoEqResolverBridge.composeDsp(0.0, devBands, 0.0, contentBands)
        assertEquals(2, composed.size)
        assertEquals(BiquadBand.CHANNEL_LEFT, composed[0].channelMask)
        assertEquals(BiquadBand.CHANNEL_RIGHT, composed[1].channelMask)
    }

    @Test
    fun classicalWorkKey_andWorkShuffle_groupBothExplicitMovementSuffixesAndImplicitWorks() {
        val album = FakeAlbum("Beethoven")
        val exp1 = FakeSong(album, "Symphony No. 5: I. Allegro", "I. Allegro", 1, 1)
        val exp2 = FakeSong(album, "Symphony No. 5: II. Andante", "II. Andante", 2, 2)
        val k1 = ClassicalWorkKey.workBlockKey(exp1)
        val k2 = ClassicalWorkKey.workBlockKey(exp2)
        assertNotNull(k1)
        assertEquals(k1, k2)

        val imp2 =
            FakeSong(
                album = album,
                workName = null,
                movementName = null,
                movementNumber = null,
                track = 2,
                rawTitleOverride = "Symphony No. 9: II. Molto vivace",
                composersList = listOf("Ludwig van Beethoven"),
            )
        val imp1 =
            FakeSong(
                album = album,
                workName = null,
                movementName = null,
                movementNumber = null,
                track = 1,
                rawTitleOverride = "Symphony No. 9: I. Allegro ma non troppo",
                composersList = listOf("Ludwig van Beethoven"),
            )
        val other = FakeSong(album, null, null, null, 3, rawTitleOverride = "Overture Op. 62", composersList = listOf("Ludwig van Beethoven"))
        val songs = listOf(imp2, other, imp1)
        val order = WorkShuffleOrder.createWorkAwareOrder(songs, startIndex = 0, random = Random(123))
        val symPositions = order.toList().mapIndexedNotNull { pos, idx -> if (songs[idx].uid == imp1.uid || songs[idx].uid == imp2.uid) pos else null }
        assertEquals(2, symPositions.size)
        assertEquals(1, symPositions[1] - symPositions[0])
        assertEquals(imp1.uid, songs[order[symPositions[0]]].uid)
        assertEquals(imp2.uid, songs[order[symPositions[1]]].uid)
    }

    @Test
    fun autoDjEngine_mapsAllFiveSsotMoodClusterIdsDeterministically() {
        val bright = AutoDjTrackCandidate("u1", "Joy", "A1", 1, 5, 118.0, "Fast", "high", "vocal", listOf("pop"), listOf("bright_joyful"))
        val calm = AutoDjTrackCandidate("u2", "Calm", "A2", 1, 5, 118.0, "Slow", "low", "instrumental", listOf("relax"), listOf("calm_relaxed"))
        val deep = AutoDjTrackCandidate("u3", "Deep", "A3", 1, 5, 118.0, "Slow", "low", "instrumental", listOf("focus"), listOf("deep_introspective"))
        val warm = AutoDjTrackCandidate("u4", "Warm", "A4", 1, 5, 118.0, "Moderate", "medium", "vocal", listOf("relax"), listOf("warm_romantic"))
        val tense = AutoDjTrackCandidate("u5", "Tense", "A5", 1, 5, 118.0, "Fast", "high", "instrumental", listOf("energy"), listOf("high_tension"))

        val res = AutoDjEngine.generate(listOf(bright, calm, deep, warm, tense), hourOfDay = 10, targetCount = 5)
        assertEquals(5, res.orderedTrackUids.toSet().size)
    }

    @Test
    fun quickplayAggregator_excludesMixedAlbumWithRecentTrackFromRediscovery() {
        val dayMs = 86_400_000L
        val now = 200L * dayMs
        val candidates =
            listOf(
                QuickplayTrackCandidate("s1", "Track 1 (Old)", "Art", "albMixed", "Mixed Album", 10L, 4, now - 120L * dayMs),
                QuickplayTrackCandidate("s2", "Track 2 (Recent)", "Art", "albMixed", "Mixed Album", 10L, 6, now - 2L * dayMs),
                QuickplayTrackCandidate("s3", "Track Old", "Art2", "albOld", "Dusty Album", 10L, 4, now - 130L * dayMs),
            )
        val sections = QuickplayAggregator.computeSections(candidates, nowMs = now, limit = 12)
        assertEquals(listOf("albOld"), sections.rediscovery.map { it.albumUid })
    }

    @Test
    fun sleepTimerController_resetsFadeGainToOneOnExpiryOff() {
        var now = 1_000_000L
        val controller = SleepTimerController { now }
        controller.setCountdown(1)
        now += 65_000L
        var settled = false
        for (i in 0 until 20) {
            val st = controller.state.value
            if (st.mode == SleepTimerMode.OFF && st.expiredEpochMs > 0L) {
                settled = true
                assertEquals(1f, st.fadeGain, 1e-6f)
                break
            }
            Thread.sleep(100L)
        }
        assertTrue("Expected countdown to expire cleanly", settled)
    }

    @Test
    fun sessionSlotStore_parseSlots_filtersOutOfRangeAndClampsNegatives() {
        assumeTrue("Native library required for TonewiseCore.parseJson", tryLoadNativeLib())
        val parsed =
            SessionSlotStore.parseSlots(
                """
                [
                  {"slot_index":0,"name":"Bad0","queue_track_uids":["u1"],"current_index":0,"position_ms":0},
                  {"slot_index":6,"name":"Bad6","queue_track_uids":["u2"],"current_index":0,"position_ms":0},
                  {"slot_index":2,"name":"Valid","queue_track_uids":["u3"],"current_index":-5,"position_ms":-100}
                ]
                """.trimIndent()
            )
        assertEquals(1, parsed.size)
        assertEquals(2, parsed[0].slotIndex)
        assertEquals(0, parsed[0].currentIndex)
        assertEquals(0L, parsed[0].positionMs)
    }

    @Test
    fun safPathCache_concurrentMutationsDoNotThrow() {
        val cache = ManagedSyncStorage.SafPathCache()
        val threads = 6
        val latch = CountDownLatch(threads)
        val err = AtomicReference<Throwable?>(null)
        for (t in 0 until threads) {
            Thread {
                try {
                    for (i in 0 until 250) {
                        val parent = "dir${i % 8}"
                        val name = "f${i % 16}.flac"
                        when ((i + t) % 5) {
                            0 -> cache.putDir("tree", parent, mapOf(name to ManagedSyncStorage.SafChildInfo("id$i", false, 100L, 1L)))
                            1 -> cache.putEntry("tree", parent, name, ManagedSyncStorage.SafChildInfo("id$i", false, 100L, 1L))
                            2 -> cache.removeEntry("tree", parent, name)
                            3 -> cache.invalidateDir("tree", parent)
                            4 -> cache.lookup("tree", parent, name)
                        }
                        if (i % 75 == 0) cache.clear()
                    }
                } catch (tr: Throwable) {
                    err.compareAndSet(null, tr)
                } finally {
                    latch.countDown()
                }
            }.start()
        }
        assertTrue(latch.await(10, TimeUnit.SECONDS))
        assertNull(err.get())
    }
}

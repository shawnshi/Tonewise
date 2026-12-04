package com.shawnshi.tonewise

import android.app.Application
import android.content.Context
import android.net.Uri
import com.shawnshi.tonewise.home.quickplay.QuickplayAggregator
import com.shawnshi.tonewise.home.quickplay.QuickplayAlbumSummary
import com.shawnshi.tonewise.home.quickplay.QuickplayTrackCandidate
import com.shawnshi.tonewise.playback.dsp.BiquadBand
import com.shawnshi.tonewise.playback.dsp.BiquadType
import com.shawnshi.tonewise.playback.dsp.DspChainConfig
import com.shawnshi.tonewise.playback.dsp.DspPresetId
import com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine
import com.shawnshi.tonewise.search.SearchEngine
import com.shawnshi.tonewise.search.SearchEngineImpl
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.AutoDjTrackCandidate
import java.text.Normalizer
import java.util.UUID
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.pow
import kotlin.math.sin
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.covers.Cover
import org.oxycblt.musikr.covers.CoverCollection
import org.oxycblt.musikr.fs.Components
import org.oxycblt.musikr.fs.Format
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.fs.Volume
import org.oxycblt.musikr.tag.Date
import org.oxycblt.musikr.tag.Disc
import org.oxycblt.musikr.tag.Name
import org.oxycblt.musikr.tag.ReleaseType
import org.oxycblt.musikr.tag.ReplayGainAdjustment
import org.oxycblt.musikr.tag.interpret.Naming

class PerformanceBenchmarksTest {
    @Suppress("UNCHECKED_CAST")
    private fun <T> allocateWithoutConstructor(clazz: Class<T>): T {
        val unsafeField = Class.forName("sun.misc.Unsafe").getDeclaredField("theUnsafe")
        unsafeField.isAccessible = true
        val unsafe = unsafeField.get(null)
        val allocMethod = unsafe.javaClass.getMethod("allocateInstance", Class::class.java)
        return allocMethod.invoke(unsafe, clazz) as T
    }

    private val dummyContext: Context by lazy { allocateWithoutConstructor(Application::class.java) }

    private val dummyVolume =
        object : Volume.Internal {
            override val mediaStoreName: String? = null
            override val components: Components? = null

            override fun resolveName(context: Context): String = "Internal"
        }

    private class BenchAlbum(title: String) : Album {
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

    private inner class BenchSong(
        idx: Int,
        override val album: Album,
        title: String,
        override val workName: String?,
        override val composers: List<String>,
    ) : Song {
        override val uid: Music.UID =
            requireNotNull(Music.UID.fromString("uas${UUID.nameUUIDFromBytes("song-$idx".toByteArray())}"))
        override val name: Name.Known = Naming.simple().name(title, null)
        override val track: Int? = (idx % 12) + 1
        override val disc: Disc? = null
        override val date: Date? = null
        override val movementName: String? = null
        override val uri: Uri
            get() = error("unused")
        override val path: Path = Path(dummyVolume, Components.parseUnix("Music/Bench/Track_$idx.flac"))
        override val format: Format
            get() = error("unused")
        override val size: Long = 32_000_000L
        override val durationMs: Long = 210_000L
        override val bitrateKbps: Int = 1100
        override val sampleRateHz: Int = 44100
        override val replayGainAdjustment = ReplayGainAdjustment(null, null)
        override val modifiedMs: Long = 1_700_000_000_000L
        override val addedMs: Long = 1_700_000_000_000L
        override val cover: Cover? = null
        override val artists: List<Artist> = emptyList()
        override val genres: List<Genre> = emptyList()
        override val conductors: List<String> = emptyList()
    }

    @Test
    fun benchmark_queueUnscramble_arrayDequeVsListAddZero() {
        val n = 10_000
        // Before: MutableList.add(0, elem) -> O(N^2)
        val t0Before = System.nanoTime()
        val naive = ArrayList<Int>(n)
        for (i in 0 until n) {
            naive.add(0, i)
        }
        val beforeMs = (System.nanoTime() - t0Before) / 1_000_000.0

        // After: ArrayDeque.addFirst -> O(N)
        val t0After = System.nanoTime()
        val fast = java.util.ArrayDeque<Int>(n)
        for (i in 0 until n) {
            fast.addFirst(i)
        }
        val fastList = fast.toList()
        val afterMs = (System.nanoTime() - t0After) / 1_000_000.0

        assertEquals(naive, fastList)
        println(
            String.format(
                java.util.Locale.US,
                "[BENCH] queue_unscramble_10k: before_ms=%.2f after_ms=%.2f speedup=%.1fx",
                beforeMs,
                afterMs,
                beforeMs / max(afterMs, 0.01),
            )
        )
    }

    @Test
    fun benchmark_quickplayTopK_priorityQueueVsThreeFullSorts() {
        val nowMs = 1_760_000_000_000L
        val candidates =
            (0 until 10_000).map { i ->
                val albumIdx = i % 1000
                QuickplayTrackCandidate(
                    songUid = "s-$i",
                    title = "Movement $i",
                    artist = "Performer ${i % 80}",
                    albumUid = "a-$albumIdx",
                    albumTitle = "Symphony Vol $albumIdx",
                    addedMs = nowMs - (i * 100_000L),
                    playCount = (i * 7) % 50,
                    lastPlayedMs = if (i % 3 == 0) nowMs - (i * 50_000L) else 0L,
                    coverId = "c-$albumIdx",
                )
            }

        // Before: full 3x N*log(N) sorts over all 1000 albums (per 5 runs)
        val t0Before = System.nanoTime()
        var naiveHistory: List<QuickplayAlbumSummary> = emptyList()
        repeat(10) {
            val best = LinkedHashMap<String, QuickplayTrackCandidate>(1000)
            for (c in candidates) {
                best[c.albumUid] = c
            }
            val summaries =
                best.values.map {
                    QuickplayAlbumSummary(it.albumUid, it.songUid, it.albumTitle, it.artist, maxOf(it.lastPlayedMs, it.addedMs), it.playCount, it.coverId)
                }
            naiveHistory = summaries.filter { it.playCount > 0 }.sortedByDescending { it.timestampMs }.take(12)
            summaries.sortedByDescending { it.timestampMs }.take(12)
            summaries.sortedBy { it.playCount }.take(12)
        }
        val beforeMs = (System.nanoTime() - t0Before) / 1_000_000.0

        // After: production QuickplayAggregator O(N) + bounded PriorityQueue top-K
        QuickplayAggregator.computeSections(candidates, nowMs, limit = 12) // warmup
        val t0After = System.nanoTime()
        var afterResult = QuickplayAggregator.computeSections(candidates, nowMs, limit = 12)
        repeat(9) {
            afterResult = QuickplayAggregator.computeSections(candidates, nowMs, limit = 12)
        }
        val afterMs = (System.nanoTime() - t0After) / 1_000_000.0

        assertEquals(12, afterResult.history.size)
        assertTrue(naiveHistory.isNotEmpty())
        println(
            String.format(
                java.util.Locale.US,
                "[BENCH] quickplay_10k_10x: before_full_sorts_ms=%.2f after_pq_ms=%.2f speedup=%.1fx",
                beforeMs,
                afterMs,
                beforeMs / max(afterMs, 0.01),
            )
        )
    }

    @Test
    fun benchmark_autoDjEngine_5kPool() {
        val candidates =
            (0 until 5_000).map { i ->
                AutoDjTrackCandidate(
                    trackUid = "uid-$i",
                    title = "Track $i",
                    artist = "Artist ${i % 120}",
                    effectivePlayCount = if (i % 5 == 0) 4 else 0,
                    rating = if (i % 7 == 0) 5 else 0,
                    tempoBpm = 80.0 + (i % 80),
                    tempoBucket = null,
                    djEnergy = "medium",
                    djVocals = "instrumental",
                    djScenes = if (i % 2 == 0) listOf("coding") else emptyList(),
                    moods = emptyList(),
                )
            }
        AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 50, randomSeed = 42) // warmup
        val t0 = System.nanoTime()
        val result = AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 50, randomSeed = 42)
        val elapsedMs = (System.nanoTime() - t0) / 1_000_000.0
        assertEquals(50, result.orderedTrackUids.size)
        assertTrue("Expected AutoDJ 5k generation < 200ms, got ${elapsedMs}ms", elapsedMs < 200.0)
        println(
            String.format(
                java.util.Locale.US,
                "[BENCH] autodj_generate_5k: elapsed_ms=%.2f selected=%d",
                elapsedMs,
                result.orderedTrackUids.size,
            )
        )
    }

    @Test
    fun benchmark_searchEngine_5kSongs_20Queries() = runBlocking {
        val albums = (0 until 250).map { BenchAlbum("symphony no. ${(it % 9) + 1} - op.$it") }
        val songs =
            (0 until 5_000).map { i ->
                BenchSong(
                    idx = i,
                    album = albums[i % albums.size],
                    title = if (i % 50 == 0) "Sinfonía Café Opus $i" else "Sonata Movement $i in D Minor",
                    workName = "Symphony No. ${(i % 9) + 1}",
                    composers = listOf(if (i % 3 == 0) "Anton Bruckner" else "Gustav Mahler"),
                )
            }
        val items = SearchEngine.Items(songs = songs)
        val engine = SearchEngineImpl(dummyContext)
        val queries = (0 until 20).map { q -> if (q % 2 == 0) "cafe" else "bruckner" }
        val normRegex = Regex("(\\p{InCombiningDiacriticalMarks}+)|(\\p{Punct})")

        // Before: per-query Normalizer.normalize + regex over all 5k songs
        val t0Before = System.nanoTime()
        var beforeHits = 0
        for (q in queries) {
            for (s in songs) {
                val raw = (s.name as Name.Known).raw
                if (raw.contains(q, ignoreCase = true)) {
                    beforeHits++
                    continue
                }
                val norm = normRegex.replace(Normalizer.normalize(raw, Normalizer.Form.NFKD), "")
                if (norm.contains(q, ignoreCase = true) || s.composers.any { it.contains(q, ignoreCase = true) }) {
                    beforeHits++
                }
            }
        }
        val beforeMs = (System.nanoTime() - t0Before) / 1_000_000.0

        // After: SearchEngineImpl pre-normalized weak-ref cached index
        val firstRes = engine.search(items, "warmup")
        assertTrue(firstRes.songs == null)
        val t0After = System.nanoTime()
        var afterHits = 0
        for (q in queries) {
            afterHits += engine.search(items, q).songs?.size ?: 0
        }
        val afterMs = (System.nanoTime() - t0After) / 1_000_000.0

        assertEquals(beforeHits, afterHits)
        assertTrue(afterHits > 0)
        println(
            String.format(
                java.util.Locale.US,
                "[BENCH] search_5k_20x: before_ms=%.2f after_ms=%.2f speedup=%.1fx hits=%d",
                beforeMs,
                afterMs,
                beforeMs / max(afterMs, 0.01),
                afterHits,
            )
        )
    }

    @Test
    fun benchmark_dspEngine_5Sec48kHzStereoWithPeqCrossfeedAndLimiter() {
        val engine = TonewiseDspEngine()
        val sr = 48_000
        val ch = 2
        engine.configure(sr, ch)
        val cfg =
            DspChainConfig(
                presetId = DspPresetId.CUSTOM,
                enabled = true,
                preampDb = -2.0,
                bands =
                    listOf(
                        BiquadBand(BiquadType.LOW_SHELF, 80.0, 2.5, 0.71, enabled = true),
                        BiquadBand(BiquadType.PEAKING, 1000.0, 3.0, 1.4, enabled = true),
                        BiquadBand(BiquadType.HIGH_SHELF, 8000.0, -1.5, 0.71, enabled = true),
                        BiquadBand(BiquadType.PEAKING, 4000.0, 0.0, 1.0, enabled = true), // identity compacted away
                        BiquadBand(BiquadType.PEAKING, 12000.0, 2.0, 1.0, enabled = false), // disabled compacted away
                    ),
                crossfeedEnabled = true,
                limiterEnabled = true,
                limiterCeilingDb = -0.2,
            )
        engine.updateConfig(cfg)

        val blockFrames = 2048
        val totalFrames = sr * 5 // 5 seconds stereo audio = 240,000 frames
        val template = DoubleArray(blockFrames * ch)
        for (f in 0 until blockFrames) {
            val v = 0.85 * sin(2.0 * PI * 997.0 * f / sr)
            template[f * 2] = v
            template[f * 2 + 1] = v * 0.9
        }
        val buf = template.copyOf()
        engine.processInterleaved(buf, blockFrames, 0.0) // warmup

        val ceiling = 10.0.pow(-0.2 / 20.0)
        var maxOut = 0.0
        val blocks = totalFrames / blockFrames
        val t0 = System.nanoTime()
        repeat(blocks) {
            System.arraycopy(template, 0, buf, 0, buf.size)
            engine.processInterleaved(buf, blockFrames, 0.0)
            for (sample in buf) {
                val a = abs(sample)
                if (a > maxOut) maxOut = a
            }
        }
        val elapsedMs = (System.nanoTime() - t0) / 1_000_000.0
        assertTrue("Limiter peak exceeded ceiling: $maxOut > $ceiling", maxOut <= ceiling + 1e-3)
        assertTrue("Expected 5s 48kHz stereo DSP << 5000ms, got ${elapsedMs}ms", elapsedMs < 1500.0)
        println(
            String.format(
                java.util.Locale.US,
                "[BENCH] dsp_5s_48k_stereo: elapsed_ms=%.2f realtime_ratio=%.1fx peak=%.5f",
                elapsedMs,
                5000.0 / max(elapsedMs, 0.01),
                maxOut,
            )
        )
    }
}

package com.shawnshi.tonewise

import java.io.File
import kotlin.math.pow
import org.junit.Assert.assertTrue
import org.junit.Test

class Ui100xWorldClassTests {
    private fun findAndroidRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "app/src/main/java/com/shawnshi/tonewise/MainFragment.kt").isFile) {
                return dir
            }
            if (File(dir, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt").isFile) {
                return File(dir, "android")
            }
            dir = dir.parentFile
        }
        error("Could not locate android root directory")
    }

    private fun relativeLuminance(rgb: Int): Double {
        fun channel(c: Int): Double {
            val s = c / 255.0
            return if (s <= 0.03928) s / 12.92 else ((s + 0.055) / 1.055).pow(2.4)
        }
        val r = channel((rgb shr 16) and 0xFF)
        val g = channel((rgb shr 8) and 0xFF)
        val b = channel(rgb and 0xFF)
        return 0.2126 * r + 0.7152 * g + 0.0722 * b
    }

    private fun contrastRatio(fg: Int, bg: Int): Double {
        val l1 = relativeLuminance(fg)
        val l2 = relativeLuminance(bg)
        val hi = maxOf(l1, l2)
        val lo = minOf(l1, l2)
        return (hi + 0.05) / (lo + 0.05)
    }

    @Test
    fun tonewiseComposeTheme_fallbackDarkPrimary_passesWcagAaContrast() {
        val androidRoot = findAndroidRoot()
        val themeKt = File(androidRoot, "app/src/main/java/com/shawnshi/tonewise/ui/TonewiseComposeTheme.kt").readText()
        assertTrue(themeKt.contains("primary = Color(0xFFD10061)"))
        val ratio = contrastRatio(0xFFFFFF, 0xD10061)
        assertTrue("Expected contrast >= 4.5:1 for white on #D10061, got $ratio", ratio >= 4.5)
    }

    @Test
    fun wave3StructuralContracts_allRegressionsAndOptimizationsPresent() {
        val root = findAndroidRoot()

        val fastScroll = File(root, "app/src/main/java/com/shawnshi/tonewise/list/recycler/FastScrollRecyclerView.kt").readText()
        assertTrue(fastScroll.contains("fastScrollingPossible = true"))
        assertTrue(fastScroll.contains("scrollable <= 0"))

        val songList = File(root, "app/src/main/java/com/shawnshi/tonewise/home/list/SongListFragment.kt").readText()
        assertTrue(songList.contains("PAYLOAD_PLAY_COUNT"))
        assertTrue(songList.contains("holder.bindPlayCount"))

        val mainFrag = File(root, "app/src/main/java/com/shawnshi/tonewise/MainFragment.kt").readText()
        assertTrue(mainFrag.contains("isPredictiveBackActive"))
        assertTrue(mainFrag.contains("scheduleSheetTransitionSync"))

        val vinyl = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/ui/VinylTurntableView.kt").readText()
        assertTrue(vinyl.contains("cachedWidth = -1f"))
        assertTrue(vinyl.contains("cachedRadius = -1f"))
        assertTrue(vinyl.contains("override fun performClick()"))

        val collectionHub = File(root, "app/src/main/java/com/shawnshi/tonewise/home/collection/CollectionHubFragment.kt").readText()
        assertTrue(collectionHub.contains("setMaxLifecycle"))

        val mosaic = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/ui/ZuneMosaicBackdropView.kt").readText()
        assertTrue(mosaic.contains("cacheScale = 0.4f"))
        assertTrue(mosaic.contains("mosaicDestRect"))

        val coverView = File(root, "app/src/main/java/com/shawnshi/tonewise/image/CoverView.kt").readText()
        assertTrue(coverView.contains(".size(size.width, size.height)"))
        assertTrue(coverView.contains("reusableRoundRectOutlineProvider"))

        val extractStep = File(root, "musikr/src/main/java/org/oxycblt/musikr/pipeline/ExtractStep.kt").readText()
        assertTrue(extractStep.contains("Channel<ParsedCachingItem>(capacity = 512)"))

        val dbCache = File(root, "musikr/src/main/java/org/oxycblt/musikr/cache/db/DBCache.kt").readText()
        assertTrue(dbCache.contains("cur[entry.uri] = entry"))

        val focusDialog = File(root, "app/src/main/java/com/shawnshi/tonewise/home/focus/FocusFilterDialog.kt").readText()
        assertTrue(focusDialog.contains("disallowParentPagerIntercept"))

        val classicalFrag = File(root, "app/src/main/java/com/shawnshi/tonewise/home/classical/ClassicalHierarchyFragment.kt").readText()
        assertTrue(classicalFrag.contains("disallowParentPagerIntercept"))

        val quickTag = File(root, "app/src/main/java/com/shawnshi/tonewise/sync/QuickTagDialog.kt").readText()
        assertTrue(quickTag.contains("skipCollapsed = true"))

        val workRec = File(root, "app/src/main/java/com/shawnshi/tonewise/detail/WorkRecordingsDialog.kt").readText()
        assertTrue(workRec.contains("skipCollapsed = true"))

        val booklet = File(root, "app/src/main/java/com/shawnshi/tonewise/detail/BookletPdfDialog.kt").readText()
        assertTrue(booklet.contains("skipCollapsed = true"))

        val pinStore = File(root, "app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayPinStore.kt").readText()
        assertTrue(pinStore.contains("pendingMutations"))
    }

    @Test
    fun wave2AndroidContracts_diskCacheLaunchersDetailSortLeafIsolationAndQuickplayComposeHold() {
        val root = findAndroidRoot()

        val fetcher = File(root, "app/src/main/java/com/shawnshi/tonewise/image/coil/CoverCompositionFetcher.kt").readText()
        assertTrue(fetcher.contains("openSnapshot"))
        assertTrue(fetcher.contains("openEditor"))

        for (rel in listOf(
            "app/src/main/java/com/shawnshi/tonewise/home/HomeFragment.kt",
            "app/src/main/java/com/shawnshi/tonewise/search/SearchFragment.kt",
            "app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt",
            "app/src/main/java/com/shawnshi/tonewise/detail/PlaylistDetailFragment.kt",
            "app/src/main/java/com/shawnshi/tonewise/music/decision/ExportPlaylistDialog.kt",
            "app/src/main/java/com/shawnshi/tonewise/music/locations/LocationsDialog.kt",
        )) {
            val src = File(root, rel).readText()
            val afterOnBindingCreated = src.substringAfter("override fun onBindingCreated(", "")
            assertTrue(
                "$rel must not call registerForActivityResult inside onBindingCreated",
                !afterOnBindingCreated.contains("registerForActivityResult("),
            )
        }

        val detailVm = File(root, "app/src/main/java/com/shawnshi/tonewise/detail/DetailViewModel.kt").readText()
        assertTrue(detailVm.contains("withContext(Dispatchers.Default) { detailGenerator.album(uid) }"))
        assertTrue(detailVm.contains("withContext(Dispatchers.Default) { detailGenerator.artist(uid) }"))
        assertTrue(detailVm.contains("withContext(Dispatchers.Default) { detailGenerator.genre(uid) }"))

        val dsp = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt").readText()
        assertTrue(dsp.contains("private fun DspTelemetryBanner("))
        assertTrue(dsp.contains("private fun DspIspClipBadge("))

        val sig = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/audio/SignalPathDialog.kt").readText()
        assertTrue(sig.contains("signalPathFlow: kotlinx.coroutines.flow.StateFlow<SignalPathState>"))

        val clock = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/ui/clock/DeskClockDialog.kt").readText()
        assertTrue(clock.contains("sleepTimerStateFlow: StateFlow<SleepTimerState>"))
        assertTrue(clock.contains("transportAlphaState.value"))

        val qp = File(root, "app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt").readText()
        assertTrue(qp.contains("val pinRows = pins.chunked(3)"))
        assertTrue(qp.contains("itemsIndexed("))
        val zuneTile = qp.substringAfter("private fun ZuneBoundCoverTile(")
        assertTrue(!zuneTile.contains("AndroidView("))
        assertTrue(zuneTile.contains("produceState<ImageBitmap?>"))
    }
}

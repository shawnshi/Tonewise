package com.shawnshi.tonewise.ui

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class MobileUi10xExperienceTests {
    private fun findRepoRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "protocol/schemas/manifest.sql").isFile && File(dir, "android").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        error("Could not locate Tonewise repo root")
    }

    @Test
    fun resolveTimeGreetingPeriod_coversAllHoursAccurately() {
        for (h in 5..11) {
            assertEquals(TimeGreetingPeriod.MORNING, MobileUiExperienceLogic.resolveTimeGreetingPeriod(h))
        }
        for (h in 12..17) {
            assertEquals(TimeGreetingPeriod.AFTERNOON, MobileUiExperienceLogic.resolveTimeGreetingPeriod(h))
        }
        for (h in 18..21) {
            assertEquals(TimeGreetingPeriod.EVENING, MobileUiExperienceLogic.resolveTimeGreetingPeriod(h))
        }
        for (h in listOf(0, 1, 2, 3, 4, 22, 23)) {
            assertEquals(TimeGreetingPeriod.LATE_NIGHT, MobileUiExperienceLogic.resolveTimeGreetingPeriod(h))
        }
    }

    @Test
    fun computeQueueTelemetry_andCompactFormatting_handleEmptyMidLastAndLongQueues() {
        val empty = MobileUiExperienceLogic.computeQueueTelemetry(emptyList(), 0)
        assertEquals(0, empty.totalCount)
        assertEquals("", MobileUiExperienceLogic.formatQueueSummary(empty, "left"))

        val durations = listOf(180_000L, 240_000L, 300_000L, 3_600_000L)
        val mid = MobileUiExperienceLogic.computeQueueTelemetry(durations, 1)
        assertEquals(2, mid.currentIndexOneBased)
        assertEquals(4, mid.totalCount)
        assertEquals(2, mid.remainingCount)
        assertEquals(240_000L + 300_000L + 3_600_000L, mid.remainingDurationMs)
        assertEquals(0.5f, mid.progressFraction, 0.001f)
        assertEquals("2 / 4 · 1h 9m left", MobileUiExperienceLogic.formatQueueSummary(mid, "left"))

        val lastClamped = MobileUiExperienceLogic.computeQueueTelemetry(durations, 99)
        assertEquals(4, lastClamped.currentIndexOneBased)
        assertEquals(0, lastClamped.remainingCount)
        assertEquals(1.0f, lastClamped.progressFraction, 0.001f)
        assertEquals("1h", MobileUiExperienceLogic.formatCompactRemainingDuration(3_600_000L))
        assertEquals("<1m", MobileUiExperienceLogic.formatCompactRemainingDuration(15_000L))
    }

    @Test
    fun recentQueriesAndQuickSuggestions_dedupPromoteAndCapCorrectly() {
        val step1 = MobileUiExperienceLogic.recordRecentQuery(emptyList(), "a")
        assertTrue(step1.isEmpty())

        var recent = emptyList<String>()
        for (q in listOf("Mahler", "Radiohead", "Beethoven", "Bruckner", "Bach", "Coltrane", "Evans", "Mozart", "Schubert")) {
            recent = MobileUiExperienceLogic.recordRecentQuery(recent, q, maxItems = 8)
        }
        assertEquals(8, recent.size)
        assertEquals("Schubert", recent.first())

        val promoted = MobileUiExperienceLogic.recordRecentQuery(recent, "mahler", maxItems = 8)
        assertEquals(8, promoted.size)
        assertEquals("mahler", promoted.first())
        assertEquals(1, promoted.count { it.equals("mahler", ignoreCase = true) })

        val serialized = MobileUiExperienceLogic.serializeRecentQueries(promoted)
        assertEquals(promoted, MobileUiExperienceLogic.parseRecentQueries(serialized))

        val suggestions =
            MobileUiExperienceLogic.buildQuickSearchSuggestions(
                topGenres = listOf("Classical", "Jazz", "Rock"),
                topComposers = listOf("Gustav Mahler", "Johann Sebastian Bach"),
                sceneTitles = listOf("Focus · Baroque & Piano", "Classical", "Late Night · Ambient"),
                maxItems = 6,
            )
        assertEquals(6, suggestions.size)
        assertEquals("Focus", suggestions[0])
        assertEquals("Classical", suggestions[1])
        assertEquals("Gustav Mahler", suggestions[2])
        assertEquals(1, suggestions.count { it.equals("Classical", ignoreCase = true) })
    }

    @Test
    fun mobile10xUpgradeContracts_presentAcrossFragmentsAndLayouts() {
        val repoRoot = findRepoRoot()

        val quickplaySrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(quickplaySrc.contains("item(key = \"sec_hero\")"))
        assertTrue(quickplaySrc.contains("resolveTimeGreetingPeriod"))
        assertTrue(quickplaySrc.contains("Brush.verticalGradient"))

        val drawerSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/ZuneAppBarDrawerSheet.kt")
                .readText(Charsets.UTF_8)
        assertTrue(drawerSrc.contains("lbl_drawer_theme_title"))
        assertTrue(drawerSrc.contains("AppCompatDelegate.setDefaultNightMode"))
        assertTrue(drawerSrc.contains("lbl_cover_tint_toggle"))

        val searchXml =
            File(repoRoot, "android/app/src/main/res/layout/fragment_search.xml")
                .readText(Charsets.UTF_8)
        assertTrue(searchXml.contains("search_clear_btn"))
        assertTrue(searchXml.contains("search_discovery_panel"))

        val searchSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/search/SearchFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(searchSrc.contains("saveRecentQuery"))
        assertTrue(searchSrc.contains("SearchDiscoveryContent"))

        val queueSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/queue/QueueFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(queueSrc.contains("computeQueueTelemetry"))
        assertTrue(queueSrc.contains("scrollToCurrentPlaying"))

        val collectionXml =
            File(repoRoot, "android/app/src/main/res/layout/fragment_collection_hub.xml")
                .readText(Charsets.UTF_8)
        assertTrue(collectionXml.contains("android:requiresFadingEdge=\"horizontal\""))

        val collectionSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/collection/CollectionHubFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(collectionSrc.contains("scrollActiveChildToTop"))
    }
}

/*
 * Copyright (c) 2026 Tonewise Project
 * LandscapeUiUpgradeTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import java.io.File
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LandscapeUiUpgradeTest {
    private fun findRepoRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "protocol/schemas/manifest.sql").isFile && File(dir, "android").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        error("Could not locate Tonewise repo root from ${System.getProperty("user.dir")}")
    }

    @Test
    fun cutoutSafeInsetsAndCompactLandscapeChrome_areWired() {
        val repoRoot = findRepoRoot()

        val frameworkUtil =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/util/FrameworkUtil.kt")
                .readText(Charsets.UTF_8)
        assertTrue(frameworkUtil.contains("val WindowInsets.safeHorizontalInsetsCompat: Insets"))
        assertTrue(frameworkUtil.contains("WindowInsets.Type.displayCutout()"))
        assertTrue(frameworkUtil.contains("cutout.safeInsetLeft"))

        val mainActivity =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainActivity.kt")
                .readText(Charsets.UTF_8)
        assertTrue(mainActivity.contains("LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES"))
        assertTrue(mainActivity.contains("insets.safeHorizontalInsetsCompat"))

        val header =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/ZunePanoramaHeaderView.kt")
                .readText(Charsets.UTF_8)
        assertTrue(header.contains("ORIENTATION_LANDSCAPE"))
        assertTrue(header.contains("screenHeightDp < 500"))

        val collectionHub =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/collection/CollectionHubFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(collectionHub.contains("isCompactLandscape()"))

        val behavior =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackBottomSheetBehavior.kt")
                .readText(Charsets.UTF_8)
        assertTrue(behavior.contains("size_touchable_medium"))
        assertTrue(behavior.contains("ORIENTATION_LANDSCAPE"))
    }

    @Test
    fun landscapeLayoutsAndSideQueueDrawer_preserveIdsAndContracts() {
        val repoRoot = findRepoRoot()

        val miniBar =
            File(repoRoot, "android/app/src/main/res/layout-w600dp-land/fragment_playback_bar.xml")
                .readText(Charsets.UTF_8)
        for (id in listOf(
            "playback_scene_pill",
            "playback_cover",
            "playback_song",
            "playback_info",
            "playback_prev_action",
            "playback_play_pause",
            "playback_secondary_action",
            "playback_appbar_more",
            "playback_progress_bar",
        )) {
            assertTrue("landscape mini bar missing $id", miniBar.contains("android:id=\"@+id/$id\""))
        }

        val mainDirs = listOf("layout-w600dp-land", "layout-w720dp-land")
        for (dir in mainDirs) {
            val xml = File(repoRoot, "android/app/src/main/res/$dir/fragment_main.xml").readText(Charsets.UTF_8)
            for (id in listOf(
                "main_layout",
                "explore_nav_host",
                "playback_sheet",
                "playback_bar_fragment",
                "playback_panel_fragment",
                "queue_drawer_scrim",
                "queue_sheet",
                "queue_close_button",
                "queue_fragment",
            )) {
                assertTrue("$dir/fragment_main.xml missing $id", xml.contains("android:id=\"@+id/$id\""))
            }
        }

        val tabletMain =
            File(repoRoot, "android/app/src/main/res/layout-w720dp-h520dp/fragment_main.xml")
        assertTrue("tablet layout-w720dp-h520dp/fragment_main.xml must exist", tabletMain.isFile)

        val panel =
            File(repoRoot, "android/app/src/main/res/layout-w600dp-land/fragment_playback_panel.xml")
                .readText(Charsets.UTF_8)
        for (id in listOf(
            "playback_mosaic_backdrop",
            "landscape_stage_guide",
            "playback_pager",
            "playback_vinyl_view",
            "playback_toolbar",
            "playback_info_container",
            "playback_movement_scroll",
            "playback_movement_strip",
            "playback_status_badges_scroll",
            "playback_seek_bar",
            "playback_utility_bar",
            "playback_love",
            "playback_action_dsp",
            "playback_action_queue",
            "playback_stage_toggle",
        )) {
            assertTrue("landscape now playing missing $id", panel.contains("android:id=\"@+id/$id\""))
        }
        assertFalse(panel.contains("playback_signal_spec_badge"))
        assertFalse(panel.contains("app:backgroundTint=\"#66000000\""))

        val mainFrag =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(mainFrag.contains("isSideQueueDrawerMode"))
        assertTrue(mainFrag.contains("setSideQueueOpen("))
        assertTrue(mainFrag.contains("background as? MaterialShapeDrawable"))
    }

    @Test
    fun landscapeHubsAndCollectionGrids_areResponsiveAndBalanced() {
        val repoRoot = findRepoRoot()

        val gridStyles =
            File(repoRoot, "android/app/src/main/res/values-w720dp-land/styles_ui.xml")
                .readText(Charsets.UTF_8)
        assertTrue(gridStyles.contains("<item name=\"spanCount\">3</item>"))

        val detailXml =
            File(repoRoot, "android/app/src/main/res/layout-w600dp/fragment_detail.xml")
                .readText(Charsets.UTF_8)
        assertTrue(detailXml.contains("android:id=\"@+id/detail_pane_divider\""))
        assertTrue(detailXml.contains("app:layout_constraintHorizontal_weight=\"0.40\""))
        assertTrue(detailXml.contains("app:layout_constraintHorizontal_weight=\"0.60\""))
        assertTrue(detailXml.contains("android:maxLines=\"2\""))

        val detailKt =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/detail/DetailFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(detailKt.contains("barClearance"))

        val quickplay =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(quickplay.contains("isLandscapeWide"))
        assertTrue(quickplay.contains("val pinCols = if (isLandscapeWide) 6 else 3"))
        assertTrue(quickplay.contains("sections.newlyAdded.chunked(2)"))

        val classical =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/classical/ClassicalHierarchyFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(classical.contains("effectiveSelectedGroup"))
        assertTrue(classical.contains("val matrixCols = if (isLandscapeWide) 9 else 5"))
        assertTrue(classical.contains("Modifier.weight(1f).horizontalScroll("))

        val autoDj =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/autodj/AutoDjHubFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(autoDj.contains("AutoDjHeroCard("))
        assertTrue(autoDj.contains("AutoDjScenesGrid("))
        assertTrue(autoDj.contains("AutoDjInlineFocusPanel("))
        assertTrue(autoDj.contains("isLandscapeWide"))
    }
}

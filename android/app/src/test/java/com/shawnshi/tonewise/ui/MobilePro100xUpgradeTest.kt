package com.shawnshi.tonewise.ui

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class MobilePro100xUpgradeTest {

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

    @Test
    fun opticalTokens_warmPaperAndStudioSlate_meetWcagAaAndParity() {
        val warmPaperBg = 0xFFF7F6F2.toInt()
        val warmInkPrimary = 0xFF141413.toInt()
        val warmInkSecondary = 0xFF575550.toInt()
        assertTrue(ZuneColorMath.contrastRatio(warmInkPrimary, warmPaperBg) >= 12.0)
        assertTrue(ZuneColorMath.contrastRatio(warmInkSecondary, warmPaperBg) >= 4.5)

        val slateBg = 0xFF09090B.toInt()
        val slateInkPrimary = 0xFFF4F4F6.toInt()
        val slateInkSecondary = 0xFFA1A1AA.toInt()
        assertTrue(ZuneColorMath.contrastRatio(slateInkPrimary, slateBg) >= 14.0)
        assertTrue(ZuneColorMath.contrastRatio(slateInkSecondary, slateBg) >= 4.5)

        val root = findAndroidRoot()
        val lightColors = File(root, "app/src/main/res/values/colors_ui.xml").readText()
        val nightColors = File(root, "app/src/main/res/values-night/colors_ui.xml").readText()
        val composeTheme = File(root, "app/src/main/java/com/shawnshi/tonewise/ui/TonewiseComposeTheme.kt").readText()

        assertTrue(lightColors.contains("<color name=\"zune_magenta_background\">#F7F6F2</color>"))
        assertTrue(nightColors.contains("<color name=\"zune_magenta_background\">#09090B</color>"))
        assertTrue(composeTheme.contains("background = Color(0xFFF7F6F2)"))
        assertTrue(composeTheme.contains("primary = Color(0xFFD10061)"))
        assertTrue(composeTheme.contains("object TonewiseSignalPurityColors"))
    }

    @Test
    fun parseOmniboxQuery_extractsStructuredFacetsAndText() {
        val parsed = MobileUiExperienceLogic.parseOmniboxQuery("Bach hi-res scene:focus 纯器乐")
        assertEquals("Bach", parsed.textQuery)
        assertEquals(
            setOf(OmniboxFacet.HI_RES, OmniboxFacet.DEEP_FOCUS, OmniboxFacet.INSTRUMENTAL),
            parsed.facets,
        )

        val empty = MobileUiExperienceLogic.parseOmniboxQuery("   ")
        assertEquals("", empty.textQuery)
        assertTrue(empty.facets.isEmpty())

        val zhOnly = MobileUiExperienceLogic.parseOmniboxQuery("已收藏 90天未听 古典作品")
        assertEquals("", zhOnly.textQuery)
        assertEquals(
            setOf(OmniboxFacet.LOVED, OmniboxFacet.REDISCOVERY_90D, OmniboxFacet.CLASSICAL),
            zhOnly.facets,
        )
    }

    @Test
    fun extractClassicalCatalogNumber_handlesCommonPrefixes() {
        assertEquals("BWV 988", MobileUiExperienceLogic.extractClassicalCatalogNumber("Goldberg Variations, BWV 988"))
        assertEquals("Op. 111", MobileUiExperienceLogic.extractClassicalCatalogNumber("Piano Sonata No. 32, Op. 111"))
        assertEquals("K. 626", MobileUiExperienceLogic.extractClassicalCatalogNumber("Requiem in D Minor, K. 626"))
        assertEquals("Hob. XVI:52", MobileUiExperienceLogic.extractClassicalCatalogNumber("Sonata in E-flat Major, Hob. XVI:52"))
        assertEquals("D. 960", MobileUiExperienceLogic.extractClassicalCatalogNumber("Piano Sonata in B-flat, D. 960"))
        assertEquals("RV 565", MobileUiExperienceLogic.extractClassicalCatalogNumber("Concerto Grosso, RV 565"))
        assertEquals("HWV 56", MobileUiExperienceLogic.extractClassicalCatalogNumber("Messiah, HWV 56"))
        assertEquals("WoO 80", MobileUiExperienceLogic.extractClassicalCatalogNumber("32 Variations in C Minor, WoO 80"))
        assertNull(MobileUiExperienceLogic.extractClassicalCatalogNumber("Kind of Blue"))
    }

    @Test
    fun formatAudioQualityMicroBadge_mapsFormatsAccurately() {
        assertEquals("DSD", MobileUiExperienceLogic.formatAudioQualityMicroBadge(2_822_400, "audio/dsf"))
        assertEquals("192k", MobileUiExperienceLogic.formatAudioQualityMicroBadge(192_000, "audio/flac"))
        assertEquals("96k", MobileUiExperienceLogic.formatAudioQualityMicroBadge(96_000, "audio/flac"))
        assertEquals("HD", MobileUiExperienceLogic.formatAudioQualityMicroBadge(44_100, "audio/flac", 1411))
        assertEquals("FLAC", MobileUiExperienceLogic.formatAudioQualityMicroBadge(44_100, "audio/flac", 850))
        assertNull(MobileUiExperienceLogic.formatAudioQualityMicroBadge(44_100, "audio/mpeg", 320))
    }

    @Test
    fun buildSignalPathNodes_producesFiveStageConnectedTopology() {
        val bpNodes =
            MobileUiExperienceLogic.buildSignalPathNodes(
                sourceCodec = "FLAC",
                sourceSampleRateHz = 96_000,
                sourceBitrateKbps = 2900,
                decoderName = "FLAC Decoder",
                pcmLabel = "24-bit PCM",
                dspBypassed = true,
                dspSummaryLabel = "Bypassed",
                replayGainDb = 0f,
                uac2DirectActive = true,
                mixerBehaviorLabel = "USB UAC2",
                outputDeviceName = "FiiO K7",
                outputRouteLabel = "USB DAC",
                outputSampleRateHz = 96_000,
                trackChannelCount = 2,
                activeProfileName = "FiiO K7",
                isBitPerfect = true,
                isFloatPipeline = false,
                internalResamplerActive = false,
            )
        assertEquals(5, bpNodes.size)
        assertEquals(listOf(1, 2, 3, 4, 5), bpNodes.map { it.stepNumber })
        assertTrue(bpNodes.all { it.tier == SignalPathPurityTier.BIT_PERFECT })
        assertNotNull(bpNodes[3].headline)

        val dspNodes =
            MobileUiExperienceLogic.buildSignalPathNodes(
                sourceCodec = "FLAC",
                sourceSampleRateHz = 44_100,
                sourceBitrateKbps = 920,
                decoderName = "Media3",
                pcmLabel = "32-bit Float PCM",
                dspBypassed = false,
                dspSummaryLabel = "PEQ + Crossfeed",
                replayGainDb = -3.2f,
                uac2DirectActive = false,
                mixerBehaviorLabel = "AudioFlinger",
                outputDeviceName = "Headphones",
                outputRouteLabel = "Bluetooth",
                outputSampleRateHz = 48_000,
                trackChannelCount = 2,
                activeProfileName = "WH-1000XM5",
                isBitPerfect = false,
                isFloatPipeline = true,
                internalResamplerActive = true,
            )
        assertEquals(SignalPathPurityTier.DSP_ENHANCED, dspNodes[2].tier)
        assertEquals(SignalPathPurityTier.OS_MIXER, dspNodes[3].tier)
    }

    @Test
    fun wave3_relaySlotSubtitle_energyArc_themePreset_andSourceContractsHold() {
        // Relay slot subtitle: prefers track title, maps protocol UUIDs, never leaks raw GUIDs
        assertEquals(
            "Empty",
            MobileUiExperienceLogic.resolveRelaySlotSubtitle(0, 0, "Song", "11111111-1111-4111-8111-111111111111", "Empty"),
        )
        assertEquals(
            "#3/50 · Goldberg Variations",
            MobileUiExperienceLogic.resolveRelaySlotSubtitle(2, 50, "Goldberg Variations", "11111111-1111-4111-8111-111111111111", "Empty"),
        )
        assertEquals(
            "#1/50 · 专注",
            MobileUiExperienceLogic.resolveRelaySlotSubtitle(0, 50, null, "11111111-1111-4111-8111-111111111111", "Empty"),
        )
        assertEquals(
            "#2/50 · 跨端队列",
            MobileUiExperienceLogic.resolveRelaySlotSubtitle(1, 50, "", "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", "Empty"),
        )

        // Energy arc heights: 5 normalized bars per period
        for (period in TimeGreetingPeriod.entries) {
            val bars = MobileUiExperienceLogic.computeAutoDjEnergyArcHeights(period)
            assertEquals(5, bars.size)
            assertTrue(bars.all { it > 0f && it <= 1f })
        }

        // Theme swatch preset selector: pure int constants (NO=1, YES=2, others=system)
        assertEquals("warm_paper", MobileUiExperienceLogic.resolveThemeSwatchPresetId(1, useBlackTheme = true))
        assertEquals("oled_black", MobileUiExperienceLogic.resolveThemeSwatchPresetId(2, useBlackTheme = true))
        assertEquals("studio_slate", MobileUiExperienceLogic.resolveThemeSwatchPresetId(2, useBlackTheme = false))
        assertEquals("system", MobileUiExperienceLogic.resolveThemeSwatchPresetId(-1, useBlackTheme = true))

        // Structural contract guards across Quickplay, Sync, DSP, and Settings
        val root = findAndroidRoot()
        val quickplaySrc = File(root, "app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt").readText()
        assertTrue(quickplaySrc.contains("resolveRelaySlotSubtitle"))
        assertTrue(quickplaySrc.contains("onInspectAlbum"))
        assertTrue(quickplaySrc.contains("onPlayAlbum"))
        assertTrue(quickplaySrc.contains("computeAutoDjEnergyArcHeights"))

        val syncSrc = File(root, "app/src/main/java/com/shawnshi/tonewise/sync/ScenesAndSyncDialog.kt").readText()
        assertTrue(syncSrc.contains("SessionSlotStore"))
        assertTrue(syncSrc.contains("lbl_sync_tab_direct"))
        assertTrue(syncSrc.contains("lbl_sync_tab_lastfm"))
        assertTrue(syncSrc.contains("lbl_lastfm_spec_title"))
        assertTrue(!syncSrc.contains("ElevatedCard"))

        val dspSrc = File(root, "app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt").readText()
        assertTrue(dspSrc.contains("DspInlineSignalChainRibbon"))
        assertTrue(dspSrc.contains("lbl_dsp_bypass_overlay"))
        assertTrue(dspSrc.contains("lbl_dsp_reset_eq"))

        val prefsXml = File(root, "app/src/main/res/layout/fragment_preferences.xml").readText()
        assertTrue(prefsXml.contains("preferences_header_compose"))

        val uiPrefSrc = File(root, "app/src/main/java/com/shawnshi/tonewise/settings/categories/UIPreferenceFragment.kt").readText()
        assertTrue(uiPrefSrc.contains("resolveThemeSwatchPresetId"))
    }
}

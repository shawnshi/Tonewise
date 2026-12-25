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
}

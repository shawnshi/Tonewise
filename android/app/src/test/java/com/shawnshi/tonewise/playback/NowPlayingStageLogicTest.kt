package com.shawnshi.tonewise.playback

import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.audio.SignalQualityTier
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NowPlayingStageLogicTest {
    private data class DummyMovement(
        val uid: String,
        val movNum: Int?,
        val title: String,
        val durationMs: Long,
    )

    private fun findRepoRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "protocol/schemas/manifest.sql").isFile && File(dir, "android").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        throw IllegalStateException("Could not locate Tonewise repo root")
    }

    @Test
    fun romanNumeralAndMovementResolution_workAcrossMultiAndSingleMovements() {
        assertEquals("I", NowPlayingStageLogic.toRomanNumeral(1))
        assertEquals("IV", NowPlayingStageLogic.toRomanNumeral(4))
        assertEquals("IX", NowPlayingStageLogic.toRomanNumeral(9))
        assertEquals("XIV", NowPlayingStageLogic.toRomanNumeral(14))

        val rec1 =
            listOf(
                DummyMovement("u1", 1, "I. Allegro", 320_000L),
                DummyMovement("u2", 2, "II. Adagio", 618_000L),
                DummyMovement("u3", null, "III. Finale", 445_000L),
            )
        val recOther = listOf(DummyMovement("other", 1, "Single", 120_000L))

        val chips =
            NowPlayingStageLogic.resolveMovementsFromGroups(
                currentSongUid = "u2",
                recordingMovementGroups = listOf(recOther, rec1),
                uidOf = { it.uid },
                movementNumberOf = { it.movNum },
                titleOf = { it.title },
                durationMsOf = { it.durationMs },
            )

        assertEquals(3, chips.size)
        assertEquals(listOf("I", "II", "III"), chips.map { it.romanLabel })
        assertEquals(listOf("5:20", "10:18", "7:25"), chips.map { it.durationLabel })
        assertTrue(chips[1].isActive)
        assertFalse(chips[0].isActive)

        val single =
            NowPlayingStageLogic.resolveMovementsFromGroups(
                currentSongUid = "other",
                recordingMovementGroups = listOf(recOther),
                uidOf = { it.uid },
                movementNumberOf = { it.movNum },
                titleOf = { it.title },
                durationMsOf = { it.durationMs },
            )
        assertTrue(single.isEmpty())
    }

    @Test
    fun eyebrowAndCompactSignalSpec_formatCleanlyWithoutForbiddenTokens() {
        assertEquals(
            "GUSTAV MAHLER · 4/5",
            NowPlayingStageLogic.buildEyebrow(
                isClassical = true,
                composers = listOf("Gustav Mahler"),
                genre = "Classical",
                year = 1993,
                movementIndexOneBased = 4,
                movementTotalCount = 5,
            ),
        )
        assertNull(
            NowPlayingStageLogic.buildEyebrow(
                isClassical = false,
                composers = emptyList(),
                genre = "Jazz",
                year = 1959,
                movementIndexOneBased = 0,
                movementTotalCount = 0,
            ),
        )
        assertNull(
            NowPlayingStageLogic.buildEyebrow(
                isClassical = false,
                composers = emptyList(),
                genre = null,
                year = null,
                movementIndexOneBased = 0,
                movementTotalCount = 0,
            ),
        )

        val usbBitPerfect =
            NowPlayingStageLogic.formatCompactSignalSpec(
                SignalPathState(
                    qualityTier = SignalQualityTier.BIT_PERFECT,
                    sourceCodec = "flac",
                    sourceSampleRateHz = 96_000,
                    outputRouteType = OutputRouteType.USB_DAC,
                    dspBypassed = true,
                ),
            )
        assertEquals("FLAC · 96 kHz · USB BIT-PERFECT", usbBitPerfect.text)
        assertFalse(usbBitPerfect.isAlert)
        assertTrue(usbBitPerfect.isBitPerfect)

        val btWithAlert =
            NowPlayingStageLogic.formatCompactSignalSpec(
                SignalPathState(
                    qualityTier = SignalQualityTier.HIGH_RES_FLOAT,
                    sourceCodec = "flac",
                    sourceSampleRateHz = 44_100,
                    outputRouteType = OutputRouteType.BLUETOOTH,
                    dspBypassed = false,
                    truePeakClipCount = 2L,
                    underrunCount = 1L,
                ),
            )
        assertTrue(btWithAlert.isAlert)
        assertTrue(btWithAlert.text.contains("44.1 kHz"))
        assertTrue(btWithAlert.text.contains("BT"))
        assertTrue(btWithAlert.text.contains("ISP 2"))
        assertTrue(btWithAlert.text.contains("XRUN 1"))
        assertFalse(btWithAlert.text.contains("4×TP"))
    }

    @Test
    fun android10xLayoutsAndFragmentContracts_areAlignedAcrossAllVariants() {
        val repoRoot = findRepoRoot()
        val layoutPaths =
            listOf(
                "android/app/src/main/res/layout/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h360dp/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h520dp/fragment_playback_panel.xml",
            )
        for (rel in layoutPaths) {
            val xml = File(repoRoot, rel).readText()
            assertTrue("$rel missing playback_movement_scroll", xml.contains("playback_movement_scroll"))
            assertTrue("$rel missing playback_movement_strip", xml.contains("playback_movement_strip"))
            assertFalse("$rel should not contain playback_signal_spec_badge", xml.contains("playback_signal_spec_badge"))
            assertTrue("$rel missing playback_status_badges_scroll", xml.contains("playback_status_badges_scroll"))
        }

        val fragment =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt")
                .readText()
        assertTrue(fragment.contains("NowPlayingStageLogic.resolveRecordingMovements"))
        assertTrue(fragment.contains("text = formatted.workTitle"))
        assertFalse(fragment.contains("playbackSignalSpecBadge"))
        assertTrue(fragment.contains("action_toggle_backdrop"))
        assertFalse(fragment.contains("4×TP"))
    }
}

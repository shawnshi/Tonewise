/*
 * Copyright (c) 2026 Tonewise Project
 * NowPlayingStageLogic.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback

import com.shawnshi.tonewise.music.WorkRecording
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.audio.SignalQualityTier
import java.util.Locale

data class NowPlayingMovementChip(
    val index: Int,
    val romanLabel: String,
    val title: String,
    val durationLabel: String,
    val songUid: String,
    val isActive: Boolean,
)

data class SignalSpecDisplay(
    val text: String,
    val isAlert: Boolean,
    val isBitPerfect: Boolean,
)

object NowPlayingStageLogic {
    fun toRomanNumeral(n: Int): String {
        if (n <= 0 || n > 39) return n.toString()
        val values = intArrayOf(10, 9, 5, 4, 1)
        val symbols = arrayOf("X", "IX", "V", "IV", "I")
        var rem = n
        val sb = StringBuilder(8)
        for (i in values.indices) {
            while (rem >= values[i]) {
                sb.append(symbols[i])
                rem -= values[i]
            }
        }
        return sb.toString()
    }

    fun formatCompactDurationMs(durationMs: Long): String {
        val totalSec = (durationMs / 1000L).coerceAtLeast(0L)
        val hours = totalSec / 3600L
        val minutes = (totalSec % 3600L) / 60L
        val seconds = totalSec % 60L
        return if (hours > 0L) {
            String.format(Locale.US, "%d:%02d:%02d", hours, minutes, seconds)
        } else {
            String.format(Locale.US, "%d:%02d", minutes, seconds)
        }
    }

    fun <T> resolveMovementsFromGroups(
        currentSongUid: String,
        recordingMovementGroups: List<List<T>>,
        uidOf: (T) -> String,
        movementNumberOf: (T) -> Int?,
        titleOf: (T) -> String,
        durationMsOf: (T) -> Long,
    ): List<NowPlayingMovementChip> {
        val matched =
            recordingMovementGroups.firstOrNull { group ->
                group.any { uidOf(it) == currentSongUid }
            } ?: return emptyList()
        if (matched.size < 2) return emptyList()

        return matched.mapIndexed { idx, item ->
            val movNum = movementNumberOf(item)?.takeIf { it > 0 } ?: (idx + 1)
            val uid = uidOf(item)
            NowPlayingMovementChip(
                index = idx,
                romanLabel = toRomanNumeral(movNum),
                title = titleOf(item).ifBlank { "Movement ${idx + 1}" },
                durationLabel = formatCompactDurationMs(durationMsOf(item)),
                songUid = uid,
                isActive = uid == currentSongUid,
            )
        }
    }

    fun resolveRecordingMovements(
        currentSongUid: String,
        recordings: List<WorkRecording>,
        movementTitleResolver: (org.oxycblt.musikr.Song) -> String,
    ): Pair<WorkRecording, List<NowPlayingMovementChip>>? {
        val recording =
            recordings.firstOrNull { rec ->
                rec.movements.any { it.uid.toString() == currentSongUid }
            } ?: return null
        if (recording.movements.size < 2) return null

        val chips =
            resolveMovementsFromGroups(
                currentSongUid = currentSongUid,
                recordingMovementGroups = listOf(recording.movements),
                uidOf = { it.uid.toString() },
                movementNumberOf = { it.movementNumber },
                titleOf = movementTitleResolver,
                durationMsOf = { it.durationMs },
            )
        return if (chips.size >= 2) recording to chips else null
    }

    fun buildEyebrow(
        isClassical: Boolean,
        composers: List<String>,
        genre: String?,
        year: Int?,
        movementIndexOneBased: Int,
        movementTotalCount: Int,
    ): String? {
        if (!isClassical) {
            return null
        }

        val composer = composers.firstOrNull { it.isNotBlank() }?.trim()
        val base = composer?.uppercase(Locale.ROOT)
        return when {
            base != null && movementTotalCount >= 2 && movementIndexOneBased > 0 ->
                "$base · $movementIndexOneBased/$movementTotalCount"
            base != null && year != null && year > 0 -> "$base · $year"
            base != null -> base
            movementTotalCount >= 2 && movementIndexOneBased > 0 ->
                "$movementIndexOneBased/$movementTotalCount"
            else -> null
        }
    }

    fun formatCompactSignalSpec(state: SignalPathState): SignalSpecDisplay {
        val parts = ArrayList<String>(4)
        val codec = state.sourceCodec?.trim()?.uppercase(Locale.ROOT)?.takeIf { it.isNotEmpty() }
        if (codec != null) {
            parts.add(codec)
        }

        if (state.sourceSampleRateHz > 0) {
            val khz = state.sourceSampleRateHz / 1000.0
            val rateLabel =
                if (state.sourceSampleRateHz % 1000 == 0) {
                    "${state.sourceSampleRateHz / 1000} kHz"
                } else {
                    String.format(Locale.US, "%.1f kHz", khz)
                }
            parts.add(rateLabel)
        } else if (state.sourceBitrateKbps > 0) {
            parts.add("${state.sourceBitrateKbps} kbps")
        }

        val isBitPerfect = state.qualityTier == SignalQualityTier.BIT_PERFECT
        val routeLabel =
            when {
                state.outputRouteType == OutputRouteType.AIRPLAY -> "AirPlay 2"
                isBitPerfect && state.outputRouteType == OutputRouteType.USB_DAC -> "USB BIT-PERFECT"
                state.outputRouteType == OutputRouteType.USB_DAC -> "USB DAC"
                state.outputRouteType == OutputRouteType.BLUETOOTH -> "BT"
                state.outputRouteType == OutputRouteType.WIRED -> "WIRED"
                !state.dspBypassed -> "64-bit DSP"
                else -> state.mixerBehaviorLabel
            }
        if (routeLabel.isNotBlank()) {
            parts.add(routeLabel)
        }

        val hasClip = state.truePeakClipCount > 0L
        val hasUnderrun = state.underrunCount > 0L
        val isAlert = hasClip || hasUnderrun
        if (hasClip) {
            parts.add("ISP ${state.truePeakClipCount}")
        }
        if (hasUnderrun) {
            parts.add("XRUN ${state.underrunCount}")
        }

        val text = if (parts.isEmpty()) "AUDIO PATH" else parts.joinToString(" · ")
        return SignalSpecDisplay(text = text, isAlert = isAlert, isBitPerfect = isBitPerfect)
    }
}

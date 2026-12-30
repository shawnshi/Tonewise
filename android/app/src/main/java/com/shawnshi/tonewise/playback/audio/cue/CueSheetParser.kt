/*
 * Copyright (c) 2026 Tonewise Project
 * CueSheetParser.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio.cue

import android.net.Uri
import androidx.media3.common.MediaItem

data class CueTrackInfo(
    val trackNumber: Int,
    val title: String? = null,
    val performer: String? = null,
    val composer: String? = null,
    val fileName: String = "",
    val startMs: Long = 0L,
    val endMs: Long? = null,
    val replayGainTrackDb: Float? = null,
)

data class CueSheetInfo(
    val title: String? = null,
    val performer: String? = null,
    val composer: String? = null,
    val genre: String? = null,
    val year: Int? = null,
    val replayGainAlbumDb: Float? = null,
    val tracks: List<CueTrackInfo> = emptyList(),
)

/**
 * Pure-Kotlin CUE sheet parser (75 fps CD frame timing) and Media3 [MediaItem.ClippingConfiguration]
 * helper for whole-disc lossless album playback (`.flac` / `.wav` / `.ape` + `.cue`).
 */
object CueSheetParser {
    private val FILE_REGEX = Regex("^FILE\\s+\"([^\"]+)\"\\s+\\S+", RegexOption.IGNORE_CASE)
    private val FILE_UNQUOTED_REGEX = Regex("^FILE\\s+(\\S+)\\s+\\S+", RegexOption.IGNORE_CASE)
    private val TRACK_REGEX = Regex("^TRACK\\s+(\\d+)\\s+AUDIO", RegexOption.IGNORE_CASE)
    private val INDEX01_REGEX = Regex("^INDEX\\s+01\\s+(\\d+):(\\d{1,2}):(\\d{1,2})", RegexOption.IGNORE_CASE)
    private val DB_REGEX = Regex("([+-]?\\d+(?:\\.\\d+)?)")
    private val YEAR_REGEX = Regex("(\\d{4})")

    fun parse(cueText: String): CueSheetInfo {
        if (cueText.isBlank()) return CueSheetInfo()

        var albumTitle: String? = null
        var albumPerformer: String? = null
        var albumComposer: String? = null
        var albumGenre: String? = null
        var albumYear: Int? = null
        var albumRgDb: Float? = null

        var currentFile = ""
        var inTrack = false
        var curTrackNum = 0
        var curTitle: String? = null
        var curPerformer: String? = null
        var curComposer: String? = null
        var curFile = ""
        var curStartMs: Long? = null
        var curTrackRgDb: Float? = null

        val tracks = mutableListOf<CueTrackInfo>()

        fun flushTrack() {
            val start = curStartMs
            if (inTrack && curTrackNum > 0 && start != null) {
                tracks +=
                    CueTrackInfo(
                        trackNumber = curTrackNum,
                        title = curTitle,
                        performer = curPerformer ?: albumPerformer,
                        composer = curComposer ?: albumComposer,
                        fileName = curFile.ifEmpty { currentFile },
                        startMs = start,
                        endMs = null,
                        replayGainTrackDb = curTrackRgDb,
                    )
            }
            curTrackNum = 0
            curTitle = null
            curPerformer = null
            curComposer = null
            curFile = ""
            curStartMs = null
            curTrackRgDb = null
        }

        for (raw in cueText.lineSequence()) {
            val line = raw.trim().trimStart('\uFEFF')
            if (line.isEmpty()) continue

            val fileMatch = FILE_REGEX.find(line) ?: FILE_UNQUOTED_REGEX.find(line)
            if (fileMatch != null) {
                flushTrack()
                inTrack = false
                currentFile = fileMatch.groupValues[1].trim()
                continue
            }

            val trackMatch = TRACK_REGEX.find(line)
            if (trackMatch != null) {
                flushTrack()
                inTrack = true
                curTrackNum = trackMatch.groupValues[1].toIntOrNull() ?: 0
                curFile = currentFile
                continue
            }

            val idxMatch = INDEX01_REGEX.find(line)
            if (idxMatch != null && inTrack) {
                val mm = idxMatch.groupValues[1].toLongOrNull() ?: 0L
                val ss = idxMatch.groupValues[2].toLongOrNull() ?: 0L
                val ff = idxMatch.groupValues[3].toLongOrNull() ?: 0L
                // Exact 75 fps CD frame -> ms conversion rounded to nearest ms
                curStartMs = (mm * 60L + ss) * 1000L + (ff * 1000L + 37L) / 75L
                continue
            }

            when {
                line.startsWith("TITLE ", ignoreCase = true) -> {
                    val v = unquoteValue(line.substring(6))
                    if (inTrack) curTitle = v else albumTitle = v
                }
                line.startsWith("PERFORMER ", ignoreCase = true) -> {
                    val v = unquoteValue(line.substring(10))
                    if (inTrack) curPerformer = v else albumPerformer = v
                }
                line.startsWith("REM COMPOSER ", ignoreCase = true) -> {
                    val v = unquoteValue(line.substring(13))
                    if (inTrack) curComposer = v else albumComposer = v
                }
                line.startsWith("REM GENRE ", ignoreCase = true) -> {
                    if (!inTrack) albumGenre = unquoteValue(line.substring(10))
                }
                line.startsWith("REM DATE ", ignoreCase = true) -> {
                    if (!inTrack) {
                        albumYear = YEAR_REGEX.find(line.substring(9))?.groupValues?.get(1)?.toIntOrNull()
                    }
                }
                line.startsWith("REM REPLAYGAIN_ALBUM_GAIN ", ignoreCase = true) -> {
                    albumRgDb = DB_REGEX.find(line.substring(26))?.groupValues?.get(1)?.toFloatOrNull()
                }
                line.startsWith("REM REPLAYGAIN_TRACK_GAIN ", ignoreCase = true) -> {
                    if (inTrack) {
                        curTrackRgDb = DB_REGEX.find(line.substring(26))?.groupValues?.get(1)?.toFloatOrNull()
                    }
                }
            }
        }
        flushTrack()

        // Chain endMs between consecutive tracks referencing the same backing FILE.
        val finalized =
            tracks.mapIndexed { idx, t ->
                val next = tracks.getOrNull(idx + 1)
                val end =
                    if (next != null &&
                        next.fileName.equals(t.fileName, ignoreCase = true) &&
                        next.startMs > t.startMs
                    ) {
                        next.startMs
                    } else {
                        null
                    }
                t.copy(endMs = end)
            }

        return CueSheetInfo(
            title = albumTitle,
            performer = albumPerformer,
            composer = albumComposer,
            genre = albumGenre,
            year = albumYear,
            replayGainAlbumDb = albumRgDb,
            tracks = finalized,
        )
    }

    fun buildCueMediaItem(
        uri: Uri,
        startMs: Long,
        endMs: Long?,
        tag: Any? = null,
    ): MediaItem {
        val cleanUri = if (uri.fragment != null) uri.buildUpon().fragment(null).build() else uri
        val builder = MediaItem.Builder().setUri(cleanUri)
        if (tag != null) builder.setTag(tag)
        if (startMs > 0L || endMs != null) {
            val clip =
                MediaItem.ClippingConfiguration.Builder()
                    .setStartPositionMs(startMs.coerceAtLeast(0L))
            if (endMs != null && endMs > startMs) {
                clip.setEndPositionMs(endMs)
            }
            builder.setClippingConfiguration(clip.build())
        }
        return builder.build()
    }

    fun buildVirtualCueFragment(trackNumber: Int, startMs: Long, endMs: Long?): String =
        buildString {
            append("cue_track=").append(trackNumber)
            append("&start=").append(startMs.coerceAtLeast(0L))
            if (endMs != null && endMs > startMs) {
                append("&end=").append(endMs)
            }
        }

    fun parseVirtualCueFragment(fragment: String?): Pair<Long, Long?>? {
        if (fragment.isNullOrBlank() || !fragment.contains("cue_track=")) return null
        var startMs = 0L
        var endMs: Long? = null
        for (part in fragment.split('&')) {
            val eq = part.indexOf('=')
            if (eq <= 0) continue
            val k = part.substring(0, eq)
            val v = part.substring(eq + 1)
            when (k) {
                "start" -> startMs = v.toLongOrNull()?.coerceAtLeast(0L) ?: 0L
                "end" -> endMs = v.toLongOrNull()?.takeIf { it > 0L }
            }
        }
        return startMs to endMs
    }

    private fun unquoteValue(raw: String): String = raw.trim().trim('"').trim()
}

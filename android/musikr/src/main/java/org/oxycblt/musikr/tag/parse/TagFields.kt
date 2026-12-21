/*
 * Copyright (c) 2024 Auxio Project
 * TagFields.kt is part of Auxio.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
 
package org.oxycblt.musikr.tag.parse

import androidx.core.text.isDigitsOnly
import org.oxycblt.musikr.metadata.Metadata
import org.oxycblt.musikr.tag.Date
import org.oxycblt.musikr.tag.format.parseSlashPositionField
import org.oxycblt.musikr.tag.format.parseXiphPositionField
import org.oxycblt.musikr.util.nonZeroOrNull

// Note: TagLibJNI deliberately uppercases descriptive tags to avoid casing issues,
// hence why the casing here is matched. Note that MP4 atoms are kept in their
// original casing, as they are case-sensitive.

// Song
internal fun Metadata.musicBrainzId() =
    (xiph["MUSICBRAINZ_RELEASETRACKID"]
            ?: xiph["MUSICBRAINZ RELEASE TRACK ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ RELEASE TRACK ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_RELEASETRACKID"]
            ?: id3v2["TXXX:MUSICBRAINZ RELEASE TRACK ID"]
            ?: id3v2["TXXX:MUSICBRAINZ_RELEASETRACKID"])
        ?.first()

internal fun Metadata.name() =
    (xiph["TITLE"] ?: mp4["©nam"] ?: mp4["©trk"] ?: id3v2["TIT2"])?.first()

internal fun Metadata.sortName() = (xiph["TITLESORT"] ?: mp4["sonm"] ?: id3v2["TSOT"])?.first()

// Track.
internal fun Metadata.track() =
    (parseXiphPositionField(
        xiph["TRACKNUMBER"]?.first(),
        (xiph["TOTALTRACKS"] ?: xiph["TRACKTOTAL"] ?: xiph["TRACKC"])?.first(),
    ) ?: (mp4["trkn"] ?: id3v2["TRCK"])?.run { first().parseSlashPositionField() })

// Disc and it's subtitle name.
internal fun Metadata.disc() =
    (parseXiphPositionField(
        xiph["DISCNUMBER"]?.first(),
        (xiph["TOTALDISCS"] ?: xiph["DISCTOTAL"] ?: xiph["DISCC"])?.run { first() },
    ) ?: (mp4["disk"] ?: id3v2["TPOS"])?.run { first().parseSlashPositionField() })

internal fun Metadata.subtitle() = (xiph["DISCSUBTITLE"] ?: id3v2["TSST"])?.first()

internal fun Metadata.date() =
    // For ID3v 2, are somewhat complicated, as not only did their semantics change from a flat
    // year value in ID3v2.3 to a full ISO-8601 date in ID3v2.4, but there are also a variety of
    // date types.
    // Our hierarchy for dates is as such:
    // 1. ID3v2.4 Original Date, as it resolves the "Released in X, Remastered in Y" issue
    // 2. ID3v2.4 Recording Date, as it is the most common date type
    // 3. ID3v2.4 Release Date, as it is the second most common date type
    // 4. ID3v2.3 Original Date, as it is like #1
    // 5. ID3v2.3 Release Year, as it is the most common date type
    // xiph dates aren't complicated, but there are still several types
    // Our hierarchy for dates is as such:
    // 1. Original Date, as it solves the "Released in X, Remastered in Y" issue
    // 2. Date, as it is the most common date type
    // 3. Year, as old xiph tags tended to use this (I know this because it's the only
    // date tag that android supports, so it must be 15 years old or more!)
    // TODO: Show original and normal dates side-by-side
    // TODO: Handle dates that are in "January" because the actual specific release date
    //  isn't known?
    ((xiph["ORIGINALDATE"]
            ?: xiph["DATE"]
            ?: xiph["YEAR"]
            ?: mp4["©day"]
            ?: id3v2["TDOR"]
            ?: id3v2["TDRC"]
            ?: id3v2["TDRL"])
        ?.run { Date.from(first()) } ?: parseId3v23Date())

// Album
internal fun Metadata.albumMusicBrainzId() =
    (xiph["MUSICBRAINZ_ALBUMID"]
            ?: xiph["MUSICBRAINZ ALBUM ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ ALBUM ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_ALBUMID"]
            ?: id3v2["TXXX:MUSICBRAINZ ALBUM ID"]
            ?: id3v2["TXXX:MUSICBRAINZ_ALBUMID"])
        ?.first()

internal fun Metadata.albumName() = (xiph["ALBUM"] ?: mp4["©alb"] ?: id3v2["TALB"])?.first()

internal fun Metadata.albumSortName() = (xiph["ALBUMSORT"] ?: mp4["soal"] ?: id3v2["TSOA"])?.first()

internal fun Metadata.releaseTypes() =
    // GRP1 is a non-standard iTunes extension.
    (xiph["RELEASETYPE"]
        ?: xiph["MUSICBRAINZ ALBUM TYPE"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ ALBUM TYPE"]
        ?: mp4["----:COM.APPLE.ITUNES:RELEASETYPE"]
        ?: id3v2["TXXX:MUSICBRAINZ ALBUM TYPE"]
        ?: id3v2["TXXX:RELEASETYPE"]
        ?: id3v2["GRP1"])

// Artist
internal fun Metadata.artistMusicBrainzIds() =
    (xiph["MUSICBRAINZ_ARTISTID"]
        ?: xiph["MUSICBRAINZ ARTIST ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ ARTIST ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_ARTISTID"]
        ?: id3v2["TXXX:MUSICBRAINZ ARTIST ID"]
        ?: id3v2["TXXX:MUSICBRAINZ_ARTISTID"])

internal fun Metadata.artistNames() =
    (xiph["ARTISTS"]
        ?: xiph["ARTIST"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTISTS"]
        ?: mp4["©ART"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTIST"]
        ?: id3v2["TXXX:ARTISTS"]
        ?: id3v2["TPE1"]
        ?: id3v2["TXXX:ARTIST"])

internal fun Metadata.artistSortNames() =
    (xiph["ARTISTSSORT"]
        ?: xiph["ARTISTS_SORT"]
        ?: xiph["ARTISTS SORT"]
        ?: xiph["ARTISTSORT"]
        ?: xiph["ARTIST SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTISTSSORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTISTS_SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTISTS SORT"]
        ?: mp4["soar"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTISTSORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ARTIST SORT"]
        ?: id3v2["TXXX:ARTISTSSORT"]
        ?: id3v2["TXXX:ARTISTS_SORT"]
        ?: id3v2["TXXX:ARTISTS SORT"]
        ?: id3v2["TSOP"]
        ?: id3v2["TXXX:ARTISTSORT"]
        ?: id3v2["TXXX:ARTIST SORT"])

internal fun Metadata.composerMusicBrainzIds() =
    (xiph["MUSICBRAINZ_COMPOSERID"]
        ?: xiph["MUSICBRAINZ COMPOSER ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ COMPOSER ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_COMPOSERID"]
        ?: id3v2["TXXX:MUSICBRAINZ COMPOSER ID"]
        ?: id3v2["TXXX:MUSICBRAINZ_COMPOSERID"])

internal fun Metadata.composerNames() =
    (xiph["COMPOSERS"]
        ?: xiph["COMPOSER"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSERS"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSER"]
        ?: mp4["©wrt"]
        ?: id3v2["TXXX:COMPOSERS"]
        ?: id3v2["TCOM"]
        ?: id3v2["TXXX:COMPOSER"])

internal fun Metadata.conductorNames() =
    (xiph["CONDUCTORS"]
        ?: xiph["CONDUCTOR"]
        ?: mp4["----:COM.APPLE.ITUNES:CONDUCTORS"]
        ?: mp4["----:COM.APPLE.ITUNES:CONDUCTOR"]
        ?: id3v2["TXXX:CONDUCTORS"]
        ?: id3v2["TPE3"]
        ?: id3v2["TXXX:CONDUCTOR"])

internal fun Metadata.composerSortNames() =
    (xiph["COMPOSERSSORT"]
        ?: xiph["COMPOSERS_SORT"]
        ?: xiph["COMPOSERS SORT"]
        ?: xiph["COMPOSERSORT"]
        ?: xiph["COMPOSER SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSERSSORT"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSERS_SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSERS SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSERSORT"]
        ?: mp4["soco"]
        ?: mp4["soCo"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPOSER SORT"]
        ?: id3v2["TXXX:COMPOSERSSORT"]
        ?: id3v2["TXXX:COMPOSERS_SORT"]
        ?: id3v2["TXXX:COMPOSERS SORT"]
        ?: id3v2["TXXX:COMPOSERSORT"]
        ?: id3v2["TSOC"]
        ?: id3v2["TXXX:COMPOSER SORT"])

internal fun Metadata.albumArtistMusicBrainzIds() =
    (xiph["MUSICBRAINZ_ALBUMARTISTID"]
        ?: xiph["MUSICBRAINZ ALBUM ARTIST ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ ALBUM ARTIST ID"]
        ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_ALBUMARTISTID"]
        ?: id3v2["TXXX:MUSICBRAINZ ALBUM ARTIST ID"]
        ?: id3v2["TXXX:MUSICBRAINZ_ALBUMARTISTID"])

internal fun Metadata.albumArtistNames() =
    (xiph["ALBUMARTISTS"]
        ?: xiph["ALBUM_ARTISTS"]
        ?: xiph["ALBUM ARTISTS"]
        ?: xiph["ALBUMARTIST"]
        ?: xiph["ALBUM ARTIST"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTISTS"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUM_ARTISTS"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUM ARTISTS"]
        ?: mp4["aART"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTIST"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUM ARTIST"]
        ?: id3v2["TXXX:ALBUMARTISTS"]
        ?: id3v2["TXXX:ALBUM_ARTISTS"]
        ?: id3v2["TXXX:ALBUM ARTISTS"]
        ?: id3v2["TPE2"]
        ?: id3v2["TXXX:ALBUMARTIST"]
        ?: id3v2["TXXX:ALBUM ARTIST"])

internal fun Metadata.albumArtistSortNames() =
    // TSO2 is a non-standard iTunes extension.
    (xiph["ALBUMARTISTSSORT"]
        ?: xiph["ALBUMARTISTS_SORT"]
        ?: xiph["ALBUMARTISTS SORT"]
        ?: xiph["ALBUMARTISTSORT"]
        ?: xiph["ALBUM ARTIST SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTISTSSORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTISTS_SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTISTS SORT"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUMARTISTSORT"]
        ?: mp4["soaa"]
        ?: mp4["----:COM.APPLE.ITUNES:ALBUM ARTIST SORT"]
        ?: id3v2["TXXX:ALBUMARTISTSSORT"]
        ?: id3v2["TXXX:ALBUMARTISTS_SORT"]
        ?: id3v2["TXXX:ALBUMARTISTS SORT"]
        ?: id3v2["TXXX:ALBUMARTISTSORT"]
        ?: id3v2["TSO2"]
        ?: id3v2["TXXX:ALBUM ARTIST SORT"])

// Genre
internal fun Metadata.genreNames() = xiph["GENRE"] ?: mp4["©gen"] ?: mp4["gnre"] ?: id3v2["TCON"]

// Tonewise DJ metadata
private val VALID_DJ_VOCALS = setOf("vocal", "instrumental", "unknown")
private val VALID_DJ_ENERGY = setOf("low", "medium", "high", "unknown")
private val VALID_DJ_SCENES = setOf("focus", "coding", "relax", "energy", "pop")

private fun Metadata.customTag(key: String) =
    xiph[key] ?: mp4["----:COM.APPLE.ITUNES:$key"] ?: id3v2["TXXX:$key"]

internal fun Metadata.djVocals(): String? =
    customTag("DJ_VOCALS")
        ?.asSequence()
        ?.map { it.trim().lowercase() }
        ?.firstOrNull { it in VALID_DJ_VOCALS }

internal fun Metadata.djEnergy(): String? =
    customTag("DJ_ENERGY")
        ?.asSequence()
        ?.map { it.trim().lowercase() }
        ?.firstOrNull { it in VALID_DJ_ENERGY }

internal fun Metadata.djScenes(): List<String> =
    customTag("DJ_SCENE")
        .orEmpty()
        .asSequence()
        .flatMap { raw -> raw.split(';', ',', '/', '\u0000').asSequence() }
        .map { it.trim().lowercase() }
        .filter { it in VALID_DJ_SCENES }
        .distinct()
        .toList()

// Tonewise Classical 4-tuple & Mood metadata
internal fun Metadata.workName(): String? =
    (xiph["WORK"]
            ?: mp4["©wrk"]
            ?: mp4["----:COM.APPLE.ITUNES:WORK"]
            ?: id3v2["TIT1"]
            ?: id3v2["TXXX:WORK"]
            ?: xiph["GROUPING"]
            ?: xiph["CONTENTGROUP"]
            ?: mp4["©grp"])
        ?.firstOrNull()
        ?.trim()
        ?.takeIf { it.isNotEmpty() }

internal fun Metadata.movementName(): String? =
    (xiph["MOVEMENTNAME"]
            ?: xiph["MOVEMENT"]
            ?: mp4["©mvn"]
            ?: id3v2["MVNM"]
            ?: id3v2["TXXX:MOVEMENTNAME"])
        ?.firstOrNull()
        ?.trim()
        ?.takeIf { it.isNotEmpty() }

private val MOVEMENT_LEADING_INT_REGEX =
    Regex("^0*(\\d+)(?:\\s*(?:/|of\\b|\\.)\\s*.*)?$", RegexOption.IGNORE_CASE)

private val MOVEMENT_ROMAN_NUMERALS =
    mapOf(
        "I" to 1,
        "II" to 2,
        "III" to 3,
        "IV" to 4,
        "V" to 5,
        "VI" to 6,
        "VII" to 7,
        "VIII" to 8,
        "IX" to 9,
        "X" to 10,
        "XI" to 11,
        "XII" to 12,
        "XIII" to 13,
        "XIV" to 14,
        "XV" to 15,
        "XVI" to 16,
        "XVII" to 17,
        "XVIII" to 18,
        "XIX" to 19,
        "XX" to 20,
    )

private fun parseMovementNumber(raw: String): Int? {
    val trimmed = raw.trim()
    if (trimmed.isEmpty()) return null
    val intMatch = MOVEMENT_LEADING_INT_REGEX.matchEntire(trimmed)
    if (intMatch != null) {
        return intMatch.groupValues[1].toIntOrNull()?.takeIf { it > 0 }
    }
    val head = trimmed.substringBefore('/').trim().trimEnd('.').uppercase()
    return MOVEMENT_ROMAN_NUMERALS[head]
}

internal fun Metadata.movementNumber(): Int? =
    (xiph["MOVEMENTNUMBER"]
            ?: mp4["©mvi"]
            ?: id3v2["MVIN"]
            ?: id3v2["TXXX:MOVEMENTNUMBER"])
        ?.firstOrNull()
        ?.let(::parseMovementNumber)

internal fun Metadata.musicBrainzWorkId(): String? =
    (xiph["MUSICBRAINZ_WORKID"]
            ?: xiph["MUSICBRAINZ WORK ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ WORK ID"]
            ?: mp4["----:COM.APPLE.ITUNES:MUSICBRAINZ_WORKID"]
            ?: id3v2["TXXX:MUSICBRAINZ WORK ID"]
            ?: id3v2["TXXX:MUSICBRAINZ_WORKID"])
        ?.firstOrNull()
        ?.trim()
        ?.takeIf { it.isNotEmpty() }

internal fun Metadata.moods(): List<String> =
    (xiph["MOOD"]
            ?: xiph["TMOO"]
            ?: mp4["----:COM.APPLE.ITUNES:MOOD"]
            ?: id3v2["TMOO"]
            ?: id3v2["TXXX:MOOD"])
        .orEmpty()
        .asSequence()
        .flatMap { raw -> raw.split(';', ',', '/', '\u0000').asSequence() }
        .map { it.trim() }
        .filter { it.isNotEmpty() }
        .distinct()
        .toList()

internal fun Metadata.tempoBpm(): Float? {
    val candidates =
        (xiph["BPM"]
            ?: xiph["TBPM"]
            ?: xiph["TEMPO"]
            ?: mp4["tmpo"]
            ?: mp4["----:COM.APPLE.ITUNES:BPM"]
            ?: id3v2["TBPM"]
            ?: id3v2["TXXX:BPM"]
            ?: id3v2["TXXX:TEMPO"])
            .orEmpty()
    for (raw in candidates) {
        parseBpmValue(raw)?.let { return it }
    }
    return null
}

private val BPM_NUMBER_REGEX = Regex("([0-9]+(?:\\.[0-9]+)?)")

private fun parseBpmValue(raw: String): Float? {
    val cleaned = raw.trim()
    if (cleaned.isEmpty()) return null
    when (cleaned.lowercase()) {
        "very slow",
        "larghissimo",
        "largo" -> return 55f
        "slow",
        "adagio",
        "lento" -> return 76f
        "moderate",
        "andante",
        "moderato" -> return 105f
        "fast",
        "allegro" -> return 132f
        "very fast",
        "presto",
        "prestissimo" -> return 165f
    }
    val match = BPM_NUMBER_REGEX.find(cleaned) ?: return null
    val value = match.groupValues[1].toFloatOrNull() ?: return null
    return value.takeIf { it.isFinite() && it > 0f && it <= 400f }
}

// Compilation Flag
internal fun Metadata.isCompilation() =
    // TCMP is a non-standard itunes extension
    // We also only look for tags that are actually valid
    // (i.e. 1 for true, 0 for false)
    (xiph["COMPILATION"]
        ?: xiph["ITUNESCOMPILATION"]
        ?: mp4["cpil"]
        ?: mp4["----:COM.APPLE.ITUNES:COMPILATION"]
        ?: mp4["----:COM.APPLE.ITUNES:ITUNESCOMPILATION"]
        ?: id3v2["TCMP"]
        ?: id3v2["TXXX:COMPILATION"]
        ?: id3v2["TXXX:ITUNESCOMPILATION"]) == listOf("1")

// ReplayGain information
internal fun Metadata.replayGainTrackAdjustment() =
    (xiph["R128_TRACK_GAIN"]?.parseR128Adjustment()
        ?: xiph["REPLAYGAIN_TRACK_GAIN"]?.parseReplayGainAdjustment()
        ?: mp4["----:COM.APPLE.ITUNES:REPLAYGAIN_TRACK_GAIN"]?.parseReplayGainAdjustment()
        ?: id3v2["TXXX:REPLAYGAIN_TRACK_GAIN"]?.parseReplayGainAdjustment()
        ?: xiph["ITUNNORM"]?.parseItunNormAdjustment()
        ?: mp4["----:COM.APPLE.ITUNES:ITUNNORM"]?.parseItunNormAdjustment()
        ?: id3v2["TXXX:ITUNNORM"]?.parseItunNormAdjustment()
        ?: id3v2["COMM:ITUNNORM"]?.parseItunNormAdjustment())

internal fun Metadata.replayGainAlbumAdjustment() =
    (xiph["R128_ALBUM_GAIN"]?.parseR128Adjustment()
        ?: xiph["REPLAYGAIN_ALBUM_GAIN"]?.parseReplayGainAdjustment()
        ?: mp4["----:COM.APPLE.ITUNES:REPLAYGAIN_ALBUM_GAIN"]?.parseReplayGainAdjustment()
        ?: id3v2["TXXX:REPLAYGAIN_ALBUM_GAIN"]?.parseReplayGainAdjustment())

internal fun Metadata.replayGainTrackPeak(): Float? =
    (xiph["REPLAYGAIN_TRACK_PEAK"]
        ?: mp4["----:COM.APPLE.ITUNES:REPLAYGAIN_TRACK_PEAK"]
        ?: mp4["----:com.apple.itunes:replaygain_track_peak"]
        ?: id3v2["TXXX:REPLAYGAIN_TRACK_PEAK"]
        ?: id3v2["TXXX:replaygain_track_peak"])
        ?.parseReplayGainPeak()

internal fun Metadata.replayGainAlbumPeak(): Float? =
    (xiph["REPLAYGAIN_ALBUM_PEAK"]
        ?: mp4["----:COM.APPLE.ITUNES:REPLAYGAIN_ALBUM_PEAK"]
        ?: mp4["----:com.apple.itunes:replaygain_album_peak"]
        ?: id3v2["TXXX:REPLAYGAIN_ALBUM_PEAK"]
        ?: id3v2["TXXX:replaygain_album_peak"])
        ?.parseReplayGainPeak()

private fun List<String>.parseReplayGainPeak(): Float? =
    firstOrNull()
        ?.trim()
        ?.toFloatOrNull()
        ?.takeIf { it.isFinite() && it > 1e-6f && it <= 10.0f }

private fun List<String>.parseItunNormAdjustment(): Float? {
    val raw = firstOrNull() ?: return null
    val tokens =
        raw.trim()
            .split(Regex("\\s+"))
            .take(4)
            .mapNotNull { it.removePrefix("0x").removePrefix("0X").toLongOrNull(16) }
    if (tokens.size < 2) return null
    val v01 = maxOf(tokens[0], tokens[1])
    val db =
        if (v01 > 0L) {
            -10.0 * kotlin.math.log10(v01.toDouble() / 1000.0)
        } else if (tokens.size >= 4) {
            val v23 = maxOf(tokens[2], tokens[3])
            if (v23 > 0L) -10.0 * kotlin.math.log10(v23.toDouble() / 2500.0) else return null
        } else {
            return null
        }
    if (!db.isFinite()) return null
    return db.coerceIn(-24.0, 24.0).toFloat()
}

private fun List<String>.parseR128Adjustment() =
    first().replace(REPLAYGAIN_ADJUSTMENT_FILTER_REGEX, "").toFloatOrNull()?.run {
        // Convert to fixed-point and adjust to LUFS 18 to match the ReplayGain scale
        this / 256f + 5
    }

/**
 * Parse a ReplayGain adjustment into a float value.
 *
 * @return A parsed adjustment float, or null if the adjustment had invalid formatting.
 */
private fun List<String>.parseReplayGainAdjustment() =
    first().replace(REPLAYGAIN_ADJUSTMENT_FILTER_REGEX, "").toFloatOrNull()?.takeIf { it.isFinite() }

/**
 * Matches non-float information from ReplayGain adjustments. Derived from vanilla music:
 * https://github.com/vanilla-music/vanilla
 */
private val REPLAYGAIN_ADJUSTMENT_FILTER_REGEX by lazy { Regex("[^\\d.-]") }

private fun Metadata.parseId3v23Date(): Date? {
    // Assume that TDAT/TIME can refer to TYER or TORY depending on if TORY
    // is present.
    val year =
        id3v2["TORY"]?.run { first().toIntOrNull() }
            ?: id3v2["TYER"]?.run { first().toIntOrNull() }
            ?: return null

    val tdat = id3v2["TDAT"]
    return if (tdat != null && tdat.first().length == 4 && tdat.first().isDigitsOnly()) {
        // TDAT frames consist of a 4-digit string where the first two digits are
        // the month and the last two digits are the day.
        val mm = tdat.first().substring(0..1).toInt()
        val dd = tdat.first().substring(2..3).toInt()

        val time = id3v2["TIME"]
        if (time != null && time.first().length == 4 && time.first().isDigitsOnly()) {
            // TIME frames consist of a 4-digit string where the first two digits are
            // the hour and the last two digits are the minutes. No second value is
            // possible.
            val hh = time.first().substring(0..1).toInt()
            val mi = time.first().substring(2..3).toInt()
            // Able to return a full date.
            Date.from(year, mm, dd, hh, mi)
        } else {
            // Unable to parse time, just return a date
            Date.from(year, mm, dd)
        }
    } else {
        // Unable to parse month/day, just return a year
        Date.from(year)
    }
}

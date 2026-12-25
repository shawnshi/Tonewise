/*
 * Copyright (c) 2024 Auxio Project
 * TagInterpreter.kt is part of Auxio.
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
 
package org.oxycblt.musikr.tag.interpret

import java.util.concurrent.ConcurrentHashMap
import org.oxycblt.musikr.Interpretation
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.fs.File
import org.oxycblt.musikr.fs.Format
import org.oxycblt.musikr.pipeline.RawSong
import org.oxycblt.musikr.tag.Disc
import org.oxycblt.musikr.tag.Name
import org.oxycblt.musikr.tag.Placeholder
import org.oxycblt.musikr.tag.ReleaseType
import org.oxycblt.musikr.tag.ReplayGainAdjustment
import org.oxycblt.musikr.tag.format.parseId3GenreNames
import org.oxycblt.musikr.tag.parse.ParsedTags
import org.oxycblt.musikr.util.toUuidOrNull
import org.oxycblt.musikr.util.update

internal interface TagInterpreter {
    fun interpret(song: RawSong): PreSong

    companion object {
        fun new(interpretation: Interpretation): TagInterpreter = TagInterpreterImpl(interpretation)
    }
}

private class TagInterpreterImpl(private val interpretation: Interpretation) : TagInterpreter {
    private val plainNameCache = ConcurrentHashMap<String, Name.Known>()
    private val sortedNameCache = ConcurrentHashMap<Pair<String, String>, Name.Known>()

    private fun cachedName(raw: String, sort: String?): Name.Known =
        if (sort == null) {
            plainNameCache.computeIfAbsent(raw) { interpretation.naming.name(it, null) }
        } else {
            sortedNameCache.computeIfAbsent(raw to sort) { (r, s) ->
                interpretation.naming.name(r, s)
            }
        }

    private fun cachedName(raw: String?, sort: String?, placeholder: Placeholder): Name =
        if (raw != null) {
            cachedName(raw, sort)
        } else {
            Name.Unknown(placeholder)
        }

    private companion object {
        val VALID_DJ_VOCALS = setOf("vocal", "instrumental", "unknown")
        val VALID_DJ_ENERGY = setOf("low", "medium", "high", "unknown")
        val VALID_DJ_SCENES = setOf("focus", "coding", "relax", "energy", "pop")
    }

    override fun interpret(song: RawSong): PreSong {
        val individualPreArtists =
            makePreArtists(
                song.tags.artistMusicBrainzIds,
                song.tags.artistNames,
                song.tags.artistSortNames,
                interpretation,
            )
        val albumPreArtists =
            makePreArtists(
                song.tags.albumArtistMusicBrainzIds,
                song.tags.albumArtistNames,
                song.tags.albumArtistSortNames,
                interpretation,
            )
        val preAlbum =
            makePreAlbum(
                song.tags,
                song.file,
                individualPreArtists,
                albumPreArtists,
                interpretation,
            )
        val rawArtists =
            individualPreArtists.ifEmpty { albumPreArtists }.ifEmpty { listOf(unknownPreArtist()) }
        val rawGenres =
            makePreGenres(song.tags, interpretation).ifEmpty { listOf(unknownPreGenre()) }
        val composers =
            interpretation.separators
                .split(song.tags.composerNames)
                .mapNotNull { it.trim().takeIf(String::isNotEmpty) }
                .distinct()
        val conductors =
            interpretation.separators
                .split(song.tags.conductorNames)
                .mapNotNull { it.trim().takeIf(String::isNotEmpty) }
                .distinct()
        val uri = song.file.uri

        val songNameOrFile = song.tags.name ?: requireNotNull(song.file.path.name)
        val songNameOrFileWithoutExt =
            song.tags.name ?: requireNotNull(song.file.path.name).split('.').first()
        val songNameOrFileWithoutExtCorrect =
            song.tags.name ?: requireNotNull(song.file.path.name).substringBeforeLast(".")
        val albumNameOrDir = song.tags.albumName ?: song.file.path.directory.name

        val musicBrainzId = song.tags.musicBrainzId?.toUuidOrNull()
        val v363uid =
            musicBrainzId?.let { Music.UID.musicBrainz(Music.UID.Item.SONG, it) }
                ?: Music.UID.auxio(Music.UID.Item.SONG) {
                    update(songNameOrFileWithoutExtCorrect)
                    update(albumNameOrDir)
                    update(song.tags.date)

                    update(song.tags.track)
                    update(song.tags.disc)

                    update(song.tags.artistNames)
                    update(song.tags.albumArtistNames)
                }

        // I was an idiot and accidentally changed the UID spec in v4.0.0, so we need to calculate
        // the broken UID too and maintain compat for that version.
        val v400uid =
            musicBrainzId?.let { Music.UID.musicBrainz(Music.UID.Item.SONG, it) }
                ?: Music.UID.auxio(Music.UID.Item.SONG) {
                    update(songNameOrFile)
                    update(song.tags.albumName)
                    update(song.tags.date)

                    update(song.tags.track)
                    update(song.tags.disc)

                    val artistNames = interpretation.separators.split(song.tags.artistNames)
                    update(artistNames.ifEmpty { listOf(null) })
                    val albumArtistNames =
                        interpretation.separators.split(song.tags.albumArtistNames)
                    update(albumArtistNames.ifEmpty { artistNames }.ifEmpty { listOf(null) })
                }

        val v401uid =
            musicBrainzId?.let { Music.UID.musicBrainz(Music.UID.Item.SONG, it) }
                ?: Music.UID.auxio(Music.UID.Item.SONG) {
                    update(songNameOrFileWithoutExt)
                    update(albumNameOrDir)
                    update(song.tags.date)

                    update(song.tags.track)
                    update(song.tags.disc)

                    update(song.tags.artistNames)
                    update(song.tags.albumArtistNames)
                }

        return PreSong(
            v363Uid = v363uid,
            v400Uid = v400uid,
            v401Uid = v401uid,
            uri = uri,
            path = song.file.path,
            size = song.file.size,
            format = Format.infer(song.file.mimeType, song.properties.mimeType),
            modifiedMs = song.file.modifiedMs,
            addedMs = song.addedMs,
            musicBrainzId = musicBrainzId,
            name = cachedName(songNameOrFileWithoutExtCorrect, song.tags.sortName),
            rawName = songNameOrFileWithoutExtCorrect,
            track = song.tags.track,
            disc = song.tags.disc?.let { Disc(it, song.tags.subtitle) },
            date = song.tags.date,
            durationMs = song.tags.durationMs,
            bitrateKbps = song.properties.bitrateKbps,
            sampleRateHz = song.properties.sampleRateHz,
            replayGainAdjustment =
                ReplayGainAdjustment(
                    song.tags.replayGainTrackAdjustment,
                    song.tags.replayGainAlbumAdjustment,
                    song.tags.replayGainTrackPeak,
                    song.tags.replayGainAlbumPeak,
                ),
            preAlbum = preAlbum,
            preArtists = rawArtists,
            preGenres = rawGenres,
            composers = composers,
            conductors = conductors,
            djVocals = song.tags.djVocals?.trim()?.lowercase()?.takeIf { it in VALID_DJ_VOCALS },
            djEnergy = song.tags.djEnergy?.trim()?.lowercase()?.takeIf { it in VALID_DJ_ENERGY },
            djScenes =
                song.tags.djScenes
                    .asSequence()
                    .flatMap { raw -> raw.split(';', ',', '/', '\u0000').asSequence() }
                    .map { it.trim().lowercase() }
                    .filter { it in VALID_DJ_SCENES }
                    .distinct()
                    .toList(),
            workName = song.tags.workName?.trim()?.takeIf { it.isNotEmpty() },
            movementName = song.tags.movementName?.trim()?.takeIf { it.isNotEmpty() },
            movementNumber = song.tags.movementNumber,
            musicBrainzWorkId = song.tags.musicBrainzWorkId?.trim()?.takeIf { it.isNotEmpty() },
            moods = song.tags.moods.map { it.trim() }.filter { it.isNotEmpty() }.distinct(),
            tempoBpm = song.tags.tempoBpm?.takeIf { it.isFinite() && it > 0f },
            cover = song.cover,
        )
    }

    private fun makePreAlbum(
        parsedTags: ParsedTags,
        deviceFile: File,
        individualPreArtists: List<PreArtist>,
        albumPreArtists: List<PreArtist>,
        interpretation: Interpretation,
    ): PreAlbum {
        val name = parsedTags.albumName ?: deviceFile.path.directory.name
        return PreAlbum(
            musicBrainzId = parsedTags.albumMusicBrainzId?.toUuidOrNull(),
            name = cachedName(name, parsedTags.albumSortName, Placeholder.ALBUM),
            rawName = name,
            releaseType =
                ReleaseType.parse(interpretation.separators.split(parsedTags.releaseTypes))
                    ?: ReleaseType.Album(null),
            preArtists =
                PreArtistsFrom.Album(albumPreArtists).takeIf { it.preArtists.isNotEmpty() }
                    ?: PreArtistsFrom.Individual(
                        individualPreArtists.ifEmpty { listOf(unknownPreArtist()) }
                    ),
        )
    }

    private fun makePreArtists(
        rawMusicBrainzIds: List<String>,
        rawNames: List<String>,
        rawSortNames: List<String>,
        interpretation: Interpretation,
    ): List<PreArtist> {
        val musicBrainzIds = interpretation.separators.split(rawMusicBrainzIds)
        val names = interpretation.separators.split(rawNames)
        val sortNames = interpretation.separators.split(rawSortNames)
        return names.mapIndexed { i, name ->
            makePreArtist(musicBrainzIds.getOrNull(i), name, sortNames.getOrNull(i), interpretation)
        }
    }

    private fun makePreArtist(
        musicBrainzId: String?,
        rawName: String?,
        sortName: String?,
        interpretation: Interpretation,
    ): PreArtist {
        val name = cachedName(rawName, sortName, Placeholder.ARTIST)
        val musicBrainzId = musicBrainzId?.toUuidOrNull()
        return PreArtist(musicBrainzId, name, rawName)
    }

    private fun unknownPreArtist() = PreArtist(null, Name.Unknown(Placeholder.ARTIST), null)

    private fun makePreGenres(
        parsedTags: ParsedTags,
        interpretation: Interpretation,
    ): List<PreGenre> {
        val genreNames =
            parsedTags.genreNames.parseId3GenreNames()
                ?: interpretation.separators.split(parsedTags.genreNames)
        return genreNames.map { makePreGenre(it, interpretation) }
    }

    private fun makePreGenre(rawName: String?, interpretation: Interpretation) =
        PreGenre(cachedName(rawName, null, Placeholder.GENRE), rawName)

    private fun unknownPreGenre() = PreGenre(Name.Unknown(Placeholder.GENRE), null)
}

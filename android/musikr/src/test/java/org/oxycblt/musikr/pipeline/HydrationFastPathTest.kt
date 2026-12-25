/*
 * Copyright (c) 2026 Tonewise Project
 * HydrationFastPathTest.kt is part of Tonewise.
 */

package org.oxycblt.musikr.pipeline

import android.content.Context
import android.net.Uri
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.oxycblt.musikr.Interpretation
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.cache.Audio
import org.oxycblt.musikr.cache.CachedFile
import org.oxycblt.musikr.covers.Cover
import org.oxycblt.musikr.covers.CoverResult
import org.oxycblt.musikr.covers.MutableCovers
import org.oxycblt.musikr.metadata.Metadata
import org.oxycblt.musikr.fs.AddedMs
import org.oxycblt.musikr.fs.Components
import org.oxycblt.musikr.fs.File
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.fs.Volume
import org.oxycblt.musikr.metadata.Properties
import org.oxycblt.musikr.playlist.PlaylistFile
import org.oxycblt.musikr.playlist.PlaylistHandle
import org.oxycblt.musikr.playlist.db.StoredPlaylists
import org.oxycblt.musikr.playlist.interpret.PlaylistInterpreter
import org.oxycblt.musikr.tag.interpret.Naming
import org.oxycblt.musikr.tag.interpret.Separators
import org.oxycblt.musikr.tag.interpret.TagInterpreter
import org.oxycblt.musikr.tag.parse.ParsedTags
import org.oxycblt.musikr.util.correctWhitespace
import org.oxycblt.musikr.util.splitEscaped
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.oxycblt.musikr.model.LibraryFactory

@RunWith(RobolectricTestRunner::class)
class HydrationFastPathTest {
    private val testVolume =
        object : Volume.Internal {
            override val mediaStoreName = "external_primary"
            override val components = Components.parseUnix("storage/emulated/0")

            override fun resolveName(context: Context) = "Internal"
        }

    @Test
    fun splitEscaped_fastPathAndEscapes_matchExactSemantics() {
        assertEquals(emptyList<String>(), "".splitEscaped { it == ';' })
        assertEquals(listOf("Plain Value"), "Plain Value".splitEscaped { it == ';' })
        assertEquals(
            listOf("a;b", "c\\d", "e"),
            "a\\;b;c\\\\d;e".splitEscaped { it == ';' },
        )
        assertEquals(listOf("trimmed"), listOf("  trimmed  ").correctWhitespace())
        assertEquals(emptyList<String>(), listOf("   ").correctWhitespace())
    }

    @Test
    fun separators_fastPath_preservesPlainAndSplitsProtected() {
        val sep = Separators.from(";/")
        assertEquals(listOf("Glenn Gould"), sep.split(listOf("Glenn Gould")))
        assertEquals(emptyList<String>(), sep.split(listOf("   ")))
        assertEquals(listOf("AC/DC"), sep.split(listOf("AC/DC")))
        assertEquals(
            listOf("AC/DC", "Guest"),
            sep.split(listOf("AC/DC / Guest")),
        )
    }

    @Test
    fun evaluateHydrated_parallelChunksMatchSingleThreadedEvaluate() = runTest {
        val context = RuntimeEnvironment.getApplication()
        val interpretation = Interpretation(Naming.intelligent(), Separators.from(";/"))
        val cachedFiles =
            (1..320).map { i ->
                val albumIndex = i % 20
                val artistIndex = i % 10
                val file =
                    File(
                        uri = Uri.parse("content://test/track_$i.flac"),
                        path = Path(testVolume, Components.parseUnix("Music/Album_$albumIndex/$i.flac")),
                        addedMs =
                            object : AddedMs {
                                override suspend fun resolve() = i.toLong()
                            },
                        modifiedMs = i.toLong(),
                        mimeType = "audio/flac",
                        size = 1000L + i,
                        parent = null,
                    )
                CachedFile(
                    file = file,
                    audio =
                        Audio(
                            Properties("audio/flac", 200_000L, 900, 44_100),
                            ParsedTags(
                                durationMs = 200_000L,
                                name = "Track $i",
                                track = i % 16,
                                albumName = "Album $albumIndex",
                                artistNames = listOf("Artist $artistIndex"),
                                albumArtistNames = listOf("Artist $artistIndex"),
                                genreNames = listOf("Classical"),
                            ),
                            coverId = null,
                        ),
                    addedMs = i.toLong(),
                )
            }
        val emptyCovers =
            object : MutableCovers<Cover> {
                override suspend fun obtain(id: String): CoverResult<Cover> = CoverResult.Miss()

                override suspend fun create(file: File, metadata: Metadata): CoverResult<Cover> =
                    CoverResult.Miss()

                override suspend fun cleanup(excluding: Collection<Cover>) {}
            }
        val fakeStoredPlaylists =
            object : StoredPlaylists() {
                override suspend fun new(name: String, songs: List<Song>): PlaylistHandle =
                    error("Unused")

                override suspend fun read(): List<PlaylistFile> = emptyList()
            }
        val config =
            org.oxycblt.musikr.Config(
                fs =
                    object : org.oxycblt.musikr.fs.FS {
                        override suspend fun explore(files: Channel<File>) = error("Unused")

                        override fun track() = error("Unused")
                    },
                storage =
                    org.oxycblt.musikr.Storage(
                        cache =
                            object : org.oxycblt.musikr.cache.MutableCache {
                                override suspend fun read(file: File) = error("Unused")

                                override suspend fun readAll() = cachedFiles

                                override suspend fun write(cachedFile: CachedFile) = error("Unused")

                                override suspend fun writeAll(cachedFiles: List<CachedFile>) =
                                    error("Unused")

                                override suspend fun cleanup(excluding: List<CachedFile>) =
                                    error("Unused")
                            },
                        covers = emptyCovers,
                        storedPlaylists = fakeStoredPlaylists,
                    ),
                interpretation = interpretation,
            )

        val step = EvaluateStep.new(context, config, interpretation)
        val parallelLib = step.evaluateHydrated(cachedFiles, emptyList(), emptyCovers)

        val singleChannel = Channel<Extracted>(Channel.UNLIMITED)
        for (cf in cachedFiles) {
            singleChannel.send(
                RawSong(cf.file, cf.audio!!.properties, cf.audio!!.tags, null, cf.addedMs)
            )
        }
        singleChannel.close()
        val singleLib = EvaluateStep.new(context, config, interpretation).evaluate(singleChannel).library

        assertEquals(singleLib.songs.size, parallelLib.songs.size)
        assertEquals(singleLib.albums.size, parallelLib.albums.size)
        assertEquals(singleLib.artists.size, parallelLib.artists.size)
        assertEquals(singleLib.genres.size, parallelLib.genres.size)
        assertTrue(parallelLib.songs.map { it.uid }.toSet() == singleLib.songs.map { it.uid }.toSet())
    }
}

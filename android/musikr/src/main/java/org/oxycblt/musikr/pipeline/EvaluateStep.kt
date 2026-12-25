/*
 * Copyright (c) 2024 Auxio Project
 * EvaluateStep.kt is part of Auxio.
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
 
package org.oxycblt.musikr.pipeline

import android.content.Context
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import org.oxycblt.musikr.BuildConfig
import org.oxycblt.musikr.Config
import org.oxycblt.musikr.DiscoveredPlaylist
import org.oxycblt.musikr.Interpretation
import org.oxycblt.musikr.MutableLibrary
import org.oxycblt.musikr.cache.CachedFile
import org.oxycblt.musikr.covers.Cover
import org.oxycblt.musikr.covers.CoverResult
import org.oxycblt.musikr.covers.Covers
import org.oxycblt.musikr.graph.MusicGraph
import org.oxycblt.musikr.model.LibraryFactory
import org.oxycblt.musikr.playlist.PlaylistFile
import org.oxycblt.musikr.playlist.db.StoredPlaylists
import org.oxycblt.musikr.playlist.interpret.PlaylistInterpreter
import org.oxycblt.musikr.tag.interpret.TagInterpreter

internal data class EvaluatedLibrary(
    val library: MutableLibrary,
    val discoveredPlaylists: List<DiscoveredPlaylist>,
)

internal interface EvaluateStep {
    suspend fun evaluate(extractedMusic: Channel<Extracted>): EvaluatedLibrary

    suspend fun evaluateHydrated(
        cachedFiles: List<CachedFile>,
        playlists: List<PlaylistFile>,
        covers: Covers<out Cover>,
    ): MutableLibrary

    companion object {
        fun new(context: Context, config: Config, interpretation: Interpretation): EvaluateStep =
            EvaluateStepImpl(
                context,
                TagInterpreter.new(interpretation),
                PlaylistInterpreter.new(interpretation),
                config.storage.storedPlaylists,
                LibraryFactory.new(),
            )
    }
}

private class EvaluateStepImpl(
    private val context: Context,
    private val tagInterpreter: TagInterpreter,
    private val playlistInterpreter: PlaylistInterpreter,
    private val storedPlaylists: StoredPlaylists,
    private val libraryFactory: LibraryFactory,
) : EvaluateStep {
    override suspend fun evaluate(extractedMusic: Channel<Extracted>): EvaluatedLibrary {
        val builder = MusicGraph.builder()
        val discoveredPlaylists = mutableListOf<DiscoveredPlaylist>()
        for (extracted in extractedMusic) {
            when (extracted) {
                is RawSong -> builder.add(tagInterpreter.interpret(extracted))
                is RawPlaylist -> builder.add(playlistInterpreter.interpret(extracted.file))
                is DiscoveredPlaylistItem ->
                    discoveredPlaylists.add(
                        DiscoveredPlaylist(
                            uri = extracted.file.uri,
                            path = extracted.file.path,
                            modifiedMs = extracted.file.modifiedMs,
                        )
                    )
                is NotAudio -> {}
                is InvalidSong -> {}
            }
        }
        val graph = builder.build()

        // Render graph to Graphviz only when explicitly enabled for graph topology diagnostics.
        if (ENABLE_GRAPHVIZ_DUMP && BuildConfig.DEBUG) {
            val fileName = "music_graph_debug.dot"
            graph.renderToGraphviz(context, fileName)
        }

        return EvaluatedLibrary(
            libraryFactory.create(graph, storedPlaylists, playlistInterpreter),
            discoveredPlaylists,
        )
    }

    override suspend fun evaluateHydrated(
        cachedFiles: List<CachedFile>,
        playlists: List<PlaylistFile>,
        covers: Covers<out Cover>,
    ): MutableLibrary = coroutineScope {
        val coverCache = ConcurrentHashMap<String, Cover>()
        val missingCoverSentinel = Any()
        val coverMisses = ConcurrentHashMap<String, Any>()
        val workerCount =
            if (cachedFiles.size < 256) {
                1
            } else {
                Runtime.getRuntime().availableProcessors().coerceIn(2, 6)
            }
        val chunkSize = (cachedFiles.size + workerCount - 1) / workerCount
        val songChunks =
            (0 until cachedFiles.size step chunkSize).map { start ->
                val end = minOf(start + chunkSize, cachedFiles.size)
                async(Dispatchers.Default) {
                    val preSongs = ArrayList<org.oxycblt.musikr.tag.interpret.PreSong>(end - start)
                    for (i in start until end) {
                        val cf = cachedFiles[i]
                        val audio = cf.audio ?: continue
                        val cover =
                            audio.coverId?.let { id ->
                                coverCache[id]
                                    ?: if (coverMisses.containsKey(id)) {
                                        null
                                    } else {
                                        when (val res = covers.obtain(id)) {
                                            is CoverResult.Hit -> {
                                                coverCache.putIfAbsent(id, res.cover) ?: res.cover
                                            }
                                            is CoverResult.Miss -> {
                                                coverMisses.putIfAbsent(id, missingCoverSentinel)
                                                null
                                            }
                                        }
                                    }
                            }
                        preSongs.add(
                            tagInterpreter.interpret(
                                RawSong(
                                    file = cf.file,
                                    properties = audio.properties,
                                    tags = audio.tags,
                                    cover = cover,
                                    addedMs = cf.addedMs,
                                )
                            )
                        )
                    }
                    preSongs
                }
            }
        val interpretedPlaylists =
            playlists.map { playlist -> playlistInterpreter.interpret(playlist) }
        val preSongLists = songChunks.awaitAll()

        val builder = MusicGraph.builder()
        for (list in preSongLists) {
            for (preSong in list) {
                builder.add(preSong)
            }
        }
        for (prePlaylist in interpretedPlaylists) {
            builder.add(prePlaylist)
        }
        val graph = builder.build()
        libraryFactory.create(graph, storedPlaylists, playlistInterpreter)
    }

    private companion object {
        const val ENABLE_GRAPHVIZ_DUMP = false
    }
}

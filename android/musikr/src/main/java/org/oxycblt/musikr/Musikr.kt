/*
 * Copyright (c) 2024 Auxio Project
 * Musikr.kt is part of Auxio.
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
 
package org.oxycblt.musikr

import android.content.Context
import android.net.Uri
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import org.oxycblt.musikr.cache.CachedFile
import org.oxycblt.musikr.covers.CoverResult
import org.oxycblt.musikr.fs.Path
import org.oxycblt.musikr.pipeline.EvaluateStep
import org.oxycblt.musikr.pipeline.EvaluatedLibrary
import org.oxycblt.musikr.pipeline.ExploreStep
import org.oxycblt.musikr.pipeline.Explored
import org.oxycblt.musikr.pipeline.ExtractStep
import org.oxycblt.musikr.pipeline.Extracted
import org.oxycblt.musikr.pipeline.NotAudio
import org.oxycblt.musikr.pipeline.RawPlaylist
import org.oxycblt.musikr.pipeline.RawSong
import org.oxycblt.musikr.util.mapParallel
import org.oxycblt.musikr.util.merge
import org.oxycblt.musikr.util.tryAsyncWith

/**
 * A highly opinionated, multi-threaded device music library.
 *
 * Use this to load music with [run].
 *
 * Note the following:
 * 1. Musikr's API surface is intended to be primarily "stateless", with side-effects mostly
 *    contained within [Storage]. It's your job to manage long-term state.
 * 2. There are no "defaults" in Musikr. You should think carefully about the parameters you are
 *    specifying and know consider they are desirable or not.
 * 3. Musikr is currently not extendable, so if you're embedding this elsewhere you should be ready
 *    to fork and modify the source code.
 */
interface Musikr {
    /**
     * Start loading music using the given config and the configuration provided earlier.
     *
     * @param onProgress Optional callback to receive progress on the current status of the music
     *   pipeline. Warning: These events will be rapid-fire.
     * @return A handle to the newly created library alongside further cleanup.
     */
    suspend fun run(onProgress: suspend (IndexingProgress) -> Unit = {}): LibraryResult

    /**
     * Reconstruct a cached [MutableLibrary] directly from SQLite metadata cache, stored covers,
     * and stored playlists without traversing the filesystem. Returns null if the cache has no
     * complete entries yet.
     */
    suspend fun hydrateFromCache(): MutableLibrary?

    companion object {
        /**
         * Create a new instance from the given configuration.
         *
         * @param context The context to use for loading resources.
         * @param config Side-effect laden storage for use within the music loader **and** when
         *   mutating [MutableLibrary]. You should take responsibility for managing their long-term
         *   state.
         * @param interpretation The configuration to use for interpreting certain vague tags. This
         *   should be configured by the user, if possible.
         */
        fun new(context: Context, config: Config): Musikr =
            MusikrImpl(
                config,
                ExploreStep.from(context, config),
                ExtractStep.from(context, config),
                EvaluateStep.new(context, config, config.interpretation),
            )
    }
}

/** An external playlist file discovered in a playlist directory during music indexing. */
data class DiscoveredPlaylist(val uri: Uri, val path: Path, val modifiedMs: Long)

/** Simple library handle returned by [Musikr.run]. */
interface LibraryResult {
    val library: MutableLibrary
    val discoveredPlaylists: List<DiscoveredPlaylist>

    /**
     * Clean up expired resources. This should be done as soon as possible after music loading to
     * reduce storage use.
     *
     * This may have unexpected results if previous [Library]s are in circulation across your app,
     * so use it once you've fully updated your state.
     */
    suspend fun cleanup()
}

/** Music loading progress as reported by the music pipeline. */
sealed interface IndexingProgress {
    /**
     * Currently indexing and extracting tags from device music.
     *
     * @param explored The amount of music currently found from the given [Query].
     * @param loaded The amount of music that has had metadata extracted and parsed.
     */
    data class Songs(val loaded: Int, val explored: Int) : IndexingProgress

    /**
     * Currently creating the music graph alongside I/O finalization.
     *
     * There is no way to measure progress on these events.
     */
    data object Indeterminate : IndexingProgress
}

private class MusikrImpl(
    private val config: Config,
    private val exploreStep: ExploreStep,
    private val extractStep: ExtractStep,
    private val evaluateStep: EvaluateStep,
) : Musikr {
    override suspend fun run(onProgress: suspend (IndexingProgress) -> Unit) = coroutineScope {
        onProgress(IndexingProgress.Songs(0, 0))
        val explored = AtomicInteger(0)
        val loaded = AtomicInteger(0)
        val lastProgressNs = AtomicLong(0L)
        suspend fun emitProgressIfDue(force: Boolean = false) {
            val now = System.nanoTime()
            val prev = lastProgressNs.get()
            if (force || now - prev >= 150_000_000L) {
                if (force || lastProgressNs.compareAndSet(prev, now)) {
                    onProgress(IndexingProgress.Songs(loaded.get(), explored.get()))
                }
            }
        }
        val exploredChannel = Channel<Explored>(Channel.UNLIMITED)
        val exploredTask = exploreStep.explore(this, exploredChannel)
        val trackedExploredChannel = Channel<Explored>(Channel.UNLIMITED)
        val trackedExploredTask =
            tryAsyncWith(trackedExploredChannel, Dispatchers.Default) {
                for (item in exploredChannel) {
                    explored.incrementAndGet()
                    emitProgressIfDue()
                    trackedExploredChannel.send(item)
                }
            }
        val extractedChannel = Channel<Extracted>(Channel.UNLIMITED)
        val extractedTask = extractStep.extract(this, trackedExploredChannel, extractedChannel)
        val trackedExtractedChannel = Channel<Extracted>(Channel.UNLIMITED)
        val trackedExtractedTask =
            tryAsyncWith(trackedExtractedChannel, Dispatchers.Default) {
                for (item in extractedChannel) {
                    loaded.incrementAndGet()
                    emitProgressIfDue()
                    trackedExtractedChannel.send(item)
                }
                emitProgressIfDue(force = true)
                onProgress(IndexingProgress.Indeterminate)
            }
        val evaluated = evaluateStep.evaluate(trackedExtractedChannel)
        merge(exploredTask, extractedTask, trackedExploredTask, trackedExtractedTask).await()
        LibraryResultImpl(config, evaluated)
    }

    override suspend fun hydrateFromCache(): MutableLibrary? = coroutineScope {
        val cachedFiles = withContext(Dispatchers.IO) { config.storage.cache.readAll() }
        if (cachedFiles.isEmpty()) return@coroutineScope null

        val cachedChannel = Channel<CachedFile>(Channel.UNLIMITED)
        val feedTask =
            tryAsyncWith(cachedChannel, Dispatchers.IO) { ch ->
                for (cf in cachedFiles) {
                    ch.send(cf)
                }
            }

        val songChannel = Channel<Extracted>(Channel.UNLIMITED)
        val hydrateSongsTask =
            mapParallel(HYDRATE_PARALLELISM, cachedChannel, songChannel, Dispatchers.IO) { cf ->
                val audio = cf.audio ?: return@mapParallel NotAudio
                val cover =
                    audio.coverId?.let { id ->
                        when (val result = config.storage.covers.obtain(id)) {
                            is CoverResult.Hit -> result.cover
                            is CoverResult.Miss -> null
                        }
                    }
                RawSong(
                    file = cf.file,
                    properties = audio.properties,
                    tags = audio.tags,
                    cover = cover,
                    addedMs = cf.addedMs,
                )
            }

        val extractedChannel = Channel<Extracted>(Channel.UNLIMITED)
        val mergeTask =
            tryAsyncWith(extractedChannel, Dispatchers.IO) { out ->
                for (songItem in songChannel) {
                    out.send(songItem)
                }
                for (playlist in config.storage.storedPlaylists.read()) {
                    out.send(RawPlaylist(playlist))
                }
            }

        val evaluated = evaluateStep.evaluate(extractedChannel)
        awaitAll(feedTask, hydrateSongsTask, mergeTask).forEach { it.getOrThrow() }
        evaluated.library.takeIf { it.songs.isNotEmpty() }
    }

    private companion object {
        const val HYDRATE_PARALLELISM = 8
    }
}

private class LibraryResultImpl(
    private val config: Config,
    private val evaluated: EvaluatedLibrary,
) : LibraryResult {
    override val library: MutableLibrary = evaluated.library
    override val discoveredPlaylists: List<DiscoveredPlaylist> = evaluated.discoveredPlaylists

    override suspend fun cleanup() {
        config.storage.covers.cleanup(library.songs.mapNotNull { it.cover })
    }
}

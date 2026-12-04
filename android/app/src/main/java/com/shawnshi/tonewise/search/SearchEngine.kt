/*
 * Copyright (c) 2023 Auxio Project
 * SearchEngine.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.search

import android.content.Context
import dagger.hilt.android.qualifiers.ApplicationContext
import java.lang.ref.WeakReference
import java.text.Normalizer
import javax.inject.Inject
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import com.shawnshi.tonewise.music.resolve
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.Playlist
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.Name
import timber.log.Timber as L

/**
 * Implements the fuzzy-ish searching algorithm used in the search view.
 *
 * @author Alexander Capehart
 */
interface SearchEngine {
    /**
     * Begin a search.
     *
     * @param items The items to search over.
     * @param query The query to search for.
     * @return A list of items filtered by the given query.
     */
    suspend fun search(items: Items, query: String): Items

    /**
     * Input/output data to use with [SearchEngine].
     *
     * @param songs A list of [Song]s, null if empty.
     * @param albums A list of [Album]s, null if empty.
     * @param artists A list of [Artist]s, null if empty.
     * @param genres A list of [Genre]s, null if empty.
     * @param playlists A list of [Playlist], null if empty.
     */
    data class Items(
        val songs: Collection<Song>? = null,
        val albums: Collection<Album>? = null,
        val artists: Collection<Artist>? = null,
        val genres: Collection<Genre>? = null,
        val playlists: Collection<Playlist>? = null,
        val composers: Collection<Artist>? = null,
        val conductors: Collection<Artist>? = null,
    )
}

class SearchEngineImpl @Inject constructor(@ApplicationContext private val context: Context) :
    SearchEngine {
    private class IndexedItem<T : Music>(
        val item: T,
        val resolvedLower: String,
        val sortLower: String?,
        val normalizedLower: String,
        val extraLower: String,
    )

    private class IndexedBucket<T : Music>(
        val sourceRef: WeakReference<Collection<T>>,
        val size: Int,
        val entries: List<IndexedItem<T>>,
    )

    private val indexCacheLock = Any()
    private val bucketCache = ArrayList<IndexedBucket<*>>(8)

    override suspend fun search(items: SearchEngine.Items, query: String): SearchEngine.Items {
        L.d("Launching search for $query")
        val qLower = query.lowercase()
        val qNorm = normalizeForSearch(qLower)
        return SearchEngine.Items(
            songs =
                items.songs?.searchIndexed(qLower, qNorm) { song ->
                    buildString {
                        song.path.name?.let { append(it.lowercase()).append('\u0000') }
                        song.workName?.let { append(it.lowercase()).append('\u0000') }
                        song.movementName?.let { append(it.lowercase()).append('\u0000') }
                        for (c in song.composers) append(c.lowercase()).append('\u0000')
                        for (c in song.conductors) append(c.lowercase()).append('\u0000')
                    }
                },
            albums = items.albums?.searchIndexed(qLower, qNorm),
            artists = items.artists?.searchIndexed(qLower, qNorm),
            genres = items.genres?.searchIndexed(qLower, qNorm),
            playlists = items.playlists?.searchIndexed(qLower, qNorm),
            composers = items.composers?.searchIndexed(qLower, qNorm),
            conductors = items.conductors?.searchIndexed(qLower, qNorm),
        )
    }

    private fun normalizeForSearch(raw: String): String {
        val decomposed = Normalizer.normalize(raw, Normalizer.Form.NFKD)
        return NORMALIZE_POST_PROCESSING_REGEX.replace(decomposed, "").lowercase()
    }

    @Suppress("UNCHECKED_CAST")
    private suspend fun <T : Music> Collection<T>.getOrBuildIndex(
        extraExtractor: ((T) -> String)?
    ): List<IndexedItem<T>> {
        val sz = size
        synchronized(indexCacheLock) {
            val iter = bucketCache.iterator()
            while (iter.hasNext()) {
                val b = iter.next()
                val ref = b.sourceRef.get()
                if (ref == null) {
                    iter.remove()
                } else if (ref === this && b.size == sz) {
                    return (b as IndexedBucket<T>).entries
                }
            }
        }
        val entries = ArrayList<IndexedItem<T>>(sz)
        val ctx = currentCoroutineContext()
        var idx = 0
        for (item in this) {
            if ((idx++ and 0xFF) == 0) {
                ctx.ensureActive()
            }
            val name = item.name
            val resolvedLower = name.resolve(context).lowercase()
            val sortLower = (name as? Name.Known)?.sort?.lowercase()
            val normalizedLower = normalizeForSearch(resolvedLower)
            val extraLower = extraExtractor?.invoke(item) ?: ""
            entries.add(IndexedItem(item, resolvedLower, sortLower, normalizedLower, extraLower))
        }
        synchronized(indexCacheLock) {
            if (bucketCache.size >= 14) {
                bucketCache.removeAt(0)
            }
            bucketCache.add(IndexedBucket(WeakReference(this), sz, entries))
        }
        return entries
    }

    private suspend inline fun <T : Music> Collection<T>.searchIndexed(
        qLower: String,
        qNorm: String,
        noinline extraExtractor: ((T) -> String)? = null,
    ): List<T>? {
        val entries = getOrBuildIndex(extraExtractor)
        val ctx = currentCoroutineContext()
        val matches = ArrayList<T>()
        for (i in entries.indices) {
            if ((i and 0xFF) == 0) {
                ctx.ensureActive()
            }
            val entry = entries[i]
            if (entry.resolvedLower.contains(qLower) ||
                (entry.sortLower != null && entry.sortLower.contains(qLower)) ||
                (qNorm.isNotEmpty() && entry.normalizedLower.contains(qNorm)) ||
                (entry.extraLower.isNotEmpty() && entry.extraLower.contains(qLower))
            ) {
                matches.add(entry.item)
            }
        }
        return matches.ifEmpty { null }
    }

    private companion object {
        /**
         * Converts the output of [Normalizer] to remove any junk characters added by its
         * replacements, alongside punctuation.
         */
        val NORMALIZE_POST_PROCESSING_REGEX by lazy {
            Regex("(\\p{InCombiningDiacriticalMarks}+)|(\\p{Punct})")
        }
    }
}

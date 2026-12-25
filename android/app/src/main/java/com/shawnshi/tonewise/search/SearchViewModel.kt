/*
 * Copyright (c) 2021 Auxio Project
 * SearchViewModel.kt is part of Auxio.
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

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import dagger.hilt.android.lifecycle.HiltViewModel
import javax.inject.Inject
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.list.BasicHeader
import com.shawnshi.tonewise.list.Item
import com.shawnshi.tonewise.list.PlainDivider
import com.shawnshi.tonewise.list.sort.Sort
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.MusicType
import com.shawnshi.tonewise.playback.PlaySong
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.persist.PlayCountRepository
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.OmniboxFacet
import org.oxycblt.musikr.Library
import org.oxycblt.musikr.Song
import timber.log.Timber as L

/**
 * An [ViewModel] that keeps performs search operations and tracks their results.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
@HiltViewModel
class SearchViewModel
@Inject
constructor(
    private val musicRepository: MusicRepository,
    private val searchEngine: SearchEngine,
    private val searchSettings: SearchSettings,
    private val playbackSettings: PlaybackSettings,
    private val lanSyncRepository: LanSyncRepository,
    private val playCountRepository: PlayCountRepository,
) : ViewModel(), MusicRepository.UpdateListener {
    private var lastQuery: String? = null
    private var currentSearchJob: Job? = null

    /** The results of the last [search] call, if any. */
    val searchResults: StateFlow<List<Item>>
        field = MutableStateFlow(listOf<Item>())

    /** Active Omnibox structured facets selected by the user via chips or typed tokens. */
    val activeFacets: StateFlow<Set<OmniboxFacet>>
        field = MutableStateFlow(emptySet<OmniboxFacet>())

    /** Matched songs from the latest search/facet query for 1-tap Play All. */
    val matchedSongs: StateFlow<List<Song>>
        field = MutableStateFlow(listOf<Song>())

    /** The query associated with the latest completed search emission, if any. */
    val lastCompletedQuery: StateFlow<String?>
        field = MutableStateFlow<String?>(null)

    /** The [PlaySong] instructions to use when playing a [Song]. */
    val playWith
        get() = playbackSettings.playInListWith

    init {
        musicRepository.addUpdateListener(this)
    }

    override fun onCleared() {
        musicRepository.removeUpdateListener(this)
    }

    override fun onMusicChanges(changes: MusicRepository.Changes) {
        if (changes.deviceLibrary || changes.userLibrary) {
            L.d("Music changed, re-searching library")
            search(lastQuery)
        }
    }

    /**
     * Asynchronously search the music library. Results will be pushed to [searchResults]. Will
     * cancel any previous search operations started prior.
     *
     * @param query The query to search the music library for.
     */
    fun toggleFacet(facet: OmniboxFacet) {
        val next = activeFacets.value.toMutableSet()
        if (!next.add(facet)) next.remove(facet)
        activeFacets.value = next
        search(lastQuery)
    }

    fun clearFacets() {
        if (activeFacets.value.isNotEmpty()) {
            activeFacets.value = emptySet()
            search(lastQuery)
        }
    }

    fun search(query: String?) {
        // Cancel the previous background search.
        currentSearchJob?.cancel()
        lastQuery = query

        val library = musicRepository.library
        val parsed = MobileUiExperienceLogic.parseOmniboxQuery(query)
        val combinedFacets = activeFacets.value + parsed.facets
        if ((parsed.textQuery.isBlank() && combinedFacets.isEmpty()) || library == null) {
            L.d("Cannot search for the current query, aborting")
            lastCompletedQuery.value = null
            matchedSongs.value = listOf()
            searchResults.value = listOf()
            return
        }

        // Searching is time-consuming, so do it in the background with a short input debounce.
        L.d("Searching music library for $query (facets=$combinedFacets)")
        currentSearchJob =
            viewModelScope.launch(Dispatchers.Default) {
                delay(100L)
                val (items, songs) = searchImpl(library, parsed.textQuery, combinedFacets)
                ensureActive()
                lastCompletedQuery.value = query
                matchedSongs.value = songs
                searchResults.value = items
            }
    }

    private suspend fun searchImpl(
        library: Library,
        query: String,
        facets: Set<OmniboxFacet>,
    ): Pair<List<Item>, List<Song>> {
        if (facets.isNotEmpty()) {
            val baseSongs =
                if (query.isBlank()) {
                    library.songs
                } else {
                    searchEngine.search(
                        SearchEngine.Items(songs = library.songs, albums = null, artists = null, composers = null, conductors = null, genres = null, playlists = null),
                        query,
                    ).songs.orEmpty()
                }
            val nowMs = System.currentTimeMillis()
            val ninetyDaysMs = 90L * 24L * 60L * 60L * 1000L
            val filtered =
                baseSongs.filter { song ->
                    facets.all { facet ->
                        when (facet) {
                            OmniboxFacet.INSTRUMENTAL ->
                                lanSyncRepository.getEffectiveDjVocals(song).equals("instrumental", ignoreCase = true)
                            OmniboxFacet.DEEP_FOCUS ->
                                lanSyncRepository.getEffectiveDjScenes(song).any { it.contains("focus", ignoreCase = true) || it.contains("coding", ignoreCase = true) }
                            OmniboxFacet.LATE_NIGHT ->
                                lanSyncRepository.getEffectiveDjScenes(song).any { it.contains("relax", ignoreCase = true) } ||
                                    lanSyncRepository.getEffectiveDjEnergy(song).equals("low", ignoreCase = true)
                            OmniboxFacet.HI_RES -> {
                                val sr = song.sampleRateHz ?: 0
                                val mime = song.format.mimeType.lowercase()
                                sr >= 88_200 || mime.contains("dsd") || mime.contains("dsf") || mime.contains("flac") || mime.contains("alac")
                            }
                            OmniboxFacet.LOVED -> lanSyncRepository.isLoved(song)
                            OmniboxFacet.REDISCOVERY_90D -> {
                                val lastPlayed = playCountRepository.getLastPlayedMs(song)
                                lastPlayed in 1L..(nowMs - ninetyDaysMs)
                            }
                            OmniboxFacet.CLASSICAL ->
                                !song.workName.isNullOrBlank() ||
                                    song.composers.isNotEmpty() ||
                                    song.genres.any { genre ->
                                        val rawName = (genre.name as? org.oxycblt.musikr.tag.Name.Known)?.raw.orEmpty()
                                        rawName.contains("classic", ignoreCase = true) || rawName.contains("古典")
                                    }
                        }
                    }
                }
            val sortedSongs = SORT.songs(filtered)
            val listItems =
                if (sortedSongs.isEmpty()) emptyList()
                else buildList {
                    add(BasicHeader(R.string.lbl_songs))
                    addAll(sortedSongs)
                }
            return listItems to sortedSongs
        }

        val filters = searchSettings.filters

        val items =
            if (!filters.isEmpty()) {
                SearchEngine.Items(
                    songs = if (MusicType.SONGS in filters) library.songs else null,
                    albums = if (MusicType.ALBUMS in filters) library.albums else null,
                    artists = if (MusicType.ARTISTS in filters) library.artists else null,
                    composers =
                        if (MusicType.COMPOSERS in filters) musicRepository.composers else null,
                    conductors =
                        if (MusicType.CONDUCTORS in filters) musicRepository.conductors else null,
                    genres = if (MusicType.GENRES in filters) library.genres else null,
                    playlists = if (MusicType.PLAYLISTS in filters) library.playlists else null,
                )
            } else {
                SearchEngine.Items(
                    songs = library.songs,
                    albums = library.albums,
                    artists = library.artists,
                    composers = musicRepository.composers,
                    conductors = musicRepository.conductors,
                    genres = library.genres,
                    playlists = library.playlists,
                )
            }

        val results = searchEngine.search(items, query)
        val sortedSongs = results.songs?.let { SORT.songs(it) }.orEmpty()

        val built = buildList {
            results.artists?.let {
                L.d("Adding ${it.size} artists to search results")
                val header = BasicHeader(R.string.lbl_artists)
                add(header)
                addAll(SORT.artists(it))
            }
            results.composers?.let {
                L.d("Adding ${it.size} composers to search results")
                val header = BasicHeader(R.string.lbl_composers)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }
                add(header)
                addAll(SORT.artists(it))
            }
            results.conductors?.let {
                L.d("Adding ${it.size} conductors to search results")
                val header = BasicHeader(R.string.lbl_conductors)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }
                add(header)
                addAll(SORT.artists(it))
            }
            results.albums?.let {
                L.d("Adding ${it.size} albums to search results")
                val header = BasicHeader(R.string.lbl_albums)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }

                add(header)
                addAll(SORT.albums(it))
            }
            results.playlists?.let {
                L.d("Adding ${it.size} playlists to search results")
                val header = BasicHeader(R.string.lbl_playlists)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }

                add(header)
                addAll(SORT.playlists(it))
            }
            results.genres?.let {
                L.d("Adding ${it.size} genres to search results")
                val header = BasicHeader(R.string.lbl_genres)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }

                add(header)
                addAll(SORT.genres(it))
            }
            results.songs?.let {
                L.d("Adding ${it.size} songs to search results")
                val header = BasicHeader(R.string.lbl_songs)
                if (isNotEmpty()) {
                    add(PlainDivider(header))
                }

                add(header)
                addAll(sortedSongs)
            }
        }
        return built to sortedSongs
    }

    /** The current filters used for search. */
    val filters: Set<MusicType>
        get() = searchSettings.filters

    /**
     * Update the filters used by search. Will trigger a research.
     *
     * @param filters The new filters to use.
     */
    fun updateFilters(filters: Set<MusicType>) {
        searchSettings.filters = filters
        search(lastQuery)
    }

    private companion object {
        val SORT = Sort(Sort.Mode.ByName, Sort.Direction.ASCENDING)
    }
}

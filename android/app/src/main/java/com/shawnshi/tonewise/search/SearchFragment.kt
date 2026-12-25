/*
 * Copyright (c) 2021 Auxio Project
 * SearchFragment.kt is part of Auxio.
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
import android.os.Bundle
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.ItemTouchHelper
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.platform.rememberNestedScrollInteropConnection
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.edit
import androidx.core.view.isInvisible
import androidx.core.view.isVisible
import androidx.core.view.postDelayed
import androidx.core.widget.addTextChangedListener
import androidx.fragment.app.activityViewModels
import androidx.fragment.app.viewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.navigation.fragment.findNavController
import androidx.navigation.fragment.navArgs
import androidx.recyclerview.widget.GridLayoutManager
import com.google.android.material.transition.MaterialSharedAxis
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlinx.coroutines.flow.MutableStateFlow
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.databinding.FragmentSearchBinding
import com.shawnshi.tonewise.detail.DetailViewModel
import com.shawnshi.tonewise.detail.Show
import com.shawnshi.tonewise.list.Item
import com.shawnshi.tonewise.list.ListFragment
import com.shawnshi.tonewise.list.ListViewModel
import com.shawnshi.tonewise.list.PlainDivider
import com.shawnshi.tonewise.list.PlainHeader
import com.shawnshi.tonewise.list.menu.Menu
import com.shawnshi.tonewise.list.recycler.TonewiseTrackSwipeCallback
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.MusicType
import com.shawnshi.tonewise.music.MusicViewModel
import com.shawnshi.tonewise.music.PlaylistDecision
import com.shawnshi.tonewise.music.PlaylistMessage
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.playback.PlaybackDecision
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.dsp.DspControlDialog
import com.shawnshi.tonewise.playback.ui.clock.DeskClockDialog
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.sync.QuickTagDialog
import com.shawnshi.tonewise.sync.ScenesAndSyncDialog
import com.shawnshi.tonewise.sync.SessionSlotStore
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.FadingToolbarOffsetListener
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.OmniboxFacet
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.collect
import com.shawnshi.tonewise.util.collectImmediately
import com.shawnshi.tonewise.util.context
import com.shawnshi.tonewise.util.getSystemServiceCompat
import com.shawnshi.tonewise.util.navigateSafe
import com.shawnshi.tonewise.util.setFullWidthLookup
import com.shawnshi.tonewise.util.showToast
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Playlist
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.playlist.m3u.M3U
import timber.log.Timber as L

/**
 * The [ListFragment] providing search functionality for the music library.
 *
 * @author Alexander Capehart (OxygenCobalt)
 *
 * TODO: Better keyboard management
 */
@AndroidEntryPoint
class SearchFragment : ListFragment<Music, FragmentSearchBinding>() {
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var sessionSlotStore: SessionSlotStore
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    private val searchModel: SearchViewModel by viewModels()
    private val detailModel: DetailViewModel by activityViewModels()
    override val listModel: ListViewModel by activityViewModels()
    override val playbackModel: PlaybackViewModel by activityViewModels()
    override val musicModel: MusicViewModel by activityViewModels()
    private val args: SearchFragmentArgs by navArgs()
    private val searchAdapter = SearchAdapter(this)
    private val recentQueriesFlow = MutableStateFlow<List<String>>(emptyList())
    private var getContentLauncher: ActivityResultLauncher<String>? = null
    private var pendingImportTarget: Playlist? = null
    private var imm: InputMethodManager? = null
    private var launchedKeyboard = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        getContentLauncher =
            registerForActivityResult(ActivityResultContracts.GetContent()) { uri ->
                if (uri == null) {
                    L.w("No URI returned from file picker")
                    return@registerForActivityResult
                }

                L.d("Received playlist URI $uri")
                musicModel.importPlaylist(uri, pendingImportTarget)
            }
        enterTransition = MaterialSharedAxis(MaterialSharedAxis.Z, true)
        returnTransition = MaterialSharedAxis(MaterialSharedAxis.Z, false)
        exitTransition = MaterialSharedAxis(MaterialSharedAxis.Z, true)
        reenterTransition = MaterialSharedAxis(MaterialSharedAxis.Z, false)
    }

    override fun onCreateBinding(inflater: LayoutInflater) = FragmentSearchBinding.inflate(inflater)

    override fun getSelectionToolbar(binding: FragmentSearchBinding) =
        binding.searchSelectionToolbar

    override fun onBindingCreated(binding: FragmentSearchBinding, savedInstanceState: Bundle?) {
        super.onBindingCreated(binding, savedInstanceState)

        imm = binding.context.getSystemServiceCompat(InputMethodManager::class)
        recentQueriesFlow.value = loadRecentQueries(binding.context)

        // --- UI SETUP ---

        binding.searchAppbar.addOnOffsetChangedListener(
            FadingToolbarOffsetListener(binding.searchToolbar, binding.searchContent)
        )

        binding.searchNormalToolbar.apply {
            // Initialize the current filtering mode.
            setNavigationOnClickListener {
                // Keyboard is no longer needed.
                hideKeyboard()
                findNavController().navigateUp()
            }

            setOnMenuItemClickListener(this@SearchFragment)
        }

        binding.searchClearBtn.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            binding.searchEditText.setText("")
            showKeyboard(binding.searchEditText)
        }

        binding.searchFacetStrip.apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val activeFacets by searchModel.activeFacets.collectAsStateWithLifecycle()
                val matchedSongs by searchModel.matchedSongs.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    SearchOmniboxFacetStrip(
                        activeFacets = activeFacets,
                        matchedCount = matchedSongs.size,
                        onToggleFacet = { facet -> searchModel.toggleFacet(facet) },
                        onPlayMatched = {
                            if (matchedSongs.isNotEmpty()) {
                                hideKeyboard()
                                playbackModel.play(matchedSongs)
                            }
                        },
                    )
                }
            }
        }

        binding.searchDiscoveryPanel.apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val recentQueries by recentQueriesFlow.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                val libraryRevision by musicRepository.libraryRevision.collectAsStateWithLifecycle()
                val scenes by lanSyncRepository.scenes.collectAsStateWithLifecycle()
                val ctx = LocalContext.current
                val quickSuggestions =
                    remember(libraryRevision, scenes) {
                        val topGenres =
                            musicRepository.library
                                ?.genres
                                ?.sortedByDescending { it.songs.size }
                                ?.take(5)
                                ?.map { it.name.resolve(ctx) }
                                .orEmpty()
                        val topComposers =
                            musicRepository.composers
                                .sortedByDescending { it.songs.size }
                                .take(5)
                                .map { it.name.resolve(ctx) }
                        val sceneTitles = scenes.take(5).map { it.title }
                        MobileUiExperienceLogic.buildQuickSearchSuggestions(
                            topGenres = topGenres,
                            topComposers = topComposers,
                            sceneTitles = sceneTitles,
                        )
                    }

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    SearchDiscoveryContent(
                        recentQueries = recentQueries,
                        quickSuggestions = quickSuggestions,
                        onSelectQuery = { term ->
                            binding.searchEditText.setText(term)
                            binding.searchEditText.setSelection(term.length)
                            hideKeyboard()
                        },
                        onClearHistory = { clearRecentQueries(ctx) },
                        onLaunchAutoDj = {
                            hideKeyboard()
                            viewLifecycleOwner.lifecycleScope.launch {
                                val (result, ordered) =
                                    withContext(Dispatchers.Default) {
                                        lanSyncRepository.generateAutoDjPlaylist(
                                            scene = null,
                                            targetCount = AutoDjEngine.DEFAULT_TARGET_COUNT,
                                        )
                                    }
                                if (!isAdded) return@launch
                                if (ordered.isNotEmpty()) {
                                    sessionSlotStore.setActiveScene("Auto DJ · ${result.profile.periodLabel}")
                                    playbackModel.play(ordered)
                                } else {
                                    requireContext().showToast(R.string.lbl_scene_no_matches)
                                }
                            }
                        },
                        onOpenSync = {
                            hideKeyboard()
                            if (parentFragmentManager.findFragmentByTag(ScenesAndSyncDialog.TAG) == null) {
                                ScenesAndSyncDialog().show(parentFragmentManager, ScenesAndSyncDialog.TAG)
                            }
                        },
                        onOpenDsp = {
                            hideKeyboard()
                            if (parentFragmentManager.findFragmentByTag(DspControlDialog.TAG) == null) {
                                DspControlDialog.newInstance().show(parentFragmentManager, DspControlDialog.TAG)
                            }
                        },
                        onOpenClock = {
                            hideKeyboard()
                            if (parentFragmentManager.findFragmentByTag(DeskClockDialog.TAG) == null) {
                                DeskClockDialog().show(parentFragmentManager, DeskClockDialog.TAG)
                            }
                        },
                    )
                }
            }
        }

        binding.searchEditText.apply {
            addTextChangedListener { text ->
                val trimmed = text?.toString()?.trim()
                binding.searchClearBtn.isVisible = !trimmed.isNullOrEmpty()
                binding.searchDiscoveryPanel.isVisible =
                    trimmed.isNullOrEmpty() && searchModel.activeFacets.value.isEmpty()
                // Run the search with the updated text as the query
                searchModel.search(trimmed)
            }
            setOnEditorActionListener { _, actionId, _ ->
                if (actionId == EditorInfo.IME_ACTION_SEARCH) {
                    val trimmed = text?.toString()?.trim().orEmpty()
                    if (trimmed.length >= 2) {
                        saveRecentQuery(context, trimmed)
                    }
                    hideKeyboard()
                    true
                } else {
                    false
                }
            }

            val initialQuery = args.query
            if (!initialQuery.isNullOrBlank()) {
                if (text.isNullOrEmpty()) {
                    setText(initialQuery)
                }
                binding.searchClearBtn.isVisible = true
                binding.searchDiscoveryPanel.isVisible = false
                launchedKeyboard = true
            } else {
                binding.searchClearBtn.isVisible = false
                binding.searchDiscoveryPanel.isVisible = true
                if (!launchedKeyboard) {
                    // Auto-open the keyboard when this view is shown
                    L.d("Keyboard is not shown yet")
                    showKeyboard(this)
                    launchedKeyboard = true
                }
            }
        }

        binding.searchEmptyResetBtn.apply {
            cornerRadius =
                if (uiSettings.roundMode) (6f * resources.displayMetrics.density).toInt() else 0
            setOnClickListener {
                searchModel.clearFacets()
                binding.searchEditText.setText("")
                showKeyboard(binding.searchEditText)
            }
        }

        val filters = searchModel.filters
        binding.searchFilterSongs.isChecked = MusicType.SONGS in filters
        binding.searchFilterAlbums.isChecked = MusicType.ALBUMS in filters
        binding.searchFilterArtists.isChecked = MusicType.ARTISTS in filters
        binding.searchFilterComposers.isChecked = MusicType.COMPOSERS in filters
        binding.searchFilterConductors.isChecked = MusicType.CONDUCTORS in filters
        binding.searchFilterGenres.isChecked = MusicType.GENRES in filters
        binding.searchFilterPlaylists.isChecked = MusicType.PLAYLISTS in filters
        binding.searchFilters.apply {
            setOnCheckedStateChangeListener { group, ids ->
                group.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                val filters =
                    ids.mapNotNullTo(mutableSetOf()) {
                        when (it) {
                            R.id.search_filter_songs -> MusicType.SONGS
                            R.id.search_filter_albums -> MusicType.ALBUMS
                            R.id.search_filter_artists -> MusicType.ARTISTS
                            R.id.search_filter_composers -> MusicType.COMPOSERS
                            R.id.search_filter_conductors -> MusicType.CONDUCTORS
                            R.id.search_filter_genres -> MusicType.GENRES
                            R.id.search_filter_playlists -> MusicType.PLAYLISTS
                            else -> null
                        }
                    }
                searchModel.updateFilters(filters)
            }
        }

        binding.searchRecycler.apply {
            adapter = searchAdapter
            (layoutManager as GridLayoutManager).setFullWidthLookup {
                val item =
                    searchAdapter.currentList.getOrElse(it) {
                        return@setFullWidthLookup false
                    }
                item is PlainDivider || item is PlainHeader
            }
            ItemTouchHelper(
                    TonewiseTrackSwipeCallback(
                        context = requireContext(),
                        resolveSong = { pos -> searchAdapter.currentList.getOrNull(pos) as? Song },
                        isSelectionActive = { listModel.selected.value.isNotEmpty() },
                        isLoved = { song -> lanSyncRepository.isLoved(song) },
                        isSwipeable = { vh ->
                            val pos = vh.bindingAdapterPosition
                            pos != androidx.recyclerview.widget.RecyclerView.NO_POSITION &&
                                searchAdapter.currentList.getOrNull(pos) is Song
                        },
                        onPlayNext = { song ->
                            playbackModel.playNext(song)
                            requireContext().showToast(R.string.lng_queue_added)
                        },
                        onAddToQueue = { song ->
                            playbackModel.addToQueue(song)
                            requireContext().showToast(R.string.lng_queue_added)
                        },
                        onToggleLove = { song ->
                            val nextLoved = !lanSyncRepository.isLoved(song)
                            lanSyncRepository.enqueueTagMutation(song, "rating", if (nextLoved) "5" else "0")
                            requireContext().showToast(
                                if (nextLoved) R.string.lbl_swipe_love else R.string.lbl_swipe_unlove
                            )
                        },
                        onQuickTag = { song ->
                            if (parentFragmentManager.findFragmentByTag(QuickTagDialog.TAG) == null) {
                                QuickTagDialog.newInstance(song.uid.toString())
                                    .show(parentFragmentManager, QuickTagDialog.TAG)
                            }
                        },
                    )
                )
                .attachToRecyclerView(this)
        }

        // --- VIEWMODEL SETUP ---

        collectImmediately(searchModel.searchResults, ::updateSearchResults)
        collectImmediately(searchModel.activeFacets) { facets ->
            val currentText = binding.searchEditText.text?.toString()?.trim()
            binding.searchDiscoveryPanel.isVisible = currentText.isNullOrEmpty() && facets.isEmpty()
        }
        collectImmediately(listModel.selected, ::updateSelection)
        collect(listModel.menu.flow, ::handleMenu)
        collect(musicModel.playlistDecision.flow, ::handlePlaylistDecision)
        collect(musicModel.playlistMessage.flow, ::handlePlaylistMessage)
        collectImmediately(
            playbackModel.song,
            playbackModel.parent,
            playbackModel.isPlaying,
            ::updatePlayback,
        )
        collect(playbackModel.playbackDecision.flow, ::handlePlaybackDecision)
        collect(detailModel.toShow.flow, ::handleShow)
    }

    override fun onDestroyBinding(binding: FragmentSearchBinding) {
        super.onDestroyBinding(binding)
        binding.searchNormalToolbar.setOnMenuItemClickListener(null)
        binding.searchRecycler.adapter = null
    }

    override fun onRealClick(item: Music) {
        val currentQuery = binding?.searchEditText?.text?.toString()?.trim().orEmpty()
        if (currentQuery.length >= 2) {
            saveRecentQuery(requireContext(), currentQuery)
        }
        when (item) {
            is Song -> playbackModel.play(item, searchModel.playWith)
            is Album -> detailModel.showAlbum(item)
            is Artist -> detailModel.showArtist(item)
            is Genre -> detailModel.showGenre(item)
            is Playlist -> detailModel.showPlaylist(item)
        }
    }

    override fun onOpenMenu(item: Music) {
        when (item) {
            is Song -> listModel.openMenu(R.menu.song, item, searchModel.playWith)
            is Album -> listModel.openMenu(R.menu.album, item)
            is Artist -> listModel.openMenu(R.menu.parent, item)
            is Genre -> listModel.openMenu(R.menu.parent, item)
            is Playlist -> listModel.openMenu(R.menu.playlist, item)
        }
    }

    private fun updateSearchResults(results: List<Item>) {
        val binding = requireBinding()
        val currentQuery = binding.searchEditText.text?.toString()?.trim()
        val hasFacets = searchModel.activeFacets.value.isNotEmpty()
        val showEmpty =
            results.isEmpty() &&
                (!currentQuery.isNullOrEmpty() || hasFacets) &&
                searchModel.lastCompletedQuery.value == currentQuery
        // Don't show the RecyclerView (and it's stray overscroll effects) when there
        // are no results.
        binding.searchRecycler.isInvisible = results.isEmpty()
        binding.searchEmptyState.isVisible = showEmpty
        searchAdapter.update(results.toMutableList(), null) {
            val currentBinding = this@SearchFragment.binding ?: return@update
            L.d("Update finished, scrolling to top")
            currentBinding.searchRecycler.scrollToPosition(0)
            if (results.isEmpty()) {
                // Expand the appbar when we no longer have results.
                // This way the user can't softlock themselves by scrolling then
                // switching to an empty-result query.
                currentBinding.searchAppbar.expandWithScrollingRecycler()
            }
        }
    }

    private fun handleShow(show: Show?) {
        when (show) {
            is Show.SongDetails -> {
                L.d("Navigating to ${show.song}")
                findNavController().navigateSafe(SearchFragmentDirections.showSong(show.song.uid))
            }
            is Show.SongAlbumDetails -> {
                L.d("Navigating to the album of ${show.song}")
                findNavController()
                    .navigateSafe(SearchFragmentDirections.showAlbum(show.song.album.uid))
            }
            is Show.AlbumDetails -> {
                L.d("Navigating to ${show.album}")
                findNavController().navigateSafe(SearchFragmentDirections.showAlbum(show.album.uid))
            }
            is Show.ArtistDetails -> {
                L.d("Navigating to ${show.artist}")
                findNavController()
                    .navigateSafe(SearchFragmentDirections.showArtist(show.artist.uid))
            }
            is Show.SongArtistDecision -> {
                L.d("Navigating to artist choices for ${show.song}")
                findNavController()
                    .navigateSafe(SearchFragmentDirections.showArtistChoices(show.song.uid))
            }
            is Show.AlbumArtistDecision -> {
                L.d("Navigating to artist choices for ${show.album}")
                findNavController()
                    .navigateSafe(SearchFragmentDirections.showArtistChoices(show.album.uid))
            }
            is Show.GenreDetails -> {
                L.d("Navigating to ${show.genre}")
                findNavController().navigateSafe(SearchFragmentDirections.showGenre(show.genre.uid))
            }
            is Show.PlaylistDetails -> {
                L.d("Navigating to ${show.playlist}")
                findNavController()
                    .navigateSafe(SearchFragmentDirections.showPlaylist(show.playlist.uid))
            }
            is Show.SearchQuery -> {
                L.d("Updating search query to ${show.query}")
                requireBinding().searchEditText.setText(show.query)
                detailModel.toShow.consume()
            }
            null -> {}
        }

        // Keyboard is no longer needed.
        hideKeyboard()
    }

    private fun handleMenu(menu: Menu?) {
        if (menu == null) return
        val directions =
            when (menu) {
                is Menu.ForSong -> SearchFragmentDirections.openSongMenu(menu.parcel)
                is Menu.ForAlbum -> SearchFragmentDirections.openAlbumMenu(menu.parcel)
                is Menu.ForArtist -> SearchFragmentDirections.openArtistMenu(menu.parcel)
                is Menu.ForGenre -> SearchFragmentDirections.openGenreMenu(menu.parcel)
                is Menu.ForPlaylist -> SearchFragmentDirections.openPlaylistMenu(menu.parcel)
                is Menu.ForSelection -> SearchFragmentDirections.openSelectionMenu(menu.parcel)
            }
        findNavController().navigateSafe(directions)
        // Keyboard is no longer needed.
        hideKeyboard()
    }

    private fun updateSelection(selected: List<Music>) {
        searchAdapter.setSelected(selected.toSet())
        val binding = requireBinding()
        if (selected.isNotEmpty()) {
            binding.searchSelectionToolbar.title = getString(R.string.fmt_selected, selected.size)
            if (binding.searchToolbar.setVisible(R.id.search_selection_toolbar)) {
                // New selection started, show the keyboard to make selection easier and
                // restore the appbar as well
                L.d("Significant selection occurred, hiding keyboard & expanding AppBar")
                hideKeyboard()
                binding.searchAppbar.expandWithScrollingRecycler()
            }
        } else {
            binding.searchToolbar.setVisible(R.id.search_normal_toolbar)
        }
    }

    private fun handlePlaylistDecision(decision: PlaylistDecision?) {
        if (decision == null) return
        val directions =
            when (decision) {
                is PlaylistDecision.Import -> {
                    L.d("Importing playlist")
                    pendingImportTarget = decision.target
                    requireNotNull(getContentLauncher) {
                            "Content picker launcher was not available"
                        }
                        .launch(M3U.MIME_TYPE)
                    musicModel.playlistDecision.consume()
                    return
                }
                is PlaylistDecision.Rename -> {
                    L.d("Renaming ${decision.playlist}")
                    SearchFragmentDirections.renamePlaylist(
                        decision.playlist.uid,
                        decision.template,
                        decision.applySongs.map { it.uid }.toTypedArray(),
                        decision.reason,
                    )
                }
                is PlaylistDecision.Delete -> {
                    L.d("Deleting ${decision.playlist}")
                    SearchFragmentDirections.deletePlaylist(decision.playlist.uid)
                }
                is PlaylistDecision.Export -> {
                    L.d("Exporting ${decision.playlist}")
                    SearchFragmentDirections.exportPlaylist(decision.playlist.uid)
                }
                is PlaylistDecision.Add -> {
                    L.d("Adding ${decision.songs.size} to a playlist")
                    SearchFragmentDirections.addToPlaylist(
                        decision.songs.map { it.uid }.toTypedArray()
                    )
                }
                is PlaylistDecision.New -> {
                    error("Unexpected decision $decision")
                }
            }
        findNavController().navigateSafe(directions)
    }

    private fun handlePlaylistMessage(message: PlaylistMessage?) {
        if (message == null) return
        requireContext().showToast(message.stringRes)
        musicModel.playlistMessage.consume()
    }

    private fun updatePlayback(song: Song?, parent: MusicParent?, isPlaying: Boolean) {
        searchAdapter.setPlaying(parent ?: song, isPlaying)
    }

    private fun handlePlaybackDecision(decision: PlaybackDecision?) {
        if (decision == null) return
        val directions =
            when (decision) {
                is PlaybackDecision.PlayFromArtist -> {
                    L.d("Launching play from artist dialog for $decision")
                    SearchFragmentDirections.playFromArtist(decision.song.uid)
                }
                is PlaybackDecision.PlayFromGenre -> {
                    L.d("Launching play from artist dialog for $decision")
                    SearchFragmentDirections.playFromGenre(decision.song.uid)
                }
            }
        findNavController().navigateSafe(directions)
    }

    /**
     * Safely focus the keyboard on a particular [View].
     *
     * @param view The [View] to focus the keyboard on.
     */
    private fun showKeyboard(view: View) {
        L.d("Launching keyboard")
        view.apply {
            requestFocus()
            post {
                imm?.showSoftInput(view, InputMethodManager.SHOW_IMPLICIT)
            }
        }
    }

    /** Safely hide the keyboard from this view. */
    private fun hideKeyboard() {
        L.d("Hiding keyboard")
        requireNotNull(imm) { "InputMethodManager was not available" }
            .hideSoftInputFromWindow(requireView().windowToken, InputMethodManager.HIDE_NOT_ALWAYS)
    }

    private fun loadRecentQueries(context: Context): List<String> {
        val prefs = context.getSharedPreferences(PREFS_SEARCH_HISTORY, Context.MODE_PRIVATE)
        return MobileUiExperienceLogic.parseRecentQueries(prefs.getString(KEY_RECENT_QUERIES, null))
    }

    private fun saveRecentQuery(context: Context, query: String) {
        val next = MobileUiExperienceLogic.recordRecentQuery(recentQueriesFlow.value, query)
        recentQueriesFlow.value = next
        context.getSharedPreferences(PREFS_SEARCH_HISTORY, Context.MODE_PRIVATE).edit {
            putString(KEY_RECENT_QUERIES, MobileUiExperienceLogic.serializeRecentQueries(next))
        }
    }

    private fun clearRecentQueries(context: Context) {
        recentQueriesFlow.value = emptyList()
        context.getSharedPreferences(PREFS_SEARCH_HISTORY, Context.MODE_PRIVATE).edit {
            remove(KEY_RECENT_QUERIES)
        }
    }

    private companion object {
        const val PREFS_SEARCH_HISTORY = "tonewise_search_history"
        const val KEY_RECENT_QUERIES = "recent_queries"
    }
}

@Composable
private fun SearchOmniboxFacetStrip(
    activeFacets: Set<OmniboxFacet>,
    matchedCount: Int,
    onToggleFacet: (OmniboxFacet) -> Unit,
    onPlayMatched: () -> Unit,
) {
    val haptic = LocalHapticFeedback.current
    val accentInk = LocalTonewiseAccentInk.current
    val facetItems =
        listOf(
            OmniboxFacet.INSTRUMENTAL to R.string.lbl_omnibox_facet_instrumental,
            OmniboxFacet.DEEP_FOCUS to R.string.lbl_omnibox_facet_focus,
            OmniboxFacet.LATE_NIGHT to R.string.lbl_omnibox_facet_relax,
            OmniboxFacet.HI_RES to R.string.lbl_omnibox_facet_hires,
            OmniboxFacet.LOVED to R.string.lbl_omnibox_facet_loved,
            OmniboxFacet.REDISCOVERY_90D to R.string.lbl_omnibox_facet_90d,
            OmniboxFacet.CLASSICAL to R.string.lbl_omnibox_facet_classical,
        )
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .horizontalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 6.dp),
        horizontalArrangement = Arrangement.spacedBy(6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (activeFacets.isNotEmpty() && matchedCount > 0) {
            Box(
                modifier =
                    Modifier.defaultMinSize(minHeight = 36.dp)
                        .clip(MaterialTheme.shapes.small)
                        .background(MaterialTheme.colorScheme.primary)
                        .clickable {
                            haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            onPlayMatched()
                        }
                        .padding(horizontal = 12.dp, vertical = 8.dp),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    text = stringResource(R.string.lbl_omnibox_play_all, matchedCount),
                    style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                    color = MaterialTheme.colorScheme.onPrimary,
                    maxLines = 1,
                )
            }
        }
        for ((facet, labelRes) in facetItems) {
            val selected = facet in activeFacets
            Box(
                modifier =
                    Modifier.defaultMinSize(minHeight = 36.dp)
                        .clip(MaterialTheme.shapes.small)
                        .border(
                            width = 1.dp,
                            color =
                                if (selected) accentInk
                                else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.75f),
                            shape = MaterialTheme.shapes.small,
                        )
                        .background(
                            if (selected) accentInk.copy(alpha = 0.14f)
                            else MaterialTheme.colorScheme.surfaceContainerLow
                        )
                        .clickable {
                            haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            onToggleFacet(facet)
                        }
                        .padding(horizontal = 11.dp, vertical = 8.dp),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    text = stringResource(labelRes),
                    style = MaterialTheme.typography.labelSmall,
                    fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                    color = if (selected) accentInk else MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                )
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun SearchDiscoveryContent(
    recentQueries: List<String>,
    quickSuggestions: List<String>,
    onSelectQuery: (String) -> Unit,
    onClearHistory: () -> Unit,
    onLaunchAutoDj: () -> Unit,
    onOpenSync: () -> Unit,
    onOpenDsp: () -> Unit,
    onOpenClock: () -> Unit,
) {
    val nestedScroll = rememberNestedScrollInteropConnection()
    val haptic = LocalHapticFeedback.current
    val accentInk = LocalTonewiseAccentInk.current

    Surface(modifier = Modifier.fillMaxSize(), color = Color.Transparent) {
        Column(
            modifier =
                Modifier.fillMaxSize()
                    .nestedScroll(nestedScroll)
                    .verticalScroll(rememberScrollState())
                    .navigationBarsPadding()
                    .padding(start = 16.dp, end = 16.dp, top = 12.dp, bottom = 104.dp),
            verticalArrangement = Arrangement.spacedBy(20.dp),
        ) {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                SearchDiscoveryHeader(stringResource(R.string.lbl_omnibox_actions), accentInk)
                val actions =
                    listOf(
                        stringResource(R.string.lbl_omnibox_act_autodj) to onLaunchAutoDj,
                        stringResource(R.string.lbl_omnibox_act_sync) to onOpenSync,
                        stringResource(R.string.lbl_omnibox_act_dsp) to onOpenDsp,
                        stringResource(R.string.lbl_omnibox_act_clock) to onOpenClock,
                    )
                for (pair in actions.chunked(2)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        for ((label, action) in pair) {
                            Box(
                                modifier =
                                    Modifier.weight(1f)
                                        .defaultMinSize(minHeight = 48.dp)
                                        .clip(MaterialTheme.shapes.small)
                                        .border(
                                            1.dp,
                                            MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.7f),
                                            MaterialTheme.shapes.small,
                                        )
                                        .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                        .clickable {
                                            haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            action()
                                        }
                                        .padding(horizontal = 12.dp, vertical = 12.dp),
                                contentAlignment = Alignment.CenterStart,
                            ) {
                                Text(
                                    text = label,
                                    style = MaterialTheme.typography.bodySmall,
                                    fontWeight = FontWeight.Medium,
                                    color = MaterialTheme.colorScheme.onSurface,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                        }
                    }
                }
            }
            if (recentQueries.isNotEmpty()) {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        SearchDiscoveryHeader(stringResource(R.string.lbl_search_recent), accentInk)
                        TextButton(
                            onClick = {
                                haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                onClearHistory()
                            }
                        ) {
                            Text(
                                text = stringResource(R.string.lbl_clear_history),
                                style = MaterialTheme.typography.labelMedium,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                    FlowRow(
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        for (query in recentQueries) {
                            SearchDiscoveryChip(
                                label = query,
                                accentInk = accentInk,
                                highlighted = false,
                                onClick = {
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    onSelectQuery(query)
                                },
                            )
                        }
                    }
                }
            }

            if (quickSuggestions.isNotEmpty()) {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    SearchDiscoveryHeader(stringResource(R.string.lbl_search_discover), accentInk)
                    FlowRow(
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        for (term in quickSuggestions) {
                            SearchDiscoveryChip(
                                label = term,
                                accentInk = accentInk,
                                highlighted = true,
                                onClick = {
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    onSelectQuery(term)
                                },
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun SearchDiscoveryHeader(title: String, accentInk: Color) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Box(
            modifier =
                Modifier.width(2.5.dp)
                    .height(14.dp)
                    .background(accentInk)
        )
        Text(
            text = title,
            fontSize = 14.sp,
            fontWeight = FontWeight.SemiBold,
            letterSpacing = 0.6.sp,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

@Composable
private fun SearchDiscoveryChip(
    label: String,
    accentInk: Color,
    highlighted: Boolean,
    onClick: () -> Unit,
) {
    Box(
        modifier =
            Modifier.defaultMinSize(minHeight = 48.dp)
                .clip(MaterialTheme.shapes.small)
                .border(
                    width = 1.dp,
                    color =
                        if (highlighted) accentInk.copy(alpha = 0.5f)
                        else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.7f),
                    shape = MaterialTheme.shapes.small,
                )
                .background(
                    if (highlighted) accentInk.copy(alpha = 0.08f)
                    else MaterialTheme.colorScheme.surfaceContainerLow
                )
                .clickable(onClick = onClick)
                .padding(horizontal = 14.dp, vertical = 12.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.bodySmall,
            fontWeight = if (highlighted) FontWeight.Medium else FontWeight.Normal,
            color = if (highlighted) accentInk else MaterialTheme.colorScheme.onSurface,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

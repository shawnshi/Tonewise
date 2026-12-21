/*
 * Copyright (c) 2021 Auxio Project
 * DetailViewModel.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.detail

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import dagger.hilt.android.lifecycle.HiltViewModel
import javax.inject.Inject
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.detail.list.BioItem
import com.shawnshi.tonewise.detail.list.DiscDivider
import com.shawnshi.tonewise.detail.list.DiscHeader
import com.shawnshi.tonewise.detail.list.EditHeader
import com.shawnshi.tonewise.detail.list.SongProperty
import com.shawnshi.tonewise.detail.list.SortHeader
import com.shawnshi.tonewise.list.BasicHeader
import com.shawnshi.tonewise.list.Item
import com.shawnshi.tonewise.list.ListSettings
import com.shawnshi.tonewise.list.PlainDivider
import com.shawnshi.tonewise.list.PlainHeader
import com.shawnshi.tonewise.list.adapter.UpdateInstructions
import com.shawnshi.tonewise.list.sort.Sort
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.MusicType
import com.shawnshi.tonewise.playback.PlaySong
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.persist.PlayCountRepository
import com.shawnshi.tonewise.util.Event
import com.shawnshi.tonewise.util.MutableEvent
import com.shawnshi.tonewise.util.unlikelyToBeNull
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Genre
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Playlist
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.Name
import timber.log.Timber as L

/**
 * [ViewModel] that manages the Song, Album, Artist, and Genre detail views. Keeps track of the
 * current item they are showing, sub-data to display, and configuration.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
@HiltViewModel
class DetailViewModel
@Inject
constructor(
    private val listSettings: ListSettings,
    private val musicRepository: MusicRepository,
    private val playbackSettings: PlaybackSettings,
    private val playCountRepository: PlayCountRepository,
    private val musicBioRepository: MusicBioRepository,
    detailGeneratorFactory: DetailGenerator.Factory,
) : ViewModel(), DetailGenerator.Invalidator {
    /**
     * A [Show] command that is awaiting a view capable of responding to it. Null if none currently.
     */
    val toShow: Event<Show>
        field = MutableEvent<Show>()

    // --- SONG ---

    /** The current [Song] to display. Null if there is nothing to show. */
    val currentSong: StateFlow<Song?>
        field = MutableStateFlow<Song?>(null)

    /** The current properties of [currentSong]. Empty if nothing to show. */
    val currentSongProperties: StateFlow<List<SongProperty>>
        field = MutableStateFlow<List<SongProperty>>(listOf())

    // --- ALBUM ---

    /** The current [Album] to display. Null if there is nothing to show. */
    val currentAlbum: StateFlow<Album?>
        field = MutableStateFlow<Album?>(null)

    /** The current list data derived from [currentAlbum]. */
    val albumSongList: StateFlow<List<Item>>
        field = MutableStateFlow(listOf<Item>())

    /** Instructions for updating [albumSongList] in the UI. */
    val albumSongInstructions: Event<UpdateInstructions>
        field = MutableEvent<UpdateInstructions>()

    /** The current [Sort] used for [Song]s in [albumSongList]. */
    val albumSongSort: Sort
        get() = listSettings.albumSongSort

    /** The [PlaySong] instructions to use when playing a [Song] from [Album] details. */
    val playInAlbumWith
        get() = playbackSettings.inParentPlaybackMode ?: PlaySong.FromAlbum

    // --- ARTIST ---

    /** The current [Artist] to display. Null if there is nothing to show. */
    val currentArtist: StateFlow<Artist?>
        field = MutableStateFlow<Artist?>(null)

    private val _artistSongList = MutableStateFlow(listOf<Item>())

    /** The current list derived from [currentArtist]. */
    val artistSongList: StateFlow<List<Item>> = _artistSongList

    /** Instructions for updating [artistSongList] in the UI. */
    val artistSongInstructions: Event<UpdateInstructions>
        field = MutableEvent<UpdateInstructions>()

    /** The current [Sort] used for [Song]s in [artistSongList]. */
    val artistSongSort: Sort
        get() = listSettings.artistSongSort

    /** The [PlaySong] instructions to use when playing a [Song] from [Artist] details. */
    val playInArtistWith
        get() = playbackSettings.inParentPlaybackMode ?: PlaySong.FromArtist(currentArtist.value)

    // --- GENRE ---

    /** The current [Genre] to display. Null if there is nothing to show. */
    val currentGenre: StateFlow<Genre?>
        field = MutableStateFlow<Genre?>(null)

    private val _genreSongList = MutableStateFlow(listOf<Item>())

    /** The current list data derived from [currentGenre]. */
    val genreSongList: StateFlow<List<Item>> = _genreSongList

    /** Instructions for updating [artistSongList] in the UI. */
    val genreSongInstructions: Event<UpdateInstructions>
        field = MutableEvent<UpdateInstructions>()

    /** The current [Sort] used for [Song]s in [genreSongList]. */
    val genreSongSort: Sort
        get() = listSettings.genreSongSort

    /** The [PlaySong] instructions to use when playing a [Song] from [Genre] details. */
    val playInGenreWith
        get() = playbackSettings.inParentPlaybackMode ?: PlaySong.FromGenre(currentGenre.value)

    // --- PLAYLIST ---

    /** The current [Playlist] to display. Null if there is nothing to do. */
    val currentPlaylist: StateFlow<Playlist?>
        field = MutableStateFlow<Playlist?>(null)

    private val _playlistSongList = MutableStateFlow(listOf<Item>())

    /** The current list data derived from [currentPlaylist] */
    val playlistSongList: StateFlow<List<Item>> = _playlistSongList

    /** Instructions for updating [playlistSongList] in the UI. */
    val playlistSongInstructions: Event<UpdateInstructions>
        field = MutableEvent<UpdateInstructions>()

    /**
     * The new playlist songs created during the current editing session. Null if no editing session
     * is occurring.
     */
    val editedPlaylist: StateFlow<List<Song>?>
        field = MutableStateFlow<List<Song>?>(null)

    /** The [PlaySong] instructions to use when playing a [Song] from [Genre] details. */
    val playInPlaylistWith
        get() =
            playbackSettings.inParentPlaybackMode
                ?: PlaySong.FromPlaylist(unlikelyToBeNull(currentPlaylist.value))

    private val detailGenerator = detailGeneratorFactory.create(this)
    private var albumInvalidateJob: Job? = null
    private var artistInvalidateJob: Job? = null
    private var genreInvalidateJob: Job? = null

    init {
        detailGenerator.attach()
        viewModelScope.launch {
            playCountRepository.updates.collect {
                currentSong.value?.let(::refreshAudioInfo)
                if (it > 0L) {
                    if (currentAlbum.value != null) {
                        invalidate(MusicType.ALBUMS, null)
                    }
                    if (currentArtist.value != null) {
                        invalidate(MusicType.ARTISTS, null)
                    }
                }
            }
        }
        viewModelScope.launch {
            musicBioRepository.updates.collect {
                if (it > 0L) {
                    if (currentAlbum.value != null) {
                        invalidate(MusicType.ALBUMS, null)
                    }
                    if (currentArtist.value != null) {
                        invalidate(MusicType.ARTISTS, null)
                    }
                }
            }
        }
    }

    override fun onCleared() {
        detailGenerator.release()
    }

    override fun invalidate(type: MusicType, replace: Int?) {
        when (type) {
            MusicType.ALBUMS -> {
                val uid = currentAlbum.value?.uid ?: return
                albumInvalidateJob?.cancel()
                albumInvalidateJob =
                    viewModelScope.launch {
                        val album = withContext(Dispatchers.Default) { detailGenerator.album(uid) }
                        if (currentAlbum.value?.uid != uid) return@launch
                        refreshDetail(
                            album,
                            currentAlbum,
                            albumSongList,
                            albumSongInstructions,
                            replace,
                        )
                    }
            }
            MusicType.ARTISTS -> {
                val uid = currentArtist.value?.uid ?: return
                artistInvalidateJob?.cancel()
                artistInvalidateJob =
                    viewModelScope.launch {
                        val artist = withContext(Dispatchers.Default) { detailGenerator.artist(uid) }
                        if (currentArtist.value?.uid != uid) return@launch
                        refreshDetail(
                            artist,
                            currentArtist,
                            _artistSongList,
                            artistSongInstructions,
                            replace,
                        )
                    }
            }
            MusicType.GENRES -> {
                val uid = currentGenre.value?.uid ?: return
                genreInvalidateJob?.cancel()
                genreInvalidateJob =
                    viewModelScope.launch {
                        val genre = withContext(Dispatchers.Default) { detailGenerator.genre(uid) }
                        if (currentGenre.value?.uid != uid) return@launch
                        refreshDetail(
                            genre,
                            currentGenre,
                            _genreSongList,
                            genreSongInstructions,
                            replace,
                        )
                    }
            }
            MusicType.PLAYLISTS -> {
                refreshPlaylist(currentPlaylist.value?.uid ?: return)
            }
            else -> error("Unexpected music type $type")
        }
    }

    /**
     * Navigate to the details (properties) of a [Song].
     *
     * @param song The [Song] to navigate with.
     */
    fun showSong(song: Song) = showImpl(Show.SongDetails(song))

    /**
     * Navigate to the [Album] details of the given [Song], scrolling to the given [Song] as well.
     *
     * @param song The [Song] to navigate with.
     */
    fun showAlbum(song: Song) = showImpl(Show.SongAlbumDetails(song))

    /**
     * Navigate to the details of an [Album].
     *
     * @param album The [Album] to navigate with.
     */
    fun showAlbum(album: Album) = showImpl(Show.AlbumDetails(album))

    /**
     * Navigate to the details of one of the [Artist]s of a [Song] using the corresponding choice
     * dialog. If there is only one artist, this call is identical to [showArtist].
     *
     * @param song The [Song] to navigate with.
     */
    fun showArtist(song: Song) =
        showImpl(
            if (song.artists.size > 1) {
                Show.SongArtistDecision(song)
            } else {
                Show.ArtistDetails(song.artists.first())
            }
        )

    /**
     * Navigate to the details of one of the [Artist]s of an [Album] using the corresponding choice
     * dialog. If there is only one artist, this call is identical to [showArtist].
     *
     * @param album The [Album] to navigate with.
     */
    fun showArtist(album: Album) =
        showImpl(
            if (album.artists.size > 1) {
                Show.AlbumArtistDecision(album)
            } else {
                Show.ArtistDetails(album.artists.first())
            }
        )

    /**
     * Navigate to the details of an [Artist].
     *
     * @param artist The [Artist] to navigate with.
     */
    fun showArtist(artist: Artist) = showImpl(Show.ArtistDetails(artist))

    /**
     * Navigate to the details of a [Genre].
     *
     * @param genre The [Genre] to navigate with.
     */
    fun showGenre(genre: Genre) = showImpl(Show.GenreDetails(genre))

    /**
     * Navigate to the details of a [Playlist].
     *
     * @param playlist The [Playlist] to navigate with.
     */
    fun showPlaylist(playlist: Playlist) = showImpl(Show.PlaylistDetails(playlist))

    /** Navigate to a composer by name, opening its aggregated [PersonArtist] detail view. */
    fun showComposer(name: String) {
        val composer = musicRepository.findComposer(name)
        if (composer != null) {
            showArtist(composer)
        } else {
            showPerson(name)
        }
    }

    /** Navigate to a conductor by name, opening its aggregated [PersonArtist] detail view. */
    fun showConductor(name: String) {
        val conductor = musicRepository.findConductor(name)
        if (conductor != null) {
            showArtist(conductor)
        } else {
            showPerson(name)
        }
    }

    /** Navigate to a composer or conductor by name, opening an existing [Artist] or search. */
    fun showPerson(name: String) {
        val artist =
            musicRepository.library?.artists?.firstOrNull {
                (it.name as? Name.Known)?.raw?.equals(name, ignoreCase = true) == true
            }
        if (artist != null) {
            showArtist(artist)
        } else {
            showImpl(Show.SearchQuery(name))
        }
    }

    private fun showImpl(show: Show) {
        val existing = toShow.flow.value
        if (existing != null) {
            L.d("Already have pending show command $existing, ignoring $show")
            return
        }
        toShow.put(show)
    }

    /**
     * Set a new [currentSong] from it's [Music.UID]. [currentSong] will be updated to align with
     * the new [Song].
     *
     * @param uid The UID of the [Song] to load. Must be valid.
     */
    fun setSong(uid: Music.UID) {
        L.d("Opening song $uid")
        currentSong.value = musicRepository.library?.findSong(uid)?.also(::refreshAudioInfo)
        if (currentSong.value == null) {
            L.w("Given song UID was invalid")
        }
    }

    /**
     * Set a new [currentAlbum] from it's [Music.UID]. [currentAlbum] and [albumSongList] will be
     * updated to align with the new [Album].
     *
     * @param uid The [Music.UID] of the [Album] to update [currentAlbum] to. Must be valid.
     */
    fun setAlbum(uid: Music.UID) {
        L.d("Opening album $uid")
        if (uid == currentAlbum.value?.uid) {
            return
        }
        albumInvalidateJob?.cancel()
        val found = musicRepository.library?.findAlbum(uid)
        if (found == null) {
            currentAlbum.value = null
            albumSongList.value = emptyList()
            albumSongInstructions.put(UpdateInstructions.Replace(0))
            L.w("Given album UID was invalid")
            return
        }
        currentAlbum.value = found
        albumSongList.value = emptyList()
        albumInvalidateJob =
            viewModelScope.launch {
                val album = withContext(Dispatchers.Default) { detailGenerator.album(uid) }
                if (currentAlbum.value?.uid != uid) return@launch
                refreshDetail(album, currentAlbum, albumSongList, albumSongInstructions, null)
            }
    }

    /**
     * Apply a new [Sort] to [albumSongList].
     *
     * @param sort The [Sort] to apply.
     */
    fun applyAlbumSongSort(sort: Sort) {
        listSettings.albumSongSort = sort
    }

    /**
     * Set a new [currentArtist] from it's [Music.UID]. [currentArtist] and [artistSongList] will be
     * updated to align with the new [Artist].
     *
     * @param uid The [Music.UID] of the [Artist] to update [currentArtist] to. Must be valid.
     */
    fun setArtist(uid: Music.UID) {
        L.d("Opening artist $uid")
        if (uid == currentArtist.value?.uid) {
            return
        }
        artistInvalidateJob?.cancel()
        val found = musicRepository.findArtist(uid)
        if (found == null) {
            currentArtist.value = null
            _artistSongList.value = emptyList()
            artistSongInstructions.put(UpdateInstructions.Replace(0))
            return
        }
        currentArtist.value = found
        _artistSongList.value = emptyList()
        artistInvalidateJob =
            viewModelScope.launch {
                val artist = withContext(Dispatchers.Default) { detailGenerator.artist(uid) }
                if (currentArtist.value?.uid != uid) return@launch
                refreshDetail(artist, currentArtist, _artistSongList, artistSongInstructions, null)
            }
    }

    /**
     * Apply a new [Sort] to [artistSongList].
     *
     * @param sort The [Sort] to apply.
     */
    fun applyArtistSongSort(sort: Sort) {
        listSettings.artistSongSort = sort
    }

    /**
     * Set a new [currentGenre] from it's [Music.UID]. [currentGenre] and [genreSongList] will be
     * updated to align with the new album.
     *
     * @param uid The [Music.UID] of the [Genre] to update [currentGenre] to. Must be valid.
     */
    fun setGenre(uid: Music.UID) {
        L.d("Opening genre $uid")
        if (uid == currentGenre.value?.uid) {
            return
        }
        genreInvalidateJob?.cancel()
        val found = musicRepository.library?.findGenre(uid)
        if (found == null) {
            currentGenre.value = null
            _genreSongList.value = emptyList()
            genreSongInstructions.put(UpdateInstructions.Replace(0))
            return
        }
        currentGenre.value = found
        _genreSongList.value = emptyList()
        genreInvalidateJob =
            viewModelScope.launch {
                val genre = withContext(Dispatchers.Default) { detailGenerator.genre(uid) }
                if (currentGenre.value?.uid != uid) return@launch
                refreshDetail(genre, currentGenre, _genreSongList, genreSongInstructions, null)
            }
    }

    /**
     * Apply a new [Sort] to [genreSongList].
     *
     * @param sort The [Sort] to apply.
     */
    fun applyGenreSongSort(sort: Sort) {
        listSettings.genreSongSort = sort
    }

    /**
     * Set a new [currentPlaylist] from it's [Music.UID]. If the [Music.UID] differs,
     * [currentPlaylist] and [currentPlaylist] will be updated to align with the new album.
     *
     * @param uid The [Music.UID] of the [Playlist] to update [currentPlaylist] to. Must be valid.
     */
    fun setPlaylist(uid: Music.UID) {
        L.d("Opening playlist $uid")
        if (uid === currentPlaylist.value?.uid) {
            return
        }
        refreshPlaylist(uid)
    }

    /** Start a playlist editing session. Does nothing if a playlist is not being shown. */
    fun startPlaylistEdit() {
        val playlist = currentPlaylist.value ?: return
        L.d("Starting playlist edit")
        editedPlaylist.value = playlist.songs
        refreshPlaylist(playlist.uid)
    }

    /**
     * End a playlist editing session and commits it to the database. Does nothing if there was no
     * prior editing session.
     */
    fun savePlaylistEdit() {
        val playlist = currentPlaylist.value ?: return
        val editedPlaylist = editedPlaylist.value ?: return
        L.d("Committing playlist edits")
        viewModelScope.launch(Dispatchers.IO) {
            musicRepository.rewritePlaylist(playlist, editedPlaylist)
            // TODO: The user could probably press some kind of button if they were fast enough.
            //  Think of a better way to handle this state.
            this@DetailViewModel.editedPlaylist.value = null
            refreshPlaylist(playlist.uid)
        }
    }

    /**
     * End a playlist editing session and keep the prior state. Does nothing if there was no prior
     * editing session.
     *
     * @return true if the session was ended, false otherwise.
     */
    fun dropPlaylistEdit(): Boolean {
        val playlist = currentPlaylist.value ?: return false
        if (editedPlaylist.value == null) {
            // Nothing to do.
            return false
        }
        editedPlaylist.value = null
        refreshPlaylist(playlist.uid)
        return true
    }

    /**
     * Apply a [Sort] to the edited playlist. Does nothing if not in an editing session.
     *
     * @param sort The [Sort] to apply.
     */
    private var playlistSortJob: Job? = null

    fun applyPlaylistSongSort(sort: Sort) {
        val playlist = currentPlaylist.value ?: return
        val snapshot = editedPlaylist.value ?: return
        playlistSortJob?.cancel()
        playlistSortJob =
            viewModelScope.launch {
                val sorted = withContext(Dispatchers.Default) { sort.songs(snapshot) }
                if (currentPlaylist.value?.uid != playlist.uid || editedPlaylist.value == null) {
                    return@launch
                }
                editedPlaylist.value = sorted
                refreshPlaylist(playlist.uid, UpdateInstructions.Replace(1))
            }
    }

    /**
     * (Visually) move a song in the current playlist. Does nothing if not in an editing session.
     *
     * @param from The start position, in the list adapter data.
     * @param to The destination position, in the list adapter data.
     * @return true if the song was moved, false otherwise.
     */
    fun movePlaylistSongs(from: Int, to: Int): Boolean {
        val playlist = currentPlaylist.value ?: return false
        val editedPlaylist = (editedPlaylist.value ?: return false).toMutableList()
        val realFrom = from - 1
        val realTo = to - 1
        if (realFrom !in editedPlaylist.indices || realTo !in editedPlaylist.indices) {
            return false
        }
        L.d("Moving playlist song from $realFrom [$from] to $realTo [$to]")
        editedPlaylist.add(realFrom, editedPlaylist.removeAt(realTo))
        this.editedPlaylist.value = editedPlaylist
        refreshPlaylist(playlist.uid, UpdateInstructions.Move(from, to))
        return true
    }

    /**
     * (Visually) remove a song in the current playlist. Does nothing if not in an editing session.
     *
     * @param at The position of the item to remove, in the list adapter data.
     */
    fun removePlaylistSong(at: Int) {
        val playlist = currentPlaylist.value ?: return
        val editedPlaylist = (editedPlaylist.value ?: return).toMutableList()
        val realAt = at - 1
        if (realAt !in editedPlaylist.indices) {
            return
        }
        L.d("Removing playlist song at $realAt [$at]")
        editedPlaylist.removeAt(realAt)
        this.editedPlaylist.value = editedPlaylist
        refreshPlaylist(
            playlist.uid,
            if (editedPlaylist.isNotEmpty()) {
                UpdateInstructions.Remove(at, 1)
            } else {
                L.d("Playlist will be empty after removal, removing header")
                UpdateInstructions.Remove(at - 1, 3)
            },
        )
    }

    private fun refreshAudioInfo(song: Song) {
        currentSongProperties.value = buildList {
            add(SongProperty(R.string.lbl_name, SongProperty.Value.MusicName(song)))
            add(
                SongProperty(
                    R.string.lbl_play_count,
                    SongProperty.Value.Number(playCountRepository.getPlayCount(song), null),
                )
            )
            add(
                SongProperty(
                    R.string.lbl_album,
                    SongProperty.Value.MusicName(song.album),
                    SongProperty.Action(
                        R.string.lbl_album_details,
                        SongProperty.ActionType.GoToAlbum(song.album),
                    ),
                )
            )
            add(
                SongProperty(
                    R.string.lbl_artists,
                    SongProperty.Value.MusicNames(song.artists),
                    SongProperty.Action(
                        R.string.lbl_artist_details,
                        SongProperty.ActionType.GoToArtist(song),
                    ),
                )
            )
            if (song.composers.isNotEmpty()) {
                add(
                    SongProperty(
                        R.string.lbl_composer,
                        SongProperty.Value.TextList(song.composers),
                        SongProperty.Action(
                            R.string.lbl_composer_details,
                            SongProperty.ActionType.GoToComposer(song.composers),
                        ),
                    )
                )
            }
            if (song.conductors.isNotEmpty()) {
                add(
                    SongProperty(
                        R.string.lbl_conductor,
                        SongProperty.Value.TextList(song.conductors),
                        SongProperty.Action(
                            R.string.lbl_conductor_details,
                            SongProperty.ActionType.GoToConductor(song.conductors),
                        ),
                    )
                )
            }
            val primaryGenre = song.genres.firstOrNull { it.name is Name.Known }
            add(
                SongProperty(
                    R.string.lbl_genres,
                    SongProperty.Value.MusicNames(song.genres),
                    primaryGenre?.let {
                        SongProperty.Action(
                            R.string.lbl_genre_details,
                            SongProperty.ActionType.GoToGenre(it),
                        )
                    },
                )
            )
            song.date?.let { add(SongProperty(R.string.lbl_date, SongProperty.Value.ItemDate(it))) }
            song.track?.let {
                add(SongProperty(R.string.lbl_track, SongProperty.Value.Number(it, null)))
            }
            song.disc?.let {
                add(SongProperty(R.string.lbl_disc, SongProperty.Value.Number(it.number, it.name)))
            }
            if (song.djScenes.isNotEmpty()) {
                add(
                    SongProperty(
                        R.string.lbl_dj_scene,
                        SongProperty.Value.TextList(song.djScenes),
                    )
                )
            }
            song.djVocals?.let {
                add(SongProperty(R.string.lbl_dj_vocals, SongProperty.Value.TextList(listOf(it))))
            }
            song.djEnergy?.let {
                add(SongProperty(R.string.lbl_dj_energy, SongProperty.Value.TextList(listOf(it))))
            }
            add(SongProperty(R.string.lbl_path, SongProperty.Value.ItemPath(song.path)))
            add(SongProperty(R.string.lbl_size, SongProperty.Value.Size(song.size)))
            add(SongProperty(R.string.lbl_duration, SongProperty.Value.Duration(song.durationMs)))
            add(SongProperty(R.string.lbl_format, SongProperty.Value.ItemFormat(song.format)))
            add(SongProperty(R.string.lbl_bitrate, SongProperty.Value.Bitrate(song.bitrateKbps)))
            add(
                SongProperty(
                    R.string.lbl_sample_rate,
                    SongProperty.Value.SampleRate(song.sampleRateHz),
                )
            )
            song.replayGainAdjustment.track?.let {
                add(SongProperty(R.string.lbl_replaygain_track, SongProperty.Value.Decibels(it)))
            }
            song.replayGainAdjustment.album?.let {
                add(SongProperty(R.string.lbl_replaygain_album, SongProperty.Value.Decibels(it)))
            }
        }
    }

    private inline fun <T : MusicParent> refreshDetail(
        detail: Detail<T>?,
        parent: MutableStateFlow<T?>,
        list: MutableStateFlow<List<Item>>,
        instructions: MutableEvent<UpdateInstructions>,
        replace: Int?,
        songHeader: (Int) -> PlainHeader = { SortHeader(it) },
    ) {
        if (detail == null) {
            parent.value = null
            return
        }
        val newList = mutableListOf<Item>()
        var newInstructions: UpdateInstructions = UpdateInstructions.Diff
        for ((i, section) in detail.sections.withIndex()) {
            val items =
                when (section) {
                    is DetailSection.Biography ->
                        if (section.text.isNotBlank()) listOf(BioItem(section.stringRes, section.text))
                        else emptyList()
                    is DetailSection.PlainSection<*> -> {
                        val header =
                            if (section is DetailSection.Songs) songHeader(section.stringRes)
                            else BasicHeader(section.stringRes)
                        if (newList.isNotEmpty() && newList.last() !is BioItem) {
                            newList.add(PlainDivider(header))
                        }
                        newList.add(header)
                        section.items
                    }
                    is DetailSection.Discs -> {
                        val header = SortHeader(section.stringRes)
                        if (newList.isNotEmpty() && newList.last() !is BioItem) {
                            newList.add(PlainDivider(header))
                        }
                        newList.add(header)
                        buildList<Item> {
                            for (entry in section.discs) {
                                val discHeader = DiscHeader(inner = entry.key)
                                if (isNotEmpty()) {
                                    add(DiscDivider(discHeader))
                                }
                                add(discHeader)
                                addAll(entry.value)
                            }
                        }
                    }
                }
            // Currently only the final section (songs, which can be sorted) are invalidatable
            // and thus need to be replaced.
            if (replace == -1 && i == detail.sections.lastIndex) {
                // Intentional so that the header item isn't replaced with the songs
                newInstructions = UpdateInstructions.Replace(newList.size)
            }
            newList.addAll(items)
        }
        parent.value = detail.parent
        instructions.put(newInstructions)
        list.value = newList
    }

    private fun refreshPlaylist(
        uid: Music.UID,
        instructions: UpdateInstructions = UpdateInstructions.Diff,
    ) {
        L.d("Refreshing playlist list")
        val edited = editedPlaylist.value
        if (edited == null) {
            val playlist = detailGenerator.playlist(uid)
            refreshDetail(
                playlist,
                currentPlaylist,
                _playlistSongList,
                playlistSongInstructions,
                null,
            ) {
                EditHeader(it)
            }
            return
        }
        val list = mutableListOf<Item>()
        if (edited.isNotEmpty()) {
            val header = EditHeader(R.string.lbl_songs)
            list.add(header)
            list.addAll(edited)
        }
        playlistSongInstructions.put(instructions)
        _playlistSongList.value = list
    }
}

/**
 * A command for navigation to detail views. These can be handled partially if a certain command
 * cannot occur in a specific view.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
sealed interface Show {
    /**
     * Navigate to the details (properties) of a [Song].
     *
     * @param song The [Song] to navigate with.
     */
    data class SongDetails(val song: Song) : Show

    /**
     * Navigate to the details of an [Album].
     *
     * @param album The [Album] to navigate with.
     */
    data class AlbumDetails(val album: Album) : Show

    /**
     * Navigate to the [Album] details of the given [Song], scrolling to the given [Song] as well.
     *
     * @param song The [Song] to navigate with.
     */
    data class SongAlbumDetails(val song: Song) : Show

    /**
     * Navigate to the details of an [Artist].
     *
     * @param artist The [Artist] to navigate with.
     */
    data class ArtistDetails(val artist: Artist) : Show

    /**
     * Navigate to the details of one of the [Artist]s of a [Song] using the corresponding choice
     * dialog.
     *
     * @param song The [Song] to navigate with.
     */
    data class SongArtistDecision(val song: Song) : Show

    /**
     * Navigate to the details of one of the [Artist]s of an [Album] using the corresponding
     * decision dialog.
     *
     * @param album The [Album] to navigate with.
     */
    data class AlbumArtistDecision(val album: Album) : Show

    /**
     * Navigate to the details of a [Genre].
     *
     * @param genre The [Genre] to navigate with.
     */
    data class GenreDetails(val genre: Genre) : Show

    /**
     * Navigate to the details of a [Playlist].
     *
     * @param playlist The [Playlist] to navigate with.
     */
    data class PlaylistDetails(val playlist: Playlist) : Show

    /**
     * Navigate to the search screen pre-populated with [query].
     *
     * @param query The query to search for.
     */
    data class SearchQuery(val query: String) : Show
}

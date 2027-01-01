/*
 * Copyright (c) 2026 Tonewise Project
 * QuickplayFragment.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.home.quickplay

import android.content.res.Configuration
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Toast
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.platform.rememberNestedScrollInteropConnection
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.lifecycleScope
import coil3.ImageLoader
import coil3.request.ImageRequest
import coil3.request.SuccessResult
import coil3.toBitmap
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.detail.DetailViewModel
import com.shawnshi.tonewise.home.HomeViewModel
import com.shawnshi.tonewise.image.coil.SmatteringCoverComposition
import com.shawnshi.tonewise.image.coil.StackCoverComposition
import com.shawnshi.tonewise.music.ClassicalWork
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.music.resolveNames
import com.shawnshi.tonewise.playback.PlaySong
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.persist.PlayCountRepository
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.sync.SceneBanner
import com.shawnshi.tonewise.sync.SessionSlotItem
import com.shawnshi.tonewise.sync.SessionSlotStore
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.TimeGreetingPeriod
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.TonewiseDisplayFontFamily
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.showToast
import dagger.hilt.android.AndroidEntryPoint
import java.util.Calendar
import javax.inject.Inject
import kotlin.math.abs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.oxycblt.musikr.Album
import org.oxycblt.musikr.Artist
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.Playlist
import org.oxycblt.musikr.Song

@AndroidEntryPoint
class QuickplayFragment : Fragment() {
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var playCountRepository: PlayCountRepository
    @Inject lateinit var quickplayPinStore: QuickplayPinStore
    @Inject lateinit var sessionSlotStore: SessionSlotStore
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    @Inject lateinit var imageLoader: ImageLoader

    private val playbackModel: PlaybackViewModel by activityViewModels()
    private val detailModel: DetailViewModel by activityViewModels()
    private val homeModel: HomeViewModel by activityViewModels()

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View =
        ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val pins by quickplayPinStore.pins.collectAsStateWithLifecycle()
                val slots by sessionSlotStore.slots.collectAsStateWithLifecycle()
                val scenes by lanSyncRepository.scenes.collectAsStateWithLifecycle()
                val activeSlotIndex by sessionSlotStore.activeSlotIndex.collectAsStateWithLifecycle()
                val activeSceneLabel by sessionSlotStore.activeSceneLabel.collectAsStateWithLifecycle()
                val libraryRevision by musicRepository.libraryRevision.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                val sections by homeModel.quickplaySections.collectAsStateWithLifecycle()
                val currentSong by playbackModel.song.collectAsStateWithLifecycle()
                val isPlaying by playbackModel.isPlaying.collectAsStateWithLifecycle()
                val albumCount = remember(libraryRevision) { musicRepository.library?.albums?.size ?: 0 }
                val songCount = remember(libraryRevision) { musicRepository.library?.songs?.size ?: 0 }
                var openerRerollNonce by remember { androidx.compose.runtime.mutableIntStateOf(0) }
                val openerPreview by
                    androidx.compose.runtime.produceState<Pair<com.shawnshi.tonewise.sync.AutoDjResult, List<Song>>?>(
                        initialValue = null,
                        libraryRevision,
                        openerRerollNonce,
                    ) {
                        if (musicRepository.library?.songs.isNullOrEmpty()) {
                            value = null
                        } else {
                            value =
                                withContext(Dispatchers.Default) {
                                    runCatching {
                                        lanSyncRepository.generateAutoDjPlaylist(
                                            scene = null,
                                            targetCount = AutoDjEngine.DEFAULT_TARGET_COUNT,
                                        )
                                    }.getOrNull()
                                }
                        }
                    }
                val presetScenes =
                    remember(scenes) {
                        scenes.filterNot { it.id == "44444444-4444-4444-8444-444444444444" }.take(5)
                    }
                LaunchedEffect(presetScenes, libraryRevision) {
                    if (presetScenes.isNotEmpty() && !musicRepository.library?.songs.isNullOrEmpty()) {
                        withContext(Dispatchers.Default) {
                            lanSyncRepository.ensurePresetRelaySlotsSeeded()
                        }
                    }
                }
                val sceneCounts by
                    androidx.compose.runtime.produceState<Map<String, Int>>(
                        initialValue = emptyMap(),
                        presetScenes,
                        libraryRevision,
                    ) {
                        value =
                            withContext(Dispatchers.Default) {
                                lanSyncRepository.countSongsForScenes(presetScenes)
                            }
                    }
                val appContext = requireContext().applicationContext
                val slotNeedleInfo by
                    androidx.compose.runtime.produceState<Map<Int, Pair<Album?, String?>>>(
                        initialValue = emptyMap(),
                        slots,
                        libraryRevision,
                    ) {
                        val libSongs = musicRepository.library?.songs
                        if (libSongs.isNullOrEmpty() || slots.isEmpty()) {
                            value = emptyMap()
                        } else {
                            value =
                                withContext(Dispatchers.Default) {
                                    buildMap {
                                        for (slot in slots) {
                                            if (slot.queueTrackUids.isEmpty()) continue
                                            val resolved =
                                                runCatching { lanSyncRepository.resolveSlotSongs(slot) }
                                                    .getOrDefault(emptyList())
                                            val targetSong =
                                                resolved.getOrNull(slot.currentIndex.coerceIn(0, maxOf(0, resolved.lastIndex)))
                                                    ?: resolved.firstOrNull()
                                            if (targetSong != null) {
                                                val trackTitle =
                                                    runCatching { targetSong.name.resolve(appContext) }
                                                        .getOrNull()
                                                put(slot.slotIndex, targetSong.album to trackTitle)
                                            }
                                        }
                                    }
                                }
                        }
                    }

                var roundMode by remember { mutableStateOf(uiSettings.roundMode) }
                DisposableEffect(uiSettings) {
                    val listener =
                        object : UISettings.Listener {
                            override fun onRoundModeChanged() {
                                roundMode = uiSettings.roundMode
                            }
                        }
                    uiSettings.registerListener(listener)
                    roundMode = uiSettings.roundMode
                    onDispose { uiSettings.unregisterListener(listener) }
                }

                TonewiseComposeTheme(
                    roundMode = roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    CompositionLocalProvider(LocalQuickplayImageLoader provides imageLoader) {
                        QuickplayContent(
                        roundMode = roundMode,
                        pins = pins,
                        slots = slots,
                        presetScenes = presetScenes,
                        sceneCounts = sceneCounts,
                        activeSlotIndex = activeSlotIndex,
                        sections = sections,
                        libraryRevision = libraryRevision,
                        currentSong = currentSong,
                        isPlaying = isPlaying,
                        albumCount = albumCount,
                        songCount = songCount,
                        openerSong = openerPreview?.second?.firstOrNull(),
                        openerSummary = openerPreview?.first?.summaryText,
                        onRerollOpener = { openerRerollNonce++ },
                        onLaunchPreviewMix = {
                            val preview = openerPreview
                            if (preview != null && preview.second.isNotEmpty()) {
                                sessionSlotStore.setActiveScene("Auto DJ · ${preview.first.profile.periodLabel}")
                                playbackModel.play(preview.second)
                            } else {
                                launchTimeAwareAutoDj()
                            }
                        },
                        resolveSlotCoverAlbum = { slot ->
                            slot?.let { slotNeedleInfo[it.slotIndex]?.first }
                        },
                        resolveSlotNeedleTitle = { slot ->
                            slot?.let { slotNeedleInfo[it.slotIndex]?.second }
                        },
                        onContinueListening = {
                            if (currentSong != null) {
                                if (!isPlaying) {
                                    playbackModel.togglePlaying()
                                } else {
                                    playbackModel.openPlayback()
                                }
                            } else {
                                launchTimeAwareAutoDj()
                            }
                        },
                        onLaunchTimeAutoDj = { launchTimeAwareAutoDj() },
                        resolveCoverAlbum = { albumUid ->
                            val uid = Music.UID.fromString(albumUid)
                            uid?.let { musicRepository.library?.findAlbum(it) }
                        },
                        resolvePinCoverTarget = { pin -> resolvePinTarget(pin) },
                        onTapPin = { pin -> handleTapPin(pin) },
                        onUnpin = { pin ->
                            quickplayPinStore.removePin(pin.kind, pin.id)
                            requireContext().showToast(R.string.lng_unpinned_quickplay)
                        },
                        onTapSlot = { slotIdx, existing, presetScene ->
                            handleTapRelaySlot(
                                slotIndex = slotIdx,
                                activeSlotIndex = activeSlotIndex,
                                activeSceneLabel = activeSceneLabel,
                                slots = slots,
                                existing = existing,
                                presetScene = presetScene,
                            )
                        },
                        onLongPressSlot = { slotIdx ->
                            saveCurrentQueueToSlot(slotIdx, activeSceneLabel, activate = true)
                        },
                        onInspectAlbumSummary = { summary ->
                            val uid = Music.UID.fromString(summary.albumUid)
                            val album = uid?.let { musicRepository.library?.findAlbum(it) }
                            if (album != null) {
                                detailModel.showAlbum(album)
                            }
                        },
                        onPlayAlbumSummary = { summary ->
                            val lib = musicRepository.library
                            if (lib == null) {
                                requireContext().showToast(R.string.lbl_indexer)
                            } else {
                                val uid = Music.UID.fromString(summary.albumUid)
                                val album = uid?.let { lib.findAlbum(it) }
                                if (album != null) {
                                    playbackModel.play(album)
                                }
                            }
                        },
                        onLaunchRediscovery = { launch90dRediscovery() },
                    )
                    }
                }
            }
        }

    private fun resolvePinTarget(pin: QuickplayPinRecord): Any? {
        val lib = musicRepository.library ?: return null
        return when (pin.kind) {
            QuickplayPinKind.ALBUM -> Music.UID.fromString(pin.id)?.let(lib::findAlbum)
            QuickplayPinKind.ARTIST -> Music.UID.fromString(pin.id)?.let(musicRepository::findArtist)
            QuickplayPinKind.PLAYLIST ->
                Music.UID.fromString(pin.id)?.let(lib::findPlaylist)
                    ?: lib.playlists.firstOrNull {
                        it.name.resolve(requireContext()).equals(pin.title, ignoreCase = true)
                    }
            QuickplayPinKind.SONG -> Music.UID.fromString(pin.id)?.let(lib::findSong)
            QuickplayPinKind.WORK ->
                musicRepository.classicalWorks.firstOrNull { it.key == pin.id }?.recordings?.firstOrNull()?.album
        }
    }

    private fun handleTapPin(pin: QuickplayPinRecord) {
        val lib = musicRepository.library
        if (lib == null) {
            requireContext().showToast(R.string.lbl_indexer)
            return
        }
        when (pin.kind) {
            QuickplayPinKind.ALBUM -> {
                val album = Music.UID.fromString(pin.id)?.let(lib::findAlbum)
                if (album != null) playbackModel.play(album)
            }
            QuickplayPinKind.ARTIST -> {
                val artist = Music.UID.fromString(pin.id)?.let(musicRepository::findArtist)
                if (artist != null) playbackModel.play(artist)
            }
            QuickplayPinKind.PLAYLIST -> {
                val playlist =
                    Music.UID.fromString(pin.id)?.let(lib::findPlaylist)
                        ?: lib.playlists.firstOrNull {
                            it.name.resolve(requireContext()).equals(pin.title, ignoreCase = true)
                        }
                if (playlist != null) playbackModel.play(playlist)
            }
            QuickplayPinKind.SONG -> {
                val song = Music.UID.fromString(pin.id)?.let(lib::findSong)
                if (song != null) playbackModel.play(song, PlaySong.ByItself)
            }
            QuickplayPinKind.WORK -> {
                val work = musicRepository.classicalWorks.firstOrNull { it.key == pin.id }
                val rec = work?.recordings?.firstOrNull()
                if (rec != null && rec.movements.isNotEmpty()) {
                    playbackModel.playClassicalRecording(rec.movements, 0)
                }
            }
        }
    }

    private fun launchTimeAwareAutoDj() {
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
                val label = "Auto DJ · ${result.profile.periodLabel}"
                sessionSlotStore.setActiveScene(label)
                playbackModel.play(ordered)
                Toast.makeText(
                        requireContext().applicationContext,
                        result.summaryText,
                        Toast.LENGTH_SHORT,
                    )
                    .show()
            } else {
                requireContext().showToast(R.string.lbl_scene_no_matches)
            }
        }
    }

    private fun launch90dRediscovery() {
        viewLifecycleOwner.lifecycleScope.launch {
            val banner =
                SceneBanner(
                    id = "44444444-4444-4444-8444-444444444444",
                    title = getString(R.string.lbl_rediscovery_90d_title),
                    subtitle = getString(R.string.lbl_rediscovery_90d_subtitle),
                    accentHex = "#FF1E7A",
                    rawSceneJson = com.shawnshi.tonewise.sync.SceneRuleEvaluator.REDISCOVERY_90D_SCENE_JSON,
                )
            val (_, ordered) =
                withContext(Dispatchers.Default) {
                    lanSyncRepository.generateAutoDjPlaylist(
                        scene = banner,
                        targetCount = AutoDjEngine.DEFAULT_TARGET_COUNT,
                    )
                }
            if (!isAdded) return@launch
            if (ordered.isNotEmpty()) {
                sessionSlotStore.setActiveScene(banner.title)
                playbackModel.play(ordered)
            } else {
                requireContext().showToast(R.string.lbl_scene_no_matches)
            }
        }
    }

    private fun saveCurrentQueueToSlot(
        slotIndex: Int,
        sceneLabel: String,
        showFeedback: Boolean = true,
        activate: Boolean = true,
    ) {
        val pagerQueue = playbackModel.pagerQueue.value
        val snapshotSongs = pagerQueue.queue.toList()
        if (snapshotSongs.isEmpty()) {
            if (showFeedback) {
                requireContext().showToast(R.string.lbl_slot_empty_queue)
            }
            return
        }
        val title =
            sceneLabel
                .takeUnless { it.equals("Default", ignoreCase = true) || it.isBlank() }
                ?: playbackModel.song.value?.name?.raw
                ?: getString(R.string.fmt_queue_slot, slotIndex)
        val curIdx = pagerQueue.index
        val posMs = playbackModel.positionDs.value * 100L
        val nowMs = System.currentTimeMillis()
        val feedbackText = getString(R.string.fmt_scene_switched_slot, slotIndex, title)
        viewLifecycleOwner.lifecycleScope.launch {
            val canonicalUids = lanSyncRepository.resolveCanonicalTrackUids(snapshotSongs)
            sessionSlotStore.saveSlot(
                SessionSlotItem(
                    slotIndex = slotIndex,
                    name = title,
                    sceneId = null,
                    updatedAtMs = nowMs,
                    queueTrackUids = canonicalUids,
                    currentIndex = curIdx,
                    positionMs = posMs,
                ),
                activate = activate,
            )
            lanSyncRepository.scheduleM3u8WriteBack(title, snapshotSongs)
            if (showFeedback && isAdded) {
                Toast.makeText(requireContext(), feedbackText, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun handleTapRelaySlot(
        slotIndex: Int,
        activeSlotIndex: Int,
        activeSceneLabel: String,
        slots: List<SessionSlotItem>,
        existing: SessionSlotItem?,
        presetScene: SceneBanner?,
    ) {
        val outgoingSlot = slots.firstOrNull { it.slotIndex == activeSlotIndex }
        val shouldSnapshotOutgoing =
            slotIndex != activeSlotIndex &&
                outgoingSlot != null &&
                SessionSlotStore.isSlotPopulated(outgoingSlot) &&
                activeSceneLabel.equals(outgoingSlot.name, ignoreCase = true)
        if (shouldSnapshotOutgoing) {
            saveCurrentQueueToSlot(activeSlotIndex, activeSceneLabel, showFeedback = false, activate = false)
        }
        if (existing == null || existing.queueTrackUids.isEmpty()) {
            if (presetScene != null) {
                viewLifecycleOwner.lifecycleScope.launch {
                    val (_, ordered) =
                        withContext(Dispatchers.Default) {
                            lanSyncRepository.generateAutoDjPlaylist(
                                scene = presetScene,
                                targetCount = AutoDjEngine.DEFAULT_TARGET_COUNT,
                            )
                        }
                    if (!isAdded) return@launch
                    if (ordered.isEmpty()) {
                        requireContext().showToast(R.string.lbl_scene_no_matches)
                        return@launch
                    }
                    val canonicalUids = lanSyncRepository.resolveCanonicalTrackUids(ordered)
                    sessionSlotStore.saveSlot(
                        SessionSlotItem(
                            slotIndex = slotIndex,
                            name = presetScene.title,
                            sceneId = presetScene.id,
                            updatedAtMs = System.currentTimeMillis(),
                            queueTrackUids = canonicalUids,
                            currentIndex = 0,
                            positionMs = 0L,
                        ),
                        activate = true,
                    )
                    playbackModel.play(ordered)
                    Toast.makeText(
                            requireContext(),
                            getString(R.string.fmt_scene_switched_slot, slotIndex, presetScene.title),
                            Toast.LENGTH_SHORT,
                        )
                        .show()
                }
            } else {
                saveCurrentQueueToSlot(slotIndex, activeSceneLabel, showFeedback = true, activate = true)
            }
            return
        }
        viewLifecycleOwner.lifecycleScope.launch {
            val resolved = lanSyncRepository.resolveSlotSongs(existing)
            if (!isAdded) return@launch
            if (resolved.isEmpty()) {
                requireContext().showToast(R.string.lbl_scene_no_matches)
                return@launch
            }
            sessionSlotStore.setActiveScene(existing.name, slotIndex)
            playbackModel.restoreSessionQueue(
                songs = resolved,
                index = existing.currentIndex.coerceIn(0, resolved.lastIndex),
                positionMs = existing.positionMs,
            )
            Toast.makeText(
                    requireContext(),
                    getString(R.string.fmt_scene_switched_slot, slotIndex, existing.name),
                    Toast.LENGTH_SHORT,
                )
                .show()
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun QuickplayContent(
    roundMode: Boolean,
    pins: List<QuickplayPinRecord>,
    slots: List<SessionSlotItem>,
    presetScenes: List<SceneBanner>,
    sceneCounts: Map<String, Int>,
    activeSlotIndex: Int,
    sections: QuickplaySections,
    libraryRevision: Long,
    currentSong: Song?,
    isPlaying: Boolean,
    albumCount: Int,
    songCount: Int,
    openerSong: Song?,
    openerSummary: String?,
    onRerollOpener: () -> Unit,
    onLaunchPreviewMix: () -> Unit,
    resolveSlotCoverAlbum: (SessionSlotItem?) -> Album?,
    resolveSlotNeedleTitle: (SessionSlotItem?) -> String?,
    onContinueListening: () -> Unit,
    onLaunchTimeAutoDj: () -> Unit,
    resolveCoverAlbum: (String) -> Album?,
    resolvePinCoverTarget: (QuickplayPinRecord) -> Any?,
    onTapPin: (QuickplayPinRecord) -> Unit,
    onUnpin: (QuickplayPinRecord) -> Unit,
    onTapSlot: (Int, SessionSlotItem?, SceneBanner?) -> Unit,
    onLongPressSlot: (Int) -> Unit,
    onInspectAlbumSummary: (QuickplayAlbumSummary) -> Unit,
    onPlayAlbumSummary: (QuickplayAlbumSummary) -> Unit,
    onLaunchRediscovery: () -> Unit,
) {
    val nestedScroll = rememberNestedScrollInteropConnection()
    val hostView = LocalView.current
    val horizontalRowNestedLock =
        remember(hostView) {
            object : NestedScrollConnection {
                override fun onPreScroll(available: Offset, source: NestedScrollSource): Offset {
                    if (abs(available.x) > abs(available.y) && abs(available.x) > 0.5f) {
                        hostView.parent?.requestDisallowInterceptTouchEvent(true)
                    }
                    return Offset.Zero
                }
            }
        }
    var pinPendingUnpin by remember { mutableStateOf<QuickplayPinRecord?>(null) }
    val configuration = LocalConfiguration.current
    val isLandscapeWide =
        configuration.orientation == Configuration.ORIENTATION_LANDSCAPE &&
            configuration.screenWidthDp >= 600
    val pinCols = if (isLandscapeWide) 6 else 3

    if (pinPendingUnpin != null) {
        val targetPin = pinPendingUnpin!!
        AlertDialog(
            onDismissRequest = { pinPendingUnpin = null },
            title = { Text(stringResource(R.string.lng_unpinned_quickplay)) },
            text = { Text(targetPin.title) },
            confirmButton = {
                TextButton(
                    onClick = {
                        pinPendingUnpin = null
                        onUnpin(targetPin)
                    }
                ) {
                    Text(stringResource(android.R.string.ok))
                }
            },
            dismissButton = {
                TextButton(onClick = { pinPendingUnpin = null }) {
                    Text(stringResource(android.R.string.cancel))
                }
            },
        )
    }

    Surface(modifier = Modifier.fillMaxSize(), color = Color.Transparent) {
        LazyColumn(
            modifier =
                Modifier.fillMaxSize()
                    .nestedScroll(nestedScroll)
                    .windowInsetsPadding(WindowInsets.navigationBars.only(WindowInsetsSides.Bottom)),
            contentPadding =
                if (isLandscapeWide) {
                    PaddingValues(start = 16.dp, end = 16.dp, top = 4.dp, bottom = 76.dp)
                } else {
                    PaddingValues(start = 16.dp, end = 16.dp, top = 8.dp, bottom = 104.dp)
                },
            verticalArrangement = Arrangement.spacedBy(if (isLandscapeWide) 12.dp else 20.dp),
        ) {
            item(key = "sec_hero") {
                val accentInk = LocalTonewiseAccentInk.current
                val haptics = LocalHapticFeedback.current
                val period =
                    remember(libraryRevision) {
                        val hour = Calendar.getInstance().get(Calendar.HOUR_OF_DAY)
                        MobileUiExperienceLogic.resolveTimeGreetingPeriod(hour)
                    }
                val greetingRes =
                    when (period) {
                        TimeGreetingPeriod.MORNING -> R.string.lbl_greeting_morning
                        TimeGreetingPeriod.AFTERNOON -> R.string.lbl_greeting_afternoon
                        TimeGreetingPeriod.EVENING -> R.string.lbl_greeting_evening
                        TimeGreetingPeriod.LATE_NIGHT -> R.string.lbl_greeting_late_night
                    }
                val arcHeights =
                    remember(period) {
                        MobileUiExperienceLogic.computeAutoDjEnergyArcHeights(period)
                    }
                if (isLandscapeWide) {
                    // 2-column Bento Top Deck: 0.42 Hero + 0.58 2x3 Relay Slots & Rediscovery
                    Row(
                        modifier = Modifier.fillMaxWidth().height(IntrinsicSize.Min),
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Row(
                            modifier =
                                Modifier.weight(0.42f)
                                    .fillMaxHeight()
                                    .background(MaterialTheme.colorScheme.surfaceContainerLow),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                modifier =
                                    Modifier.width(3.dp)
                                        .fillMaxHeight()
                                        .background(accentInk)
                            )
                            Column(
                                modifier = Modifier.weight(1f).padding(12.dp),
                                verticalArrangement = Arrangement.spacedBy(6.dp),
                            ) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                                ) {
                                    Text(
                                        text = stringResource(greetingRes),
                                        fontFamily = TonewiseDisplayFontFamily,
                                        fontSize = 20.sp,
                                        fontWeight = FontWeight.Light,
                                        letterSpacing = (-0.4).sp,
                                        color = MaterialTheme.colorScheme.onSurface,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                        modifier = Modifier.weight(1f),
                                    )
                                    QuickplayEnergyArcBars(
                                        heights = arcHeights,
                                        accentInk = accentInk,
                                        maxBarHeight = 16.dp,
                                    )
                                }
                                if (songCount > 0) {
                                    Text(
                                        text = stringResource(R.string.fmt_library_stats_compact, albumCount, songCount),
                                        style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                    )
                                }
                                Spacer(modifier = Modifier.weight(1f))
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                                ) {
                                    Button(
                                        onClick = {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            onContinueListening()
                                        },
                                        shape = MaterialTheme.shapes.small,
                                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                                        colors =
                                            ButtonDefaults.buttonColors(
                                                containerColor = MaterialTheme.colorScheme.primary,
                                                contentColor = MaterialTheme.colorScheme.onPrimary,
                                            ),
                                        modifier = Modifier.weight(1f).defaultMinSize(minHeight = 40.dp),
                                    ) {
                                        Text(
                                            text =
                                                if (currentSong != null) stringResource(R.string.lbl_continue_listening)
                                                else stringResource(R.string.lbl_autodj_action),
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                            fontSize = 12.sp,
                                        )
                                    }
                                    if (currentSong != null) {
                                        OutlinedButton(
                                            onClick = {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                onLaunchTimeAutoDj()
                                            },
                                            shape = MaterialTheme.shapes.small,
                                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                                            modifier = Modifier.weight(1f).defaultMinSize(minHeight = 40.dp),
                                        ) {
                                            Text(
                                                text = stringResource(R.string.lbl_autodj_action),
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                                fontSize = 12.sp,
                                            )
                                        }
                                    }
                                }
                            }
                        }

                        // Right 0.58f: 2x3 Bento Grid (5 Relay Slots + 90d Rediscovery tile)
                        Column(
                            modifier = Modifier.weight(0.58f).fillMaxHeight(),
                            verticalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            for (rowStart in listOf(0, 3)) {
                                Row(
                                    modifier = Modifier.fillMaxWidth().weight(1f),
                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                ) {
                                    for (colOffset in 0 until 3) {
                                        val idx = rowStart + colOffset
                                        if (idx < 5) {
                                            val slotIdx = idx + 1
                                            val existing = slots.firstOrNull { it.slotIndex == slotIdx }
                                            val presetScene =
                                                existing?.sceneId?.let { sid ->
                                                    presetScenes.firstOrNull {
                                                        it.id.equals(sid, ignoreCase = true) ||
                                                            it.title.startsWith(sid, ignoreCase = true)
                                                    }
                                                } ?: presetScenes.getOrNull(idx)
                                            val isActive = activeSlotIndex == slotIdx
                                            val hasTracks = existing != null && existing.queueTrackUids.isNotEmpty()
                                            val needleTitle =
                                                remember(existing?.slotIndex, existing?.currentIndex, resolveSlotNeedleTitle) {
                                                    resolveSlotNeedleTitle(existing)
                                                }
                                            val emptySubtitle =
                                                if (presetScene != null) {
                                                    val rawCount = sceneCounts[presetScene.id] ?: 0
                                                    val targetCount = minOf(rawCount, AutoDjEngine.DEFAULT_TARGET_COUNT)
                                                    if (targetCount > 0) "Auto DJ · $targetCount" else "Auto DJ"
                                                } else {
                                                    stringResource(R.string.lbl_save_current_slot)
                                                }
                                            val slotSubtitle =
                                                MobileUiExperienceLogic.resolveRelaySlotSubtitle(
                                                    slotCurrentIndex = existing?.currentIndex ?: 0,
                                                    slotQueueSize = existing?.queueTrackUids?.size ?: 0,
                                                    resolvedTrackTitle = needleTitle,
                                                    rawSceneId = existing?.sceneId,
                                                    emptyLabel = emptySubtitle,
                                                )
                                            Row(
                                                modifier =
                                                    Modifier.weight(1f)
                                                        .fillMaxHeight()
                                                        .defaultMinSize(minHeight = 56.dp)
                                                        .clip(MaterialTheme.shapes.small)
                                                        .background(
                                                            if (isActive) accentInk.copy(alpha = 0.14f)
                                                            else MaterialTheme.colorScheme.surfaceContainerLow
                                                        )
                                                        .combinedClickable(
                                                            onClick = {
                                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                                onTapSlot(slotIdx, existing, presetScene)
                                                            },
                                                            onLongClick = {
                                                                haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                                                                onLongPressSlot(slotIdx)
                                                            },
                                                        ),
                                                verticalAlignment = Alignment.CenterVertically,
                                            ) {
                                                if (isActive) {
                                                    Box(
                                                        modifier =
                                                            Modifier.width(3.dp)
                                                                .fillMaxHeight()
                                                                .background(accentInk)
                                                    )
                                                }
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Column(
                                                        modifier = Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 6.dp),
                                                        verticalArrangement = Arrangement.spacedBy(1.dp),
                                                    ) {
                                                        Text(
                                                            text = "#$slotIdx",
                                                            style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                                            color = if (isActive) accentInk else MaterialTheme.colorScheme.onSurfaceVariant,
                                                        )
                                                        Text(
                                                            text =
                                                                if (hasTracks) existing.name
                                                                else presetScene?.title ?: existing?.name ?: stringResource(R.string.lbl_slot_empty),
                                                            style = MaterialTheme.typography.bodySmall,
                                                            fontWeight = FontWeight.Medium,
                                                            color = MaterialTheme.colorScheme.onSurface,
                                                            maxLines = 1,
                                                            overflow = TextOverflow.Ellipsis,
                                                        )
                                                        Text(
                                                            text = slotSubtitle,
                                                            style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                            maxLines = 1,
                                                            overflow = TextOverflow.Ellipsis,
                                                        )
                                                    }
                                                    if (hasTracks) {
                                                        val fraction =
                                                            ((existing.currentIndex + 1).toFloat() / existing.queueTrackUids.size.toFloat())
                                                                .coerceIn(0f, 1f)
                                                        Box(
                                                            modifier =
                                                                Modifier.fillMaxWidth()
                                                                    .height(2.dp)
                                                                    .background(MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.25f))
                                                        ) {
                                                            Box(
                                                                modifier =
                                                                    Modifier.fillMaxWidth(fraction)
                                                                        .fillMaxHeight()
                                                                        .background(if (isActive) accentInk else accentInk.copy(alpha = 0.5f))
                                                            )
                                                        }
                                                    }
                                                }
                                            }
                                        } else {
                                            // 6th Bento cell: 90d Rediscovery action card
                                            val isRtl = LocalLayoutDirection.current == LayoutDirection.Rtl
                                            Row(
                                                modifier =
                                                    Modifier.weight(1f)
                                                        .fillMaxHeight()
                                                        .defaultMinSize(minHeight = 56.dp)
                                                        .clip(MaterialTheme.shapes.small)
                                                        .background(accentInk.copy(alpha = 0.08f))
                                                        .clickable {
                                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                            onLaunchRediscovery()
                                                        },
                                                verticalAlignment = Alignment.CenterVertically,
                                            ) {
                                                Box(
                                                    modifier =
                                                        Modifier.width(3.dp)
                                                            .fillMaxHeight()
                                                            .background(accentInk)
                                                )
                                                Column(
                                                    modifier = Modifier.weight(1f).padding(horizontal = 8.dp, vertical = 6.dp),
                                                    verticalArrangement = Arrangement.spacedBy(1.dp),
                                                ) {
                                                    Text(
                                                        text = stringResource(R.string.lbl_rediscovery_90d_title),
                                                        style = MaterialTheme.typography.bodySmall,
                                                        fontWeight = FontWeight.SemiBold,
                                                        color = accentInk,
                                                        maxLines = 1,
                                                        overflow = TextOverflow.Ellipsis,
                                                    )
                                                    Text(
                                                        text = stringResource(R.string.lbl_rediscovery_90d_subtitle),
                                                        style = MaterialTheme.typography.labelSmall,
                                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                        maxLines = 1,
                                                        overflow = TextOverflow.Ellipsis,
                                                    )
                                                }
                                                Text(
                                                    text = if (isRtl) "◂" else "▸",
                                                    modifier = Modifier.padding(end = 6.dp).semantics { contentDescription = "" },
                                                    style = MaterialTheme.typography.bodySmall,
                                                    color = accentInk,
                                                )
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                } else {
                    Row(
                        modifier =
                            Modifier.fillMaxWidth()
                                .height(IntrinsicSize.Min)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Box(
                            modifier =
                                Modifier.width(3.dp)
                                    .fillMaxHeight()
                                    .background(accentInk)
                        )
                        Column(
                            modifier = Modifier.weight(1f).padding(14.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp),
                            ) {
                                Text(
                                    text = stringResource(greetingRes),
                                    fontFamily = TonewiseDisplayFontFamily,
                                    fontSize = 24.sp,
                                    fontWeight = FontWeight.Light,
                                    letterSpacing = (-0.5).sp,
                                    color = MaterialTheme.colorScheme.onSurface,
                                    modifier = Modifier.weight(1f),
                                )
                                QuickplayEnergyArcBars(
                                    heights = arcHeights,
                                    accentInk = accentInk,
                                    maxBarHeight = 20.dp,
                                )
                            }
                            if (songCount > 0) {
                                Text(
                                    text = stringResource(R.string.fmt_library_stats_compact, albumCount, songCount),
                                    style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            if (openerSong != null) {
                                val ctx = LocalContext.current
                                val openerTitle = openerSong.name.resolve(ctx)
                                val openerArtist = openerSong.artists.resolveNames(ctx)
                                Row(
                                    modifier =
                                        Modifier.fillMaxWidth()
                                            .background(MaterialTheme.colorScheme.surfaceContainer)
                                            .clickable {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                onLaunchPreviewMix()
                                            }
                                            .padding(8.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                                ) {
                                    Box(
                                        modifier =
                                            Modifier.size(48.dp)
                                                .clip(MaterialTheme.shapes.small)
                                                .background(MaterialTheme.colorScheme.surfaceContainerHigh)
                                    ) {
                                        ZuneBoundCoverTile(
                                            target = openerSong.album,
                                            cachedCoverId = "",
                                            fallbackLabel = openerTitle,
                                            shape = MaterialTheme.shapes.small,
                                        )
                                    }
                                    Column(
                                        modifier = Modifier.weight(1f),
                                        verticalArrangement = Arrangement.spacedBy(2.dp),
                                    ) {
                                        Text(
                                            text = "${stringResource(R.string.lbl_quickplay_opener_preview)} · $openerTitle",
                                            style = MaterialTheme.typography.bodySmall,
                                            fontWeight = FontWeight.SemiBold,
                                            color = MaterialTheme.colorScheme.onSurface,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        Text(
                                            text = openerArtist,
                                            style = MaterialTheme.typography.labelSmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        if (!openerSummary.isNullOrBlank()) {
                                            Text(
                                                text = openerSummary,
                                                style = MaterialTheme.typography.labelSmall,
                                                color = accentInk,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                            )
                                        }
                                    }
                                    Text(
                                        text = stringResource(R.string.lbl_quickplay_reroll_opener),
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.SemiBold,
                                        color = accentInk,
                                        modifier =
                                            Modifier.clickable {
                                                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                    onRerollOpener()
                                                }
                                                .padding(horizontal = 8.dp, vertical = 6.dp),
                                    )
                                }
                            }
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Button(
                                    onClick = {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        onContinueListening()
                                    },
                                    shape = MaterialTheme.shapes.small,
                                    colors =
                                        ButtonDefaults.buttonColors(
                                            containerColor = MaterialTheme.colorScheme.primary,
                                            contentColor = MaterialTheme.colorScheme.onPrimary,
                                        ),
                                    modifier = Modifier.weight(1f).defaultMinSize(minHeight = 48.dp),
                                ) {
                                    Text(
                                        text =
                                            if (currentSong != null) stringResource(R.string.lbl_continue_listening)
                                            else stringResource(R.string.lbl_quickplay_start_radio),
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                    )
                                }
                                if (currentSong != null) {
                                    OutlinedButton(
                                        onClick = {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            onLaunchPreviewMix()
                                        },
                                        shape = MaterialTheme.shapes.small,
                                        modifier = Modifier.weight(1f).defaultMinSize(minHeight = 48.dp),
                                    ) {
                                        Text(
                                            text = stringResource(R.string.lbl_quickplay_start_radio),
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                    }
                                }
                            }
                            // Idle quiet resume strip when a track is paused/loaded
                            if (currentSong != null && !isPlaying) {
                                val ctx = LocalContext.current
                                val curTitle = currentSong.name.resolve(ctx)
                                val curArtist = currentSong.artists.resolveNames(ctx)
                                Box(
                                    modifier =
                                        Modifier.fillMaxWidth()
                                            .height(1.dp)
                                            .background(MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f))
                                )
                                Row(
                                    modifier =
                                        Modifier.fillMaxWidth()
                                            .clickable {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                onContinueListening()
                                            }
                                            .padding(top = 2.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                                ) {
                                    Box(
                                        modifier =
                                            Modifier.size(34.dp)
                                                .clip(MaterialTheme.shapes.small)
                                                .background(MaterialTheme.colorScheme.surfaceContainerHigh)
                                    ) {
                                        ZuneBoundCoverTile(
                                            target = currentSong.album,
                                            cachedCoverId = "",
                                            fallbackLabel = curTitle,
                                            shape = MaterialTheme.shapes.small,
                                        )
                                    }
                                    Column(modifier = Modifier.weight(1f)) {
                                        Text(
                                            text = curTitle,
                                            style = MaterialTheme.typography.bodySmall,
                                            fontWeight = FontWeight.Medium,
                                            color = MaterialTheme.colorScheme.onSurface,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        Text(
                                            text = curArtist,
                                            style = MaterialTheme.typography.labelSmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                    }
                                    Text(
                                        text = stringResource(R.string.lbl_quickplay_resume_quiet),
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.SemiBold,
                                        color = accentInk,
                                    )
                                }
                            }
                        }
                    }
                }
            }

            item(key = "sec_pins_header") {
                Column {
                    ZuneSectionTitle(stringResource(R.string.lbl_hub_pins))
                    Spacer(modifier = Modifier.height(if (isLandscapeWide) 6.dp else 8.dp))
                    if (pins.isEmpty()) {
                        Box(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                    .padding(if (isLandscapeWide) 10.dp else 14.dp)
                        ) {
                            Text(
                                text = stringResource(R.string.lbl_quickplay_empty_pins),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                }
            }
            if (pins.isNotEmpty()) {
                val pinRows = pins.chunked(3)
                val visiblePinRows = if (isLandscapeWide) pins.chunked(pinCols) else pinRows
                itemsIndexed(
                    items = visiblePinRows,
                    key = { idx, row -> "sec_pin_row_${row.firstOrNull()?.let { "${it.kind}:${it.id}" } ?: idx}" },
                ) { _, row ->
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(if (isLandscapeWide) 8.dp else 6.dp),
                    ) {
                        for (pin in row) {
                            val target =
                                remember(libraryRevision, pin.kind, pin.id) {
                                    resolvePinCoverTarget(pin)
                                }
                            val isCompositePin =
                                pin.kind == QuickplayPinKind.PLAYLIST ||
                                    pin.kind == QuickplayPinKind.ARTIST
                            val tileShape: Shape =
                                if (roundMode && pin.kind == QuickplayPinKind.ARTIST) CircleShape
                                else MaterialTheme.shapes.large
                            Column(
                                modifier =
                                    Modifier.weight(1f)
                                        .combinedClickable(
                                            onClick = { onTapPin(pin) },
                                            onLongClick = { pinPendingUnpin = pin },
                                        )
                            ) {
                                Box(
                                    modifier =
                                        Modifier.fillMaxWidth()
                                            .aspectRatio(1f)
                                            .clip(tileShape)
                                            .background(
                                                MaterialTheme.colorScheme.surfaceContainer,
                                                tileShape,
                                            )
                                            .let { base ->
                                                if (roundMode && isCompositePin) {
                                                    base
                                                } else {
                                                    base.border(
                                                        1.dp,
                                                        MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f),
                                                        tileShape,
                                                    )
                                                }
                                            }
                                ) {
                                    ZuneBoundCoverTile(
                                        target = target,
                                        cachedCoverId = pin.coverId,
                                        fallbackLabel = pin.title,
                                        shape = tileShape,
                                        roundMode = roundMode,
                                    )
                                }
                                Spacer(modifier = Modifier.height(4.dp))
                                Text(
                                    text = pin.title,
                                    style = MaterialTheme.typography.bodySmall,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                        }
                        repeat(pinCols - row.size) {
                            Spacer(modifier = Modifier.weight(1f))
                        }
                    }
                }
            }

            if (!isLandscapeWide) {
                item(key = "sec_slots") {
                val accentInk = LocalTonewiseAccentInk.current
                val haptics = LocalHapticFeedback.current
                Column {
                    ZuneSectionTitle(stringResource(R.string.lbl_hub_relay_slots))
                    Spacer(modifier = Modifier.height(8.dp))
                    LazyRow(
                        modifier = Modifier.nestedScroll(horizontalRowNestedLock),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        items(count = 5, key = { idx -> "slot_${idx + 1}" }) { idx ->
                            val slotIdx = idx + 1
                            val existing = slots.firstOrNull { it.slotIndex == slotIdx }
                            val presetScene =
                                existing?.sceneId?.let { sid ->
                                    presetScenes.firstOrNull {
                                        it.id.equals(sid, ignoreCase = true) ||
                                            it.title.startsWith(sid, ignoreCase = true)
                                    }
                                } ?: presetScenes.getOrNull(idx)
                            val isActive = activeSlotIndex == slotIdx
                            val hasTracks = existing != null && existing.queueTrackUids.isNotEmpty()
                            val slotAlbum =
                                remember(libraryRevision, existing?.slotIndex, existing?.queueTrackUids, existing?.currentIndex, resolveSlotCoverAlbum) {
                                    resolveSlotCoverAlbum(existing)
                                }
                            val needleTitle =
                                remember(existing?.slotIndex, existing?.currentIndex, resolveSlotNeedleTitle) {
                                    resolveSlotNeedleTitle(existing)
                                }
                            val emptySubtitle =
                                if (presetScene != null) {
                                    val rawCount = sceneCounts[presetScene.id] ?: 0
                                    val targetCount = minOf(rawCount, AutoDjEngine.DEFAULT_TARGET_COUNT)
                                    if (targetCount > 0) "Auto DJ · $targetCount tracks" else "Auto DJ"
                                } else {
                                    stringResource(R.string.lbl_save_current_slot)
                                }
                            val slotSubtitle =
                                MobileUiExperienceLogic.resolveRelaySlotSubtitle(
                                    slotCurrentIndex = existing?.currentIndex ?: 0,
                                    slotQueueSize = existing?.queueTrackUids?.size ?: 0,
                                    resolvedTrackTitle = needleTitle,
                                    rawSceneId = existing?.sceneId,
                                    emptyLabel = emptySubtitle,
                                )
                            Row(
                                modifier =
                                    Modifier.width(178.dp)
                                        .height(IntrinsicSize.Min)
                                        .clip(MaterialTheme.shapes.small)
                                        .background(
                                            if (isActive) accentInk.copy(alpha = 0.14f)
                                            else MaterialTheme.colorScheme.surfaceContainerLow
                                        )
                                        .combinedClickable(
                                            onClick = {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                onTapSlot(slotIdx, existing, presetScene)
                                            },
                                            onLongClick = {
                                                haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                                                onLongPressSlot(slotIdx)
                                            },
                                        ),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                if (isActive) {
                                    Box(
                                        modifier =
                                            Modifier.width(3.dp)
                                                .fillMaxHeight()
                                                .background(accentInk)
                                    )
                                }
                                Column(modifier = Modifier.weight(1f)) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 9.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                    ) {
                                        if (slotAlbum != null) {
                                            Box(
                                                modifier =
                                                    Modifier.size(38.dp)
                                                        .clip(MaterialTheme.shapes.small)
                                                        .background(MaterialTheme.colorScheme.surfaceContainerHigh)
                                            ) {
                                                ZuneBoundCoverTile(
                                                    target = slotAlbum,
                                                    cachedCoverId = "",
                                                    fallbackLabel = existing?.name.orEmpty(),
                                                    shape = MaterialTheme.shapes.small,
                                                )
                                            }
                                        }
                                        Column(
                                            modifier = Modifier.weight(1f),
                                            verticalArrangement = Arrangement.spacedBy(2.dp),
                                        ) {
                                            Text(
                                                text = stringResource(R.string.fmt_queue_slot, slotIdx),
                                                style = MaterialTheme.typography.labelSmall,
                                                color = if (isActive) accentInk else MaterialTheme.colorScheme.onSurfaceVariant,
                                            )
                                            Text(
                                                text =
                                                    if (hasTracks) existing.name
                                                    else presetScene?.title ?: existing?.name ?: stringResource(R.string.lbl_slot_empty),
                                                style = MaterialTheme.typography.bodySmall,
                                                fontWeight = FontWeight.Medium,
                                                color = MaterialTheme.colorScheme.onSurface,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                            )
                                            Text(
                                                text = slotSubtitle,
                                                style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                            )
                                        }
                                    }
                                    if (hasTracks) {
                                        val fraction =
                                            ((existing.currentIndex + 1).toFloat() / existing.queueTrackUids.size.toFloat())
                                                .coerceIn(0f, 1f)
                                        Box(
                                            modifier =
                                                Modifier.fillMaxWidth()
                                                    .height(2.dp)
                                                    .background(MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.25f))
                                        ) {
                                            Box(
                                                modifier =
                                                    Modifier.fillMaxWidth(fraction)
                                                        .fillMaxHeight()
                                                        .background(if (isActive) accentInk else accentInk.copy(alpha = 0.5f))
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            }

            item(key = "sec_history") {
                Column {
                    ZuneSectionTitle(stringResource(R.string.lbl_hub_history))
                    Spacer(modifier = Modifier.height(if (isLandscapeWide) 6.dp else 8.dp))
                    if (sections.history.isEmpty()) {
                        Text(
                            text = stringResource(R.string.def_playback),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    } else {
                        LazyRow(
                            modifier = Modifier.nestedScroll(horizontalRowNestedLock),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            items(sections.history, key = { "hist_${it.albumUid}" }) { item ->
                                val album =
                                    remember(libraryRevision, item.albumUid) {
                                        resolveCoverAlbum(item.albumUid)
                                    }
                                QuickplayAlbumTile(
                                    summary = item,
                                    album = album,
                                    tileSize = if (isLandscapeWide) 104.dp else 116.dp,
                                    onInspectAlbum = { onInspectAlbumSummary(item) },
                                    onPlayAlbum = { onPlayAlbumSummary(item) },
                                )
                            }
                        }
                    }
                }
            }

            item(key = "sec_new") {
                val accentInk = LocalTonewiseAccentInk.current
                val haptics = LocalHapticFeedback.current
                Column(verticalArrangement = Arrangement.spacedBy(if (isLandscapeWide) 6.dp else 10.dp)) {
                    ZuneSectionTitle(stringResource(R.string.lbl_hub_new_rediscovery))
                    if (!isLandscapeWide) {
                        Row(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .height(IntrinsicSize.Min)
                                    .clip(MaterialTheme.shapes.small)
                                    .border(1.dp, accentInk.copy(alpha = 0.45f), shape = MaterialTheme.shapes.small)
                                    .background(accentInk.copy(alpha = 0.07f))
                                    .clickable {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        onLaunchRediscovery()
                                    },
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                modifier =
                                    Modifier.width(3.dp)
                                        .fillMaxHeight()
                                        .background(accentInk)
                            )
                            Column(modifier = Modifier.weight(1f).padding(14.dp)) {
                                Text(
                                    text = stringResource(R.string.lbl_rediscovery_90d_title),
                                    style = MaterialTheme.typography.titleMedium,
                                    color = accentInk,
                                )
                                Text(
                                    text = stringResource(R.string.lbl_rediscovery_90d_subtitle),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            val isRtl = LocalLayoutDirection.current == LayoutDirection.Rtl
                            Text(
                                text = if (isRtl) "◂" else "▸",
                                modifier = Modifier.padding(end = 14.dp).semantics { contentDescription = "" },
                                style = MaterialTheme.typography.titleMedium,
                                color = accentInk,
                            )
                        }
                    }

                    if (sections.newlyAdded.isNotEmpty()) {
                        if (isLandscapeWide) {
                            LazyRow(
                                modifier = Modifier.nestedScroll(horizontalRowNestedLock),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                items(
                                    sections.newlyAdded,
                                    key = { item -> "newrow_${item.albumUid}" },
                                ) { item ->
                                    val album =
                                        remember(libraryRevision, item.albumUid) {
                                            resolveCoverAlbum(item.albumUid)
                                        }
                                    QuickplayAlbumTile(
                                        summary = item,
                                        album = album,
                                        tileSize = 104.dp,
                                        onInspectAlbum = { onInspectAlbumSummary(item) },
                                        onPlayAlbum = { onPlayAlbumSummary(item) },
                                    )
                                }
                            }
                        } else {
                            val newColumns =
                                remember(sections.newlyAdded) { sections.newlyAdded.chunked(2) }
                            LazyRow(
                                modifier = Modifier.nestedScroll(horizontalRowNestedLock),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                items(
                                    newColumns,
                                    key = { col -> "newcol_${col.first().albumUid}" },
                                ) { columnItems ->
                                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                        for (item in columnItems) {
                                            val album =
                                                remember(libraryRevision, item.albumUid) {
                                                    resolveCoverAlbum(item.albumUid)
                                                }
                                            QuickplayAlbumTile(
                                                summary = item,
                                                album = album,
                                                onInspectAlbum = { onInspectAlbumSummary(item) },
                                                onPlayAlbum = { onPlayAlbumSummary(item) },
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun ZuneSectionTitle(title: String) {
    val accentInk = LocalTonewiseAccentInk.current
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
private fun QuickplayEnergyArcBars(
    heights: List<Float>,
    accentInk: Color,
    maxBarHeight: Dp,
) {
    Row(
        horizontalArrangement = Arrangement.spacedBy(3.dp),
        verticalAlignment = Alignment.Bottom,
        modifier = Modifier.height(maxBarHeight),
    ) {
        heights.forEachIndexed { idx, frac ->
            val clamped = frac.coerceIn(0.18f, 1.0f)
            Box(
                modifier =
                    Modifier.width(3.dp)
                        .height(maxBarHeight * clamped)
                        .background(
                            accentInk.copy(alpha = if (idx == heights.lastIndex / 2) 1.0f else 0.52f)
                        )
            )
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun QuickplayAlbumTile(
    summary: QuickplayAlbumSummary,
    album: Album?,
    tileSize: Dp = 116.dp,
    onInspectAlbum: () -> Unit,
    onPlayAlbum: () -> Unit,
) {
    val haptic = LocalHapticFeedback.current
    val accentInk = LocalTonewiseAccentInk.current
    val inspectDesc = stringResource(R.string.desc_quickplay_inspect_album, summary.albumTitle)
    val playDesc = stringResource(R.string.desc_quickplay_play_album, summary.albumTitle)
    Column(
        modifier =
            Modifier.width(tileSize)
                .combinedClickable(
                    onClick = {
                        haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                        onInspectAlbum()
                    },
                    onLongClick = {
                        haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                        onPlayAlbum()
                    },
                )
                .semantics { contentDescription = inspectDesc }
    ) {
        val coverShape = MaterialTheme.shapes.large
        Box(
            modifier =
                Modifier.size(tileSize)
                    .clip(coverShape)
                    .background(MaterialTheme.colorScheme.surfaceContainer, coverShape)
        ) {
            ZuneBoundCoverTile(
                target = album,
                cachedCoverId = summary.coverId,
                fallbackLabel = summary.albumTitle,
                shape = coverShape,
            )
            Box(
                modifier =
                    Modifier.fillMaxWidth()
                        .height(38.dp)
                        .align(Alignment.BottomCenter)
                        .background(
                            Brush.verticalGradient(
                                listOf(Color.Transparent, Color.Black.copy(alpha = 0.50f))
                            )
                        )
            )
            // Dual-hotzone direct play button (44dp touch buffer wrapping 32dp badge)
            Box(
                modifier =
                    Modifier.align(Alignment.BottomEnd)
                        .size(44.dp)
                        .clickable {
                            haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            onPlayAlbum()
                        }
                        .semantics { contentDescription = playDesc },
                contentAlignment = Alignment.BottomEnd,
            ) {
                Box(
                    modifier =
                        Modifier.padding(6.dp)
                            .size(28.dp)
                            .background(MaterialTheme.colorScheme.primary.copy(alpha = 0.94f)),
                    contentAlignment = Alignment.Center,
                ) {
                    Text(
                        text = "▶",
                        fontSize = 11.sp,
                        color = MaterialTheme.colorScheme.onPrimary,
                    )
                }
            }
        }
        Spacer(modifier = Modifier.height(4.dp))
        Text(
            text = summary.albumTitle,
            style = MaterialTheme.typography.bodySmall,
            fontWeight = FontWeight.Medium,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
        )
        Text(
            text = summary.artist,
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

private val LocalQuickplayImageLoader = staticCompositionLocalOf<ImageLoader?> { null }

@Composable
private fun ZuneBoundCoverTile(
    target: Any?,
    cachedCoverId: String = "",
    fallbackLabel: String,
    shape: Shape = RectangleShape,
    roundMode: Boolean = false,
) {
    val context = LocalContext.current
    val loader = LocalQuickplayImageLoader.current
    val bgColor = MaterialTheme.colorScheme.surfaceContainer.toArgb()
    val compositionCornerRatio = if (roundMode) 0.15f else 0f
    val sizePx = with(LocalDensity.current) { 160.dp.roundToPx().coerceIn(96, 384) }
    val cachedCover =
        remember(cachedCoverId) { QuickplayCoverResolver.fromId(context, cachedCoverId) }
    val coverData =
        remember(target, cachedCover, bgColor, compositionCornerRatio) {
            when (target) {
                is Album -> {
                    val covers = target.covers.covers
                    when (covers.size) {
                        0 -> cachedCover
                        1 -> covers[0]
                        else -> {
                            var best = covers[0]
                            var bestCount = 0
                            val counts = HashMap<String, Int>(covers.size)
                            for (c in covers) {
                                val next = (counts[c.id] ?: 0) + 1
                                counts[c.id] = next
                                if (next > bestCount) {
                                    bestCount = next
                                    best = c
                                }
                            }
                            best
                        }
                    }
                }
                is Song -> target.cover ?: cachedCover
                is Artist ->
                    SmatteringCoverComposition(
                        target.covers,
                        compositionCornerRatio,
                        target.uid.toString().hashCode(),
                        bgColor,
                    )
                is Playlist ->
                    StackCoverComposition(
                        target.covers,
                        compositionCornerRatio,
                        target.uid.toString().hashCode(),
                        bgColor,
                    )
                else -> cachedCover
            }
        }
    if (coverData == null || loader == null) {
        Box(
            modifier =
                Modifier.fillMaxSize()
                    .clip(shape)
                    .background(MaterialTheme.colorScheme.surfaceContainerHigh),
            contentAlignment = Alignment.Center,
        ) {
            Text(
                text = fallbackLabel.take(2).uppercase(),
                style = MaterialTheme.typography.titleMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        return
    }
    val bitmap by
        produceState<ImageBitmap?>(initialValue = null, key1 = coverData, key2 = sizePx) {
            val req =
                ImageRequest.Builder(context)
                    .data(coverData)
                    .size(sizePx, sizePx)
                    .build()
            val result = loader.execute(req)
            value = (result as? SuccessResult)?.image?.toBitmap()?.asImageBitmap()
        }
    val bmp = bitmap
    if (bmp != null) {
        Image(
            bitmap = bmp,
            contentDescription = fallbackLabel,
            contentScale = ContentScale.Crop,
            modifier = Modifier.fillMaxSize().clip(shape),
        )
    } else {
        Box(
            modifier =
                Modifier.fillMaxSize()
                    .clip(shape)
                    .background(MaterialTheme.colorScheme.surfaceContainerHigh),
            contentAlignment = Alignment.Center,
        ) {
            Text(
                text = fallbackLabel.take(2).uppercase(),
                style = MaterialTheme.typography.titleMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

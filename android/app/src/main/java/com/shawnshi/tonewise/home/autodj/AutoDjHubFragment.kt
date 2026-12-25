/*
 * Copyright (c) 2026 Tonewise Project
 * AutoDjHubFragment.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.home.autodj

import android.content.res.Configuration
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.platform.rememberNestedScrollInteropConnection
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.home.HomeViewModel
import com.shawnshi.tonewise.home.focus.FocusTriStateMatrix
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.MusicViewModel
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.music.resolveNames
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.formatDurationMs
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.FocusFilterSpec
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.sync.SceneBanner
import com.shawnshi.tonewise.sync.SessionSlotStore
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.TonewiseDisplayFontFamily
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.showToast
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.oxycblt.musikr.Song

/**
 * Zune Panorama Level-1 `autodj` hub providing direct 1-tap access to time-aware 50-track
 * Auto DJ mixes, 5D preset launches, Boolean 5D filter, and LAN/Last.fm controls.
 */
@AndroidEntryPoint
class AutoDjHubFragment : Fragment() {
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var sessionSlotStore: SessionSlotStore
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController

    private val playbackModel: PlaybackViewModel by activityViewModels()
    private val musicModel: MusicViewModel by activityViewModels()
    private val homeModel: HomeViewModel by activityViewModels()

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View =
        ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val scenes by lanSyncRepository.scenes.collectAsStateWithLifecycle()
                val activeSceneLabel by sessionSlotStore.activeSceneLabel.collectAsStateWithLifecycle()
                val libraryRevision by musicRepository.libraryRevision.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                val pendingMutations by lanSyncRepository.pendingMutationCount.collectAsStateWithLifecycle()
                val focusSpec by homeModel.focusFilterSpec.collectAsStateWithLifecycle()
                val scope = rememberCoroutineScope()
                var generatingKey by remember { mutableStateOf<String?>(null) }
                var summaryText by remember { mutableStateOf<String?>(null) }

                val timeProfile =
                    remember(libraryRevision) { AutoDjEngine.resolveTimeProfile() }
                val sceneCounts by
                    produceState<Map<String, Int>>(
                        initialValue = emptyMap(),
                        scenes,
                        libraryRevision,
                    ) {
                        value =
                            withContext(Dispatchers.Default) {
                                lanSyncRepository.countSongsForScenes(scenes)
                            }
                    }

                val focusMatchedSongs by
                    produceState<List<Song>>(
                        initialValue = emptyList(),
                        focusSpec,
                        libraryRevision,
                        pendingMutations,
                    ) {
                        value =
                            withContext(Dispatchers.Default) {
                                lanSyncRepository.matchSongsByFocus(focusSpec, null)
                            }
                    }

                fun launchMix(scene: SceneBanner?) {
                    if (generatingKey != null) return
                    generatingKey = scene?.id ?: "__hero__"
                    scope.launch {
                        try {
                            val (result, ordered) =
                                withContext(Dispatchers.Default) {
                                    lanSyncRepository.generateAutoDjPlaylist(
                                        scene = scene,
                                        targetCount = AutoDjEngine.DEFAULT_TARGET_COUNT,
                                    )
                                }
                            if (!isAdded) return@launch
                            if (ordered.isNotEmpty()) {
                                val label = scene?.title ?: "Auto DJ · ${result.profile.periodLabel}"
                                sessionSlotStore.setActiveScene(label)
                                summaryText = result.summaryText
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
                        } finally {
                            generatingKey = null
                        }
                    }
                }

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    val nestedScroll = rememberNestedScrollInteropConnection()
                    val context = LocalContext.current
                    val haptics = LocalHapticFeedback.current
                    val accentInk = LocalTonewiseAccentInk.current
                    val configuration = LocalConfiguration.current
                    val isLandscapeWide =
                        configuration.orientation == Configuration.ORIENTATION_LANDSCAPE &&
                            configuration.screenWidthDp >= 600
                    val orderedMatches by
                        produceState(
                            initialValue = focusMatchedSongs,
                            focusMatchedSongs,
                            focusSpec.sortArc,
                        ) {
                            value =
                                if (focusSpec.sortArc == "work_shuffle" && focusMatchedSongs.isNotEmpty()) {
                                    withContext(Dispatchers.Default) {
                                        lanSyncRepository.orderSongsWorkShuffle(focusMatchedSongs)
                                    }
                                } else {
                                    focusMatchedSongs
                                }
                        }

                    Surface(modifier = Modifier.fillMaxSize(), color = Color.Transparent) {
                        if (isLandscapeWide) {
                            Row(
                                modifier =
                                    Modifier.fillMaxSize()
                                        .windowInsetsPadding(WindowInsets.navigationBars.only(WindowInsetsSides.Bottom)),
                            ) {
                                LazyColumn(
                                    modifier =
                                        Modifier.weight(0.44f)
                                            .fillMaxHeight()
                                            .nestedScroll(nestedScroll),
                                    contentPadding =
                                        PaddingValues(start = 16.dp, end = 12.dp, top = 6.dp, bottom = 76.dp),
                                    verticalArrangement = Arrangement.spacedBy(12.dp),
                                ) {
                                    item(key = "hero") {
                                        AutoDjHeroCard(
                                            periodLabel = timeProfile.periodLabel.lowercase(),
                                            subtitle = summaryText ?: timeProfile.description,
                                            isGenerating = generatingKey == "__hero__",
                                            isBusy = generatingKey != null,
                                            compact = true,
                                            onLaunch = {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                launchMix(null)
                                            },
                                        )
                                    }
                                    item(key = "presets_grid") {
                                        AutoDjScenesGrid(
                                            scenes = scenes,
                                            sceneCounts = sceneCounts,
                                            activeSceneLabel = activeSceneLabel,
                                            accentInk = accentInk,
                                            isBusy = generatingKey != null,
                                            compact = true,
                                            onSelectScene = { scene ->
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                launchMix(scene)
                                            },
                                        )
                                    }
                                }
                                Box(
                                    modifier =
                                        Modifier.width(1.dp)
                                            .fillMaxHeight()
                                            .background(MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))
                                )
                                LazyColumn(
                                    modifier =
                                        Modifier.weight(0.56f)
                                            .fillMaxHeight()
                                            .nestedScroll(nestedScroll),
                                    contentPadding =
                                        PaddingValues(start = 12.dp, end = 16.dp, top = 6.dp, bottom = 76.dp),
                                    verticalArrangement = Arrangement.spacedBy(12.dp),
                                ) {
                                    item(key = "inline_focus_funnel") {
                                        AutoDjInlineFocusPanel(
                                            focusSpec = focusSpec,
                                            orderedMatches = orderedMatches,
                                            accentInk = accentInk,
                                            onReset = { homeModel.resetFocusFilterSpec() },
                                            onSpecChange = { homeModel.updateFocusFilterSpec(it) },
                                            onPlaySong = { song ->
                                                val label = context.getString(R.string.lbl_focus_filter)
                                                sessionSlotStore.setActiveScene(label)
                                                val startIdx = orderedMatches.indexOfFirst { it.uid == song.uid }.coerceAtLeast(0)
                                                playbackModel.restoreSessionQueue(
                                                    songs = orderedMatches,
                                                    index = startIdx,
                                                    positionMs = 0L,
                                                )
                                            },
                                            onQueueMatches = {
                                                if (orderedMatches.isEmpty()) {
                                                    requireContext().showToast(R.string.lbl_scene_no_matches)
                                                } else {
                                                    playbackModel.addToQueue(orderedMatches)
                                                    requireContext().showToast(R.string.lng_queue_added)
                                                }
                                            },
                                            onPlayMatches = {
                                                if (orderedMatches.isEmpty()) {
                                                    requireContext().showToast(R.string.lbl_scene_no_matches)
                                                } else {
                                                    val label = context.getString(R.string.lbl_focus_filter)
                                                    sessionSlotStore.setActiveScene(label)
                                                    lanSyncRepository.scheduleM3u8WriteBack(label, orderedMatches)
                                                    playbackModel.play(orderedMatches)
                                                }
                                            },
                                        )
                                    }
                                }
                            }
                        } else {
                            Box(modifier = Modifier.fillMaxSize()) {
                                LazyColumn(
                                    modifier =
                                        Modifier.fillMaxSize()
                                            .nestedScroll(nestedScroll)
                                            .windowInsetsPadding(WindowInsets.navigationBars.only(WindowInsetsSides.Bottom)),
                                    contentPadding =
                                        PaddingValues(start = 16.dp, end = 16.dp, top = 8.dp, bottom = 156.dp),
                                    verticalArrangement = Arrangement.spacedBy(16.dp),
                                ) {
                                    item(key = "hero") {
                                        AutoDjHeroCard(
                                            periodLabel = timeProfile.periodLabel.lowercase(),
                                            subtitle = summaryText ?: timeProfile.description,
                                            isGenerating = generatingKey == "__hero__",
                                            isBusy = generatingKey != null,
                                            compact = false,
                                            onLaunch = {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                launchMix(null)
                                            },
                                        )
                                    }

                                    item(key = "presets_grid") {
                                        AutoDjScenesGrid(
                                            scenes = scenes,
                                            sceneCounts = sceneCounts,
                                            activeSceneLabel = activeSceneLabel,
                                            accentInk = accentInk,
                                            isBusy = generatingKey != null,
                                            compact = false,
                                            onSelectScene = { scene ->
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                launchMix(scene)
                                            },
                                        )
                                    }

                                    // Option B: Inline 5D Focus Funnel + Live Matched Preview Queue
                                    item(key = "inline_focus_funnel") {
                                        AutoDjInlineFocusPanel(
                                            focusSpec = focusSpec,
                                            orderedMatches = orderedMatches,
                                            accentInk = accentInk,
                                            onReset = { homeModel.resetFocusFilterSpec() },
                                            onSpecChange = { homeModel.updateFocusFilterSpec(it) },
                                            onPlaySong = { song ->
                                                val label = context.getString(R.string.lbl_focus_filter)
                                                sessionSlotStore.setActiveScene(label)
                                                val startIdx = orderedMatches.indexOfFirst { it.uid == song.uid }.coerceAtLeast(0)
                                                playbackModel.restoreSessionQueue(
                                                    songs = orderedMatches,
                                                    index = startIdx,
                                                    positionMs = 0L,
                                                )
                                            },
                                            onQueueMatches = {
                                                if (orderedMatches.isEmpty()) {
                                                    requireContext().showToast(R.string.lbl_scene_no_matches)
                                                } else {
                                                    playbackModel.addToQueue(orderedMatches)
                                                    requireContext().showToast(R.string.lng_queue_added)
                                                }
                                            },
                                            onPlayMatches = {
                                                if (orderedMatches.isEmpty()) {
                                                    requireContext().showToast(R.string.lbl_scene_no_matches)
                                                } else {
                                                    val label = context.getString(R.string.lbl_focus_filter)
                                                    sessionSlotStore.setActiveScene(label)
                                                    lanSyncRepository.scheduleM3u8WriteBack(label, orderedMatches)
                                                    playbackModel.play(orderedMatches)
                                                }
                                            },
                                        )
                                    }
                                }
                                if (orderedMatches.isNotEmpty() && (!focusSpec.isEmpty || focusSpec.sortArc != "flat")) {
                                    val totalDurMs = remember(orderedMatches) { orderedMatches.sumOf { it.durationMs.coerceAtLeast(0L) } }
                                    val durLabel =
                                        remember(totalDurMs) {
                                            com.shawnshi.tonewise.ui.MobileUiExperienceLogic.formatCompactRemainingDuration(totalDurMs)
                                        }
                                    Row(
                                        modifier =
                                            Modifier.align(Alignment.BottomCenter)
                                                .fillMaxWidth()
                                                .windowInsetsPadding(WindowInsets.navigationBars.only(WindowInsetsSides.Bottom))
                                                .padding(start = 12.dp, end = 12.dp, bottom = 78.dp)
                                                .clip(MaterialTheme.shapes.small)
                                                .border(1.dp, accentInk.copy(alpha = 0.6f), MaterialTheme.shapes.small)
                                                .background(MaterialTheme.colorScheme.surfaceContainerLow.copy(alpha = 0.96f))
                                                .padding(horizontal = 12.dp, vertical = 8.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                                    ) {
                                        Text(
                                            text = stringResource(R.string.fmt_autodj_sticky_summary, orderedMatches.size, durLabel),
                                            style = MaterialTheme.typography.labelMedium.copy(fontFeatureSettings = "tnum"),
                                            color = MaterialTheme.colorScheme.onSurface,
                                            modifier = Modifier.weight(1f),
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        Button(
                                            onClick = {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                val label = context.getString(R.string.lbl_focus_filter)
                                                sessionSlotStore.setActiveScene(label)
                                                lanSyncRepository.scheduleM3u8WriteBack(label, orderedMatches)
                                                playbackModel.play(orderedMatches)
                                            },
                                            shape = MaterialTheme.shapes.small,
                                            modifier = Modifier.defaultMinSize(minHeight = 36.dp),
                                        ) {
                                            Text(text = stringResource(R.string.lbl_quickplay_start_radio))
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
private fun AutoDjHeroCard(
    periodLabel: String,
    subtitle: String,
    isGenerating: Boolean,
    isBusy: Boolean,
    compact: Boolean,
    onLaunch: () -> Unit,
) {
    Column(
        modifier =
            Modifier.fillMaxWidth()
                .clip(MaterialTheme.shapes.small)
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .padding(if (compact) 12.dp else 16.dp)
    ) {
        Text(
            text = periodLabel,
            fontFamily = TonewiseDisplayFontFamily,
            fontSize = if (compact) 21.sp else 26.sp,
            fontWeight = FontWeight.Light,
            color = MaterialTheme.colorScheme.onSurface,
        )
        Spacer(modifier = Modifier.height(if (compact) 2.dp else 4.dp))
        Text(
            text = subtitle,
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = if (compact) 2 else Int.MAX_VALUE,
            overflow = TextOverflow.Ellipsis,
        )
        Spacer(modifier = Modifier.height(if (compact) 10.dp else 14.dp))
        Button(
            onClick = onLaunch,
            enabled = !isBusy,
            shape = MaterialTheme.shapes.small,
            colors =
                ButtonDefaults.buttonColors(
                    containerColor = MaterialTheme.colorScheme.primary,
                    contentColor = MaterialTheme.colorScheme.onPrimary,
                ),
            modifier =
                Modifier.fillMaxWidth()
                    .then(if (compact) Modifier.defaultMinSize(minHeight = 40.dp) else Modifier),
        ) {
            if (isGenerating) {
                CircularProgressIndicator(
                    modifier = Modifier.size(18.dp),
                    strokeWidth = 2.dp,
                    color = MaterialTheme.colorScheme.onPrimary,
                )
            } else {
                Text(text = stringResource(R.string.lbl_autodj_action))
            }
        }
    }
}

@Composable
private fun AutoDjScenesGrid(
    scenes: List<SceneBanner>,
    sceneCounts: Map<String, Int>,
    activeSceneLabel: String,
    accentInk: Color,
    isBusy: Boolean,
    compact: Boolean,
    onSelectScene: (SceneBanner) -> Unit,
) {
    val context = LocalContext.current
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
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
                text = "scenes",
                fontSize = 14.sp,
                fontWeight = FontWeight.SemiBold,
                letterSpacing = 0.6.sp,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        val rows = scenes.chunked(2)
        for (pair in rows) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                for (scene in pair) {
                    val isActive = activeSceneLabel == scene.title
                    val count = sceneCounts[scene.id] ?: 0
                    Box(
                        modifier =
                            Modifier.weight(1f)
                                .heightIn(min = if (compact) 66.dp else 88.dp)
                                .clip(MaterialTheme.shapes.small)
                                .background(
                                    if (isActive) {
                                        MaterialTheme.colorScheme.primary
                                    } else {
                                        MaterialTheme.colorScheme.surfaceContainerLow
                                    }
                                )
                                .border(
                                    1.dp,
                                    if (isActive) MaterialTheme.colorScheme.primary
                                    else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f),
                                    shape = MaterialTheme.shapes.small,
                                )
                                .clickable(enabled = !isBusy) { onSelectScene(scene) }
                                .padding(if (compact) 8.dp else 10.dp)
                    ) {
                        Column(modifier = Modifier.align(Alignment.BottomStart)) {
                            Text(
                                text = scene.title,
                                style = MaterialTheme.typography.titleSmall,
                                color =
                                    if (isActive) MaterialTheme.colorScheme.onPrimary
                                    else MaterialTheme.colorScheme.onSurface,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            Text(
                                text =
                                    context.resources.getQuantityString(
                                        R.plurals.fmt_song_count,
                                        count,
                                        count,
                                    ),
                                style =
                                    MaterialTheme.typography.labelSmall.copy(
                                        fontFeatureSettings = "tnum"
                                    ),
                                color =
                                    if (isActive) {
                                        MaterialTheme.colorScheme.onPrimary.copy(alpha = 0.85f)
                                    } else {
                                        MaterialTheme.colorScheme.onSurfaceVariant
                                    },
                            )
                        }
                    }
                }
                if (pair.size == 1) {
                    Spacer(modifier = Modifier.weight(1f))
                }
            }
        }
    }
}

@Composable
private fun AutoDjInlineFocusPanel(
    focusSpec: FocusFilterSpec,
    orderedMatches: List<Song>,
    accentInk: Color,
    onReset: () -> Unit,
    onSpecChange: (FocusFilterSpec) -> Unit,
    onPlaySong: (Song) -> Unit,
    onQueueMatches: () -> Unit,
    onPlayMatches: () -> Unit,
) {
    val context = LocalContext.current
    Column(
        modifier =
            Modifier.fillMaxWidth()
                .clip(MaterialTheme.shapes.small)
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .padding(14.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = stringResource(R.string.lbl_focus_inline_funnel),
                fontSize = 14.sp,
                fontWeight = FontWeight.SemiBold,
                color = accentInk,
            )
            TextButton(
                onClick = onReset,
                enabled = !focusSpec.isEmpty || focusSpec.sortArc != "flat",
            ) {
                Text(stringResource(R.string.lbl_focus_reset))
            }
        }

        Text(
            text = stringResource(R.string.lbl_focus_hint),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )

        FocusTriStateMatrix(
            spec = focusSpec,
            onSpecChange = onSpecChange,
        )

        HorizontalDivider()

        Text(
            text = stringResource(R.string.lbl_focus_preview_queue, orderedMatches.size),
            style = MaterialTheme.typography.labelLarge,
            color = MaterialTheme.colorScheme.onSurface,
        )

        if (orderedMatches.isNotEmpty()) {
            val sample = remember(orderedMatches) { orderedMatches.take(24) }
            val mutedBarColor = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(
                    text = stringResource(R.string.lbl_autodj_energy_arc),
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Canvas(
                    modifier =
                        Modifier.fillMaxWidth()
                            .height(28.dp)
                            .background(MaterialTheme.colorScheme.surfaceContainer)
                            .padding(horizontal = 4.dp, vertical = 3.dp)
                ) {
                    val count = sample.size
                    if (count > 0) {
                        val gap = 2.dp.toPx()
                        val barW = ((size.width - gap * (count - 1)) / count).coerceAtLeast(2f)
                        sample.forEachIndexed { idx, song ->
                            val energyNorm =
                                when (song.djEnergy?.lowercase()) {
                                    "high" -> 0.95f
                                    "medium" -> 0.62f
                                    "low" -> 0.34f
                                    else -> ((song.durationMs.coerceIn(60_000L, 480_000L) - 60_000L) / 420_000f * 0.5f + 0.35f)
                                }
                            val barH = (size.height * energyNorm).coerceAtLeast(4f)
                            val x = idx * (barW + gap)
                            drawRect(
                                color = if (idx == 0) accentInk else if (idx < 6) accentInk.copy(alpha = 0.55f) else mutedBarColor,
                                topLeft = Offset(x, size.height - barH),
                                size = Size(barW, barH),
                            )
                        }
                    }
                }
            }
        }

        for (song in orderedMatches.take(6)) {
            Row(
                modifier =
                    Modifier.fillMaxWidth()
                        .defaultMinSize(minHeight = 44.dp)
                        .clickable { onPlaySong(song) }
                        .padding(vertical = 4.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(modifier = Modifier.weight(1f).padding(end = 8.dp)) {
                    Text(
                        text = song.name.resolve(context),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurface,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    Text(
                        text = song.artists.resolveNames(context),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
                Text(
                    text = song.durationMs.formatDurationMs(true),
                    style =
                        MaterialTheme.typography.labelSmall.copy(
                            fontFeatureSettings = "tnum"
                        ),
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            OutlinedButton(
                onClick = onQueueMatches,
                enabled = orderedMatches.isNotEmpty(),
                shape = MaterialTheme.shapes.small,
                modifier = Modifier.weight(1f),
            ) {
                Text(stringResource(R.string.lbl_focus_queue_add, orderedMatches.size))
            }
            Button(
                onClick = onPlayMatches,
                enabled = orderedMatches.isNotEmpty(),
                shape = MaterialTheme.shapes.small,
                modifier = Modifier.weight(1f),
            ) {
                Text(stringResource(R.string.fmt_dj_play_matches, orderedMatches.size))
            }
        }
    }
}

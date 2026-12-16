/*
 * Copyright (c) 2026 Tonewise Project
 * ZuneAppBarDrawerSheet.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.appcompat.app.AppCompatDelegate
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.google.android.material.bottomsheet.BackportBottomSheetBehavior
import com.google.android.material.bottomsheet.BackportBottomSheetDialog
import com.google.android.material.bottomsheet.BackportBottomSheetDialogFragment
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.home.HomeViewModel
import com.shawnshi.tonewise.home.focus.FocusFilterDialog
import com.shawnshi.tonewise.image.CoverView
import com.shawnshi.tonewise.music.MusicViewModel
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.music.resolveNames
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.dsp.DspControlDialog
import com.shawnshi.tonewise.playback.ui.clock.DeskClockDialog
import com.shawnshi.tonewise.sync.ScenesAndSyncDialog
import com.shawnshi.tonewise.util.showToast
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import org.oxycblt.musikr.Song

/**
 * Zune Metro `···` AppBar Drawer housing global utilities, LAN Sync/Last.fm,
 * 5D Focus filter, Rescan, Settings, and About without cluttering the Panorama top chrome.
 */
@AndroidEntryPoint
class ZuneAppBarDrawerSheet : BackportBottomSheetDialogFragment() {
    private val playbackModel: PlaybackViewModel by activityViewModels()
    private val homeModel: HomeViewModel by activityViewModels()
    private val musicModel: MusicViewModel by activityViewModels()

    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController

    override fun onStart() {
        super.onStart()
        val bsDialog = dialog as? BackportBottomSheetDialog ?: return
        bsDialog.window?.let { WindowCompat.setDecorFitsSystemWindows(it, false) }
        var ancestor = view?.parent
        while (ancestor is View) {
            ancestor.fitsSystemWindows = false
            ancestor = ancestor.parent
        }
        view?.let { ViewCompat.requestApplyInsets(it) }
        bsDialog.behavior.apply {
            skipCollapsed = true
            state = BackportBottomSheetBehavior.STATE_EXPANDED
        }
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View =
        ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val activeAccent by
                    dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                val currentSong by playbackModel.song.collectAsStateWithLifecycle()
                val isPlaying by playbackModel.isPlaying.collectAsStateWithLifecycle()
                var selectedThemeMode by remember { mutableIntStateOf(uiSettings.theme) }
                var dynamicAccentEnabled by remember {
                    mutableStateOf(uiSettings.enableDynamicCoverAccent)
                }

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (dynamicAccentEnabled) activeAccent else null,
                ) {
                    ZuneDrawerContent(
                        currentSong = currentSong,
                        isPlaying = isPlaying,
                        hasActiveSong = currentSong != null,
                        selectedThemeMode = selectedThemeMode,
                        dynamicAccentEnabled = dynamicAccentEnabled,
                        onTogglePlayPause = { playbackModel.togglePlaying() },
                        onSelectThemeMode = { mode ->
                            selectedThemeMode = mode
                            uiSettings.theme = mode
                            AppCompatDelegate.setDefaultNightMode(mode)
                            dismissAllowingStateLoss()
                        },
                        onToggleDynamicAccent = {
                            val next = !dynamicAccentEnabled
                            dynamicAccentEnabled = next
                            uiSettings.enableDynamicCoverAccent = next
                            if (!next) {
                                dynamicAccentController.clear()
                            }
                        },
                        onOpenNowPlaying = {
                            playbackModel.openPlayback()
                            dismissAllowingStateLoss()
                        },
                        onOpenFocusFilter = {
                            val fm = parentFragmentManager
                            dismissAllowingStateLoss()
                            if (fm.findFragmentByTag(FocusFilterDialog.TAG) == null) {
                                FocusFilterDialog.newInstance().show(fm, FocusFilterDialog.TAG)
                            }
                        },
                        onOpenSyncAndLastFm = {
                            val fm = parentFragmentManager
                            dismissAllowingStateLoss()
                            if (fm.findFragmentByTag(ScenesAndSyncDialog.TAG) == null) {
                                ScenesAndSyncDialog.newInstance().show(fm, ScenesAndSyncDialog.TAG)
                            }
                        },
                        onOpenDspConsole = {
                            val fm = parentFragmentManager
                            dismissAllowingStateLoss()
                            if (fm.findFragmentByTag(DspControlDialog.TAG) == null) {
                                DspControlDialog.newInstance().show(fm, DspControlDialog.TAG)
                            }
                        },
                        onOpenDeskClock = {
                            val fm = parentFragmentManager
                            dismissAllowingStateLoss()
                            if (fm.findFragmentByTag(DeskClockDialog.TAG) == null) {
                                DeskClockDialog.newInstance().show(fm, DeskClockDialog.TAG)
                            }
                        },
                        onRescanLibrary = {
                            musicModel.rescan()
                            requireContext().showToast(R.string.lbl_rescan_started)
                            dismissAllowingStateLoss()
                        },
                        onOpenSettings = {
                            playbackModel.openMain()
                            homeModel.showSettings()
                            dismissAllowingStateLoss()
                        },
                        onOpenAbout = {
                            playbackModel.openMain()
                            homeModel.showAbout()
                            dismissAllowingStateLoss()
                        },
                    )
                }
            }
        }

    companion object {
        const val TAG = "ZuneAppBarDrawerSheet"
    }
}

@Composable
private fun ZuneDrawerContent(
    currentSong: Song?,
    isPlaying: Boolean,
    hasActiveSong: Boolean,
    selectedThemeMode: Int,
    dynamicAccentEnabled: Boolean,
    onTogglePlayPause: () -> Unit,
    onSelectThemeMode: (Int) -> Unit,
    onToggleDynamicAccent: () -> Unit,
    onOpenNowPlaying: () -> Unit,
    onOpenFocusFilter: () -> Unit,
    onOpenSyncAndLastFm: () -> Unit,
    onOpenDspConsole: () -> Unit,
    onOpenDeskClock: () -> Unit,
    onRescanLibrary: () -> Unit,
    onOpenSettings: () -> Unit,
    onOpenAbout: () -> Unit,
) {
    val context = LocalContext.current
    val haptic = LocalHapticFeedback.current
    val accentInk = LocalTonewiseAccentInk.current

    Surface(
        modifier = Modifier.fillMaxWidth(),
        color = MaterialTheme.colorScheme.surface,
        contentColor = MaterialTheme.colorScheme.onSurface,
    ) {
        Column(
            modifier =
                Modifier.fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .navigationBarsPadding()
                    .padding(bottom = 16.dp)
        ) {
            Box(
                modifier =
                    Modifier.fillMaxWidth()
                        .height(2.dp)
                        .background(MaterialTheme.colorScheme.primary)
            )
            Spacer(modifier = Modifier.height(8.dp))
            Box(
                modifier =
                    Modifier.align(Alignment.CenterHorizontally)
                        .width(36.dp)
                        .height(3.dp)
                        .background(MaterialTheme.colorScheme.outlineVariant)
            )
            Spacer(modifier = Modifier.height(10.dp))

            if (currentSong != null) {
                Row(
                    modifier =
                        Modifier.fillMaxWidth()
                            .padding(horizontal = 20.dp)
                            .height(IntrinsicSize.Min)
                            .clip(MaterialTheme.shapes.small)
                            .border(
                                1.dp,
                                MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.65f),
                                MaterialTheme.shapes.small,
                            )
                            .background(MaterialTheme.colorScheme.surfaceContainerLow)
                            .clickable {
                                haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                onOpenNowPlaying()
                            },
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Box(
                        modifier =
                            Modifier.width(3.dp)
                                .fillMaxHeight()
                                .background(accentInk)
                    )
                    Box(
                        modifier =
                            Modifier.padding(start = 10.dp, top = 10.dp, bottom = 10.dp)
                                .size(48.dp)
                                .clip(MaterialTheme.shapes.extraSmall)
                                .background(MaterialTheme.colorScheme.surfaceContainer)
                    ) {
                        AndroidView(
                            modifier = Modifier.fillMaxSize(),
                            factory = {
                                LayoutInflater.from(context)
                                    .inflate(R.layout.view_zune_cover_tile, null) as CoverView
                            },
                            update = { coverView ->
                                val key = "drawer:${currentSong.uid}"
                                if (coverView.tag != key) {
                                    coverView.tag = key
                                    coverView.bind(currentSong)
                                }
                            },
                        )
                    }
                    Column(
                        modifier = Modifier.weight(1f).padding(horizontal = 12.dp, vertical = 10.dp),
                        verticalArrangement = Arrangement.spacedBy(2.dp),
                    ) {
                        Text(
                            text = currentSong.name.resolve(context),
                            style = MaterialTheme.typography.titleSmall,
                            fontWeight = FontWeight.Medium,
                            color = MaterialTheme.colorScheme.onSurface,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Text(
                            text = currentSong.artists.resolveNames(context),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    Box(
                        modifier =
                            Modifier.size(48.dp)
                                .clickable {
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    onTogglePlayPause()
                                },
                        contentAlignment = Alignment.Center,
                    ) {
                        Icon(
                            painter =
                                painterResource(
                                    if (isPlaying) R.drawable.ic_pause_24
                                    else R.drawable.ic_play_24
                                ),
                            contentDescription =
                                stringResource(
                                    if (isPlaying) R.string.desc_pause else R.string.desc_play
                                ),
                            tint = accentInk,
                            modifier = Modifier.size(22.dp),
                        )
                    }
                }
                Spacer(modifier = Modifier.height(10.dp))
            }

            Column(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 20.dp),
                verticalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                Text(
                    text = stringResource(R.string.lbl_drawer_theme_title),
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    val themeModes =
                        listOf(
                            AppCompatDelegate.MODE_NIGHT_FOLLOW_SYSTEM to R.string.lbl_theme_quick_system,
                            AppCompatDelegate.MODE_NIGHT_NO to R.string.lbl_theme_quick_light,
                            AppCompatDelegate.MODE_NIGHT_YES to R.string.lbl_theme_quick_dark,
                        )
                    for ((mode, labelRes) in themeModes) {
                        val selected = selectedThemeMode == mode
                        Box(
                            modifier =
                                Modifier.weight(1f)
                                    .defaultMinSize(minHeight = 48.dp)
                                    .clip(MaterialTheme.shapes.small)
                                    .border(
                                        width = 1.dp,
                                        color =
                                            if (selected) accentInk
                                            else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.7f),
                                        shape = MaterialTheme.shapes.small,
                                    )
                                    .background(
                                        if (selected) accentInk.copy(alpha = 0.14f)
                                        else MaterialTheme.colorScheme.surfaceContainerLow
                                    )
                                    .clickable {
                                        haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        onSelectThemeMode(mode)
                                    }
                                    .padding(horizontal = 6.dp),
                            contentAlignment = Alignment.Center,
                        ) {
                            Text(
                                text = stringResource(labelRes),
                                style = MaterialTheme.typography.labelMedium,
                                color =
                                    if (selected) accentInk
                                    else MaterialTheme.colorScheme.onSurface,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                    }

                    Box(
                        modifier =
                            Modifier.defaultMinSize(minHeight = 48.dp)
                                .clip(MaterialTheme.shapes.small)
                                .border(
                                    width = 1.dp,
                                    color =
                                        if (dynamicAccentEnabled) accentInk
                                        else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.7f),
                                    shape = MaterialTheme.shapes.small,
                                )
                                .background(
                                    if (dynamicAccentEnabled) accentInk.copy(alpha = 0.14f)
                                    else Color.Transparent
                                )
                                .clickable {
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    onToggleDynamicAccent()
                                }
                                .padding(horizontal = 10.dp),
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_cover_tint_toggle),
                            style = MaterialTheme.typography.labelMedium,
                            color =
                                if (dynamicAccentEnabled) accentInk
                                else MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                        )
                    }
                }
            }
            Spacer(modifier = Modifier.height(6.dp))

            ZuneDrawerItem(
                label = "now playing",
                subtitle = stringResource(R.string.lbl_playback),
                iconRes = R.drawable.ic_play_24,
                enabled = hasActiveSong,
                accented = hasActiveSong,
                onClick = onOpenNowPlaying,
            )
            ZuneDrawerItem(
                label = "5d filter",
                subtitle = stringResource(R.string.lbl_focus_filter_drawer),
                iconRes = R.drawable.ic_filter_24,
                onClick = onOpenFocusFilter,
            )
            ZuneDrawerItem(
                label = "sync & last.fm",
                subtitle = stringResource(R.string.lbl_sync_lastfm_drawer),
                iconRes = R.drawable.ic_share_24,
                onClick = onOpenSyncAndLastFm,
            )
            ZuneDrawerItem(
                label = "64-bit dsp",
                subtitle = stringResource(R.string.lbl_now_playing_dsp),
                iconRes = R.drawable.ic_accent_24,
                onClick = onOpenDspConsole,
            )
            ZuneDrawerItem(
                label = "oled clock",
                subtitle = stringResource(R.string.lbl_desk_clock),
                iconRes = R.drawable.ic_time_24,
                onClick = onOpenDeskClock,
            )

            HorizontalDivider(
                modifier = Modifier.padding(vertical = 6.dp),
                color = MaterialTheme.colorScheme.outlineVariant,
            )

            ZuneDrawerItem(
                label = "rescan library",
                subtitle = stringResource(R.string.lbl_rescan_library),
                iconRes = R.drawable.ic_indexer_24,
                onClick = onRescanLibrary,
            )
            ZuneDrawerItem(
                label = "settings",
                subtitle = stringResource(R.string.set_root_title),
                iconRes = R.drawable.ic_config_24,
                onClick = onOpenSettings,
            )
            ZuneDrawerItem(
                label = "about",
                subtitle = stringResource(R.string.lbl_about),
                iconRes = R.drawable.ic_about_24,
                onClick = onOpenAbout,
            )
        }
    }
}

@Composable
private fun ZuneDrawerItem(
    label: String,
    subtitle: String,
    iconRes: Int,
    enabled: Boolean = true,
    accented: Boolean = false,
    onClick: () -> Unit,
) {
    val haptic = LocalHapticFeedback.current
    val accentInk = LocalTonewiseAccentInk.current
    val primaryColor =
        when {
            !enabled -> MaterialTheme.colorScheme.onSurface.copy(alpha = 0.35f)
            accented -> accentInk
            else -> MaterialTheme.colorScheme.onSurface
        }
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .defaultMinSize(minHeight = 52.dp)
                .clickable(enabled = enabled) {
                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onClick()
                }
                .padding(horizontal = 24.dp, vertical = 12.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Row(
            modifier = Modifier.weight(1f),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            Icon(
                painter = painterResource(iconRes),
                contentDescription = null,
                tint = if (accented && enabled) accentInk else MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.size(20.dp),
            )
            Text(
                text = label,
                fontFamily = TonewiseDisplayFontFamily,
                fontSize = 22.sp,
                fontWeight = FontWeight.Light,
                letterSpacing = (-0.5).sp,
                color = primaryColor,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
        if (!subtitle.equals(label, ignoreCase = true)) {
            Spacer(modifier = Modifier.width(12.dp))
            Text(
                text = subtitle,
                style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

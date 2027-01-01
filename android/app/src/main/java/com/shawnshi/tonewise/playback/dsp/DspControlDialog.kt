/*
 * Copyright (c) 2026 Tonewise Project
 * DspControlDialog.kt is part of Tonewise.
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

package com.shawnshi.tonewise.playback.dsp

import android.content.ActivityNotFoundException
import android.content.Intent
import android.media.audiofx.AudioEffect
import android.os.Build
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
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
import androidx.compose.material3.Button
import androidx.compose.material3.ElevatedCard
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.ProgressBarRangeInfo
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.progressBarRangeInfo
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.setProgress
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.google.android.material.bottomsheet.BackportBottomSheetBehavior
import com.google.android.material.bottomsheet.BackportBottomSheetDialog
import com.google.android.material.bottomsheet.BackportBottomSheetDialogFragment
import dagger.hilt.android.AndroidEntryPoint
import java.util.Locale
import javax.inject.Inject
import com.shawnshi.tonewise.R
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.audio.AudioOutputManager
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.audio.SignalPathDialog
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.audio.SignalQualityTier
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.SignalPathPurityTier
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.TonewiseSignalPurityColors
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.showToast
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.ln
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin
import kotlin.math.sqrt

@AndroidEntryPoint
class DspControlDialog : BackportBottomSheetDialogFragment() {
    private val playbackModel: PlaybackViewModel by activityViewModels()
    @Inject lateinit var dspRepository: DspRepository
    @Inject lateinit var audioOutputManager: AudioOutputManager
    @Inject lateinit var playbackSettings: PlaybackSettings
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    private var equalizerLauncher: ActivityResultLauncher<Intent>? = null
    private var firFileLauncher: ActivityResultLauncher<Array<String>>? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        equalizerLauncher =
            registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {}
        firFileLauncher =
            registerForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
                if (uri != null) {
                    val imported = FirImpulseLoader.importFromUri(requireContext(), uri)
                    if (imported != null) {
                        dspRepository.updateConfig {
                            it.copy(
                                enabled = true,
                                firWavPath = imported.absolutePath,
                            )
                        }
                        requireContext().showToast(R.string.lbl_dsp_fir_imported)
                    } else {
                        requireContext().showToast(R.string.lbl_dsp_fir_import_failed)
                    }
                }
            }
    }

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

    override fun onDestroy() {
        equalizerLauncher = null
        firFileLauncher = null
        super.onDestroy()
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View {
        return ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val config by dspRepository.deviceConfig.collectAsStateWithLifecycle()
                val effectiveConfig by dspRepository.config.collectAsStateWithLifecycle()
                val autoEqPolicy by dspRepository.autoEqPolicy.collectAsStateWithLifecycle()
                val activeAutoEq by dspRepository.activeContentResolution.collectAsStateWithLifecycle()
                val profileLabel by dspRepository.activeProfileLabel.collectAsStateWithLifecycle()
                val isBitPerfectFlow = remember(playbackModel) {
                    playbackModel.signalPath.map { it.dspBypassed }.distinctUntilChanged()
                }
                val isBitPerfect by isBitPerfectFlow.collectAsStateWithLifecycle(
                    initialValue = playbackModel.signalPath.value.dspBypassed
                )
                val romHint by dspRepository.romConflictHint.collectAsStateWithLifecycle()
                val syncedProfiles by dspRepository.syncedProfiles.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    val initiallyPreventClip = remember { mutableStateOf(playbackSettings.replayGainPreventClipping) }
                    val targetLufsState = remember { mutableFloatStateOf(playbackSettings.replayGainTargetLufs) }
                    val callbacks =
                        remember(playbackModel, dspRepository, audioOutputManager, playbackSettings) {
                            DspSheetCallbacks(
                                onTogglePreventClipping = { enabled ->
                                    initiallyPreventClip.value = enabled
                                    playbackSettings.setReplayGainPreventClipping(enabled)
                                },
                                onSelectTargetLufs = { lufs ->
                                    targetLufsState.floatValue = lufs
                                    playbackSettings.setReplayGainTargetLufs(lufs)
                                },
                                onPickFirFile = {
                                    runCatching {
                                        firFileLauncher?.launch(arrayOf("audio/wav", "audio/x-wav", "application/octet-stream"))
                                    }.onFailure {
                                        requireContext().showToast(R.string.err_no_app)
                                    }
                                },
                                onClearFirFile = {
                                    dspRepository.updateConfig { it.copy(firWavPath = null) }
                                },
                                onApplySyncedProfile = { fileName ->
                                    if (dspRepository.applySyncedDeviceProfile(fileName)) {
                                        android.widget.Toast.makeText(
                                            requireContext(),
                                            getString(R.string.fmt_dsp_synced_profile_applied, fileName),
                                            android.widget.Toast.LENGTH_SHORT,
                                        ).show()
                                    }
                                },
                                onDisableBitPerfect = { playbackSettings.setUsbBitPerfect(false) },
                                onUpdateConfig = { transform -> dspRepository.updateConfig(transform) },
                                onApplyPreset = { preset -> dspRepository.applyPreset(preset) },
                                onImportApo = { raw ->
                                    val count = dspRepository.importEqualizerApo(raw)
                                    requireContext().showToast(R.string.fmt_dsp_apo_imported)
                                    count
                                },
                                onUpdateAutoEqPolicy = { transform -> dspRepository.updateAutoEqPolicy(transform) },
                                onSaveAutoEqRule = { slotKey, rule -> dspRepository.saveAutoEqRule(slotKey, rule) },
                                onResetAutoEqRule = { slotKey -> dspRepository.resetAutoEqRule(slotKey) },
                                onImportAutoEqRuleApo = { slotKey, raw, crossOverride ->
                                    val count = dspRepository.importApoToAutoEqRule(slotKey, raw, crossOverride)
                                    requireContext().showToast(R.string.fmt_dsp_apo_imported)
                                    count
                                },
                                onLaunchExternalEq = { launchSystemEqualizer() },
                                onResetClipCount = { audioOutputManager.resetTruePeakClipCount() },
                                onOpenSignalPath = {
                                    val fm = parentFragmentManager
                                    dismiss()
                                    if (fm.findFragmentByTag(SignalPathDialog.TAG) == null) {
                                        SignalPathDialog.newInstance().show(fm, SignalPathDialog.TAG)
                                    }
                                },
                            )
                        }
                    DspControlSheet(
                        config = config,
                        effectiveConfig = effectiveConfig,
                        autoEqPolicy = autoEqPolicy,
                        activeAutoEq = activeAutoEq,
                        profileLabel = profileLabel,
                        isBitPerfect = isBitPerfect,
                        signalPathFlow = playbackModel.signalPath,
                        romHint = romHint,
                        preventClipping = initiallyPreventClip.value,
                        targetLufs = targetLufsState.floatValue,
                        syncedProfiles = syncedProfiles,
                        callbacks = callbacks,
                    )
                }
            }
        }
    }

    private fun launchSystemEqualizer() {
        val intent =
            Intent(AudioEffect.ACTION_DISPLAY_AUDIO_EFFECT_CONTROL_PANEL)
                .putExtra(AudioEffect.EXTRA_AUDIO_SESSION, playbackModel.currentAudioSessionId)
                .putExtra(AudioEffect.EXTRA_CONTENT_TYPE, AudioEffect.CONTENT_TYPE_MUSIC)
        try {
            equalizerLauncher?.launch(intent)
        } catch (_: ActivityNotFoundException) {
            requireContext().showToast(R.string.err_no_app)
        }
    }

    companion object {
        const val TAG = "DspControlDialog"

        fun newInstance() = DspControlDialog()
    }
}

private class DspSheetCallbacks(
    val onTogglePreventClipping: (Boolean) -> Unit,
    val onSelectTargetLufs: (Float) -> Unit,
    val onPickFirFile: () -> Unit,
    val onClearFirFile: () -> Unit,
    val onApplySyncedProfile: (String) -> Unit,
    val onDisableBitPerfect: () -> Unit,
    val onUpdateConfig: ((DspChainConfig) -> DspChainConfig) -> Unit,
    val onApplyPreset: (DspPresetId) -> Unit,
    val onImportApo: (String) -> Int,
    val onUpdateAutoEqPolicy: ((AutoEqPolicy) -> AutoEqPolicy) -> Unit,
    val onSaveAutoEqRule: (String, AutoEqRuleOverride) -> Unit,
    val onResetAutoEqRule: (String) -> Unit,
    val onImportAutoEqRuleApo: (String, String, Boolean?) -> Int,
    val onLaunchExternalEq: () -> Unit,
    val onResetClipCount: () -> Unit,
    val onOpenSignalPath: () -> Unit,
)

@Composable
private fun DspControlSheet(
    config: DspChainConfig,
    effectiveConfig: DspChainConfig,
    autoEqPolicy: AutoEqPolicy,
    activeAutoEq: ResolvedAutoEq,
    profileLabel: String,
    isBitPerfect: Boolean,
    signalPathFlow: StateFlow<SignalPathState>,
    romHint: String?,
    preventClipping: Boolean,
    targetLufs: Float,
    syncedProfiles: List<SyncedDspProfileSummary>,
    callbacks: DspSheetCallbacks,
) {
    val controlsEnabled = !isBitPerfect
    val accentInk = LocalTonewiseAccentInk.current
    var showApoBox by remember { mutableStateOf(false) }
    var apoDraft by remember {
        mutableStateOf("Preamp: -4.5 dB\nFilter: ON LSC Fc 85 Hz Gain 4.5 dB Q 0.71")
    }
    var selectedTab by remember { mutableIntStateOf(0) }
    var isFaderDragging by remember { mutableStateOf(false) }
    val scrollState = rememberScrollState()

    Surface(modifier = Modifier.fillMaxWidth(), color = MaterialTheme.colorScheme.surface) {
        Box(modifier = Modifier.fillMaxWidth().navigationBarsPadding()) {
            Column(
                modifier =
                    Modifier.fillMaxWidth()
                        .verticalScroll(scrollState, enabled = !isFaderDragging)
                        .padding(horizontal = 20.dp, vertical = 14.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
            Box(
                modifier =
                    Modifier.align(Alignment.CenterHorizontally)
                        .width(36.dp)
                        .height(3.dp)
                        .background(MaterialTheme.colorScheme.outlineVariant)
            )
            Text(
                text = stringResource(R.string.lbl_dsp_title),
                style = MaterialTheme.typography.titleLarge,
                fontWeight = FontWeight.SemiBold,
            )
            val haptics = LocalHapticFeedback.current
            Text(
                text = stringResource(R.string.fmt_dsp_device_profile, profileLabel),
                style = MaterialTheme.typography.bodySmall,
                color = accentInk,
                fontFamily = FontFamily.Monospace,
            )

            DspTelemetryBanner(signalPathFlow = signalPathFlow, accentInk = accentInk)

            DspInlineSignalChainRibbon(
                signalPathFlow = signalPathFlow,
                onClick = callbacks.onOpenSignalPath,
            )

            if (isBitPerfect) {
                Row(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(MaterialTheme.colorScheme.errorContainer.copy(alpha = 0.45f)),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Box(
                        modifier =
                            Modifier.width(3.dp)
                                .height(72.dp)
                                .background(MaterialTheme.colorScheme.error)
                    )
                    Column(
                        modifier = Modifier.weight(1f).padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_usb_bypass_notice),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.error,
                        )
                        OutlinedButton(
                            onClick = callbacks.onDisableBitPerfect,
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Text(stringResource(R.string.lbl_dsp_disable_bit_perfect))
                        }
                    }
                }
            }

            if (romHint != null && config.enabled && !config.externalBridgeMode && controlsEnabled) {
                Row(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(MaterialTheme.colorScheme.surfaceContainerLow),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Box(
                        modifier =
                            Modifier.width(3.dp)
                                .height(44.dp)
                                .background(accentInk)
                    )
                    Text(
                        text = romHint,
                        modifier = Modifier.weight(1f).padding(12.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }

            // Mutual Exclusion Engine Mode: Internal 64-bit vs External AudioSession
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                FilterChip(
                    modifier = Modifier.weight(1f),
                    selected = !config.externalBridgeMode,
                    enabled = controlsEnabled,
                    onClick = { if (controlsEnabled) callbacks.onUpdateConfig { it.copy(externalBridgeMode = false) } },
                    label = {
                        Text(
                            text = stringResource(R.string.lbl_dsp_mode_internal),
                            style = MaterialTheme.typography.labelMedium,
                            maxLines = 1,
                            softWrap = false,
                            overflow = TextOverflow.Ellipsis,
                        )
                    },
                )
                FilterChip(
                    modifier = Modifier.weight(1f),
                    selected = config.externalBridgeMode,
                    enabled = controlsEnabled,
                    onClick = { if (controlsEnabled) callbacks.onUpdateConfig { it.copy(externalBridgeMode = true) } },
                    label = {
                        Text(
                            text = stringResource(R.string.lbl_dsp_mode_external),
                            style = MaterialTheme.typography.labelMedium,
                            maxLines = 1,
                            softWrap = false,
                            overflow = TextOverflow.Ellipsis,
                        )
                    },
                )
            }

            if (config.externalBridgeMode) {
                Text(
                    text = stringResource(R.string.lbl_dsp_external_desc),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Button(
                    onClick = { if (controlsEnabled) callbacks.onLaunchExternalEq() },
                    enabled = controlsEnabled,
                    shape = MaterialTheme.shapes.small,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(stringResource(R.string.lbl_dsp_open_external_eq))
                }
                return@Column
            }

            // Master Enable + Gain-Matched A/B Bypass
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = stringResource(R.string.lbl_dsp_master_enable),
                    style = MaterialTheme.typography.bodyMedium,
                    modifier = Modifier.weight(1f).padding(end = 8.dp),
                )
                Switch(
                    checked = config.enabled,
                    enabled = controlsEnabled,
                    onCheckedChange = { checked ->
                        if (controlsEnabled) {
                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            callbacks.onUpdateConfig { it.copy(enabled = checked) }
                        }
                    },
                )
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = stringResource(R.string.lbl_dsp_gain_matched_ab),
                    style = MaterialTheme.typography.bodyMedium,
                    modifier = Modifier.weight(1f).padding(end = 8.dp),
                )
                Switch(
                    checked = config.gainMatchedBypass,
                    enabled = controlsEnabled && config.enabled,
                    onCheckedChange = { checked ->
                        if (controlsEnabled) {
                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            callbacks.onUpdateConfig { it.copy(gainMatchedBypass = checked) }
                        }
                    },
                )
            }

            val tabLabels =
                listOf(
                    stringResource(R.string.lbl_dsp_tab_peq),
                    stringResource(R.string.lbl_dsp_tab_stage),
                    stringResource(R.string.lbl_dsp_tab_autoeq),
                )
            Row(
                modifier =
                    Modifier.fillMaxWidth()
                        .background(MaterialTheme.colorScheme.surfaceContainerLow)
                        .border(1.dp, MaterialTheme.colorScheme.outlineVariant),
            ) {
                tabLabels.forEachIndexed { idx, label ->
                    val isSelected = selectedTab == idx
                    Box(
                        modifier =
                            Modifier.weight(1f)
                                .defaultMinSize(minHeight = 48.dp)
                                .background(
                                    if (isSelected) MaterialTheme.colorScheme.primary
                                    else Color.Transparent
                                )
                                .clickable {
                                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    selectedTab = idx
                                }
                                .padding(horizontal = 8.dp, vertical = 10.dp),
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(
                            text = label,
                            style = MaterialTheme.typography.labelLarge,
                            color =
                                if (isSelected) MaterialTheme.colorScheme.onPrimary
                                else MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                        )
                    }
                }
            }

            when (selectedTab) {
                0 -> {
                    // Built-in Acoustic Presets
                    Row(
                        modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        val presets =
                            listOf(
                                DspPresetId.FLAT to stringResource(R.string.lbl_dsp_preset_flat),
                                DspPresetId.OPEN_EAR_BLUETOOTH to stringResource(R.string.lbl_dsp_preset_open_ear),
                                DspPresetId.FOCUS_NIGHT to stringResource(R.string.lbl_dsp_preset_focus),
                                DspPresetId.CLASSICAL_CROSSFEED to stringResource(R.string.lbl_dsp_preset_crossfeed),
                            )
                        for ((id, label) in presets) {
                            FilterChip(
                                selected = config.presetId == id,
                                enabled = controlsEnabled,
                                onClick = {
                                    if (controlsEnabled) {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        callbacks.onApplyPreset(id)
                                    }
                                },
                                label = { Text(label) },
                            )
                        }
                    }

                    if (syncedProfiles.isNotEmpty()) {
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(
                                text = stringResource(R.string.lbl_dsp_synced_profiles),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                for (p in syncedProfiles) {
                                    FilterChip(
                                        selected = false,
                                        enabled = controlsEnabled,
                                        onClick = {
                                            if (controlsEnabled) {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                callbacks.onApplySyncedProfile(p.fileName)
                                            }
                                        },
                                        label = {
                                            val suffix = if (p.hasFirImpulse) " · FIR" else ""
                                            Text(p.displayName + suffix)
                                        },
                                    )
                                }
                            }
                        }
                    }

                    // Stage 1: Preamp
                    Text(
                        text =
                            String.format(
                                Locale.US,
                                "%s: %+.1f dB",
                                stringResource(R.string.lbl_dsp_preamp),
                                config.preampDb,
                            ),
                        style = MaterialTheme.typography.labelLarge,
                        fontFamily = FontFamily.Monospace,
                    )
                    Slider(
                        value = config.preampDb.toFloat(),
                        enabled = controlsEnabled,
                        onValueChange = { v ->
                            if (controlsEnabled) {
                                callbacks.onUpdateConfig {
                                    it.copy(
                                        presetId = DspPresetId.CUSTOM,
                                        preampDb = ((v * 2f).roundToInt() / 2.0),
                                    )
                                }
                            }
                        },
                        valueRange = -15f..6f,
                    )

                    HorizontalDivider()

                    // Stage 2: 64-bit Biquad PEQ Console (Option B: Composite Curve + 10 Vertical Faders)
                    Column(
                        modifier = Modifier.fillMaxWidth(),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Column(modifier = Modifier.fillMaxWidth()) {
                            Text(
                                text = stringResource(R.string.lbl_dsp_peq_title),
                                style = MaterialTheme.typography.titleSmall,
                                color = accentInk,
                            )
                            Text(
                                text = stringResource(R.string.lbl_dsp_double_tap_reset),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            OutlinedButton(
                                onClick = {
                                    if (controlsEnabled) {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        callbacks.onApplyPreset(DspPresetId.FLAT)
                                    }
                                },
                                enabled = controlsEnabled,
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                                contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                            ) {
                                Text(stringResource(R.string.lbl_dsp_reset_eq), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis)
                            }
                            OutlinedButton(
                                onClick = { if (controlsEnabled) showApoBox = !showApoBox },
                                enabled = controlsEnabled,
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                                contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                            ) {
                                Text(stringResource(R.string.lbl_dsp_import_apo), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis)
                            }
                        }
                    }

                    FrequencyResponseCanvas(
                        layerAConfig = config,
                        effectiveConfig = effectiveConfig,
                        accentInk = accentInk,
                        active = controlsEnabled && config.enabled && !config.gainMatchedBypass,
                        bypassed = config.gainMatchedBypass,
                        modifier = Modifier.fillMaxWidth().height(184.dp),
                    )

                    if (showApoBox) {
                        OutlinedTextField(
                            value = apoDraft,
                            onValueChange = { if (controlsEnabled) apoDraft = it },
                            enabled = controlsEnabled,
                            label = { Text("EqualizerAPO .txt") },
                            minLines = 3,
                            maxLines = 6,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Button(
                            onClick = {
                                if (controlsEnabled) {
                                    callbacks.onImportApo(apoDraft)
                                    showApoBox = false
                                }
                            },
                            enabled = controlsEnabled,
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Text(stringResource(R.string.lbl_dsp_apply_apo))
                        }
                    }

                    // 10-band vertical console (44dp wide faders inside horizontalScroll, locked vertical parent scroll)
                    Row(
                        modifier =
                            Modifier.fillMaxWidth()
                                .height(192.dp)
                                .horizontalScroll(rememberScrollState())
                                .alpha(if (controlsEnabled) 1f else 0.42f),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        config.bands.take(10).forEachIndexed { idx, band ->
                            VerticalEqFader(
                                band = band,
                                enabled = controlsEnabled,
                                accentInk = accentInk,
                                onDragStateChange = { dragging -> isFaderDragging = dragging },
                                onGainChange = { snapped ->
                                    if (controlsEnabled) {
                                        callbacks.onUpdateConfig { cur ->
                                            val mutable = cur.bands.toMutableList()
                                            if (idx in mutable.indices) {
                                                mutable[idx] = mutable[idx].copy(gainDb = snapped, enabled = true)
                                            }
                                            cur.copy(
                                                presetId = DspPresetId.CUSTOM,
                                                enabled = true,
                                                bands = mutable,
                                            )
                                        }
                                    }
                                },
                                modifier = Modifier.width(48.dp).fillMaxHeight(),
                            )
                        }
                    }
                }

                1 -> {
                    val stageControlsEnabled = controlsEnabled && !config.externalBridgeMode
                    // Headroom Management (-6.0 .. 0.0 dB, works standalone even with PEQ off)
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                text =
                                    String.format(
                                        Locale.US,
                                        "%s: %.1f dB",
                                        stringResource(R.string.lbl_dsp_headroom),
                                        config.headroomDb,
                                    ),
                                style = MaterialTheme.typography.labelLarge,
                                fontFamily = FontFamily.Monospace,
                            )
                            DspIspClipBadge(
                                signalPathFlow = signalPathFlow,
                                onResetClipCount = callbacks.onResetClipCount,
                            )
                        }
                        Text(
                            text = stringResource(R.string.lbl_dsp_headroom_desc),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Slider(
                            value = config.headroomDb.toFloat(),
                            enabled = stageControlsEnabled,
                            onValueChange = { v ->
                                if (stageControlsEnabled) {
                                    val snapped = ((v * 2f).roundToInt() / 2.0).coerceIn(-6.0, 0.0)
                                    callbacks.onUpdateConfig { it.copy(headroomDb = snapped) }
                                }
                            },
                            valueRange = -6f..0f,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            for (presetHr in listOf(0.0, -1.5, -3.0)) {
                                FilterChip(
                                    selected = abs(config.headroomDb - presetHr) < 0.05,
                                    enabled = stageControlsEnabled,
                                    onClick = {
                                        if (stageControlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onUpdateConfig { it.copy(headroomDb = presetHr) }
                                        }
                                    },
                                    label = {
                                        Text(
                                            text = String.format(Locale.US, "%.1f dB", presetHr),
                                            fontFamily = FontFamily.Monospace,
                                        )
                                    },
                                )
                            }
                        }
                    }

                    // Peak-Aware ReplayGain Anti-Clipping
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = stringResource(R.string.lbl_dsp_rg_prevent_clip),
                                style = MaterialTheme.typography.bodyMedium,
                            )
                            Text(
                                text = stringResource(R.string.lbl_dsp_rg_prevent_clip_desc),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Switch(
                            checked = preventClipping,
                            enabled = controlsEnabled,
                            onCheckedChange = { checked ->
                                if (controlsEnabled) {
                                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    callbacks.onTogglePreventClipping(checked)
                                }
                            },
                        )
                    }

                    // ReplayGain Target Loudness (-18 / -16 / -14 LUFS)
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_target_lufs),
                            style = MaterialTheme.typography.bodyMedium,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            for ((lufs, label) in listOf(-18f to "-18 LUFS (Hi-Fi)", -16f to "-16 LUFS", -14f to "-14 LUFS (Stream)")) {
                                FilterChip(
                                    selected = abs(targetLufs - lufs) < 0.25f,
                                    enabled = controlsEnabled,
                                    onClick = {
                                        if (controlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onSelectTargetLufs(lufs)
                                        }
                                    },
                                    label = { Text(label, fontFamily = FontFamily.Monospace) },
                                )
                            }
                        }
                    }

                    // ISO 226 Dynamic Loudness Compensation
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Column(modifier = Modifier.weight(1f).padding(end = 8.dp)) {
                                Text(
                                    text = stringResource(R.string.lbl_dsp_iso226_title),
                                    style = MaterialTheme.typography.bodyMedium,
                                )
                                Text(
                                    text = stringResource(R.string.lbl_dsp_iso226_desc),
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            Switch(
                                checked = config.iso226Enabled,
                                enabled = stageControlsEnabled,
                                onCheckedChange = { checked ->
                                    if (stageControlsEnabled) {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        callbacks.onUpdateConfig { it.copy(iso226Enabled = checked) }
                                    }
                                },
                            )
                        }
                        if (config.iso226Enabled) {
                            Text(
                                text = String.format(Locale.US, "Ref SPL: %.0f dB", config.iso226RefSplDb),
                                style = MaterialTheme.typography.labelSmall,
                                fontFamily = FontFamily.Monospace,
                            )
                            Slider(
                                value = config.iso226RefSplDb.toFloat().coerceIn(70f, 90f),
                                enabled = stageControlsEnabled,
                                onValueChange = { v ->
                                    if (stageControlsEnabled) {
                                        callbacks.onUpdateConfig {
                                            it.copy(iso226RefSplDb = v.roundToInt().toDouble().coerceIn(70.0, 90.0))
                                        }
                                    }
                                },
                                valueRange = 70f..90f,
                            )
                        }
                    }

                    // FIR Convolution Loader (.wav)
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_fir_title),
                            style = MaterialTheme.typography.bodyMedium,
                        )
                        val firLabel =
                            config.firWavPath
                                ?.takeIf { it.isNotBlank() }
                                ?.let { java.io.File(it).name }
                                ?: stringResource(R.string.lbl_dsp_fir_empty)
                        Text(
                            text = firLabel,
                            style = MaterialTheme.typography.labelSmall,
                            fontFamily = FontFamily.Monospace,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            OutlinedButton(
                                onClick = { if (stageControlsEnabled) callbacks.onPickFirFile() },
                                enabled = stageControlsEnabled,
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_dsp_fir_load))
                            }
                            if (!config.firWavPath.isNullOrBlank()) {
                                OutlinedButton(
                                    onClick = { if (stageControlsEnabled) callbacks.onClearFirFile() },
                                    enabled = stageControlsEnabled,
                                    shape = MaterialTheme.shapes.small,
                                    modifier = Modifier.weight(1f),
                                ) {
                                    Text(stringResource(R.string.lbl_dsp_fir_clear))
                                }
                            }
                        }
                        if (!config.firWavPath.isNullOrBlank()) {
                            Text(
                                text =
                                    String.format(
                                        Locale.US,
                                        "%s: %.0f%%",
                                        stringResource(R.string.lbl_dsp_fir_mix),
                                        config.firDryWetMix.coerceIn(0.0, 1.0) * 100.0,
                                    ),
                                style = MaterialTheme.typography.labelSmall,
                                fontFamily = FontFamily.Monospace,
                            )
                            Slider(
                                value = config.firDryWetMix.toFloat().coerceIn(0f, 1f),
                                enabled = stageControlsEnabled,
                                onValueChange = { v ->
                                    if (stageControlsEnabled) {
                                        val snapped = ((v * 20f).roundToInt() / 20.0).coerceIn(0.0, 1.0)
                                        callbacks.onUpdateConfig { it.copy(firDryWetMix = snapped) }
                                    }
                                },
                                valueRange = 0f..1f,
                            )
                        }
                    }

                    // Stage 3: Bauer / BS2B / Linkwitz Crossfeed
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(stringResource(R.string.lbl_dsp_crossfeed), style = MaterialTheme.typography.bodyMedium)
                        Switch(
                            checked = config.crossfeedEnabled,
                            enabled = controlsEnabled,
                            onCheckedChange = { checked ->
                                if (controlsEnabled) {
                                    callbacks.onUpdateConfig {
                                        it.copy(
                                            presetId = DspPresetId.CUSTOM,
                                            enabled = it.enabled || checked,
                                            crossfeedEnabled = checked,
                                        )
                                    }
                                }
                            },
                        )
                    }
                    if (config.crossfeedEnabled) {
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            val models =
                                listOf(
                                    CrossfeedModel.BAUER to "Bauer",
                                    CrossfeedModel.BS2B_CMOY to "BS2B Cmoy",
                                    CrossfeedModel.BS2B_JMEIER to "BS2B Jmeier",
                                    CrossfeedModel.LINKWITZ to "Linkwitz",
                                )
                            for ((model, label) in models) {
                                FilterChip(
                                    selected = config.crossfeedModel == model,
                                    enabled = controlsEnabled,
                                    onClick = {
                                        if (controlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onUpdateConfig {
                                                it.copy(
                                                    presetId = DspPresetId.CUSTOM,
                                                    crossfeedModel = model,
                                                )
                                            }
                                        }
                                    },
                                    label = { Text(label) },
                                )
                            }
                        }
                        when (config.crossfeedModel) {
                            CrossfeedModel.BAUER -> {
                                Text(
                                    text =
                                        String.format(
                                            Locale.US,
                                            "fc = %.0f Hz · feed = %.1f dB",
                                            config.crossfeedCutoffHz,
                                            config.crossfeedFeedDb,
                                        ),
                                    style = MaterialTheme.typography.labelSmall,
                                    fontFamily = FontFamily.Monospace,
                                )
                                Slider(
                                    value = config.crossfeedCutoffHz.toFloat(),
                                    enabled = controlsEnabled,
                                    onValueChange = { v ->
                                        if (controlsEnabled) {
                                            callbacks.onUpdateConfig { it.copy(crossfeedCutoffHz = ((v / 25f).roundToInt() * 25.0)) }
                                        }
                                    },
                                    valueRange = 500f..900f,
                                )
                                Slider(
                                    value = config.crossfeedFeedDb.toFloat(),
                                    enabled = controlsEnabled,
                                    onValueChange = { v ->
                                        if (controlsEnabled) {
                                            callbacks.onUpdateConfig { it.copy(crossfeedFeedDb = ((v * 2f).roundToInt() / 2.0)) }
                                        }
                                    },
                                    valueRange = 1.5f..9.5f,
                                )
                            }
                            CrossfeedModel.BS2B_CMOY ->
                                Text(
                                    text = "BS2B Cmoy · fc = 700 Hz · feed = 4.5 dB · delay = 0.28 ms",
                                    style = MaterialTheme.typography.labelSmall,
                                    fontFamily = FontFamily.Monospace,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            CrossfeedModel.BS2B_JMEIER ->
                                Text(
                                    text = "BS2B Jan Meier · fc = 650 Hz · feed = 9.5 dB · delay = 0.25 ms",
                                    style = MaterialTheme.typography.labelSmall,
                                    fontFamily = FontFamily.Monospace,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            CrossfeedModel.LINKWITZ ->
                                Text(
                                    text = "Linkwitz 2-Pole · fc = 700 Hz · feed = 4.5 dB · 12 dB/oct",
                                    style = MaterialTheme.typography.labelSmall,
                                    fontFamily = FontFamily.Monospace,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                        }
                    }

                    // Stage 4.5: Classical Night DRC
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_night_drc),
                            style = MaterialTheme.typography.bodyMedium,
                        )
                        Text(
                            text = stringResource(R.string.lbl_dsp_night_drc_desc),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            val drcLevels =
                                listOf(
                                    0 to stringResource(R.string.lbl_dsp_night_drc_off),
                                    1 to stringResource(R.string.lbl_dsp_night_drc_gentle),
                                    2 to stringResource(R.string.lbl_dsp_night_drc_medium),
                                    3 to stringResource(R.string.lbl_dsp_night_drc_strong),
                                )
                            for ((lvl, label) in drcLevels) {
                                FilterChip(
                                    selected = config.nightDrcStrength == lvl,
                                    enabled = stageControlsEnabled,
                                    onClick = {
                                        if (stageControlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onUpdateConfig { it.copy(nightDrcStrength = lvl) }
                                        }
                                    },
                                    label = { Text(label) },
                                )
                            }
                        }
                    }

                    // Stage 4: Balance, Polarity & Mono Fold
                    Text(
                        text =
                            String.format(
                                Locale.US,
                                "%s: %+.1f dB",
                                stringResource(R.string.lbl_dsp_balance),
                                config.balanceDb,
                            ),
                        style = MaterialTheme.typography.labelLarge,
                        fontFamily = FontFamily.Monospace,
                    )
                    Slider(
                        value = config.balanceDb.toFloat(),
                        enabled = controlsEnabled,
                        onValueChange = { v ->
                            if (controlsEnabled) {
                                callbacks.onUpdateConfig {
                                    it.copy(
                                        enabled = it.enabled || abs(v) > 0.05f,
                                        balanceDb = (v * 10f).roundToInt() / 10.0,
                                    )
                                }
                            }
                        },
                        valueRange = -6f..6f,
                    )
                    Row(
                        modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        FilterChip(
                            selected = config.invertLeftPhase,
                            enabled = controlsEnabled,
                            onClick = {
                                if (controlsEnabled) {
                                    callbacks.onUpdateConfig { it.copy(enabled = true, invertLeftPhase = !it.invertLeftPhase) }
                                }
                            },
                            label = { Text("L 180°") },
                        )
                        FilterChip(
                            selected = config.invertRightPhase,
                            enabled = controlsEnabled,
                            onClick = {
                                if (controlsEnabled) {
                                    callbacks.onUpdateConfig { it.copy(enabled = true, invertRightPhase = !it.invertRightPhase) }
                                }
                            },
                            label = { Text("R 180°") },
                        )
                        FilterChip(
                            selected = config.monoFold,
                            enabled = controlsEnabled,
                            onClick = {
                                if (controlsEnabled) {
                                    callbacks.onUpdateConfig { it.copy(enabled = true, monoFold = !it.monoFold) }
                                }
                            },
                            label = { Text("Mono Fold") },
                        )
                    }

                    // Stage 5: 4x True Peak Lookahead Limiter & Psychoacoustic Noise Shaping
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(stringResource(R.string.lbl_dsp_limiter), style = MaterialTheme.typography.bodyMedium)
                        Switch(
                            checked = config.limiterEnabled,
                            enabled = controlsEnabled,
                            onCheckedChange = { checked ->
                                if (controlsEnabled) {
                                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    callbacks.onUpdateConfig { it.copy(limiterEnabled = checked) }
                                }
                            },
                        )
                    }
                    if (config.limiterEnabled) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_limiter_ceiling),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            for (ceilingDb in listOf(-0.1, -0.2, -0.5, -1.0)) {
                                val selected = abs(config.limiterCeilingDb - ceilingDb) < 0.03
                                FilterChip(
                                    selected = selected,
                                    enabled = controlsEnabled,
                                    onClick = {
                                        if (controlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onUpdateConfig { it.copy(limiterCeilingDb = ceilingDb) }
                                        }
                                    },
                                    label = {
                                        Text(
                                            text = String.format(Locale.US, "%.1f dBTP", ceilingDb),
                                            fontFamily = FontFamily.Monospace,
                                        )
                                    },
                                )
                            }
                        }
                    }

                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(
                            text = stringResource(R.string.lbl_dsp_noise_shaping),
                            style = MaterialTheme.typography.bodyMedium,
                        )
                        Text(
                            text = stringResource(R.string.lbl_dsp_noise_shaping_desc),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        val activeNoiseMode = config.resolvedNoiseShapingMode()
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            val noiseModes =
                                listOf(
                                    NoiseShapingMode.OFF to stringResource(R.string.lbl_dsp_ns_off),
                                    NoiseShapingMode.LIPSHITZ_2 to stringResource(R.string.lbl_dsp_ns_lipshitz),
                                    NoiseShapingMode.ATH_5TH to stringResource(R.string.lbl_dsp_ns_ath5),
                                )
                            for ((mode, label) in noiseModes) {
                                FilterChip(
                                    selected = activeNoiseMode == mode,
                                    enabled = controlsEnabled,
                                    onClick = {
                                        if (controlsEnabled) {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            callbacks.onUpdateConfig {
                                                it.copy(
                                                    noiseShapingMode = mode,
                                                    noiseShapingEnabled = mode != NoiseShapingMode.OFF,
                                                )
                                            }
                                        }
                                    },
                                    label = { Text(label) },
                                )
                            }
                        }
                    }
                }

                else -> {
                    DspAutoEqTabSection(
                        configEnabled = config.enabled,
                        autoEqPolicy = autoEqPolicy,
                        activeAutoEq = activeAutoEq,
                        isBitPerfect = isBitPerfect,
                        controlsEnabled = controlsEnabled,
                        accentInk = accentInk,
                        callbacks = callbacks,
                    )
                }
            }

            Spacer(modifier = Modifier.height(6.dp))
            }
        }
    }
}

@Composable
private fun DspAutoEqTabSection(
    configEnabled: Boolean,
    autoEqPolicy: AutoEqPolicy,
    activeAutoEq: ResolvedAutoEq,
    isBitPerfect: Boolean,
    controlsEnabled: Boolean,
    accentInk: Color,
    callbacks: DspSheetCallbacks,
) {
    var showRuleEditor by remember { mutableStateOf(false) }
    var selectedGenre by remember { mutableStateOf(AutoEqGenreFamily.CLASSICAL) }
    var selectedVocal by remember { mutableStateOf(AutoEqVocalClass.INSTRUMENTAL) }
    var showRuleApoBox by remember { mutableStateOf(false) }
    var ruleApoDraft by remember {
        mutableStateOf("Preamp: 0.0 dB\nFilter: ON PK Fc 2000 Hz Gain 1.5 dB Q 1.41")
    }
    Column(
        modifier =
            Modifier.fillMaxWidth()
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .padding(12.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = stringResource(R.string.lbl_auto_eq_title),
                    style = MaterialTheme.typography.titleSmall,
                    color = accentInk,
                )
                val activeBadgeText =
                    when {
                        isBitPerfect -> stringResource(R.string.lbl_dsp_usb_bypass_notice)
                        !autoEqPolicy.enabled -> stringResource(R.string.lbl_dsp_auto_eq_disabled)
                        !configEnabled -> stringResource(R.string.lbl_dsp_auto_eq_bypassed)
                        !activeAutoEq.applied -> stringResource(R.string.lbl_dsp_auto_eq_ready)
                        !activeAutoEq.hasNonZeroEq && activeAutoEq.enableCrossfeed ->
                            "${activeAutoEq.displayLabel} · Flat 0 dB + Crossfeed"
                        !activeAutoEq.hasNonZeroEq -> "${activeAutoEq.displayLabel} · Flat 0 dB"
                        activeAutoEq.enableCrossfeed ->
                            stringResource(R.string.fmt_dsp_auto_eq_eq_crossfeed, activeAutoEq.displayLabel)
                        else ->
                            stringResource(R.string.fmt_dsp_auto_eq_eq, activeAutoEq.displayLabel)
                    }
                Text(
                    text = activeBadgeText,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            Switch(
                checked = autoEqPolicy.enabled,
                enabled = controlsEnabled,
                onCheckedChange = { checked ->
                    if (controlsEnabled) {
                        callbacks.onUpdateAutoEqPolicy { it.copy(enabled = checked) }
                    }
                },
            )
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = stringResource(R.string.lbl_auto_eq_classical_crossfeed),
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.bodySmall,
            )
            Switch(
                checked = autoEqPolicy.classicalAutoCrossfeed,
                enabled = controlsEnabled,
                onCheckedChange = { checked ->
                    if (controlsEnabled) {
                        callbacks.onUpdateAutoEqPolicy { it.copy(classicalAutoCrossfeed = checked) }
                    }
                },
            )
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = stringResource(R.string.lbl_auto_eq_lock_work),
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.bodySmall,
            )
            Switch(
                checked = autoEqPolicy.lockWithinClassicalWork,
                enabled = controlsEnabled,
                onCheckedChange = { checked ->
                    if (controlsEnabled) {
                        callbacks.onUpdateAutoEqPolicy { it.copy(lockWithinClassicalWork = checked) }
                    }
                },
            )
        }

        OutlinedButton(
            onClick = { if (controlsEnabled) showRuleEditor = !showRuleEditor },
            enabled = controlsEnabled,
            shape = MaterialTheme.shapes.small,
            modifier = Modifier.fillMaxWidth(),
        ) {
            Text(stringResource(R.string.lbl_auto_eq_customize_rules))
        }

        if (showRuleEditor) {
            Row(
                modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                for (g in AutoEqGenreFamily.entries) {
                    FilterChip(
                        selected = selectedGenre == g,
                        enabled = controlsEnabled,
                        onClick = { if (controlsEnabled) selectedGenre = g },
                        label = { Text(g.displayName) },
                    )
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                for (v in AutoEqVocalClass.entries) {
                    FilterChip(
                        selected = selectedVocal == v,
                        enabled = controlsEnabled,
                        onClick = { if (controlsEnabled) selectedVocal = v },
                        label = { Text(v.displayName) },
                    )
                }
            }

            val slotKey = "${selectedGenre.slotKey}:${selectedVocal.slotKey}"
            val catalogEntry =
                remember(slotKey) {
                    AutoEqResolverBridge.defaultCatalog().firstOrNull { it.slotKey == slotKey }
                }
            val customRule = autoEqPolicy.customRules[slotKey]
            val fullSlotBands =
                remember(slotKey, customRule, catalogEntry) {
                    (customRule?.bands ?: catalogEntry?.defaultBands ?: DspChainConfig.defaultTenBands())
                }
            val slotBands = remember(fullSlotBands) { fullSlotBands.take(10) }
            val crossOverride = customRule?.crossfeedOverride

            Text(
                text =
                    if (customRule != null) {
                        stringResource(R.string.fmt_dsp_auto_eq_slot_custom, slotKey)
                    } else {
                        stringResource(R.string.fmt_dsp_auto_eq_slot_default, slotKey)
                    },
                style = MaterialTheme.typography.labelMedium,
                color = accentInk,
            )

            Row(
                modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                FilterChip(
                    selected = crossOverride == null,
                    enabled = controlsEnabled,
                    onClick = {
                        if (controlsEnabled) {
                            callbacks.onSaveAutoEqRule(
                                slotKey,
                                AutoEqRuleOverride(
                                    preampDb = customRule?.preampDb ?: 0.0,
                                    bands = fullSlotBands,
                                    crossfeedOverride = null,
                                ),
                            )
                        }
                    },
                    label = { Text(stringResource(R.string.lbl_dsp_crossfeed_auto)) },
                )
                FilterChip(
                    selected = crossOverride == true,
                    enabled = controlsEnabled,
                    onClick = {
                        if (controlsEnabled) {
                            callbacks.onSaveAutoEqRule(
                                slotKey,
                                AutoEqRuleOverride(
                                    preampDb = customRule?.preampDb ?: 0.0,
                                    bands = fullSlotBands,
                                    crossfeedOverride = true,
                                ),
                            )
                        }
                    },
                    label = { Text(stringResource(R.string.lbl_dsp_crossfeed_force_on)) },
                )
                FilterChip(
                    selected = crossOverride == false,
                    enabled = controlsEnabled,
                    onClick = {
                        if (controlsEnabled) {
                            callbacks.onSaveAutoEqRule(
                                slotKey,
                                AutoEqRuleOverride(
                                    preampDb = customRule?.preampDb ?: 0.0,
                                    bands = fullSlotBands,
                                    crossfeedOverride = false,
                                ),
                            )
                        }
                    },
                    label = { Text(stringResource(R.string.lbl_dsp_crossfeed_force_off)) },
                )
            }

            slotBands.forEachIndexed { idx, band ->
                val freqLabel = formatEqBandFreq(band.freqHz)
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Text(
                        text = freqLabel,
                        modifier = Modifier.weight(0.28f),
                        style = MaterialTheme.typography.labelSmall,
                        fontFamily = FontFamily.Monospace,
                    )
                    Slider(
                        value = band.gainDb.toFloat(),
                        enabled = controlsEnabled,
                        onValueChange = { v ->
                            if (controlsEnabled) {
                                val snapped = (v * 2f).roundToInt() / 2.0
                                val mutable = fullSlotBands.toMutableList()
                                if (idx in mutable.indices) {
                                    mutable[idx] = mutable[idx].copy(gainDb = snapped, enabled = true)
                                }
                                callbacks.onSaveAutoEqRule(
                                    slotKey,
                                    AutoEqRuleOverride(
                                        preampDb = customRule?.preampDb ?: 0.0,
                                        bands = mutable,
                                        crossfeedOverride = crossOverride,
                                    ),
                                )
                            }
                        },
                        valueRange = -12f..12f,
                        modifier = Modifier.weight(0.54f),
                    )
                    Text(
                        text = String.format(Locale.US, "%+.1f", band.gainDb),
                        modifier = Modifier.weight(0.18f),
                        style = MaterialTheme.typography.labelSmall,
                        fontFamily = FontFamily.Monospace,
                    )
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                OutlinedButton(
                    onClick = { if (controlsEnabled) showRuleApoBox = !showRuleApoBox },
                    enabled = controlsEnabled,
                    shape = MaterialTheme.shapes.small,
                    modifier = Modifier.weight(1f),
                ) {
                    Text(stringResource(R.string.lbl_dsp_import_apo))
                }
                OutlinedButton(
                    onClick = { if (controlsEnabled) callbacks.onResetAutoEqRule(slotKey) },
                    enabled = controlsEnabled,
                    shape = MaterialTheme.shapes.small,
                    modifier = Modifier.weight(1f),
                ) {
                    Text(stringResource(R.string.lbl_auto_eq_reset_slot))
                }
            }

            if (showRuleApoBox) {
                OutlinedTextField(
                    value = ruleApoDraft,
                    onValueChange = { if (controlsEnabled) ruleApoDraft = it },
                    enabled = controlsEnabled,
                    label = { Text("EqualizerAPO .txt ($slotKey)") },
                    minLines = 3,
                    maxLines = 6,
                    modifier = Modifier.fillMaxWidth(),
                )
                Button(
                    onClick = {
                        if (controlsEnabled) {
                            callbacks.onImportAutoEqRuleApo(slotKey, ruleApoDraft, crossOverride)
                            showRuleApoBox = false
                        }
                    },
                    enabled = controlsEnabled,
                    shape = MaterialTheme.shapes.small,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(stringResource(R.string.lbl_dsp_apply_apo))
                }
            }
        }
    }
}

private fun formatEqBandFreq(freqHz: Double): String =
    when {
        freqHz >= 1000.0 && freqHz % 1000.0 == 0.0 -> "${(freqHz / 1000.0).toInt()}k"
        freqHz >= 1000.0 -> String.format(Locale.US, "%.1fk", freqHz / 1000.0)
        else -> String.format(Locale.US, "%.0f", freqHz)
    }

@Composable
private fun VerticalEqFader(
    band: BiquadBand,
    enabled: Boolean,
    accentInk: Color,
    onDragStateChange: (Boolean) -> Unit,
    onGainChange: (Double) -> Unit,
    modifier: Modifier = Modifier,
) {
    var trackHeightPx by remember { mutableIntStateOf(1) }
    val latestGainDb by rememberUpdatedState(band.gainDb)
    val latestOnGainChange by rememberUpdatedState(onGainChange)
    val latestOnDragStateChange by rememberUpdatedState(onDragStateChange)
    var isDragging by remember { mutableStateOf(false) }
    var currentGain by remember { mutableFloatStateOf(band.gainDb.toFloat()) }
    var lastSnappedGain by remember { mutableFloatStateOf(band.gainDb.toFloat()) }
    LaunchedEffect(band.gainDb, isDragging) {
        if (!isDragging) {
            currentGain = band.gainDb.toFloat()
            lastSnappedGain = band.gainDb.toFloat()
        }
    }
    val hostView = LocalView.current
    val haptic = LocalHapticFeedback.current
    val freqShort = remember(band.freqHz) { formatEqBandFreq(band.freqHz) }
    val gainLabel =
        if (abs(band.gainDb - band.gainDb.roundToInt()) < 0.05) {
            String.format(Locale.US, "%+.0f", band.gainDb)
        } else {
            String.format(Locale.US, "%+.1f", band.gainDb)
        }
    val trackBg = MaterialTheme.colorScheme.surfaceContainerHigh
    val borderColor = MaterialTheme.colorScheme.outlineVariant
    val thumbColor = if (enabled && abs(band.gainDb) > 0.05) accentInk else MaterialTheme.colorScheme.onSurfaceVariant

    Column(
        modifier = modifier,
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        Text(
            text = gainLabel,
            style = TextStyle(fontSize = 11.sp, fontFeatureSettings = "tnum"),
            fontFamily = FontFamily.Monospace,
            color = thumbColor,
            maxLines = 1,
        )

        Box(
            modifier =
                Modifier.weight(1f)
                    .fillMaxWidth()
                    .background(trackBg)
                    .border(1.dp, borderColor)
                    .onSizeChanged { trackHeightPx = it.height.coerceAtLeast(1) }
                    .semantics {
                        contentDescription = "$freqShort Hz"
                        stateDescription = String.format(Locale.US, "%+.1f dB", latestGainDb)
                        progressBarRangeInfo =
                            ProgressBarRangeInfo(
                                current = latestGainDb.toFloat().coerceIn(-12f, 12f),
                                range = -12f..12f,
                            )
                        if (enabled) {
                            setProgress { targetValue ->
                                val snapped = ((targetValue * 2f).roundToInt() / 2.0).coerceIn(-12.0, 12.0)
                                latestOnGainChange(snapped)
                                true
                            }
                        }
                    }
                    .pointerInput(enabled, band.freqHz) {
                        if (!enabled) return@pointerInput
                        detectTapGestures(
                            onDoubleTap = {
                                currentGain = 0f
                                lastSnappedGain = 0f
                                haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                latestOnGainChange(0.0)
                            },
                        )
                    }
                    .pointerInput(enabled, band.freqHz) {
                        if (!enabled) return@pointerInput
                        detectVerticalDragGestures(
                            onDragStart = {
                                isDragging = true
                                hostView.parent?.requestDisallowInterceptTouchEvent(true)
                                currentGain = latestGainDb.toFloat()
                                lastSnappedGain = latestGainDb.toFloat()
                                latestOnDragStateChange(true)
                            },
                            onDragEnd = {
                                isDragging = false
                                hostView.parent?.requestDisallowInterceptTouchEvent(false)
                                latestOnDragStateChange(false)
                            },
                            onDragCancel = {
                                isDragging = false
                                hostView.parent?.requestDisallowInterceptTouchEvent(false)
                                latestOnDragStateChange(false)
                            },
                            onVerticalDrag = { change, dragAmount ->
                                change.consume()
                                val deltaDb = (-dragAmount / trackHeightPx.toFloat()) * 24f
                                currentGain = (currentGain + deltaDb).coerceIn(-12f, 12f)
                                val snapped = ((currentGain * 2f).roundToInt() / 2.0).coerceIn(-12.0, 12.0)
                                if (abs(lastSnappedGain - snapped.toFloat()) > 1e-4f) {
                                    if (lastSnappedGain != 0f && snapped == 0.0) {
                                        haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    }
                                    lastSnappedGain = snapped.toFloat()
                                    latestOnGainChange(snapped)
                                }
                            },
                        )
                    },
        ) {
            Canvas(modifier = Modifier.fillMaxSize()) {
                val centerY = size.height / 2f
                drawLine(
                    color = borderColor,
                    start = Offset(0f, centerY),
                    end = Offset(size.width, centerY),
                    strokeWidth = 1.dp.toPx(),
                )
                val fraction = (band.gainDb.toFloat().coerceIn(-12f, 12f) / 12f)
                val valueY = centerY - (fraction * (size.height * 0.44f))
                val barTop = minOf(centerY, valueY)
                val barHeight = abs(valueY - centerY).coerceAtLeast(1.dp.toPx())
                drawRect(
                    color = accentInk.copy(alpha = if (enabled) 0.34f else 0.14f),
                    topLeft = Offset(2.dp.toPx(), barTop),
                    size = androidx.compose.ui.geometry.Size(size.width - 4.dp.toPx(), barHeight),
                )
                drawLine(
                    color = thumbColor,
                    start = Offset(2.dp.toPx(), valueY),
                    end = Offset(size.width - 2.dp.toPx(), valueY),
                    strokeWidth = 2.5.dp.toPx(),
                )
            }
        }

        Text(
            text = freqShort,
            style = TextStyle(fontSize = 10.sp, fontFeatureSettings = "tnum"),
            fontFamily = FontFamily.Monospace,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
        )
    }
}

@Composable
private fun DspInlineSignalChainRibbon(
    signalPathFlow: StateFlow<SignalPathState>,
    onClick: () -> Unit,
) {
    val state by signalPathFlow.collectAsStateWithLifecycle(initialValue = signalPathFlow.value)
    val surfaceColor = MaterialTheme.colorScheme.surface
    val isDark =
        (0.2126f * surfaceColor.red + 0.7152f * surfaceColor.green + 0.0722f * surfaceColor.blue) < 0.5f
    val routeStr =
        when (state.outputRouteType) {
            OutputRouteType.AIRPLAY -> "AirPlay 2"
            OutputRouteType.USB_DAC -> "USB DAC"
            OutputRouteType.BLUETOOTH -> "Bluetooth"
            OutputRouteType.WIRED -> "Wired"
            OutputRouteType.SPEAKER -> "Speaker"
            OutputRouteType.UNKNOWN -> "Output"
        }
    val nodes =
        remember(state, routeStr) {
            MobileUiExperienceLogic.buildSignalPathNodes(
                sourceCodec = state.sourceCodec,
                sourceSampleRateHz = state.sourceSampleRateHz,
                sourceBitrateKbps = state.sourceBitrateKbps,
                decoderName = state.decoderName,
                pcmLabel = if (state.floatPipelineEnabled) "32f" else "PCM",
                dspBypassed = state.dspBypassed,
                dspSummaryLabel = state.dspSummaryLabel,
                replayGainDb = state.replayGainDb,
                uac2DirectActive = state.uac2DirectActive,
                mixerBehaviorLabel = state.mixerBehaviorLabel,
                outputDeviceName = state.outputDeviceName,
                outputRouteLabel = routeStr,
                outputSampleRateHz = state.outputSampleRateHz,
                trackChannelCount = state.trackChannelCount,
                activeProfileName = state.activeProfileName,
                isBitPerfect = state.qualityTier == SignalQualityTier.BIT_PERFECT,
                isFloatPipeline = state.floatPipelineEnabled,
                internalResamplerActive = state.internalResamplerActive,
                airPlayActive = state.airPlayActive,
            )
        }
    Column(
        modifier =
            Modifier.fillMaxWidth()
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .clickable(onClick = onClick)
                .padding(horizontal = 10.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        Text(
            text = stringResource(R.string.lbl_dsp_signal_ribbon_title),
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Row(
            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
            horizontalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            for (node in nodes) {
                val dotColor =
                    when (node.tier) {
                        SignalPathPurityTier.BIT_PERFECT -> TonewiseSignalPurityColors.bitPerfect(isDark)
                        SignalPathPurityTier.LOSSLESS -> TonewiseSignalPurityColors.lossless(isDark)
                        SignalPathPurityTier.DSP_ENHANCED -> TonewiseSignalPurityColors.dspEnhanced(isDark)
                        SignalPathPurityTier.OS_MIXER -> TonewiseSignalPurityColors.osMixer(isDark)
                    }
                Column(
                    modifier =
                        Modifier.width(114.dp)
                            .background(MaterialTheme.colorScheme.surfaceContainer)
                            .padding(horizontal = 8.dp, vertical = 6.dp),
                    verticalArrangement = Arrangement.spacedBy(2.dp),
                ) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(4.dp),
                    ) {
                        Box(modifier = Modifier.size(5.dp).background(dotColor))
                        Text(
                            text = "0${node.stepNumber} ${node.stageTitle.substringBefore(' ')}",
                            style = TextStyle(fontSize = 9.sp, fontWeight = FontWeight.SemiBold),
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    Text(
                        text = node.headline,
                        style = TextStyle(fontSize = 11.sp, fontWeight = FontWeight.Medium, fontFeatureSettings = "tnum"),
                        color = MaterialTheme.colorScheme.onSurface,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
            }
        }
    }
}

@Composable
private fun FrequencyResponseCanvas(
    layerAConfig: DspChainConfig,
    effectiveConfig: DspChainConfig,
    accentInk: Color,
    active: Boolean,
    bypassed: Boolean = false,
    modifier: Modifier = Modifier,
) {
    val surfaceColor = MaterialTheme.colorScheme.surfaceContainerLow
    val gridColor = MaterialTheme.colorScheme.outlineVariant
    val layerAColor = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = if (bypassed) 0.35f else 0.72f)
    val curveColor =
        when {
            bypassed -> MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.42f)
            active -> accentInk
            else -> MaterialTheme.colorScheme.onSurfaceVariant
        }

    val layerAEffectivePreamp =
        remember(layerAConfig) {
            TonewiseDspEngine.computeEffectivePreampDb(layerAConfig, 0.0) +
                layerAConfig.headroomDb.coerceIn(-6.0, 0.0)
        }
    val combinedEffectivePreamp =
        remember(effectiveConfig) {
            TonewiseDspEngine.computeEffectivePreampDb(effectiveConfig, 0.0) +
                effectiveConfig.headroomDb.coerceIn(-6.0, 0.0)
        }
    val layerAPoints =
        remember(layerAEffectivePreamp, layerAConfig.bands) {
            evaluateCompositeResponseDb(layerAEffectivePreamp, layerAConfig.bands)
        }
    val combinedPoints =
        remember(combinedEffectivePreamp, effectiveConfig.bands) {
            evaluateCompositeResponseDb(combinedEffectivePreamp, effectiveConfig.bands)
        }

    Column(
        modifier =
            modifier
                .background(surfaceColor)
                .border(1.dp, gridColor)
                .padding(8.dp),
        verticalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = stringResource(R.string.lbl_dsp_eq_curve_title),
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                softWrap = false,
                overflow = TextOverflow.Ellipsis,
            )
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    text = stringResource(R.string.lbl_dsp_eq_layer_a),
                    style = MaterialTheme.typography.labelSmall,
                    color = layerAColor,
                    maxLines = 1,
                    softWrap = false,
                )
                Text(
                    text = stringResource(R.string.lbl_dsp_eq_layer_ab),
                    style = MaterialTheme.typography.labelSmall,
                    color = curveColor,
                    maxLines = 1,
                    softWrap = false,
                )
            }
        }

        val dbGridLines = remember { floatArrayOf(12f, 6f, 0f, -6f, -12f) }
        val octaveHz = remember { doubleArrayOf(31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0) }
        val layerAPath = remember { Path() }
        val combinedPath = remember { Path() }
        val fillPath = remember { Path() }
        val dashEffect = remember { PathEffect.dashPathEffect(floatArrayOf(6f, 6f), 0f) }
        val fillBrush = remember(curveColor) {
            Brush.verticalGradient(
                colors = listOf(curveColor.copy(alpha = 0.24f), curveColor.copy(alpha = 0.03f)),
            )
        }
        val logMin = remember { ln(20.0) }
        val logSpan = remember { ln(20000.0) - ln(20.0) }
        val freqLabels = remember { listOf("31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k") }
        val dbLabels = remember { listOf("+12", "+6", "0", "-6", "-12") }
        val enabledBands =
            remember(effectiveConfig.bands) {
                effectiveConfig.bands.filter { it.enabled && it.freqHz in 20.0..20000.0 }
            }

        Box(modifier = Modifier.fillMaxWidth().weight(1f)) {
            Row(modifier = Modifier.fillMaxSize(), horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                Column(
                    modifier = Modifier.fillMaxHeight().width(24.dp),
                    verticalArrangement = Arrangement.SpaceBetween,
                    horizontalAlignment = Alignment.End,
                ) {
                    for (lbl in dbLabels) {
                        Text(
                            text = lbl,
                            style = TextStyle(fontSize = 8.5.sp, fontFeatureSettings = "tnum"),
                            fontFamily = FontFamily.Monospace,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                        )
                    }
                }
                Canvas(modifier = Modifier.weight(1f).fillMaxHeight()) {
                    val w = size.width
                    val h = size.height
                    if (w <= 0f || h <= 0f) return@Canvas

                    val maxDb = 15f
                    fun dbToY(db: Float): Float =
                        ((maxDb - db.coerceIn(-maxDb, maxDb)) / (2f * maxDb)) * h

                    val gridStrokeZero = 1.2.dp.toPx()
                    val gridStrokeMinor = 0.7.dp.toPx()
                    val gridStrokeOctave = 0.6.dp.toPx()
                    for (dbGrid in dbGridLines) {
                        val y = dbToY(dbGrid)
                        drawLine(
                            color = if (dbGrid == 0f) gridColor else gridColor.copy(alpha = 0.45f),
                            start = Offset(0f, y),
                            end = Offset(w, y),
                            strokeWidth = if (dbGrid == 0f) gridStrokeZero else gridStrokeMinor,
                        )
                    }

                    for (hz in octaveHz) {
                        val x = (((ln(hz) - logMin) / logSpan) * w).toFloat()
                        drawLine(
                            color = gridColor.copy(alpha = 0.35f),
                            start = Offset(x, 0f),
                            end = Offset(x, h),
                            strokeWidth = gridStrokeOctave,
                        )
                    }

                    fun fillCurvePath(target: Path, points: FloatArray) {
                        target.reset()
                        val last = (points.size - 1).coerceAtLeast(1)
                        for (i in points.indices) {
                            val x = (i.toFloat() / last) * w
                            val y = dbToY(points[i])
                            if (i == 0) target.moveTo(x, y) else target.lineTo(x, y)
                        }
                    }

                    // Layer A dashed baseline
                    fillCurvePath(layerAPath, layerAPoints)
                    drawPath(
                        path = layerAPath,
                        color = layerAColor,
                        style = Stroke(width = 1.3.dp.toPx(), pathEffect = dashEffect),
                    )

                    // Combined Layer A + B solid response + fill toward 0 dB
                    fillCurvePath(combinedPath, combinedPoints)
                    fillPath.reset()
                    fillPath.addPath(combinedPath)
                    fillPath.lineTo(w, dbToY(0f))
                    fillPath.lineTo(0f, dbToY(0f))
                    fillPath.close()
                    drawPath(path = fillPath, brush = fillBrush)
                    drawPath(
                        path = combinedPath,
                        color = curveColor,
                        style = Stroke(width = 2.2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round),
                    )

                    // Active band control node markers
                    val dotRadius = 3.dp.toPx()
                    val lastIdx = (combinedPoints.size - 1).coerceAtLeast(1)
                    for (band in enabledBands) {
                        val normX = ((ln(band.freqHz) - logMin) / logSpan).toFloat().coerceIn(0f, 1f)
                        val sampleIdx = (normX * lastIdx).roundToInt().coerceIn(0, lastIdx)
                        val cx = normX * w
                        val cy = dbToY(combinedPoints[sampleIdx])
                        drawCircle(color = surfaceColor, radius = dotRadius + 1.2.dp.toPx(), center = Offset(cx, cy))
                        drawCircle(color = curveColor, radius = dotRadius, center = Offset(cx, cy))
                    }
                }
            }
            if (bypassed) {
                Box(
                    modifier =
                        Modifier.align(Alignment.TopEnd)
                            .background(MaterialTheme.colorScheme.onSurface.copy(alpha = 0.88f))
                            .padding(horizontal = 8.dp, vertical = 3.dp),
                ) {
                    Text(
                        text = stringResource(R.string.lbl_dsp_bypass_overlay),
                        style = TextStyle(fontSize = 10.sp, fontWeight = FontWeight.SemiBold, letterSpacing = 0.4.sp),
                        fontFamily = FontFamily.Monospace,
                        color = MaterialTheme.colorScheme.surface,
                    )
                }
            }
        }
        Row(
            modifier = Modifier.fillMaxWidth().padding(start = 28.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            for (lbl in freqLabels) {
                Text(
                    text = lbl,
                    style = TextStyle(fontSize = 8.5.sp, fontFeatureSettings = "tnum"),
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                )
            }
        }
    }
}

private fun evaluateCompositeResponseDb(
    preampDb: Double,
    bands: List<BiquadBand>,
    bins: Int = 96,
    sampleRateHz: Double = 48000.0,
): FloatArray {
    val activeCoeffs =
        bands.mapNotNull { b ->
            if (!b.enabled) return@mapNotNull null
            if (b.type != BiquadType.LOW_PASS &&
                b.type != BiquadType.HIGH_PASS &&
                b.type != BiquadType.NOTCH &&
                abs(b.gainDb) <= 1e-4
            ) {
                return@mapNotNull null
            }
            computeRbjNormalizedCoeffs(b, sampleRateHz)
        }

    val out = FloatArray(bins)
    val logMin = ln(20.0)
    val logSpan = ln(20000.0) - logMin
    for (i in 0 until bins) {
        val freq = kotlin.math.exp(logMin + (i.toDouble() / (bins - 1).coerceAtLeast(1)) * logSpan)
        val w = 2.0 * PI * freq.coerceIn(10.0, sampleRateHz * 0.49) / sampleRateHz
        val cos1 = cos(w)
        val sin1 = sin(w)
        val cos2 = cos(2.0 * w)
        val sin2 = sin(2.0 * w)
        var totalDb = preampDb
        for (c in activeCoeffs) {
            val nr = c.b0 + c.b1 * cos1 + c.b2 * cos2
            val ni = -(c.b1 * sin1 + c.b2 * sin2)
            val dr = 1.0 + c.a1 * cos1 + c.a2 * cos2
            val di = -(c.a1 * sin1 + c.a2 * sin2)
            val magSq = ((nr * nr + ni * ni) / (dr * dr + di * di).coerceAtLeast(1e-24)).coerceAtLeast(1e-12)
            totalDb += 10.0 * log10(magSq)
        }
        out[i] = totalDb.toFloat()
    }
    return out
}

private data class NormalizedBiquad(val b0: Double, val b1: Double, val b2: Double, val a1: Double, val a2: Double)

private fun computeRbjNormalizedCoeffs(band: BiquadBand, sampleRateHz: Double): NormalizedBiquad {
    val fc = band.freqHz.coerceIn(10.0, sampleRateHz * 0.49)
    val w0 = 2.0 * PI * fc / sampleRateHz
    val cosW0 = cos(w0)
    val sinW0 = sin(w0)
    val q = band.q.coerceIn(0.05, 30.0)
    val alpha = sinW0 / (2.0 * q)
    val a = 10.0.pow(band.gainDb.coerceIn(-24.0, 24.0) / 40.0)
    val rb0: Double
    val rb1: Double
    val rb2: Double
    val ra0: Double
    val ra1: Double
    val ra2: Double
    when (band.type) {
        BiquadType.PEAKING -> {
            rb0 = 1.0 + alpha * a
            rb1 = -2.0 * cosW0
            rb2 = 1.0 - alpha * a
            ra0 = 1.0 + alpha / a
            ra1 = -2.0 * cosW0
            ra2 = 1.0 - alpha / a
        }
        BiquadType.LOW_SHELF -> {
            val t = 2.0 * sqrt(a) * alpha
            rb0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + t)
            rb1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0)
            rb2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - t)
            ra0 = (a + 1.0) + (a - 1.0) * cosW0 + t
            ra1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0)
            ra2 = (a + 1.0) + (a - 1.0) * cosW0 - t
        }
        BiquadType.HIGH_SHELF -> {
            val t = 2.0 * sqrt(a) * alpha
            rb0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + t)
            rb1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0)
            rb2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - t)
            ra0 = (a + 1.0) - (a - 1.0) * cosW0 + t
            ra1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0)
            ra2 = (a + 1.0) - (a - 1.0) * cosW0 - t
        }
        BiquadType.LOW_PASS -> {
            rb0 = (1.0 - cosW0) / 2.0
            rb1 = 1.0 - cosW0
            rb2 = (1.0 - cosW0) / 2.0
            ra0 = 1.0 + alpha
            ra1 = -2.0 * cosW0
            ra2 = 1.0 - alpha
        }
        BiquadType.HIGH_PASS -> {
            rb0 = (1.0 + cosW0) / 2.0
            rb1 = -(1.0 + cosW0)
            rb2 = (1.0 + cosW0) / 2.0
            ra0 = 1.0 + alpha
            ra1 = -2.0 * cosW0
            ra2 = 1.0 - alpha
        }
        BiquadType.NOTCH -> {
            rb0 = 1.0
            rb1 = -2.0 * cosW0
            rb2 = 1.0
            ra0 = 1.0 + alpha
            ra1 = -2.0 * cosW0
            ra2 = 1.0 - alpha
        }
    }
    return NormalizedBiquad(rb0 / ra0, rb1 / ra0, rb2 / ra0, ra1 / ra0, ra2 / ra0)
}

@Composable
private fun DspTelemetryBanner(
    signalPathFlow: StateFlow<SignalPathState>,
    accentInk: Color,
) {
    val bannerFlow = remember(signalPathFlow) {
        signalPathFlow.distinctUntilChanged { old, new ->
            old.truePeakLimiterActive == new.truePeakLimiterActive &&
                old.ditherModeLabel == new.ditherModeLabel &&
                (old.peakTruePeakDb * 2.0).roundToInt() == (new.peakTruePeakDb * 2.0).roundToInt() &&
                (old.limiterGrDb * 2.0).roundToInt() == (new.limiterGrDb * 2.0).roundToInt()
        }
    }
    val signalPath by bannerFlow.collectAsStateWithLifecycle(initialValue = signalPathFlow.value)
    val tpLabel =
        if (signalPath.peakTruePeakDb <= -119.0) {
            "--"
        } else {
            String.format(Locale.US, "%+.1f dBTP", signalPath.peakTruePeakDb)
        }
    val grLabel =
        if (signalPath.limiterGrDb >= -0.05) {
            "0.0 dB"
        } else {
            String.format(Locale.US, "%.1f dB", signalPath.limiterGrDb)
        }
    Column(
        modifier =
            Modifier.fillMaxWidth()
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .border(1.dp, MaterialTheme.colorScheme.outlineVariant)
                .padding(horizontal = 12.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = if (signalPath.truePeakLimiterActive) "4× True Peak" else "Limiter Off",
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.labelSmall,
                fontWeight = FontWeight.SemiBold,
                fontFamily = FontFamily.Monospace,
                color = accentInk,
                maxLines = 1,
                softWrap = false,
                overflow = TextOverflow.Ellipsis,
            )
            Text(
                text = "$tpLabel · GR $grLabel",
                style = MaterialTheme.typography.labelSmall,
                fontWeight = FontWeight.SemiBold,
                fontFamily = FontFamily.Monospace,
                color = MaterialTheme.colorScheme.onSurface,
                maxLines = 1,
                softWrap = false,
            )
        }
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = stringResource(R.string.lbl_signal_dither),
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                softWrap = false,
            )
            Text(
                text = signalPath.ditherModeLabel,
                modifier = Modifier.weight(1f),
                style = MaterialTheme.typography.labelSmall,
                fontFamily = FontFamily.Monospace,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                softWrap = false,
                overflow = TextOverflow.Ellipsis,
                textAlign = TextAlign.End,
            )
        }
    }
}

@Composable
private fun DspIspClipBadge(
    signalPathFlow: StateFlow<SignalPathState>,
    onResetClipCount: () -> Unit,
) {
    val clipFlow = remember(signalPathFlow) {
        signalPathFlow.map { it.truePeakClipCount }.distinctUntilChanged()
    }
    val clipCount by clipFlow.collectAsStateWithLifecycle(initialValue = signalPathFlow.value.truePeakClipCount)
    if (clipCount > 0) {
        Text(
            text = stringResource(R.string.fmt_dsp_isp_clip_count, clipCount),
            style = MaterialTheme.typography.labelSmall,
            fontFamily = FontFamily.Monospace,
            color = MaterialTheme.colorScheme.error,
            modifier = Modifier.clickable(onClick = onResetClipCount),
        )
    }
}

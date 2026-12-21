/*
 * Copyright (c) 2026 Tonewise Project
 * SignalPathDialog.kt is part of Tonewise.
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
 
package com.shawnshi.tonewise.playback.audio

import android.os.Build
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ElevatedCard
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.media3.common.C
import com.google.android.material.bottomsheet.BackportBottomSheetBehavior
import com.google.android.material.bottomsheet.BackportBottomSheetDialog
import com.google.android.material.bottomsheet.BackportBottomSheetDialogFragment
import dagger.hilt.android.AndroidEntryPoint
import java.util.Locale
import javax.inject.Inject
import kotlinx.coroutines.flow.distinctUntilChanged
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.dsp.DspControlDialog
import com.shawnshi.tonewise.playback.dsp.DspRepository
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.UISettings

@AndroidEntryPoint
class SignalPathDialog : BackportBottomSheetDialogFragment() {
    private val playbackModel: PlaybackViewModel by activityViewModels()
    @Inject lateinit var dspRepository: DspRepository
    @Inject lateinit var audioOutputManager: AudioOutputManager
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
    ): View {
        return ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val structuralFlow = remember(playbackModel) {
                    playbackModel.signalPath.distinctUntilChanged { old, new ->
                        old.copy(
                            peakTruePeakDb = 0.0,
                            limiterGrDb = 0.0,
                            truePeakClipCount = 0L,
                            underrunCount = 0L,
                            ditherModeLabel = "",
                        ) == new.copy(
                            peakTruePeakDb = 0.0,
                            limiterGrDb = 0.0,
                            truePeakClipCount = 0L,
                            underrunCount = 0L,
                            ditherModeLabel = "",
                        )
                    }
                }
                val pathState by structuralFlow.collectAsStateWithLifecycle(initialValue = playbackModel.signalPath.value)
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    SignalPathSheet(
                        state = pathState,
                        signalPathFlow = playbackModel.signalPath,
                        onOpenDsp = {
                            dismiss()
                            DspControlDialog.newInstance()
                                .show(parentFragmentManager, DspControlDialog.TAG)
                        },
                        onConfirmUsbVolume = {
                            dspRepository.confirmUsbBitPerfectVolume()
                            audioOutputManager.refreshRoute()
                        },
                        onResetClipCount = {
                            audioOutputManager.resetTruePeakClipCount()
                        },
                    )
                }
            }
        }
    }

    companion object {
        const val TAG = "SignalPathDialog"

        fun newInstance() = SignalPathDialog()
    }
}

@Composable
private fun SignalPathSheet(
    state: SignalPathState,
    signalPathFlow: kotlinx.coroutines.flow.StateFlow<SignalPathState>,
    onOpenDsp: () -> Unit,
    onConfirmUsbVolume: () -> Unit,
    onResetClipCount: () -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        color = MaterialTheme.colorScheme.surface,
        tonalElevation = 0.dp,
    ) {
        Box(modifier = Modifier.fillMaxWidth().navigationBarsPadding()) {
            Column(
                modifier =
                    Modifier.fillMaxWidth()
                        .verticalScroll(rememberScrollState())
                        .padding(horizontal = 20.dp, vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
            Box(
                modifier =
                    Modifier.align(Alignment.CenterHorizontally)
                        .width(36.dp)
                        .height(3.dp)
                        .background(MaterialTheme.colorScheme.outlineVariant)
            )
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = stringResource(R.string.lbl_signal_path),
                    style = MaterialTheme.typography.titleLarge,
                    fontWeight = FontWeight.SemiBold,
                )
                QualityBadge(tier = state.qualityTier)
            }

            SignalStageCard(
                step = "1",
                title = stringResource(R.string.lbl_signal_stage_source),
                headline = state.sourceCodec ?: "--",
                detail =
                    buildString {
                        if (state.sourceSampleRateHz > 0) {
                            append(formatSampleRate(state.sourceSampleRateHz))
                        } else {
                            append("--")
                        }
                        if (state.sourceBitrateKbps > 0) {
                            append(" · ")
                            append("${state.sourceBitrateKbps} kbps")
                        }
                    },
            )

            SignalStageCard(
                step = "2",
                title = stringResource(R.string.lbl_signal_stage_dsp),
                headline =
                    buildString {
                        append(state.decoderName ?: "Media3 AudioDecoder")
                        append(" → ")
                        append(formatPcmEncoding(state.pcmEncoding, state.floatPipelineEnabled))
                    },
                detail =
                    if (state.dspBypassed) {
                        stringResource(R.string.lbl_signal_dsp_bypassed)
                    } else {
                        String.format(
                            Locale.US,
                            "%s · ReplayGain %+.1f dB",
                            state.dspSummaryLabel,
                            state.replayGainDb,
                        )
                    },
            )

            SignalStageCard(
                step = "3",
                title = stringResource(R.string.lbl_signal_stage_mixer),
                headline = state.mixerBehaviorLabel,
                detail =
                    if (state.qualityTier == SignalQualityTier.BIT_PERFECT) {
                        stringResource(R.string.lbl_signal_mixer_direct)
                    } else {
                        stringResource(R.string.lbl_signal_mixer_system)
                    },
            )

            SignalStageCard(
                step = "4",
                title = stringResource(R.string.lbl_signal_stage_output),
                headline = state.outputDeviceName,
                detail =
                    buildString {
                        append(routeLabel(state.outputRouteType))
                        state.outputSampleRateHz?.let { hz ->
                            append(" · ")
                            append(formatSampleRate(hz))
                        }
                        if (state.trackChannelCount > 0) {
                            append(" · ${state.trackChannelCount}ch")
                        }
                        append(" · ")
                        append(state.activeProfileName)
                    },
                isLastStep = true,
            )

            AudioHealthAuditCard(signalPathFlow = signalPathFlow, onResetClipCount = onResetClipCount)

            if (state.usbVolumeProtectionNeeded) {
                Surface(
                    modifier = Modifier.fillMaxWidth(),
                    shape = MaterialTheme.shapes.medium,
                    color = MaterialTheme.colorScheme.surfaceContainerLow,
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_usb_ear_protection),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.tertiary,
                        )
                        Button(
                            onClick = onConfirmUsbVolume,
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Text(stringResource(R.string.lbl_usb_ear_confirm))
                        }
                    }
                }
            }

            state.romConflictHint?.let { hint ->
                Surface(
                    modifier = Modifier.fillMaxWidth(),
                    shape = MaterialTheme.shapes.medium,
                    color = MaterialTheme.colorScheme.surfaceContainerLow,
                    border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
                ) {
                    Text(
                        text = hint,
                        modifier = Modifier.padding(14.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }

            OutlinedButton(
                onClick = onOpenDsp,
                shape = MaterialTheme.shapes.small,
                modifier = Modifier.fillMaxWidth(),
            ) {
                Text(stringResource(R.string.lbl_dsp_open_console))
            }

            Spacer(modifier = Modifier.height(4.dp))
            }
        }
    }
}

@Composable
private fun QualityBadge(tier: SignalQualityTier) {
    val (label, containerColor, contentColor) =
        when (tier) {
            SignalQualityTier.BIT_PERFECT ->
                Triple("BIT-PERFECT", Color(0xFF006B45), Color(0xFFFFFFFF))
            SignalQualityTier.HIGH_RES_FLOAT ->
                Triple("32-BIT FLOAT", Color(0xFF005EB8), Color(0xFFFFFFFF))
            SignalQualityTier.SYSTEM_MIXER ->
                Triple("SYSTEM MIXER", Color(0xFF805500), Color(0xFFFFFFFF))
        }
    Box(
        modifier =
            Modifier.clip(MaterialTheme.shapes.small)
                .background(containerColor)
                .padding(horizontal = 12.dp, vertical = 5.dp)
    ) {
        Text(
            text = label,
            color = contentColor,
            style = MaterialTheme.typography.labelMedium,
            fontFamily = FontFamily.Monospace,
            fontWeight = FontWeight.Bold,
        )
    }
}

@Composable
private fun SignalStageCard(
    step: String,
    title: String,
    headline: String,
    detail: String,
    isLastStep: Boolean = false,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = MaterialTheme.shapes.medium,
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center,
            ) {
                Box(
                    modifier =
                        Modifier.size(28.dp)
                            .clip(MaterialTheme.shapes.small)
                            .background(MaterialTheme.colorScheme.primaryContainer),
                    contentAlignment = Alignment.Center,
                ) {
                    Text(
                        text = step,
                        style = MaterialTheme.typography.labelLarge,
                        color = MaterialTheme.colorScheme.onPrimaryContainer,
                        fontFamily = FontFamily.Monospace,
                        fontWeight = FontWeight.Bold,
                    )
                }
                if (!isLastStep) {
                    Spacer(modifier = Modifier.height(3.dp))
                    Box(
                        modifier =
                            Modifier.width(2.dp)
                                .height(10.dp)
                                .background(MaterialTheme.colorScheme.primary.copy(alpha = 0.42f))
                    )
                }
            }
            Spacer(modifier = Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = title,
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Text(
                    text = headline,
                    style = MaterialTheme.typography.bodyLarge,
                    fontWeight = FontWeight.Medium,
                    fontFamily = FontFamily.Monospace,
                )
                Text(
                    text = detail,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }
    }
}

@Composable
private fun AudioHealthAuditCard(
    signalPathFlow: kotlinx.coroutines.flow.StateFlow<SignalPathState>,
    onResetClipCount: () -> Unit,
) {
    val telemetryFlow = remember(signalPathFlow) {
        signalPathFlow.distinctUntilChanged { old, new ->
            old.truePeakClipCount == new.truePeakClipCount &&
                old.underrunCount == new.underrunCount &&
                old.ditherModeLabel == new.ditherModeLabel &&
                kotlin.math.round(old.peakTruePeakDb * 2.0) == kotlin.math.round(new.peakTruePeakDb * 2.0) &&
                kotlin.math.round(old.limiterGrDb * 2.0) == kotlin.math.round(new.limiterGrDb * 2.0)
        }
    }
    val state by telemetryFlow.collectAsStateWithLifecycle(initialValue = signalPathFlow.value)
    val basePeakText =
        if (state.peakTruePeakDb <= -119.0) {
            "--"
        } else {
            String.format(Locale.US, "%+.1f dBTP", state.peakTruePeakDb)
        }
    val peakText =
        if (state.truePeakClipCount > 0) {
            "$basePeakText · ISP ${state.truePeakClipCount}"
        } else {
            basePeakText
        }
    val grText =
        if (state.limiterGrDb >= -0.05) {
            "0.0 dB"
        } else {
            String.format(Locale.US, "%.1f dB", state.limiterGrDb)
        }
    val underrunClean = state.underrunCount == 0L
    val underrunText =
        if (underrunClean) {
            stringResource(R.string.lbl_signal_underruns_clean)
        } else {
            state.underrunCount.toString()
        }
    val surfaceColor = MaterialTheme.colorScheme.surface
    val isDarkSurface =
        (0.2126f * surfaceColor.red + 0.7152f * surfaceColor.green + 0.0722f * surfaceColor.blue) < 0.5f
    val peakColor =
        if (state.truePeakClipCount > 0) {
            if (isDarkSurface) Color(0xFFFBBF24) else Color(0xFF92400E)
        } else {
            MaterialTheme.colorScheme.onSurface
        }
    val underrunColor =
        if (underrunClean) {
            if (isDarkSurface) Color(0xFF34D399) else Color(0xFF046C4E)
        } else {
            if (isDarkSurface) Color(0xFFFBBF24) else Color(0xFF92400E)
        }

    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = MaterialTheme.shapes.medium,
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = stringResource(R.string.lbl_signal_health_title),
                style = MaterialTheme.typography.labelLarge,
                color = LocalTonewiseAccentInk.current,
            )
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                HealthMetricCell(
                    modifier =
                        Modifier.weight(1f).let { baseMod ->
                            if (state.truePeakClipCount > 0) baseMod.clickable(onClick = onResetClipCount)
                            else baseMod
                        },
                    label = stringResource(R.string.lbl_signal_true_peak),
                    value = peakText,
                    valueColor = peakColor,
                )
                HealthMetricCell(
                    modifier = Modifier.weight(1f),
                    label = stringResource(R.string.lbl_signal_limiter_gr),
                    value = grText,
                )
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                HealthMetricCell(
                    modifier = Modifier.weight(1f),
                    label = stringResource(R.string.lbl_signal_dither),
                    value = state.ditherModeLabel,
                )
                HealthMetricCell(
                    modifier = Modifier.weight(1f),
                    label = stringResource(R.string.lbl_signal_underruns),
                    value = underrunText,
                    valueColor = underrunColor,
                )
            }
        }
    }
}

@Composable
private fun HealthMetricCell(
    modifier: Modifier = Modifier,
    label: String,
    value: String,
    valueColor: Color = MaterialTheme.colorScheme.onSurface,
) {
    Column(modifier = modifier, verticalArrangement = Arrangement.spacedBy(2.dp)) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Text(
            text = value,
            style = MaterialTheme.typography.bodySmall,
            fontFamily = FontFamily.Monospace,
            fontWeight = FontWeight.SemiBold,
            color = valueColor,
        )
    }
}

private fun formatSampleRate(hz: Int): String =
    if (hz % 1000 == 0) "${hz / 1000} kHz" else String.format(Locale.US, "%.1f kHz", hz / 1000.0)

private fun formatPcmEncoding(encoding: Int, floatEnabled: Boolean): String =
    when (encoding) {
        C.ENCODING_PCM_FLOAT -> "32-bit Float PCM"
        C.ENCODING_PCM_32BIT -> "32-bit PCM"
        C.ENCODING_PCM_24BIT -> "24-bit PCM"
        C.ENCODING_PCM_16BIT -> "16-bit PCM"
        else -> "Idle / Standby"
    }

@Composable
private fun routeLabel(type: OutputRouteType): String =
    when (type) {
        OutputRouteType.USB_DAC -> "USB Audio Class"
        OutputRouteType.BLUETOOTH -> stringResource(R.string.lbl_route_bluetooth)
        OutputRouteType.WIRED -> stringResource(R.string.lbl_route_wired)
        OutputRouteType.SPEAKER -> stringResource(R.string.lbl_route_speaker)
        OutputRouteType.UNKNOWN -> stringResource(R.string.lbl_route_unknown)
    }

/*
 * Copyright (c) 2023 Auxio Project
 * AudioPreferenceFragment.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.settings.categories

import android.os.Bundle
import android.view.View
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.navigation.fragment.findNavController
import androidx.preference.SwitchPreferenceCompat
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.PlaybackViewModel
import com.shawnshi.tonewise.playback.audio.AudioOutputManager
import com.shawnshi.tonewise.playback.audio.EndpointSettingsRepository
import com.shawnshi.tonewise.playback.audio.SignalPathDialog
import com.shawnshi.tonewise.playback.audio.SignalQualityTier
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayPickerDialog
import com.shawnshi.tonewise.playback.dsp.DspControlDialog
import com.shawnshi.tonewise.settings.BasePreferenceFragment
import com.shawnshi.tonewise.settings.ui.IntListPreference
import com.shawnshi.tonewise.settings.ui.WrappedDialogPreference
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.TonewiseSignalPurityColors
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.navigateSafe
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlinx.coroutines.launch
import timber.log.Timber as L

/**
 * Audio settings interface with a live signal-path and DSP rack quick-launch header.
 */
@AndroidEntryPoint
class AudioPreferenceFragment : BasePreferenceFragment(R.xml.preferences_audio) {
    private val playbackModel: PlaybackViewModel by activityViewModels()

    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    @Inject lateinit var endpointSettingsRepository: EndpointSettingsRepository
    @Inject lateinit var playbackSettings: PlaybackSettings
    @Inject lateinit var audioOutputManager: AudioOutputManager

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                endpointSettingsRepository.activeEndpointKey.collect {
                    syncAudioPreferenceWidgets()
                }
            }
        }
    }

    private fun syncSwitch(keyRes: Int, desired: Boolean) {
        val pref = findPreference<SwitchPreferenceCompat>(getString(keyRes)) ?: return
        if (pref.isChecked != desired) {
            pref.isChecked = desired
        }
    }

    private fun syncAudioPreferenceWidgets() {
        syncSwitch(R.string.set_key_float_output, playbackSettings.floatOutput)
        syncSwitch(R.string.set_key_usb_bit_perfect, playbackSettings.usbBitPerfect)
        syncSwitch(R.string.set_key_usb_uac2_direct, playbackSettings.usbUac2Direct)
        syncSwitch(R.string.set_key_internal_resampler_enabled, playbackSettings.internalResamplerEnabled)

        findPreference<IntListPreference>(getString(R.string.set_key_resampler_phase_mode))
            ?.syncPersistedValue(playbackSettings.resamplerPhaseMode)
        findPreference<IntListPreference>(getString(R.string.set_key_upsampling_mode))
            ?.syncPersistedValue(playbackSettings.upsamplingMode)
        findPreference<IntListPreference>(getString(R.string.set_key_sample_rate_resync_delay_ms))
            ?.syncPersistedValue(playbackSettings.sampleRateResyncDelayMs)
        findPreference<IntListPreference>(getString(R.string.set_key_dsd_lowpass_cutoff_khz))
            ?.syncPersistedValue(playbackSettings.dsdLowPassCutoffKhz)
        findPreference<IntListPreference>(getString(R.string.set_key_dsd_target_pcm_rate_hz))
            ?.syncPersistedValue(playbackSettings.dsdTargetPcmRateHz)
    }

    override fun onSetupHeaderCompose(composeView: ComposeView) {
        composeView.visibility = View.VISIBLE
        composeView.setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
        composeView.setContent {
            val path by playbackModel.signalPath.collectAsStateWithLifecycle()
            val savedCount by endpointSettingsRepository.savedEndpointCount.collectAsStateWithLifecycle()
            val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()

            TonewiseComposeTheme(
                roundMode = uiSettings.roundMode,
                dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
            ) {
                val accent = LocalTonewiseAccentInk.current
                val bg = MaterialTheme.colorScheme.surface
                val isDark = (0.2126f * bg.red + 0.7152f * bg.green + 0.0722f * bg.blue) < 0.5f
                val purityColor =
                    when (path.qualityTier) {
                        SignalQualityTier.BIT_PERFECT -> TonewiseSignalPurityColors.bitPerfect(isDark)
                        SignalQualityTier.HIGH_RES_FLOAT ->
                            if (path.dspBypassed) TonewiseSignalPurityColors.lossless(isDark)
                            else TonewiseSignalPurityColors.dspEnhanced(isDark)
                        SignalQualityTier.SYSTEM_MIXER -> TonewiseSignalPurityColors.osMixer(isDark)
                    }
                val verdictText =
                    stringResource(
                        when (path.qualityTier) {
                            SignalQualityTier.BIT_PERFECT -> R.string.lbl_signal_verdict_bitperfect
                            SignalQualityTier.HIGH_RES_FLOAT ->
                                if (path.dspBypassed) R.string.lbl_signal_verdict_lossless
                                else R.string.lbl_signal_verdict_dsp
                            SignalQualityTier.SYSTEM_MIXER -> R.string.lbl_signal_verdict_mixer
                        }
                    )

                Surface(color = MaterialTheme.colorScheme.surface) {
                    Row(
                        modifier =
                            Modifier.fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 12.dp)
                                .height(IntrinsicSize.Min)
                                .clip(MaterialTheme.shapes.small)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow),
                    ) {
                        Box(
                            modifier =
                                Modifier.width(3.dp)
                                    .fillMaxHeight()
                                    .background(purityColor)
                        )
                        Column(
                            modifier = Modifier.weight(1f).padding(14.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Box(modifier = Modifier.size(8.dp).background(purityColor))
                            Text(
                                text = verdictText,
                                style = MaterialTheme.typography.labelLarge.copy(fontFamily = FontFamily.Monospace),
                                fontWeight = FontWeight.SemiBold,
                                color = MaterialTheme.colorScheme.onSurface,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f),
                            )
                            Text(
                                text = stringResource(R.string.fmt_endpoint_memory_count, savedCount),
                                style = MaterialTheme.typography.labelSmall,
                                fontFamily = FontFamily.Monospace,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                            )
                        }
                        Text(
                            text = "${path.outputDeviceName} · ${path.dspSummaryLabel}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Button(
                                onClick = {
                                    if (parentFragmentManager.findFragmentByTag(DspControlDialog.TAG) == null) {
                                        DspControlDialog.newInstance()
                                            .show(parentFragmentManager, DspControlDialog.TAG)
                                    }
                                },
                                shape = MaterialTheme.shapes.small,
                                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                                modifier = Modifier.weight(1f).defaultMinSize(minHeight = 48.dp),
                            ) {
                                Text(
                                    text = stringResource(R.string.lbl_settings_header_dsp_rack),
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                            OutlinedButton(
                                onClick = {
                                    if (parentFragmentManager.findFragmentByTag(SignalPathDialog.TAG) == null) {
                                        SignalPathDialog.newInstance()
                                            .show(parentFragmentManager, SignalPathDialog.TAG)
                                    }
                                },
                                shape = MaterialTheme.shapes.small,
                                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                                modifier = Modifier.weight(1f).defaultMinSize(minHeight = 48.dp),
                            ) {
                                Text(
                                    text = stringResource(R.string.lbl_settings_header_signal),
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            Box(
                                modifier =
                                    Modifier.weight(1f)
                                        .defaultMinSize(minHeight = 40.dp)
                                        .clip(MaterialTheme.shapes.small)
                                        .background(
                                            if (path.airPlayActive) accent.copy(alpha = 0.14f)
                                            else MaterialTheme.colorScheme.surfaceContainer
                                        )
                                        .clickable {
                                            if (parentFragmentManager.findFragmentByTag(AirPlayPickerDialog.TAG) == null) {
                                                AirPlayPickerDialog.newInstance()
                                                    .show(parentFragmentManager, AirPlayPickerDialog.TAG)
                                            }
                                        }
                                        .padding(horizontal = 8.dp, vertical = 9.dp),
                                contentAlignment = Alignment.Center,
                            ) {
                                Text(
                                    text = stringResource(R.string.lbl_airplay_output),
                                    style = MaterialTheme.typography.labelSmall,
                                    fontWeight = if (path.airPlayActive) FontWeight.SemiBold else FontWeight.Normal,
                                    color = if (path.airPlayActive) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                            Box(
                                modifier =
                                    Modifier.weight(1f)
                                        .defaultMinSize(minHeight = 40.dp)
                                        .clip(MaterialTheme.shapes.small)
                                        .background(MaterialTheme.colorScheme.surfaceContainer)
                                        .clickable {
                                            endpointSettingsRepository.resetActiveEndpointToDefaults(playbackSettings)
                                            syncAudioPreferenceWidgets()
                                            audioOutputManager.refreshRoute()
                                        }
                                        .padding(horizontal = 8.dp, vertical = 9.dp),
                                contentAlignment = Alignment.Center,
                            ) {
                                Text(
                                    text = stringResource(R.string.lbl_endpoint_reset),
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                        }
                        }
                    }
                }
            }
        }
    }

    override fun onOpenDialogPreference(preference: WrappedDialogPreference) {
        if (preference.key == getString(R.string.set_key_pre_amp)) {
            L.d("Navigating to pre-amp dialog")
            findNavController().navigateSafe(AudioPreferenceFragmentDirections.preAmpSettings())
        }
    }
}

/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayPickerDialog.kt is part of Tonewise.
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

package com.shawnshi.tonewise.playback.audio.airplay

import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.google.android.material.bottomsheet.BackportBottomSheetBehavior
import com.google.android.material.bottomsheet.BackportBottomSheetDialog
import com.google.android.material.bottomsheet.BackportBottomSheetDialogFragment
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.UISettings
import dagger.hilt.android.AndroidEntryPoint
import java.util.Locale
import javax.inject.Inject

/**
 * Zune/Swiss rectilinear AirPlay 2 output picker matching [com.shawnshi.tonewise.ui.ZuneAppBarDrawerSheet]
 * and [com.shawnshi.tonewise.playback.audio.SignalPathDialog] design tokens.
 */
@AndroidEntryPoint
class AirPlayPickerDialog : BackportBottomSheetDialogFragment() {
    @Inject lateinit var airPlayDiscoveryManager: AirPlayDiscoveryManager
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
        airPlayDiscoveryManager.startDiscovery()
    }

    override fun onStop() {
        airPlayDiscoveryManager.stopDiscovery()
        super.onStop()
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View {
        return ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val devices by airPlayDiscoveryManager.devices.collectAsStateWithLifecycle()
                val activeDevice by airPlayDiscoveryManager.activeDevice.collectAsStateWithLifecycle()
                val connectionState by airPlayDiscoveryManager.connectionState.collectAsStateWithLifecycle()
                val volumeDb by airPlayDiscoveryManager.airPlayVolumeDb.collectAsStateWithLifecycle()
                val isDiscovering by airPlayDiscoveryManager.isDiscovering.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    AirPlayPickerSheet(
                        devices = devices,
                        activeDevice = activeDevice,
                        connectionState = connectionState,
                        volumeDb = volumeDb,
                        isDiscovering = isDiscovering,
                        onRescan = { airPlayDiscoveryManager.rescan() },
                        onSelectLocal = { airPlayDiscoveryManager.disconnect() },
                        onSelectDevice = { airPlayDiscoveryManager.selectDevice(it) },
                        onRemoveManual = { airPlayDiscoveryManager.removeManualDevice(it) },
                        onVolumeChanged = { airPlayDiscoveryManager.setDirectVolumeDb(it) },
                        onAddManual = { name, host, port ->
                            val added = airPlayDiscoveryManager.addManualDevice(name, host, port)
                            if (added != null) {
                                airPlayDiscoveryManager.selectDevice(added)
                            }
                        },
                    )
                }
            }
        }
    }

    companion object {
        const val TAG = "AirPlayPickerDialog"

        fun newInstance() = AirPlayPickerDialog()
    }
}

@Composable
private fun AirPlayPickerSheet(
    devices: List<AirPlayDevice>,
    activeDevice: AirPlayDevice?,
    connectionState: AirPlayConnectionState,
    volumeDb: Float,
    isDiscovering: Boolean,
    onRescan: () -> Unit,
    onSelectLocal: () -> Unit,
    onSelectDevice: (AirPlayDevice) -> Unit,
    onRemoveManual: (String) -> Unit,
    onVolumeChanged: (Float) -> Unit,
    onAddManual: (String, String, Int) -> Unit,
) {
    val accent = LocalTonewiseAccentInk.current
    val haptic = LocalHapticFeedback.current
    var showManualForm by remember { mutableStateOf(false) }
    var manualHost by remember { mutableStateOf("") }
    var manualPort by remember { mutableStateOf("7000") }
    var manualName by remember { mutableStateOf("") }

    Surface(
        modifier = Modifier.fillMaxWidth(),
        color = MaterialTheme.colorScheme.surface,
        contentColor = MaterialTheme.colorScheme.onSurface,
        tonalElevation = 0.dp,
    ) {
        Column(
            modifier =
                Modifier.fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .navigationBarsPadding()
                    .padding(bottom = 16.dp),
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

            Column(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 20.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text(
                            text = stringResource(R.string.lbl_airplay_title),
                            style = MaterialTheme.typography.titleLarge,
                            fontWeight = FontWeight.SemiBold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Text(
                            text =
                                if (isDiscovering) {
                                    stringResource(R.string.lbl_airplay_scanning)
                                } else {
                                    stringResource(R.string.lbl_airplay_subtitle)
                                },
                            style = MaterialTheme.typography.labelSmall,
                            fontFamily = FontFamily.Monospace,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    Spacer(modifier = Modifier.width(8.dp))
                    RectilinearChip(
                        label = stringResource(R.string.lbl_airplay_rescan),
                        active = false,
                        onClick = {
                            haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            onRescan()
                        },
                    )
                }

                when (connectionState) {
                    is AirPlayConnectionState.Error -> {
                        Row(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .height(IntrinsicSize.Min)
                                    .clip(MaterialTheme.shapes.small)
                                    .background(MaterialTheme.colorScheme.surfaceContainerLow),
                        ) {
                            Box(
                                modifier =
                                    Modifier.width(3.dp)
                                        .fillMaxHeight()
                                        .background(MaterialTheme.colorScheme.error)
                            )
                            Text(
                                text = "${connectionState.deviceName}: ${connectionState.message}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.error,
                                modifier = Modifier.weight(1f).padding(horizontal = 12.dp, vertical = 10.dp),
                            )
                        }
                    }
                    is AirPlayConnectionState.Connecting -> {
                        Row(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .height(IntrinsicSize.Min)
                                    .clip(MaterialTheme.shapes.small)
                                    .background(MaterialTheme.colorScheme.surfaceContainerLow),
                        ) {
                            Box(
                                modifier =
                                    Modifier.width(3.dp)
                                        .fillMaxHeight()
                                        .background(accent)
                            )
                            Text(
                                text = stringResource(R.string.fmt_airplay_connecting, connectionState.device.name),
                                style = MaterialTheme.typography.labelMedium,
                                fontFamily = FontFamily.Monospace,
                                color = accent,
                                modifier = Modifier.weight(1f).padding(horizontal = 12.dp, vertical = 10.dp),
                            )
                        }
                    }
                    is AirPlayConnectionState.Connected -> {
                        Column(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .clip(MaterialTheme.shapes.small)
                                    .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text =
                                        if (volumeDb <= -100f) {
                                            stringResource(R.string.lbl_airplay_muted)
                                        } else {
                                            String.format(Locale.US, "AIRPLAY · %.1f dB", volumeDb)
                                        },
                                    style = MaterialTheme.typography.labelSmall,
                                    fontFamily = FontFamily.Monospace,
                                    color = accent,
                                )
                                RectilinearChip(
                                    label =
                                        if (volumeDb <= -100f) {
                                            stringResource(R.string.lbl_airplay_unmute)
                                        } else {
                                            stringResource(R.string.lbl_airplay_mute)
                                        },
                                    active = volumeDb <= -100f,
                                    onClick = {
                                        haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        onVolumeChanged(if (volumeDb <= -100f) -6f else -144f)
                                    },
                                )
                            }
                            Slider(
                                value = if (volumeDb <= -100f) -30f else volumeDb.coerceIn(-30f, 0f),
                                onValueChange = onVolumeChanged,
                                valueRange = -30f..0f,
                            )
                        }
                    }
                    AirPlayConnectionState.Disconnected -> {}
                }

                EndpointRow(
                    title = stringResource(R.string.lbl_airplay_local_output),
                    subtitle = stringResource(R.string.lbl_airplay_local_output_desc),
                    badge = "LOCAL",
                    isSelected = activeDevice == null,
                    onClick = {
                        haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                        onSelectLocal()
                    },
                    onRemove = null,
                )

                if (devices.isEmpty()) {
                    Text(
                        text = stringResource(R.string.lbl_airplay_empty),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(vertical = 4.dp),
                    )
                } else {
                    devices.forEach { dev ->
                        val isSelected = activeDevice?.id.equals(dev.id, ignoreCase = true)
                        val protoLabel =
                            (connectionState as? AirPlayConnectionState.Connected)
                                ?.takeIf { it.device.id.equals(dev.id, ignoreCase = true) }
                                ?.timingProtocol
                        val badge =
                            if (protoLabel != null) "ALAC · $protoLabel"
                            else if (dev.isManual) "MANUAL"
                            else "AIRPLAY 2"
                        EndpointRow(
                            title = dev.name,
                            subtitle =
                                listOfNotNull("${dev.host}:${dev.port}", dev.model).joinToString(" · "),
                            badge = badge,
                            isSelected = isSelected,
                            onClick = {
                                haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                onSelectDevice(dev)
                            },
                            onRemove = if (dev.isManual) ({ onRemoveManual(dev.id) }) else null,
                        )
                    }
                }

                Box(
                    modifier =
                        Modifier.fillMaxWidth()
                            .defaultMinSize(minHeight = 44.dp)
                            .clip(MaterialTheme.shapes.small)
                            .background(
                                if (showManualForm) accent.copy(alpha = 0.12f)
                                else MaterialTheme.colorScheme.surfaceContainerLow
                            )
                            .clickable {
                                haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                showManualForm = !showManualForm
                            }
                            .padding(horizontal = 12.dp, vertical = 10.dp),
                    contentAlignment = Alignment.Center,
                ) {
                    Text(
                        text = stringResource(R.string.lbl_airplay_add_manual),
                        style = MaterialTheme.typography.labelLarge,
                        color = if (showManualForm) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }

                if (showManualForm) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .clip(MaterialTheme.shapes.small)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        OutlinedTextField(
                            value = manualHost,
                            onValueChange = { manualHost = it },
                            label = { Text(stringResource(R.string.lbl_airplay_host)) },
                            placeholder = { Text("192.168.8.114") },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            OutlinedTextField(
                                value = manualPort,
                                onValueChange = { manualPort = it.filter { ch -> ch.isDigit() } },
                                label = { Text(stringResource(R.string.lbl_airplay_port)) },
                                singleLine = true,
                                modifier = Modifier.weight(0.38f),
                            )
                            OutlinedTextField(
                                value = manualName,
                                onValueChange = { manualName = it },
                                label = { Text(stringResource(R.string.lbl_airplay_name_optional)) },
                                singleLine = true,
                                modifier = Modifier.weight(0.62f),
                            )
                        }
                        Button(
                            onClick = {
                                val port = manualPort.toIntOrNull()?.coerceIn(1, 65535) ?: 7000
                                if (manualHost.isNotBlank()) {
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    onAddManual(manualName, manualHost, port)
                                    showManualForm = false
                                    manualHost = ""
                                    manualName = ""
                                    manualPort = "7000"
                                }
                            },
                            enabled = manualHost.isNotBlank(),
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth().defaultMinSize(minHeight = 48.dp),
                        ) {
                            Text(stringResource(R.string.lbl_airplay_connect_manual))
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun EndpointRow(
    title: String,
    subtitle: String,
    badge: String,
    isSelected: Boolean,
    onClick: () -> Unit,
    onRemove: (() -> Unit)?,
) {
    val accent = LocalTonewiseAccentInk.current
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .height(IntrinsicSize.Min)
                .clip(MaterialTheme.shapes.small)
                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                .clickable(onClick = onClick),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            modifier =
                Modifier.width(3.dp)
                    .fillMaxHeight()
                    .background(if (isSelected) accent else Color.Transparent)
        )
        Row(
            modifier = Modifier.weight(1f).padding(horizontal = 12.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = title,
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = if (isSelected) FontWeight.SemiBold else FontWeight.Normal,
                    color = if (isSelected) accent else MaterialTheme.colorScheme.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    text = subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
            Box(
                modifier =
                    Modifier.background(
                            if (isSelected) accent.copy(alpha = 0.16f)
                            else MaterialTheme.colorScheme.surfaceContainer
                        )
                        .padding(horizontal = 8.dp, vertical = 4.dp)
            ) {
                Text(
                    text = badge,
                    style = MaterialTheme.typography.labelSmall,
                    fontFamily = FontFamily.Monospace,
                    fontWeight = FontWeight.Bold,
                    color = if (isSelected) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            if (onRemove != null) {
                RectilinearChip(
                    label = stringResource(R.string.lbl_delete),
                    active = false,
                    onClick = onRemove,
                )
            }
        }
    }
}

@Composable
private fun RectilinearChip(
    label: String,
    active: Boolean,
    onClick: () -> Unit,
) {
    val accent = LocalTonewiseAccentInk.current
    Box(
        modifier =
            Modifier.clip(MaterialTheme.shapes.small)
                .background(if (active) accent.copy(alpha = 0.14f) else MaterialTheme.colorScheme.surfaceContainer)
                .clickable(onClick = onClick)
                .padding(horizontal = 10.dp, vertical = 6.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal,
            color = if (active) accent else MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
        )
    }
}

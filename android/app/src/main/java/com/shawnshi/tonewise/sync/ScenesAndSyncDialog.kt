/*
 * Copyright (c) 2026 Tonewise Project
 * ScenesAndSyncDialog.kt is part of Tonewise.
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

package com.shawnshi.tonewise.sync

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.google.android.material.bottomsheet.BackportBottomSheetBehavior
import com.google.android.material.bottomsheet.BackportBottomSheetDialog
import com.google.android.material.bottomsheet.BackportBottomSheetDialogFragment
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.showToast
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@AndroidEntryPoint
class ScenesAndSyncDialog : BackportBottomSheetDialogFragment() {
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var lastFmRepository: LastFmRepository
    @Inject lateinit var sessionSlotStore: SessionSlotStore
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController

    override fun onStart() {
        super.onStart()
        val bsDialog = dialog as? BackportBottomSheetDialog
        if (bsDialog != null) {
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
        lanSyncRepository.startDiscovery()
    }

    override fun onStop() {
        lanSyncRepository.stopDiscovery()
        super.onStop()
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?,
    ): View {
        val appContext = requireContext().applicationContext
        return ComposeView(requireContext()).apply {
            setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
            setContent {
                val hosts by lanSyncRepository.discoveredHosts.collectAsStateWithLifecycle()
                val pairedHost by lanSyncRepository.pairedHost.collectAsStateWithLifecycle()
                val syncStatus by lanSyncRepository.syncStatus.collectAsStateWithLifecycle()
                val syncProgress by lanSyncRepository.syncProgress.collectAsStateWithLifecycle()
                val pendingLargePrune by lanSyncRepository.pendingLargePrune.collectAsStateWithLifecycle()
                val lastFmState by lastFmRepository.state.collectAsStateWithLifecycle()
                val slots by sessionSlotStore.slots.collectAsStateWithLifecycle()
                val activeSlotIndex by sessionSlotStore.activeSlotIndex.collectAsStateWithLifecycle()
                val libraryRevision by musicRepository.libraryRevision.collectAsStateWithLifecycle()
                val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()

                val slotNeedleTitles by
                    produceState<Map<Int, String>>(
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
                                                val title = runCatching { targetSong.name.resolve(appContext) }.getOrNull()
                                                if (!title.isNullOrBlank()) {
                                                    put(slot.slotIndex, title)
                                                }
                                            }
                                        }
                                    }
                                }
                        }
                    }

                TonewiseComposeTheme(
                    roundMode = uiSettings.roundMode,
                    dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
                ) {
                    SyncHubSheet(
                        discoveredHosts = hosts,
                        pairedHost = pairedHost,
                        syncStatus = syncStatus,
                        syncProgress = syncProgress,
                        pendingLargePrune = pendingLargePrune,
                        hasWritableMusicSafGrant = lanSyncRepository.hasWritableMusicSafGrant,
                        lastFmState = lastFmState,
                        slots = slots,
                        activeSlotIndex = activeSlotIndex,
                        slotNeedleTitles = slotNeedleTitles,
                        onCopyUrl = { url ->
                            runCatching {
                                val cm =
                                    requireContext().getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                                cm.setPrimaryClip(ClipData.newPlainText("Tonewise Host URL", url))
                                requireContext().showToast(R.string.lbl_sync_url_copied)
                            }
                        },
                        onPairHost = { url, code -> lanSyncRepository.pairWithHost(url, code) },
                        onUnpairHost = { lanSyncRepository.unpairHost() },
                        onSyncUrl = { url -> lanSyncRepository.startSync(url) },
                        onCancelSync = { lanSyncRepository.cancelSync() },
                        onConfirmLargePrune = { lanSyncRepository.confirmLargePruneAndResync() },
                        onDismissLargePrune = { lanSyncRepository.dismissPendingLargePrune() },
                        onUpdateLastFmPreferences = { apiEnabled, broadcastEnabled ->
                            lastFmRepository.updateScrobblePreferences(apiEnabled, broadcastEnabled)
                        },
                        onSaveLastFm = { apiEnabled, broadcastEnabled, key, secret, user, sk ->
                            lastFmRepository.updateConfig(
                                apiEnabled = apiEnabled,
                                broadcastEnabled = broadcastEnabled,
                                apiKey = key,
                                sharedSecret = secret,
                                username = user,
                                sessionKey = sk,
                            )
                        },
                        onAuthLastFm = { key, secret, user, pass ->
                            lastFmRepository.authenticateMobileSession(key, secret, user, pass)
                        },
                        onStartLastFmBrowserAuth = { key, secret ->
                            val url = lastFmRepository.beginOneTapBrowserAuth(key, secret)
                            if (url != null) {
                                runCatching {
                                    startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
                                }
                            }
                        },
                        onStartFallbackTokenBrowserAuth = { key, secret ->
                            val url = lastFmRepository.startBrowserAuth(key, secret)
                            if (url != null) {
                                runCatching {
                                    startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
                                }
                            }
                        },
                        onCompleteLastFmBrowserAuth = { key, secret ->
                            lastFmRepository.completeBrowserAuth(key, secret)
                        },
                        onResumeCheckLastFmAuth = {
                            lastFmRepository.tryAutoCompletePendingAuthOnResume()
                        },
                        onDisconnectLastFm = {
                            lastFmRepository.disconnectAccount()
                        },
                        onImportLastFmFromPc = {
                            when (val res = lanSyncRepository.fetchPairedLastFmSession()) {
                                is LanSyncRepository.PairedLastFmSessionResult.Available -> {
                                    val ok =
                                        lastFmRepository.importPairedDesktopSession(
                                            username = res.username,
                                            apiKey = res.apiKey,
                                            sharedSecret = res.sharedSecret,
                                            sessionKey = res.sessionKey,
                                        )
                                    if (ok) {
                                        requireContext().showToast(R.string.lbl_lastfm_connected_toast)
                                    }
                                    ok
                                }
                                is LanSyncRepository.PairedLastFmSessionResult.Error -> {
                                    android.widget.Toast.makeText(
                                        requireContext(),
                                        res.message,
                                        android.widget.Toast.LENGTH_SHORT,
                                    ).show()
                                    false
                                }
                            }
                        },
                        onSyncLastFmHistory = { lastFmRepository.syncLocalPlayHistory() },
                    )
                }
            }
        }
    }

    companion object {
        const val TAG = "ScenesAndSyncDialog"

        fun newInstance() = ScenesAndSyncDialog()
    }
}

@Composable
private fun SyncHubSheet(
    discoveredHosts: List<DiscoveredSyncHost>,
    pairedHost: PairedHostInfo?,
    syncStatus: String,
    syncProgress: SyncProgressState,
    pendingLargePrune: PendingLargePruneState?,
    hasWritableMusicSafGrant: Boolean,
    lastFmState: LastFmState,
    slots: List<SessionSlotItem>,
    activeSlotIndex: Int,
    slotNeedleTitles: Map<Int, String>,
    onCopyUrl: (String) -> Unit,
    onPairHost: suspend (String, String) -> Boolean,
    onUnpairHost: () -> Unit,
    onSyncUrl: (String) -> Unit,
    onCancelSync: () -> Unit,
    onConfirmLargePrune: () -> Unit,
    onDismissLargePrune: () -> Unit,
    onUpdateLastFmPreferences: (Boolean, Boolean) -> Unit,
    onSaveLastFm: (Boolean, Boolean, String, String, String, String) -> Unit,
    onAuthLastFm: suspend (String, String, String, String) -> Boolean,
    onStartLastFmBrowserAuth: suspend (String, String) -> Unit,
    onStartFallbackTokenBrowserAuth: suspend (String, String) -> Unit,
    onCompleteLastFmBrowserAuth: suspend (String, String) -> Boolean,
    onResumeCheckLastFmAuth: suspend () -> Boolean,
    onDisconnectLastFm: () -> Unit,
    onImportLastFmFromPc: suspend () -> Boolean,
    onSyncLastFmHistory: suspend () -> Int,
) {
    val scope = rememberCoroutineScope()
    val haptics = LocalHapticFeedback.current
    val accent = LocalTonewiseAccentInk.current
    val lifecycleOwner = LocalLifecycleOwner.current
    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                scope.launch { onResumeCheckLastFmAuth() }
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }
    var selectedTab by remember { mutableIntStateOf(0) }
    var manualUrl by
        remember(pairedHost?.baseUrl) {
            mutableStateOf(pairedHost?.baseUrl ?: discoveredHosts.firstOrNull()?.baseUrl ?: "")
        }
    var pairingCode by remember { mutableStateOf("") }
    var showRepairPanel by remember(pairedHost) { mutableStateOf(pairedHost == null) }
    var showUnpairConfirm by remember { mutableStateOf(false) }
    var apiEnabled by remember(lastFmState.apiEnabled) { mutableStateOf(lastFmState.apiEnabled) }
    var broadcastEnabled by remember(lastFmState.broadcastEnabled) {
        mutableStateOf(lastFmState.broadcastEnabled)
    }
    var apiKey by remember(lastFmState.hasCustomCredentials, lastFmState.apiKey) {
        mutableStateOf(if (lastFmState.hasCustomCredentials) lastFmState.apiKey else "")
    }
    var sharedSecret by remember(lastFmState.hasCustomCredentials, lastFmState.sharedSecret) {
        mutableStateOf(if (lastFmState.hasCustomCredentials) lastFmState.sharedSecret else "")
    }
    var username by remember(lastFmState.username) { mutableStateOf(lastFmState.username) }
    var sessionKey by remember(lastFmState.sessionKey) { mutableStateOf(lastFmState.sessionKey) }
    var password by remember { mutableStateOf("") }
    var showAdvancedLastFm by remember { mutableStateOf(false) }

    LaunchedEffect(lastFmState.sessionKey) {
        if (lastFmState.sessionKey.isNotEmpty()) {
            password = ""
        }
    }
    LaunchedEffect(discoveredHosts) {
        if (manualUrl.isBlank() && discoveredHosts.isNotEmpty()) {
            manualUrl = discoveredHosts.first().baseUrl
        }
    }

    if (showUnpairConfirm) {
        AlertDialog(
            onDismissRequest = { showUnpairConfirm = false },
            title = { Text(stringResource(R.string.lbl_lan_sync_unpair)) },
            text = { Text(pairedHost?.hostName ?: pairedHost?.baseUrl ?: "") },
            confirmButton = {
                TextButton(
                    onClick = {
                        showUnpairConfirm = false
                        onUnpairHost()
                    }
                ) {
                    Text(stringResource(android.R.string.ok))
                }
            },
            dismissButton = {
                TextButton(onClick = { showUnpairConfirm = false }) {
                    Text(stringResource(android.R.string.cancel))
                }
            },
        )
    }

    Surface(modifier = Modifier.fillMaxWidth(), color = MaterialTheme.colorScheme.surface) {
        Column(
            modifier =
                Modifier.fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .navigationBarsPadding()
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
                text = stringResource(R.string.lbl_scenes_and_sync),
                style = MaterialTheme.typography.titleLarge,
                fontWeight = FontWeight.SemiBold,
            )

            // Persistent Near-Field Topology Readout Plane (borderless tonal surface with left bar)
            val isPaired = pairedHost != null
            Row(
                modifier =
                    Modifier.fillMaxWidth()
                        .background(MaterialTheme.colorScheme.surfaceContainerLow),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(
                    modifier =
                        Modifier.width(3.dp)
                            .height(78.dp)
                            .background(if (isPaired) accent else MaterialTheme.colorScheme.outlineVariant)
                )
                Column(
                    modifier = Modifier.weight(1f).padding(14.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_sync_topology_title),
                            style = MaterialTheme.typography.labelSmall,
                            color = accent,
                        )
                        if (pairedHost != null) {
                            Text(
                                text = stringResource(R.string.lbl_sync_copy_url),
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.SemiBold,
                                color = accent,
                                modifier =
                                    Modifier.clickable {
                                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                            onCopyUrl(pairedHost.baseUrl)
                                        }
                                        .padding(horizontal = 6.dp, vertical = 2.dp),
                            )
                        }
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = stringResource(R.string.lbl_sync_topology_phone),
                                style = MaterialTheme.typography.bodyMedium,
                                fontWeight = FontWeight.SemiBold,
                            )
                            Text(
                                text = if (hasWritableMusicSafGrant) "SAF RW" else "Local",
                                style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Box(
                            modifier =
                                Modifier.padding(horizontal = 10.dp)
                                    .height(2.dp)
                                    .width(36.dp)
                                    .background(if (isPaired) accent else MaterialTheme.colorScheme.outlineVariant)
                        )
                        Column(
                            modifier = Modifier.weight(1f),
                            horizontalAlignment = Alignment.End,
                        ) {
                            Text(
                                text =
                                    pairedHost?.hostName?.takeIf { it.isNotBlank() }
                                        ?: stringResource(R.string.lbl_sync_topology_pc),
                                style = MaterialTheme.typography.bodyMedium,
                                fontWeight = FontWeight.SemiBold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            Text(
                                text =
                                    stringResource(
                                        if (isPaired) R.string.lbl_sync_topology_paired
                                        else R.string.lbl_sync_topology_unpaired
                                    ),
                                style = MaterialTheme.typography.labelSmall,
                                color = if (isPaired) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                    if (syncProgress.isRunning) {
                        val frac =
                            if (syncProgress.totalTracks > 0) {
                                (syncProgress.completedTracks.toFloat() / syncProgress.totalTracks.toFloat())
                                    .coerceIn(0f, 1f)
                            } else 0f
                        LinearProgressIndicator(
                            progress = { frac },
                            modifier = Modifier.fillMaxWidth().height(3.dp),
                        )
                    }
                }
            }

            // Dual-Tab Rectilinear Segmented Switcher (48dp touch height)
            val tabs =
                listOf(
                    stringResource(R.string.lbl_sync_tab_direct),
                    stringResource(R.string.lbl_sync_tab_lastfm),
                )
            Row(
                modifier =
                    Modifier.fillMaxWidth()
                        .background(MaterialTheme.colorScheme.surfaceContainerLow)
                        .border(1.dp, MaterialTheme.colorScheme.outlineVariant),
            ) {
                tabs.forEachIndexed { idx, label ->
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
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                }
            }

            if (selectedTab == 0) {
                // ==================== TAB 0: NEAR-FIELD LAN & USB + 5 RELAY SLOTS ====================
                if (pairedHost != null) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = "${stringResource(R.string.lbl_lan_sync_paired_host)} · ${pairedHost.hostName}",
                                    style = MaterialTheme.typography.bodyMedium,
                                    fontWeight = FontWeight.SemiBold,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                Text(
                                    text = pairedHost.baseUrl,
                                    style = MaterialTheme.typography.bodySmall.copy(fontFeatureSettings = "tnum"),
                                    fontFamily = FontFamily.Monospace,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                            Button(
                                enabled = !syncProgress.isRunning,
                                shape = MaterialTheme.shapes.small,
                                onClick = { onSyncUrl(pairedHost.baseUrl) },
                            ) {
                                Text(stringResource(R.string.lbl_sync_now), maxLines = 1, softWrap = false)
                            }
                        }
                        Column(
                            modifier = Modifier.fillMaxWidth(),
                            verticalArrangement = Arrangement.spacedBy(2.dp),
                        ) {
                            Text(
                                text = stringResource(R.string.lbl_sync_prune_calm),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.End,
                            ) {
                                TextButton(onClick = { showRepairPanel = !showRepairPanel }) {
                                    Text(stringResource(R.string.lbl_lan_sync_re_pair), maxLines = 1, softWrap = false)
                                }
                                TextButton(
                                    enabled = !syncProgress.isRunning,
                                    onClick = { showUnpairConfirm = true },
                                ) {
                                    Text(stringResource(R.string.lbl_lan_sync_unpair), maxLines = 1, softWrap = false)
                                }
                            }
                        }
                    }
                }

                for (host in discoveredHosts) {
                    val isPairedToThis =
                        pairedHost?.baseUrl?.equals(host.baseUrl, ignoreCase = true) == true
                    Row(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(horizontal = 14.dp, vertical = 12.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(host.serviceName, style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                            Text(
                                host.baseUrl,
                                style = MaterialTheme.typography.bodySmall.copy(fontFeatureSettings = "tnum"),
                                fontFamily = FontFamily.Monospace,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Button(
                            enabled = !syncProgress.isRunning,
                            shape = MaterialTheme.shapes.small,
                            onClick = {
                                if (isPairedToThis) {
                                    onSyncUrl(host.baseUrl)
                                } else {
                                    manualUrl = host.baseUrl
                                    showRepairPanel = true
                                }
                            },
                        ) {
                            Text(
                                if (isPairedToThis) {
                                    stringResource(R.string.lbl_sync_now)
                                } else {
                                    stringResource(R.string.lbl_lan_sync_pair)
                                }
                            )
                        }
                    }
                }

                if (pairedHost == null || showRepairPanel) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        OutlinedTextField(
                            value = manualUrl,
                            onValueChange = { manualUrl = it },
                            label = { Text(stringResource(R.string.lbl_sync_host_url)) },
                            placeholder = { Text(stringResource(R.string.hint_lan_sync_url)) },
                            singleLine = true,
                            textStyle =
                                MaterialTheme.typography.bodyMedium.copy(
                                    fontFamily = FontFamily.Monospace,
                                ),
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            OutlinedTextField(
                                value = pairingCode,
                                onValueChange = { input ->
                                    pairingCode = input.filter { it.isDigit() }.take(6)
                                },
                                label = { Text(stringResource(R.string.lbl_lan_sync_pairing_code)) },
                                singleLine = true,
                                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                textStyle =
                                    MaterialTheme.typography.titleMedium.copy(
                                        fontFamily = FontFamily.Monospace,
                                        letterSpacing = 4.sp,
                                        fontFeatureSettings = "tnum",
                                    ),
                                modifier = Modifier.weight(1f),
                            )
                            Button(
                                enabled =
                                    !syncProgress.isRunning &&
                                        manualUrl.isNotBlank() &&
                                        pairingCode.length == 6,
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.defaultMinSize(minHeight = 52.dp),
                                onClick = {
                                    scope.launch {
                                        val ok = onPairHost(manualUrl, pairingCode)
                                        if (ok) {
                                            pairingCode = ""
                                            showRepairPanel = false
                                        }
                                    }
                                },
                            ) {
                                Text(stringResource(R.string.lbl_lan_sync_pair))
                            }
                        }
                    }
                }

                if (syncProgress.isRunning) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        if (syncProgress.totalBytes > 0L) {
                            val fraction =
                                (syncProgress.downloadedBytes.toFloat() / syncProgress.totalBytes.toFloat())
                                    .coerceIn(0f, 1f)
                            LinearProgressIndicator(
                                progress = { fraction },
                                modifier = Modifier.fillMaxWidth().height(3.dp),
                            )
                        } else {
                            LinearProgressIndicator(modifier = Modifier.fillMaxWidth().height(3.dp))
                        }
                        val progressDetail =
                            buildString {
                                append(syncProgress.phase)
                                if (syncProgress.currentTrackTitle.isNotBlank()) {
                                    append(" · ").append(syncProgress.currentTrackTitle)
                                }
                                if (syncProgress.totalBytes > 0L) {
                                    val downMb = syncProgress.downloadedBytes / (1024.0 * 1024.0)
                                    val totalMb = syncProgress.totalBytes / (1024.0 * 1024.0)
                                    append(String.format(" (%.1f / %.1f MB)", downMb, totalMb))
                                }
                            }
                        Text(
                            text = progressDetail,
                            style = MaterialTheme.typography.bodySmall.copy(fontFeatureSettings = "tnum"),
                            color = accent,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.End,
                        ) {
                            TextButton(onClick = onCancelSync) {
                                Text(stringResource(android.R.string.cancel))
                            }
                        }
                    }
                }

                // Calm-by-Default Guardrail: Crimson surface ONLY appears when large prune awaits confirmation
                if (pendingLargePrune != null && !syncProgress.isRunning) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.errorContainer)
                                .border(1.dp, MaterialTheme.colorScheme.error)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        val pct = (pendingLargePrune.ratio * 100.0).toInt().coerceIn(0, 100)
                        Text(
                            text = "安全保护：手机 Music 目录拟清理 ${pendingLargePrune.count} / ${pendingLargePrune.localAudioCount} 首（占比 $pct%），请确认是否执行删除。",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onErrorContainer,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Button(
                                shape = MaterialTheme.shapes.small,
                                onClick = onConfirmLargePrune,
                            ) {
                                Text("确认执行删除")
                            }
                            TextButton(onClick = onDismissLargePrune) {
                                Text("本次跳过")
                            }
                        }
                    }
                }

                Text(
                    text = syncStatus,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )

                if (!hasWritableMusicSafGrant) {
                    Text(
                        text = stringResource(R.string.lbl_usb_saf_grant_hint),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.secondary,
                    )
                }

                HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)

                // 5-Slot Cross-Device Relay Preview List
                Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text(
                        text = stringResource(R.string.lbl_sync_relay_slots_title),
                        style = MaterialTheme.typography.titleSmall,
                        color = accent,
                    )
                    for (slotIdx in 1..5) {
                        val slot = slots.firstOrNull { it.slotIndex == slotIdx }
                        val isActive = activeSlotIndex == slotIdx
                        val populated = slot != null && slot.queueTrackUids.isNotEmpty()
                        val subtitle =
                            MobileUiExperienceLogic.resolveRelaySlotSubtitle(
                                slotCurrentIndex = slot?.currentIndex ?: 0,
                                slotQueueSize = slot?.queueTrackUids?.size ?: 0,
                                resolvedTrackTitle = slotNeedleTitles[slotIdx],
                                rawSceneId = slot?.sceneId,
                                emptyLabel = stringResource(R.string.lbl_slot_empty),
                            )
                        Row(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .background(
                                        if (isActive) accent.copy(alpha = 0.12f)
                                        else MaterialTheme.colorScheme.surfaceContainerLow
                                    )
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                            Text(
                                text = String.format("%02d", slotIdx),
                                style =
                                    MaterialTheme.typography.labelMedium.copy(
                                        fontFamily = FontFamily.Monospace,
                                        fontFeatureSettings = "tnum",
                                    ),
                                color = if (isActive) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text =
                                        if (populated) slot.name
                                        else stringResource(R.string.fmt_queue_slot, slotIdx),
                                    style = MaterialTheme.typography.bodySmall,
                                    fontWeight = FontWeight.SemiBold,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                Text(
                                    text = subtitle,
                                    style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            }
                            if (isActive) {
                                Text(
                                    text = stringResource(R.string.lbl_settings_theme_active),
                                    style = MaterialTheme.typography.labelSmall,
                                    color = accent,
                                )
                            }
                        }
                    }
                }
            } else {
                // ==================== TAB 1: LAST.FM LEDGER & PROTOCOL SPEC ====================
                Column(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(MaterialTheme.colorScheme.surfaceContainerLow)
                            .padding(14.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(
                                text =
                                    if (lastFmState.username.isNotBlank()) "@${lastFmState.username}"
                                    else stringResource(R.string.lbl_lastfm_title),
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.SemiBold,
                            )
                            Text(
                                text =
                                    stringResource(
                                        if (lastFmState.hasValidApiSession) R.string.lbl_lastfm_status_connected
                                        else R.string.lbl_lastfm_status_disconnected
                                    ),
                                style = MaterialTheme.typography.labelSmall,
                                color = if (lastFmState.hasValidApiSession) accent else MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }

                    // 3-Column Tabular Metrics Strip
                    Row(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainer)
                                .padding(vertical = 10.dp, horizontal = 12.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        LastFmMetricCell(
                            label = stringResource(R.string.lbl_lastfm_metric_pending),
                            value = lastFmState.pendingCount.toString(),
                            modifier = Modifier.weight(1f),
                        )
                        LastFmMetricCell(
                            label = stringResource(R.string.lbl_lastfm_metric_loved),
                            value = lastFmState.pendingLoveCount.toString(),
                            modifier = Modifier.weight(1f),
                        )
                        LastFmMetricCell(
                            label = stringResource(R.string.lbl_lastfm_metric_synced),
                            value = lastFmState.syncedPlayCountTotal.toString(),
                            modifier = Modifier.weight(1f),
                        )
                    }

                    if (lastFmState.hasValidApiSession) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Button(
                                onClick = { scope.launch { onSyncLastFmHistory() } },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_sync_now))
                            }
                            OutlinedButton(
                                onClick = onDisconnectLastFm,
                                shape = MaterialTheme.shapes.small,
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_disconnect))
                            }
                        }
                    } else {
                        Button(
                            onClick = { scope.launch { onStartLastFmBrowserAuth(apiKey, sharedSecret) } },
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Text(stringResource(R.string.lbl_lastfm_connect))
                        }
                        if (pairedHost != null) {
                            OutlinedButton(
                                onClick = { scope.launch { onImportLastFmFromPc() } },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.fillMaxWidth(),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_sync_from_pc))
                            }
                        }
                    }

                    if (lastFmState.statusMessage.isNotBlank()) {
                        Text(
                            text = lastFmState.statusMessage,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }

                // Desktop-aligned Protocol Spec Card
                Column(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(MaterialTheme.colorScheme.surfaceContainerLow)
                            .padding(14.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp),
                ) {
                    Text(
                        text = stringResource(R.string.lbl_lastfm_spec_title),
                        style = MaterialTheme.typography.titleSmall,
                        color = accent,
                    )
                    ProtocolSpecRow(
                        title = stringResource(R.string.lbl_lastfm_spec_now_playing_t),
                        detail = stringResource(R.string.lbl_lastfm_spec_now_playing_d),
                    )
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                    ProtocolSpecRow(
                        title = stringResource(R.string.lbl_lastfm_spec_threshold_t),
                        detail = stringResource(R.string.lbl_lastfm_spec_threshold_d),
                    )
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                    ProtocolSpecRow(
                        title = stringResource(R.string.lbl_lastfm_spec_offline_t),
                        detail = stringResource(R.string.lbl_lastfm_spec_offline_d),
                    )
                }

                // Collapsed Advanced Credentials Section
                Row(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(MaterialTheme.colorScheme.surfaceContainerLow)
                            .clickable { showAdvancedLastFm = !showAdvancedLastFm }
                            .padding(horizontal = 14.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        text = stringResource(R.string.lbl_lastfm_config_toggle),
                        style = MaterialTheme.typography.labelLarge,
                        color = MaterialTheme.colorScheme.onSurface,
                    )
                    Icon(
                        painter = painterResource(R.drawable.ic_down_24),
                        contentDescription = null,
                        modifier = Modifier.rotate(if (showAdvancedLastFm) 180f else 0f),
                    )
                }

                if (showAdvancedLastFm) {
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                text = stringResource(R.string.lbl_lastfm_api_enable),
                                style = MaterialTheme.typography.bodyMedium,
                                modifier = Modifier.weight(1f),
                            )
                            Switch(
                                checked = apiEnabled,
                                onCheckedChange = { checked ->
                                    apiEnabled = checked
                                    onUpdateLastFmPreferences(checked, broadcastEnabled)
                                },
                            )
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                text = stringResource(R.string.lbl_lastfm_broadcast_enable),
                                style = MaterialTheme.typography.bodyMedium,
                                modifier = Modifier.weight(1f),
                            )
                            Switch(
                                checked = broadcastEnabled,
                                onCheckedChange = { checked ->
                                    broadcastEnabled = checked
                                    onUpdateLastFmPreferences(apiEnabled, checked)
                                },
                            )
                        }
                        Text(
                            text = stringResource(R.string.lbl_lastfm_advanced),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        OutlinedTextField(
                            value = apiKey,
                            onValueChange = { apiKey = it },
                            label = { Text(stringResource(R.string.lbl_lastfm_api_key)) },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        OutlinedTextField(
                            value = sharedSecret,
                            onValueChange = { sharedSecret = it },
                            label = { Text(stringResource(R.string.lbl_lastfm_shared_secret)) },
                            singleLine = true,
                            visualTransformation = PasswordVisualTransformation(),
                            modifier = Modifier.fillMaxWidth(),
                        )
                        OutlinedTextField(
                            value = username,
                            onValueChange = { username = it },
                            label = { Text(stringResource(R.string.lbl_lastfm_username)) },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth(),
                        )
                        OutlinedTextField(
                            value = password,
                            onValueChange = { password = it },
                            label = { Text(stringResource(R.string.lbl_lastfm_password)) },
                            singleLine = true,
                            visualTransformation = PasswordVisualTransformation(),
                            modifier = Modifier.fillMaxWidth(),
                        )
                        OutlinedTextField(
                            value = sessionKey,
                            onValueChange = { sessionKey = it },
                            label = { Text(stringResource(R.string.lbl_lastfm_session_key)) },
                            singleLine = true,
                            visualTransformation = PasswordVisualTransformation(),
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            OutlinedButton(
                                onClick = {
                                    scope.launch {
                                        onAuthLastFm(apiKey, sharedSecret, username, password)
                                    }
                                },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_auth))
                            }
                            OutlinedButton(
                                onClick = {
                                    onSaveLastFm(apiEnabled, broadcastEnabled, apiKey, sharedSecret, username, sessionKey)
                                },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_save))
                            }
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            OutlinedButton(
                                onClick = { scope.launch { onStartFallbackTokenBrowserAuth(apiKey, sharedSecret) } },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_browser_auth))
                            }
                            OutlinedButton(
                                onClick = { scope.launch { onCompleteLastFmBrowserAuth(apiKey, sharedSecret) } },
                                shape = MaterialTheme.shapes.small,
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(stringResource(R.string.lbl_lastfm_complete_auth))
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun LastFmMetricCell(
    label: String,
    value: String,
    modifier: Modifier = Modifier,
) {
    Column(modifier = modifier, verticalArrangement = Arrangement.spacedBy(2.dp)) {
        Text(
            text = value,
            style =
                MaterialTheme.typography.titleMedium.copy(
                    fontFamily = FontFamily.Monospace,
                    fontFeatureSettings = "tnum",
                ),
            fontWeight = FontWeight.SemiBold,
            color = MaterialTheme.colorScheme.onSurface,
        )
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

@Composable
private fun ProtocolSpecRow(
    title: String,
    detail: String,
) {
    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
        Text(
            text = title,
            style = MaterialTheme.typography.bodySmall,
            fontWeight = FontWeight.SemiBold,
            color = MaterialTheme.colorScheme.onSurface,
        )
        Text(
            text = detail,
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

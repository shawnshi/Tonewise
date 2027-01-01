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
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxHeight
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
import androidx.compose.ui.draw.clip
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
                val pairedHosts by lanSyncRepository.pairedHosts.collectAsStateWithLifecycle()
                val deviceProfile by lanSyncRepository.deviceProfile.collectAsStateWithLifecycle()
                val deviceProfileLoading by lanSyncRepository.deviceProfileLoading.collectAsStateWithLifecycle()
                val deviceConfigMessage by lanSyncRepository.deviceConfigMessage.collectAsStateWithLifecycle()
                val remoteCatalog by lanSyncRepository.remoteCatalog.collectAsStateWithLifecycle()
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
                        pairedHosts = pairedHosts,
                        deviceProfile = deviceProfile,
                        deviceProfileLoading = deviceProfileLoading,
                        deviceConfigMessage = deviceConfigMessage,
                        remoteCatalog = remoteCatalog,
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
                        onSelectPairedHost = { hostKey -> lanSyncRepository.selectPairedHost(hostKey) },
                        onUnpairHost = { hostKey -> lanSyncRepository.unpairHost(hostKey) },
                        onRefreshDeviceProfile = { lanSyncRepository.refreshDeviceProfile() },
                        onUpdateDevicePolicy = { policy -> lanSyncRepository.updateRemoteDevicePolicy(policy) },
                        onLoadRemoteCatalog = { kind -> lanSyncRepository.loadRemoteCatalog(kind) },
                        onAddRemoteOutboxItem = { kind, entry -> lanSyncRepository.addRemoteOutboxItem(kind, entry) },
                        onRemoveRemoteOutboxItem = { id -> lanSyncRepository.removeRemoteOutboxItem(id) },
                        onClearRemoteOutbox = { lanSyncRepository.clearRemoteOutbox() },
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
    pairedHosts: List<PairedHostInfo>,
    deviceProfile: DeviceProfileResponse?,
    deviceProfileLoading: Boolean,
    deviceConfigMessage: String,
    remoteCatalog: Map<String, List<CatalogEntryDto>>,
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
    onSelectPairedHost: (String) -> Unit,
    onUnpairHost: (String?) -> Unit,
    onRefreshDeviceProfile: suspend () -> Unit,
    onUpdateDevicePolicy: suspend (DeviceSyncPolicyDto) -> Boolean,
    onLoadRemoteCatalog: suspend (String) -> Unit,
    onAddRemoteOutboxItem: suspend (String, CatalogEntryDto) -> Boolean,
    onRemoveRemoteOutboxItem: suspend (String) -> Boolean,
    onClearRemoteOutbox: suspend () -> Boolean,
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
    var showUnpairConfirmTarget by remember { mutableStateOf<PairedHostInfo?>(null) }
    var showMirrorPruneConfirm by remember { mutableStateOf(false) }
    var showCatalogBrowser by remember { mutableStateOf(false) }
    var selectedCatalogTab by remember { mutableStateOf("playlists") }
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
    LaunchedEffect(pairedHost?.baseUrl, pairedHost?.token) {
        if (pairedHost != null) {
            onRefreshDeviceProfile()
        }
    }
    LaunchedEffect(showCatalogBrowser, selectedCatalogTab, pairedHost?.baseUrl) {
        if (showCatalogBrowser && pairedHost != null) {
            onLoadRemoteCatalog(selectedCatalogTab)
        }
    }

    if (showUnpairConfirmTarget != null) {
        val target = showUnpairConfirmTarget!!
        AlertDialog(
            onDismissRequest = { showUnpairConfirmTarget = null },
            title = { Text(stringResource(R.string.lbl_lan_sync_unpair)) },
            text = { Text(target.hostName.ifBlank { target.baseUrl }) },
            confirmButton = {
                TextButton(
                    onClick = {
                        showUnpairConfirmTarget = null
                        onUnpairHost(LwwMutationStore.hostKeyFor(target))
                    }
                ) {
                    Text(stringResource(android.R.string.ok))
                }
            },
            dismissButton = {
                TextButton(onClick = { showUnpairConfirmTarget = null }) {
                    Text(stringResource(android.R.string.cancel))
                }
            },
        )
    }

    if (showMirrorPruneConfirm && deviceProfile != null) {
        val nextPolicy = deviceProfile.syncPolicy.copy(mirrorPruneEnabled = true)
        AlertDialog(
            onDismissRequest = { showMirrorPruneConfirm = false },
            title = { Text(stringResource(R.string.lbl_sync_mirror_prune)) },
            text = {
                Text(
                    stringResource(
                        if (nextPolicy.pruneScope.equals("managed_only", ignoreCase = true)) {
                            R.string.lbl_sync_mirror_prune_confirm_managed
                        } else {
                            R.string.lbl_sync_mirror_prune_confirm_all
                        }
                    )
                )
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        showMirrorPruneConfirm = false
                        scope.launch { onUpdateDevicePolicy(nextPolicy) }
                    }
                ) {
                    Text(stringResource(android.R.string.ok))
                }
            },
            dismissButton = {
                TextButton(onClick = { showMirrorPruneConfirm = false }) {
                    Text(stringResource(android.R.string.cancel))
                }
            },
        )
    }

    Surface(
        modifier = Modifier.fillMaxWidth(),
        color = MaterialTheme.colorScheme.surface,
        tonalElevation = 0.dp,
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Box(
                modifier =
                    Modifier.fillMaxWidth()
                        .height(2.dp)
                        .background(MaterialTheme.colorScheme.primary)
            )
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
                        .height(IntrinsicSize.Min)
                        .clip(MaterialTheme.shapes.small)
                        .background(MaterialTheme.colorScheme.surfaceContainerLow),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(
                    modifier =
                        Modifier.width(3.dp)
                            .fillMaxHeight()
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

            // Dual-Tab Segmented Switcher (borderless tonal track, 48dp touch height)
            val tabs =
                listOf(
                    stringResource(R.string.lbl_sync_tab_direct),
                    stringResource(R.string.lbl_sync_tab_lastfm),
                )
            Row(
                modifier =
                    Modifier.fillMaxWidth()
                        .clip(MaterialTheme.shapes.small)
                        .background(MaterialTheme.colorScheme.surfaceContainer),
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
                // ==================== TAB 0: NEAR-FIELD LAN & USB + PER-DEVICE SETTINGS & QUEUE + 5 RELAY SLOTS ====================
                val effectivePairedHosts =
                    if (pairedHosts.isNotEmpty()) pairedHosts
                    else listOfNotNull(pairedHost)
                if (effectivePairedHosts.isNotEmpty()) {
                    Column(
                        modifier = Modifier.fillMaxWidth(),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        for (host in effectivePairedHosts) {
                            val hostKey = LwwMutationStore.hostKeyFor(host)
                            val isActiveHost =
                                pairedHost != null &&
                                    LwwMutationStore.hostKeyFor(pairedHost).equals(hostKey, ignoreCase = true)
                            Row(
                                modifier =
                                    Modifier.fillMaxWidth()
                                        .height(IntrinsicSize.Min)
                                        .clip(MaterialTheme.shapes.small)
                                        .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                        .clickable {
                                            if (!isActiveHost) {
                                                haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                onSelectPairedHost(hostKey)
                                            }
                                        },
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Box(
                                    modifier =
                                        Modifier.width(3.dp)
                                            .fillMaxHeight()
                                            .background(if (isActiveHost) accent else Color.Transparent)
                                )
                                Column(
                                    modifier = Modifier.weight(1f).padding(12.dp),
                                    verticalArrangement = Arrangement.spacedBy(6.dp),
                                ) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                    ) {
                                        Column(modifier = Modifier.weight(1f)) {
                                            Row(
                                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                                                verticalAlignment = Alignment.CenterVertically,
                                            ) {
                                                Text(
                                                    text = host.hostName.ifBlank { host.baseUrl },
                                                    style = MaterialTheme.typography.bodyMedium,
                                                    fontWeight = FontWeight.SemiBold,
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis,
                                                )
                                                if (isActiveHost) {
                                                    Text(
                                                        text = stringResource(R.string.lbl_sync_active_host),
                                                        style = MaterialTheme.typography.labelSmall,
                                                        fontFamily = FontFamily.Monospace,
                                                        color = accent,
                                                    )
                                                }
                                            }
                                            Text(
                                                text = host.baseUrl,
                                                style = MaterialTheme.typography.bodySmall.copy(fontFeatureSettings = "tnum"),
                                                fontFamily = FontFamily.Monospace,
                                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                            )
                                        }
                                        if (isActiveHost) {
                                            Button(
                                                enabled = !syncProgress.isRunning,
                                                shape = MaterialTheme.shapes.small,
                                                onClick = { onSyncUrl(host.baseUrl) },
                                            ) {
                                                Text(stringResource(R.string.lbl_sync_now), maxLines = 1, softWrap = false)
                                            }
                                        }
                                    }
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically,
                                    ) {
                                        Text(
                                            text =
                                                if (isActiveHost && deviceProfile?.syncPolicy?.mirrorPruneEnabled == true) {
                                                    stringResource(R.string.lbl_sync_mirror_prune)
                                                } else {
                                                    stringResource(R.string.lbl_sync_prune_calm)
                                                },
                                            style = MaterialTheme.typography.labelSmall,
                                            color =
                                                if (isActiveHost && deviceProfile?.syncPolicy?.mirrorPruneEnabled == true) {
                                                    MaterialTheme.colorScheme.error
                                                } else {
                                                    MaterialTheme.colorScheme.onSurfaceVariant
                                                },
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        Row(horizontalArrangement = Arrangement.spacedBy(2.dp)) {
                                            TextButton(onClick = { showRepairPanel = !showRepairPanel }) {
                                                Text(stringResource(R.string.lbl_sync_pair_new_pc), maxLines = 1, softWrap = false)
                                            }
                                            TextButton(
                                                enabled = !syncProgress.isRunning,
                                                onClick = { showUnpairConfirmTarget = host },
                                            ) {
                                                Text(stringResource(R.string.lbl_lan_sync_unpair), maxLines = 1, softWrap = false)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Per-Device Sync Settings Plane (borderless tonal surface, scoped to THIS phone)
                if (pairedHost != null) {
                    val activePolicy = deviceProfile?.syncPolicy ?: DeviceSyncPolicyDto()
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .clip(MaterialTheme.shapes.small)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = stringResource(R.string.lbl_sync_device_settings_title),
                                    style = MaterialTheme.typography.titleSmall,
                                    color = accent,
                                )
                                Text(
                                    text =
                                        if (deviceProfile?.hasCustomPolicy == true) {
                                            stringResource(R.string.lbl_sync_device_policy_custom)
                                        } else {
                                            stringResource(R.string.lbl_sync_device_policy_inherited)
                                        },
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            SyncActionChip(
                                label = stringResource(R.string.lbl_sync_refresh),
                                active = false,
                                enabled = !deviceProfileLoading,
                                onClick = { scope.launch { onRefreshDeviceProfile() } },
                            )
                        }

                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))

                        ZuneSyncToggleRow(
                            title = stringResource(R.string.lbl_sync_usb_auto_sync),
                            checked = activePolicy.usbAutoSyncEnabled,
                            enabled = !deviceProfileLoading,
                            onToggle = { enabled ->
                                scope.launch {
                                    onUpdateDevicePolicy(activePolicy.copy(usbAutoSyncEnabled = enabled))
                                }
                            },
                        )

                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))

                        ZuneSyncToggleRow(
                            title = stringResource(R.string.lbl_sync_mirror_prune),
                            checked = activePolicy.mirrorPruneEnabled,
                            enabled = !deviceProfileLoading,
                            isDanger = activePolicy.mirrorPruneEnabled,
                            onToggle = { enabled ->
                                if (enabled && deviceProfile != null) {
                                    showMirrorPruneConfirm = true
                                } else {
                                    scope.launch {
                                        onUpdateDevicePolicy(activePolicy.copy(mirrorPruneEnabled = false))
                                    }
                                }
                            },
                        )

                        if (activePolicy.mirrorPruneEnabled) {
                            Row(
                                modifier =
                                    Modifier.fillMaxWidth()
                                        .height(IntrinsicSize.Min)
                                        .clip(MaterialTheme.shapes.small)
                                        .background(MaterialTheme.colorScheme.errorContainer.copy(alpha = 0.45f)),
                            ) {
                                Box(
                                    modifier =
                                        Modifier.width(3.dp)
                                            .fillMaxHeight()
                                            .background(MaterialTheme.colorScheme.error)
                                )
                                Column(
                                    modifier = Modifier.weight(1f).padding(horizontal = 12.dp, vertical = 6.dp),
                                    verticalArrangement = Arrangement.spacedBy(2.dp),
                                ) {
                                    ZuneSyncToggleRow(
                                        title = stringResource(R.string.lbl_sync_prune_scope_all),
                                        checked = !activePolicy.pruneScope.equals("managed_only", ignoreCase = true),
                                        enabled = !deviceProfileLoading,
                                        isDanger = true,
                                        onToggle = { allMusic ->
                                            scope.launch {
                                                onUpdateDevicePolicy(
                                                    activePolicy.copy(
                                                        pruneScope = if (allMusic) "music_folder_all" else "managed_only"
                                                    )
                                                )
                                            }
                                        },
                                    )
                                    HorizontalDivider(color = MaterialTheme.colorScheme.error.copy(alpha = 0.2f))
                                    ZuneSyncToggleRow(
                                        title = stringResource(R.string.lbl_sync_adb_foreign_fallback),
                                        checked = activePolicy.allowAdbForeignDeleteFallback,
                                        enabled = !deviceProfileLoading,
                                        isDanger = true,
                                        onToggle = { allow ->
                                            scope.launch {
                                                onUpdateDevicePolicy(
                                                    activePolicy.copy(allowAdbForeignDeleteFallback = allow)
                                                )
                                            }
                                        },
                                    )
                                }
                            }
                        }

                        if (deviceConfigMessage.isNotBlank()) {
                            Text(
                                text = deviceConfigMessage,
                                style = MaterialTheme.typography.labelSmall,
                                color = accent,
                            )
                        }
                    }

                    // Per-Device Sync Queue Plane (borderless tonal surface; Own items editable)
                    val profileItems = deviceProfile?.outboxItems.orEmpty()
                    val summary = deviceProfile?.summary
                    Column(
                        modifier =
                            Modifier.fillMaxWidth()
                                .clip(MaterialTheme.shapes.small)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = stringResource(R.string.lbl_sync_device_queue_title),
                                    style = MaterialTheme.typography.titleSmall,
                                    color = accent,
                                )
                                if (summary != null) {
                                    val mb = summary.totalBytes / (1024.0 * 1024.0)
                                    Text(
                                        text = String.format("%d 项 · %d 首 · %.1f MB", summary.itemCount, summary.trackCount, mb),
                                        style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                        fontFamily = FontFamily.Monospace,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                            }
                            Row(
                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                SyncActionChip(
                                    label = stringResource(R.string.lbl_sync_queue_subscribe_pc),
                                    active = showCatalogBrowser,
                                    onClick = { showCatalogBrowser = !showCatalogBrowser },
                                )
                                if (profileItems.any { it.deviceId != "*" }) {
                                    Text(
                                        text = stringResource(R.string.lbl_sync_queue_clear_own),
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.SemiBold,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 1,
                                        softWrap = false,
                                        modifier =
                                            Modifier.clickable { scope.launch { onClearRemoteOutbox() } }
                                                .padding(horizontal = 4.dp, vertical = 6.dp),
                                    )
                                }
                            }
                        }

                        if (profileItems.isEmpty()) {
                            Text(
                                text = stringResource(R.string.lbl_sync_queue_empty),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        } else {
                            Column(modifier = Modifier.fillMaxWidth()) {
                                profileItems.forEachIndexed { idx, item ->
                                    if (idx > 0) {
                                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))
                                    }
                                    val isShared = item.deviceId == "*"
                                    val kindText =
                                        when (item.kind.lowercase()) {
                                            "playlist" -> stringResource(R.string.lbl_sync_catalog_playlists)
                                            "artist" -> stringResource(R.string.lbl_sync_catalog_artists)
                                            "album" -> stringResource(R.string.lbl_sync_catalog_albums)
                                            "genre" -> stringResource(R.string.lbl_sync_catalog_genres)
                                            else -> stringResource(R.string.lbl_sync_kind_track)
                                        }
                                    Row(
                                        modifier =
                                            Modifier.fillMaxWidth()
                                                .defaultMinSize(minHeight = 44.dp)
                                                .padding(vertical = 6.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                    ) {
                                        Text(
                                            text = kindText,
                                            style = MaterialTheme.typography.labelSmall,
                                            fontFamily = FontFamily.Monospace,
                                            color = accent,
                                        )
                                        Text(
                                            text = item.displayName.ifBlank { item.targetKey },
                                            style = MaterialTheme.typography.bodySmall,
                                            fontWeight = FontWeight.Medium,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                            modifier = Modifier.weight(1f),
                                        )
                                        Text(
                                            text =
                                                stringResource(
                                                    if (isShared) R.string.lbl_sync_queue_scope_shared
                                                    else R.string.lbl_sync_queue_scope_own
                                                ),
                                            style = MaterialTheme.typography.labelSmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        )
                                        if (!isShared) {
                                            Text(
                                                text = stringResource(R.string.lbl_sync_remove),
                                                style = MaterialTheme.typography.labelSmall,
                                                fontWeight = FontWeight.SemiBold,
                                                color = accent,
                                                maxLines = 1,
                                                modifier =
                                                    Modifier.clickable {
                                                            scope.launch { onRemoveRemoteOutboxItem(item.id) }
                                                        }
                                                        .padding(horizontal = 6.dp, vertical = 4.dp),
                                            )
                                        }
                                    }
                                }
                            }
                        }

                        if (showCatalogBrowser) {
                            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
                            val catTabs =
                                listOf(
                                    "playlists" to stringResource(R.string.lbl_sync_catalog_playlists),
                                    "artists" to stringResource(R.string.lbl_sync_catalog_artists),
                                    "albums" to stringResource(R.string.lbl_sync_catalog_albums),
                                    "genres" to stringResource(R.string.lbl_sync_catalog_genres),
                                )
                            Row(
                                modifier =
                                    Modifier.fillMaxWidth()
                                        .clip(MaterialTheme.shapes.small)
                                        .background(MaterialTheme.colorScheme.surfaceContainer),
                            ) {
                                catTabs.forEach { (kindKey, label) ->
                                    val selected = selectedCatalogTab == kindKey
                                    Box(
                                        modifier =
                                            Modifier.weight(1f)
                                                .defaultMinSize(minHeight = 40.dp)
                                                .background(if (selected) MaterialTheme.colorScheme.primary else Color.Transparent)
                                                .clickable { selectedCatalogTab = kindKey }
                                                .padding(horizontal = 4.dp, vertical = 6.dp),
                                        contentAlignment = Alignment.Center,
                                    ) {
                                        Text(
                                            text = label,
                                            style = MaterialTheme.typography.labelMedium,
                                            color =
                                                if (selected) MaterialTheme.colorScheme.onPrimary
                                                else MaterialTheme.colorScheme.onSurfaceVariant,
                                            maxLines = 1,
                                        )
                                    }
                                }
                            }
                            val entries = remoteCatalog[selectedCatalogTab].orEmpty().take(30)
                            val queuedKeys =
                                profileItems
                                    .filter {
                                        val normKind =
                                            when (it.kind.lowercase()) {
                                                "playlist" -> "playlists"
                                                "artist" -> "artists"
                                                "album" -> "albums"
                                                "genre" -> "genres"
                                                else -> it.kind.lowercase()
                                            }
                                        normKind == selectedCatalogTab
                                    }
                                    .map { it.targetKey.lowercase() }
                                    .toSet()
                            if (entries.isEmpty()) {
                                Text(
                                    text = stringResource(R.string.lbl_sync_catalog_empty),
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            } else {
                                Column(modifier = Modifier.fillMaxWidth()) {
                                    entries.forEachIndexed { idx, entry ->
                                        if (idx > 0) {
                                            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))
                                        }
                                        val alreadyQueued = entry.key.lowercase() in queuedKeys
                                        Row(
                                            modifier =
                                                Modifier.fillMaxWidth()
                                                    .defaultMinSize(minHeight = 46.dp)
                                                    .padding(vertical = 6.dp),
                                            verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        ) {
                                            Column(modifier = Modifier.weight(1f)) {
                                                Text(
                                                    text = entry.name,
                                                    style = MaterialTheme.typography.bodySmall,
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis,
                                                )
                                                val sizeMb = entry.totalBytes / (1024.0 * 1024.0)
                                                Text(
                                                    text = String.format("%d 首 · %.1f MB", entry.trackCount, sizeMb),
                                                    style = MaterialTheme.typography.labelSmall.copy(fontFeatureSettings = "tnum"),
                                                    fontFamily = FontFamily.Monospace,
                                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                )
                                            }
                                            SyncActionChip(
                                                label =
                                                    stringResource(
                                                        if (alreadyQueued) R.string.lbl_sync_catalog_added
                                                        else R.string.lbl_sync_catalog_add
                                                    ),
                                                active = alreadyQueued,
                                                enabled = !alreadyQueued,
                                                onClick = {
                                                    scope.launch { onAddRemoteOutboxItem(selectedCatalogTab, entry) }
                                                },
                                            )
                                        }
                                    }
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
                                .clip(MaterialTheme.shapes.small)
                                .background(MaterialTheme.colorScheme.surfaceContainerLow)
                                .padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        ZuneSyncToggleRow(
                            title = stringResource(R.string.lbl_lastfm_api_enable),
                            checked = apiEnabled,
                            onToggle = { checked ->
                                apiEnabled = checked
                                onUpdateLastFmPreferences(checked, broadcastEnabled)
                            },
                        )
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f))
                        ZuneSyncToggleRow(
                            title = stringResource(R.string.lbl_lastfm_broadcast_enable),
                            checked = broadcastEnabled,
                            onToggle = { checked ->
                                broadcastEnabled = checked
                                onUpdateLastFmPreferences(apiEnabled, checked)
                            },
                        )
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

@Composable
private fun ZuneSyncToggleRow(
    title: String,
    checked: Boolean,
    enabled: Boolean = true,
    isDanger: Boolean = false,
    onToggle: (Boolean) -> Unit,
) {
    val accent = if (isDanger) MaterialTheme.colorScheme.error else LocalTonewiseAccentInk.current
    val haptics = LocalHapticFeedback.current
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .defaultMinSize(minHeight = 46.dp)
                .clickable(enabled = enabled) {
                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onToggle(!checked)
                }
                .padding(vertical = 6.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = title,
            style = MaterialTheme.typography.bodySmall,
            color = if (isDanger) MaterialTheme.colorScheme.onErrorContainer else MaterialTheme.colorScheme.onSurface,
            modifier = Modifier.weight(1f).padding(end = 10.dp),
        )
        Box(
            modifier =
                Modifier.clip(MaterialTheme.shapes.small)
                    .background(
                        if (checked) accent.copy(alpha = 0.16f)
                        else MaterialTheme.colorScheme.surfaceContainerHigh
                    )
                    .padding(horizontal = 10.dp, vertical = 4.dp),
            contentAlignment = Alignment.Center,
        ) {
            Text(
                text = stringResource(if (checked) R.string.lbl_sync_toggle_on else R.string.lbl_sync_toggle_off),
                style = MaterialTheme.typography.labelSmall,
                fontFamily = FontFamily.Monospace,
                fontWeight = FontWeight.Bold,
                color = if (checked) accent else MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun SyncActionChip(
    label: String,
    active: Boolean,
    enabled: Boolean = true,
    onClick: () -> Unit,
) {
    val accent = LocalTonewiseAccentInk.current
    val haptics = LocalHapticFeedback.current
    Box(
        modifier =
            Modifier.clip(MaterialTheme.shapes.small)
                .background(
                    if (active) accent.copy(alpha = 0.14f)
                    else MaterialTheme.colorScheme.surfaceContainer
                )
                .clickable(enabled = enabled) {
                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onClick()
                }
                .padding(horizontal = 10.dp, vertical = 6.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal,
            color = if (active) accent else MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
            softWrap = false,
        )
    }
}

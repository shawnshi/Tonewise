/*
 * Copyright (c) 2026 Tonewise Project
 * LwwMutationStore.kt is part of Tonewise.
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

import android.content.Context
import android.os.Build
import android.os.Looper
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import org.oxycblt.musikr.core.TonewiseCore

/**
 * Room-backed store for LWW metadata overrides, pending out-of-band tag mutations,
 * LAN pairing metadata, scene ordering, and M3U8 3-way merge baselines.
 */
internal class LwwMutationStore(
    private val syncDbProvider: () -> TonewiseSyncDatabase,
    private val appContextProvider: (() -> Context)? = null,
) {
    data class OverrideRecord(val value: String, val updatedAtMs: Long)

    private val syncDb: TonewiseSyncDatabase
        get() = syncDbProvider()

    private val dbDispatcher =
        Executors.newSingleThreadExecutor { runnable ->
                Thread(runnable, "Tonewise-LwwStoreDb").apply { isDaemon = true }
            }
            .asCoroutineDispatcher()
    private val ioScope = CoroutineScope(SupervisorJob() + dbDispatcher)

    private val lock = Any()
    private val loadLock = Any()
    private val pendingMutationsList = mutableListOf<TagMutationRecord>()
    private val lwwOverrides = ConcurrentHashMap<String, OverrideRecord>()

    @Volatile private var loaded = false
    @Volatile private var cachedSceneOrderIds: List<String>? = null
    @Volatile private var cachedPairedHost: PairedHostInfo? = null
    @Volatile private var cachedPairedHosts: List<PairedHostInfo> = emptyList()
    @Volatile private var pairedHostLoaded = false
    @Volatile private var cachedStableDeviceId: String? = null

    @Volatile
    var lwwVersion: Long = 0L
        private set

    private val _pendingMutationCount = MutableStateFlow(0)
    val pendingMutationCount: StateFlow<Int>
        get() = _pendingMutationCount

    private fun isMainThread(): Boolean {
        val mainLooper = runCatching { Looper.getMainLooper() }.getOrNull() ?: return false
        return mainLooper.thread === Thread.currentThread()
    }

    fun warmUpAsync(context: Context? = null) {
        ioScope.launch { ensureLoadedOnBackground(context) }
    }

    fun ensureLoadedOnBackground(context: Context? = null) {
        if (loaded) return
        if (isMainThread()) {
            warmUpAsync(context)
            return
        }
        synchronized(loadLock) {
            if (loaded) return
            val ctx = context ?: appContextProvider?.invoke()
            if (ctx != null) {
                syncDb.ensureLegacyMigrated(ctx)
            }
            val dbOverrides = loadLwwOverridesFromDb()
            val dbPending = loadPendingMutationsFromDb()
            val loadedSceneOrder =
                if (cachedSceneOrderIds == null) readSceneOrderIdsFromDb() else null
            var loadedPairedHosts: List<PairedHostInfo> = emptyList()
            var loadedPairedHost: PairedHostInfo? = null
            if (!pairedHostLoaded) {
                loadedPairedHosts = loadPairedHostsFromDb()
                loadedPairedHost = resolveActiveHostFromDb(loadedPairedHosts)
            }
            if (cachedStableDeviceId == null) {
                cachedStableDeviceId = runCatching { getOrCreateStableDeviceId() }.getOrNull()
            }

            synchronized(lock) {
                var addedOverrides = false
                for ((k, rec) in dbOverrides) {
                    val prev = lwwOverrides[k]
                    if (prev == null || rec.updatedAtMs > prev.updatedAtMs) {
                        lwwOverrides[k] = rec
                        addedOverrides = true
                    }
                }
                if (addedOverrides) {
                    lwwVersion += 1
                }
                val inMemoryKeys = pendingMutationsList.mapTo(HashSet()) { it.trackUid to it.field }
                for (item in dbPending) {
                    if ((item.trackUid to item.field) !in inMemoryKeys) {
                        pendingMutationsList.add(item)
                    }
                }
                _pendingMutationCount.value = pendingMutationsList.size
            }
            if (loadedSceneOrder != null && cachedSceneOrderIds == null) {
                cachedSceneOrderIds = loadedSceneOrder
            }
            if (!pairedHostLoaded) {
                cachedPairedHosts = loadedPairedHosts
                cachedPairedHost = loadedPairedHost
                pairedHostLoaded = true
            }
            loaded = true
        }
    }

    fun reloadTrackOverridesFromDb(uid: String) {
        if (!loaded) {
            ensureLoadedOnBackground()
        }
        val rows = syncDb.lwwMutationDao().getOverridesForUid(uid)
        if (rows.isEmpty()) return
        synchronized(lock) {
            for (row in rows) {
                val key = overrideKey(row.trackUid, row.field)
                val prev = lwwOverrides[key]
                if (prev == null || row.updatedAtMs >= prev.updatedAtMs) {
                    lwwOverrides[key] = OverrideRecord(row.value, row.updatedAtMs)
                }
            }
            lwwVersion += 1
        }
    }

    fun getLwwOverride(uid: String, field: String): String? {
        if (!loaded) {
            if (isMainThread()) warmUpAsync() else ensureLoadedOnBackground()
        }
        return lwwOverrides[overrideKey(uid, field)]?.value
    }

    fun setLwwOverrideInMemory(
        uid: String,
        field: String,
        value: String,
        updatedAtMs: Long = System.currentTimeMillis(),
    ) {
        lwwOverrides[overrideKey(uid, field)] = OverrideRecord(value, updatedAtMs)
    }

    fun hasPendingMutation(uid: String, field: String): Boolean {
        if (!loaded && !isMainThread()) {
            ensureLoadedOnBackground()
        }
        return synchronized(lock) {
            pendingMutationsList.any {
                it.trackUid == uid && it.field.equals(field, ignoreCase = true)
            }
        }
    }

    fun evictStaleOverridesForTrack(uid: String, syncedMtimeMs: Long): Int {
        if (uid.isBlank() || syncedMtimeMs <= 0L) return 0
        if (!loaded && !isMainThread()) {
            ensureLoadedOnBackground()
        }
        val prefix = "$uid||"
        val toEvict = ArrayList<String>()
        synchronized(lock) {
            val pendingFields =
                pendingMutationsList
                    .asSequence()
                    .filter { it.trackUid == uid }
                    .map { it.field.lowercase() }
                    .toHashSet()
            for ((k, rec) in lwwOverrides) {
                if (!k.startsWith(prefix)) continue
                val field = k.substring(prefix.length)
                if (field.lowercase() in pendingFields) continue
                if (rec.updatedAtMs < syncedMtimeMs) {
                    toEvict.add(field)
                }
            }
            if (toEvict.isNotEmpty()) {
                for (field in toEvict) {
                    lwwOverrides.remove(overrideKey(uid, field))
                }
                lwwVersion += 1
            }
        }
        if (toEvict.isNotEmpty()) {
            ioScope.launch {
                val dao = syncDb.lwwMutationDao()
                syncDb.runInTransaction {
                    for (field in toEvict) {
                        dao.deleteOverride(uid, field)
                    }
                }
            }
        }
        return toEvict.size
    }

    fun recordPendingMutation(
        uid: String,
        field: String,
        value: String,
        updatedAtMs: Long,
        deviceId: String,
    ) {
        setLwwOverrideInMemory(uid, field, value, updatedAtMs)
        val count =
            synchronized(lock) {
                pendingMutationsList.removeAll { it.trackUid == uid && it.field == field }
                pendingMutationsList.add(
                    TagMutationRecord(
                        trackUid = uid,
                        field = field,
                        value = value,
                        updatedAtMs = updatedAtMs,
                        deviceId = deviceId,
                    )
                )
                lwwVersion += 1
                pendingMutationsList.size
            }
        _pendingMutationCount.value = count
    }

    fun persistMutationEntities(
        overrideEntity: LwwOverrideEntity,
        mutationEntity: PendingTagMutationEntity,
    ) {
        ioScope.launch {
            syncDb.runInTransaction {
                val dao = syncDb.lwwMutationDao()
                val effectiveOverride =
                    if (overrideEntity.audioFrameBlake3Hex.length == 64) {
                        overrideEntity
                    } else {
                        val existingFp =
                            dao.getOverridesForUid(overrideEntity.trackUid)
                                .firstOrNull { it.audioFrameBlake3Hex.length == 64 }
                                ?.audioFrameBlake3Hex
                                .orEmpty()
                        if (existingFp.isNotEmpty()) overrideEntity.copy(audioFrameBlake3Hex = existingFp) else overrideEntity
                    }
                dao.upsertOverride(effectiveOverride)
                dao.upsertPendingMutation(mutationEntity)
            }
        }
    }

    fun snapshotPendingMutations(): List<TagMutationRecord> {
        if (!loaded && !isMainThread()) {
            ensureLoadedOnBackground()
        }
        return synchronized(lock) { pendingMutationsList.toList() }
    }

    fun removeSyncedMutations(synced: List<TagMutationRecord>) {
        if (synced.isEmpty()) return
        val snapshot: List<TagMutationRecord>
        val remaining: Int
        synchronized(lock) {
            pendingMutationsList.removeAll(synced.toSet())
            snapshot = pendingMutationsList.toList()
            remaining = snapshot.size
        }
        _pendingMutationCount.value = remaining
        ioScope.launch { writePendingMutationsSnapshotToDb(snapshot) }
    }

    fun loadPairedHost(): PairedHostInfo? {
        if (isMainThread()) {
            warmUpAsync()
            return cachedPairedHost
        }
        val hosts = loadPairedHostsFromDb()
        return resolveActiveHostFromDb(hosts).also {
            cachedPairedHosts = hosts
            cachedPairedHost = it
            pairedHostLoaded = true
        }
    }

    fun loadPairedHosts(): List<PairedHostInfo> {
        if (isMainThread()) {
            warmUpAsync()
            return cachedPairedHosts
        }
        return loadPairedHostsFromDb().also {
            cachedPairedHosts = it
            cachedPairedHost = resolveActiveHostFromDb(it)
            pairedHostLoaded = true
        }
    }

    private fun loadPairedHostsFromDb(): List<PairedHostInfo> {
        val kv = syncDb.syncKvDao()
        val rawList = kv.getValue(KEY_PAIRED_HOSTS_JSON)
        if (!rawList.isNullOrBlank()) {
            val decoded = decodePairedHostsJson(rawList) { SecretBox.decrypt(it) }
            if (decoded.isNotEmpty()) {
                return decoded
            }
        }
        val legacy = loadLegacyPairedHostFromDb() ?: return emptyList()
        return listOf(legacy)
    }

    private fun resolveActiveHostFromDb(hosts: List<PairedHostInfo>): PairedHostInfo? {
        if (hosts.isEmpty()) return null
        val activeKey = syncDb.syncKvDao().getValue(KEY_ACTIVE_HOST_KEY).orEmpty().trim()
        if (activeKey.isNotEmpty()) {
            hosts.firstOrNull { hostKeyFor(it).equals(activeKey, ignoreCase = true) }?.let {
                return it
            }
        }
        return hosts.first()
    }

    private fun loadLegacyPairedHostFromDb(): PairedHostInfo? {
        val kv = syncDb.syncKvDao()
        val url = kv.getValue(KEY_PAIRED_HOST_URL)?.takeIf { it.isNotBlank() } ?: return null
        val storedToken = kv.getValue(KEY_PAIRED_TOKEN)?.takeIf { it.isNotBlank() } ?: return null
        val token = SecretBox.decrypt(storedToken)
        if (token.isBlank()) return null
        if (!SecretBox.isEncrypted(storedToken)) {
            runCatching {
                kv.putValue(SyncKvEntity(KEY_PAIRED_TOKEN, SecretBox.encrypt(token)))
            }
        }
        val hostName = kv.getValue(KEY_PAIRED_HOST_NAME) ?: url
        val deviceId = kv.getValue(KEY_PAIRED_DEVICE_ID) ?: getOrCreateStableDeviceId()
        val hostId = kv.getValue(KEY_PAIRED_HOST_ID).orEmpty()
        return PairedHostInfo(url, hostName, deviceId, token, hostId)
    }

    fun savePairedHost(info: PairedHostInfo) {
        val nextHosts = upsertPairedHost(cachedPairedHosts, info)
        val activeKey = hostKeyFor(info)
        cachedPairedHosts = nextHosts
        cachedPairedHost = info
        pairedHostLoaded = true
        ioScope.launch {
            val encodedHosts = encodePairedHostsJson(nextHosts) { SecretBox.encrypt(it) }
            val encryptedToken = SecretBox.encrypt(info.token)
            syncDb.runInTransaction {
                val kv = syncDb.syncKvDao()
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOSTS_JSON, encodedHosts))
                kv.putValue(SyncKvEntity(KEY_ACTIVE_HOST_KEY, activeKey))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_URL, info.baseUrl))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_NAME, info.hostName))
                kv.putValue(SyncKvEntity(KEY_PAIRED_DEVICE_ID, info.deviceId))
                kv.putValue(SyncKvEntity(KEY_PAIRED_TOKEN, encryptedToken))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_ID, info.hostId))
            }
        }
    }

    fun selectActiveHost(hostKey: String): PairedHostInfo? {
        val cleanKey = hostKey.trim()
        val target =
            cachedPairedHosts.firstOrNull { hostKeyFor(it).equals(cleanKey, ignoreCase = true) }
                ?: if (!isMainThread()) {
                    loadPairedHostsFromDb().firstOrNull { hostKeyFor(it).equals(cleanKey, ignoreCase = true) }
                } else {
                    null
                }
                ?: return null
        cachedPairedHost = target
        pairedHostLoaded = true
        ioScope.launch {
            val encryptedToken = SecretBox.encrypt(target.token)
            syncDb.runInTransaction {
                val kv = syncDb.syncKvDao()
                kv.putValue(SyncKvEntity(KEY_ACTIVE_HOST_KEY, hostKeyFor(target)))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_URL, target.baseUrl))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_NAME, target.hostName))
                kv.putValue(SyncKvEntity(KEY_PAIRED_DEVICE_ID, target.deviceId))
                kv.putValue(SyncKvEntity(KEY_PAIRED_TOKEN, encryptedToken))
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_ID, target.hostId))
            }
        }
        return target
    }

    fun removePairedHost(hostKey: String? = null): Pair<PairedHostInfo?, List<PairedHostInfo>> {
        val currentList = cachedPairedHosts
        val removeKey = hostKey?.trim()?.takeIf { it.isNotEmpty() } ?: cachedPairedHost?.let { hostKeyFor(it) }
        val remaining =
            if (removeKey != null) {
                currentList.filterNot { hostKeyFor(it).equals(removeKey, ignoreCase = true) }
            } else {
                emptyList()
            }
        val nextActive =
            if (cachedPairedHost != null && remaining.any { hostKeyFor(it).equals(hostKeyFor(cachedPairedHost!!), ignoreCase = true) }) {
                cachedPairedHost
            } else {
                remaining.firstOrNull()
            }
        cachedPairedHosts = remaining
        cachedPairedHost = nextActive
        pairedHostLoaded = true
        ioScope.launch {
            val encodedHosts = encodePairedHostsJson(remaining) { SecretBox.encrypt(it) }
            syncDb.runInTransaction {
                val kv = syncDb.syncKvDao()
                kv.putValue(SyncKvEntity(KEY_PAIRED_HOSTS_JSON, encodedHosts))
                if (nextActive != null) {
                    kv.putValue(SyncKvEntity(KEY_ACTIVE_HOST_KEY, hostKeyFor(nextActive)))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_URL, nextActive.baseUrl))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_NAME, nextActive.hostName))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_DEVICE_ID, nextActive.deviceId))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_TOKEN, SecretBox.encrypt(nextActive.token)))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_ID, nextActive.hostId))
                } else {
                    kv.putValue(SyncKvEntity(KEY_ACTIVE_HOST_KEY, ""))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_TOKEN, ""))
                    kv.putValue(SyncKvEntity(KEY_PAIRED_HOST_ID, ""))
                }
            }
        }
        return nextActive to remaining
    }

    fun clearPairedHost() {
        removePairedHost(null)
    }

    fun getCachedStableDeviceId(): String {
        cachedStableDeviceId?.let { return it }
        if (!isMainThread()) {
            return getOrCreateStableDeviceId()
        }
        return (Build.MODEL ?: "android").replace(Regex("[^A-Za-z0-9._-]+"), "-").take(20)
    }

    fun getOrCreateStableDeviceId(): String {
        cachedStableDeviceId?.let { return it }
        val kv = syncDb.syncKvDao()
        kv.getValue(KEY_STABLE_DEVICE_ID)?.takeIf { it.isNotBlank() }?.let {
            cachedStableDeviceId = it
            return it
        }
        val modelPrefix =
            (Build.MODEL ?: "android").replace(Regex("[^A-Za-z0-9._-]+"), "-").take(20)
        val generated = "${modelPrefix}_${UUID.randomUUID().toString().replace("-", "").take(10)}"
        kv.putValue(SyncKvEntity(KEY_STABLE_DEVICE_ID, generated))
        cachedStableDeviceId = generated
        return generated
    }

    fun loadPlaylistMergeBase(name: String): List<String> {
        val raw = syncDb.syncKvDao().getValue("m3u8_base_$name") ?: return emptyList()
        return runCatching {
                @Suppress("UNCHECKED_CAST")
                val arr = TonewiseCore.parseJson(raw) as? List<Any?> ?: return emptyList()
                arr.mapNotNull { it?.toString() }
            }
            .getOrDefault(emptyList())
    }

    fun savePlaylistMergeBase(name: String, lines: List<String>) {
        syncDb.syncKvDao()
            .putValue(SyncKvEntity("m3u8_base_$name", TonewiseCore.stringifyJson(lines)))
    }

    fun clearPlaylistMergeBase(name: String) {
        syncDb.syncKvDao().deleteKey("m3u8_base_$name")
    }

    fun loadManagedPlaylistNames(): Set<String> {
        val raw = syncDb.syncKvDao().getValue(KEY_MANAGED_PLAYLISTS) ?: return emptySet()
        return runCatching {
                @Suppress("UNCHECKED_CAST")
                val arr = TonewiseCore.parseJson(raw) as? List<Any?> ?: return emptySet()
                arr.mapNotNull { it?.toString()?.trim()?.takeIf { s -> s.isNotEmpty() } }.toSet()
            }
            .getOrDefault(emptySet())
    }

    fun saveManagedPlaylistNames(names: Set<String>) {
        val sorted = names.map { it.trim() }.filter { it.isNotEmpty() }.distinct().sorted()
        syncDb.syncKvDao().putValue(SyncKvEntity(KEY_MANAGED_PLAYLISTS, TonewiseCore.stringifyJson(sorted)))
    }

    fun saveSceneOrderIds(ids: List<String>) {
        val copy = ids.toList()
        cachedSceneOrderIds = copy
        ioScope.launch {
            syncDb.syncKvDao().putValue(SyncKvEntity(KEY_SCENE_ORDER, TonewiseCore.stringifyJson(copy)))
        }
    }

    fun loadSceneOrderIds(): List<String> {
        cachedSceneOrderIds?.let { return it }
        if (isMainThread()) {
            warmUpAsync()
            return emptyList()
        }
        return readSceneOrderIdsFromDb().also {
            if (cachedSceneOrderIds == null) cachedSceneOrderIds = it
        }
    }

    private fun readSceneOrderIdsFromDb(): List<String> {
        val raw = syncDb.syncKvDao().getValue(KEY_SCENE_ORDER) ?: return emptyList()
        return runCatching {
                @Suppress("UNCHECKED_CAST")
                val arr = TonewiseCore.parseJson(raw) as? List<Any?> ?: return emptyList()
                arr.mapNotNull { it?.toString() }
            }
            .getOrDefault(emptyList())
    }

    fun applySceneOrder(list: List<SceneBanner>): List<SceneBanner> {
        val savedIds = loadSceneOrderIds()
        if (savedIds.isEmpty()) return list
        val byId = list.associateBy { it.id }
        val ordered = ArrayList<SceneBanner>(list.size)
        val seen = HashSet<String>(list.size)
        for (id in savedIds) {
            val match = byId[id] ?: continue
            if (seen.add(id)) ordered.add(match)
        }
        for (item in list) {
            if (seen.add(item.id)) ordered.add(item)
        }
        return ordered
    }

    private fun overrideKey(uid: String, field: String): String = "$uid||$field"

    private fun loadLwwOverridesFromDb(): Map<String, OverrideRecord> =
        syncDb.lwwMutationDao().getAllOverrides().associate {
            overrideKey(it.trackUid, it.field) to OverrideRecord(it.value, it.updatedAtMs)
        }

    private fun writePendingMutationsSnapshotToDb(snapshot: List<TagMutationRecord>) {
        val dao = syncDb.lwwMutationDao()
        syncDb.runInTransaction {
            val existing = dao.getAllPendingMutations()
            val keepKeys = snapshot.mapTo(HashSet()) { it.trackUid to it.field }
            for (item in existing) {
                if ((item.trackUid to item.field) !in keepKeys) {
                    dao.deletePendingMutation(item.trackUid, item.field)
                }
            }
            if (snapshot.isNotEmpty()) {
                dao.upsertPendingMutations(
                    snapshot.map {
                        PendingTagMutationEntity(
                            trackUid = it.trackUid,
                            field = it.field,
                            value = it.value,
                            updatedAtMs = it.updatedAtMs,
                            deviceId = it.deviceId,
                        )
                    }
                )
            }
        }
    }

    private fun loadPendingMutationsFromDb(): List<TagMutationRecord> =
        syncDb.lwwMutationDao().getAllPendingMutations().map {
            TagMutationRecord(
                trackUid = it.trackUid,
                field = it.field,
                value = it.value,
                updatedAtMs = it.updatedAtMs,
                deviceId = it.deviceId,
            )
        }

    internal companion object {
        const val KEY_SCENE_ORDER = "scene_order_ids"
        const val KEY_PAIRED_HOSTS_JSON = "lan_v2_paired_hosts_v2"
        const val KEY_ACTIVE_HOST_KEY = "lan_v2_active_host_key"
        const val KEY_PAIRED_HOST_URL = "lan_v2_host_url"
        const val KEY_PAIRED_HOST_NAME = "lan_v2_host_name"
        const val KEY_PAIRED_DEVICE_ID = "lan_v2_device_id"
        const val KEY_PAIRED_TOKEN = "lan_v2_token"
        const val KEY_PAIRED_HOST_ID = "lan_v2_host_id"
        const val KEY_STABLE_DEVICE_ID = "lan_v2_stable_device_id"
        const val KEY_MANAGED_PLAYLISTS = "managed_outbox_playlists"

        internal fun hostKeyFor(info: PairedHostInfo): String =
            info.hostId.trim().ifBlank { info.baseUrl.trim().trimEnd('/').lowercase() }

        internal fun upsertPairedHost(
            existing: List<PairedHostInfo>,
            incoming: PairedHostInfo,
        ): List<PairedHostInfo> {
            val targetKey = hostKeyFor(incoming)
            val normUrl = incoming.baseUrl.trim().trimEnd('/').lowercase()
            val next =
                existing.filterNot { prev ->
                    hostKeyFor(prev).equals(targetKey, ignoreCase = true) ||
                        (incoming.hostId.isNotBlank() && prev.hostId.equals(incoming.hostId, ignoreCase = true)) ||
                        prev.baseUrl.trim().trimEnd('/').lowercase() == normUrl
                }.toMutableList()
            next.add(0, incoming)
            return next
        }

        internal fun encodePairedHostsJson(
            hosts: List<PairedHostInfo>,
            encryptToken: (String) -> String = { it },
        ): String {
            val arr =
                hosts.map { h ->
                    linkedMapOf<String, Any?>(
                        "base_url" to h.baseUrl,
                        "host_name" to h.hostName,
                        "device_id" to h.deviceId,
                        "token" to encryptToken(h.token),
                        "host_id" to h.hostId,
                    )
                }
            return TonewiseCore.stringifyJson(arr)
        }

        internal fun decodePairedHostsJson(
            raw: String?,
            decryptToken: (String) -> String = { it },
        ): List<PairedHostInfo> {
            if (raw.isNullOrBlank()) return emptyList()
            return runCatching {
                    @Suppress("UNCHECKED_CAST")
                    val list = TonewiseCore.parseJson(raw) as? List<Any?> ?: return emptyList()
                    list.mapNotNull { entry ->
                        @Suppress("UNCHECKED_CAST")
                        val m = entry as? Map<String, Any?> ?: return@mapNotNull null
                        val url = m["base_url"]?.toString()?.trim()?.takeIf { it.isNotEmpty() }
                            ?: return@mapNotNull null
                        val rawTok = m["token"]?.toString().orEmpty()
                        val token = decryptToken(rawTok).trim()
                        if (token.isEmpty()) return@mapNotNull null
                        val hostName = m["host_name"]?.toString()?.trim()?.takeIf { it.isNotEmpty() } ?: url
                        val deviceId = m["device_id"]?.toString()?.trim().orEmpty()
                        val hostId = m["host_id"]?.toString()?.trim().orEmpty()
                        PairedHostInfo(url, hostName, deviceId, token, hostId)
                    }
                }
                .getOrDefault(emptyList())
        }
    }
}

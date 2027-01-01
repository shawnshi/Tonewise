/*
 * Copyright (c) 2026 Tonewise Project
 * LanSyncV2Client.kt is part of Tonewise.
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

import java.io.File
import java.io.IOException
import java.net.URLEncoder
import kotlinx.coroutines.CancellationException
import org.oxycblt.musikr.core.RawJson
import org.oxycblt.musikr.core.TonewiseCore

class LanSyncAuthException(val httpCode: Int, message: String) : IllegalStateException(message)

class LanSyncRateLimitException(
    val retryAfterSeconds: Long,
    message: String,
) : IllegalStateException(message)

data class PingInfo(
    val ok: Boolean,
    val hostName: String = "",
    val hostId: String = "",
    val transportHint: String = "",
)

data class PairResponse(
    val token: String,
    val hostName: String,
    val deviceId: String,
    val deviceName: String,
    val pairedAtMs: Long,
    val hostId: String = "",
)

data class OutboxItemDto(
    val id: String,
    val deviceId: String,
    val kind: String,
    val targetKey: String,
    val displayName: String,
    val mode: String,
    val trackUids: List<String>,
    val createdAtMs: Long,
)

data class OutboxTrackDto(
    val trackUid: String,
    val relPath: String,
    val targetRelPath: String,
    val title: String,
    val artist: String,
    val album: String,
    val albumArtist: String,
    val genre: String,
    val durationMs: Int,
    val fileSize: Long,
    val mtimeMs: Long,
    val hasCover: Boolean,
    val sourceOutboxIds: List<String>,
    val headerBlake3: String = "",
    val audioFrameBlake3: String = "",
)

enum class LocalSyncState {
    MISSING,
    UP_TO_DATE,
    OUTDATED,
}

data class OutboxPlaylistDto(
    val outboxId: String,
    val name: String,
    val relPaths: List<String>,
    val trackUids: List<String>,
)

data class SyncPolicyDto(
    val mirrorPruneEnabled: Boolean = false,
    val pruneScope: String = "music_folder_all",
    val targetRoot: String = "Music",
    val outboxAuthoritative: Boolean = false,
    val missingSourceCount: Int = 0,
    val expectedPlaylistNames: List<String> = emptyList(),
    val largePruneConfirmThresholdCount: Int = 20,
    val largePruneConfirmThresholdRatio: Double = 0.30,
    val pruneConfirmedForSession: Boolean = false,
)

data class OutboxResponse(
    val hostName: String,
    val generatedAtMs: Long,
    val items: List<OutboxItemDto>,
    val tracks: List<OutboxTrackDto>,
    val playlists: List<OutboxPlaylistDto>,
    val totalBytes: Long,
    val duplicateTrackCount: Int = 0,
    val syncPolicy: SyncPolicyDto? = null,
)

data class DeviceSyncPolicyDto(
    val mirrorPruneEnabled: Boolean = false,
    val pruneScope: String = "managed_only",
    val targetRoot: String = "Music",
    val allowAdbForeignDeleteFallback: Boolean = false,
    val usbAutoSyncEnabled: Boolean = true,
    val largePruneConfirmThresholdCount: Int = 20,
    val largePruneConfirmThresholdRatio: Double = 0.30,
)

data class DeviceOutboxSummaryDto(
    val itemCount: Int = 0,
    val trackCount: Int = 0,
    val totalBytes: Long = 0L,
    val duplicateTrackCount: Int = 0,
    val missingSourceCount: Int = 0,
)

data class DeviceProfileResponse(
    val hostId: String = "",
    val hostName: String = "",
    val deviceId: String = "",
    val deviceName: String = "",
    val hasCustomPolicy: Boolean = false,
    val syncPolicy: DeviceSyncPolicyDto = DeviceSyncPolicyDto(),
    val outboxItems: List<OutboxItemDto> = emptyList(),
    val summary: DeviceOutboxSummaryDto = DeviceOutboxSummaryDto(),
)

data class CatalogEntryDto(
    val kind: String,
    val key: String,
    val name: String,
    val trackCount: Int = 0,
    val totalBytes: Long = 0L,
)

data class SyncSessionProgressPayload(
    val deviceId: String,
    val transport: String,
    val phase: String,
    val isRunning: Boolean,
    val completedTracks: Int = 0,
    val totalTracks: Int = 0,
    val downloadedBytes: Long = 0L,
    val totalBytes: Long = 0L,
    val currentTrackTitle: String = "",
    val addedCount: Int = 0,
    val updatedCount: Int = 0,
    val skippedCount: Int = 0,
    val deletedCount: Int = 0,
    val blockedForeignPaths: List<String> = emptyList(),
    val pendingLargePruneCount: Int = 0,
    val localAudioCount: Int = 0,
    val pendingLargePruneRatio: Double = 0.0,
    val errorMessage: String? = null,
    val completed: Boolean = false,
)

data class SyncSessionControlResponse(
    val ok: Boolean,
    val cancelRequested: Boolean = false,
    val pruneConfirmed: Boolean = false,
)

data class PlayDeltaPayload(
    val eventId: String,
    val trackUid: String,
    val artist: String,
    val title: String,
    val album: String,
    val playCountDelta: Int,
    val lastPlayedTsMs: Long,
    val deviceId: String,
    val scrobbledDelta: Int = 0,
    val devicePlayCountTotal: Int = 0,
)

data class MutationPayload(
    val mutationKey: String,
    val trackUid: String,
    val artist: String,
    val title: String,
    val field: String,
    val value: String,
    val updatedAtMs: Long,
    val deviceId: String,
)

data class ReportResponse(
    val ok: Boolean,
    val mergedTracks: Int,
    val effectiveCounts: Map<String, Int>,
    val lovedUids: List<String>,
    val appliedMutations: Int,
    val acknowledgedMutationKeys: Set<String>,
    val unmatchedMutationUids: List<String>,
    val completedOutboxCount: Int,
    val handoffSlotsRawJson: String? = null,
    val unlovedUids: List<String> = emptyList(),
)

data class UsbFastPushTrackItem(
    val trackUid: String,
    val relPath: String,
    val fileSize: Long,
    val mtimeMs: Long,
)

data class UsbFastPushCoverItem(
    val albumDir: String,
    val sampleTrackUid: String,
)

data class UsbFastPushProgressEvent(
    val stage: String,
    val completedTracks: Int,
    val totalTracks: Int,
    val bytesTransferred: Long,
    val totalBytes: Long,
    val speedMbps: Double,
    val currentRelPath: String?,
)

data class UsbFastPushedTrack(
    val trackUid: String,
    val relPath: String,
    val fileSize: Long,
)

data class UsbFastPushResult(
    val usedDirectPush: Boolean,
    val cancelledByHost: Boolean = false,
    val pushedTracks: List<UsbFastPushedTrack> = emptyList(),
    val failedTrackUids: List<String> = emptyList(),
    val coversPushed: Int = 0,
    val coversSkipped: Int = 0,
    val totalBytesTransferred: Long = 0L,
    val elapsedSeconds: Double = 0.0,
    val averageMbps: Double = 0.0,
    val error: String? = null,
)

object LanSyncV2Client {
    fun ping(baseUrl: String): Boolean = pingInfo(baseUrl).ok

    fun pingInfo(
        baseUrl: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): PingInfo {
        val clean = baseUrl.trim().trimEnd('/')
        val pingUrl = "$clean/api/v2/ping"
        if (!LanHttpClient.isSafeLanOrHttpsUrl(pingUrl)) return PingInfo(ok = false)
        return try {
            val respText =
                LanHttpClient.getString(
                    url = pingUrl,
                    bearerToken = null,
                    cancelToken = cancelToken,
                    connectTimeoutMs = 4_000,
                    readTimeoutMs = 4_000,
                )
            @Suppress("UNCHECKED_CAST")
            val root = TonewiseCore.parseJson(respText) as? Map<String, Any?>
            PingInfo(
                ok = true,
                hostName = root?.get("host_name")?.toString().orEmpty(),
                hostId = root?.get("host_id")?.toString().orEmpty(),
                transportHint = root?.get("transport_hint")?.toString().orEmpty(),
            )
        } catch (ce: CancellationException) {
            throw ce
        } catch (_: Exception) {
            PingInfo(ok = false)
        }
    }

    fun unpair(
        baseUrl: String,
        token: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): Boolean {
        val clean = baseUrl.trim().trimEnd('/')
        if (clean.isEmpty() || token.isBlank()) return false
        return try {
            val respText =
                LanHttpClient.postJson(
                    url = "$clean/api/v2/unpair",
                    body = "{}",
                    bearerToken = token,
                    cancelToken = cancelToken,
                    connectTimeoutMs = 3_000,
                    readTimeoutMs = 5_000,
                )
            val root = TonewiseCore.parseJson(respText) as? Map<*, *>
            (root?.get("ok") as? Boolean) ?: true
        } catch (ce: CancellationException) {
            throw ce
        } catch (_: Exception) {
            false
        }
    }

    fun pair(
        baseUrl: String,
        code: String,
        deviceId: String,
        deviceName: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): PairResponse {
        val clean = baseUrl.trim().trimEnd('/')
        val body =
            TonewiseCore.stringifyJson(
                linkedMapOf(
                    "code" to code.trim(),
                    "device_id" to deviceId.trim(),
                    "device_name" to deviceName.trim(),
                )
            )
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/pair",
                body = body,
                bearerToken = null,
                cancelToken = cancelToken,
            )
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(respText) as? Map<String, Any?>
                ?: throw IOException("配对响应格式无效")
        val token = root["token"]?.toString()?.takeIf { it.isNotBlank() }
            ?: throw IOException("服务端未返回有效令牌")
        return PairResponse(
            token = token,
            hostName = root["host_name"]?.toString() ?: clean,
            deviceId = root["device_id"]?.toString() ?: deviceId,
            deviceName = root["device_name"]?.toString() ?: deviceName,
            pairedAtMs = asLong(root["paired_at_ms"]),
            hostId = root["host_id"]?.toString().orEmpty(),
        )
    }

    fun pairViaUsb(
        baseUrl: String,
        nonce: String,
        deviceId: String,
        deviceName: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): PairResponse {
        val clean = baseUrl.trim().trimEnd('/')
        if (!LanHttpClient.isLoopbackUrl(clean)) {
            throw IOException("USB 自动配对仅允许本机环回地址: $clean")
        }
        val body =
            TonewiseCore.stringifyJson(
                linkedMapOf(
                    "nonce" to nonce.trim(),
                    "device_id" to deviceId.trim(),
                    "device_name" to deviceName.trim(),
                )
            )
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/usb/pair",
                body = body,
                bearerToken = null,
                cancelToken = cancelToken,
            )
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(respText) as? Map<String, Any?>
                ?: throw IOException("USB 配对响应格式无效")
        val token = root["token"]?.toString()?.takeIf { it.isNotBlank() }
            ?: throw IOException("服务端未返回有效令牌")
        return PairResponse(
            token = token,
            hostName = root["host_name"]?.toString() ?: clean,
            deviceId = root["device_id"]?.toString() ?: deviceId,
            deviceName = root["device_name"]?.toString() ?: deviceName,
            pairedAtMs = asLong(root["paired_at_ms"]),
            hostId = root["host_id"]?.toString().orEmpty(),
        )
    }

    fun fetchOutbox(
        baseUrl: String,
        token: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): OutboxResponse {
        val clean = baseUrl.trim().trimEnd('/')
        val respText =
            LanHttpClient.getString(
                url = "$clean/api/v2/outbox",
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 60_000,
            )
        return parseOutboxResponse(respText)
    }

    fun parseOutboxResponse(jsonText: String): OutboxResponse {
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(jsonText) as? Map<String, Any?>
                ?: throw IOException("同步清单格式无效")

        @Suppress("UNCHECKED_CAST")
        val rawItems = (root["items"] as? List<Any?>).orEmpty()
        val items =
            rawItems.mapNotNull { entry ->
                @Suppress("UNCHECKED_CAST")
                val m = entry as? Map<String, Any?> ?: return@mapNotNull null
                OutboxItemDto(
                    id = m["id"]?.toString() ?: return@mapNotNull null,
                    deviceId = m["device_id"]?.toString() ?: "*",
                    kind = m["kind"]?.toString() ?: "tracks",
                    targetKey = m["target_key"]?.toString() ?: "",
                    displayName = m["display_name"]?.toString() ?: "",
                    mode = m["mode"]?.toString() ?: "copy",
                    trackUids = asStringList(m["track_uids"]),
                    createdAtMs = asLong(m["created_at_ms"]),
                )
            }

        @Suppress("UNCHECKED_CAST")
        val rawTracks = (root["tracks"] as? List<Any?>).orEmpty()
        val tracks =
            rawTracks.mapNotNull { entry ->
                @Suppress("UNCHECKED_CAST")
                val m = entry as? Map<String, Any?> ?: return@mapNotNull null
                val uid = m["track_uid"]?.toString() ?: return@mapNotNull null
                OutboxTrackDto(
                    trackUid = uid,
                    relPath = m["rel_path"]?.toString() ?: "",
                    targetRelPath = m["target_rel_path"]?.toString() ?: (m["rel_path"]?.toString() ?: "$uid.flac"),
                    title = m["title"]?.toString() ?: uid,
                    artist = m["artist"]?.toString() ?: "",
                    album = m["album"]?.toString() ?: "",
                    albumArtist = m["album_artist"]?.toString() ?: "",
                    genre = m["genre"]?.toString() ?: "",
                    durationMs = asInt(m["duration_ms"]),
                    fileSize = asLong(m["file_size"]),
                    mtimeMs = asLong(m["mtime_ms"]),
                    hasCover = m["has_cover"] == true,
                    sourceOutboxIds = asStringList(m["source_outbox_ids"]),
                    headerBlake3 = m["header_blake3"]?.toString() ?: "",
                    audioFrameBlake3 = m["audio_frame_blake3"]?.toString() ?: "",
                )
            }

        @Suppress("UNCHECKED_CAST")
        val rawPlaylists = (root["playlists"] as? List<Any?>).orEmpty()
        val playlists =
            rawPlaylists.mapNotNull { entry ->
                @Suppress("UNCHECKED_CAST")
                val m = entry as? Map<String, Any?> ?: return@mapNotNull null
                val name = m["name"]?.toString() ?: return@mapNotNull null
                OutboxPlaylistDto(
                    outboxId = m["outbox_id"]?.toString() ?: "",
                    name = name,
                    relPaths = asStringList(m["rel_paths"]),
                    trackUids = asStringList(m["track_uids"]),
                )
            }

        @Suppress("UNCHECKED_CAST")
        val rawPolicy = root["sync_policy"] as? Map<String, Any?>
        val syncPolicy =
            rawPolicy?.let { p ->
                SyncPolicyDto(
                    mirrorPruneEnabled = p["mirror_prune_enabled"] == true,
                    pruneScope = p["prune_scope"]?.toString()?.takeIf { it.isNotBlank() } ?: "music_folder_all",
                    targetRoot = p["target_root"]?.toString()?.takeIf { it.isNotBlank() } ?: "Music",
                    outboxAuthoritative = p["outbox_authoritative"] == true,
                    missingSourceCount = asInt(p["missing_source_count"]),
                    expectedPlaylistNames = asStringList(p["expected_playlist_names"]),
                    largePruneConfirmThresholdCount = asInt(p["large_prune_confirm_threshold_count"]).let { if (it > 0) it else 20 },
                    largePruneConfirmThresholdRatio = asDouble(p["large_prune_confirm_threshold_ratio"], 0.30),
                    pruneConfirmedForSession = p["prune_confirmed_for_session"] == true,
                )
            }

        return OutboxResponse(
            hostName = root["host_name"]?.toString() ?: "PC",
            generatedAtMs = asLong(root["generated_at_ms"]),
            items = items,
            tracks = tracks,
            playlists = playlists,
            totalBytes = asLong(root["total_bytes"]),
            duplicateTrackCount = asInt(root["duplicate_track_count"]),
            syncPolicy = syncPolicy,
        )
    }

    fun fetchDeviceProfile(
        baseUrl: String,
        token: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): DeviceProfileResponse {
        val clean = baseUrl.trim().trimEnd('/')
        val respText =
            LanHttpClient.getString(
                url = "$clean/api/v2/device/profile",
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 15_000,
            )
        return parseDeviceProfileResponse(respText)
    }

    fun parseDeviceProfileResponse(jsonText: String): DeviceProfileResponse {
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(jsonText) as? Map<String, Any?>
                ?: throw IOException("设备同步配置格式无效")
        @Suppress("UNCHECKED_CAST")
        val rawPolicy = root["sync_policy"] as? Map<String, Any?>
        val policy = parseDeviceSyncPolicy(rawPolicy)
        @Suppress("UNCHECKED_CAST")
        val rawItems = (root["outbox_items"] as? List<Any?>).orEmpty()
        val items =
            rawItems.mapNotNull { entry ->
                @Suppress("UNCHECKED_CAST")
                val m = entry as? Map<String, Any?> ?: return@mapNotNull null
                OutboxItemDto(
                    id = m["id"]?.toString() ?: return@mapNotNull null,
                    deviceId = m["device_id"]?.toString() ?: "*",
                    kind = m["kind"]?.toString() ?: "tracks",
                    targetKey = m["target_key"]?.toString() ?: "",
                    displayName = m["display_name"]?.toString() ?: "",
                    mode = m["mode"]?.toString() ?: "subscribe",
                    trackUids = asStringList(m["track_uids"]),
                    createdAtMs = asLong(m["created_at_ms"]),
                )
            }
        @Suppress("UNCHECKED_CAST")
        val s = root["summary"] as? Map<String, Any?>
        val summary =
            if (s != null) {
                DeviceOutboxSummaryDto(
                    itemCount = asInt(s["item_count"]),
                    trackCount = asInt(s["track_count"]),
                    totalBytes = asLong(s["total_bytes"]),
                    duplicateTrackCount = asInt(s["duplicate_track_count"]),
                    missingSourceCount = asInt(s["missing_source_count"]),
                )
            } else {
                DeviceOutboxSummaryDto(itemCount = items.size)
            }
        return DeviceProfileResponse(
            hostId = root["host_id"]?.toString().orEmpty(),
            hostName = root["host_name"]?.toString().orEmpty(),
            deviceId = root["device_id"]?.toString().orEmpty(),
            deviceName = root["device_name"]?.toString().orEmpty(),
            hasCustomPolicy = root["has_custom_policy"] == true,
            syncPolicy = policy,
            outboxItems = items,
            summary = summary,
        )
    }

    private fun parseDeviceSyncPolicy(p: Map<String, Any?>?): DeviceSyncPolicyDto {
        if (p == null) return DeviceSyncPolicyDto()
        return DeviceSyncPolicyDto(
            mirrorPruneEnabled = p["mirror_prune_enabled"] == true,
            pruneScope =
                p["prune_scope"]?.toString()?.takeIf { it.isNotBlank() } ?: "managed_only",
            targetRoot = p["target_root"]?.toString()?.takeIf { it.isNotBlank() } ?: "Music",
            allowAdbForeignDeleteFallback = p["allow_adb_foreign_delete_fallback"] == true,
            usbAutoSyncEnabled = p["usb_auto_sync_enabled"] as? Boolean ?: true,
            largePruneConfirmThresholdCount =
                asInt(p["large_prune_confirm_threshold_count"]).let { if (it > 0) it else 20 },
            largePruneConfirmThresholdRatio =
                asDouble(p["large_prune_confirm_threshold_ratio"], 0.30),
        )
    }

    fun updateDevicePolicy(
        baseUrl: String,
        token: String,
        policy: DeviceSyncPolicyDto,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): DeviceSyncPolicyDto {
        val clean = baseUrl.trim().trimEnd('/')
        val body =
            TonewiseCore.stringifyJson(
                linkedMapOf(
                    "mirror_prune_enabled" to policy.mirrorPruneEnabled,
                    "prune_scope" to policy.pruneScope,
                    "target_root" to policy.targetRoot,
                    "allow_adb_foreign_delete_fallback" to policy.allowAdbForeignDeleteFallback,
                    "usb_auto_sync_enabled" to policy.usbAutoSyncEnabled,
                    "large_prune_confirm_threshold_count" to policy.largePruneConfirmThresholdCount,
                    "large_prune_confirm_threshold_ratio" to policy.largePruneConfirmThresholdRatio,
                )
            )
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/device/policy",
                body = body,
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 15_000,
            )
        @Suppress("UNCHECKED_CAST")
        val root = TonewiseCore.parseJson(respText) as? Map<String, Any?>
        @Suppress("UNCHECKED_CAST")
        return parseDeviceSyncPolicy(root?.get("sync_policy") as? Map<String, Any?>)
    }

    fun fetchCatalog(
        baseUrl: String,
        token: String,
        kind: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): List<CatalogEntryDto> {
        val clean = baseUrl.trim().trimEnd('/')
        val encKind = URLEncoder.encode(kind, "UTF-8")
        val respText =
            LanHttpClient.getString(
                url = "$clean/api/v2/catalog?kind=$encKind",
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 20_000,
            )
        return parseCatalogResponse(respText)
    }

    fun parseCatalogResponse(jsonText: String): List<CatalogEntryDto> {
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(jsonText) as? Map<String, Any?>
                ?: throw IOException("曲库目录格式无效")
        val defaultKind = root["kind"]?.toString().orEmpty()
        @Suppress("UNCHECKED_CAST")
        val items = (root["items"] as? List<Any?>).orEmpty()
        return items.mapNotNull { entry ->
            @Suppress("UNCHECKED_CAST")
            val m = entry as? Map<String, Any?> ?: return@mapNotNull null
            val key = m["key"]?.toString() ?: return@mapNotNull null
            CatalogEntryDto(
                kind = m["kind"]?.toString()?.takeIf { it.isNotBlank() } ?: defaultKind,
                key = key,
                name = m["name"]?.toString()?.takeIf { it.isNotBlank() } ?: key,
                trackCount = asInt(m["track_count"]),
                totalBytes = asLong(m["total_bytes"]),
            )
        }
    }

    fun addDeviceOutboxItem(
        baseUrl: String,
        token: String,
        kind: String,
        targetKey: String,
        displayName: String = "",
        mode: String = "subscribe",
        cancelToken: LanHttpClient.CancelToken? = null,
    ): Boolean {
        val clean = baseUrl.trim().trimEnd('/')
        val body =
            TonewiseCore.stringifyJson(
                linkedMapOf(
                    "kind" to kind,
                    "target_key" to targetKey,
                    "display_name" to displayName,
                    "mode" to mode,
                )
            )
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/device/outbox/add",
                body = body,
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 15_000,
            )
        val root = TonewiseCore.parseJson(respText) as? Map<*, *>
        return (root?.get("ok") as? Boolean) ?: true
    }

    fun removeDeviceOutboxItem(
        baseUrl: String,
        token: String,
        id: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): Boolean {
        val clean = baseUrl.trim().trimEnd('/')
        val body = TonewiseCore.stringifyJson(linkedMapOf("id" to id))
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/device/outbox/remove",
                body = body,
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 15_000,
            )
        val root = TonewiseCore.parseJson(respText) as? Map<*, *>
        return (root?.get("ok") as? Boolean) ?: true
    }

    fun clearDeviceOutbox(
        baseUrl: String,
        token: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): Int {
        val clean = baseUrl.trim().trimEnd('/')
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/device/outbox/clear",
                body = "{}",
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 15_000,
            )
        val root = TonewiseCore.parseJson(respText) as? Map<*, *>
        return asInt(root?.get("removed_count"))
    }

    fun buildTrackFileUrl(baseUrl: String, trackUid: String): String {
        val clean = baseUrl.trim().trimEnd('/')
        return "$clean/api/v2/tracks/${URLEncoder.encode(trackUid, "UTF-8")}/file"
    }

    fun buildTrackCoverUrl(baseUrl: String, trackUid: String): String {
        val clean = baseUrl.trim().trimEnd('/')
        return "$clean/api/v2/tracks/${URLEncoder.encode(trackUid, "UTF-8")}/cover"
    }

    fun downloadFileResumable(
        url: String,
        token: String,
        partFile: File,
        expectedSize: Long,
        onProgress: (downloadedBytes: Long, totalBytes: Long) -> Unit = { _, _ -> },
        cancelToken: LanHttpClient.CancelToken? = null,
    ): Long {
        return LanHttpClient.downloadFileResumable(
            url = url,
            bearerToken = token,
            partFile = partFile,
            expectedSize = expectedSize,
            onProgress = onProgress,
            cancelToken = cancelToken,
        )
    }

    fun downloadCoverIfPresent(
        url: String,
        token: String,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): ByteArray? {
        return try {
            LanHttpClient.getBytes(
                url = url,
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 10_000,
            )
        } catch (authErr: LanSyncAuthException) {
            throw authErr
        } catch (ce: CancellationException) {
            throw ce
        } catch (_: IOException) {
            null
        }
    }

    fun postReport(
        baseUrl: String,
        token: String,
        deviceId: String,
        playDeltas: List<PlayDeltaPayload>,
        mutations: List<MutationPayload>,
        completedOutboxIds: List<String>,
        handoffSlotsRawJson: String? = null,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): ReportResponse {
        val clean = baseUrl.trim().trimEnd('/')
        val bodyMap =
            linkedMapOf<String, Any?>(
                "device_id" to deviceId,
                "play_events" to
                    playDeltas.map { p ->
                        linkedMapOf(
                            "event_id" to p.eventId,
                            "track_uid" to p.trackUid,
                            "artist" to p.artist,
                            "title" to p.title,
                            "album" to p.album,
                            "play_count_delta" to p.playCountDelta,
                            "last_played_ts_ms" to p.lastPlayedTsMs,
                            "device_id" to p.deviceId,
                            "scrobbled_delta" to p.scrobbledDelta,
                            "device_play_count_total" to p.devicePlayCountTotal,
                        )
                    },
                "mutations" to
                    mutations.map { m ->
                        linkedMapOf(
                            "mutation_key" to m.mutationKey,
                            "track_uid" to m.trackUid,
                            "artist" to m.artist,
                            "title" to m.title,
                            "field" to m.field,
                            "value" to m.value,
                            "lww_ts_ms" to m.updatedAtMs,
                            "updated_at_ms" to m.updatedAtMs,
                            "device_id" to m.deviceId,
                        )
                    },
                "completed_outbox_ids" to completedOutboxIds,
            )
        if (!handoffSlotsRawJson.isNullOrBlank()) {
            bodyMap["handoff_slots"] = RawJson(handoffSlotsRawJson)
        }
        val body = TonewiseCore.stringifyJson(bodyMap)

        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/report",
                body = body,
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 30_000,
            )
        return parseReportResponse(respText)
    }

    fun parseReportResponse(jsonText: String): ReportResponse {
        @Suppress("UNCHECKED_CAST")
        val root =
            TonewiseCore.parseJson(jsonText) as? Map<String, Any?>
                ?: throw IOException("回执格式无效")

        val counts = HashMap<String, Int>()
        @Suppress("UNCHECKED_CAST")
        val rawCounts = root["effective_counts"] as? Map<String, Any?>
        if (rawCounts != null) {
            for ((k, v) in rawCounts) {
                counts[k] = asInt(v)
            }
        }

        val handoffSlotsRawJson =
            (root["handoff_slots"] as? List<*>)?.let { rawSlots ->
                TonewiseCore.stringifyJson(rawSlots)
            }

        return ReportResponse(
            ok = root["ok"] == true,
            mergedTracks = asInt(root["merged_tracks"]),
            effectiveCounts = counts,
            lovedUids = asStringList(root["loved_uids"]),
            appliedMutations = asInt(root["applied_mutations"]),
            acknowledgedMutationKeys = asStringList(root["acknowledged_mutation_keys"]).toSet(),
            unmatchedMutationUids = asStringList(root["unmatched_mutation_uids"]),
            completedOutboxCount = asInt(root["completed_outbox_count"]),
            handoffSlotsRawJson = handoffSlotsRawJson,
            unlovedUids = asStringList(root["unloved_uids"]),
        )
    }

    fun sanitizeRelativePathSegments(relPath: String): List<String> {
        val segments = ArrayList<String>()
        for (raw in relPath.replace('\\', '/').split('/')) {
            val trimmed = raw.trim()
            if (trimmed.isEmpty() || trimmed == "." || trimmed == "..") continue
            val clean =
                buildString(trimmed.length) {
                    for (ch in trimmed) {
                        if (ch.code < 0x20 || ch in charArrayOf('<', '>', ':', '"', '/', '\\', '|', '?', '*')) {
                            append('_')
                        } else {
                            append(ch)
                        }
                    }
                }.trim()
            if (clean.isNotEmpty() && clean != "." && clean != "..") {
                segments.add(clean)
            }
        }
        return segments
    }

    fun filterAcknowledgedMutations(
        batch: List<TagMutationRecord>,
        keyByRecord: Map<TagMutationRecord, String>,
        ackKeys: Set<String>,
    ): List<TagMutationRecord> {
        if (ackKeys.isEmpty() || batch.isEmpty()) return emptyList()
        return batch.filter { rec ->
            val key = keyByRecord[rec]
            key != null && key in ackKeys
        }
    }

    fun deduplicateOutboxTracks(tracks: List<OutboxTrackDto>): Pair<List<OutboxTrackDto>, Int> {
        if (tracks.isEmpty()) return emptyList<OutboxTrackDto>() to 0
        val deduped = ArrayList<OutboxTrackDto>(tracks.size)
        val indexByUid = HashMap<String, Int>()
        val indexByRelPath = HashMap<String, Int>()
        var duplicateCount = 0

        for (track in tracks) {
            val uidKey = track.trackUid.trim().lowercase()
            val relKey = sanitizeRelativePathSegments(track.targetRelPath).joinToString("/").lowercase()
            val existingIdx =
                indexByUid[uidKey] ?: if (relKey.isNotEmpty()) indexByRelPath[relKey] else null

            if (existingIdx == null) {
                val idx = deduped.size
                deduped.add(track)
                if (uidKey.isNotEmpty()) indexByUid[uidKey] = idx
                if (relKey.isNotEmpty()) indexByRelPath[relKey] = idx
            } else {
                duplicateCount++
                val existing = deduped[existingIdx]
                val mergedOutboxIds = (existing.sourceOutboxIds + track.sourceOutboxIds).distinct()
                val preferred = if (track.mtimeMs > existing.mtimeMs) track else existing
                deduped[existingIdx] = preferred.copy(sourceOutboxIds = mergedOutboxIds)
            }
        }
        return deduped to duplicateCount
    }

    fun evaluateLocalTrackFreshness(
        remote: OutboxTrackDto,
        exists: Boolean,
        localFileSize: Long,
        localMtimeMs: Long,
        localHeaderBlake3: String = "",
        localAudioFrameBlake3: String = "",
    ): LocalSyncState {
        if (!exists) return LocalSyncState.MISSING

        if (remote.fileSize > 0L && localFileSize > 0L && localFileSize != remote.fileSize) {
            return LocalSyncState.OUTDATED
        }

        val remoteAudio = remote.audioFrameBlake3.trim()
        val localAudio = localAudioFrameBlake3.trim()
        if (remoteAudio.isNotEmpty() && localAudio.isNotEmpty() &&
            !remoteAudio.equals(localAudio, ignoreCase = true)
        ) {
            return LocalSyncState.OUTDATED
        }

        val remoteHeader = remote.headerBlake3.trim()
        val localHeader = localHeaderBlake3.trim()
        if (remoteHeader.isNotEmpty() && localHeader.isNotEmpty()) {
            return if (remoteHeader.equals(localHeader, ignoreCase = true)) {
                LocalSyncState.UP_TO_DATE
            } else {
                LocalSyncState.OUTDATED
            }
        }

        if (remote.mtimeMs > 0L && localMtimeMs > 0L && remote.mtimeMs > localMtimeMs + 2_000L) {
            return LocalSyncState.OUTDATED
        }

        return if (remote.fileSize <= 0L || localFileSize <= 0L || localFileSize == remote.fileSize) {
            LocalSyncState.UP_TO_DATE
        } else {
            LocalSyncState.OUTDATED
        }
    }

    fun postSyncProgress(
        baseUrl: String,
        token: String,
        payload: SyncSessionProgressPayload,
        cancelToken: LanHttpClient.CancelToken? = null,
    ): SyncSessionControlResponse {
        val clean = baseUrl.trim().trimEnd('/')
        val bodyMap =
            linkedMapOf<String, Any?>(
                "device_id" to payload.deviceId,
                "transport" to payload.transport,
                "phase" to payload.phase,
                "is_running" to payload.isRunning,
                "completed_tracks" to payload.completedTracks,
                "total_tracks" to payload.totalTracks,
                "downloaded_bytes" to payload.downloadedBytes,
                "total_bytes" to payload.totalBytes,
                "current_track_title" to payload.currentTrackTitle,
                "added_count" to payload.addedCount,
                "updated_count" to payload.updatedCount,
                "skipped_count" to payload.skippedCount,
                "deleted_count" to payload.deletedCount,
                "blocked_foreign_paths" to payload.blockedForeignPaths,
                "pending_large_prune_count" to payload.pendingLargePruneCount,
                "local_audio_count" to payload.localAudioCount,
                "pending_large_prune_ratio" to payload.pendingLargePruneRatio,
                "error_message" to payload.errorMessage,
                "completed" to payload.completed,
            )
        val respText =
            LanHttpClient.postJson(
                url = "$clean/api/v2/sync-session/progress",
                body = TonewiseCore.stringifyJson(bodyMap),
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 3_000,
                readTimeoutMs = 5_000,
            )
        @Suppress("UNCHECKED_CAST")
        val root = TonewiseCore.parseJson(respText) as? Map<String, Any?>
        return SyncSessionControlResponse(
            ok = root?.get("ok") == true,
            cancelRequested = root?.get("cancel_requested") == true,
            pruneConfirmed = root?.get("prune_confirmed") == true,
        )
    }

    fun requestUsbFastPush(
        baseUrl: String,
        token: String,
        tracks: List<UsbFastPushTrackItem>,
        covers: List<UsbFastPushCoverItem>,
        remoteMusicRoot: String = "/storage/emulated/0/Music",
        cancelToken: LanHttpClient.CancelToken? = null,
        onProgress: (UsbFastPushProgressEvent) -> Unit = {},
    ): UsbFastPushResult {
        val clean = baseUrl.trim().trimEnd('/')
        val bodyMap =
            linkedMapOf<String, Any?>(
                "remote_music_root" to remoteMusicRoot,
                "tracks" to
                    tracks.map { t ->
                        linkedMapOf<String, Any?>(
                            "track_uid" to t.trackUid,
                            "rel_path" to t.relPath,
                            "file_size" to t.fileSize,
                            "mtime_ms" to t.mtimeMs,
                        )
                    },
                "covers" to
                    covers.map { c ->
                        linkedMapOf<String, Any?>(
                            "album_dir" to c.albumDir,
                            "sample_track_uid" to c.sampleTrackUid,
                        )
                    },
            )

        var completeResult: UsbFastPushResult? = null
        return try {
            LanHttpClient.postJsonNdjsonStream(
                url = "$clean/api/v2/usb/push-tracks",
                body = TonewiseCore.stringifyJson(bodyMap),
                bearerToken = token,
                cancelToken = cancelToken,
                connectTimeoutMs = 5_000,
                readTimeoutMs = 120_000,
            ) { line ->
                @Suppress("UNCHECKED_CAST")
                val obj = TonewiseCore.parseJson(line) as? Map<String, Any?> ?: return@postJsonNdjsonStream
                when (obj["event"]?.toString()) {
                    "progress" -> {
                        onProgress(
                            UsbFastPushProgressEvent(
                                stage = obj["stage"]?.toString().orEmpty().ifBlank { "pushing" },
                                completedTracks = asInt(obj["completed_tracks"]),
                                totalTracks = asInt(obj["total_tracks"]),
                                bytesTransferred = asLong(obj["bytes_transferred"]),
                                totalBytes = asLong(obj["total_bytes"]),
                                speedMbps = asDouble(obj["speed_mbps"], 0.0),
                                currentRelPath = obj["current_rel_path"]?.toString()?.takeIf { it.isNotBlank() },
                            )
                        )
                    }
                    "complete" -> {
                        val errMsg = obj["error"]?.toString()?.takeIf { it.isNotBlank() }
                        @Suppress("UNCHECKED_CAST")
                        val rawPushed = obj["pushed_tracks"] as? List<Map<String, Any?>> ?: emptyList()
                        val pushedList =
                            rawPushed.mapNotNull { item ->
                                val uid = item["track_uid"]?.toString()?.takeIf { it.isNotBlank() } ?: return@mapNotNull null
                                val rel = item["rel_path"]?.toString()?.takeIf { it.isNotBlank() } ?: return@mapNotNull null
                                UsbFastPushedTrack(
                                    trackUid = uid,
                                    relPath = rel,
                                    fileSize = asLong(item["file_size"]),
                                )
                            }
                        completeResult =
                            UsbFastPushResult(
                                usedDirectPush = obj["used_direct_push"] == true,
                                cancelledByHost = errMsg.equals("sync_cancelled", ignoreCase = true),
                                pushedTracks = pushedList,
                                failedTrackUids = asStringList(obj["failed_track_uids"]),
                                coversPushed = asInt(obj["covers_pushed"]),
                                coversSkipped = asInt(obj["covers_skipped"]),
                                totalBytesTransferred = asLong(obj["total_bytes_transferred"]),
                                elapsedSeconds = asDouble(obj["elapsed_seconds"], 0.0),
                                averageMbps = asDouble(obj["average_mbps"], 0.0),
                                error = errMsg,
                            )
                    }
                }
            }
            completeResult ?: UsbFastPushResult(
                usedDirectPush = false,
                error = "USB direct push stream ended without complete event",
            )
        } catch (ce: CancellationException) {
            throw ce
        } catch (auth: LanSyncAuthException) {
            throw auth
        } catch (http: LanSyncHttpException) {
            if (http.statusCode == 409) {
                UsbFastPushResult(usedDirectPush = false, cancelledByHost = true, error = "sync_cancelled")
            } else {
                UsbFastPushResult(usedDirectPush = false, error = http.message)
            }
        } catch (io: IOException) {
            UsbFastPushResult(usedDirectPush = false, error = io.message)
        }
    }

    private fun asInt(v: Any?): Int = (v as? Number)?.toInt() ?: v?.toString()?.toIntOrNull() ?: 0

    private fun asLong(v: Any?): Long = (v as? Number)?.toLong() ?: v?.toString()?.toLongOrNull() ?: 0L

    private fun asDouble(v: Any?, defaultValue: Double): Double =
        (v as? Number)?.toDouble() ?: v?.toString()?.toDoubleOrNull() ?: defaultValue

    private fun asStringList(v: Any?): List<String> =
        (v as? List<*>)?.mapNotNull { it?.toString()?.takeIf { s -> s.isNotEmpty() } } ?: emptyList()
}

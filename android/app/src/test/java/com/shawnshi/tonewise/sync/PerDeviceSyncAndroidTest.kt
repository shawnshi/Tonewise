/*
 * Copyright (c) 2026 Tonewise Project
 * PerDeviceSyncAndroidTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.sync

import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PerDeviceSyncAndroidTest {
    @Test
    fun device_profile_and_catalog_parsers_roundtrip_accurately() {
        val profileJson =
            """
            {
              "host_id": "host-abc",
              "host_name": "Studio-PC",
              "device_id": "phone-1",
              "device_name": "Xiaomi 15",
              "has_custom_policy": true,
              "sync_policy": {
                "mirror_prune_enabled": true,
                "prune_scope": "music_folder_all",
                "target_root": "Music",
                "allow_adb_foreign_delete_fallback": true,
                "usb_auto_sync_enabled": false,
                "large_prune_confirm_threshold_count": 30,
                "large_prune_confirm_threshold_ratio": 0.4
              },
              "outbox_items": [
                {
                  "id": "ob_1",
                  "device_id": "phone-1",
                  "kind": "album",
                  "target_key": "Mahler 9",
                  "display_name": "专辑：Mahler 9",
                  "mode": "subscribe",
                  "track_uids": [],
                  "created_at_ms": 1700000000000
                },
                {
                  "id": "ob_shared",
                  "device_id": "*",
                  "kind": "playlist",
                  "target_key": "Favs",
                  "display_name": "歌单：Favs",
                  "mode": "subscribe",
                  "track_uids": [],
                  "created_at_ms": 1700000000001
                }
              ],
              "summary": {
                "item_count": 2,
                "track_count": 14,
                "total_bytes": 52428800,
                "duplicate_track_count": 1,
                "missing_source_count": 0
              }
            }
            """.trimIndent()

        val profile = LanSyncV2Client.parseDeviceProfileResponse(profileJson)
        assertEquals("host-abc", profile.hostId)
        assertEquals("Studio-PC", profile.hostName)
        assertEquals("phone-1", profile.deviceId)
        assertTrue(profile.hasCustomPolicy)
        assertTrue(profile.syncPolicy.mirrorPruneEnabled)
        assertEquals("music_folder_all", profile.syncPolicy.pruneScope)
        assertTrue(profile.syncPolicy.allowAdbForeignDeleteFallback)
        assertFalse(profile.syncPolicy.usbAutoSyncEnabled)
        assertEquals(30, profile.syncPolicy.largePruneConfirmThresholdCount)
        assertEquals(2, profile.outboxItems.size)
        assertEquals("phone-1", profile.outboxItems[0].deviceId)
        assertEquals("*", profile.outboxItems[1].deviceId)
        assertEquals(14, profile.summary.trackCount)
        assertEquals(52428800L, profile.summary.totalBytes)

        val catalogJson =
            """
            {
              "kind": "playlists",
              "items": [
                {"kind": "playlist", "key": "Late Night", "name": "Late Night", "track_count": 22, "total_bytes": 104857600}
              ]
            }
            """.trimIndent()
        val entries = LanSyncV2Client.parseCatalogResponse(catalogJson)
        assertEquals(1, entries.size)
        assertEquals("Late Night", entries[0].key)
        assertEquals(22, entries[0].trackCount)
        assertEquals(104857600L, entries[0].totalBytes)
    }

    @Test
    fun multi_host_storage_codec_roundtrips_and_upserts_cleanly() {
        val pcA = PairedHostInfo("http://192.168.8.10:45820", "Desk PC", "dev-1", "tok-a", "host-a")
        val pcB = PairedHostInfo("http://192.168.8.20:45820", "Laptop", "dev-1", "tok-b", "host-b")

        var list = LwwMutationStore.upsertPairedHost(emptyList(), pcA)
        list = LwwMutationStore.upsertPairedHost(list, pcB)
        assertEquals(2, list.size)
        assertEquals("host-b", LwwMutationStore.hostKeyFor(list[0]))

        val pcAUpdated = pcA.copy(baseUrl = "http://192.168.8.11:45820", token = "tok-a2")
        list = LwwMutationStore.upsertPairedHost(list, pcAUpdated)
        assertEquals(2, list.size)
        assertEquals("http://192.168.8.11:45820", list[0].baseUrl)
        assertEquals("tok-a2", list[0].token)

        val encoded = LwwMutationStore.encodePairedHostsJson(list) { "enc:$it" }
        val decoded = LwwMutationStore.decodePairedHostsJson(encoded) { it.removePrefix("enc:") }
        assertEquals(2, decoded.size)
        assertEquals("tok-a2", decoded[0].token)
        assertEquals("tok-b", decoded[1].token)
    }

    @Test
    fun scenes_and_sync_dialog_exposes_per_device_settings_queue_and_rectilinear_ui() {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null && !File(dir, "android/app/src/main").isDirectory) {
            dir = dir.parentFile
        }
        val repoRoot = requireNotNull(dir) { "Could not locate repo root" }
        val dialogKt =
            File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/sync/ScenesAndSyncDialog.kt",
                )
                .readText(Charsets.UTF_8)
        assertTrue(dialogKt.contains("lbl_sync_device_settings_title"))
        assertTrue(dialogKt.contains("lbl_sync_device_queue_title"))
        assertTrue(dialogKt.contains("onSelectPairedHost"))
        assertTrue(dialogKt.contains("onUpdateDevicePolicy"))
        assertTrue(dialogKt.contains("onAddRemoteOutboxItem"))
        assertTrue(dialogKt.contains("onRemoveRemoteOutboxItem"))
        assertTrue(dialogKt.contains("onClearRemoteOutbox"))
        assertFalse(dialogKt.contains("RoundedCornerShape(12.dp)"))
        assertFalse(dialogKt.contains("RoundedCornerShape(14.dp)"))
    }
}

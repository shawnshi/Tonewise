using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Usb;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class PerDeviceSyncTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "protocol", "schemas", "manifest.sql")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root");
    }

    private static string CreateEmptyManifestDb(string tempRoot)
    {
        string dotDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(dotDir);
        string dbPath = Path.Combine(dotDir, "manifest.db");
        string schemaSql = File.ReadAllText(Path.Combine(FindRepoRoot(), "protocol", "schemas", "manifest.sql"));
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = schemaSql;
        cmd.ExecuteNonQuery();
        return dbPath;
    }

    private static void WriteMinimalWav(string path, int seed = 440)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int sampleRate = 44100;
        const int totalSamples = 4410;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataBytes = totalSamples * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        for (int i = 0; i < totalSamples; i++)
        {
            short sample = (short)(0.3 * Math.Sin(2.0 * Math.PI * seed * i / sampleRate) * 32767.0);
            bw.Write(sample);
        }
    }

    private static void InsertManifestTrack(string dbPath, string uid, string relPath, string audioPath, string title, string artist, string album, string genre)
    {
        var fi = new FileInfo(audioPath);
        byte[] dummyHash = Convert.FromHexString(uid.Length == 64 ? uid : new string('a', 64));
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO tracks (
                track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms, title, artists_json, album, genre
            ) VALUES (
                $uid, $af, 44, $hb, 0,
                $rel, $fsz, $mt, 'wav', 44100, 100, $title, $artists, $album, $genre
            );
            """;
        ins.Parameters.AddWithValue("$uid", uid);
        ins.Parameters.AddWithValue("$af", dummyHash);
        ins.Parameters.AddWithValue("$hb", dummyHash);
        ins.Parameters.AddWithValue("$rel", relPath);
        ins.Parameters.AddWithValue("$fsz", fi.Length);
        ins.Parameters.AddWithValue("$mt", new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds());
        ins.Parameters.AddWithValue("$title", title);
        ins.Parameters.AddWithValue("$artists", JsonSerializer.Serialize(new[] { artist }));
        ins.Parameters.AddWithValue("$album", album);
        ins.Parameters.AddWithValue("$genre", genre);
        ins.ExecuteNonQuery();
    }

    [Fact]
    public void PerDevicePoliciesAndOutboxQueues_AreIsolatedAndPersistedAcrossReload()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_per_dev_" + Guid.NewGuid().ToString("N"));
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            string u1 = new string('1', 64);
            string u2 = new string('2', 64);
            string u3 = new string('3', 64);
            string p1 = Path.Combine(tempRoot, "Artists", "A", "01.wav");
            string p2 = Path.Combine(tempRoot, "Artists", "B", "02.wav");
            string p3 = Path.Combine(tempRoot, "Artists", "C", "03.wav");
            WriteMinimalWav(p1, 440);
            WriteMinimalWav(p2, 550);
            WriteMinimalWav(p3, 660);
            InsertManifestTrack(dbPath, u1, "Artists/A/01.wav", p1, "Shared", "ArtistA", "AlbA", "Classical");
            InsertManifestTrack(dbPath, u2, "Artists/B/02.wav", p2, "PhoneA", "ArtistB", "AlbB", "Jazz");
            InsertManifestTrack(dbPath, u3, "Artists/C/03.wav", p3, "PhoneB", "ArtistC", "AlbC", "Rock");

            var store = new SyncOutboxAndPairingStore(tempRoot);
            store.PairDeviceDirect("phone-a", "Xiaomi 15", out _);
            store.PairDeviceDirect("phone-b", "Pixel 9", out _);

            // Global baseline
            store.SetSyncPolicy(new SyncPolicyConfig(MirrorPruneEnabled: false, PruneScope: "managed_only", UsbAutoSyncEnabled: true));

            // Per-device override for phone-a ONLY
            store.SetSyncPolicy(new SyncPolicyConfig(
                MirrorPruneEnabled: true,
                PruneScope: "music_folder_all",
                AllowAdbForeignDeleteFallback: true,
                UsbAutoSyncEnabled: false), "phone-a");

            Assert.True(store.HasCustomSyncPolicy("phone-a"));
            Assert.False(store.HasCustomSyncPolicy("phone-b"));
            Assert.True(store.GetSyncPolicy("phone-a").MirrorPruneEnabled);
            Assert.False(store.GetSyncPolicy("phone-a").UsbAutoSyncEnabled);
            Assert.False(store.GetSyncPolicy("phone-b").MirrorPruneEnabled);
            Assert.True(store.GetSyncPolicy("phone-b").UsbAutoSyncEnabled);

            // Queue isolation
            store.EnqueueTracks([u1], "Shared Track", deviceId: "*", mode: "subscribe");
            store.EnqueueAlbum("AlbB", deviceId: "phone-a", mode: "subscribe");
            store.EnqueueTracks([u3], "PhoneB Track", deviceId: "phone-b", mode: "copy");

            var resolvedA = store.ResolveOutbox("phone-a");
            var resolvedB = store.ResolveOutbox("phone-b");
            Assert.True(resolvedA.SyncPolicy!.MirrorPruneEnabled);
            Assert.Equal("music_folder_all", resolvedA.SyncPolicy.PruneScope);
            Assert.False(resolvedB.SyncPolicy!.MirrorPruneEnabled);

            Assert.Equal([u1, u2], resolvedA.Tracks.Select(t => t.TrackUid).OrderBy(x => x).ToArray());
            Assert.Equal([u1, u3], resolvedB.Tracks.Select(t => t.TrackUid).OrderBy(x => x).ToArray());

            // Clearing phone-a removes ONLY phone-a's own items (keeps "*" and phone-b)
            Assert.Equal(1, store.ClearOutboxForDevice("phone-a"));
            Assert.Single(store.GetOutboxItemsExactScope("*"));
            Assert.Equal([u1, u3], store.ResolveOutbox("phone-b").Tracks.Select(t => t.TrackUid).OrderBy(x => x).ToArray());

            // Reload from disk preserves overrides
            var reloaded = new SyncOutboxAndPairingStore(tempRoot);
            Assert.True(reloaded.HasCustomSyncPolicy("phone-a"));
            Assert.Equal("music_folder_all", reloaded.GetSyncPolicy("phone-a").PruneScope);
            Assert.True(reloaded.ResetDeviceSyncPolicy("phone-a"));
            Assert.False(reloaded.HasCustomSyncPolicy("phone-a"));
            Assert.False(reloaded.GetSyncPolicy("phone-a").MirrorPruneEnabled);

            // Unpairing cleans up device override
            reloaded.SetSyncPolicy(new SyncPolicyConfig(MirrorPruneEnabled: true), "phone-b");
            Assert.True(reloaded.UnpairDevice("phone-b"));
            Assert.False(reloaded.HasCustomSyncPolicy("phone-b"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HttpV2DeviceProfilePolicyAndOutboxEndpoints_EnforceDeviceOwnership()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_per_dev_http_" + Guid.NewGuid().ToString("N"));
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            string u1 = new string('4', 64);
            string u2 = new string('5', 64);
            string p1 = Path.Combine(tempRoot, "Artists", "A", "01.wav");
            string p2 = Path.Combine(tempRoot, "Artists", "B", "02.wav");
            WriteMinimalWav(p1, 440);
            WriteMinimalWav(p2, 550);
            InsertManifestTrack(dbPath, u1, "Artists/A/01.wav", p1, "Shared", "ArtistA", "AlbA", "Jazz");
            InsertManifestTrack(dbPath, u2, "Artists/B/02.wav", p2, "Solo", "ArtistB", "AlbB", "Classical");

            await using var server = new SyncHostServer(tempRoot, "pc-host");
            var sharedItem = server.Store.EnqueueTracks([u1], "Shared Item", deviceId: "*", mode: "subscribe");
            server.Store.PairDeviceDirect("phone-a", "Xiaomi 15", out string tokenA);
            server.Store.PairDeviceDirect("phone-b", "Pixel 9", out string tokenB);
            await server.StartAsync(port: 0, enableMdns: false);

            using var httpA = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.ListeningPort}") };
            httpA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var httpB = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.ListeningPort}") };
            httpB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);

            // 1. Update phone-a policy via HTTP
            var polResp = await httpA.PostAsJsonAsync("/api/v2/device/policy", new SyncPolicyConfig(
                MirrorPruneEnabled: true,
                PruneScope: "music_folder_all",
                AllowAdbForeignDeleteFallback: true,
                UsbAutoSyncEnabled: false));
            polResp.EnsureSuccessStatusCode();

            // 2. Add phone-a album via HTTP
            var addResp = await httpA.PostAsJsonAsync("/api/v2/device/outbox/add", new
            {
                kind = "album",
                target_key = "AlbB",
                display_name = "AlbB",
                mode = "subscribe"
            });
            addResp.EnsureSuccessStatusCode();
            using var addDoc = JsonDocument.Parse(await addResp.Content.ReadAsStringAsync());
            string ownId = addDoc.RootElement.GetProperty("item").GetProperty("id").GetString()!;

            // 3. Verify profile isolation
            using var profA = JsonDocument.Parse(await httpA.GetStringAsync("/api/v2/device/profile"));
            using var profB = JsonDocument.Parse(await httpB.GetStringAsync("/api/v2/device/profile"));
            Assert.True(profA.RootElement.GetProperty("has_custom_policy").GetBoolean());
            Assert.True(profA.RootElement.GetProperty("sync_policy").GetProperty("mirror_prune_enabled").GetBoolean());
            Assert.Equal(2, profA.RootElement.GetProperty("outbox_items").GetArrayLength());

            Assert.False(profB.RootElement.GetProperty("has_custom_policy").GetBoolean());
            Assert.False(profB.RootElement.GetProperty("sync_policy").GetProperty("mirror_prune_enabled").GetBoolean());
            Assert.Equal(1, profB.RootElement.GetProperty("outbox_items").GetArrayLength());

            // 4. Attempting to remove shared "*" item from phone-a must return 409 Conflict
            var rmShared = await httpA.PostAsJsonAsync("/api/v2/device/outbox/remove", new { id = sharedItem.Id });
            Assert.Equal(HttpStatusCode.Conflict, rmShared.StatusCode);

            // 5. Removing own item succeeds
            var rmOwn = await httpA.PostAsJsonAsync("/api/v2/device/outbox/remove", new { id = ownId });
            rmOwn.EnsureSuccessStatusCode();

            // 6. Add another own item and clear own -> shared item survives
            await httpA.PostAsJsonAsync("/api/v2/device/outbox/add", new { kind = "genre", target_key = "Classical" });
            var clearResp = await httpA.PostAsJsonAsync("/api/v2/device/outbox/clear", new { });
            clearResp.EnsureSuccessStatusCode();
            using var clearDoc = JsonDocument.Parse(await clearResp.Content.ReadAsStringAsync());
            Assert.Equal(1, clearDoc.RootElement.GetProperty("removed_count").GetInt32());
            Assert.Single(server.Store.GetOutboxItemsExactScope("*"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UsbAutoSyncCoordinator_HonorsPerDeviceAutoSyncDisabled_ByUsbSerial()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_per_dev_usb_" + Guid.NewGuid().ToString("N"));
        try
        {
            CreateEmptyManifestDb(tempRoot);
            await using var server = new SyncHostServer(tempRoot, "pc-usb-host");
            server.Store.PairDeviceDirect("phone-muted", "Quiet Phone", out _);
            server.Store.UpdateDeviceUsbSerial("phone-muted", "SERIAL_MUTED");
            server.Store.SetSyncPolicy(new SyncPolicyConfig(UsbAutoSyncEnabled: false, MirrorPruneEnabled: false), "phone-muted");
            await server.StartAsync(port: 0, enableMdns: false);

            var fakeAdb = new MiniFakeAdbRunner();
            await using var coordinator = new UsbAutoSyncCoordinator(
                fakeAdb,
                _ => Task.FromResult<SyncHostServer?>(server),
                () => server,
                autoTriggerDebounce: TimeSpan.FromMilliseconds(20));
            coordinator.AutoSyncEnabled = true;
            coordinator.StartMonitoring();
            await fakeAdb.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

            fakeAdb.Emit(new AdbDeviceInfo("SERIAL_MUTED", "device"));
            await Task.Delay(120);
            Assert.Equal(0, fakeAdb.TriggerCount);

            // Second device with default policy still auto-syncs
            fakeAdb.Emit(new AdbDeviceInfo("SERIAL_MUTED", "device"), new AdbDeviceInfo("SERIAL_DEFAULT", "device"));
            await fakeAdb.Triggered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, fakeAdb.TriggerCount);
            Assert.Equal("SERIAL_DEFAULT", fakeAdb.LastSerial);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class MiniFakeAdbRunner : IUsbAdbRunner
    {
        private Action<IReadOnlyList<AdbDeviceInfo>>? _callback;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Triggered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int TriggerCount { get; private set; }
        public string? LastSerial { get; private set; }

        public string? ResolveAdbPath(string? customPath = null) => "adb.exe";
        public Task<string?> GetDeviceModelAsync(string serial, CancellationToken ct) => Task.FromResult<string?>(serial);
        public Task<string?> DetectTonewisePackageAsync(string serial, CancellationToken ct) => Task.FromResult<string?>("com.shawnshi.tonewise");
        public Task<bool> SetupReverseTunnelAsync(string serial, int remotePort, int localPort, CancellationToken ct) => Task.FromResult(true);
        public Task RemoveReverseTunnelAsync(string serial, int remotePort, CancellationToken ct) => Task.CompletedTask;
        public Task<int> DeleteForeignMusicFilesAsync(string serial, IReadOnlyList<string> relPaths, CancellationToken ct) => Task.FromResult(0);
        public Task<bool> TriggerPhoneLibraryRescanAsync(string serial, string packageName, string nonce, CancellationToken ct) => Task.FromResult(true);
        public Task<UsbDirectPushSummary> PushFilesDirectAsync(string serial, IReadOnlyList<UsbDirectPushTrackSpec> tracks, IReadOnlyList<UsbDirectPushCoverSpec> covers, string? remoteMusicRoot, Func<UsbDirectPushProgress, Task>? onProgress, CancellationToken ct) =>
            Task.FromResult(new UsbDirectPushSummary(false, [], [], 0, 0, 0, 0, 0, null));

        public Task<(bool Ok, string Detail)> TriggerPhoneUsbSyncAsync(string serial, string packageName, int port, string nonce, string hostId, bool allowAutoPair, CancellationToken ct)
        {
            TriggerCount++;
            LastSerial = serial;
            Triggered.TrySetResult();
            return Task.FromResult((true, "ok"));
        }

        public async Task TrackDevicesAsync(Action<IReadOnlyList<AdbDeviceInfo>> onDevicesChanged, Action<string>? onStatusLog, CancellationToken ct)
        {
            _callback = onDevicesChanged;
            Ready.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        }

        public void Emit(params AdbDeviceInfo[] devices) => _callback?.Invoke(devices);
    }
}

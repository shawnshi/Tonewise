using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost;

public sealed record PairedDeviceRecord(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("token_hash_sha256")] string TokenHashSha256,
    [property: JsonPropertyName("paired_at_ms")] long PairedAtMs,
    [property: JsonPropertyName("last_sync_ms")] long LastSyncMs,
    [property: JsonPropertyName("last_usb_serial")] string? LastUsbSerial = null
);

public sealed record SyncOutboxItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("target_key")] string TargetKey,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("track_uids")] IReadOnlyList<string> TrackUids,
    [property: JsonPropertyName("created_at_ms")] long CreatedAtMs,
    [property: JsonPropertyName("completed_device_ids")] IReadOnlyList<string>? CompletedDeviceIds = null
);

public sealed record ResolvedSyncTrack(
    [property: JsonPropertyName("track_uid")] string TrackUid,
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("target_rel_path")] string TargetRelPath,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("album")] string Album,
    [property: JsonPropertyName("album_artist")] string AlbumArtist,
    [property: JsonPropertyName("genre")] string Genre,
    [property: JsonPropertyName("duration_ms")] int DurationMs,
    [property: JsonPropertyName("file_size")] long FileSize,
    [property: JsonPropertyName("mtime_ms")] long MtimeMs,
    [property: JsonPropertyName("has_cover")] bool HasCover,
    [property: JsonPropertyName("source_outbox_ids")] IReadOnlyList<string> SourceOutboxIds,
    [property: JsonPropertyName("header_blake3")] string HeaderBlake3 = "",
    [property: JsonPropertyName("audio_frame_blake3")] string AudioFrameBlake3 = ""
);

public sealed record ResolvedSyncPlaylist(
    [property: JsonPropertyName("outbox_id")] string OutboxId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("rel_paths")] IReadOnlyList<string> RelPaths,
    [property: JsonPropertyName("track_uids")] IReadOnlyList<string> TrackUids
);

public sealed record SyncPolicyConfig(
    [property: JsonPropertyName("mirror_prune_enabled")] bool MirrorPruneEnabled = false,
    [property: JsonPropertyName("prune_scope")] string PruneScope = "managed_only",
    [property: JsonPropertyName("target_root")] string TargetRoot = "Music",
    [property: JsonPropertyName("allow_adb_foreign_delete_fallback")] bool AllowAdbForeignDeleteFallback = false,
    [property: JsonPropertyName("large_prune_confirm_threshold_count")] int LargePruneConfirmThresholdCount = 20,
    [property: JsonPropertyName("large_prune_confirm_threshold_ratio")] double LargePruneConfirmThresholdRatio = 0.30,
    [property: JsonPropertyName("usb_auto_sync_enabled")] bool UsbAutoSyncEnabled = true
);

public enum DeviceOutboxRemoveResult
{
    Removed,
    NotFound,
    SharedReadOnly
}

public sealed record ResolvedSyncPolicy(
    [property: JsonPropertyName("mirror_prune_enabled")] bool MirrorPruneEnabled,
    [property: JsonPropertyName("prune_scope")] string PruneScope,
    [property: JsonPropertyName("target_root")] string TargetRoot,
    [property: JsonPropertyName("outbox_authoritative")] bool OutboxAuthoritative,
    [property: JsonPropertyName("missing_source_count")] int MissingSourceCount,
    [property: JsonPropertyName("expected_playlist_names")] IReadOnlyList<string> ExpectedPlaylistNames,
    [property: JsonPropertyName("large_prune_confirm_threshold_count")] int LargePruneConfirmThresholdCount = 20,
    [property: JsonPropertyName("large_prune_confirm_threshold_ratio")] double LargePruneConfirmThresholdRatio = 0.30,
    [property: JsonPropertyName("prune_confirmed_for_session")] bool PruneConfirmedForSession = false
);

public sealed record ResolvedOutboxPayload(
    [property: JsonPropertyName("host_name")] string HostName,
    [property: JsonPropertyName("generated_at_ms")] long GeneratedAtMs,
    [property: JsonPropertyName("items")] IReadOnlyList<SyncOutboxItem> Items,
    [property: JsonPropertyName("tracks")] IReadOnlyList<ResolvedSyncTrack> Tracks,
    [property: JsonPropertyName("playlists")] IReadOnlyList<ResolvedSyncPlaylist> Playlists,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("duplicate_track_count")] int DuplicateTrackCount = 0,
    [property: JsonPropertyName("sync_policy")] ResolvedSyncPolicy? SyncPolicy = null
);

public sealed record CatalogEntry(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("track_count")] int TrackCount,
    [property: JsonPropertyName("total_bytes")] long TotalBytes
);

public sealed record OutboxSummary(int ItemCount, int TrackCount, long TotalBytes, int DuplicateTrackCount = 0, int MissingSourceCount = 0);

public enum PairAttemptStatus
{
    Success,
    InvalidCode,
    LockedOut
}

public sealed partial class SyncOutboxAndPairingStore
{
    private static readonly TimeSpan PairingCodeTtl = TimeSpan.FromMinutes(10);
    private const int MaxFailedPairAttempts = 5;
    private const int MaxGlobalFailedPairAttempts = 15;
    private static readonly TimeSpan PairLockoutDuration = TimeSpan.FromSeconds(60);

    private static readonly string[] CoverCandidateNames =
    [
        "cover.jpg", "cover.jpeg", "cover.png", "folder.jpg", "folder.png", "front.jpg", "front.png"
    ];

    private static readonly JsonSerializerOptions JsonWriteOptions = new() { WriteIndented = true };

    private readonly string _musicRoot;
    private readonly string _tonewiseDir;
    private readonly string _devicesPath;
    private readonly string _outboxPath;
    private readonly string _identityPath;
    private readonly string _syncPolicyPath;
    private readonly string _deviceSyncPoliciesPath;
    private readonly Lock _gate = new();
    private readonly Lock _resolveCacheLock = new();
    private readonly record struct ManifestFileStamp(bool Exists, long DbTicks, long DbLength, long WalTicks, long WalLength);
    private readonly record struct PlaylistFileStamp(long LastWriteTicks, long Length);
    private ManifestFileStamp _cachedManifestStamp;
    private List<ManifestTrackRow>? _cachedManifestRows;
    private PlaylistTrackMatcher.LibraryIndex? _cachedLibraryIndex;
    private readonly Dictionary<string, (PlaylistFileStamp Stamp, PlaylistDocument Doc)> _cachedPlaylists =
        new(StringComparer.OrdinalIgnoreCase);
    private long _outboxMutationVersion;
    private long _syncPolicyVersion;
    private string? _cachedHostId;
    private SyncPolicyConfig? _cachedSyncPolicy;
    private (long WriteTicks, long Length, string Sha256Hex)? _cachedSyncPolicyStamp;
    private Dictionary<string, SyncPolicyConfig>? _cachedDeviceSyncPolicies;
    private (long WriteTicks, long Length, string Sha256Hex)? _cachedDeviceSyncPoliciesStamp;
    private Dictionary<string, ManifestTrackRow>? _cachedRowsByUid;
    private sealed record CachedResolvedOutbox(
        ManifestFileStamp ManifestStamp,
        long OutboxFileTicks,
        long OutboxFileLength,
        long OutboxMutationVersion,
        long SyncPolicyVersion,
        string PlaylistStampsFingerprint,
        DateTime ComputedAtUtc,
        ResolvedOutboxPayload Payload);
    private readonly Dictionary<string, CachedResolvedOutbox> _cachedResolvedOutboxes =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ResolvedOutboxCacheTtl = TimeSpan.FromSeconds(15);
    private string _pairingCode;
    private DateTimeOffset _pairingCodeIssuedAtUtc;
    private int _globalFailedPairAttempts;
    private readonly Dictionary<string, (int FailedAttempts, DateTimeOffset LockedUntilUtc, DateTimeOffset LastFailedUtc)> _pairLockoutsByClient =
        new(StringComparer.OrdinalIgnoreCase);
    private List<PairedDeviceRecord>? _cachedDevices;
    private long _cachedDevicesWriteTicks = -1;
    private long _cachedDevicesLength = -1;
    private string _cachedDevicesSha256Hex = "";

    public SyncOutboxAndPairingStore(string musicRoot)
    {
        _musicRoot = musicRoot;
        _tonewiseDir = Path.Combine(musicRoot, ".tonewise");
        _devicesPath = Path.Combine(_tonewiseDir, "paired_devices.json");
        _outboxPath = Path.Combine(_tonewiseDir, "sync_outbox.json");
        _identityPath = Path.Combine(_tonewiseDir, "host_identity.json");
        _syncPolicyPath = Path.Combine(_tonewiseDir, "sync_policy.json");
        _deviceSyncPoliciesPath = Path.Combine(_tonewiseDir, "device_sync_policies.json");
        _pairingCode = GenerateSixDigitCode();
        _pairingCodeIssuedAtUtc = DateTimeOffset.UtcNow;
    }

    public string HostId
    {
        get
        {
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(_cachedHostId))
                    return _cachedHostId;

                if (File.Exists(_identityPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(_identityPath, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("host_id", out var idEl))
                        {
                            string? existing = idEl.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(existing))
                            {
                                _cachedHostId = existing;
                                return existing;
                            }
                        }
                    }
                    catch
                    {
                        // Regenerate corrupt host identity file
                    }
                }

                string generated = Guid.NewGuid().ToString("D");
                Directory.CreateDirectory(_tonewiseDir);
                string payload = JsonSerializer.Serialize(new { host_id = generated }, JsonWriteOptions);
                WriteTextAtomic(_identityPath, payload + "\n");
                _cachedHostId = generated;
                return generated;
            }
        }
    }

    private static (long WriteTicks, long Length, string Sha256Hex) ReadFileStamp(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) return (0L, -1L, "");
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        string hex = Convert.ToHexStringLower(SHA256.HashData(fs));
        return (fi.LastWriteTimeUtc.Ticks, fi.Length, hex);
    }

    public SyncPolicyConfig GetSyncPolicy(string? deviceId = null)
    {
        lock (_gate)
        {
            string? cleanDevice = NormalizePolicyDeviceKey(deviceId);
            if (cleanDevice is not null)
            {
                var perDevice = LoadDeviceSyncPoliciesUnlocked();
                if (perDevice.TryGetValue(cleanDevice, out var overridePolicy))
                {
                    return overridePolicy;
                }
            }
            return LoadGlobalSyncPolicyUnlocked();
        }
    }

    public SyncPolicyConfig SetSyncPolicy(SyncPolicyConfig policy, string? deviceId = null)
    {
        var normalized = NormalizeSyncPolicy(policy ?? new SyncPolicyConfig());
        lock (_gate)
        {
            string? cleanDevice = NormalizePolicyDeviceKey(deviceId);
            if (cleanDevice is not null)
            {
                var perDevice = LoadDeviceSyncPoliciesUnlocked();
                perDevice[cleanDevice] = normalized;
                SaveDeviceSyncPoliciesUnlocked(perDevice);
                Interlocked.Increment(ref _syncPolicyVersion);
                return normalized;
            }

            Directory.CreateDirectory(_tonewiseDir);
            string json = JsonSerializer.Serialize(normalized, JsonWriteOptions);
            WriteTextAtomic(_syncPolicyPath, json + "\n");
            _cachedSyncPolicy = normalized;
            try { _cachedSyncPolicyStamp = ReadFileStamp(_syncPolicyPath); } catch { _cachedSyncPolicyStamp = null; }
            Interlocked.Increment(ref _syncPolicyVersion);
            return normalized;
        }
    }

    public bool HasCustomSyncPolicy(string? deviceId)
    {
        string? cleanDevice = NormalizePolicyDeviceKey(deviceId);
        if (cleanDevice is null) return false;
        lock (_gate)
        {
            return LoadDeviceSyncPoliciesUnlocked().ContainsKey(cleanDevice);
        }
    }

    public bool ResetDeviceSyncPolicy(string deviceId)
    {
        string? cleanDevice = NormalizePolicyDeviceKey(deviceId);
        if (cleanDevice is null) return false;
        lock (_gate)
        {
            var perDevice = LoadDeviceSyncPoliciesUnlocked();
            if (!perDevice.Remove(cleanDevice)) return false;
            SaveDeviceSyncPoliciesUnlocked(perDevice);
            Interlocked.Increment(ref _syncPolicyVersion);
            return true;
        }
    }

    public void UpdateDeviceUsbSerial(string deviceId, string? usbSerial)
    {
        string cleanDevice = (deviceId ?? "").Trim();
        string? cleanSerial = string.IsNullOrWhiteSpace(usbSerial) ? null : usbSerial.Trim();
        if (cleanDevice.Length == 0) return;
        lock (_gate)
        {
            var devices = LoadDevicesUnlocked();
            bool changed = false;
            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                if (string.Equals(d.DeviceId, cleanDevice, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(d.LastUsbSerial, cleanSerial, StringComparison.Ordinal))
                    {
                        devices[i] = d with { LastUsbSerial = cleanSerial };
                        changed = true;
                    }
                }
                else if (cleanSerial is not null
                    && string.Equals(d.LastUsbSerial, cleanSerial, StringComparison.OrdinalIgnoreCase))
                {
                    devices[i] = d with { LastUsbSerial = null };
                    changed = true;
                }
            }
            if (changed)
            {
                SaveDevicesUnlocked(devices);
            }
        }
    }

    public PairedDeviceRecord? FindDeviceByUsbSerial(string? usbSerial)
    {
        if (string.IsNullOrWhiteSpace(usbSerial)) return null;
        string cleanSerial = usbSerial.Trim();
        lock (_gate)
        {
            return LoadDevicesUnlocked().FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d.LastUsbSerial)
                && string.Equals(d.LastUsbSerial.Trim(), cleanSerial, StringComparison.OrdinalIgnoreCase));
        }
    }

    public SyncPolicyConfig GetSyncPolicyForUsbSerial(string? usbSerial)
    {
        var dev = FindDeviceByUsbSerial(usbSerial);
        return GetSyncPolicy(dev?.DeviceId);
    }

    private SyncPolicyConfig LoadGlobalSyncPolicyUnlocked()
    {
        if (File.Exists(_syncPolicyPath))
        {
            try
            {
                var stamp = ReadFileStamp(_syncPolicyPath);
                if (_cachedSyncPolicy is not null && _cachedSyncPolicyStamp == stamp)
                {
                    return _cachedSyncPolicy;
                }
                var loaded = JsonSerializer.Deserialize<SyncPolicyConfig>(File.ReadAllText(_syncPolicyPath, Encoding.UTF8));
                if (loaded is not null)
                {
                    _cachedSyncPolicy = NormalizeSyncPolicy(loaded);
                    _cachedSyncPolicyStamp = stamp;
                    return _cachedSyncPolicy;
                }
            }
            catch
            {
                // Fall back to default policy if corrupt
            }
        }
        else if (_cachedSyncPolicy is not null && _cachedSyncPolicyStamp is null)
        {
            return _cachedSyncPolicy;
        }

        _cachedSyncPolicy = new SyncPolicyConfig();
        _cachedSyncPolicyStamp = null;
        return _cachedSyncPolicy;
    }

    private Dictionary<string, SyncPolicyConfig> LoadDeviceSyncPoliciesUnlocked()
    {
        if (!File.Exists(_deviceSyncPoliciesPath))
        {
            _cachedDeviceSyncPolicies = new Dictionary<string, SyncPolicyConfig>(StringComparer.OrdinalIgnoreCase);
            _cachedDeviceSyncPoliciesStamp = null;
            return new Dictionary<string, SyncPolicyConfig>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            var stamp = ReadFileStamp(_deviceSyncPoliciesPath);
            if (_cachedDeviceSyncPolicies is not null && _cachedDeviceSyncPoliciesStamp == stamp)
            {
                return new Dictionary<string, SyncPolicyConfig>(_cachedDeviceSyncPolicies, StringComparer.OrdinalIgnoreCase);
            }
            var raw = JsonSerializer.Deserialize<Dictionary<string, SyncPolicyConfig>>(File.ReadAllText(_deviceSyncPoliciesPath, Encoding.UTF8)) ?? [];
            var normalized = new Dictionary<string, SyncPolicyConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in raw)
            {
                string? key = NormalizePolicyDeviceKey(kv.Key);
                if (key is not null && kv.Value is not null)
                {
                    normalized[key] = NormalizeSyncPolicy(kv.Value);
                }
            }
            _cachedDeviceSyncPolicies = normalized;
            _cachedDeviceSyncPoliciesStamp = stamp;
            return new Dictionary<string, SyncPolicyConfig>(normalized, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, SyncPolicyConfig>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveDeviceSyncPoliciesUnlocked(Dictionary<string, SyncPolicyConfig> policies)
    {
        Directory.CreateDirectory(_tonewiseDir);
        string json = JsonSerializer.Serialize(policies, JsonWriteOptions);
        WriteTextAtomic(_deviceSyncPoliciesPath, json + "\n");
        _cachedDeviceSyncPolicies = new Dictionary<string, SyncPolicyConfig>(policies, StringComparer.OrdinalIgnoreCase);
        try { _cachedDeviceSyncPoliciesStamp = ReadFileStamp(_deviceSyncPoliciesPath); } catch { _cachedDeviceSyncPoliciesStamp = null; }
    }

    private static string? NormalizePolicyDeviceKey(string? deviceId)
    {
        string clean = (deviceId ?? "").Trim();
        if (clean.Length == 0 || string.Equals(clean, "*", StringComparison.Ordinal))
            return null;
        return clean;
    }

    private static SyncPolicyConfig NormalizeSyncPolicy(SyncPolicyConfig raw)
    {
        string scope = string.Equals(raw.PruneScope?.Trim(), "music_folder_all", StringComparison.OrdinalIgnoreCase)
            ? "music_folder_all"
            : "managed_only";
        int thresholdCount = Math.Max(1, raw.LargePruneConfirmThresholdCount);
        double thresholdRatio = double.IsFinite(raw.LargePruneConfirmThresholdRatio)
            ? Math.Clamp(raw.LargePruneConfirmThresholdRatio, 0.05, 1.0)
            : 0.30;
        return raw with
        {
            PruneScope = scope,
            TargetRoot = "Music",
            LargePruneConfirmThresholdCount = thresholdCount,
            LargePruneConfirmThresholdRatio = thresholdRatio,
        };
    }

    public string CurrentPairingCode
    {
        get
        {
            lock (_gate)
            {
                RotatePairingCodeIfExpiredUnlocked(DateTimeOffset.UtcNow);
                return _pairingCode;
            }
        }
    }

    public string RegeneratePairingCode()
    {
        lock (_gate)
        {
            _pairingCode = GenerateSixDigitCode();
            _pairingCodeIssuedAtUtc = DateTimeOffset.UtcNow;
            _globalFailedPairAttempts = 0;
            _pairLockoutsByClient.Clear();
            return _pairingCode;
        }
    }

    public bool TryPair(
        string? code,
        string? deviceId,
        string? deviceName,
        out string? issuedToken,
        out PairedDeviceRecord? device,
        string? clientKey = null) =>
        TryPairWithStatus(code, deviceId, deviceName, out issuedToken, out device, out _, clientKey) == PairAttemptStatus.Success;

    public PairAttemptStatus TryPairWithStatus(
        string? code,
        string? deviceId,
        string? deviceName,
        out string? issuedToken,
        out PairedDeviceRecord? device,
        out int retryAfterSeconds,
        string? clientKey = null)
    {
        issuedToken = null;
        device = null;
        retryAfterSeconds = 0;

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(deviceId))
            return PairAttemptStatus.InvalidCode;

        string submitted = code.Trim();
        string cleanDeviceId = SanitizeDeviceId(deviceId);
        if (string.IsNullOrEmpty(cleanDeviceId)) return PairAttemptStatus.InvalidCode;
        string cleanName = string.IsNullOrWhiteSpace(deviceName) ? cleanDeviceId : deviceName.Trim();
        string bucketKey = string.IsNullOrWhiteSpace(clientKey) ? "global" : clientKey.Trim();

        lock (_gate)
        {
            var nowUtc = DateTimeOffset.UtcNow;
            if (_pairLockoutsByClient.Count > 256)
            {
                var staleKeys = _pairLockoutsByClient
                    .Where(kv =>
                        (kv.Value.LockedUntilUtc != DateTimeOffset.MinValue && kv.Value.LockedUntilUtc <= nowUtc)
                        || (kv.Value.LockedUntilUtc == DateTimeOffset.MinValue && kv.Value.LastFailedUtc <= nowUtc - PairLockoutDuration))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string k in staleKeys) _pairLockoutsByClient.Remove(k);

                if (_pairLockoutsByClient.Count > 256)
                {
                    int overflow = _pairLockoutsByClient.Count - 256;
                    var oldestKeys = _pairLockoutsByClient
                        .OrderBy(kv => kv.Value.LastFailedUtc)
                        .Take(overflow)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (string k in oldestKeys) _pairLockoutsByClient.Remove(k);
                }
            }

            if (_pairLockoutsByClient.TryGetValue(bucketKey, out var state) && nowUtc < state.LockedUntilUtc)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((state.LockedUntilUtc - nowUtc).TotalSeconds));
                return PairAttemptStatus.LockedOut;
            }

            RotatePairingCodeIfExpiredUnlocked(nowUtc);

            if (!ConstantTimeEqualsUtf8(submitted, _pairingCode))
            {
                _globalFailedPairAttempts++;
                if (_globalFailedPairAttempts >= MaxGlobalFailedPairAttempts)
                {
                    _pairingCode = GenerateSixDigitCode();
                    _pairingCodeIssuedAtUtc = nowUtc;
                    _globalFailedPairAttempts = 0;
                    // Rotate global code on brute-force threshold, but preserve all existing IP lockouts
                    // and lock out the triggering client instead of clearing _pairLockoutsByClient.
                    DateTimeOffset lockedUntilGlobal = nowUtc + PairLockoutDuration;
                    _pairLockoutsByClient[bucketKey] = (0, lockedUntilGlobal, nowUtc);
                    retryAfterSeconds = (int)PairLockoutDuration.TotalSeconds;
                    return PairAttemptStatus.LockedOut;
                }

                int failed = (state.LockedUntilUtc <= nowUtc ? state.FailedAttempts : 0) + 1;
                if (failed >= MaxFailedPairAttempts)
                {
                    DateTimeOffset lockedUntil = nowUtc + PairLockoutDuration;
                    _pairLockoutsByClient[bucketKey] = (0, lockedUntil, nowUtc);
                    retryAfterSeconds = (int)PairLockoutDuration.TotalSeconds;
                    return PairAttemptStatus.LockedOut;
                }
                _pairLockoutsByClient[bucketKey] = (failed, DateTimeOffset.MinValue, nowUtc);
                return PairAttemptStatus.InvalidCode;
            }

            string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            string tokenHash = ComputeTokenHashHex(token);
            long now = nowUtc.ToUnixTimeMilliseconds();

            var devices = LoadDevicesUnlocked();
            int existingIdx = devices.FindIndex(d => string.Equals(d.DeviceId, cleanDeviceId, StringComparison.OrdinalIgnoreCase));
            string? prevSerial = existingIdx >= 0 ? devices[existingIdx].LastUsbSerial : null;
            devices.RemoveAll(d => string.Equals(d.DeviceId, cleanDeviceId, StringComparison.OrdinalIgnoreCase));
            var record = new PairedDeviceRecord(cleanDeviceId, cleanName, tokenHash, now, 0, prevSerial);
            devices.Add(record);
            SaveDevicesUnlocked(devices);

            // Rotate pairing code after successful pairing to prevent stale code reuse
            _pairingCode = GenerateSixDigitCode();
            _pairingCodeIssuedAtUtc = nowUtc;
            _globalFailedPairAttempts = 0;
            _pairLockoutsByClient.Remove(bucketKey);

            issuedToken = token;
            device = record;
            return PairAttemptStatus.Success;
        }
    }

    public PairedDeviceRecord PairDeviceDirect(
        string deviceId,
        string? deviceName,
        out string issuedToken)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device ID is required.", nameof(deviceId));
        string cleanDeviceId = SanitizeDeviceId(deviceId);
        if (string.IsNullOrEmpty(cleanDeviceId))
            throw new ArgumentException("Device ID is invalid.", nameof(deviceId));
        string cleanName = string.IsNullOrWhiteSpace(deviceName) ? cleanDeviceId : deviceName.Trim();

        lock (_gate)
        {
            string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            string tokenHash = ComputeTokenHashHex(token);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var devices = LoadDevicesUnlocked();
            int existingIdx = devices.FindIndex(d => string.Equals(d.DeviceId, cleanDeviceId, StringComparison.OrdinalIgnoreCase));
            string? prevSerial = existingIdx >= 0 ? devices[existingIdx].LastUsbSerial : null;
            devices.RemoveAll(d => string.Equals(d.DeviceId, cleanDeviceId, StringComparison.OrdinalIgnoreCase));
            var record = new PairedDeviceRecord(cleanDeviceId, cleanName, tokenHash, now, 0, prevSerial);
            devices.Add(record);
            SaveDevicesUnlocked(devices);

            issuedToken = token;
            return record;
        }
    }

    private void RotatePairingCodeIfExpiredUnlocked(DateTimeOffset nowUtc)
    {
        if (nowUtc - _pairingCodeIssuedAtUtc >= PairingCodeTtl)
        {
            _pairingCode = GenerateSixDigitCode();
            _pairingCodeIssuedAtUtc = nowUtc;
            _globalFailedPairAttempts = 0;
            foreach (var kv in _pairLockoutsByClient.ToList())
            {
                bool lockoutExpired =
                    (kv.Value.LockedUntilUtc != DateTimeOffset.MinValue && kv.Value.LockedUntilUtc <= nowUtc)
                    || (kv.Value.LockedUntilUtc == DateTimeOffset.MinValue && nowUtc - kv.Value.LastFailedUtc >= PairLockoutDuration);
                if (lockoutExpired)
                {
                    _pairLockoutsByClient.Remove(kv.Key);
                }
            }
        }
    }

    public bool ValidateBearerToken(string? authorizationHeader, out PairedDeviceRecord? device)
    {
        device = null;
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return false;

        string trimmed = authorizationHeader.Trim();
        if (!trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        string token = trimmed["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(token)) return false;

        string candidateHash = ComputeTokenHashHex(token);
        lock (_gate)
        {
            var devices = LoadDevicesUnlocked();
            foreach (var d in devices)
            {
                if (ConstantTimeEqualsUtf8(candidateHash, d.TokenHashSha256))
                {
                    device = d;
                    return true;
                }
            }
        }
        return false;
    }

    public IReadOnlyList<PairedDeviceRecord> GetPairedDevices()
    {
        lock (_gate)
        {
            return LoadDevicesUnlocked();
        }
    }

    public void TouchDeviceSync(string deviceId, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (_gate)
        {
            var devices = LoadDevicesUnlocked();
            int idx = devices.FindIndex(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                devices[idx] = devices[idx] with { LastSyncMs = nowMs };
                SaveDevicesUnlocked(devices);
            }
        }
    }

    public bool UnpairDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        string cleanDevice = deviceId.Trim();
        lock (_gate)
        {
            var devices = LoadDevicesUnlocked();
            int removed = devices.RemoveAll(d => string.Equals((d.DeviceId ?? "").Trim(), cleanDevice, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveDevicesUnlocked(devices);
            }

            var items = LoadOutboxUnlocked();
            int removedOutbox = items.RemoveAll(i => string.Equals((i.DeviceId ?? "").Trim(), cleanDevice, StringComparison.OrdinalIgnoreCase));
            bool modifiedWildcards = false;
            if (devices.Count > 0)
            {
                for (int k = items.Count - 1; k >= 0; k--)
                {
                    var item = items[k];
                    if (string.Equals(item.Mode, "copy", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(item.DeviceId, "*", StringComparison.OrdinalIgnoreCase)
                        && item.CompletedDeviceIds is { Count: > 0 }
                        && devices.All(p => item.CompletedDeviceIds.Any(c => string.Equals(c.Trim(), p.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase))))
                    {
                        items.RemoveAt(k);
                        modifiedWildcards = true;
                        removedOutbox++;
                    }
                }
            }
            if (removedOutbox > 0 || modifiedWildcards)
            {
                SaveOutboxUnlocked(items);
            }

            var perDevicePolicies = LoadDeviceSyncPoliciesUnlocked();
            bool removedPolicy = perDevicePolicies.Remove(cleanDevice);
            if (removedPolicy)
            {
                SaveDeviceSyncPoliciesUnlocked(perDevicePolicies);
                Interlocked.Increment(ref _syncPolicyVersion);
            }

            return removed > 0 || removedOutbox > 0 || removedPolicy;
        }
    }

    public IReadOnlyList<SyncOutboxItem> GetOutboxItems(string? deviceId = null)
    {
        lock (_gate)
        {
            return FilterOutboxForDevice(LoadOutboxUnlocked(), deviceId);
        }
    }

    public IReadOnlyList<SyncOutboxItem> GetOutboxItemsExactScope(string scopeDeviceId)
    {
        string clean = string.IsNullOrWhiteSpace(scopeDeviceId) ? "*" : scopeDeviceId.Trim();
        lock (_gate)
        {
            var all = LoadOutboxUnlocked();
            if (string.Equals(clean, "*", StringComparison.Ordinal))
            {
                return all
                    .Where(i => string.Equals(i.DeviceId, "*", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(i => i.CreatedAtMs)
                    .ToList();
            }
            return FilterOutboxForDevice(all, clean);
        }
    }

    public SyncOutboxItem EnqueuePlaylist(string playlistName, string deviceId = "*", string mode = "subscribe") =>
        UpsertEntityOutboxItem("playlist", playlistName, $"歌单：{playlistName}", NormalizeMode(mode, "subscribe"), deviceId);

    public IReadOnlyList<SyncOutboxItem> EnqueuePlaylists(
        IEnumerable<string> playlistNames,
        string deviceId = "*",
        string mode = "subscribe")
    {
        var distinctNames = playlistNames?
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (distinctNames.Count == 0) return [];

        string cleanDevice = string.IsNullOrWhiteSpace(deviceId) ? "*" : deviceId.Trim();
        string resolvedMode = NormalizeMode(mode, "subscribe");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var upserted = new List<SyncOutboxItem>(distinctNames.Count);
            foreach (string name in distinctNames)
            {
                upserted.Add(UpsertEntityOutboxItemUnlocked(
                    items, "playlist", name, $"歌单：{name}", resolvedMode, cleanDevice, now));
            }
            SaveOutboxUnlocked(items);
            return upserted;
        }
    }

    public SyncOutboxItem EnqueueGenre(string genre, string deviceId = "*", string mode = "subscribe") =>
        UpsertEntityOutboxItem("genre", genre, $"流派：{genre}", NormalizeMode(mode, "subscribe"), deviceId);

    public SyncOutboxItem EnqueueArtist(string artist, string deviceId = "*", string mode = "subscribe") =>
        UpsertEntityOutboxItem("artist", artist, $"艺人：{artist}", NormalizeMode(mode, "subscribe"), deviceId);

    public SyncOutboxItem EnqueueAlbum(string album, string deviceId = "*", string mode = "subscribe") =>
        UpsertEntityOutboxItem("album", album, $"专辑：{album}", NormalizeMode(mode, "subscribe"), deviceId);

    public SyncOutboxItem EnqueueTracks(
        IReadOnlyList<string> trackUids,
        string displayName,
        string deviceId = "*",
        string mode = "copy")
    {
        var distinctUids = trackUids
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string normalizedDevice = string.IsNullOrWhiteSpace(deviceId) ? "*" : deviceId.Trim();
        string resolvedMode = NormalizeMode(mode, "copy");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var entry = new SyncOutboxItem(
                Id: "ob_" + Guid.NewGuid().ToString("N")[..12],
                DeviceId: normalizedDevice,
                Kind: "tracks",
                TargetKey: distinctUids.Count == 1 ? distinctUids[0] : $"batch:{distinctUids.Count}",
                DisplayName: string.IsNullOrWhiteSpace(displayName) ? $"自选 {distinctUids.Count} 首曲目" : displayName.Trim(),
                Mode: resolvedMode,
                TrackUids: distinctUids,
                CreatedAtMs: now
            );
            items.Add(entry);
            SaveOutboxUnlocked(items);
            return entry;
        }
    }

    public bool RemoveOutboxItem(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            int removed = items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveOutboxUnlocked(items);
                return true;
            }
            return false;
        }
    }

    public int RemovePlaylistOutboxItemsByName(string playlistName)
    {
        string target = (playlistName ?? "").Trim();
        if (target.Length == 0) return 0;
        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            int removed = items.RemoveAll(i =>
                string.Equals(i.Kind, "playlist", StringComparison.OrdinalIgnoreCase)
                && string.Equals((i.TargetKey ?? "").Trim(), target, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveOutboxUnlocked(items);
            }
            return removed;
        }
    }

    public (int ModifiedItems, int RemovedItems) RemoveDeletedTracksAndAlbumsFromOutbox(
        IReadOnlyCollection<string> deletedTrackUids,
        IReadOnlyCollection<string>? deletedAlbumKeys = null)
    {
        var uidSet = (deletedTrackUids ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var albumSet = (deletedAlbumKeys ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (uidSet.Count == 0 && albumSet.Count == 0)
            return (0, 0);

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            if (items.Count == 0)
                return (0, 0);

            int modified = 0;
            int removed = 0;
            bool changed = false;

            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (albumSet.Count > 0
                    && string.Equals(item.Kind, "album", StringComparison.OrdinalIgnoreCase)
                    && albumSet.Contains((item.TargetKey ?? "").Trim()))
                {
                    items.RemoveAt(i);
                    removed++;
                    changed = true;
                    continue;
                }

                if (uidSet.Count > 0 && item.TrackUids is { Count: > 0 })
                {
                    var remaining = item.TrackUids.Where(u => !uidSet.Contains(u)).ToList();
                    if (remaining.Count == item.TrackUids.Count)
                        continue;

                    if (remaining.Count == 0 && string.Equals(item.Kind, "tracks", StringComparison.OrdinalIgnoreCase))
                    {
                        items.RemoveAt(i);
                        removed++;
                    }
                    else
                    {
                        string nextTargetKey = string.Equals(item.Kind, "tracks", StringComparison.OrdinalIgnoreCase)
                            ? (remaining.Count == 1 ? remaining[0] : $"batch:{remaining.Count}")
                            : (item.TargetKey ?? "");
                        items[i] = item with
                        {
                            TargetKey = nextTargetKey,
                            TrackUids = remaining,
                        };
                        modified++;
                    }
                    changed = true;
                }
            }

            if (changed)
            {
                SaveOutboxUnlocked(items);
            }

            return (modified, removed);
        }
    }

    public int RemapTrackUids(IReadOnlyDictionary<string, string> oldToNewTrackUids)
    {
        if (oldToNewTrackUids is null || oldToNewTrackUids.Count == 0)
            return 0;

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            if (items.Count == 0)
                return 0;

            int modified = 0;
            bool changed = false;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.TrackUids is not { Count: > 0 })
                    continue;

                bool itemChanged = false;
                var remapped = new List<string>(item.TrackUids.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string uid in item.TrackUids)
                {
                    string resolved = oldToNewTrackUids.TryGetValue(uid, out string? replacement) && !string.IsNullOrWhiteSpace(replacement)
                        ? replacement
                        : uid;
                    if (!string.Equals(resolved, uid, StringComparison.Ordinal))
                    {
                        itemChanged = true;
                    }
                    if (seen.Add(resolved))
                    {
                        remapped.Add(resolved);
                    }
                }

                if (!itemChanged)
                    continue;

                string nextTargetKey = string.Equals(item.Kind, "tracks", StringComparison.OrdinalIgnoreCase) && remapped.Count == 1
                    ? remapped[0]
                    : (item.TargetKey ?? "");

                items[i] = item with
                {
                    TargetKey = nextTargetKey,
                    TrackUids = remapped,
                };
                modified++;
                changed = true;
            }

            if (changed)
            {
                SaveOutboxUnlocked(items);
            }

            return modified;
        }
    }

    public IReadOnlyList<string> PruneMissingPlaylistOutboxItems()
    {
        if (!Directory.Exists(_musicRoot)) return [];
        string playlistsDir = PlaylistStore.GetPlaylistsDirectory(_musicRoot);
        if (!Directory.Exists(playlistsDir)) return [];

        var headers = ListPlaylistFileHeaders(_musicRoot);
        var validNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in headers)
        {
            if (!string.IsNullOrWhiteSpace(h.Name)) validNames.Add(h.Name.Trim());
            if (!string.IsNullOrWhiteSpace(h.BaseName)) validNames.Add(h.BaseName.Trim());
        }

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var removedTargets = new List<string>();
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (!string.Equals(item.Kind, "playlist", StringComparison.OrdinalIgnoreCase)) continue;
                string key = (item.TargetKey ?? "").Trim();
                if (!validNames.Contains(key))
                {
                    removedTargets.Add(key.Length > 0 ? key : item.DisplayName);
                    items.RemoveAt(i);
                }
            }
            if (removedTargets.Count > 0)
            {
                SaveOutboxUnlocked(items);
            }
            removedTargets.Reverse();
            return removedTargets;
        }
    }

    public IReadOnlyList<string> PruneStaleOutboxItems()
    {
        if (!Directory.Exists(_musicRoot)) return [];

        string playlistsDir = PlaylistStore.GetPlaylistsDirectory(_musicRoot);
        bool canCheckPlaylists = Directory.Exists(playlistsDir);
        HashSet<string>? validPlaylistNames = null;
        if (canCheckPlaylists)
        {
            validPlaylistNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in ListPlaylistFileHeaders(_musicRoot))
            {
                if (!string.IsNullOrWhiteSpace(h.Name)) validPlaylistNames.Add(h.Name.Trim());
                if (!string.IsNullOrWhiteSpace(h.BaseName)) validPlaylistNames.Add(h.BaseName.Trim());
            }
        }

        var (rows, rowsByUid, _) = GetCachedManifestRowsAndIndex(requirePlaylistIndex: false);
        bool canCheckManifest = rows.Count > 0;
        HashSet<string>? validArtists = null;
        HashSet<string>? validAlbums = null;
        HashSet<string>? validGenres = null;
        if (canCheckManifest)
        {
            validArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            validAlbums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            validGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                foreach (string artist in r.AllArtists)
                {
                    if (!string.IsNullOrEmpty(artist)) validArtists.Add(artist);
                }
                validAlbums.Add(string.IsNullOrWhiteSpace(r.Album) ? "" : r.Album.Trim());
                validGenres.Add(string.IsNullOrWhiteSpace(r.Genre) ? "" : r.Genre.Trim());
            }
        }

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var removedLabels = new List<string>();
            bool changed = false;

            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                string key = (item.TargetKey ?? "").Trim();
                string label = key.Length > 0 ? key : item.DisplayName;

                switch (item.Kind.ToLowerInvariant())
                {
                    case "playlist":
                        if (canCheckPlaylists && !validPlaylistNames!.Contains(key))
                        {
                            removedLabels.Add($"歌单：{label}");
                            items.RemoveAt(i);
                            changed = true;
                        }
                        break;

                    case "artist":
                        if (canCheckManifest)
                        {
                            string norm = ArtistEntitySplitter.NormalizePerformerName(key);
                            if (string.IsNullOrEmpty(norm) || !validArtists!.Contains(norm))
                            {
                                removedLabels.Add($"艺人：{label}");
                                items.RemoveAt(i);
                                changed = true;
                            }
                        }
                        break;

                    case "album":
                        if (canCheckManifest && (string.IsNullOrEmpty(key) || !validAlbums!.Contains(key)))
                        {
                            removedLabels.Add($"专辑：{label}");
                            items.RemoveAt(i);
                            changed = true;
                        }
                        break;

                    case "genre":
                        if (canCheckManifest)
                        {
                            bool matchUnlabeled = string.Equals(item.TargetKey, "(未标注流派)", StringComparison.OrdinalIgnoreCase);
                            string gKey = matchUnlabeled ? "" : key;
                            if (!validGenres!.Contains(gKey))
                            {
                                removedLabels.Add($"流派：{label}");
                                items.RemoveAt(i);
                                changed = true;
                            }
                        }
                        break;

                    case "tracks":
                        if (canCheckManifest)
                        {
                            var aliveUids = item.TrackUids.Where(uid => rowsByUid.ContainsKey(uid)).ToList();
                            if (aliveUids.Count == 0)
                            {
                                removedLabels.Add($"曲目：{item.DisplayName}");
                                items.RemoveAt(i);
                                changed = true;
                            }
                            else if (aliveUids.Count < item.TrackUids.Count)
                            {
                                int dropped = item.TrackUids.Count - aliveUids.Count;
                                items[i] = item with { TrackUids = aliveUids };
                                removedLabels.Add($"曲目：{item.DisplayName}（移除 {dropped} 首缺失曲目）");
                                changed = true;
                            }
                        }
                        break;
                }
            }

            if (changed)
            {
                SaveOutboxUnlocked(items);
            }

            removedLabels.Reverse();
            return removedLabels;
        }
    }

    public void ClearOutbox()
    {
        lock (_gate)
        {
            SaveOutboxUnlocked([]);
        }
    }

    public int ClearOutboxForDevice(string deviceId)
    {
        string cleanDevice = string.IsNullOrWhiteSpace(deviceId) ? "*" : deviceId.Trim();
        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            int removed = items.RemoveAll(i =>
                string.Equals((i.DeviceId ?? "*").Trim(), cleanDevice, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveOutboxUnlocked(items);
            }
            return removed;
        }
    }

    public DeviceOutboxRemoveResult RemoveOutboxItemForDevice(string id, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(id)) return DeviceOutboxRemoveResult.NotFound;
        string cleanId = id.Trim();
        string cleanDevice = string.IsNullOrWhiteSpace(deviceId) ? "*" : deviceId.Trim();
        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            int idx = items.FindIndex(i => string.Equals(i.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return DeviceOutboxRemoveResult.NotFound;
            string owner = string.IsNullOrWhiteSpace(items[idx].DeviceId) ? "*" : items[idx].DeviceId.Trim();
            if (string.Equals(owner, "*", StringComparison.Ordinal)
                && !string.Equals(cleanDevice, "*", StringComparison.Ordinal))
            {
                return DeviceOutboxRemoveResult.SharedReadOnly;
            }
            if (!string.Equals(owner, cleanDevice, StringComparison.OrdinalIgnoreCase))
            {
                return DeviceOutboxRemoveResult.NotFound;
            }
            items.RemoveAt(idx);
            SaveOutboxUnlocked(items);
            return DeviceOutboxRemoveResult.Removed;
        }
    }

    public int PromoteCopyItemsToSubscribe(string? deviceId = null)
    {
        string? cleanFilter = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            int converted = 0;
            for (int i = 0; i < items.Count; i++)
            {
                bool deviceMatch = cleanFilter is null
                    || string.Equals((items[i].DeviceId ?? "*").Trim(), cleanFilter, StringComparison.OrdinalIgnoreCase);
                if (deviceMatch && string.Equals(items[i].Mode, "copy", StringComparison.OrdinalIgnoreCase))
                {
                    items[i] = items[i] with { Mode = "subscribe" };
                    converted++;
                }
            }
            if (converted > 0)
            {
                SaveOutboxUnlocked(items);
            }
            return converted;
        }
    }

    public int MarkCopyItemsCompleted(string? deviceId, IEnumerable<string> completedOutboxIds)
    {
        var ids = completedOutboxIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids is null || ids.Count == 0) return 0;

        string? cleanDevice = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var pairedDevices = LoadDevicesUnlocked();
            bool changed = false;
            int completedCount = 0;

            for (int idx = items.Count - 1; idx >= 0; idx--)
            {
                var item = items[idx];
                if (!ids.Contains(item.Id) || !string.Equals(item.Mode, "copy", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool targetMatches =
                    string.Equals(item.DeviceId, "*", StringComparison.OrdinalIgnoreCase)
                    || cleanDevice is null
                    || string.Equals(item.DeviceId, cleanDevice, StringComparison.OrdinalIgnoreCase);
                if (!targetMatches) continue;

                if (!string.Equals(item.DeviceId, "*", StringComparison.OrdinalIgnoreCase)
                    || cleanDevice is null
                    || pairedDevices.Count <= 1)
                {
                    items.RemoveAt(idx);
                    changed = true;
                    completedCount++;
                }
                else
                {
                    var completedSet = (item.CompletedDeviceIds ?? [])
                        .Where(d => !string.IsNullOrWhiteSpace(d))
                        .Select(d => d.Trim())
                        .ToList();
                    bool itemChanged = false;
                    if (!completedSet.Contains(cleanDevice, StringComparer.OrdinalIgnoreCase))
                    {
                        completedSet.Add(cleanDevice);
                        itemChanged = true;
                    }

                    bool allPairedDone = pairedDevices.All(p =>
                        completedSet.Contains(p.DeviceId, StringComparer.OrdinalIgnoreCase));
                    if (allPairedDone)
                    {
                        items.RemoveAt(idx);
                        itemChanged = true;
                    }
                    else if (itemChanged)
                    {
                        items[idx] = item with { CompletedDeviceIds = completedSet };
                    }

                    if (itemChanged)
                    {
                        changed = true;
                        completedCount++;
                    }
                }
            }

            if (changed)
            {
                SaveOutboxUnlocked(items);
            }
            return completedCount;
        }
    }

    private SyncOutboxItem UpsertEntityOutboxItem(
        string kind,
        string targetKey,
        string displayName,
        string mode,
        string deviceId)
    {
        string cleanDevice = string.IsNullOrWhiteSpace(deviceId) ? "*" : deviceId.Trim();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            var items = LoadOutboxUnlocked();
            var updated = UpsertEntityOutboxItemUnlocked(items, kind, targetKey, displayName, mode, cleanDevice, now);
            SaveOutboxUnlocked(items);
            return updated;
        }
    }

    private static SyncOutboxItem UpsertEntityOutboxItemUnlocked(
        List<SyncOutboxItem> items,
        string kind,
        string targetKey,
        string displayName,
        string mode,
        string cleanDevice,
        long now)
    {
        string cleanKey = string.IsNullOrWhiteSpace(targetKey) ? "" : targetKey.Trim();
        int existingIdx = items.FindIndex(i =>
            string.Equals(i.DeviceId, cleanDevice, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.TargetKey, cleanKey, StringComparison.OrdinalIgnoreCase));

        var updated = new SyncOutboxItem(
            Id: existingIdx >= 0 ? items[existingIdx].Id : "ob_" + Guid.NewGuid().ToString("N")[..12],
            DeviceId: cleanDevice,
            Kind: kind,
            TargetKey: cleanKey,
            DisplayName: displayName.Trim(),
            Mode: mode,
            TrackUids: [],
            CreatedAtMs: now
        );

        if (existingIdx >= 0) items[existingIdx] = updated;
        else items.Add(updated);
        return updated;
    }

    private static List<SyncOutboxItem> FilterOutboxForDevice(List<SyncOutboxItem> all, string? deviceId) =>
        all.Where(i =>
            (string.Equals(i.DeviceId, "*", StringComparison.OrdinalIgnoreCase)
             || string.IsNullOrWhiteSpace(deviceId)
             || string.Equals(i.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(deviceId)
                || i.CompletedDeviceIds is null
                || !i.CompletedDeviceIds.Contains(deviceId, StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(i => i.CreatedAtMs)
            .ToList();

    private List<PairedDeviceRecord> LoadDevicesUnlocked()
    {
        if (!File.Exists(_devicesPath))
        {
            _cachedDevices = null;
            _cachedDevicesWriteTicks = -1;
            _cachedDevicesLength = -1;
            _cachedDevicesSha256Hex = "";
            return [];
        }
        try
        {
            var (writeTicks, len, shaHex) = ReadFileStamp(_devicesPath);
            if (_cachedDevices is not null
                && _cachedDevicesWriteTicks == writeTicks
                && _cachedDevicesLength == len
                && string.Equals(_cachedDevicesSha256Hex, shaHex, StringComparison.Ordinal))
            {
                return new List<PairedDeviceRecord>(_cachedDevices);
            }
            var parsed = JsonSerializer.Deserialize<List<PairedDeviceRecord>>(File.ReadAllText(_devicesPath, Encoding.UTF8)) ?? [];
            _cachedDevices = parsed;
            _cachedDevicesWriteTicks = writeTicks;
            _cachedDevicesLength = len;
            _cachedDevicesSha256Hex = shaHex;
            return new List<PairedDeviceRecord>(parsed);
        }
        catch
        {
            return [];
        }
    }

    private void SaveDevicesUnlocked(List<PairedDeviceRecord> devices)
    {
        Directory.CreateDirectory(_tonewiseDir);
        string json = JsonSerializer.Serialize(devices, JsonWriteOptions);
        WriteTextAtomic(_devicesPath, json + "\n");
        try
        {
            var (writeTicks, len, shaHex) = ReadFileStamp(_devicesPath);
            _cachedDevices = new List<PairedDeviceRecord>(devices);
            _cachedDevicesWriteTicks = writeTicks;
            _cachedDevicesLength = len;
            _cachedDevicesSha256Hex = shaHex;
        }
        catch
        {
            _cachedDevices = null;
            _cachedDevicesWriteTicks = -1;
            _cachedDevicesLength = -1;
            _cachedDevicesSha256Hex = "";
        }
    }

    private List<SyncOutboxItem> LoadOutboxUnlocked()
    {
        if (!File.Exists(_outboxPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SyncOutboxItem>>(File.ReadAllText(_outboxPath, Encoding.UTF8)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveOutboxUnlocked(List<SyncOutboxItem> items)
    {
        Directory.CreateDirectory(_tonewiseDir);
        string json = JsonSerializer.Serialize(items, JsonWriteOptions);
        WriteTextAtomic(_outboxPath, json + "\n");
        Interlocked.Increment(ref _outboxMutationVersion);
    }

    private static void WriteTextAtomic(string path, string content)
    {
        string tmpPath = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    private static string NormalizeMode(string mode, string defaultMode)
    {
        string clean = mode?.Trim().ToLowerInvariant() ?? "";
        return clean is "subscribe" or "copy" ? clean : defaultMode;
    }

    private static string GenerateSixDigitCode() =>
        RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString("D6");

    private static string ComputeTokenHashHex(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool ConstantTimeEqualsUtf8(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static string SanitizeDeviceId(string id)
    {
        string cleaned = string.Concat(id.Trim().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }
}

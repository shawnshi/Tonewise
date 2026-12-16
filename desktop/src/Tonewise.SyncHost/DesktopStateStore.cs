using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost;

/// <summary>
/// Manages PC-local operational state (<c>desktop_state.db</c>) separated from the synced
/// canonical catalog (<c>manifest.db</c>): curation diff staging queue, batch audit logs,
/// LAN sync replay acks, and per-device watermarks.
/// </summary>
public static class DesktopStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultAckRetentionDays = 90;
    public const int DefaultAckMaxRows = 50_000;
    private static readonly ConcurrentDictionary<string, byte> SchemaInitializedPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> LegacyMigratedManifestPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lock> LegacyMigrationLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] LegacyOperationalTables =
    [
        "staging_diff_queue",
        "curation_batches",
        "lan_sync_play_acks",
        "lan_sync_device_watermarks",
    ];

    public static string ResolveStateDbPath(string manifestDbPath)
    {
        if (string.IsNullOrWhiteSpace(manifestDbPath))
            throw new ArgumentException("Manifest DB path is required.", nameof(manifestDbPath));

        string full = Path.GetFullPath(manifestDbPath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        string fileName = Path.GetFileName(full);
        string stateFileName = string.Equals(fileName, "manifest.db", StringComparison.OrdinalIgnoreCase)
            ? "desktop_state.db"
            : Path.GetFileNameWithoutExtension(fileName) + ".state.db";
        return Path.Combine(dir, stateFileName);
    }

    public static void EnsureSchema(string stateDbPath)
    {
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(conn);
        SchemaInitializedPaths.TryAdd(Path.GetFullPath(stateDbPath), 0);
    }

    public static void EnsureSchemaOnce(string stateDbPath)
    {
        string fullPath = Path.GetFullPath(stateDbPath);
        if (!File.Exists(fullPath))
        {
            SchemaInitializedPaths.TryRemove(fullPath, out _);
        }
        else if (SchemaInitializedPaths.ContainsKey(fullPath))
        {
            return;
        }
        EnsureSchema(stateDbPath);
    }

    public static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS state_meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            INSERT OR IGNORE INTO state_meta (key, value) VALUES ('schema_version', '1');

            CREATE TABLE IF NOT EXISTS staging_diff_queue (
                proposal_id     TEXT PRIMARY KEY,
                track_uid       TEXT NOT NULL,
                field_name      TEXT NOT NULL,
                original_value  TEXT,
                suggested_value TEXT NOT NULL,
                confidence      REAL NOT NULL,
                source_tag      TEXT NOT NULL,
                status          TEXT NOT NULL,
                batch_id        TEXT,
                created_at_ms   INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_staging_status ON staging_diff_queue (status, confidence DESC);
            CREATE INDEX IF NOT EXISTS idx_staging_batch ON staging_diff_queue (batch_id);
            CREATE INDEX IF NOT EXISTS idx_staging_track ON staging_diff_queue (track_uid);

            CREATE TABLE IF NOT EXISTS curation_batches (
                batch_id        TEXT PRIMARY KEY,
                committed_at_ms INTEGER NOT NULL,
                item_count      INTEGER NOT NULL,
                rolled_back     INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_curation_batches_time ON curation_batches (committed_at_ms DESC);

            CREATE TABLE IF NOT EXISTS lan_sync_play_acks (
                event_key     TEXT PRIMARY KEY,
                track_uid     TEXT NOT NULL,
                delta         INTEGER NOT NULL,
                applied_at_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_lan_sync_acks_applied ON lan_sync_play_acks (applied_at_ms);
            CREATE INDEX IF NOT EXISTS idx_lan_sync_acks_track ON lan_sync_play_acks (track_uid);

            CREATE TABLE IF NOT EXISTS lan_sync_device_watermarks (
                device_id         TEXT NOT NULL,
                track_uid         TEXT NOT NULL,
                last_device_total INTEGER NOT NULL,
                updated_at_ms     INTEGER NOT NULL,
                PRIMARY KEY (device_id, track_uid)
            );
            CREATE INDEX IF NOT EXISTS idx_lan_sync_wm_track ON lan_sync_device_watermarks (track_uid);

            CREATE TABLE IF NOT EXISTS quickplay_pins (
                pin_id       TEXT PRIMARY KEY,
                kind         TEXT NOT NULL,
                target_key   TEXT NOT NULL,
                title        TEXT NOT NULL,
                subtitle     TEXT NOT NULL DEFAULT '',
                cover_path   TEXT,
                sort_order   INTEGER NOT NULL DEFAULT 0,
                pinned_at_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_quickplay_pins_order ON quickplay_pins (sort_order ASC, pinned_at_ms DESC);

            CREATE TABLE IF NOT EXISTS album_asset_cache (
                album_dir    TEXT PRIMARY KEY,
                dir_mtime_ms INTEGER NOT NULL,
                cover_path   TEXT,
                booklet_path TEXT
            );

            CREATE TABLE IF NOT EXISTS waveform_cache (
                track_uid     TEXT PRIMARY KEY,
                peaks_blob    BLOB NOT NULL,
                updated_at_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS acoustic_features_cache (
                track_uid        TEXT PRIMARY KEY,
                file_mtime_ms    INTEGER NOT NULL,
                analysis_version INTEGER NOT NULL,
                payload_json     TEXT NOT NULL,
                lyrics_hint      TEXT,
                updated_at_ms    INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS metadata_lookup_cache (
                cache_key     TEXT PRIMARY KEY,
                provider      TEXT NOT NULL,
                payload_json  TEXT,
                is_negative   INTEGER NOT NULL DEFAULT 0,
                updated_at_ms INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_metadata_lookup_cache_updated ON metadata_lookup_cache (updated_at_ms);
            """;
        cmd.ExecuteNonQuery();
    }

    public static Dictionary<string, (long DirMtimeMs, string? CoverPath, string? BookletPath)> LoadAlbumAssetCache(string stateDbPath)
    {
        var map = new Dictionary<string, (long, string?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath))
            return map;

        EnsureSchemaOnce(stateDbPath);
        using var conn = TonewiseSqlite.OpenReadOnly(stateDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT album_dir, dir_mtime_ms, cover_path, booklet_path FROM album_asset_cache;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string dir = r.GetString(0);
            long mtime = r.IsDBNull(1) ? 0 : r.GetInt64(1);
            string? cover = r.IsDBNull(2) ? null : r.GetString(2);
            string? booklet = r.IsDBNull(3) ? null : r.GetString(3);
            map[dir] = (mtime, cover, booklet);
        }
        return map;
    }

    public static void UpsertAlbumAssetCache(
        string stateDbPath,
        IReadOnlyList<(string AlbumDir, long DirMtimeMs, string? CoverPath, string? BookletPath)> entries)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || entries.Count == 0) return;
        EnsureSchemaOnce(stateDbPath);
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO album_asset_cache (album_dir, dir_mtime_ms, cover_path, booklet_path)
            VALUES ($dir, $mt, $cov, $bk)
            ON CONFLICT(album_dir) DO UPDATE SET
                dir_mtime_ms = excluded.dir_mtime_ms,
                cover_path = excluded.cover_path,
                booklet_path = excluded.booklet_path;
            """;
        var pDir = cmd.Parameters.Add("$dir", SqliteType.Text);
        var pMt = cmd.Parameters.Add("$mt", SqliteType.Integer);
        var pCov = cmd.Parameters.Add("$cov", SqliteType.Text);
        var pBk = cmd.Parameters.Add("$bk", SqliteType.Text);
        foreach (var (dir, mt, cov, bk) in entries)
        {
            pDir.Value = dir;
            pMt.Value = mt;
            pCov.Value = (object?)cov ?? DBNull.Value;
            pBk.Value = (object?)bk ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static float[]? TryLoadCachedWaveform(string stateDbPath, string trackUid)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || string.IsNullOrWhiteSpace(trackUid) || !File.Exists(stateDbPath))
            return null;

        EnsureSchemaOnce(stateDbPath);
        using var conn = TonewiseSqlite.OpenReadOnly(stateDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT peaks_blob FROM waveform_cache WHERE track_uid = $uid;";
        cmd.Parameters.AddWithValue("$uid", trackUid);
        if (cmd.ExecuteScalar() is not byte[] blob || blob.Length == 0)
            return null;

        var res = new float[blob.Length];
        for (int i = 0; i < blob.Length; i++)
        {
            res[i] = blob[i] / 255f;
        }
        return res;
    }

    public static void SaveCachedWaveform(string stateDbPath, string trackUid, IReadOnlyList<byte> peaks)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || string.IsNullOrWhiteSpace(trackUid) || peaks.Count == 0)
            return;

        EnsureSchemaOnce(stateDbPath);
        byte[] blob = peaks as byte[] ?? [.. peaks];
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO waveform_cache (track_uid, peaks_blob, updated_at_ms)
            VALUES ($uid, $blob, $ts)
            ON CONFLICT(track_uid) DO UPDATE SET
                peaks_blob = excluded.peaks_blob,
                updated_at_ms = excluded.updated_at_ms;
            """;
        cmd.Parameters.AddWithValue("$uid", trackUid);
        cmd.Parameters.AddWithValue("$blob", blob);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// One-time idempotent migration that copies any legacy PC operational tables out of
    /// <c>manifest.db</c> into <c>desktop_state.db</c> and drops them from <c>manifest.db</c> so
    /// catalog snapshots and <c>manifest_sha256</c> never drift from curation or sync ack writes.
    /// </summary>
    public static void MigrateLegacyOperationalTablesIfPresent(string manifestDbPath, string stateDbPath)
    {
        if (!File.Exists(manifestDbPath)) return;
        string fullManifestPath = Path.GetFullPath(manifestDbPath);
        if (LegacyMigratedManifestPaths.ContainsKey(fullManifestPath)) return;

        var pathLock = LegacyMigrationLocks.GetOrAdd(fullManifestPath, static _ => new Lock());
        lock (pathLock)
        {
            if (LegacyMigratedManifestPaths.ContainsKey(fullManifestPath)) return;
            MigrateLegacyOperationalTablesIfPresentUnlocked(manifestDbPath, stateDbPath, fullManifestPath);
        }
    }

    private static void MigrateLegacyOperationalTablesIfPresentUnlocked(string manifestDbPath, string stateDbPath, string fullManifestPath)
    {
        if (!File.Exists(manifestDbPath)) return;
        var foundTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var probeConn = TonewiseSqlite.OpenReadOnly(manifestDbPath))
        {
            using var probeCmd = probeConn.CreateCommand();
            probeCmd.CommandText = """
                SELECT name FROM sqlite_master
                WHERE type = 'table'
                  AND name IN ('staging_diff_queue', 'curation_batches', 'lan_sync_play_acks', 'lan_sync_device_watermarks');
                """;
            using var r = probeCmd.ExecuteReader();
            while (r.Read())
            {
                foundTables.Add(r.GetString(0));
            }
        }

        if (foundTables.Count == 0)
        {
            LegacyMigratedManifestPaths.TryAdd(fullManifestPath, 0);
            return;
        }

        using var stateConn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(stateConn);

        using (var srcConn = TonewiseSqlite.OpenReadOnly(manifestDbPath))
        {
            using var stateTx = TonewiseSqlite.BeginImmediateTransaction(stateConn);

            if (foundTables.Contains("staging_diff_queue"))
            {
                CopyTableRows(srcConn, stateConn, stateTx,
                    """
                    SELECT proposal_id, track_uid, field_name, original_value, suggested_value,
                           confidence, source_tag, status, batch_id, created_at_ms
                    FROM staging_diff_queue;
                    """,
                    """
                    INSERT OR IGNORE INTO staging_diff_queue (
                        proposal_id, track_uid, field_name, original_value, suggested_value,
                        confidence, source_tag, status, batch_id, created_at_ms
                    ) VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9);
                    """,
                    10);
            }

            if (foundTables.Contains("curation_batches"))
            {
                CopyTableRows(srcConn, stateConn, stateTx,
                    "SELECT batch_id, committed_at_ms, item_count, rolled_back FROM curation_batches;",
                    """
                    INSERT OR IGNORE INTO curation_batches (batch_id, committed_at_ms, item_count, rolled_back)
                    VALUES ($p0, $p1, $p2, $p3);
                    """,
                    4);
            }

            if (foundTables.Contains("lan_sync_play_acks"))
            {
                CopyTableRows(srcConn, stateConn, stateTx,
                    "SELECT event_key, track_uid, delta, applied_at_ms FROM lan_sync_play_acks;",
                    """
                    INSERT OR IGNORE INTO lan_sync_play_acks (event_key, track_uid, delta, applied_at_ms)
                    VALUES ($p0, $p1, $p2, $p3);
                    """,
                    4);
            }

            if (foundTables.Contains("lan_sync_device_watermarks"))
            {
                CopyTableRows(srcConn, stateConn, stateTx,
                    "SELECT device_id, track_uid, last_device_total, updated_at_ms FROM lan_sync_device_watermarks;",
                    """
                    INSERT INTO lan_sync_device_watermarks (device_id, track_uid, last_device_total, updated_at_ms)
                    VALUES ($p0, $p1, $p2, $p3)
                    ON CONFLICT(device_id, track_uid) DO UPDATE SET
                        last_device_total = MAX(lan_sync_device_watermarks.last_device_total, excluded.last_device_total),
                        updated_at_ms = MAX(lan_sync_device_watermarks.updated_at_ms, excluded.updated_at_ms);
                    """,
                    4);
            }

            using (var metaCmd = stateConn.CreateCommand())
            {
                metaCmd.Transaction = stateTx;
                metaCmd.CommandText = """
                    INSERT INTO state_meta (key, value) VALUES ('legacy_manifest_migrated', '1')
                    ON CONFLICT(key) DO UPDATE SET value = '1';
                    """;
                metaCmd.ExecuteNonQuery();
            }

            stateTx.Commit();
        }

        using var rwManifest = TonewiseSqlite.OpenReadWrite(manifestDbPath);
        using var dropTx = TonewiseSqlite.BeginImmediateTransaction(rwManifest);
        foreach (string tableName in LegacyOperationalTables)
        {
            if (!foundTables.Contains(tableName)) continue;
            using var dropCmd = rwManifest.CreateCommand();
            dropCmd.Transaction = dropTx;
            dropCmd.CommandText = $"DROP TABLE IF EXISTS {tableName};";
            dropCmd.ExecuteNonQuery();
        }
        dropTx.Commit();
        LegacyMigratedManifestPaths.TryAdd(fullManifestPath, 0);
    }

    public static int PruneOldLanSyncAcks(
        SqliteConnection stateConn,
        SqliteTransaction? tx,
        long nowMs,
        int retentionDays = DefaultAckRetentionDays,
        int maxRows = DefaultAckMaxRows)
    {
        int deleted = 0;
        long cutoffMs = nowMs - Math.Max(1, retentionDays) * 86_400_000L;

        using (var delExpired = stateConn.CreateCommand())
        {
            delExpired.Transaction = tx;
            delExpired.CommandText = "DELETE FROM lan_sync_play_acks WHERE applied_at_ms < $cutoff;";
            delExpired.Parameters.AddWithValue("$cutoff", cutoffMs);
            deleted += delExpired.ExecuteNonQuery();
        }

        if (maxRows > 0)
        {
            using var countCmd = stateConn.CreateCommand();
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM lan_sync_play_acks;";
            long total = Convert.ToInt64(countCmd.ExecuteScalar());
            if (total > maxRows)
            {
                long excess = total - maxRows;
                using var trimCmd = stateConn.CreateCommand();
                trimCmd.Transaction = tx;
                trimCmd.CommandText = """
                    DELETE FROM lan_sync_play_acks
                    WHERE event_key IN (
                        SELECT event_key FROM lan_sync_play_acks
                        ORDER BY applied_at_ms ASC
                        LIMIT $excess
                    );
                    """;
                trimCmd.Parameters.AddWithValue("$excess", excess);
                deleted += trimCmd.ExecuteNonQuery();
            }
        }

        return deleted;
    }

    private static void CopyTableRows(
        SqliteConnection srcConn,
        SqliteConnection dstConn,
        SqliteTransaction dstTx,
        string selectSql,
        string insertSql,
        int colCount)
    {
        using var readCmd = srcConn.CreateCommand();
        readCmd.CommandText = selectSql;
        using var reader = readCmd.ExecuteReader();
        while (reader.Read())
        {
            using var insCmd = dstConn.CreateCommand();
            insCmd.Transaction = dstTx;
            insCmd.CommandText = insertSql;
            for (int i = 0; i < colCount; i++)
            {
                object val = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                insCmd.Parameters.AddWithValue($"$p{i}", val);
            }
            insCmd.ExecuteNonQuery();
        }
    }

    public static IReadOnlyList<QuickplayPinRecord> ListQuickplayPins(string stateDbPath)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath))
            return [];

        EnsureSchemaOnce(stateDbPath);
        using var conn = TonewiseSqlite.OpenReadOnly(stateDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT pin_id, kind, target_key, title, subtitle, cover_path, sort_order, pinned_at_ms
            FROM quickplay_pins
            ORDER BY sort_order ASC, pinned_at_ms DESC;
            """;
        var list = new List<QuickplayPinRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new QuickplayPinRecord(
                PinId: reader.GetString(0),
                Kind: reader.GetString(1),
                TargetKey: reader.GetString(2),
                Title: reader.GetString(3),
                Subtitle: reader.IsDBNull(4) ? "" : reader.GetString(4),
                CoverPath: reader.IsDBNull(5) ? null : reader.GetString(5),
                SortOrder: reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                PinnedAtMs: reader.IsDBNull(7) ? 0 : reader.GetInt64(7)));
        }
        return list;
    }

    public static void UpsertQuickplayPin(string stateDbPath, QuickplayPinRecord pin)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath)) return;
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO quickplay_pins (
                pin_id, kind, target_key, title, subtitle, cover_path, sort_order, pinned_at_ms
            ) VALUES (
                $id, $kind, $target, $title, $sub, $cover, $order, $ts
            )
            ON CONFLICT(pin_id) DO UPDATE SET
                kind = excluded.kind,
                target_key = excluded.target_key,
                title = excluded.title,
                subtitle = excluded.subtitle,
                cover_path = excluded.cover_path,
                sort_order = excluded.sort_order,
                pinned_at_ms = excluded.pinned_at_ms;
            """;
        cmd.Parameters.AddWithValue("$id", pin.PinId);
        cmd.Parameters.AddWithValue("$kind", pin.Kind);
        cmd.Parameters.AddWithValue("$target", pin.TargetKey);
        cmd.Parameters.AddWithValue("$title", pin.Title);
        cmd.Parameters.AddWithValue("$sub", pin.Subtitle ?? "");
        cmd.Parameters.AddWithValue("$cover", (object?)pin.CoverPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$order", pin.SortOrder);
        cmd.Parameters.AddWithValue("$ts", pin.PinnedAtMs);
        cmd.ExecuteNonQuery();
    }

    public static bool RemoveQuickplayPin(string stateDbPath, string pinId)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath) || string.IsNullOrWhiteSpace(pinId))
            return false;
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM quickplay_pins WHERE pin_id = $id;";
        cmd.Parameters.AddWithValue("$id", pinId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public static (int StagingDeleted, int PinsPruned) CleanupDeletedTracks(
        string stateDbPath,
        IReadOnlyCollection<string> deletedTrackUids,
        IReadOnlyCollection<string>? emptyAlbumKeys = null)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath))
            return (0, 0);

        var uids = (deletedTrackUids ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var albums = (emptyAlbumKeys ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (uids.Count == 0 && albums.Count == 0)
            return (0, 0);

        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(conn);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);

        int stagingDeleted = 0;
        int pinsPruned = 0;
        const int batchSize = 500;

        for (int offset = 0; offset < uids.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, uids.Count - offset);
            var paramNames = Enumerable.Range(0, count).Select(i => $"$u{i}").ToArray();
            string inClause = string.Join(", ", paramNames);

            using (var delStaging = conn.CreateCommand())
            {
                delStaging.Transaction = tx;
                delStaging.CommandText = $"DELETE FROM staging_diff_queue WHERE track_uid IN ({inClause});";
                for (int i = 0; i < count; i++)
                {
                    delStaging.Parameters.AddWithValue(paramNames[i], uids[offset + i]);
                }
                stagingDeleted += delStaging.ExecuteNonQuery();
            }

            using (var delPin = conn.CreateCommand())
            {
                delPin.Transaction = tx;
                delPin.CommandText = $"DELETE FROM quickplay_pins WHERE kind = 'track' AND target_key IN ({inClause});";
                for (int i = 0; i < count; i++)
                {
                    delPin.Parameters.AddWithValue(paramNames[i], uids[offset + i]);
                }
                pinsPruned += delPin.ExecuteNonQuery();
            }

            using (var delAcoustic = conn.CreateCommand())
            {
                delAcoustic.Transaction = tx;
                delAcoustic.CommandText = $"DELETE FROM acoustic_features_cache WHERE track_uid IN ({inClause});";
                for (int i = 0; i < count; i++)
                {
                    delAcoustic.Parameters.AddWithValue(paramNames[i], uids[offset + i]);
                }
                delAcoustic.ExecuteNonQuery();
            }
        }

        if (albums.Count > 0)
        {
            var albumSet = new HashSet<string>(albums, StringComparer.Ordinal);
            var matchedPinIds = new List<string>();
            using (var selPins = conn.CreateCommand())
            {
                selPins.Transaction = tx;
                selPins.CommandText = "SELECT pin_id, target_key FROM quickplay_pins WHERE lower(kind) = 'album';";
                using var r = selPins.ExecuteReader();
                while (r.Read())
                {
                    string pinId = r.GetString(0);
                    string targetKey = r.IsDBNull(1) ? "" : r.GetString(1).Trim().ToLowerInvariant();
                    if (albumSet.Contains(targetKey))
                    {
                        matchedPinIds.Add(pinId);
                    }
                }
            }

            for (int offset = 0; offset < matchedPinIds.Count; offset += batchSize)
            {
                int count = Math.Min(batchSize, matchedPinIds.Count - offset);
                var paramNames = Enumerable.Range(0, count).Select(i => $"$p{i}").ToArray();
                using var delAlbumPin = conn.CreateCommand();
                delAlbumPin.Transaction = tx;
                delAlbumPin.CommandText = $"DELETE FROM quickplay_pins WHERE pin_id IN ({string.Join(", ", paramNames)});";
                for (int i = 0; i < count; i++)
                {
                    delAlbumPin.Parameters.AddWithValue(paramNames[i], matchedPinIds[offset + i]);
                }
                pinsPruned += delAlbumPin.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return (stagingDeleted, pinsPruned);
    }

    public static (int StagingUpdated, int PinsUpdated) RemapTrackUids(
        string stateDbPath,
        IReadOnlyDictionary<string, string> oldToNewTrackUids)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath)
            || !File.Exists(stateDbPath)
            || oldToNewTrackUids is null
            || oldToNewTrackUids.Count == 0)
        {
            return (0, 0);
        }

        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        EnsureSchema(conn);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);

        int stagingUpdated = 0;
        int pinsUpdated = 0;

        foreach (var (oldUid, newUid) in oldToNewTrackUids)
        {
            if (string.IsNullOrWhiteSpace(oldUid)
                || string.IsNullOrWhiteSpace(newUid)
                || string.Equals(oldUid, newUid, StringComparison.Ordinal))
            {
                continue;
            }

            using (var updStaging = conn.CreateCommand())
            {
                updStaging.Transaction = tx;
                updStaging.CommandText = "UPDATE staging_diff_queue SET track_uid = $newUid WHERE track_uid = $oldUid;";
                updStaging.Parameters.AddWithValue("$newUid", newUid);
                updStaging.Parameters.AddWithValue("$oldUid", oldUid);
                stagingUpdated += updStaging.ExecuteNonQuery();
            }

            using (var updPins = conn.CreateCommand())
            {
                updPins.Transaction = tx;
                updPins.CommandText = "UPDATE quickplay_pins SET target_key = $newUid WHERE lower(kind) = 'track' AND target_key = $oldUid;";
                updPins.Parameters.AddWithValue("$newUid", newUid);
                updPins.Parameters.AddWithValue("$oldUid", oldUid);
                pinsUpdated += updPins.ExecuteNonQuery();
            }

            using (var updAcoustic = conn.CreateCommand())
            {
                updAcoustic.Transaction = tx;
                updAcoustic.CommandText = "UPDATE OR IGNORE acoustic_features_cache SET track_uid = $newUid WHERE track_uid = $oldUid;";
                updAcoustic.Parameters.AddWithValue("$newUid", newUid);
                updAcoustic.Parameters.AddWithValue("$oldUid", oldUid);
                updAcoustic.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return (stagingUpdated, pinsUpdated);
    }

    public sealed record CachedAcousticFeatureEntry(
        string TrackUid,
        long FileMtimeMs,
        int AnalysisVersion,
        string PayloadJson,
        string? LyricsHint);

    public static Dictionary<string, CachedAcousticFeatureEntry> LoadAcousticFeatureCache(
        string stateDbPath,
        IReadOnlyCollection<string> trackUids,
        int expectedVersion)
    {
        var map = new Dictionary<string, CachedAcousticFeatureEntry>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath) || trackUids is null || trackUids.Count == 0)
            return map;

        EnsureSchemaOnce(stateDbPath);
        var uidList = trackUids.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToList();
        if (uidList.Count == 0) return map;

        using var conn = TonewiseSqlite.OpenReadOnly(stateDbPath);
        const int batchSize = 500;
        for (int offset = 0; offset < uidList.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, uidList.Count - offset);
            var pNames = Enumerable.Range(0, count).Select(i => $"$u{i}").ToArray();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT track_uid, file_mtime_ms, analysis_version, payload_json, lyrics_hint
                FROM acoustic_features_cache
                WHERE analysis_version = $ver AND track_uid IN ({string.Join(", ", pNames)});
                """;
            cmd.Parameters.AddWithValue("$ver", expectedVersion);
            for (int i = 0; i < count; i++)
            {
                cmd.Parameters.AddWithValue(pNames[i], uidList[offset + i]);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string uid = r.GetString(0);
                long mt = r.GetInt64(1);
                int ver = r.GetInt32(2);
                string payload = r.GetString(3);
                string? lyrics = r.IsDBNull(4) ? null : r.GetString(4);
                map[uid] = new CachedAcousticFeatureEntry(uid, mt, ver, payload, lyrics);
            }
        }
        return map;
    }

    public static void UpsertAcousticFeatureCacheBatch(
        string stateDbPath,
        IReadOnlyList<CachedAcousticFeatureEntry> entries)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || entries is null || entries.Count == 0)
            return;

        EnsureSchemaOnce(stateDbPath);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO acoustic_features_cache (track_uid, file_mtime_ms, analysis_version, payload_json, lyrics_hint, updated_at_ms)
            VALUES ($uid, $mt, $ver, $json, $lyr, $ts)
            ON CONFLICT(track_uid) DO UPDATE SET
                file_mtime_ms = excluded.file_mtime_ms,
                analysis_version = excluded.analysis_version,
                payload_json = excluded.payload_json,
                lyrics_hint = excluded.lyrics_hint,
                updated_at_ms = excluded.updated_at_ms;
            """;
        var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
        var pMt = cmd.Parameters.Add("$mt", SqliteType.Integer);
        var pVer = cmd.Parameters.Add("$ver", SqliteType.Integer);
        var pJson = cmd.Parameters.Add("$json", SqliteType.Text);
        var pLyr = cmd.Parameters.Add("$lyr", SqliteType.Text);
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);

        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.TrackUid) || string.IsNullOrWhiteSpace(e.PayloadJson))
                continue;
            pUid.Value = e.TrackUid;
            pMt.Value = e.FileMtimeMs;
            pVer.Value = e.AnalysisVersion;
            pJson.Value = e.PayloadJson;
            pLyr.Value = (object?)e.LyricsHint ?? DBNull.Value;
            pTs.Value = nowMs;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static (bool Hit, bool IsNegative, string? PayloadJson) TryGetMetadataLookupCache(
        string stateDbPath,
        string cacheKey,
        long positiveTtlMs,
        long negativeTtlMs)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath) || string.IsNullOrWhiteSpace(cacheKey))
            return (false, false, null);

        var dict = LoadMetadataLookupCacheBatch(stateDbPath, [cacheKey], positiveTtlMs, negativeTtlMs);
        return dict.TryGetValue(cacheKey, out var entry)
            ? (true, entry.IsNegative, entry.PayloadJson)
            : (false, false, null);
    }

    public static Dictionary<string, (bool IsNegative, string? PayloadJson)> LoadMetadataLookupCacheBatch(
        string stateDbPath,
        IReadOnlyCollection<string> cacheKeys,
        long positiveTtlMs,
        long negativeTtlMs)
    {
        var result = new Dictionary<string, (bool IsNegative, string? PayloadJson)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stateDbPath) || !File.Exists(stateDbPath) || cacheKeys is null || cacheKeys.Count == 0)
            return result;

        EnsureSchemaOnce(stateDbPath);
        var keys = cacheKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0) return result;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var conn = TonewiseSqlite.OpenReadOnly(stateDbPath);
        const int batchSize = 400;
        for (int offset = 0; offset < keys.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, keys.Count - offset);
            var pNames = Enumerable.Range(0, count).Select(i => $"$k{i}").ToArray();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT cache_key, payload_json, is_negative, updated_at_ms
                FROM metadata_lookup_cache
                WHERE cache_key IN ({string.Join(", ", pNames)});
                """;
            for (int i = 0; i < count; i++)
            {
                cmd.Parameters.AddWithValue(pNames[i], keys[offset + i]);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string key = r.GetString(0);
                string? payload = r.IsDBNull(1) ? null : r.GetString(1);
                bool isNeg = r.GetInt32(2) != 0;
                long updatedAt = r.GetInt64(3);
                long ttl = isNeg ? negativeTtlMs : positiveTtlMs;
                if (ttl <= 0 || nowMs - updatedAt <= ttl)
                {
                    result[key] = (isNeg, payload);
                }
            }
        }
        return result;
    }

    public static void UpsertMetadataLookupCacheBatch(
        string stateDbPath,
        IReadOnlyList<(string CacheKey, string Provider, string? PayloadJson, bool IsNegative)> entries)
    {
        if (string.IsNullOrWhiteSpace(stateDbPath) || entries is null || entries.Count == 0)
            return;

        EnsureSchemaOnce(stateDbPath);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var conn = TonewiseSqlite.OpenReadWrite(stateDbPath);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO metadata_lookup_cache (cache_key, provider, payload_json, is_negative, updated_at_ms)
            VALUES ($key, $prov, $json, $neg, $ts)
            ON CONFLICT(cache_key) DO UPDATE SET
                provider = excluded.provider,
                payload_json = excluded.payload_json,
                is_negative = excluded.is_negative,
                updated_at_ms = excluded.updated_at_ms;
            """;
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pProv = cmd.Parameters.Add("$prov", SqliteType.Text);
        var pJson = cmd.Parameters.Add("$json", SqliteType.Text);
        var pNeg = cmd.Parameters.Add("$neg", SqliteType.Integer);
        var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);

        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.CacheKey)) continue;
            pKey.Value = e.CacheKey;
            pProv.Value = e.Provider;
            pJson.Value = (object?)e.PayloadJson ?? DBNull.Value;
            pNeg.Value = e.IsNegative ? 1 : 0;
            pTs.Value = nowMs;
            cmd.ExecuteNonQuery();
        }

        // Keep cache bounded to 25,000 rows
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM metadata_lookup_cache;";
            long total = Convert.ToInt64(countCmd.ExecuteScalar() ?? 0);
            if (total > 25_000)
            {
                using var pruneCmd = conn.CreateCommand();
                pruneCmd.Transaction = tx;
                pruneCmd.CommandText = """
                    DELETE FROM metadata_lookup_cache
                    WHERE cache_key IN (
                        SELECT cache_key FROM metadata_lookup_cache
                        ORDER BY updated_at_ms ASC
                        LIMIT $excess
                    );
                    """;
                pruneCmd.Parameters.AddWithValue("$excess", total - 22_000);
                pruneCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }
}

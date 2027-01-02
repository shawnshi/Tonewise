using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Tonewise.SyncHost;

/// <summary>
/// Canonical bitmask assignments shared between Rust (<c>tonewise-rules</c>) and C# for
/// indexed 5D scene &amp; mood cluster filtering on <c>manifest.db</c> v3+.
/// </summary>
public static class FiveDimBitmasks
{
    public static int ComputeSceneMask(IEnumerable<string>? scenes)
    {
        if (scenes is null) return 0;
        int mask = 0;
        foreach (string s in scenes)
        {
            string t = s.Trim();
            if (t.Equals("focus", StringComparison.OrdinalIgnoreCase)) mask |= 1 << 0;
            else if (t.Equals("coding", StringComparison.OrdinalIgnoreCase)) mask |= 1 << 1;
            else if (t.Equals("relax", StringComparison.OrdinalIgnoreCase)) mask |= 1 << 2;
            else if (t.Equals("energy", StringComparison.OrdinalIgnoreCase)) mask |= 1 << 3;
            else if (t.Equals("pop", StringComparison.OrdinalIgnoreCase)) mask |= 1 << 4;
        }
        return mask;
    }

    private static readonly Lazy<Dictionary<string, int>> LazyMoodSynonymBits = new(() =>
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var asm = typeof(FiveDimBitmasks).Assembly;
        const string resName = "Tonewise.SyncHost.protocol.mood_clusters.json";
        using Stream? stream = asm.GetManifestResourceStream(resName);
        if (stream is null) return map;
        using var doc = JsonDocument.Parse(stream);
        if (!doc.RootElement.TryGetProperty("clusters", out var clusters) || clusters.ValueKind != JsonValueKind.Array)
            return map;
        int idx = 0;
        foreach (var cluster in clusters.EnumerateArray())
        {
            int bit = idx < 31 ? (1 << idx) : 0;
            idx++;
            if (bit == 0) continue;
            string? id = cluster.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(id)) map[id.Trim()] = bit;
            if (cluster.TryGetProperty("synonyms", out var syns) && syns.ValueKind == JsonValueKind.Array)
            {
                foreach (var syn in syns.EnumerateArray())
                {
                    string? sv = syn.GetString();
                    if (!string.IsNullOrWhiteSpace(sv)) map[sv.Trim()] = bit;
                }
            }
        }
        return map;
    });

    public static int ComputeMoodClusterMask(IEnumerable<string>? moods)
    {
        if (moods is null) return 0;
        var map = LazyMoodSynonymBits.Value;
        int mask = 0;
        foreach (string m in moods)
        {
            string t = m.Trim();
            if (t.Length > 0 && map.TryGetValue(t, out int bit))
            {
                mask |= bit;
            }
        }
        return mask;
    }
}

/// <summary>
/// Single source of truth provider for <c>protocol/schemas/manifest.sql</c>, embedded
/// from the repository root schema file at compile time.
/// </summary>
public static class ManifestSchemaProvider
{
    public const int CurrentSchemaVersion = 3;

    private const string ResourceName = "Tonewise.SyncHost.protocol.manifest.sql";

    private static readonly Lazy<string> LazySql = new(() =>
    {
        Assembly asm = typeof(ManifestSchemaProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Embedded schema resource '{ResourceName}' was not found in assembly '{asm.FullName}'.");
        }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static string ManifestSql => LazySql.Value;

    /// <summary>
    /// Idempotently upgrades an existing v1/partial <c>manifest.db</c> to schema version 2:
    /// ensures v2 <c>tracks</c> columns, creates catalog indexes, and stamps <c>schema_meta</c>.
    /// </summary>
    public static void EnsureSchemaV2(SqliteConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM pragma_table_info('tracks');";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                existing.Add(reader.GetString(0));
            }
        }

        if (existing.Count == 0) return;

        (string Name, string AlterSql)[] v2Cols =
        [
            ("disc_number", "ALTER TABLE tracks ADD COLUMN disc_number INTEGER NOT NULL DEFAULT 0;"),
            ("track_number", "ALTER TABLE tracks ADD COLUMN track_number INTEGER NOT NULL DEFAULT 0;"),
            ("publisher", "ALTER TABLE tracks ADD COLUMN publisher TEXT;"),
            ("legacy_play_count", "ALTER TABLE tracks ADD COLUMN legacy_play_count INTEGER NOT NULL DEFAULT 0;"),
            ("lastfm_pulled_count", "ALTER TABLE tracks ADD COLUMN lastfm_pulled_count INTEGER NOT NULL DEFAULT 0;"),
            ("local_unsynced_expired_count", "ALTER TABLE tracks ADD COLUMN local_unsynced_expired_count INTEGER NOT NULL DEFAULT 0;"),
        ];

        foreach (var (name, sql) in v2Cols)
        {
            if (!existing.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = sql;
                alter.ExecuteNonQuery();
            }
        }

        using (var idxCmd = conn.CreateCommand())
        {
            idxCmd.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_tracks_album ON tracks (album);
                CREATE INDEX IF NOT EXISTS idx_tracks_genre ON tracks (genre);
                CREATE INDEX IF NOT EXISTS idx_tracks_work_name ON tracks (work_name);
                CREATE TABLE IF NOT EXISTS schema_meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                INSERT INTO schema_meta (key, value) VALUES ('schema_version', '2')
                ON CONFLICT(key) DO UPDATE SET value = '2';
                """;
            idxCmd.ExecuteNonQuery();
        }
    }

    public static void EnsureLwwDeviceColumns(SqliteConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM pragma_table_info('tracks');";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                existing.Add(reader.GetString(0));
            }
        }
        if (existing.Count == 0) return;

        (string Name, string AlterSql)[] lwwDeviceCols =
        [
            ("dj_scene_device", "ALTER TABLE tracks ADD COLUMN dj_scene_device TEXT NOT NULL DEFAULT '';"),
            ("dj_vocals_device", "ALTER TABLE tracks ADD COLUMN dj_vocals_device TEXT NOT NULL DEFAULT '';"),
            ("dj_energy_device", "ALTER TABLE tracks ADD COLUMN dj_energy_device TEXT NOT NULL DEFAULT '';"),
            ("tempo_device", "ALTER TABLE tracks ADD COLUMN tempo_device TEXT NOT NULL DEFAULT '';"),
            ("mood_device", "ALTER TABLE tracks ADD COLUMN mood_device TEXT NOT NULL DEFAULT '';"),
            ("rating_device", "ALTER TABLE tracks ADD COLUMN rating_device TEXT NOT NULL DEFAULT '';"),
        ];
        foreach (var (name, sql) in lwwDeviceCols)
        {
            if (!existing.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = sql;
                alter.ExecuteNonQuery();
            }
        }
    }

    /// <summary>
    /// Idempotently upgrades an existing v1/v2 <c>manifest.db</c> to schema version 3:
    /// ensures v2+v3 columns (<c>dj_scene_mask</c>, <c>mood_cluster_mask</c>), v3 composite/partial indexes,
    /// <c>tracks_fts</c> FTS5 virtual table + sync triggers, backfills masks &amp; FTS5, and stamps version 3.
    /// </summary>
    public static void EnsureSchemaV3(SqliteConnection conn)
    {
        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "SELECT value FROM schema_meta WHERE key = 'schema_version';";
            try
            {
                if (string.Equals(verCmd.ExecuteScalar()?.ToString(), "3", StringComparison.Ordinal))
                {
                    EnsureLwwDeviceColumns(conn);
                    return;
                }
            }
            catch
            {
                // schema_meta may not exist yet
            }
        }

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT name FROM pragma_table_info('tracks');";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                existing.Add(reader.GetString(0));
            }
        }

        if (existing.Count == 0) return;

        (string Name, string AlterSql)[] upgradeCols =
        [
            ("disc_number", "ALTER TABLE tracks ADD COLUMN disc_number INTEGER NOT NULL DEFAULT 0;"),
            ("track_number", "ALTER TABLE tracks ADD COLUMN track_number INTEGER NOT NULL DEFAULT 0;"),
            ("publisher", "ALTER TABLE tracks ADD COLUMN publisher TEXT;"),
            ("legacy_play_count", "ALTER TABLE tracks ADD COLUMN legacy_play_count INTEGER NOT NULL DEFAULT 0;"),
            ("lastfm_pulled_count", "ALTER TABLE tracks ADD COLUMN lastfm_pulled_count INTEGER NOT NULL DEFAULT 0;"),
            ("local_unsynced_expired_count", "ALTER TABLE tracks ADD COLUMN local_unsynced_expired_count INTEGER NOT NULL DEFAULT 0;"),
            ("dj_scene_mask", "ALTER TABLE tracks ADD COLUMN dj_scene_mask INTEGER NOT NULL DEFAULT 0;"),
            ("mood_cluster_mask", "ALTER TABLE tracks ADD COLUMN mood_cluster_mask INTEGER NOT NULL DEFAULT 0;"),
            ("dj_scene_device", "ALTER TABLE tracks ADD COLUMN dj_scene_device TEXT NOT NULL DEFAULT '';"),
            ("dj_vocals_device", "ALTER TABLE tracks ADD COLUMN dj_vocals_device TEXT NOT NULL DEFAULT '';"),
            ("dj_energy_device", "ALTER TABLE tracks ADD COLUMN dj_energy_device TEXT NOT NULL DEFAULT '';"),
            ("tempo_device", "ALTER TABLE tracks ADD COLUMN tempo_device TEXT NOT NULL DEFAULT '';"),
            ("mood_device", "ALTER TABLE tracks ADD COLUMN mood_device TEXT NOT NULL DEFAULT '';"),
            ("rating_device", "ALTER TABLE tracks ADD COLUMN rating_device TEXT NOT NULL DEFAULT '';"),
        ];

        foreach (var (name, sql) in upgradeCols)
        {
            if (!existing.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = sql;
                alter.ExecuteNonQuery();
            }
        }

        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_tracks_rel_path ON tracks (rel_path);
                CREATE INDEX IF NOT EXISTS idx_tracks_rel_path_stat ON tracks (rel_path, file_size, mtime_ms, waveform_offset);
                CREATE INDEX IF NOT EXISTS idx_tracks_album ON tracks (album);
                CREATE INDEX IF NOT EXISTS idx_tracks_album_order ON tracks (album, disc_number, track_number);
                CREATE INDEX IF NOT EXISTS idx_tracks_genre ON tracks (genre);
                CREATE INDEX IF NOT EXISTS idx_tracks_energy ON tracks (dj_energy);
                CREATE INDEX IF NOT EXISTS idx_tracks_vocals ON tracks (dj_vocals);
                CREATE INDEX IF NOT EXISTS idx_tracks_tempo_bucket ON tracks (tempo_bucket);
                CREATE INDEX IF NOT EXISTS idx_tracks_rating ON tracks (rating);
                CREATE INDEX IF NOT EXISTS idx_tracks_year ON tracks (year);
                CREATE INDEX IF NOT EXISTS idx_tracks_play_count ON tracks (play_count_total);
                CREATE INDEX IF NOT EXISTS idx_tracks_scene_mask ON tracks (dj_scene_mask);
                CREATE INDEX IF NOT EXISTS idx_tracks_mood_mask ON tracks (mood_cluster_mask);
                CREATE INDEX IF NOT EXISTS idx_tracks_work ON tracks (album_artist, work_name);
                CREATE INDEX IF NOT EXISTS idx_tracks_work_name ON tracks (work_name);
                CREATE INDEX IF NOT EXISTS idx_tracks_last_played ON tracks (last_played_ts);
                CREATE INDEX IF NOT EXISTS idx_tracks_pending_wf ON tracks (track_uid) WHERE waveform_offset IS NULL;

                CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts5(
                    title, album, album_artist, artists_json, composers_json, conductors_json,
                    work_name, movement_name, genre, publisher,
                    content='tracks', content_rowid='rowid',
                    tokenize='unicode61 remove_diacritics 2'
                );

                CREATE TRIGGER IF NOT EXISTS tracks_ai AFTER INSERT ON tracks BEGIN
                    INSERT INTO tracks_fts(
                        rowid, title, album, album_artist, artists_json, composers_json,
                        conductors_json, work_name, movement_name, genre, publisher
                    ) VALUES (
                        new.rowid, new.title, new.album, new.album_artist, new.artists_json, new.composers_json,
                        new.conductors_json, new.work_name, new.movement_name, new.genre, new.publisher
                    );
                END;

                CREATE TRIGGER IF NOT EXISTS tracks_ad AFTER DELETE ON tracks BEGIN
                    INSERT INTO tracks_fts(
                        tracks_fts, rowid, title, album, album_artist, artists_json, composers_json,
                        conductors_json, work_name, movement_name, genre, publisher
                    ) VALUES (
                        'delete', old.rowid, old.title, old.album, old.album_artist, old.artists_json, old.composers_json,
                        old.conductors_json, old.work_name, old.movement_name, old.genre, old.publisher
                    );
                END;

                CREATE TRIGGER IF NOT EXISTS tracks_au AFTER UPDATE OF
                    title, album, album_artist, artists_json, composers_json,
                    conductors_json, work_name, movement_name, genre, publisher
                ON tracks
                WHEN old.title IS NOT new.title
                  OR old.album IS NOT new.album
                  OR old.album_artist IS NOT new.album_artist
                  OR old.artists_json IS NOT new.artists_json
                  OR old.composers_json IS NOT new.composers_json
                  OR old.conductors_json IS NOT new.conductors_json
                  OR old.work_name IS NOT new.work_name
                  OR old.movement_name IS NOT new.movement_name
                  OR old.genre IS NOT new.genre
                  OR old.publisher IS NOT new.publisher
                BEGIN
                    INSERT INTO tracks_fts(
                        tracks_fts, rowid, title, album, album_artist, artists_json, composers_json,
                        conductors_json, work_name, movement_name, genre, publisher
                    ) VALUES (
                        'delete', old.rowid, old.title, old.album, old.album_artist, old.artists_json, old.composers_json,
                        old.conductors_json, old.work_name, old.movement_name, old.genre, old.publisher
                    );
                    INSERT INTO tracks_fts(
                        rowid, title, album, album_artist, artists_json, composers_json,
                        conductors_json, work_name, movement_name, genre, publisher
                    ) VALUES (
                        new.rowid, new.title, new.album, new.album_artist, new.artists_json, new.composers_json,
                        new.conductors_json, new.work_name, new.movement_name, new.genre, new.publisher
                    );
                END;
                """;
            ddl.ExecuteNonQuery();
        }

        // Backfill scene & mood bitmasks for existing rows
        var maskUpdates = new List<(string Uid, int SceneMask, int MoodMask)>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT track_uid, dj_scene_json, mood_json FROM tracks WHERE dj_scene_json <> '[]' OR mood_json <> '[]';";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                string uid = r.GetString(0);
                string scJson = r.IsDBNull(1) ? "[]" : r.GetString(1);
                string mdJson = r.IsDBNull(2) ? "[]" : r.GetString(2);
                int sm = 0;
                int mm = 0;
                if (scJson.Length > 2)
                {
                    try { sm = FiveDimBitmasks.ComputeSceneMask(JsonSerializer.Deserialize<List<string>>(scJson)); } catch { }
                }
                if (mdJson.Length > 2)
                {
                    try { mm = FiveDimBitmasks.ComputeMoodClusterMask(JsonSerializer.Deserialize<List<string>>(mdJson)); } catch { }
                }
                if (sm != 0 || mm != 0)
                {
                    maskUpdates.Add((uid, sm, mm));
                }
            }
        }
        if (maskUpdates.Count > 0)
        {
            using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
            using var u = conn.CreateCommand();
            u.Transaction = tx;
            u.CommandText = "UPDATE tracks SET dj_scene_mask = $sm, mood_cluster_mask = $mm WHERE track_uid = $uid;";
            var pSm = u.Parameters.Add("$sm", SqliteType.Integer);
            var pMm = u.Parameters.Add("$mm", SqliteType.Integer);
            var pUid = u.Parameters.Add("$uid", SqliteType.Text);
            foreach (var (uid, sm, mm) in maskUpdates)
            {
                pSm.Value = sm;
                pMm.Value = mm;
                pUid.Value = uid;
                u.ExecuteNonQuery();
            }
            tx.Commit();
        }

        using (var finish = conn.CreateCommand())
        {
            finish.CommandText = """
                INSERT INTO tracks_fts(tracks_fts) VALUES('rebuild');
                CREATE TABLE IF NOT EXISTS schema_meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                INSERT INTO schema_meta (key, value) VALUES ('schema_version', '3')
                ON CONFLICT(key) DO UPDATE SET value = '3';
                INSERT INTO schema_meta (key, value) VALUES ('loudness_analysis_version', '2')
                ON CONFLICT(key) DO UPDATE SET value = '2';
                """;
            finish.ExecuteNonQuery();
        }
    }
}

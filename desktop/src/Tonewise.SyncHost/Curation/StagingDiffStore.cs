using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Tonewise.Interop;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public static class ProposalStatus
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Committed = "Committed";
    public const string RolledBack = "RolledBack";
}

public sealed record TagDiffProposal(
    string ProposalId,
    string TrackUid,
    string FieldName,
    string? OriginalValue,
    string SuggestedValue,
    double Confidence,
    string SourceTag,
    string Status = ProposalStatus.Pending,
    string? BatchId = null,
    long CreatedAtMs = 0
);

public sealed record CurationCommitResult(
    string BatchId,
    int CommittedCount,
    int PhysicalFilesUpdated = 0,
    IReadOnlyList<string>? CommittedTrackUids = null,
    IReadOnlyList<string>? PhysicalWriteFailures = null);

public sealed record RollbackBatchResult(
    int RolledBackCount,
    IReadOnlyList<string> AffectedTrackUids,
    IReadOnlyDictionary<string, Dictionary<string, string?>> ForwardUpdatesByTrack);

/// <summary>
/// Enforces the two anti-corruption curation laws against `manifest.db`:
/// 1) Fill-Missing Only (`IsFieldMissing`) unless explicitly unlocked;
/// 2) Staging Diff Queue preview + transactional batch commit and one-click rollback.
/// </summary>
public sealed class StagingDiffStore
{
    private static readonly IReadOnlyDictionary<string, string> FieldToColumnMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["dj_scene"] = "dj_scene_json",
            ["dj_scene_json"] = "dj_scene_json",
            ["dj_vocals"] = "dj_vocals",
            ["dj_energy"] = "dj_energy",
            ["tempo_bpm"] = "tempo_bpm",
            ["tempo_bucket"] = "tempo_bucket",
            ["mood"] = "mood_json",
            ["mood_json"] = "mood_json",
            ["genre"] = "genre",
            ["album"] = "album",
            ["year"] = "year",
            ["publisher"] = "publisher",
            ["rating"] = "rating",
            ["work"] = "work_name",
            ["work_name"] = "work_name",
            ["movement"] = "movement_name",
            ["movement_name"] = "movement_name",
            ["title"] = "title",
            ["album_artist"] = "album_artist",
            ["albumartist"] = "album_artist",
            ["artist"] = "artists_json",
            ["artists"] = "artists_json",
            ["artists_json"] = "artists_json",
            ["composer"] = "composers_json",
            ["composers"] = "composers_json",
            ["composers_json"] = "composers_json",
            ["conductor"] = "conductors_json",
            ["conductors"] = "conductors_json",
            ["conductors_json"] = "conductors_json",
            ["disc_number"] = "disc_number",
            ["track_number"] = "track_number",
            ["movement_number"] = "movement_number",
        };

    public static bool IsPhysicalTagField(string field)
    {
        if (string.IsNullOrWhiteSpace(field)) return false;
        string trimmed = field.Trim();
        string column = FieldToColumnMap.TryGetValue(trimmed, out string? mapped) ? mapped : trimmed.ToLowerInvariant();
        return IsPhysicalTagColumn(column);
    }

    public static bool RequiresPhysicalFileSuspension(IEnumerable<string> fields)
    {
        foreach (string field in fields)
        {
            if (IsPhysicalTagField(field)) return true;
        }
        return false;
    }

    private static bool IsPhysicalTagColumn(string column) => column switch
    {
        "title" or "album_artist" or "artists_json" or "composers_json" or "conductors_json"
            or "album" or "genre" or "year" or "publisher"
            or "work_name" or "movement_name" or "disc_number" or "track_number" or "movement_number"
            or "tempo_bpm" or "mood_json" or "dj_scene_json"
            or "dj_vocals" or "dj_energy" => true,
        _ => false,
    };

    private static readonly IReadOnlyDictionary<string, string> FieldToTimestampColumnMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["dj_scene_json"] = "dj_scene_ts",
            ["dj_vocals"] = "dj_vocals_ts",
            ["dj_energy"] = "dj_energy_ts",
            ["tempo_bpm"] = "tempo_ts",
            ["tempo_bucket"] = "tempo_ts",
            ["mood_json"] = "mood_ts",
            ["rating"] = "rating_ts",
        };

    private static readonly ConcurrentDictionary<string, byte> InitializedStoreKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> ActiveRollbackClaims = new(StringComparer.Ordinal);
    private const long StaleRollbackClaimTimeoutMs = 5 * 60 * 1000;
    private readonly object _schemaInitGate = new();

    public string DbPath { get; }
    public string StateDbPath { get; }
    public string? MusicRoot { get; }
    public bool FailOnMissingPhysicalFile { get; }

    public StagingDiffStore(
        string manifestDbPath,
        string? musicRoot = null,
        bool ensureSchemaImmediately = true,
        bool failOnMissingPhysicalFile = true)
    {
        DbPath = manifestDbPath;
        StateDbPath = DesktopStateStore.ResolveStateDbPath(manifestDbPath);
        MusicRoot = musicRoot ?? InferMusicRootFromDbPath(manifestDbPath);
        FailOnMissingPhysicalFile = failOnMissingPhysicalFile;
        if (ensureSchemaImmediately)
        {
            EnsureSchema();
        }
    }

    private static string? InferMusicRootFromDbPath(string dbPath)
    {
        string? dotDir = Path.GetDirectoryName(dbPath);
        if (string.IsNullOrWhiteSpace(dotDir)) return null;
        string name = Path.GetFileName(dotDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.Equals(name, ".tonewise", StringComparison.OrdinalIgnoreCase)
            ? Directory.GetParent(dotDir)?.FullName
            : Path.GetDirectoryName(dbPath);
    }

    public static bool IsFieldMissing(string? currentValue)
    {
        if (string.IsNullOrWhiteSpace(currentValue)) return true;
        string trimmed = currentValue.Trim();
        return trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase)
               || trimmed == "[]"
               || trimmed == "0";
    }

    public static TagDiffProposal? TryCreateProposal(
        string trackUid,
        string fieldName,
        string? originalValue,
        string suggestedValue,
        double confidence,
        string sourceTag,
        bool forceOverwriteUnlocked = false)
    {
        if (string.IsNullOrWhiteSpace(suggestedValue)) return null;
        if (!forceOverwriteUnlocked && !IsFieldMissing(originalValue)) return null;
        if (string.Equals(originalValue?.Trim(), suggestedValue.Trim(), StringComparison.OrdinalIgnoreCase)) return null;

        string normalizedField = ResolveColumnName(fieldName);
        if (!forceOverwriteUnlocked
            && normalizedField is "dj_vocals" or "dj_energy"
            && suggestedValue.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return new TagDiffProposal(
            ProposalId: $"{trackUid}:{normalizedField}",
            TrackUid: trackUid,
            FieldName: normalizedField,
            OriginalValue: originalValue,
            SuggestedValue: suggestedValue,
            Confidence: Math.Clamp(confidence, 0.0, 1.0),
            SourceTag: sourceTag,
            Status: ProposalStatus.Pending,
            BatchId: null,
            CreatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        );
    }

    public void EnsureSchema()
    {
        EnsureSchemaIfNeeded(force: true);
    }

    private void EnsureSchemaIfNeeded(bool force = false)
    {
        string key = $"{Path.GetFullPath(DbPath)}|{Path.GetFullPath(StateDbPath)}";
        if (!force && InitializedStoreKeys.ContainsKey(key) && File.Exists(StateDbPath))
        {
            return;
        }

        lock (_schemaInitGate)
        {
            if (!force && InitializedStoreKeys.ContainsKey(key) && File.Exists(StateDbPath))
            {
                return;
            }

            string? dbDir = Path.GetDirectoryName(Path.GetFullPath(DbPath));
            if (!string.IsNullOrWhiteSpace(dbDir))
            {
                Directory.CreateDirectory(dbDir);
            }
            DesktopStateStore.EnsureSchemaOnce(StateDbPath);
            if (File.Exists(DbPath))
            {
                using var conn = OpenConnection();
                EnsureOptionalTrackColumns(conn);
                DesktopStateStore.MigrateLegacyOperationalTablesIfPresent(DbPath, StateDbPath);
            }
            InitializedStoreKeys.TryAdd(key, 0);
        }
    }

    public int EnqueueProposals(IEnumerable<TagDiffProposal> proposals, bool forceOverwriteUnlocked = false)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateConnection();
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
        int inserted = 0;

        foreach (var p in proposals)
        {
            if (string.IsNullOrWhiteSpace(p.SuggestedValue)) continue;
            if (!forceOverwriteUnlocked && !IsFieldMissing(p.OriginalValue)) continue;

            string col = ResolveColumnName(p.FieldName);
            if (!forceOverwriteUnlocked
                && col is "dj_vocals" or "dj_energy"
                && p.SuggestedValue.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            long ts = p.CreatedAtMs > 0 ? p.CreatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string id = string.IsNullOrWhiteSpace(p.ProposalId) ? $"{p.TrackUid}:{col}" : p.ProposalId;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO staging_diff_queue (
                    proposal_id, track_uid, field_name, original_value, suggested_value,
                    confidence, source_tag, status, batch_id, created_at_ms
                ) VALUES ($id, $uid, $field, $orig, $sugg, $conf, $src, $status, NULL, $ts)
                ON CONFLICT(proposal_id) DO UPDATE SET
                    original_value = excluded.original_value,
                    suggested_value = excluded.suggested_value,
                    confidence = excluded.confidence,
                    source_tag = excluded.source_tag,
                    status = $status,
                    batch_id = NULL,
                    created_at_ms = excluded.created_at_ms
                WHERE COALESCE(staging_diff_queue.status, '') = 'Pending';
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$uid", p.TrackUid);
            cmd.Parameters.AddWithValue("$field", col);
            cmd.Parameters.AddWithValue("$orig", (object?)p.OriginalValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sugg", p.SuggestedValue);
            cmd.Parameters.AddWithValue("$conf", p.Confidence);
            cmd.Parameters.AddWithValue("$src", p.SourceTag);
            cmd.Parameters.AddWithValue("$status", ProposalStatus.Pending);
            cmd.Parameters.AddWithValue("$ts", ts);
            cmd.ExecuteNonQuery();
            inserted++;
        }

        tx.Commit();
        return inserted;
    }

    public IReadOnlyList<TagDiffProposal> GetPendingProposals(int limit = 0)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = limit > 0
            ? """
              SELECT proposal_id, track_uid, field_name, original_value, suggested_value,
                     confidence, source_tag, status, batch_id, created_at_ms
              FROM staging_diff_queue
              WHERE status IN ('Pending', 'Approved')
              ORDER BY CASE WHEN status = 'Approved' THEN 0 ELSE 1 END, confidence DESC, created_at_ms DESC
              LIMIT $lim;
              """
            : """
              SELECT proposal_id, track_uid, field_name, original_value, suggested_value,
                     confidence, source_tag, status, batch_id, created_at_ms
              FROM staging_diff_queue
              WHERE status IN ('Pending', 'Approved')
              ORDER BY CASE WHEN status = 'Approved' THEN 0 ELSE 1 END, confidence DESC, created_at_ms DESC;
              """;
        if (limit > 0)
        {
            cmd.Parameters.AddWithValue("$lim", limit);
        }

        var list = new List<TagDiffProposal>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TagDiffProposal(
                ProposalId: reader.GetString(0),
                TrackUid: reader.GetString(1),
                FieldName: reader.GetString(2),
                OriginalValue: reader.IsDBNull(3) ? null : reader.GetString(3),
                SuggestedValue: reader.GetString(4),
                Confidence: reader.GetDouble(5),
                SourceTag: reader.GetString(6),
                Status: reader.GetString(7),
                BatchId: reader.IsDBNull(8) ? null : reader.GetString(8),
                CreatedAtMs: reader.GetInt64(9)
            ));
        }
        return list;
    }

    public (int ApprovedCount, int PendingCount) GetPendingProposalCounts()
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN status = 'Approved' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 'Pending' THEN 1 ELSE 0 END), 0)
            FROM staging_diff_queue;
            """;
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            return (reader.GetInt32(0), reader.GetInt32(1));
        }
        return (0, 0);
    }

    public IReadOnlyList<string> GetCommitCandidateTrackUids(
        double autoApproveThreshold = 0.80,
        int maxProposals = 500)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        int limit = maxProposals > 0 ? maxProposals : 100_000;
        cmd.CommandText = """
            SELECT DISTINCT track_uid
            FROM (
                SELECT track_uid
                FROM staging_diff_queue
                WHERE status = 'Approved' OR (status = 'Pending' AND confidence >= $thresh)
                ORDER BY CASE WHEN status = 'Approved' THEN 0 ELSE 1 END, confidence DESC, created_at_ms DESC
                LIMIT $lim
            );
            """;
        cmd.Parameters.AddWithValue("$thresh", autoApproveThreshold);
        cmd.Parameters.AddWithValue("$lim", limit);
        var uids = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            uids.Add(reader.GetString(0));
        }
        return uids;
    }

    public void SetProposalApproval(string proposalId, bool approved)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE staging_diff_queue SET status = $st WHERE proposal_id = $id;";
        cmd.Parameters.AddWithValue("$st", approved ? ProposalStatus.Approved : ProposalStatus.Rejected);
        cmd.Parameters.AddWithValue("$id", proposalId);
        cmd.ExecuteNonQuery();
    }

    public int ApproveAllHighConfidence(double minConfidence = 0.80)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE staging_diff_queue
            SET status = 'Approved'
            WHERE status = 'Pending' AND confidence >= $thresh;
            """;
        cmd.Parameters.AddWithValue("$thresh", minConfidence);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Deletes Pending and Rejected proposals only; explicitly Approved proposals are preserved.
    /// </summary>
    public int ClearPendingProposals()
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM staging_diff_queue WHERE status IN ('Pending', 'Rejected');";
        return cmd.ExecuteNonQuery();
    }

    public int CountPendingAtOrAbove(double minConfidence)
    {
        EnsureSchemaIfNeeded();
        using var conn = OpenStateReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM staging_diff_queue WHERE status = 'Pending' AND confidence >= $thresh;";
        cmd.Parameters.AddWithValue("$thresh", minConfidence);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public CurationCommitResult CommitApprovedBatch(
        string? customBatchId = null,
        double autoApproveThreshold = 0.80,
        int maxProposals = 500,
        int maxPhysicalFiles = 25)
    {
        string batchId = string.IsNullOrWhiteSpace(customBatchId)
            ? $"batch-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}"
            : customBatchId;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        EnsureSchemaIfNeeded();
        using var stateConn = OpenStateConnection();
        var targets = new List<TagDiffProposal>();
        using (var selectCmd = stateConn.CreateCommand())
        {
            int limit = maxProposals > 0 ? maxProposals : 100_000;
            selectCmd.CommandText = """
                SELECT proposal_id, track_uid, field_name, original_value, suggested_value,
                       confidence, source_tag, status, batch_id, created_at_ms
                FROM staging_diff_queue
                WHERE status = 'Approved' OR (status = 'Pending' AND confidence >= $thresh)
                ORDER BY CASE WHEN status = 'Approved' THEN 0 ELSE 1 END, confidence DESC, created_at_ms DESC
                LIMIT $lim;
                """;
            selectCmd.Parameters.AddWithValue("$thresh", autoApproveThreshold);
            selectCmd.Parameters.AddWithValue("$lim", limit);
            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
            {
                targets.Add(new TagDiffProposal(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetDouble(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.GetInt64(9)
                ));
            }
        }

        if (targets.Count == 0)
        {
            return new CurationCommitResult(batchId, 0);
        }

        using var conn = OpenConnection();
        EnsureOptionalTrackColumns(conn);

        var batchTargets = new List<TagDiffProposal>(targets.Count);
        var updatesByTrack = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        int physicalLimit = maxPhysicalFiles > 0 ? maxPhysicalFiles : int.MaxValue;
        var tracksBeyondPhysicalLimit = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in targets)
        {
            string column = ResolveColumnName(item.FieldName);
            if (IsPhysicalTagColumn(column))
            {
                if (tracksBeyondPhysicalLimit.Contains(item.TrackUid))
                {
                    continue;
                }
                if (!updatesByTrack.TryGetValue(item.TrackUid, out var trackUpdates))
                {
                    if (updatesByTrack.Count >= physicalLimit)
                    {
                        tracksBeyondPhysicalLimit.Add(item.TrackUid);
                        continue;
                    }
                    trackUpdates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    updatesByTrack[item.TrackUid] = trackUpdates;
                }
                trackUpdates[column] = NormalizeColumnForPhysicalWrite(column, item.SuggestedValue);
            }
            batchTargets.Add(item);
        }

        if (batchTargets.Count == 0)
        {
            return new CurationCommitResult(batchId, 0);
        }

        var (physicalResults, physicalFailures) = WriteBackPhysicalFilesOutsideTx(conn, updatesByTrack, physicalLimit);

        int committed = 0;
        var committedItems = new List<TagDiffProposal>(batchTargets.Count);
        var failedPhysicalItems = new List<TagDiffProposal>();
        using (var tx = TonewiseSqlite.BeginImmediateTransaction(conn))
        {
            foreach (var item in batchTargets)
            {
                string column = ResolveColumnName(item.FieldName);
                if (IsPhysicalTagColumn(column) && physicalFailures.ContainsKey(item.TrackUid))
                {
                    failedPhysicalItems.Add(item);
                    continue;
                }
                ApplyTrackColumnValue(conn, tx, item.TrackUid, column, item.SuggestedValue, nowMs);
                committedItems.Add(item);
                committed++;
            }

            ApplyPhysicalFingerprintsInTx(conn, tx, physicalResults);
            tx.Commit();
        }

        using (var stateTx = TonewiseSqlite.BeginImmediateTransaction(stateConn))
        {
            foreach (var item in committedItems)
            {
                using var markCmd = stateConn.CreateCommand();
                markCmd.Transaction = stateTx;
                markCmd.CommandText = "UPDATE staging_diff_queue SET status = $st, batch_id = $bid WHERE proposal_id = $id;";
                markCmd.Parameters.AddWithValue("$st", ProposalStatus.Committed);
                markCmd.Parameters.AddWithValue("$bid", batchId);
                markCmd.Parameters.AddWithValue("$id", item.ProposalId);
                markCmd.ExecuteNonQuery();
            }

            foreach (var failedItem in failedPhysicalItems)
            {
                if (failedItem.Status != ProposalStatus.Approved)
                {
                    using var keepApprovedCmd = stateConn.CreateCommand();
                    keepApprovedCmd.Transaction = stateTx;
                    keepApprovedCmd.CommandText = "UPDATE staging_diff_queue SET status = $st, batch_id = NULL WHERE proposal_id = $id;";
                    keepApprovedCmd.Parameters.AddWithValue("$st", ProposalStatus.Approved);
                    keepApprovedCmd.Parameters.AddWithValue("$id", failedItem.ProposalId);
                    keepApprovedCmd.ExecuteNonQuery();
                }
            }

            if (committed > 0)
            {
                using var batchCmd = stateConn.CreateCommand();
                batchCmd.Transaction = stateTx;
                batchCmd.CommandText = """
                    INSERT INTO curation_batches (batch_id, committed_at_ms, item_count, rolled_back)
                    VALUES ($bid, $ts, $cnt, 0);
                    """;
                batchCmd.Parameters.AddWithValue("$bid", batchId);
                batchCmd.Parameters.AddWithValue("$ts", nowMs);
                batchCmd.Parameters.AddWithValue("$cnt", committed);
                batchCmd.ExecuteNonQuery();
            }
            stateTx.Commit();
        }

        var committedUids = committedItems.Select(t => t.TrackUid).Distinct(StringComparer.Ordinal).ToList();
        return new CurationCommitResult(
            batchId,
            committed,
            physicalResults.Count,
            committedUids,
            physicalFailures.Count > 0 ? physicalFailures.Values.ToList() : null);
    }

    public CurationCommitResult ApplyDirectCuratedEdits(
        IEnumerable<string> trackUids,
        IReadOnlyDictionary<string, string?> fieldUpdates,
        string batchPrefix = "batch-lexicon")
    {
        var uids = trackUids
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        string batchId = $"{batchPrefix}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        if (uids.Count == 0 || fieldUpdates.Count == 0)
        {
            return new CurationCommitResult(batchId, 0);
        }

        var normalizedUpdates = new List<(string Column, string? Value)>();
        foreach (var (key, val) in fieldUpdates)
        {
            string col = ResolveColumnName(key);
            normalizedUpdates.Add((col, NormalizeColumnForPhysicalWrite(col, val)));
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        EnsureSchemaIfNeeded();
        using var conn = OpenConnection();

        var fileUpdatesByTrack = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        foreach (string uid in uids)
        {
            foreach (var (col, val) in normalizedUpdates)
            {
                if (IsPhysicalTagColumn(col))
                {
                    if (!fileUpdatesByTrack.TryGetValue(uid, out var trackUpdates))
                    {
                        trackUpdates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                        fileUpdatesByTrack[uid] = trackUpdates;
                    }
                    trackUpdates[col] = val;
                }
            }
        }

        var (physicalResults, physicalFailures) = WriteBackPhysicalFilesOutsideTx(conn, fileUpdatesByTrack);

        int committed = 0;
        var appliedAudit = new List<(string TrackUid, string Column, string? OrigVal, string NewVal)>();
        using (var tx = TonewiseSqlite.BeginImmediateTransaction(conn))
        {
            foreach (string uid in uids)
            {
                foreach (var (col, val) in normalizedUpdates)
                {
                    if (IsPhysicalTagColumn(col) && physicalFailures.ContainsKey(uid))
                    {
                        continue;
                    }

                    string? origVal = null;
                    using (var origCmd = conn.CreateCommand())
                    {
                        origCmd.Transaction = tx;
                        origCmd.CommandText = $"SELECT {col} FROM tracks WHERE track_uid = $uid;";
                        origCmd.Parameters.AddWithValue("$uid", uid);
                        object? rawOrig = origCmd.ExecuteScalar();
                        if (rawOrig is not null && rawOrig != DBNull.Value)
                        {
                            origVal = Convert.ToString(rawOrig, System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }

                    ApplyTrackColumnValue(conn, tx, uid, col, val, nowMs);
                    appliedAudit.Add((uid, col, origVal, val ?? ""));
                    committed++;
                }
            }

            ApplyPhysicalFingerprintsInTx(conn, tx, physicalResults);
            tx.Commit();
        }

        if (committed > 0)
        {
            using var stateConn = OpenStateConnection();
            using var stateTx = TonewiseSqlite.BeginImmediateTransaction(stateConn);
            foreach (var (uid, col, origVal, newVal) in appliedAudit)
            {
                using var qCmd = stateConn.CreateCommand();
                qCmd.Transaction = stateTx;
                qCmd.CommandText = """
                    INSERT INTO staging_diff_queue (
                        proposal_id, track_uid, field_name, original_value, suggested_value,
                        confidence, source_tag, status, batch_id, created_at_ms
                    ) VALUES ($id, $uid, $field, $orig, $sugg, 1.0, 'Lexicon-T', 'Committed', $bid, $ts)
                    ON CONFLICT(proposal_id) DO UPDATE SET
                        original_value = excluded.original_value,
                        suggested_value = excluded.suggested_value,
                        status = 'Committed',
                        batch_id = excluded.batch_id,
                        created_at_ms = excluded.created_at_ms;
                    """;
                qCmd.Parameters.AddWithValue("$id", $"lexicon:{batchId}:{uid}:{col}");
                qCmd.Parameters.AddWithValue("$uid", uid);
                qCmd.Parameters.AddWithValue("$field", col);
                qCmd.Parameters.AddWithValue("$orig", (object?)origVal ?? DBNull.Value);
                qCmd.Parameters.AddWithValue("$sugg", newVal);
                qCmd.Parameters.AddWithValue("$bid", batchId);
                qCmd.Parameters.AddWithValue("$ts", nowMs);
                qCmd.ExecuteNonQuery();
            }

            using var batchCmd = stateConn.CreateCommand();
            batchCmd.Transaction = stateTx;
            batchCmd.CommandText = """
                INSERT INTO curation_batches (batch_id, committed_at_ms, item_count, rolled_back)
                VALUES ($bid, $ts, $cnt, 0);
                """;
            batchCmd.Parameters.AddWithValue("$bid", batchId);
            batchCmd.Parameters.AddWithValue("$ts", nowMs);
            batchCmd.Parameters.AddWithValue("$cnt", committed);
            batchCmd.ExecuteNonQuery();
            stateTx.Commit();
        }

        var committedUids = appliedAudit.Select(a => a.TrackUid).Distinct(StringComparer.Ordinal).ToList();
        return new CurationCommitResult(
            batchId,
            committed,
            physicalResults.Count,
            committedUids,
            physicalFailures.Count > 0 ? physicalFailures.Values.ToList() : null);
    }

    public int RollbackBatch(string batchId) => RollbackBatchDetailed(batchId).RolledBackCount;

    public RollbackBatchResult RollbackBatchDetailed(string batchId)
    {
        EnsureSchemaIfNeeded();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var stateConn = OpenStateConnection();

        var items = new List<(string ProposalId, string TrackUid, string FieldName, string? OriginalValue, string? SuggestedValue)>();
        bool hasClaimTsCol = false;
        using (var colCheck = stateConn.CreateCommand())
        {
            colCheck.CommandText = "SELECT name FROM pragma_table_info('curation_batches');";
            using var colReader = colCheck.ExecuteReader();
            while (colReader.Read())
            {
                if (string.Equals(colReader.GetString(0), "rollback_claimed_at_ms", StringComparison.OrdinalIgnoreCase))
                {
                    hasClaimTsCol = true;
                    break;
                }
            }
        }
        if (!hasClaimTsCol)
        {
            try
            {
                using var alter = stateConn.CreateCommand();
                alter.CommandText = "ALTER TABLE curation_batches ADD COLUMN rollback_claimed_at_ms INTEGER NOT NULL DEFAULT 0;";
                alter.ExecuteNonQuery();
                hasClaimTsCol = true;
            }
            catch
            {
                // Best-effort; fall back to in-process guard only
            }
        }

        if (!ActiveRollbackClaims.TryAdd(batchId, 0))
        {
            return new RollbackBatchResult(0, [], new Dictionary<string, Dictionary<string, string?>>());
        }

        bool claimedInDb = false;
        using (var claimTx = TonewiseSqlite.BeginImmediateTransaction(stateConn))
        {
            using (var checkCmd = stateConn.CreateCommand())
            {
                checkCmd.Transaction = claimTx;
                checkCmd.CommandText = hasClaimTsCol
                    ? "SELECT rolled_back, rollback_claimed_at_ms FROM curation_batches WHERE batch_id = $bid;"
                    : "SELECT rolled_back, 0 FROM curation_batches WHERE batch_id = $bid;";
                checkCmd.Parameters.AddWithValue("$bid", batchId);
                using var reader = checkCmd.ExecuteReader();
                if (!reader.Read())
                {
                    ActiveRollbackClaims.TryRemove(batchId, out _);
                    return new RollbackBatchResult(0, [], new Dictionary<string, Dictionary<string, string?>>());
                }
                long rolledBack = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                long claimedAtMs = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                bool canReclaimStale = rolledBack == 2 && (nowMs - claimedAtMs >= StaleRollbackClaimTimeoutMs || claimedAtMs == 0);
                if (rolledBack != 0 && !canReclaimStale)
                {
                    ActiveRollbackClaims.TryRemove(batchId, out _);
                    return new RollbackBatchResult(0, [], new Dictionary<string, Dictionary<string, string?>>());
                }
            }

            using (var listCmd = stateConn.CreateCommand())
            {
                listCmd.Transaction = claimTx;
                listCmd.CommandText = """
                    SELECT proposal_id, track_uid, field_name, original_value, suggested_value
                    FROM staging_diff_queue
                    WHERE batch_id = $bid AND status = 'Committed';
                    """;
                listCmd.Parameters.AddWithValue("$bid", batchId);
                using var reader = listCmd.ExecuteReader();
                while (reader.Read())
                {
                    items.Add((
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)
                    ));
                }
            }

            // Atomically claim the batch so concurrent RollbackBatch calls cannot double-rollback.
            using (var claimCmd = stateConn.CreateCommand())
            {
                claimCmd.Transaction = claimTx;
                claimCmd.CommandText = hasClaimTsCol
                    ? "UPDATE curation_batches SET rolled_back = 2, rollback_claimed_at_ms = $now WHERE batch_id = $bid AND (rolled_back = 0 OR (rolled_back = 2 AND (rollback_claimed_at_ms = 0 OR $now - rollback_claimed_at_ms >= $stale)));"
                    : "UPDATE curation_batches SET rolled_back = 2 WHERE batch_id = $bid AND (rolled_back = 0 OR rolled_back = 2);";
                claimCmd.Parameters.AddWithValue("$bid", batchId);
                if (hasClaimTsCol)
                {
                    claimCmd.Parameters.AddWithValue("$now", nowMs);
                    claimCmd.Parameters.AddWithValue("$stale", StaleRollbackClaimTimeoutMs);
                }
                if (claimCmd.ExecuteNonQuery() == 0)
                {
                    ActiveRollbackClaims.TryRemove(batchId, out _);
                    return new RollbackBatchResult(0, [], new Dictionary<string, Dictionary<string, string?>>());
                }
            }
            claimTx.Commit();
            claimedInDb = true;
        }

        try
        {
        using var conn = OpenConnection();
        EnsureOptionalTrackColumns(conn);

        var rollbackUpdatesByTrack = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string column = ResolveColumnName(item.FieldName);
            if (IsPhysicalTagColumn(column))
            {
                if (!rollbackUpdatesByTrack.TryGetValue(item.TrackUid, out var trackUpdates))
                {
                    trackUpdates = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    rollbackUpdatesByTrack[item.TrackUid] = trackUpdates;
                }
                trackUpdates[column] = NormalizeColumnForPhysicalWrite(column, item.OriginalValue);
            }
        }

        var (physicalResults, physicalFailures) = WriteBackPhysicalFilesOutsideTx(conn, rollbackUpdatesByTrack);

        var rolledBackItems = new List<(string ProposalId, string TrackUid, string FieldName, string? OriginalValue, string? SuggestedValue)>();
        var forwardUpdatesByTrack = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        int skippedCount = 0;
        using (var tx = TonewiseSqlite.BeginImmediateTransaction(conn))
        {
            foreach (var item in items)
            {
                string column = ResolveColumnName(item.FieldName);
                if (IsPhysicalTagColumn(column) && physicalFailures.ContainsKey(item.TrackUid))
                {
                    skippedCount++;
                    continue;
                }
                ApplyTrackColumnValue(conn, tx, item.TrackUid, column, item.OriginalValue, nowMs);
                rolledBackItems.Add(item);
                if (!forwardUpdatesByTrack.TryGetValue(item.TrackUid, out var fwd))
                {
                    fwd = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    forwardUpdatesByTrack[item.TrackUid] = fwd;
                }
                fwd[column] = item.SuggestedValue;
            }

            ApplyPhysicalFingerprintsInTx(conn, tx, physicalResults);
            tx.Commit();
        }

        using (var stateTx = TonewiseSqlite.BeginImmediateTransaction(stateConn))
        {
            foreach (var item in rolledBackItems)
            {
                using var updCmd = stateConn.CreateCommand();
                updCmd.Transaction = stateTx;
                updCmd.CommandText = "UPDATE staging_diff_queue SET status = $st WHERE proposal_id = $id;";
                updCmd.Parameters.AddWithValue("$st", ProposalStatus.RolledBack);
                updCmd.Parameters.AddWithValue("$id", item.ProposalId);
                updCmd.ExecuteNonQuery();
            }

            using var markBatchCmd = stateConn.CreateCommand();
            markBatchCmd.Transaction = stateTx;
            markBatchCmd.CommandText = hasClaimTsCol
                ? "UPDATE curation_batches SET rolled_back = $rb, rollback_claimed_at_ms = 0 WHERE batch_id = $bid;"
                : "UPDATE curation_batches SET rolled_back = $rb WHERE batch_id = $bid;";
            markBatchCmd.Parameters.AddWithValue("$rb", skippedCount == 0 ? 1 : 0);
            markBatchCmd.Parameters.AddWithValue("$bid", batchId);
            markBatchCmd.ExecuteNonQuery();
            stateTx.Commit();
        }

        var affectedUids = rolledBackItems.Select(x => x.TrackUid).Distinct(StringComparer.Ordinal).ToList();
        return new RollbackBatchResult(rolledBackItems.Count, affectedUids, forwardUpdatesByTrack);
        }
        catch
        {
            if (claimedInDb)
            {
                try
                {
                    using var resetCmd = stateConn.CreateCommand();
                    resetCmd.CommandText = hasClaimTsCol
                        ? "UPDATE curation_batches SET rolled_back = 0, rollback_claimed_at_ms = 0 WHERE batch_id = $bid AND rolled_back = 2;"
                        : "UPDATE curation_batches SET rolled_back = 0 WHERE batch_id = $bid AND rolled_back = 2;";
                    resetCmd.Parameters.AddWithValue("$bid", batchId);
                    resetCmd.ExecuteNonQuery();
                }
                catch
                {
                    // Best-effort release of provisional claim
                }
            }
            throw;
        }
        finally
        {
            ActiveRollbackClaims.TryRemove(batchId, out _);
        }
    }

    private (List<(string TrackUid, AudioFrameFingerprint Fingerprint, long MtimeMs)> Succeeded, Dictionary<string, string> FailedByTrack) WriteBackPhysicalFilesOutsideTx(
        SqliteConnection conn,
        Dictionary<string, Dictionary<string, string?>> updatesByTrack,
        int maxPhysicalFiles = int.MaxValue)
    {
        var results = new List<(string TrackUid, AudioFrameFingerprint Fingerprint, long MtimeMs)>();
        var failedByTrack = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(MusicRoot) || updatesByTrack.Count == 0 || maxPhysicalFiles <= 0)
            return (results, failedByTrack);

        string rootFull = Path.GetFullPath(MusicRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        // Batch-fetch rel_path for target track UIDs up front to avoid per-track SQLite roundtrips.
        var relPathByUid = new Dictionary<string, string>(updatesByTrack.Count, StringComparer.Ordinal);
        var uidList = updatesByTrack.Keys.ToList();
        const int batchSize = 200;
        for (int offset = 0; offset < uidList.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, uidList.Count - offset);
            using var pathCmd = conn.CreateCommand();
            var paramNames = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                string pName = $"$u{i}";
                paramNames.Add(pName);
                pathCmd.Parameters.AddWithValue(pName, uidList[offset + i]);
            }
            pathCmd.CommandText = $"SELECT track_uid, rel_path FROM tracks WHERE track_uid IN ({string.Join(",", paramNames)});";
            using var reader = pathCmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1))
                {
                    string rel = reader.GetString(1);
                    if (!string.IsNullOrWhiteSpace(rel))
                    {
                        relPathByUid[reader.GetString(0)] = rel;
                    }
                }
            }
        }

        var workItems = new List<(string TrackUid, string RelPath, string FullPath, Dictionary<string, string?> Updates)>(updatesByTrack.Count);
        foreach (var (uid, updates) in updatesByTrack)
        {
            if (workItems.Count >= maxPhysicalFiles)
            {
                failedByTrack[uid] = "超出单批物理写回上限，已顺延至下一批次";
                continue;
            }
            if (!relPathByUid.TryGetValue(uid, out string? relPath)) continue;
            string fullPath = Path.GetFullPath(Path.Combine(MusicRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                failedByTrack[uid] = $"拒绝越界路径物理写回: {relPath}";
                continue;
            }
            if (!LongPathHelper.FileExists(fullPath))
            {
                if (FailOnMissingPhysicalFile)
                {
                    failedByTrack[uid] = $"物理音频文件不存在: {relPath}";
                }
                continue;
            }
            string ioPath = LongPathHelper.ToExtendedIfLong(fullPath);
            workItems.Add((uid, relPath, ioPath, updates));
        }

        if (workItems.Count == 1)
        {
            var w = workItems[0];
            try
            {
                var fp = TonewiseCoreClient.WriteAudioTags(w.FullPath, w.Updates);
                long mtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(w.FullPath)).ToUnixTimeMilliseconds();
                results.Add((w.TrackUid, fp, mtimeMs));
            }
            catch (Exception ex)
            {
                failedByTrack[w.TrackUid] = $"{w.RelPath}: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"Physical tag writeback failed for {w.RelPath}: {ex.Message}");
            }
        }
        else if (workItems.Count > 1)
        {
            var bagOk = new ConcurrentBag<(string TrackUid, AudioFrameFingerprint Fingerprint, long MtimeMs)>();
            var bagErr = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            Parallel.ForEach(
                workItems,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
                w =>
                {
                    try
                    {
                        var fp = TonewiseCoreClient.WriteAudioTags(w.FullPath, w.Updates);
                        long mtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(w.FullPath)).ToUnixTimeMilliseconds();
                        bagOk.Add((w.TrackUid, fp, mtimeMs));
                    }
                    catch (Exception ex)
                    {
                        bagErr[w.TrackUid] = $"{w.RelPath}: {ex.Message}";
                        System.Diagnostics.Debug.WriteLine($"Physical tag writeback failed for {w.RelPath}: {ex.Message}");
                    }
                });
            results.AddRange(bagOk);
            foreach (var kv in bagErr)
            {
                failedByTrack[kv.Key] = kv.Value;
            }
        }
        return (results, failedByTrack);
    }

    private static void ApplyPhysicalFingerprintsInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(string TrackUid, AudioFrameFingerprint Fingerprint, long MtimeMs)> physicalResults)
    {
        foreach (var (uid, fp, mtimeMs) in physicalResults)
        {
            byte[] newHeaderHash = Convert.FromHexString(fp.HeaderBlake3Hex);
            using var syncCmd = conn.CreateCommand();
            syncCmd.Transaction = tx;
            syncCmd.CommandText = """
                UPDATE tracks
                SET header_size = $hsize,
                    header_blake3 = $hhash,
                    file_size = $fsize,
                    mtime_ms = $mtime
                WHERE track_uid = $uid;
                """;
            syncCmd.Parameters.AddWithValue("$hsize", (long)fp.HeaderSize);
            syncCmd.Parameters.AddWithValue("$hhash", newHeaderHash);
            syncCmd.Parameters.AddWithValue("$fsize", (long)fp.FileSize);
            syncCmd.Parameters.AddWithValue("$mtime", mtimeMs);
            syncCmd.Parameters.AddWithValue("$uid", uid);
            syncCmd.ExecuteNonQuery();
        }
    }

    public static List<(List<string> TrackUids, Dictionary<string, string?> Updates)> GroupForwardUpdatesBySignature(
        IReadOnlyDictionary<string, Dictionary<string, string?>> forwardUpdatesByTrack)
    {
        var grouped = new Dictionary<string, (List<string> TrackUids, Dictionary<string, string?> Updates)>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();
        foreach (var (uid, updates) in forwardUpdatesByTrack)
        {
            if (string.IsNullOrWhiteSpace(uid) || updates.Count == 0) continue;
            var canonicalPairs = updates
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new KeyValuePair<string, string?>(kv.Key.ToLowerInvariant(), kv.Value))
                .ToList();
            string sig = JsonSerializer.Serialize(canonicalPairs);
            if (!grouped.TryGetValue(sig, out var bucket))
            {
                bucket = (new List<string>(), new Dictionary<string, string?>(updates, StringComparer.OrdinalIgnoreCase));
                grouped[sig] = bucket;
                orderedKeys.Add(sig);
            }
            bucket.TrackUids.Add(uid);
        }

        var result = new List<(List<string> TrackUids, Dictionary<string, string?> Updates)>(orderedKeys.Count);
        foreach (string key in orderedKeys)
        {
            result.Add(grouped[key]);
        }
        return result;
    }

    private static string? NormalizeColumnForPhysicalWrite(string column, string? rawValue)
    {
        if (rawValue is null) return null;
        object coerced = CoerceColumnValue(column, rawValue);
        if (coerced == DBNull.Value) return null;
        return coerced switch
        {
            double d => d.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => Convert.ToString(coerced, System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private static string ResolveColumnName(string fieldName)
    {
        if (!FieldToColumnMap.TryGetValue(fieldName.Trim(), out string? col))
        {
            throw new ArgumentException($"Unsupported curation field '{fieldName}'", nameof(fieldName));
        }
        return col;
    }

    private static void ApplyTrackColumnValue(
        SqliteConnection conn,
        SqliteTransaction tx,
        string trackUid,
        string column,
        string? rawValue,
        long lwwTsMs)
    {
        object dbVal = rawValue is null
            ? (column.EndsWith("_json", StringComparison.Ordinal)
                ? "[]"
                : (column is "disc_number" or "track_number" or "rating"
                    ? 0
                    : (column == "title" ? "" : DBNull.Value)))
            : CoerceColumnValue(column, rawValue);

        string? maskCol = null;
        int maskVal = 0;
        if (column == "dj_scene_json")
        {
            maskCol = "dj_scene_mask";
            maskVal = ComputeMaskFromJson(dbVal as string, isScene: true);
        }
        else if (column == "mood_json")
        {
            maskCol = "mood_cluster_mask";
            maskVal = ComputeMaskFromJson(dbVal as string, isScene: false);
        }

        string sql;
        if (FieldToTimestampColumnMap.TryGetValue(column, out string? tsCol))
        {
            sql = maskCol is not null
                ? $"UPDATE tracks SET {column} = $val, {tsCol} = $ts, {maskCol} = $mask WHERE track_uid = $uid;"
                : $"UPDATE tracks SET {column} = $val, {tsCol} = $ts WHERE track_uid = $uid;";
        }
        else
        {
            sql = maskCol is not null
                ? $"UPDATE tracks SET {column} = $val, {maskCol} = $mask WHERE track_uid = $uid;"
                : $"UPDATE tracks SET {column} = $val WHERE track_uid = $uid;";
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$val", dbVal);
        cmd.Parameters.AddWithValue("$uid", trackUid);
        if (tsCol is not null)
        {
            cmd.Parameters.AddWithValue("$ts", lwwTsMs);
        }
        if (maskCol is not null)
        {
            cmd.Parameters.AddWithValue("$mask", maskVal);
        }
        cmd.ExecuteNonQuery();
    }

    private static int ComputeMaskFromJson(string? json, bool isScene)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return 0;
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(json);
            return isScene
                ? FiveDimBitmasks.ComputeSceneMask(items)
                : FiveDimBitmasks.ComputeMoodClusterMask(items);
        }
        catch
        {
            return 0;
        }
    }

    private static object CoerceColumnValue(string column, string rawValue)
    {
        if (column == "genre")
        {
            string normalized = GenreCanonicalizer.NormalizeGenre(rawValue);
            return string.IsNullOrWhiteSpace(normalized) ? DBNull.Value : normalized;
        }
        if (column == "year")
        {
            return int.TryParse(rawValue.Trim(), out int y) ? y : DBNull.Value;
        }
        if (column is "disc_number" or "track_number")
        {
            return int.TryParse(rawValue.Trim(), out int n) && n > 0 ? n : 0;
        }
        if (column == "movement_number")
        {
            return int.TryParse(rawValue.Trim(), out int n) && n > 0 ? n : DBNull.Value;
        }
        if (column == "rating")
        {
            return int.TryParse(rawValue.Trim(), out int r) ? Math.Clamp(r, 0, 5) : 0;
        }
        if (column == "tempo_bpm")
        {
            return double.TryParse(rawValue.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bpm) && double.IsFinite(bpm) && bpm > 0
                ? bpm
                : DBNull.Value;
        }
        if (column == "tempo_bucket")
        {
            return rawValue.Trim().ToLowerInvariant() switch
            {
                "very slow" or "veryslow" => "Very Slow",
                "slow" => "Slow",
                "moderate" or "medium" => "Moderate",
                "fast" or "upbeat" => "Fast",
                "very fast" or "veryfast" => "Very Fast",
                _ => DBNull.Value,
            };
        }
        if (column == "dj_vocals")
        {
            return rawValue.Trim().ToLowerInvariant() switch
            {
                "vocal" => "vocal",
                "instrumental" => "instrumental",
                _ => "unknown",
            };
        }
        if (column == "dj_energy")
        {
            return rawValue.Trim().ToLowerInvariant() switch
            {
                "low" => "low",
                "medium" or "moderate" => "medium",
                "high" => "high",
                _ => DBNull.Value,
            };
        }
        if (column == "album_artist")
        {
            string normalized = ArtistEntitySplitter.NormalizeAlbumArtist(rawValue);
            return string.IsNullOrWhiteSpace(normalized) ? DBNull.Value : normalized;
        }
        if (column == "artists_json" || column == "composers_json" || column == "conductors_json")
        {
            bool composerMode = column == "composers_json";
            string trimmed = rawValue.Trim();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    var items = JsonSerializer.Deserialize<List<string>>(trimmed) ?? [];
                    return JsonSerializer.Serialize(ArtistEntitySplitter.NormalizeEntityArray(items, composerMode));
                }
                catch
                {
                    return "[]";
                }
            }
            var normalized = composerMode
                ? ArtistEntitySplitter.SplitComposers(trimmed)
                : ArtistEntitySplitter.SplitPerformers(trimmed);
            return JsonSerializer.Serialize(normalized);
        }
        if (column.EndsWith("_json", StringComparison.Ordinal))
        {
            string trimmed = rawValue.Trim();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        return trimmed;
                    }
                }
                catch
                {
                    return "[]";
                }
                return "[]";
            }
            var parts = trimmed.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return JsonSerializer.Serialize(parts);
        }
        return string.IsNullOrWhiteSpace(rawValue)
            ? (column == "title" ? "" : DBNull.Value)
            : rawValue.Trim();
    }

    private static void EnsureOptionalTrackColumns(SqliteConnection conn) =>
        ManifestSchemaProvider.EnsureSchemaV3(conn);

    private SqliteConnection OpenConnection() => TonewiseSqlite.OpenReadWrite(DbPath);
    private SqliteConnection OpenStateConnection() => TonewiseSqlite.OpenReadWrite(StateDbPath);
    private SqliteConnection OpenStateReadOnlyConnection() => TonewiseSqlite.OpenReadOnly(StateDbPath);
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Tonewise.SyncHost.Curation;

public enum DuplicateMatchKind
{
    ExactAudioFingerprint,
    MetadataDurationMatch,
}

public sealed record DuplicateTrackEntry(
    string TrackUid,
    string RelPath,
    string FullPath,
    string Title,
    string Album,
    string ArtistsDisplay,
    string ComposersDisplay,
    string ConductorsDisplay,
    string WorkName,
    string MovementName,
    string Codec,
    int SampleRateHz,
    int? BitDepth,
    int? BitrateKbps,
    long DurationMs,
    long FileSize,
    int EffectivePlayCount,
    int Rating,
    bool IsUnindexedDiskCopy,
    string AudioFrameBlake3Hex,
    int QualityScore,
    bool IsRecommendedKeep,
    bool DefaultSelectedForRemoval,
    string KeepReason);

public sealed record DuplicateGroup(
    string GroupId,
    DuplicateMatchKind MatchKind,
    string MatchBadge,
    string DisplayTitle,
    string DetailSummary,
    IReadOnlyList<DuplicateTrackEntry> Entries,
    long ReclaimableBytes);

public sealed record DuplicateAuditReport(
    int TotalIndexedTracks,
    int DiskSkippedDuplicatesChecked,
    int GroupCount,
    int ExactFingerprintGroupCount,
    int MetadataMatchGroupCount,
    int RedundantTrackCount,
    long ReclaimableBytes,
    IReadOnlyList<DuplicateGroup> Groups);

public sealed record UnindexedDuplicateCleanupResult(
    IReadOnlyList<string> RemovedRelPaths,
    IReadOnlyList<LibraryDeletionFailure> Failures);

/// <summary>
/// Analyzes the local library for exact audio-frame duplicates (including unindexed disk copies
/// recorded in <c>scan_known_skips.json</c>) and metadata+duration duplicates while keeping
/// distinct classical recordings (conductor/ensemble) and alternate editions isolated.
/// </summary>
public static partial class LibraryDuplicateAuditService
{
    private const long DurationToleranceMs = 2500;

    private sealed record IndexedTrackCandidate(
        string TrackUid,
        string AudioFrameBlake3Hex,
        string RelPath,
        string FullPath,
        long FileSize,
        string Codec,
        int SampleRateHz,
        int? BitDepth,
        int? BitrateKbps,
        long DurationMs,
        string Title,
        string Album,
        string AlbumArtist,
        IReadOnlyList<string> Artists,
        IReadOnlyList<string> Composers,
        IReadOnlyList<string> Conductors,
        string WorkName,
        string MovementName,
        string Genre,
        int? Year,
        string Publisher,
        double? ReplayGainTrackDb,
        IReadOnlyList<string> DjScene,
        int Rating,
        int EffectivePlayCount);

    private sealed record SkippedDuplicateEntry(
        string RelPath,
        long FileSize,
        long MtimeMs,
        string CanonicalTrackUid);

    private static readonly string[] EditionTokens =
    [
        "live",
        "acoustic",
        "remix",
        "demo",
        "instrumental",
        "karaoke",
        "unplugged",
        "radio edit",
        "edit",
        "mono",
        "remaster",
        "remastered",
        "现场",
        "伴奏",
        "混音",
        "纯音乐",
    ];

    public static DuplicateAuditReport AnalyzeLibraryDuplicates(string musicRoot, string manifestDbPath)
    {
        if (string.IsNullOrWhiteSpace(musicRoot)
            || string.IsNullOrWhiteSpace(manifestDbPath)
            || !File.Exists(manifestDbPath))
        {
            return new DuplicateAuditReport(0, 0, 0, 0, 0, 0, 0, []);
        }

        string normRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot)).TrimEnd('\\', '/');
        var indexedTracks = LoadIndexedTracks(normRoot, manifestDbPath);
        if (indexedTracks.Count == 0)
        {
            return new DuplicateAuditReport(0, 0, 0, 0, 0, 0, 0, []);
        }

        var byUid = indexedTracks.ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
        var skippedDuplicates = LoadValidSkippedDuplicates(normRoot, manifestDbPath, byUid);

        var groups = new List<DuplicateGroup>();
        var exactPairKeys = new HashSet<string>(StringComparer.Ordinal);

        // Tier 1: Exact audio-frame Blake3 duplicates (indexed collisions + unindexed disk duplicates)
        var exactBuckets = new Dictionary<string, List<(IndexedTrackCandidate Track, bool IsDiskCopy, string? DiskRelPath, long DiskBytes)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in indexedTracks)
        {
            if (string.IsNullOrWhiteSpace(t.AudioFrameBlake3Hex))
                continue;

            if (!exactBuckets.TryGetValue(t.AudioFrameBlake3Hex, out var list))
            {
                list = [];
                exactBuckets[t.AudioFrameBlake3Hex] = list;
            }
            list.Add((t, false, null, t.FileSize));
        }

        foreach (var skipped in skippedDuplicates)
        {
            if (!byUid.TryGetValue(skipped.CanonicalTrackUid, out var canon))
                continue;
            string fpKey = string.IsNullOrWhiteSpace(canon.AudioFrameBlake3Hex)
                ? $"uid:{canon.TrackUid}"
                : canon.AudioFrameBlake3Hex;

            if (!exactBuckets.TryGetValue(fpKey, out var list))
            {
                list = [(canon, false, null, canon.FileSize)];
                exactBuckets[fpKey] = list;
            }

            if (!list.Any(item =>
                    string.Equals(item.IsDiskCopy ? item.DiskRelPath : item.Track.RelPath, skipped.RelPath, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add((canon, true, skipped.RelPath, skipped.FileSize));
            }
        }

        int groupOrdinal = 1;
        foreach (var (fpKey, members) in exactBuckets)
        {
            if (members.Count < 2)
                continue;

            var scored = members.Select(m => BuildScoredEntry(normRoot, m.Track, m.IsDiskCopy, m.DiskRelPath, m.DiskBytes)).ToList();
            var finalized = FinalizeGroupEntries(scored);
            var keeper = finalized[0];
            long reclaimable = finalized.Where(e => !e.IsRecommendedKeep).Sum(e => Math.Max(0L, e.FileSize));

            for (int i = 0; i < finalized.Count; i++)
            {
                for (int j = i + 1; j < finalized.Count; j++)
                {
                    exactPairKeys.Add(MakeOrderedPairKey(finalized[i].RelPath, finalized[j].RelPath));
                }
            }

            string title = string.IsNullOrWhiteSpace(keeper.Title) ? Path.GetFileNameWithoutExtension(keeper.RelPath) : keeper.Title;
            string artistPart = string.IsNullOrWhiteSpace(keeper.ArtistsDisplay) ? "" : $"{keeper.ArtistsDisplay} — ";
            string detail = $"{finalized.Count} 个音频帧完全一致的副本 · 推荐保留：{keeper.KeepReason}";

            groups.Add(new DuplicateGroup(
                GroupId: $"exact-{groupOrdinal++}-{fpKey[..Math.Min(12, fpKey.Length)]}",
                MatchKind: DuplicateMatchKind.ExactAudioFingerprint,
                MatchBadge: "音频指纹完全一致",
                DisplayTitle: $"{artistPart}{title}",
                DetailSummary: detail,
                Entries: finalized,
                ReclaimableBytes: reclaimable));
        }

        // Tier 2: Metadata + duration similarity (strictly isolated by classical conductor/ensemble & edition)
        var metadataBuckets = new Dictionary<string, List<IndexedTrackCandidate>>(StringComparer.Ordinal);
        foreach (var t in indexedTracks)
        {
            if (!LongPathHelper.FileExists(t.FullPath))
                continue;

            string? key = BuildMetadataMatchKey(t);
            if (string.IsNullOrWhiteSpace(key))
                continue;

            if (!metadataBuckets.TryGetValue(key, out var list))
            {
                list = [];
                metadataBuckets[key] = list;
            }
            list.Add(t);
        }

        foreach (var (_, bucket) in metadataBuckets)
        {
            if (bucket.Count < 2)
                continue;

            var ordered = bucket.OrderBy(t => t.DurationMs).ThenBy(t => t.RelPath, StringComparer.OrdinalIgnoreCase).ToList();
            int idx = 0;
            while (idx < ordered.Count)
            {
                long anchorDur = ordered[idx].DurationMs;
                var cluster = new List<IndexedTrackCandidate> { ordered[idx] };
                int cursor = idx + 1;
                while (cursor < ordered.Count && ordered[cursor].DurationMs - anchorDur <= DurationToleranceMs)
                {
                    cluster.Add(ordered[cursor]);
                    cursor++;
                }
                idx = cursor;

                if (cluster.Count < 2)
                    continue;

                // Skip cluster if every pair was already reported in Tier 1 exact fingerprint
                bool allAlreadyExact = true;
                for (int i = 0; i < cluster.Count && allAlreadyExact; i++)
                {
                    for (int j = i + 1; j < cluster.Count; j++)
                    {
                        if (!exactPairKeys.Contains(MakeOrderedPairKey(cluster[i].RelPath, cluster[j].RelPath)))
                        {
                            allAlreadyExact = false;
                            break;
                        }
                    }
                }
                if (allAlreadyExact)
                    continue;

                var scored = cluster.Select(t => BuildScoredEntry(normRoot, t, isDiskCopy: false, diskRelPath: null, diskBytes: t.FileSize)).ToList();
                var finalized = FinalizeGroupEntries(scored);
                var keeper = finalized[0];
                long reclaimable = finalized.Where(e => !e.IsRecommendedKeep).Sum(e => Math.Max(0L, e.FileSize));

                string title = string.IsNullOrWhiteSpace(keeper.Title) ? Path.GetFileNameWithoutExtension(keeper.RelPath) : keeper.Title;
                string artistPart = string.IsNullOrWhiteSpace(keeper.ArtistsDisplay) ? "" : $"{keeper.ArtistsDisplay} — ";
                string codecs = string.Join(" / ", finalized.Select(e => FormatCodecLabel(e.Codec, e.RelPath)).Distinct(StringComparer.OrdinalIgnoreCase));
                string detail = $"{finalized.Count} 个同名同演录近时长副本（{codecs}）· 推荐保留：{keeper.KeepReason}";

                groups.Add(new DuplicateGroup(
                    GroupId: $"meta-{groupOrdinal++}",
                    MatchKind: DuplicateMatchKind.MetadataDurationMatch,
                    MatchBadge: "元数据高度疑似",
                    DisplayTitle: $"{artistPart}{title}",
                    DetailSummary: detail,
                    Entries: finalized,
                    ReclaimableBytes: reclaimable));
            }
        }

        var sortedGroups = groups
            .OrderBy(g => g.MatchKind == DuplicateMatchKind.ExactAudioFingerprint ? 0 : 1)
            .ThenByDescending(g => g.ReclaimableBytes)
            .ThenBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int exactCount = sortedGroups.Count(g => g.MatchKind == DuplicateMatchKind.ExactAudioFingerprint);
        int metaCount = sortedGroups.Count - exactCount;
        int redundantCount = sortedGroups.Sum(g => Math.Max(0, g.Entries.Count - 1));
        long totalReclaimable = sortedGroups.Sum(g => g.ReclaimableBytes);

        return new DuplicateAuditReport(
            TotalIndexedTracks: indexedTracks.Count,
            DiskSkippedDuplicatesChecked: skippedDuplicates.Count,
            GroupCount: sortedGroups.Count,
            ExactFingerprintGroupCount: exactCount,
            MetadataMatchGroupCount: metaCount,
            RedundantTrackCount: redundantCount,
            ReclaimableBytes: totalReclaimable,
            Groups: sortedGroups);
    }

    public static UnindexedDuplicateCleanupResult DeleteUnindexedDuplicateFiles(
        string musicRoot,
        string? manifestDbPath,
        IReadOnlyList<string> relPaths,
        bool permanentDelete,
        IFileTrashProvider? trashProvider = null)
    {
        if (string.IsNullOrWhiteSpace(musicRoot) || relPaths is null || relPaths.Count == 0)
        {
            return new UnindexedDuplicateCleanupResult([], []);
        }

        string normRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot)).TrimEnd('\\', '/');
        string rootPrefix = normRoot + Path.DirectorySeparatorChar;
        var provider = trashProvider ?? new WindowsShellFileTrashProvider();

        var removed = new List<string>();
        var failures = new List<LibraryDeletionFailure>();

        foreach (string rawRel in relPaths.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string normRel = rawRel.Replace('\\', '/').TrimStart('/');
            if (normRel.StartsWith("../", StringComparison.Ordinal)
                || string.Equals(normRel, "..", StringComparison.Ordinal)
                || normRel.StartsWith(".tonewise/", StringComparison.OrdinalIgnoreCase)
                || normRel.Equals(".tonewise", StringComparison.OrdinalIgnoreCase)
                || normRel.StartsWith("Playlists/", StringComparison.OrdinalIgnoreCase)
                || normRel.Equals("Playlists", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(new LibraryDeletionFailure("", normRel, "路径超出曲库允许边界，已跳过。"));
                continue;
            }

            string fullPath = Path.GetFullPath(Path.Combine(normRoot, normRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(new LibraryDeletionFailure("", normRel, "路径超出曲库根目录，已拒绝删除。"));
                continue;
            }

            if (!LongPathHelper.FileExists(fullPath))
            {
                removed.Add(normRel);
                continue;
            }

            var (ok, err) = permanentDelete
                ? provider.DeleteFilePermanently(fullPath)
                : provider.RecycleFile(fullPath);

            if (ok)
            {
                removed.Add(normRel);
            }
            else
            {
                failures.Add(new LibraryDeletionFailure("", normRel, err ?? "删除未入库重复文件失败。"));
            }
        }

        if (removed.Count > 0 && !string.IsNullOrWhiteSpace(manifestDbPath))
        {
            PruneSkippedDuplicatesFromCache(manifestDbPath, removed);
        }

        return new UnindexedDuplicateCleanupResult(removed, failures);
    }

    private static List<IndexedTrackCandidate> LoadIndexedTracks(string normRoot, string manifestDbPath)
    {
        var result = new List<IndexedTrackCandidate>();
        using var conn = TonewiseSqlite.OpenReadOnly(manifestDbPath);
        var cols = GetTableColumns(conn, "tracks");
        if (!cols.Contains("track_uid") || !cols.Contains("rel_path"))
            return result;

        string Col(string name, string fallbackSql) => cols.Contains(name) ? name : $"{fallbackSql} AS {name}";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                track_uid,
                {(cols.Contains("audio_frame_blake3") ? "lower(hex(audio_frame_blake3))" : "''")} AS af_hex,
                rel_path,
                {Col("file_size", "0")},
                {Col("codec", "''")},
                {Col("sample_rate_hz", "0")},
                {Col("bit_depth", "NULL")},
                {Col("bitrate_kbps", "NULL")},
                {Col("duration_ms", "0")},
                {Col("title", "''")},
                {Col("album", "''")},
                {Col("album_artist", "''")},
                {Col("artists_json", "'[]'")},
                {Col("composers_json", "'[]'")},
                {Col("conductors_json", "'[]'")},
                {Col("work_name", "''")},
                {Col("movement_name", "''")},
                {Col("genre", "''")},
                {Col("year", "NULL")},
                {Col("publisher", "''")},
                {Col("replaygain_track_db", "NULL")},
                {Col("dj_scene_json", "'[]'")},
                {Col("rating", "0")},
                {Col("play_count_total", "0")},
                {Col("legacy_play_count", "0")},
                {Col("lastfm_pulled_count", "0")},
                {Col("local_unsynced_expired_count", "0")}
            FROM tracks;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string uid = reader.GetString(0);
            string afHex = reader.IsDBNull(1) ? "" : reader.GetString(1);
            string relPath = reader.IsDBNull(2) ? "" : reader.GetString(2).Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(relPath))
                continue;

            string fullPath = Path.GetFullPath(Path.Combine(normRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
            int playTotal = reader.IsDBNull(23) ? 0 : reader.GetInt32(23);
            int legacyPlay = reader.IsDBNull(24) ? 0 : reader.GetInt32(24);
            int lastfmPlay = reader.IsDBNull(25) ? 0 : reader.GetInt32(25);
            int localExpPlay = reader.IsDBNull(26) ? 0 : reader.GetInt32(26);
            int effectivePlays = Math.Max(playTotal, Math.Max(legacyPlay, lastfmPlay) + localExpPlay);

            result.Add(new IndexedTrackCandidate(
                TrackUid: uid,
                AudioFrameBlake3Hex: afHex,
                RelPath: relPath,
                FullPath: fullPath,
                FileSize: reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
                Codec: reader.IsDBNull(4) ? "" : reader.GetString(4),
                SampleRateHz: reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                BitDepth: reader.IsDBNull(6) ? null : reader.GetInt32(6),
                BitrateKbps: reader.IsDBNull(7) ? null : reader.GetInt32(7),
                DurationMs: reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                Title: reader.IsDBNull(9) ? "" : reader.GetString(9),
                Album: reader.IsDBNull(10) ? "" : reader.GetString(10),
                AlbumArtist: reader.IsDBNull(11) ? "" : reader.GetString(11),
                Artists: ParseStringArray(reader.IsDBNull(12) ? "[]" : reader.GetString(12)),
                Composers: ParseStringArray(reader.IsDBNull(13) ? "[]" : reader.GetString(13)),
                Conductors: ParseStringArray(reader.IsDBNull(14) ? "[]" : reader.GetString(14)),
                WorkName: reader.IsDBNull(15) ? "" : reader.GetString(15),
                MovementName: reader.IsDBNull(16) ? "" : reader.GetString(16),
                Genre: reader.IsDBNull(17) ? "" : reader.GetString(17),
                Year: reader.IsDBNull(18) ? null : reader.GetInt32(18),
                Publisher: reader.IsDBNull(19) ? "" : reader.GetString(19),
                ReplayGainTrackDb: reader.IsDBNull(20) ? null : reader.GetDouble(20),
                DjScene: ParseStringArray(reader.IsDBNull(21) ? "[]" : reader.GetString(21)),
                Rating: reader.IsDBNull(22) ? 0 : reader.GetInt32(22),
                EffectivePlayCount: effectivePlays));
        }

        return result;
    }

    private static List<SkippedDuplicateEntry> LoadValidSkippedDuplicates(
        string normRoot,
        string manifestDbPath,
        IReadOnlyDictionary<string, IndexedTrackCandidate> byUid)
    {
        var results = new List<SkippedDuplicateEntry>();
        string skipsPath = Path.Combine(Path.GetDirectoryName(manifestDbPath) ?? ".", "scan_known_skips.json");
        if (!File.Exists(skipsPath))
            return results;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(skipsPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return results;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                string? reason = prop.Value.TryGetProperty("Reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                    ? rEl.GetString()
                    : null;
                if (!string.Equals(reason, "duplicate_audio", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? canonUid = prop.Value.TryGetProperty("CanonicalTrackUid", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? cEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(canonUid) || !byUid.ContainsKey(canonUid))
                    continue;

                string normRel = prop.Name.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrWhiteSpace(normRel))
                    continue;

                string fullPath = Path.GetFullPath(Path.Combine(normRoot, normRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!LongPathHelper.FileExists(fullPath))
                    continue;

                long fileSize = prop.Value.TryGetProperty("FileSize", out var fEl) && fEl.TryGetInt64(out long fs) ? fs : 0;
                if (fileSize <= 0)
                {
                    try { fileSize = new FileInfo(LongPathHelper.ToExtendedIfLong(fullPath)).Length; } catch { }
                }
                long mtimeMs = prop.Value.TryGetProperty("MtimeMs", out var mEl) && mEl.TryGetInt64(out long mt) ? mt : 0;
                results.Add(new SkippedDuplicateEntry(normRel, fileSize, mtimeMs, canonUid));
            }
        }
        catch
        {
            // Non-fatal: scan_known_skips.json is an optimization cache
        }

        return results;
    }

    private static void PruneSkippedDuplicatesFromCache(string manifestDbPath, IReadOnlyCollection<string> removedRelPaths)
    {
        string skipsPath = Path.Combine(Path.GetDirectoryName(manifestDbPath) ?? ".", "scan_known_skips.json");
        if (!File.Exists(skipsPath) || removedRelPaths.Count == 0)
            return;

        try
        {
            var removedSet = removedRelPaths.Select(r => r.Replace('\\', '/').TrimStart('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(File.ReadAllText(skipsPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            var kept = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string normRel = prop.Name.Replace('\\', '/').TrimStart('/');
                if (removedSet.Contains(normRel))
                {
                    changed = true;
                    continue;
                }
                kept[prop.Name] = prop.Value.Clone();
            }

            if (!changed)
                return;

            if (kept.Count == 0)
            {
                File.Delete(skipsPath);
            }
            else
            {
                File.WriteAllText(skipsPath, JsonSerializer.Serialize(kept, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch
        {
            // Non-fatal cache prune failure
        }
    }

    private static DuplicateTrackEntry BuildScoredEntry(
        string normRoot,
        IndexedTrackCandidate track,
        bool isDiskCopy,
        string? diskRelPath,
        long diskBytes)
    {
        string relPath = isDiskCopy && !string.IsNullOrWhiteSpace(diskRelPath) ? diskRelPath : track.RelPath;
        string fullPath = isDiskCopy
            ? Path.GetFullPath(Path.Combine(normRoot, relPath.Replace('/', Path.DirectorySeparatorChar)))
            : track.FullPath;
        long fileSize = isDiskCopy ? diskBytes : track.FileSize;
        if (fileSize <= 0 && LongPathHelper.FileExists(fullPath))
        {
            try { fileSize = new FileInfo(LongPathHelper.ToExtendedIfLong(fullPath)).Length; } catch { }
        }

        string ext = Path.GetExtension(relPath).ToLowerInvariant();
        string codec = isDiskCopy && !string.IsNullOrWhiteSpace(ext) ? ext.TrimStart('.') : track.Codec;
        int score = ScoreCandidate(track, relPath, codec, fileSize, isDiskCopy);

        return new DuplicateTrackEntry(
            TrackUid: isDiskCopy ? $"unindexed:{relPath}" : track.TrackUid,
            RelPath: relPath,
            FullPath: fullPath,
            Title: track.Title,
            Album: track.Album,
            ArtistsDisplay: string.Join(" / ", track.Artists),
            ComposersDisplay: string.Join(" / ", track.Composers),
            ConductorsDisplay: string.Join(" / ", track.Conductors),
            WorkName: track.WorkName,
            MovementName: track.MovementName,
            Codec: codec,
            SampleRateHz: track.SampleRateHz,
            BitDepth: track.BitDepth,
            BitrateKbps: track.BitrateKbps,
            DurationMs: track.DurationMs,
            FileSize: fileSize,
            EffectivePlayCount: isDiskCopy ? 0 : track.EffectivePlayCount,
            Rating: isDiskCopy ? 0 : track.Rating,
            IsUnindexedDiskCopy: isDiskCopy,
            AudioFrameBlake3Hex: track.AudioFrameBlake3Hex,
            QualityScore: score,
            IsRecommendedKeep: false,
            DefaultSelectedForRemoval: true,
            KeepReason: "");
    }

    private static IReadOnlyList<DuplicateTrackEntry> FinalizeGroupEntries(List<DuplicateTrackEntry> entries)
    {
        var ordered = entries
            .OrderByDescending(e => e.QualityScore)
            .ThenBy(e => e.IsUnindexedDiskCopy ? 1 : 0)
            .ThenBy(e => e.RelPath.Length)
            .ThenBy(e => e.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var best = ordered[0];
        string keepReason = BuildKeepReason(best);
        ordered[0] = best with
        {
            IsRecommendedKeep = true,
            DefaultSelectedForRemoval = false,
            KeepReason = keepReason,
        };
        return ordered;
    }

    private static int ScoreCandidate(
        IndexedTrackCandidate track,
        string relPath,
        string codec,
        long fileSize,
        bool isDiskCopy)
    {
        int score = isDiskCopy ? 0 : 10000;
        string ext = Path.GetExtension(relPath).ToLowerInvariant();
        string normCodec = !string.IsNullOrWhiteSpace(ext) ? ext.TrimStart('.') : codec.Trim().ToLowerInvariant();

        score += normCodec switch
        {
            "flac" => 420,
            "alac" or "wv" or "ape" or "tak" => 405,
            "wav" or "aiff" or "aif" or "dsf" or "dff" => 390,
            "opus" or "m4a" or "aac" or "mp4" => 160,
            "ogg" => 140,
            "mp3" => 110,
            "wma" => 95,
            _ => 100,
        };

        if (track.BitDepth >= 24) score += 40;
        else if (track.BitDepth >= 16) score += 20;

        if (track.SampleRateHz > 0)
        {
            score += Math.Min(track.SampleRateHz / 1000, 192);
        }
        if (track.BitrateKbps is > 0)
        {
            score += Math.Min(track.BitrateKbps.Value / 20, 60);
        }
        if (fileSize > 0)
        {
            score += (int)Math.Min(fileSize / (1024 * 1024), 40);
        }

        if (!isDiskCopy)
        {
            if (track.Rating >= 5) score += 80;
            score += Math.Min(track.EffectivePlayCount * 4, 60);
            if (!string.IsNullOrWhiteSpace(track.Album)) score += 8;
            if (!string.IsNullOrWhiteSpace(track.Genre)) score += 8;
            if (track.Year is > 0) score += 6;
            if (!string.IsNullOrWhiteSpace(track.WorkName) || track.Composers.Count > 0) score += 8;
            if (track.ReplayGainTrackDb.HasValue) score += 6;
            if (track.DjScene.Count > 0) score += 8;
        }

        string fileName = Path.GetFileNameWithoutExtension(relPath);
        if (DuplicateFilenameMarkerRegex().IsMatch(fileName))
        {
            score -= 25;
        }
        score -= Math.Min(relPath.Length / 16, 15);
        return score;
    }

    private static string BuildKeepReason(DuplicateTrackEntry keeper)
    {
        var parts = new List<string>(3);
        string fmt = FormatCodecLabel(keeper.Codec, keeper.RelPath);
        bool isLossless = IsLosslessExtensionOrCodec(keeper.Codec, keeper.RelPath);
        parts.Add(isLossless ? $"无损 {fmt}" : fmt);

        if (keeper.SampleRateHz > 0)
        {
            string sr = $"{keeper.SampleRateHz / 1000.0:0.#}kHz";
            parts.Add(keeper.BitDepth is > 0 ? $"{sr}/{keeper.BitDepth}bit" : sr);
        }
        if (!keeper.IsUnindexedDiskCopy)
        {
            parts.Add(keeper.EffectivePlayCount > 0 || keeper.Rating >= 5 ? "已入库·含播放/喜爱记录" : "已入库索引");
        }
        return string.Join(" · ", parts);
    }

    private static bool IsLosslessExtensionOrCodec(string codec, string relPath)
    {
        string ext = Path.GetExtension(relPath).TrimStart('.').ToLowerInvariant();
        string c = string.IsNullOrWhiteSpace(ext) ? codec.Trim().ToLowerInvariant() : ext;
        return c is "flac" or "alac" or "wav" or "aiff" or "aif" or "wv" or "ape" or "tak" or "dsf" or "dff";
    }

    private static string FormatCodecLabel(string codec, string relPath)
    {
        string ext = Path.GetExtension(relPath).TrimStart('.');
        string raw = !string.IsNullOrWhiteSpace(ext) ? ext : codec;
        return string.IsNullOrWhiteSpace(raw) ? "AUDIO" : raw.ToUpperInvariant();
    }

    private static string? BuildMetadataMatchKey(IndexedTrackCandidate t)
    {
        if (t.DurationMs <= 0)
            return null;

        string rawTitle = t.Title.Trim();
        if (string.IsNullOrWhiteSpace(rawTitle))
            return null;

        string edition = ExtractEditionToken(rawTitle);
        string normTitle = NormalizeCompareText(rawTitle);
        if (string.IsNullOrWhiteSpace(normTitle))
            return null;

        bool isClassical = IsClassicalCandidate(t);
        if (isClassical)
        {
            string normComposer = NormalizeCompareText(t.Composers.Count > 0 ? t.Composers[0] : t.AlbumArtist);
            string normWork = NormalizeCompareText(t.WorkName);
            string normMovement = NormalizeCompareText(t.MovementName);
            string normConductor = NormalizeCompareText(string.Join(" ", t.Conductors));
            string normEnsemble = NormalizeCompareText(string.Join(" ", t.Artists));

            // Classical guard: must have at least one performance identity (conductor or artist/ensemble)
            // so two different performances of the same work are never falsely treated as duplicates.
            if (string.IsNullOrWhiteSpace(normConductor) && string.IsNullOrWhiteSpace(normEnsemble))
                return null;

            string workOrTitle = !string.IsNullOrWhiteSpace(normWork) ? $"{normWork}|{normMovement}|{normTitle}" : normTitle;
            return $"classical|{normComposer}|{workOrTitle}|{normConductor}|{normEnsemble}|{edition}";
        }

        string primaryArtist = t.Artists.Count > 0
            ? t.Artists[0]
            : t.AlbumArtist;
        string normArtist = NormalizeCompareText(primaryArtist);
        if (string.IsNullOrWhiteSpace(normArtist))
            return null;

        return $"std|{normArtist}|{normTitle}|{edition}";
    }

    private static bool IsClassicalCandidate(IndexedTrackCandidate t)
    {
        if (!string.IsNullOrWhiteSpace(t.WorkName) || !string.IsNullOrWhiteSpace(t.MovementName) || t.Conductors.Count > 0)
            return true;

        string g = t.Genre ?? "";
        return g.Contains("Classical", StringComparison.OrdinalIgnoreCase)
            || g.Contains("古典", StringComparison.OrdinalIgnoreCase)
            || g.Contains("交响", StringComparison.OrdinalIgnoreCase)
            || g.Contains("协奏", StringComparison.OrdinalIgnoreCase)
            || g.Contains("奏鸣", StringComparison.OrdinalIgnoreCase)
            || g.Contains("室内乐", StringComparison.OrdinalIgnoreCase)
            || g.Contains("歌剧", StringComparison.OrdinalIgnoreCase)
            || g.Contains("Baroque", StringComparison.OrdinalIgnoreCase)
            || g.Contains("Chamber", StringComparison.OrdinalIgnoreCase)
            || g.Contains("Opera", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractEditionToken(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        string lower = rawTitle.ToLowerInvariant();
        var found = new List<string>();
        foreach (string token in EditionTokens)
        {
            if (token.Any(c => c > 127))
            {
                if (lower.Contains(token, StringComparison.Ordinal))
                {
                    found.Add(token);
                }
            }
            else if (Regex.IsMatch(lower, $@"\b{Regex.Escape(token)}\b", RegexOptions.CultureInvariant))
            {
                found.Add(token);
            }
        }
        return found.Count == 0 ? "" : string.Join("+", found.Distinct(StringComparer.Ordinal));
    }

    private static string NormalizeCompareText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string decomposed = raw.Trim().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        bool prevSpace = false;

        foreach (char ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
            else if (!prevSpace && sb.Length > 0)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static string MakeOrderedPairKey(string a, string b) =>
        string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0
            ? $"{a.ToLowerInvariant()}|{b.ToLowerInvariant()}"
            : $"{b.ToLowerInvariant()}|{a.ToLowerInvariant()}";

    private static HashSet<string> GetTableColumns(SqliteConnection conn, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(1))
            {
                cols.Add(r.GetString(1));
            }
        }
        return cols;
    }

    private static IReadOnlyList<string> ParseStringArray(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    [GeneratedRegex(@"(?:\(\d+\)|\[\d+\]|copy|副本| - Copy)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateFilenameMarkerRegex();
}

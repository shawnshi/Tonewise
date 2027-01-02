using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;

namespace Tonewise.SyncHost.Curation;

public static class LongPathHelper
{
    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        string full = path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + path.TrimStart('\\');
        }
        if (Path.IsPathRooted(path))
        {
            return @"\\?\" + full.Replace('/', '\\');
        }
        return path;
    }

    public static string ToExtendedIfLong(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length >= 240 ? ToExtendedPath(path) : path;

    public static string StripExtendedPrefix(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path[@"\\?\UNC\".Length..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[@"\\?\".Length..];
        return path;
    }

    public static bool IsInternalTempFileName(ReadOnlySpan<char> fileName) =>
        fileName.Contains(".twtmp.", StringComparison.OrdinalIgnoreCase)
        || fileName.Contains(".twbak.", StringComparison.OrdinalIgnoreCase)
        || fileName.Contains(".tonewise_tmp_", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("tw_tmp_", StringComparison.OrdinalIgnoreCase);

    public static bool IsInternalTempFileName(string? fileName) =>
        !string.IsNullOrEmpty(fileName) && IsInternalTempFileName(fileName.AsSpan());

    public static bool FileExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (File.Exists(path)) return true;
            string ext = ToExtendedPath(path);
            return !string.Equals(ext, path, StringComparison.Ordinal) && File.Exists(ext);
        }
        catch
        {
            return false;
        }
    }

    public static bool DirectoryExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (Directory.Exists(path)) return true;
            string ext = ToExtendedPath(path);
            return !string.Equals(ext, path, StringComparison.Ordinal) && Directory.Exists(ext);
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return;
        Directory.CreateDirectory(ToExtendedIfLong(dirPath));
    }

    public static IEnumerable<string> SafeEnumerateFiles(
        string rootDir,
        string searchPattern = "*.*",
        bool recursive = true,
        bool skipHiddenDirectories = true)
    {
        if (!DirectoryExists(rootDir)) yield break;

        if (!recursive)
        {
            IEnumerable<string> topFiles;
            try
            {
                topFiles = Directory.EnumerateFiles(
                    ToExtendedIfLong(rootDir),
                    searchPattern,
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.System,
                    });
            }
            catch
            {
                yield break;
            }

            foreach (string f in topFiles)
            {
                yield return StripExtendedPrefix(f);
            }
            yield break;
        }

        var stack = new Stack<string>();
        stack.Push(StripExtendedPrefix(rootDir));

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            string extCurrent = ToExtendedPath(current);

            string[] files = [];
            try
            {
                files = Directory.GetFiles(extCurrent, searchPattern);
            }
            catch
            {
                // Skip inaccessible/corrupt/unsearchable directory cleanly without aborting library scan
            }
            foreach (string f in files)
            {
                yield return StripExtendedPrefix(f);
            }

            string[] subdirs = [];
            try
            {
                subdirs = Directory.GetDirectories(extCurrent);
            }
            catch
            {
                // Ignore inaccessible subdirectories
            }
            foreach (string sub in subdirs)
            {
                string cleanSub = StripExtendedPrefix(sub);
                if (skipHiddenDirectories)
                {
                    string name = Path.GetFileName(cleanSub.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (name.StartsWith('.')) continue;
                }
                stack.Push(cleanSub);
            }
        }
    }
}

public sealed record FolderOrganizeSummary(
    int TotalChecked,
    int MovedCount,
    int LongPathFixedCount,
    int StaleRemovedCount,
    int SkippedCount,
    IReadOnlyList<string> SampleMoves
);

public sealed record PlannedTrackMove(
    string Uid,
    string SourceFull,
    string TargetFull,
    string CurrentRelPosix,
    string TargetRelPosix,
    string NewAlbumArtist,
    bool NeedsAlbumArtistUpdate,
    string? OldDir,
    string TargetDir,
    bool WasAlreadyOverlong
);

public sealed record FolderOrganizePlan(
    string MusicRoot,
    string ManifestDbPath,
    DateTime CreatedUtc,
    long ManifestMtimeUtcTicks,
    bool HasAlbumArtistCol,
    int TotalChecked,
    int LongPathFixedCount,
    int SkippedCount,
    IReadOnlyList<string> StaleUids,
    IReadOnlyList<PlannedTrackMove> PlannedMoves,
    FolderOrganizeSummary Summary
);

public sealed record FolderOrganizeExecutionResult(
    FolderOrganizeSummary Summary,
    IReadOnlyList<PlannedTrackMove> AppliedMoves,
    IReadOnlyList<string> RemovedStaleUids,
    IReadOnlyDictionary<string, string> TouchedTargetDirectories
);

/// <summary>
/// Organizes non-compliant library files into `&lt;Album Artist&gt;\&lt;Album&gt;\&lt;Disc-Track#&gt; &lt;Title&gt;`,
/// safely shortens overlong multi-artist paths within Windows limits (&lt;= 235 chars), prunes stale DB entries,
/// and updates `manifest.db` (`rel_path`, `album_artist`) transactionally.
/// </summary>
public static partial class LibraryFolderOrganizerService
{
    private const int MaxTargetFullPathLength = 235;
    private const int MaxSegmentArtistLength = 68;
    private const int MaxSegmentAlbumLength = 72;
    private const int MaxFileNameLength = 96;
    private const int HeaderReadBatchSize = 512;

    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();

    private readonly record struct TrackManifestRow(
        string Uid,
        string RelPath,
        string Title,
        string Album,
        string? AlbumArtist,
        string ArtistsJson,
        int DiscNumber,
        int TrackNumber
    );

    public static FolderOrganizeSummary OrganizeLibraryFolders(
        string musicRoot,
        string manifestDbPath,
        bool dryRun = false)
    {
        if (string.IsNullOrWhiteSpace(musicRoot) || !LongPathHelper.DirectoryExists(musicRoot))
            return new FolderOrganizeSummary(0, 0, 0, 0, 0, []);
        if (string.IsNullOrWhiteSpace(manifestDbPath) || !File.Exists(manifestDbPath))
            return new FolderOrganizeSummary(0, 0, 0, 0, 0, []);

        if (dryRun)
        {
            return BuildOrganizePlan(musicRoot, manifestDbPath).Summary;
        }

        string normalizedRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot)).TrimEnd('\\', '/');
        string journalDir = Path.GetDirectoryName(Path.GetFullPath(manifestDbPath)) ?? Path.Combine(normalizedRoot, ".tonewise");
        string journalPath = Path.Combine(journalDir, "organize_journal.json");
        if (File.Exists(journalPath))
        {
            using var recConn = TonewiseSqlite.OpenReadWrite(manifestDbPath);
            ReconcileStaleOrganizeJournal(recConn, normalizedRoot, journalPath);
        }

        var plan = BuildOrganizePlan(musicRoot, manifestDbPath);
        return ExecuteOrganizePlan(plan).Summary;
    }

    public static FolderOrganizePlan BuildOrganizePlan(string musicRoot, string manifestDbPath)
    {
        DateTime createdUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(musicRoot) || !LongPathHelper.DirectoryExists(musicRoot)
            || string.IsNullOrWhiteSpace(manifestDbPath) || !File.Exists(manifestDbPath))
        {
            var emptySummary = new FolderOrganizeSummary(0, 0, 0, 0, 0, []);
            return new FolderOrganizePlan(
                musicRoot ?? "",
                manifestDbPath ?? "",
                createdUtc,
                0,
                HasAlbumArtistCol: false,
                TotalChecked: 0,
                LongPathFixedCount: 0,
                SkippedCount: 0,
                StaleUids: [],
                PlannedMoves: [],
                Summary: emptySummary);
        }

        string normalizedRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot)).TrimEnd('\\', '/');
        long manifestMtimeTicks = 0;
        try { manifestMtimeTicks = File.GetLastWriteTimeUtc(manifestDbPath).Ticks; } catch { }

        bool hasAlbumArtistCol;
        var rows = new List<TrackManifestRow>();
        using (var conn = TonewiseSqlite.OpenReadOnly(manifestDbPath))
        {
            var colSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var colCmd = conn.CreateCommand())
            {
                colCmd.CommandText = "PRAGMA table_info('tracks');";
                using var colReader = colCmd.ExecuteReader();
                while (colReader.Read())
                {
                    if (!colReader.IsDBNull(1))
                    {
                        colSet.Add(colReader.GetString(1));
                    }
                }
            }
            hasAlbumArtistCol = colSet.Contains("album_artist");
            bool hasDiscNumberCol = colSet.Contains("disc_number");
            bool hasTrackNumberCol = colSet.Contains("track_number");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT track_uid, rel_path, title, album,
                       {(hasAlbumArtistCol ? "album_artist" : "NULL")},
                       artists_json,
                       {(hasDiscNumberCol ? "disc_number" : "0")},
                       {(hasTrackNumberCol ? "track_number" : "0")}
                FROM tracks
                ORDER BY rel_path;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new TrackManifestRow(
                    Uid: reader.GetString(0),
                    RelPath: reader.GetString(1),
                    Title: reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Album: reader.IsDBNull(3) ? "" : reader.GetString(3),
                    AlbumArtist: reader.IsDBNull(4) ? null : reader.GetString(4),
                    ArtistsJson: reader.IsDBNull(5) ? "[]" : reader.GetString(5),
                    DiscNumber: reader.IsDBNull(6) ? 0 : Convert.ToInt32(reader.GetValue(6)),
                    TrackNumber: reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7))
                ));
            }
        }

        int totalChecked = rows.Count;
        if (totalChecked == 0)
        {
            var emptySummary = new FolderOrganizeSummary(0, 0, 0, 0, 0, []);
            return new FolderOrganizePlan(
                normalizedRoot,
                manifestDbPath,
                createdUtc,
                manifestMtimeTicks,
                hasAlbumArtistCol,
                0, 0, 0,
                [], [], emptySummary);
        }

        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        var currentRelPosixArr = new string[totalChecked];
        var sourceFullArr = new string[totalChecked];
        var inRootArr = new bool[totalChecked];
        var uniqueSourceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < totalChecked; i++)
        {
            string relPosix = rows[i].RelPath.Replace('\\', '/').TrimStart('/');
            currentRelPosixArr[i] = relPosix;
            bool fastPath = !relPosix.Contains("..", StringComparison.Ordinal)
                && !relPosix.Contains("/./", StringComparison.Ordinal)
                && !relPosix.Contains(':')
                && !relPosix.EndsWith("/.", StringComparison.Ordinal);
            string sourceFull = fastPath
                ? string.Concat(rootPrefix, relPosix.Replace('/', Path.DirectorySeparatorChar))
                : Path.GetFullPath(Path.Combine(normalizedRoot, relPosix.Replace('/', Path.DirectorySeparatorChar)));
            sourceFullArr[i] = sourceFull;

            if (fastPath || sourceFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                inRootArr[i] = true;
                string? dir = Path.GetDirectoryName(sourceFull);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    uniqueSourceDirs.Add(dir.TrimEnd('\\', '/'));
                }
            }
        }

        // Phase 1: Directory-grouped existence check (1 enumerate per source dir; parallel when >= 16 dirs)
        var dirFilesMap = new ConcurrentDictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        if (uniqueSourceDirs.Count > 0)
        {
            var dirEnumOpts = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
            };

            void InspectSourceDir(string dir)
            {
                try
                {
                    if (!LongPathHelper.DirectoryExists(dir))
                    {
                        dirFilesMap[dir] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        return;
                    }

                    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string file in Directory.EnumerateFiles(LongPathHelper.ToExtendedIfLong(dir), "*", dirEnumOpts))
                    {
                        string name = Path.GetFileName(file);
                        if (!string.IsNullOrEmpty(name))
                        {
                            set.Add(name);
                        }
                    }
                    dirFilesMap[dir] = set;
                }
                catch
                {
                    // Null sentinel falls back to per-file existence check for this folder only
                    dirFilesMap[dir] = null;
                }
            }

            if (uniqueSourceDirs.Count >= 16)
            {
                Parallel.ForEach(
                    uniqueSourceDirs,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
                    InspectSourceDir);
            }
            else
            {
                foreach (string dir in uniqueSourceDirs)
                {
                    InspectSourceDir(dir);
                }
            }
        }

        // Phase 2: DB-first fast classification + selective batched header-only tag read
        var artistSegCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var albumSegCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var existsArr = new bool[totalChecked];
        var fastSkippedArr = new bool[totalChecked];
        var pendingHeaderReads = new List<(int RowIndex, string IoPath)>();

        for (int i = 0; i < totalChecked; i++)
        {
            if (!inRootArr[i]) continue;

            string sourceFull = sourceFullArr[i];
            string dirKey = (Path.GetDirectoryName(sourceFull) ?? "").TrimEnd('\\', '/');
            bool exists;
            if (dirFilesMap.TryGetValue(dirKey, out var dirFileSet) && dirFileSet is not null)
            {
                exists = dirFileSet.Contains(Path.GetFileName(sourceFull));
            }
            else
            {
                exists = LongPathHelper.FileExists(sourceFull);
            }

            existsArr[i] = exists;
            if (!exists) continue;

            var row = rows[i];
            string currentFileName = Path.GetFileName(sourceFull);
            string currentStem = Path.GetFileNameWithoutExtension(currentFileName);

            bool hasDbArtist = !string.IsNullOrWhiteSpace(row.AlbumArtist);
            bool hasDbAlbum = !string.IsNullOrWhiteSpace(row.Album);
            bool hasDbTitle = !string.IsNullOrWhiteSpace(row.Title);
            bool hasValidDiscTrackInStem = ValidDiscTrackPrefixRegex().IsMatch(currentStem);
            bool hasDbTrackNumber = row.TrackNumber is >= 1 and <= 999;

            if (hasDbArtist && hasDbAlbum && hasValidDiscTrackInStem)
            {
                string artistSeg = GetCachedArtistSeg(row.AlbumArtist!.Trim(), MaxSegmentArtistLength, artistSegCache);
                string albumSeg = GetCachedAlbumSeg(row.Album.Trim(), MaxSegmentAlbumLength, albumSegCache);
                if (IsPathCompliant(sourceFull, currentRelPosixArr[i], artistSeg, albumSeg, MaxTargetFullPathLength, stemAlreadyValidated: true))
                {
                    fastSkippedArr[i] = true;
                    continue;
                }
            }

            bool needsHeaderRead = !hasDbArtist || !hasDbAlbum || !hasDbTitle || (!hasValidDiscTrackInStem && !hasDbTrackNumber);
            if (needsHeaderRead)
            {
                pendingHeaderReads.Add((i, LongPathHelper.ToExtendedIfLong(sourceFull)));
            }
        }

        var embeddedTagsByRow = new EmbeddedHeaderTags[totalChecked];
        if (pendingHeaderReads.Count > 0)
        {
            for (int offset = 0; offset < pendingHeaderReads.Count; offset += HeaderReadBatchSize)
            {
                int count = Math.Min(HeaderReadBatchSize, pendingHeaderReads.Count - offset);
                var chunkPaths = new List<string>(count);
                for (int k = 0; k < count; k++)
                {
                    chunkPaths.Add(pendingHeaderReads[offset + k].IoPath);
                }

                List<BatchHeaderTagsItemDto> batchResults;
                try
                {
                    batchResults = TonewiseCoreClient.ReadHeaderTagsBatch(chunkPaths);
                }
                catch
                {
                    batchResults = [];
                }

                for (int k = 0; k < count; k++)
                {
                    int rowIdx = pendingHeaderReads[offset + k].RowIndex;
                    if (k < batchResults.Count && batchResults[k].Tags is { } dto)
                    {
                        embeddedTagsByRow[rowIdx] = new EmbeddedHeaderTags(
                            AlbumArtist: dto.AlbumArtist,
                            Artist: dto.Artist,
                            Album: dto.Album,
                            Title: dto.Title,
                            DiscNumber: dto.DiscNumber is > 0 ? (int)dto.DiscNumber.Value : null,
                            TrackNumber: dto.TrackNumber is > 0 ? (int)dto.TrackNumber.Value : null);
                    }
                }
            }
        }

        // Phase 3: Sequential deterministic plan construction (ORDER BY rel_path)
        int longPathFixedCount = 0;
        int skippedCount = 0;
        var staleUids = new List<string>();
        var plannedMoves = new List<PlannedTrackMove>();
        var samples = new List<string>(12);
        var albumSeqCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var existingTargetDirFiles = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var reservedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < totalChecked; i++)
        {
            if (!inRootArr[i])
            {
                skippedCount++;
                continue;
            }
            if (!existsArr[i])
            {
                staleUids.Add(rows[i].Uid);
                continue;
            }
            if (fastSkippedArr[i])
            {
                skippedCount++;
                continue;
            }

            var row = rows[i];
            string sourceFull = sourceFullArr[i];
            string currentRelPosix = currentRelPosixArr[i];
            string ext = Path.GetExtension(sourceFull);
            var embedded = embeddedTagsByRow[i];

            string rawArtist = ResolveAlbumArtist(row.AlbumArtist, row.ArtistsJson, currentRelPosix, embedded);
            string rawAlbum = ResolveAlbumName(row.Album, currentRelPosix, embedded);

            string artistSeg = GetCachedArtistSeg(rawArtist, MaxSegmentArtistLength, artistSegCache);
            string albumSeg = GetCachedAlbumSeg(rawAlbum, MaxSegmentAlbumLength, albumSegCache);

            string currentFileName = Path.GetFileName(sourceFull);
            string currentStem = Path.GetFileNameWithoutExtension(currentFileName);

            bool wasAlreadyOverlong = sourceFull.Length > MaxTargetFullPathLength
                || HasSegmentOverLength(currentRelPosix, 85);

            string? discTrack = ResolveDiscTrackPrefix(currentStem, row.DiscNumber, row.TrackNumber, embedded);
            if (string.IsNullOrWhiteSpace(discTrack))
            {
                string key = $"{artistSeg}|{albumSeg}";
                albumSeqCounters[key] = albumSeqCounters.GetValueOrDefault(key) + 1;
                discTrack = $"1-{albumSeqCounters[key]:D2}";
            }

            string cleanTitle = ResolveCleanTitle(row.Title, currentStem, embedded);
            if (IsPathCompliant(sourceFull, currentRelPosix, artistSeg, albumSeg, MaxTargetFullPathLength))
            {
                skippedCount++;
                continue;
            }

            string targetDir = Path.Combine(normalizedRoot, artistSeg, albumSeg);
            int maxTitleLen = Math.Min(
                MaxFileNameLength - discTrack.Length - 1 - ext.Length,
                MaxTargetFullPathLength - targetDir.Length - 1 - discTrack.Length - 1 - ext.Length);
            maxTitleLen = Math.Max(4, maxTitleLen);

            string titleSeg = SanitizeSegment(cleanTitle, maxTitleLen, "Unknown Track");
            string targetFileName = $"{discTrack} {titleSeg}{ext}";
            string targetFull = Path.GetFullPath(Path.Combine(targetDir, targetFileName));
            if (targetFull.Length > MaxTargetFullPathLength)
            {
                int over = targetFull.Length - MaxTargetFullPathLength;
                if (titleSeg.Length > 4)
                {
                    int trim = Math.Min(over, titleSeg.Length - 4);
                    titleSeg = titleSeg[..^trim].TrimEnd('.', ' ', '-');
                    if (titleSeg.Length == 0) titleSeg = "Trk";
                }
                targetFileName = $"{discTrack} {titleSeg}{ext}";
                targetFull = Path.GetFullPath(Path.Combine(targetDir, targetFileName));
                if (targetFull.Length > MaxTargetFullPathLength)
                {
                    over = targetFull.Length - MaxTargetFullPathLength;
                    int newAlbumLen = Math.Max(4, albumSeg.Length - over);
                    albumSeg = SanitizeSegment(rawAlbum, newAlbumLen, "Alb");
                    targetDir = Path.Combine(normalizedRoot, artistSeg, albumSeg);
                    targetFull = Path.GetFullPath(Path.Combine(targetDir, targetFileName));
                }
                if (targetFull.Length > MaxTargetFullPathLength)
                {
                    over = targetFull.Length - MaxTargetFullPathLength;
                    int newArtistLen = Math.Max(4, artistSeg.Length - over);
                    artistSeg = CondenseArtistSegment(rawArtist, newArtistLen);
                    targetDir = Path.Combine(normalizedRoot, artistSeg, albumSeg);
                    targetFull = Path.GetFullPath(Path.Combine(targetDir, targetFileName));
                }
            }
            if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                continue;
            }

            if (string.Equals(
                LongPathHelper.StripExtendedPrefix(sourceFull),
                LongPathHelper.StripExtendedPrefix(targetFull),
                StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                continue;
            }

            string resolvedTargetFull = EnsureUniquePlannedTargetPath(
                targetFull,
                sourceFull,
                existingTargetDirFiles,
                reservedTargets);
            targetFull = Path.GetFullPath(resolvedTargetFull);
            if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                continue;
            }

            string targetRelPosix = Path.GetRelativePath(normalizedRoot, targetFull).Replace('\\', '/');
            string finalTargetDir = Path.GetDirectoryName(targetFull) ?? targetDir;
            string? oldDir = Path.GetDirectoryName(sourceFull);
            if (!string.IsNullOrWhiteSpace(oldDir)
                && string.Equals(oldDir.TrimEnd('\\', '/'), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                oldDir = null;
            }

            bool needsAlbumArtistUpdate = hasAlbumArtistCol && string.IsNullOrWhiteSpace(row.AlbumArtist);
            string newAlbumArtist = string.IsNullOrWhiteSpace(row.AlbumArtist) ? artistSeg : row.AlbumArtist!;

            plannedMoves.Add(new PlannedTrackMove(
                Uid: row.Uid,
                SourceFull: sourceFull,
                TargetFull: targetFull,
                CurrentRelPosix: currentRelPosix,
                TargetRelPosix: targetRelPosix,
                NewAlbumArtist: newAlbumArtist,
                NeedsAlbumArtistUpdate: needsAlbumArtistUpdate,
                OldDir: oldDir,
                TargetDir: finalTargetDir,
                WasAlreadyOverlong: wasAlreadyOverlong));

            if (wasAlreadyOverlong)
            {
                longPathFixedCount++;
            }
            if (samples.Count < 12)
            {
                samples.Add($"{currentRelPosix} -> {targetRelPosix}");
            }
        }

        var summary = new FolderOrganizeSummary(
            totalChecked,
            plannedMoves.Count,
            longPathFixedCount,
            staleUids.Count,
            skippedCount,
            samples);

        return new FolderOrganizePlan(
            normalizedRoot,
            manifestDbPath,
            createdUtc,
            manifestMtimeTicks,
            hasAlbumArtistCol,
            totalChecked,
            longPathFixedCount,
            skippedCount,
            staleUids,
            plannedMoves,
            summary);
    }

    public static FolderOrganizeExecutionResult ExecuteOrganizePlan(FolderOrganizePlan plan)
    {
        if (plan is null
            || string.IsNullOrWhiteSpace(plan.MusicRoot)
            || !LongPathHelper.DirectoryExists(plan.MusicRoot)
            || string.IsNullOrWhiteSpace(plan.ManifestDbPath)
            || !File.Exists(plan.ManifestDbPath))
        {
            return new FolderOrganizeExecutionResult(
                new FolderOrganizeSummary(0, 0, 0, 0, 0, []),
                [],
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        string normalizedRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(plan.MusicRoot)).TrimEnd('\\', '/');
        string journalDir = Path.GetDirectoryName(Path.GetFullPath(plan.ManifestDbPath)) ?? Path.Combine(normalizedRoot, ".tonewise");
        string journalPath = Path.Combine(journalDir, "organize_journal.json");

        using var conn = TonewiseSqlite.OpenReadWrite(plan.ManifestDbPath);
        if (File.Exists(journalPath))
        {
            ReconcileStaleOrganizeJournal(conn, normalizedRoot, journalPath);
        }

        if (plan.PlannedMoves.Count == 0 && plan.StaleUids.Count == 0)
        {
            return new FolderOrganizeExecutionResult(
                plan.Summary,
                [],
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        // Phase 4a: Pre-create deduplicated target directories once
        var uniqueTargetDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in plan.PlannedMoves)
        {
            if (!string.IsNullOrWhiteSpace(move.TargetDir))
            {
                uniqueTargetDirs.Add(move.TargetDir);
            }
        }
        foreach (string dir in uniqueTargetDirs)
        {
            try { LongPathHelper.EnsureDirectory(dir); } catch { }
        }

        // Phase 4b: Single write-ahead plan journal for all planned moves
        if (plan.PlannedMoves.Count > 0)
        {
            WriteOrganizePlanJournal(journalPath, plan.PlannedMoves);
        }

        // Phase 4c: Execute file moves (bucketed by TargetDir to avoid NTFS directory lock contention)
        var moveSucceeded = new bool[plan.PlannedMoves.Count];
        bool allowParallelMoves = uniqueTargetDirs.Count >= 4 && plan.PlannedMoves.Count >= 64;
        if (allowParallelMoves)
        {
            var sourceSet = new HashSet<string>(
                plan.PlannedMoves.Select(m => LongPathHelper.StripExtendedPrefix(m.SourceFull)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var move in plan.PlannedMoves)
            {
                if (sourceSet.Contains(LongPathHelper.StripExtendedPrefix(move.TargetFull)))
                {
                    allowParallelMoves = false;
                    break;
                }
            }
        }

        if (allowParallelMoves)
        {
            var bucketsByTargetDir = new Dictionary<string, List<int>>(uniqueTargetDirs.Count, StringComparer.OrdinalIgnoreCase);
            for (int idx = 0; idx < plan.PlannedMoves.Count; idx++)
            {
                string targetDirKey = plan.PlannedMoves[idx].TargetDir ?? "";
                if (!bucketsByTargetDir.TryGetValue(targetDirKey, out var bucket))
                {
                    bucket = new List<int>(8);
                    bucketsByTargetDir[targetDirKey] = bucket;
                }
                bucket.Add(idx);
            }

            Parallel.ForEach(
                bucketsByTargetDir.Values,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4) },
                bucket =>
                {
                    foreach (int idx in bucket)
                    {
                        var move = plan.PlannedMoves[idx];
                        try
                        {
                            File.Move(LongPathHelper.ToExtendedPath(move.SourceFull), LongPathHelper.ToExtendedPath(move.TargetFull));
                            moveSucceeded[idx] = true;
                        }
                        catch
                        {
                            moveSucceeded[idx] = false;
                        }
                    }
                });
        }
        else
        {
            for (int idx = 0; idx < plan.PlannedMoves.Count; idx++)
            {
                var move = plan.PlannedMoves[idx];
                try
                {
                    File.Move(LongPathHelper.ToExtendedPath(move.SourceFull), LongPathHelper.ToExtendedPath(move.TargetFull));
                    moveSucceeded[idx] = true;
                }
                catch
                {
                    moveSucceeded[idx] = false;
                }
            }
        }

        var appliedMoves = new List<PlannedTrackMove>(plan.PlannedMoves.Count);
        var samples = new List<string>(12);
        int longPathFixedCount = 0;
        int failedMoveCount = 0;
        var sourceAlbumDirsTouched = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int idx = 0; idx < plan.PlannedMoves.Count; idx++)
        {
            var move = plan.PlannedMoves[idx];
            if (!moveSucceeded[idx])
            {
                failedMoveCount++;
                continue;
            }

            appliedMoves.Add(move);
            if (move.WasAlreadyOverlong)
            {
                longPathFixedCount++;
            }
            if (samples.Count < 12)
            {
                samples.Add($"{move.CurrentRelPosix} -> {move.TargetRelPosix}");
            }
            if (!string.IsNullOrWhiteSpace(move.OldDir))
            {
                sourceAlbumDirsTouched[move.OldDir] = move.TargetDir;
            }
        }

        // Phase 4d: Single prepared SQLite transaction (rel_path-only avoids firing tracks_au FTS5 trigger)
        if (plan.StaleUids.Count > 0 || appliedMoves.Count > 0)
        {
            try
            {
                using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);

                using var cmdRelOnly = conn.CreateCommand();
                cmdRelOnly.Transaction = tx;
                cmdRelOnly.CommandText = "UPDATE tracks SET rel_path = $rel WHERE track_uid = $uid;";
                var pRelOnly = cmdRelOnly.Parameters.Add("$rel", SqliteType.Text);
                var pUidOnly = cmdRelOnly.Parameters.Add("$uid", SqliteType.Text);
                cmdRelOnly.Prepare();

                SqliteCommand? cmdRelAndAa = null;
                SqliteParameter? pRelAa = null;
                SqliteParameter? pAa = null;
                SqliteParameter? pUidAa = null;

                try
                {
                    foreach (var upd in appliedMoves)
                    {
                        if (plan.HasAlbumArtistCol && upd.NeedsAlbumArtistUpdate)
                        {
                            if (cmdRelAndAa is null)
                            {
                                cmdRelAndAa = conn.CreateCommand();
                                cmdRelAndAa.Transaction = tx;
                                cmdRelAndAa.CommandText = "UPDATE tracks SET rel_path = $rel, album_artist = COALESCE(NULLIF(album_artist, ''), $aa) WHERE track_uid = $uid;";
                                pRelAa = cmdRelAndAa.Parameters.Add("$rel", SqliteType.Text);
                                pAa = cmdRelAndAa.Parameters.Add("$aa", SqliteType.Text);
                                pUidAa = cmdRelAndAa.Parameters.Add("$uid", SqliteType.Text);
                                cmdRelAndAa.Prepare();
                            }
                            pRelAa!.Value = upd.TargetRelPosix;
                            pAa!.Value = upd.NewAlbumArtist;
                            pUidAa!.Value = upd.Uid;
                            cmdRelAndAa.ExecuteNonQuery();
                        }
                        else
                        {
                            pRelOnly.Value = upd.TargetRelPosix;
                            pUidOnly.Value = upd.Uid;
                            cmdRelOnly.ExecuteNonQuery();
                        }
                    }

                    if (plan.StaleUids.Count > 0)
                    {
                        using var cmdDel = conn.CreateCommand();
                        cmdDel.Transaction = tx;
                        cmdDel.CommandText = "DELETE FROM tracks WHERE track_uid = $uid;";
                        var pDelUid = cmdDel.Parameters.Add("$uid", SqliteType.Text);
                        cmdDel.Prepare();
                        foreach (string staleUid in plan.StaleUids)
                        {
                            pDelUid.Value = staleUid;
                            cmdDel.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();
                }
                finally
                {
                    cmdRelAndAa?.Dispose();
                }
            }
            catch
            {
                for (int i = appliedMoves.Count - 1; i >= 0; i--)
                {
                    var m = appliedMoves[i];
                    try
                    {
                        string extSrc = LongPathHelper.ToExtendedPath(m.SourceFull);
                        string extDst = LongPathHelper.ToExtendedPath(m.TargetFull);
                        if (LongPathHelper.FileExists(m.TargetFull) && !LongPathHelper.FileExists(m.SourceFull))
                        {
                            string? parent = Path.GetDirectoryName(m.SourceFull);
                            if (!string.IsNullOrWhiteSpace(parent)) LongPathHelper.EnsureDirectory(parent);
                            File.Move(extDst, extSrc);
                        }
                    }
                    catch
                    {
                        // Best-effort rollback of moved file
                    }
                }
                throw;
            }
        }

        if (File.Exists(journalPath))
        {
            try { File.Delete(journalPath); } catch { }
        }

        // Phase 4e: Preserve companion cover/booklet assets and prune empty source folders
        if (sourceAlbumDirsTouched.Count >= 8)
        {
            Parallel.ForEach(
                sourceAlbumDirsTouched,
                new ParallelOptions { MaxDegreeOfParallelism = 4 },
                kv => CopyCompanionAssetsIfMissing(kv.Key, kv.Value));
        }
        else
        {
            foreach (var (oldDir, newDir) in sourceAlbumDirsTouched)
            {
                CopyCompanionAssetsIfMissing(oldDir, newDir);
            }
        }

        foreach (string oldDir in sourceAlbumDirsTouched.Keys.OrderByDescending(static p => p.Length))
        {
            TryCleanupEmptyDirectories(oldDir, normalizedRoot);
        }

        var summary = new FolderOrganizeSummary(
            plan.TotalChecked,
            appliedMoves.Count,
            longPathFixedCount,
            plan.StaleUids.Count,
            plan.SkippedCount + failedMoveCount,
            samples);

        return new FolderOrganizeExecutionResult(
            summary,
            appliedMoves,
            plan.StaleUids,
            sourceAlbumDirsTouched);
    }

    private static string GetCachedArtistSeg(string rawArtist, int maxLen, Dictionary<string, string> cache)
    {
        if (cache.TryGetValue(rawArtist, out string? cached)) return cached;
        string val = CondenseArtistSegment(rawArtist, maxLen);
        cache[rawArtist] = val;
        return val;
    }

    private static string GetCachedAlbumSeg(string rawAlbum, int maxLen, Dictionary<string, string> cache)
    {
        if (cache.TryGetValue(rawAlbum, out string? cached)) return cached;
        string val = SanitizeSegment(rawAlbum, maxLen, "Unknown Album");
        cache[rawAlbum] = val;
        return val;
    }

    private static bool HasSegmentOverLength(string relPosix, int maxSegmentLen)
    {
        int start = 0;
        for (int i = 0; i <= relPosix.Length; i++)
        {
            if (i == relPosix.Length || relPosix[i] == '/')
            {
                if (i - start > maxSegmentLen) return true;
                start = i + 1;
            }
        }
        return false;
    }

    private static string EnsureUniquePlannedTargetPath(
        string targetFull,
        string sourceFull,
        Dictionary<string, HashSet<string>> existingTargetDirFiles,
        HashSet<string> reservedTargets)
    {
        if (string.Equals(LongPathHelper.StripExtendedPrefix(sourceFull), LongPathHelper.StripExtendedPrefix(targetFull), StringComparison.OrdinalIgnoreCase))
            return targetFull;

        string dir = Path.GetDirectoryName(targetFull)!;
        if (!existingTargetDirFiles.TryGetValue(dir, out var dirFiles))
        {
            dirFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (LongPathHelper.DirectoryExists(dir))
                {
                    foreach (string f in Directory.EnumerateFiles(
                        LongPathHelper.ToExtendedIfLong(dir),
                        "*",
                        new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false }))
                    {
                        string name = Path.GetFileName(f);
                        if (!string.IsNullOrEmpty(name)) dirFiles.Add(name);
                    }
                }
            }
            catch
            {
                // Keep empty on enumeration error
            }
            existingTargetDirFiles[dir] = dirFiles;
        }

        string fileName = Path.GetFileName(targetFull);
        if (!dirFiles.Contains(fileName) && reservedTargets.Add(targetFull))
        {
            dirFiles.Add(fileName);
            return targetFull;
        }

        string stem = Path.GetFileNameWithoutExtension(targetFull);
        string ext = Path.GetExtension(targetFull);
        for (int n = 2; n < 1000; n++)
        {
            string candName = $"{stem} ({n}){ext}";
            string candFull = Path.Combine(dir, candName);
            if (!dirFiles.Contains(candName) && reservedTargets.Add(candFull))
            {
                dirFiles.Add(candName);
                return candFull;
            }
        }

        string guidName = $"{stem}_{Guid.NewGuid():N}{ext}";
        string guidFull = Path.Combine(dir, guidName);
        reservedTargets.Add(guidFull);
        dirFiles.Add(guidName);
        return guidFull;
    }

    private static void WriteOrganizePlanJournal(string journalPath, IReadOnlyList<PlannedTrackMove> moves)
    {
        string? dir = Path.GetDirectoryName(journalPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var sb = new StringBuilder(moves.Count * 160);
        foreach (var move in moves)
        {
            sb.Append(JsonSerializer.Serialize(new { source = move.SourceFull, target = move.TargetFull }));
            sb.Append('\n');
        }
        string tmpPath = $"{journalPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            byte[] payload = new UTF8Encoding(false).GetBytes(sb.ToString());
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, journalPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static bool IsPathCompliant(
        string fullPath,
        string relPosix,
        string expectedArtistSeg,
        string expectedAlbumSeg,
        int maxFullPath,
        bool stemAlreadyValidated = false)
    {
        if (fullPath.Length > maxFullPath) return false;

        if (!relPosix.Contains("//", StringComparison.Ordinal))
        {
            int firstSlash = relPosix.IndexOf('/');
            if (firstSlash <= 0) return false;
            int secondSlash = relPosix.IndexOf('/', firstSlash + 1);
            if (secondSlash <= firstSlash + 1) return false;
            if (relPosix.IndexOf('/', secondSlash + 1) >= 0) return false;

            ReadOnlySpan<char> s0 = relPosix.AsSpan(0, firstSlash);
            ReadOnlySpan<char> s1 = relPosix.AsSpan(firstSlash + 1, secondSlash - firstSlash - 1);
            ReadOnlySpan<char> s2 = relPosix.AsSpan(secondSlash + 1);
            if (s0.Length > 80 || s1.Length > 80 || s2.Length > MaxFileNameLength || s2.IsEmpty) return false;

            if (!stemAlreadyValidated)
            {
                ReadOnlySpan<char> fileStem = Path.GetFileNameWithoutExtension(s2);
                if (!ValidDiscTrackPrefixRegex().IsMatch(fileStem)) return false;
            }

            bool directArtist = s0.Equals(expectedArtistSeg, StringComparison.OrdinalIgnoreCase)
                || s0.Equals("Various Artists", StringComparison.OrdinalIgnoreCase);
            bool directAlbum = s1.Equals(expectedAlbumSeg, StringComparison.OrdinalIgnoreCase);
            if (directArtist && directAlbum) return true;

            bool fallbackArtist = directArtist || SanitizeSegment(s0.ToString(), MaxSegmentArtistLength, "Unknown Artist").Equals(expectedArtistSeg, StringComparison.OrdinalIgnoreCase);
            bool fallbackAlbum = directAlbum || SanitizeSegment(s1.ToString(), MaxSegmentAlbumLength, "Unknown Album").Equals(expectedAlbumSeg, StringComparison.OrdinalIgnoreCase);
            return fallbackArtist && fallbackAlbum;
        }

        string[] segs = relPosix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length != 3) return false;
        if (segs[0].Length > 80 || segs[1].Length > 80 || segs[2].Length > MaxFileNameLength) return false;

        if (!stemAlreadyValidated)
        {
            string fileStem = Path.GetFileNameWithoutExtension(segs[2]);
            if (!ValidDiscTrackPrefixRegex().IsMatch(fileStem)) return false;
        }

        string actualArtistSeg = SanitizeSegment(segs[0], MaxSegmentArtistLength, "Unknown Artist");
        string actualAlbumSeg = SanitizeSegment(segs[1], MaxSegmentAlbumLength, "Unknown Album");

        bool artistMatches = actualArtistSeg.Equals(expectedArtistSeg, StringComparison.OrdinalIgnoreCase)
            || segs[0].Equals("Various Artists", StringComparison.OrdinalIgnoreCase);
        bool albumMatches = actualAlbumSeg.Equals(expectedAlbumSeg, StringComparison.OrdinalIgnoreCase);
        return artistMatches && albumMatches;
    }

    private static string ResolveAlbumArtist(
        string? dbAlbumArtist,
        string artistsJson,
        string currentRelPosix,
        EmbeddedHeaderTags embedded)
    {
        if (!string.IsNullOrWhiteSpace(dbAlbumArtist)) return dbAlbumArtist.Trim();
        if (!string.IsNullOrWhiteSpace(embedded.AlbumArtist)) return embedded.AlbumArtist.Trim();

        int firstSlash = currentRelPosix.IndexOf('/');
        int secondSlash = firstSlash > 0 ? currentRelPosix.IndexOf('/', firstSlash + 1) : -1;
        if (secondSlash > firstSlash + 1
            && currentRelPosix.AsSpan(0, firstSlash).Equals("Various Artists", StringComparison.OrdinalIgnoreCase))
        {
            return "Various Artists";
        }

        var artists = ParseStringArray(artistsJson);
        if (artists.Count > 0 && !string.IsNullOrWhiteSpace(artists[0]))
        {
            return artists[0].Trim();
        }
        if (!string.IsNullOrWhiteSpace(embedded.Artist)) return embedded.Artist.Trim();
        if (secondSlash > firstSlash + 1
            && !currentRelPosix.AsSpan(0, firstSlash).Contains("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return currentRelPosix[..firstSlash].Trim();
        }
        return "Unknown Artist";
    }

    private static string ResolveAlbumName(string? dbAlbum, string currentRelPosix, EmbeddedHeaderTags embedded)
    {
        if (!string.IsNullOrWhiteSpace(dbAlbum)) return dbAlbum.Trim();
        if (!string.IsNullOrWhiteSpace(embedded.Album)) return embedded.Album.Trim();
        string[] segs = currentRelPosix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length >= 3 && !segs[1].Contains("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return segs[1].Trim();
        }
        return "Unknown Album";
    }

    private static string? ResolveDiscTrackPrefix(
        string currentStem,
        int dbDiscNumber,
        int dbTrackNumber,
        EmbeddedHeaderTags embedded)
    {
        var m = ValidDiscTrackPrefixRegex().Match(currentStem);
        if (m.Success
            && int.TryParse(m.Groups["disc"].Value, out int d)
            && int.TryParse(m.Groups["track"].Value, out int t)
            && d is >= 1 and <= 99
            && t is >= 1 and <= 999)
        {
            return t >= 100 ? $"{d}-{t:D3}" : $"{d}-{t:D2}";
        }

        if (dbTrackNumber is >= 1 and <= 999)
        {
            int disc = dbDiscNumber is >= 1 and <= 99
                ? dbDiscNumber
                : (embedded.DiscNumber is >= 1 and <= 99 ? embedded.DiscNumber.Value : 1);
            return dbTrackNumber >= 100
                ? $"{disc}-{dbTrackNumber:D3}"
                : $"{disc}-{dbTrackNumber:D2}";
        }

        if (embedded.TrackNumber is >= 1 and <= 999)
        {
            int disc = embedded.DiscNumber is >= 1 and <= 99 ? embedded.DiscNumber.Value : 1;
            return embedded.TrackNumber.Value >= 100
                ? $"{disc}-{embedded.TrackNumber.Value:D3}"
                : $"{disc}-{embedded.TrackNumber.Value:D2}";
        }

        var trackOnly = LeadingTrackOnlyRegex().Match(currentStem);
        if (trackOnly.Success && int.TryParse(trackOnly.Groups["track"].Value, out int trk) && trk is >= 1 and <= 999)
        {
            return trk >= 100 ? $"1-{trk:D3}" : $"1-{trk:D2}";
        }

        return null;
    }

    private static string ResolveCleanTitle(string dbTitle, string currentStem, EmbeddedHeaderTags embedded)
    {
        string raw = !string.IsNullOrWhiteSpace(dbTitle)
            ? dbTitle.Trim()
            : (!string.IsNullOrWhiteSpace(embedded.Title) ? embedded.Title.Trim() : currentStem);

        raw = BrokenDiscTrackRegex().Replace(raw, "").Trim();
        raw = ValidDiscTrackPrefixRegex().Replace(raw, "").Trim();
        raw = LeadingHashPrefixRegex().Replace(raw, "").Trim();
        raw = LeadingTrackOnlyRegex().Replace(raw, "").Trim();

        if (string.IsNullOrWhiteSpace(dbTitle))
        {
            int dashIdx = raw.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 1 && dashIdx < raw.Length - 3)
            {
                raw = raw[(dashIdx + 3)..].Trim();
            }
        }
        return string.IsNullOrWhiteSpace(raw) ? "Unknown Track" : raw;
    }

    private static string CondenseArtistSegment(string raw, int maxLen)
    {
        string cleaned = raw.Replace(':', ' ');
        if (cleaned.Length > maxLen)
        {
            string[] parts = MultiArtistSplitRegex().Split(cleaned)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (parts.Length > 0)
            {
                string primary = parts[0];
                if (parts.Length > 1 && primary.Length + parts[1].Length + 2 <= maxLen)
                {
                    cleaned = $"{primary}, {parts[1]}";
                }
                else
                {
                    cleaned = primary;
                }
            }
        }
        return SanitizeSegment(cleaned, maxLen, "Unknown Artist");
    }

    private static string SanitizeSegment(string raw, int maxLen, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Replace(":", "  ").Replace("/", " ").Replace("\\", " ");
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (InvalidFileChars.Contains(ch) || char.IsControl(ch))
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }
        string compact = MultiSpaceRegex().Replace(sb.ToString(), " ").Trim().TrimEnd('.', ' ');
        if (compact.Length > maxLen)
        {
            compact = compact[..maxLen].TrimEnd('.', ' ', '-', ',', ';');
        }
        return string.IsNullOrWhiteSpace(compact) ? fallback : compact;
    }

    private static string EnsureUniqueTargetPath(string targetFull, string sourceFull)
    {
        string extTarget = LongPathHelper.ToExtendedPath(targetFull);
        if (!File.Exists(extTarget)) return targetFull;
        if (string.Equals(LongPathHelper.ToExtendedPath(sourceFull), extTarget, StringComparison.OrdinalIgnoreCase))
            return targetFull;

        string dir = Path.GetDirectoryName(targetFull)!;
        string stem = Path.GetFileNameWithoutExtension(targetFull);
        string ext = Path.GetExtension(targetFull);
        for (int n = 2; n < 1000; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(LongPathHelper.ToExtendedPath(candidate)))
                return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static void CopyCompanionAssetsIfMissing(string oldDir, string newDir)
    {
        try
        {
            if (string.Equals(oldDir.TrimEnd('\\', '/'), newDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return;
            LongPathHelper.EnsureDirectory(newDir);
            foreach (string asset in LongPathHelper.SafeEnumerateFiles(oldDir, "*.*", recursive: false))
            {
                string name = Path.GetFileName(asset);
                bool isAsset = name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.png", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cover.webp", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                if (!isAsset) continue;

                string destAsset = Path.Combine(newDir, name);
                if (!LongPathHelper.FileExists(destAsset))
                {
                    File.Copy(LongPathHelper.ToExtendedPath(asset), LongPathHelper.ToExtendedPath(destAsset), overwrite: false);
                }
            }
        }
        catch
        {
            // Non-fatal companion asset preservation
        }
    }

    private static void TryCleanupEmptyDirectories(string dir, string musicRoot)
    {
        try
        {
            string cur = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(dir)).TrimEnd('\\', '/');
            string rootClean = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(musicRoot)).TrimEnd('\\', '/');
            string? pathRoot = Path.GetPathRoot(rootClean);
            if (!string.IsNullOrEmpty(pathRoot) && string.Equals(Path.GetFullPath(LongPathHelper.StripExtendedPrefix(musicRoot)), pathRoot, StringComparison.OrdinalIgnoreCase))
            {
                rootClean = pathRoot;
            }
            string rootWithSep = rootClean.EndsWith(Path.DirectorySeparatorChar)
                ? rootClean
                : rootClean + Path.DirectorySeparatorChar;
            while (!string.IsNullOrWhiteSpace(cur)
                   && cur.Length > rootClean.Length
                   && cur.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                string extCur = LongPathHelper.ToExtendedPath(cur);
                if (!Directory.Exists(extCur)) break;
                if (Directory.EnumerateFileSystemEntries(extCur).Any()) break;
                Directory.Delete(extCur, recursive: false);
                cur = Path.GetDirectoryName(cur)?.TrimEnd('\\', '/') ?? "";
            }
        }
        catch
        {
            // Ignore locked or non-empty folders
        }
    }

    private static void AppendOrganizeJournalEntry(string journalPath, string sourceFull, string targetFull)
    {
        try
        {
            string? dir = Path.GetDirectoryName(journalPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string line = JsonSerializer.Serialize(new { source = sourceFull, target = targetFull }) + "\n";
            File.AppendAllText(journalPath, line, new UTF8Encoding(false));
        }
        catch
        {
            // Best-effort crash-recovery journal write-ahead log
        }
    }

    private static void ReconcileStaleOrganizeJournal(SqliteConnection conn, string normalizedRoot, string journalPath)
    {
        if (!File.Exists(journalPath)) return;
        try
        {
            string raw = File.ReadAllText(journalPath, Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                File.Delete(journalPath);
                return;
            }

            var entries = new List<(string Source, string Target)>();
            if (raw.StartsWith('['))
            {
                using var doc = JsonDocument.Parse(raw);
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.TryGetProperty("source", out var s) && el.TryGetProperty("target", out var t))
                    {
                        string? sv = s.GetString();
                        string? tv = t.GetString();
                        if (!string.IsNullOrWhiteSpace(sv) && !string.IsNullOrWhiteSpace(tv))
                            entries.Add((sv, tv));
                    }
                }
            }
            else
            {
                foreach (string line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("source", out var s) && doc.RootElement.TryGetProperty("target", out var t))
                        {
                            string? sv = s.GetString();
                            string? tv = t.GetString();
                            if (!string.IsNullOrWhiteSpace(sv) && !string.IsNullOrWhiteSpace(tv))
                                entries.Add((sv, tv));
                        }
                    }
                    catch
                    {
                        // Skip truncated/corrupt trailing journal line so earlier valid moves still reconcile.
                    }
                }
            }

            string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                string src = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(entries[i].Source));
                string dst = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(entries[i].Target));
                if (!src.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                    || !dst.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string srcRel = Path.GetRelativePath(normalizedRoot, src).Replace('\\', '/');
                using var chk = conn.CreateCommand();
                chk.CommandText = "SELECT 1 FROM tracks WHERE rel_path = $rel LIMIT 1;";
                chk.Parameters.AddWithValue("$rel", srcRel);
                bool dbStillExpectsSource = chk.ExecuteScalar() is not null;
                if (dbStillExpectsSource && !LongPathHelper.FileExists(src) && LongPathHelper.FileExists(dst))
                {
                    string? srcParent = Path.GetDirectoryName(src);
                    if (!string.IsNullOrWhiteSpace(srcParent)) LongPathHelper.EnsureDirectory(srcParent);
                    File.Move(LongPathHelper.ToExtendedPath(dst), LongPathHelper.ToExtendedPath(src));
                }
            }
            File.Delete(journalPath);
        }
        catch
        {
            // Non-fatal stale journal recovery
        }
    }

    private static bool HasColumn(SqliteConnection conn, string table, string col)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = $n LIMIT 1;";
        cmd.Parameters.AddWithValue("$n", col);
        return cmd.ExecuteScalar() is not null;
    }

    private static IReadOnlyList<string> ParseStringArray(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch { return []; }
    }

    public readonly record struct EmbeddedHeaderTags(
        string? AlbumArtist,
        string? Artist,
        string? Album,
        string? Title,
        int? DiscNumber,
        int? TrackNumber,
        string? Composer = null,
        string? Conductor = null,
        string? WorkName = null,
        string? MovementName = null,
        int? MovementNumber = null,
        string? Genre = null,
        double? ReplayGainTrackDb = null,
        double? ReplayGainAlbumDb = null,
        int? SampleRateHz = null,
        int? BitDepth = null,
        long? DurationMs = null,
        int? Year = null
    );

    public static EmbeddedHeaderTags ReadEmbeddedHeaderTags(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return default;
        try
        {
            var probe = TonewiseCoreClient.ProbeTrack(LongPathHelper.ToExtendedIfLong(filePath));
            return new EmbeddedHeaderTags(
                AlbumArtist: probe.AlbumArtist,
                Artist: probe.Artists.Count > 0 ? string.Join(" / ", probe.Artists) : null,
                Album: probe.Album,
                Title: probe.Title,
                DiscNumber: probe.DiscNumber > 0 ? (int)probe.DiscNumber : null,
                TrackNumber: probe.TrackNumber > 0 ? (int)probe.TrackNumber : null,
                Composer: probe.Composers.Count > 0 ? string.Join("; ", probe.Composers) : null,
                Conductor: probe.Conductors.Count > 0 ? string.Join("; ", probe.Conductors) : null,
                WorkName: probe.WorkName,
                MovementName: probe.MovementName,
                MovementNumber: probe.MovementNumber.HasValue ? (int)probe.MovementNumber.Value : null,
                Genre: probe.Genre,
                ReplayGainTrackDb: probe.ReplayGainTrackDb,
                ReplayGainAlbumDb: probe.ReplayGainAlbumDb,
                SampleRateHz: probe.SampleRateHz > 0 ? (int)probe.SampleRateHz : null,
                BitDepth: probe.BitDepth.HasValue ? (int)probe.BitDepth.Value : null,
                DurationMs: probe.DurationMs > 0 ? (long)probe.DurationMs : null,
                Year: probe.Year);
        }
        catch
        {
            return default;
        }
    }

    [GeneratedRegex(@"^(?<disc>\d{1,2})-(?<track>\d{2,3})\s+")]
    private static partial Regex ValidDiscTrackPrefixRegex();

    [GeneratedRegex(@"^(?<track>\d{1,3})(?:[\.\-\s_]+)(?!-)")]
    private static partial Regex LeadingTrackOnlyRegex();

    [GeneratedRegex(@"^\d+--\d+\s+")]
    private static partial Regex BrokenDiscTrackRegex();

    [GeneratedRegex(@"^#\s+")]
    private static partial Regex LeadingHashPrefixRegex();

    [GeneratedRegex(@"\s*(?:;\s*|,\s+|\s+&\s+|\s+Feat\.\s+)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex MultiArtistSplitRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}

/// <summary>
/// Watches a music library root using <see cref="FileSystemWatcher"/>, ignores internal metadata
/// and temporary files, coalesces burst edits with a debounce timer, and notifies callers safely.
/// </summary>
public sealed class LibraryFileWatcherService : IDisposable
{
    private static readonly HashSet<string> WatchedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".wav", ".aiff", ".aif", ".m4a", ".mp4", ".alac", ".aac", ".ogg", ".opus", ".dsf", ".dff", ".m3u8"
    };

    private static readonly HashSet<string> TempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".part", ".crdownload", ".bak"
    };

    private readonly string _musicRoot;
    private readonly Func<IReadOnlyList<string>, Task> _onChangesDetected;
    private readonly int _debounceMs;
    private FileSystemWatcher? _watcher;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _suppressedPathsUntilUtcTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;

    private int _suspendCount;
    private long _suppressUntilUtcTicks;
    private bool _isProcessing;
    private bool _rescheduleRequested;
    private bool _fullRescanPending;
    private bool _watcherRebuildPending;
    private bool _disposed;

    public LibraryFileWatcherService(
        string musicRoot,
        Func<IReadOnlyList<string>, Task> onChangesDetected,
        int debounceMs = 1800)
    {
        _musicRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot));
        _onChangesDetected = onChangesDetected ?? throw new ArgumentNullException(nameof(onChangesDetected));
        _debounceMs = Math.Clamp(debounceMs, 50, 30_000);
        _debounceTimer = new Timer(_ => _ = FlushPendingAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = CreateWatcher();
    }

    private FileSystemWatcher CreateWatcher()
    {
        var watcher = new FileSystemWatcher(_musicRoot)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 65536,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        watcher.Created += OnWatcherEvent;
        watcher.Deleted += OnWatcherEvent;
        watcher.Changed += OnWatcherEvent;
        watcher.Renamed += OnWatcherRenamed;
        watcher.Error += OnWatcherError;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void DisposeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null) return;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnWatcherEvent;
            watcher.Deleted -= OnWatcherEvent;
            watcher.Changed -= OnWatcherEvent;
            watcher.Renamed -= OnWatcherRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch { }
    }

    private void TryRebuildWatcherIfNeeded()
    {
        FileSystemWatcher? oldWatcher = null;
        lock (_gate)
        {
            if (_disposed || !_watcherRebuildPending) return;
            if (!Directory.Exists(_musicRoot)) return;
            oldWatcher = _watcher;
            try
            {
                _watcher = CreateWatcher();
                _watcherRebuildPending = false;
            }
            catch
            {
                // Leave _watcherRebuildPending = true so subsequent ticks retry
                return;
            }
        }
        DisposeWatcher(oldWatcher);
    }

    public IDisposable SuspendWatching()
    {
        Interlocked.Increment(ref _suspendCount);
        lock (_gate)
        {
            _pendingPaths.Clear();
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return new SuspendScope(this);
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!ShouldProcessPath(e.FullPath, isChangeOnly: e.ChangeType == WatcherChangeTypes.Changed, _musicRoot))
            return;
        EnqueuePath(e.FullPath);
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        bool oldOk = ShouldProcessPath(e.OldFullPath, isChangeOnly: false, _musicRoot);
        bool newOk = ShouldProcessPath(e.FullPath, isChangeOnly: false, _musicRoot);
        if (!oldOk && !newOk) return;
        if (oldOk) EnqueuePath(e.OldFullPath);
        if (newOk) EnqueuePath(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _fullRescanPending = true;
            _watcherRebuildPending = true;
            _pendingPaths.Add(_musicRoot);
            if (Volatile.Read(ref _suspendCount) == 0)
            {
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
            }
        }
    }

    public static bool ShouldProcessPath(string? fullPath, bool isChangeOnly) =>
        ShouldProcessPath(fullPath, isChangeOnly, musicRoot: null);

    public static bool ShouldProcessPath(string? fullPath, bool isChangeOnly, string? musicRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        string fileName = Path.GetFileName(fullPath);
        if (LongPathHelper.IsInternalTempFileName(fileName))
        {
            return false;
        }

        string pathToInspect = fullPath;
        if (!string.IsNullOrWhiteSpace(musicRoot))
        {
            try
            {
                string normRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(musicRoot)).TrimEnd('\\', '/');
                string normFull = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(fullPath));
                string rel = Path.GetRelativePath(normRoot, normFull);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                {
                    pathToInspect = rel;
                }
            }
            catch
            {
                // Fall back to fullPath inspection if path normalization fails
            }
        }

        string normalized = pathToInspect.Replace('\\', '/');
        foreach (string seg in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is "." or "..") continue;
            if (seg.StartsWith('.')) return false;
        }

        string ext = Path.GetExtension(fullPath);
        if (TempExtensions.Contains(ext)) return false;

        if (!string.IsNullOrEmpty(ext))
        {
            return WatchedExtensions.Contains(ext);
        }

        // For extensionless entries (directories being created, moved, or deleted), skip noisy mtime-only Changed bubbles.
        return !isChangeOnly;
    }

    public void SuppressPathsTemporarily(IEnumerable<string> fullPaths, int durationMs = 4500)
    {
        long untilTicks = DateTime.UtcNow.AddMilliseconds(Math.Clamp(durationMs, 100, 30_000)).Ticks;
        foreach (string raw in fullPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string norm = NormalizeWatchPath(raw);
            _suppressedPathsUntilUtcTicks[norm] = untilTicks;
        }
    }

    public bool IsPathSuppressed(string? path, long? nowUtcTicksOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string norm = NormalizeWatchPath(path);
        if (_suppressedPathsUntilUtcTicks.TryGetValue(norm, out long untilTicks))
        {
            long nowTicks = nowUtcTicksOverride ?? DateTime.UtcNow.Ticks;
            if (nowTicks < untilTicks) return true;
            _suppressedPathsUntilUtcTicks.TryRemove(norm, out _);
        }
        return false;
    }

    private static string NormalizeWatchPath(string fullPath)
    {
        string stripped = LongPathHelper.StripExtendedPrefix(fullPath);
        try
        {
            return Path.GetFullPath(stripped);
        }
        catch
        {
            return stripped;
        }
    }

    public void RequeuePaths(IEnumerable<string> paths, int delayMs = 2500)
    {
        if (paths is null) return;
        int clampedDelay = Math.Clamp(delayMs, 200, 30_000);
        lock (_gate)
        {
            if (_disposed) return;
            bool added = false;
            foreach (string raw in paths)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    _pendingPaths.Add(raw);
                    added = true;
                }
            }
            if (added && Volatile.Read(ref _suspendCount) == 0)
            {
                _debounceTimer.Change(clampedDelay, Timeout.Infinite);
            }
        }
    }

    private void EnqueuePath(string path)
    {
        if (_disposed || Volatile.Read(ref _suspendCount) > 0) return;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _suppressUntilUtcTicks)) return;
        if (IsPathSuppressed(path)) return;

        lock (_gate)
        {
            if (_disposed) return;
            _pendingPaths.Add(path);
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private async Task FlushPendingAsync()
    {
        List<string> snapshot;
        int? suppressDelayMs = null;
        lock (_gate)
        {
            if (_disposed || Volatile.Read(ref _suspendCount) > 0)
            {
                _pendingPaths.Clear();
                return;
            }
            long suppressUntil = Interlocked.Read(ref _suppressUntilUtcTicks);
            long nowTicks = DateTime.UtcNow.Ticks;
            if (nowTicks < suppressUntil)
            {
                if (_pendingPaths.Count > 0 || _fullRescanPending)
                {
                    if (_fullRescanPending)
                        _pendingPaths.Add(_musicRoot);
                    suppressDelayMs = (int)Math.Clamp((suppressUntil - nowTicks) / TimeSpan.TicksPerMillisecond + 50, 50, 2000);
                }
                goto RescheduleDuringSuppress;
            }
            if (_isProcessing)
            {
                _rescheduleRequested = true;
                return;
            }
            if (_fullRescanPending)
            {
                _pendingPaths.Add(_musicRoot);
            }
            if (_pendingPaths.Count == 0) return;

            snapshot = _pendingPaths.ToList();
            _pendingPaths.Clear();
            _fullRescanPending = false;
            _isProcessing = true;
        }

        goto RunCallback;

    RescheduleDuringSuppress:
        if (suppressDelayMs.HasValue)
        {
            try { _debounceTimer.Change(suppressDelayMs.Value, Timeout.Infinite); } catch { }
        }
        return;

    RunCallback:
        TryRebuildWatcherIfNeeded();
        try
        {
            await WaitForFilesReadableAsync(snapshot).ConfigureAwait(false);
            if (!_disposed && Volatile.Read(ref _suspendCount) == 0)
            {
                await _onChangesDetected(snapshot).ConfigureAwait(false);
            }
        }
        catch
        {
            // Non-fatal background watcher callback guard
        }
        finally
        {
            bool triggerAgain = false;
            lock (_gate)
            {
                _isProcessing = false;
                if (!_disposed && (_rescheduleRequested || _pendingPaths.Count > 0))
                {
                    _rescheduleRequested = false;
                    triggerAgain = true;
                }
            }
            if (triggerAgain)
            {
                try { _debounceTimer.Change(_debounceMs, Timeout.Infinite); } catch { }
            }
        }
    }

    private static async Task WaitForFilesReadableAsync(IReadOnlyList<string> paths)
    {
        int[] backoffMs = [100, 150, 200, 250, 300, 400];
        int checks = 0;
        foreach (string rawPath in paths)
        {
            if (checks >= 16) break;
            string ext = Path.GetExtension(rawPath);
            if (string.IsNullOrEmpty(ext) || !LongPathHelper.FileExists(rawPath)) continue;

            checks++;
            string ioPath = LongPathHelper.ToExtendedIfLong(rawPath);
            for (int attempt = 0; attempt < backoffMs.Length; attempt++)
            {
                try
                {
                    using var fs = new FileStream(ioPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    break;
                }
                catch
                {
                    await Task.Delay(backoffMs[attempt]).ConfigureAwait(false);
                }
            }
        }
    }

    private void UpdateSuppressUntilAtLeast(long targetUtcTicks)
    {
        while (true)
        {
            long current = Interlocked.Read(ref _suppressUntilUtcTicks);
            if (current >= targetUtcTicks) return;
            if (Interlocked.CompareExchange(ref _suppressUntilUtcTicks, targetUtcTicks, current) == current) return;
        }
    }

    private sealed class SuspendScope(LibraryFileWatcherService owner) : IDisposable
    {
        private int _ended;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                owner.UpdateSuppressUntilAtLeast(DateTime.UtcNow.AddMilliseconds(450).Ticks);
                if (Interlocked.Decrement(ref owner._suspendCount) == 0)
                {
                    bool scheduleRescan = false;
                    lock (owner._gate)
                    {
                        if (!owner._disposed && owner._fullRescanPending)
                        {
                            owner._pendingPaths.Add(owner._musicRoot);
                            scheduleRescan = true;
                        }
                    }
                    if (scheduleRescan)
                    {
                        try { owner._debounceTimer.Change(500, Timeout.Infinite); } catch { }
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcherToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingPaths.Clear();
            watcherToDispose = _watcher;
            _watcher = null;
        }

        DisposeWatcher(watcherToDispose);
        try { _debounceTimer.Dispose(); } catch { }
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class LibraryDeletionAndPlaylistBatchTests
{
    private sealed class MockFileTrashProvider : IFileTrashProvider
    {
        private readonly HashSet<string> _lockedPaths;
        public List<string> RecycledFiles { get; } = [];
        public List<string> RecycledDirs { get; } = [];
        public List<string> PermanentDeletedFiles { get; } = [];
        public List<string> PermanentDeletedDirs { get; } = [];

        public MockFileTrashProvider(params string[] lockedPaths)
        {
            _lockedPaths = new HashSet<string>(
                lockedPaths.Select(Path.GetFullPath),
                StringComparer.OrdinalIgnoreCase);
        }

        public (bool Success, string? ErrorMessage) RecycleFile(string fullPath)
        {
            string norm = Path.GetFullPath(fullPath);
            if (_lockedPaths.Contains(norm))
                return (false, "File is locked by another process.");

            RecycledFiles.Add(norm);
            if (File.Exists(norm)) File.Delete(norm);
            return (true, null);
        }

        public (bool Success, string? ErrorMessage) RecycleDirectory(string fullPath)
        {
            string norm = Path.GetFullPath(fullPath);
            if (_lockedPaths.Any(lp => lp.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(lp, norm, StringComparison.OrdinalIgnoreCase)))
            {
                return (false, "Directory contains locked file.");
            }

            RecycledDirs.Add(norm);
            if (Directory.Exists(norm)) Directory.Delete(norm, recursive: true);
            return (true, null);
        }

        public (bool Success, string? ErrorMessage) DeleteFilePermanently(string fullPath)
        {
            string norm = Path.GetFullPath(fullPath);
            if (_lockedPaths.Contains(norm))
                return (false, "File is locked by another process.");

            PermanentDeletedFiles.Add(norm);
            if (File.Exists(norm)) File.Delete(norm);
            return (true, null);
        }

        public (bool Success, string? ErrorMessage) DeleteDirectoryPermanently(string fullPath)
        {
            string norm = Path.GetFullPath(fullPath);
            if (_lockedPaths.Any(lp => lp.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(lp, norm, StringComparison.OrdinalIgnoreCase)))
            {
                return (false, "Directory contains locked file.");
            }

            PermanentDeletedDirs.Add(norm);
            if (Directory.Exists(norm)) Directory.Delete(norm, recursive: true);
            return (true, null);
        }
    }

    private static string CreateTempWorkspace()
    {
        string dir = Path.Combine(Path.GetTempPath(), "tonewise-del-pl-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryCleanupDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp test cleanup
        }
    }

    private static string CreateDummyAudioFile(string path, int byteLength = 256)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] data = new byte[byteLength];
        RandomNumberGenerator.Fill(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static string SeedManifestAndState(
        string musicRoot,
        IReadOnlyList<(string Uid, string RelPath, string Title, string Album)> tracks,
        out string stateDbPath)
    {
        string tonewiseDir = Path.Combine(musicRoot, ".tonewise");
        Directory.CreateDirectory(tonewiseDir);
        string manifestPath = Path.Combine(tonewiseDir, "manifest.db");
        stateDbPath = DesktopStateStore.ResolveStateDbPath(manifestPath);

        using (var conn = TonewiseSqlite.OpenReadWrite(manifestPath))
        {
            using (var init = conn.CreateCommand())
            {
                init.CommandText = ManifestSchemaProvider.ManifestSql;
                init.ExecuteNonQuery();
            }
            ManifestSchemaProvider.EnsureSchemaV2(conn);

            using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
            foreach (var (uid, rel, title, album) in tracks)
            {
                byte[] audioHash = SHA256.HashData(Encoding.UTF8.GetBytes("af_" + uid));
                byte[] headerHash = SHA256.HashData(Encoding.UTF8.GetBytes("hd_" + uid));
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, album
                    ) VALUES (
                        $uid, $af, 0, $hb, 0,
                        $rel, 256, 1700000000000, 'flac', 44100, 180000,
                        $title, $album
                    );
                    """;
                cmd.Parameters.AddWithValue("$uid", uid);
                cmd.Parameters.AddWithValue("$af", audioHash);
                cmd.Parameters.AddWithValue("$hb", headerHash);
                cmd.Parameters.AddWithValue("$rel", rel);
                cmd.Parameters.AddWithValue("$title", title);
                cmd.Parameters.AddWithValue("$album", album);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        using (var stateConn = TonewiseSqlite.OpenReadWrite(stateDbPath))
        {
            DesktopStateStore.EnsureSchema(stateConn);
            using var tx = TonewiseSqlite.BeginImmediateTransaction(stateConn);
            foreach (var (uid, _, _, _) in tracks)
            {
                using var ins = stateConn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO staging_diff_queue (
                        proposal_id, track_uid, field_name, original_value, suggested_value,
                        confidence, source_tag, status, created_at_ms
                    ) VALUES ($pid, $uid, 'genre', '', 'Classical', 0.9, 'test', 'pending', 1700000000000);
                    """;
                ins.Parameters.AddWithValue("$pid", "prop_" + uid);
                ins.Parameters.AddWithValue("$uid", uid);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        return manifestPath;
    }

    private static int CountTableRows(string dbPath, string tableName)
    {
        using var conn = TonewiseSqlite.OpenReadOnly(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName};";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public void ExclusiveMultiDiscAlbumDeletion_RecyclesFolderWithCompanions_AndCascadesAllStores()
    {
        string root = CreateTempWorkspace();
        try
        {
            string albumDir = Path.Combine(root, "Beethoven", "Symphony No.9");
            string f1 = CreateDummyAudioFile(Path.Combine(albumDir, "CD1", "01.flac"), 512);
            string f2 = CreateDummyAudioFile(Path.Combine(albumDir, "CD2", "02.flac"), 1024);
            File.WriteAllText(Path.Combine(albumDir, "cover.jpg"), "fake-cover");
            File.WriteAllText(Path.Combine(albumDir, "booklet.pdf"), "fake-pdf");

            string keepFile = CreateDummyAudioFile(Path.Combine(root, "Bach", "Goldberg", "01.flac"), 256);

            string manifestDb = SeedManifestAndState(root,
                [
                    ("uid_b1", "Beethoven/Symphony No.9/CD1/01.flac", "Mov 1", "Symphony No.9"),
                    ("uid_b2", "Beethoven/Symphony No.9/CD2/02.flac", "Mov 2", "Symphony No.9"),
                    ("uid_k1", "Bach/Goldberg/01.flac", "Aria", "Goldberg"),
                ],
                out string stateDb);

            DesktopStateStore.UpsertQuickplayPin(stateDb, new QuickplayPinRecord(
                "pin_alb_b9", "album", "Symphony No.9", "Symphony No.9", "Beethoven", null, 0, 1000));
            DesktopStateStore.UpsertQuickplayPin(stateDb, new QuickplayPinRecord(
                "pin_trk_b1", "track", "uid_b1", "Mov 1", "", null, 1, 1001));
            DesktopStateStore.UpsertQuickplayPin(stateDb, new QuickplayPinRecord(
                "pin_alb_bach", "album", "Goldberg", "Goldberg", "Bach", null, 2, 1002));

            var syncStore = new SyncOutboxAndPairingStore(root);
            syncStore.EnqueueTracks(["uid_b1", "uid_k1"], "Mixed Batch", mode: "copy");
            syncStore.EnqueueTracks(["uid_b2"], "Only B2", mode: "copy");
            syncStore.EnqueueTracks(["uid_b1", "uid_b2"], "Symphony No.9", mode: "copy");

            var candidates = new List<LibraryDeletionCandidate>
            {
                new("uid_b1", "Beethoven/Symphony No.9/CD1/01.flac", f1, "Symphony No.9"),
                new("uid_b2", "Beethoven/Symphony No.9/CD2/02.flac", f2, "Symphony No.9"),
            };

            var preview = LibraryDeletionService.AnalyzeDeletionPlan(root, candidates);
            Assert.Equal(2, preview.TrackCount);
            Assert.Equal(1536, preview.TotalBytes);
            Assert.Single(preview.ExclusiveAlbumDirectories);
            Assert.Equal(Path.GetFullPath(albumDir), Path.GetFullPath(preview.ExclusiveAlbumDirectories[0]));

            var trash = new MockFileTrashProvider();
            var result = LibraryDeletionService.ExecuteDeletion(
                root,
                manifestDb,
                candidates,
                new LibraryDeletionOptions(PermanentDelete: false, CleanExclusiveAlbumFolders: true, AlbumKeysToCleanOutbox: ["Symphony No.9"]),
                trash,
                syncStore);

            Assert.Empty(result.Failures);
            Assert.Equal(2, result.DeletedTrackUids.Count);
            Assert.Contains(Path.GetFullPath(albumDir), trash.RecycledDirs);
            Assert.False(Directory.Exists(albumDir));
            Assert.True(File.Exists(keepFile));

            Assert.Equal(2, result.ManifestRowsDeleted);
            Assert.Equal(1, CountTableRows(manifestDb, "tracks"));
            Assert.Equal(1, CountTableRows(stateDb, "staging_diff_queue"));
            Assert.Equal(1, CountTableRows(stateDb, "quickplay_pins")); // Only Goldberg pin survives

            var outbox = syncStore.GetOutboxItems();
            Assert.Single(outbox);
            Assert.Equal(["uid_k1"], outbox[0].TrackUids);
            Assert.Equal("uid_k1", outbox[0].TargetKey);
        }
        finally
        {
            TryCleanupDir(root);
        }
    }

    [Fact]
    public void SharedMixedFolder_IsNeverTreatedAsExclusive_AndPreservesSiblingAlbumAndCover()
    {
        string root = CreateTempWorkspace();
        try
        {
            string sharedDir = Path.Combine(root, "Singles");
            string fDelete = CreateDummyAudioFile(Path.Combine(sharedDir, "SongA.flac"), 400);
            string fSibling = CreateDummyAudioFile(Path.Combine(sharedDir, "SongB.flac"), 400);
            string coverPath = Path.Combine(sharedDir, "cover.jpg");
            File.WriteAllText(coverPath, "shared-cover");

            string manifestDb = SeedManifestAndState(root,
                [
                    ("uid_a", "Singles/SongA.flac", "Song A", "Album A"),
                    ("uid_b", "Singles/SongB.flac", "Song B", "Album B"),
                ],
                out _);

            var candidates = new List<LibraryDeletionCandidate>
            {
                new("uid_a", "Singles/SongA.flac", fDelete, "Album A"),
            };

            var preview = LibraryDeletionService.AnalyzeDeletionPlan(root, candidates);
            Assert.Empty(preview.ExclusiveAlbumDirectories);

            var trash = new MockFileTrashProvider();
            var result = LibraryDeletionService.ExecuteDeletion(
                root,
                manifestDb,
                candidates,
                new LibraryDeletionOptions(PermanentDelete: false, CleanExclusiveAlbumFolders: true),
                trash);

            Assert.Empty(result.Failures);
            Assert.Single(result.DeletedTrackUids);
            Assert.Empty(trash.RecycledDirs);
            Assert.False(File.Exists(fDelete));
            Assert.True(File.Exists(fSibling));
            Assert.True(File.Exists(coverPath));
            Assert.Equal(1, CountTableRows(manifestDb, "tracks"));
        }
        finally
        {
            TryCleanupDir(root);
        }
    }

    [Fact]
    public void PathTraversalOrRootOutsideCandidates_AreRejectedWithoutTouchingDisk()
    {
        string root = CreateTempWorkspace();
        string outsideDir = CreateTempWorkspace();
        try
        {
            string musicRoot = Path.Combine(root, "Music");
            Directory.CreateDirectory(musicRoot);
            string outsideFile = CreateDummyAudioFile(Path.Combine(outsideDir, "secret.flac"), 300);

            string manifestDb = SeedManifestAndState(musicRoot,
                [("uid_out", "../outside/secret.flac", "Secret", "Out")],
                out _);

            var trash = new MockFileTrashProvider();
            var result = LibraryDeletionService.ExecuteDeletion(
                musicRoot,
                manifestDb,
                [new LibraryDeletionCandidate("uid_out", "../outside/secret.flac", outsideFile, "Out")],
                new LibraryDeletionOptions(PermanentDelete: true, CleanExclusiveAlbumFolders: true),
                trash);

            Assert.Empty(result.DeletedTrackUids);
            Assert.Single(result.Failures);
            Assert.True(File.Exists(outsideFile));
            Assert.Empty(trash.PermanentDeletedFiles);
            Assert.Equal(1, CountTableRows(manifestDb, "tracks"));
        }
        finally
        {
            TryCleanupDir(root);
            TryCleanupDir(outsideDir);
        }
    }

    [Fact]
    public void PartialLockedFileFailure_RetainsFailedTrackInManifest_AndDeletesSucceededOnes()
    {
        string root = CreateTempWorkspace();
        try
        {
            string f1 = CreateDummyAudioFile(Path.Combine(root, "AlbumX", "01.flac"), 200);
            string f2Locked = CreateDummyAudioFile(Path.Combine(root, "AlbumX", "02.flac"), 200);
            string f3 = CreateDummyAudioFile(Path.Combine(root, "AlbumX", "03.flac"), 200);

            string manifestDb = SeedManifestAndState(root,
                [
                    ("uid_1", "AlbumX/01.flac", "Track 1", "Album X"),
                    ("uid_2", "AlbumX/02.flac", "Track 2", "Album X"),
                    ("uid_3", "AlbumX/03.flac", "Track 3", "Album X"),
                ],
                out _);

            var trash = new MockFileTrashProvider(f2Locked);
            var candidates = new List<LibraryDeletionCandidate>
            {
                new("uid_1", "AlbumX/01.flac", f1, "Album X"),
                new("uid_2", "AlbumX/02.flac", f2Locked, "Album X"),
                new("uid_3", "AlbumX/03.flac", f3, "Album X"),
            };

            var result = LibraryDeletionService.ExecuteDeletion(
                root,
                manifestDb,
                candidates,
                new LibraryDeletionOptions(PermanentDelete: false, CleanExclusiveAlbumFolders: true),
                trash);

            Assert.Equal(2, result.DeletedTrackUids.Count);
            Assert.Single(result.Failures);
            Assert.Equal("uid_2", result.Failures[0].TrackUid);
            Assert.False(File.Exists(f1));
            Assert.True(File.Exists(f2Locked));
            Assert.False(File.Exists(f3));
            Assert.Equal(1, CountTableRows(manifestDb, "tracks"));
        }
        finally
        {
            TryCleanupDir(root);
        }
    }

    [Fact]
    public void BatchAppendToPlaylist_DeduplicatesTracks_ReportsCounts_AndSupportsExactRestore()
    {
        string root = CreateTempWorkspace();
        try
        {
            CreateDummyAudioFile(Path.Combine(root, "A", "01.flac"), 128);
            CreateDummyAudioFile(Path.Combine(root, "A", "02.flac"), 128);
            CreateDummyAudioFile(Path.Combine(root, "A", "03.flac"), 128);

            var lib = new List<LocalLibraryTrackRef>
            {
                new("uid_1", "A/01.flac", Path.Combine(root, "A", "01.flac"), "Track 1", "Artist A", "Album A", 180_000, 44100),
                new("uid_2", "A/02.flac", Path.Combine(root, "A", "02.flac"), "Track 2", "Artist A", "Album A", 190_000, 44100),
                new("uid_3", "A/03.flac", Path.Combine(root, "A", "03.flac"), "Track 3", "Artist A", "Album A", 200_000, 44100),
            };

            string savedPath = PlaylistStore.SavePlaylist(
                root,
                "Late Night",
                [new PlaylistEntry("A/01.flac", "Track 1", "Artist A", "Album A", 180_000, true, "uid_1")]);

            var summary = PlaylistStore.ListPlaylists(root, lib).Single();
            var toAdd = new List<PlaylistEntry>
            {
                new("A/01.flac", "Track 1", "Artist A", "Album A", 180_000, true, "uid_1"), // duplicate of existing
                new("A/02.flac", "Track 2", "Artist A", "Album A", 190_000, true, "uid_2"), // new
                new("A/02.flac", "Track 2", "Artist A", "Album A", 190_000, true, "uid_2"), // duplicate within batch
                new("A/03.flac", "Track 3", "Artist A", "Album A", 200_000, true, "uid_3"), // new
            };

            var loadedBefore = PlaylistStore.LoadPlaylist(savedPath, lib, root);
            Assert.Equal(1, PlaylistStore.CountExistingMatches(loadedBefore.Entries, toAdd.Take(2).ToList()));

            var appendRes = PlaylistStore.AppendEntriesToPlaylist(root, summary, toAdd, lib, skipDuplicates: true);
            Assert.Equal(2, appendRes.AddedCount);
            Assert.Equal(2, appendRes.SkippedDuplicateCount);
            Assert.Equal(3, appendRes.TotalCount);
            Assert.Single(appendRes.PreviousEntries);

            var loadedAfter = PlaylistStore.LoadPlaylist(savedPath, lib, root);
            Assert.Equal(3, loadedAfter.Entries.Count);
            Assert.Equal(["uid_1", "uid_2", "uid_3"], loadedAfter.Entries.Select(e => e.MatchedTrackUid ?? "").ToArray());

            // Fast overlap check matches CountExistingMatches without full-library re-index
            int fastOverlap = PlaylistStore.CountExistingMatchesFast(savedPath, toAdd, root);
            Assert.Equal(PlaylistStore.CountExistingMatches(loadedAfter.Entries, toAdd), fastOverlap);
            Assert.Equal(0, PlaylistStore.CountExistingMatchesFast(savedPath, [new("A/99.flac", "New Track", "Artist A", "Album A", 120_000, true, "uid_99")], root));

            // Undo via PreviousEntries restores exact 1-track state
            PlaylistStore.SavePlaylist(root, summary.Name, appendRes.PreviousEntries, summary.FilePath);
            var restored = PlaylistStore.LoadPlaylist(savedPath, lib, root);
            Assert.Single(restored.Entries);
            Assert.Equal("uid_1", restored.Entries[0].MatchedTrackUid);
        }
        finally
        {
            TryCleanupDir(root);
        }
    }

    [Fact]
    public void MainWindowXaml_ExposesAlbumMultiSelect_Delete_AndAddToPlaylistEntryPoints()
    {
        string? repoRoot = null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.False(string.IsNullOrEmpty(repoRoot));
        string xamlPath = Path.Combine(repoRoot!, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);

        Assert.Contains("ItemClick=\"OnAlbumsCoverGridItemClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectionMode=\"Extended\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnToolbarAddToPlaylistClick\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Click=\"OnToolbarDeleteSelectionClick\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"MultiSelectToggleButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Invoked=\"OnToggleMultiSelectShortcut\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Invoked=\"OnResetAllFiltersShortcut\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnContextDeleteEntityGroupClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnContextDeleteTracksClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnContextAddToPlaylistClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnContextAddEntityGroupToPlaylistClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Invoked=\"OnAddToPlaylistShortcut\"", xaml, StringComparison.Ordinal);
    }
}

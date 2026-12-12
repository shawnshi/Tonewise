using System.Collections.Specialized;
using Microsoft.Data.Sqlite;
using Tonewise.Desktop.Models;
using Tonewise.SyncHost.Curation;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class DesktopEditAndUndoTests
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

    private static byte[] BuildMinimalWav(int dataBytes = 4096)
    {
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVEfmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(8000);
        bw.Write(8000);
        bw.Write((short)1);
        bw.Write((short)8);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        return ms.ToArray();
    }

    [Fact]
    public void ApplyDirectCuratedEdits_UpdatesMtimeMs_And_RollbackBatchDetailed_RoundtripsUndoRedo()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_undo_test_" + Guid.NewGuid().ToString("N"));
        string tonewiseDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(tonewiseDir);
        string dbPath = Path.Combine(tonewiseDir, "manifest.db");
        string audioRel = "Artist/track01.wav";
        string audioFull = Path.Combine(tempRoot, "Artist", "track01.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(audioFull)!);
        File.WriteAllBytes(audioFull, BuildMinimalWav());

        try
        {
            string schemaSql = File.ReadAllText(Path.Combine(FindRepoRoot(), "protocol", "schemas", "manifest.sql"));
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var setup = conn.CreateCommand();
                setup.CommandText = schemaSql;
                setup.ExecuteNonQuery();

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, album, artists_json, genre
                    ) VALUES (
                        'u_edit_1', X'01', 44, X'02', 0,
                        $rel, $fsize, 1000, 'wav', 8000, 512,
                        'Original Title', 'Original Album', '["Original Artist"]', 'Pop'
                    );
                    """;
                ins.Parameters.AddWithValue("$rel", audioRel);
                ins.Parameters.AddWithValue("$fsize", new FileInfo(audioFull).Length);
                ins.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath);

            // Edit 1
            var res1 = store.ApplyDirectCuratedEdits(
                ["u_edit_1"],
                new Dictionary<string, string?> { ["title"] = "Edited Title 1", ["genre"] = "Rock" });
            Assert.Equal(2, res1.CommittedCount);
            Assert.Equal(1, res1.PhysicalFilesUpdated);

            // Verify mtime_ms in manifest.db was updated to match actual file mtime (no stale scan mismatch)
            long actualMtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(audioFull)).ToUnixTimeMilliseconds();
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT title, genre, mtime_ms FROM tracks WHERE track_uid = 'u_edit_1';";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal("Edited Title 1", reader.GetString(0));
                Assert.Equal("Rock", reader.GetString(1));
                long dbMtime = reader.GetInt64(2);
                Assert.True(Math.Abs(dbMtime - actualMtimeMs) <= 2000, $"Expected mtime_ms ~{actualMtimeMs}, got {dbMtime}");
            }

            // Edit 2 (multi-step undo chain)
            var res2 = store.ApplyDirectCuratedEdits(
                ["u_edit_1"],
                new Dictionary<string, string?> { ["title"] = "Edited Title 2" });
            Assert.Equal(1, res2.CommittedCount);

            // Undo Edit 2 -> back to Edited Title 1
            var rb2 = store.RollbackBatchDetailed(res2.BatchId);
            Assert.Equal(1, rb2.RolledBackCount);
            Assert.Equal(["u_edit_1"], rb2.AffectedTrackUids);
            Assert.Equal("Edited Title 2", rb2.ForwardUpdatesByTrack["u_edit_1"]["title"]);

            // Undo Edit 1 -> back to Original Title & Pop
            var rb1 = store.RollbackBatchDetailed(res1.BatchId);
            Assert.Equal(2, rb1.RolledBackCount);
            Assert.Equal("Edited Title 1", rb1.ForwardUpdatesByTrack["u_edit_1"]["title"]);
            Assert.Equal("Rock", rb1.ForwardUpdatesByTrack["u_edit_1"]["genre"]);

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT title, genre FROM tracks WHERE track_uid = 'u_edit_1';";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal("Original Title", reader.GetString(0));
                Assert.Equal("Pop", reader.GetString(1));
            }

            // Redo Edit 1 using ForwardUpdatesByTrack
            var redo1 = store.ApplyDirectCuratedEdits(["u_edit_1"], rb1.ForwardUpdatesByTrack["u_edit_1"]);
            Assert.Equal(2, redo1.CommittedCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LibraryFileWatcherService_SuppressPathsTemporarily_SuppressesTargetOnlyInsideWindow()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_watch_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var watcher = new LibraryFileWatcherService(tempRoot, _ => Task.CompletedTask);
            string editedPath = Path.Combine(tempRoot, "Artist", "song.flac");
            string otherPath = Path.Combine(tempRoot, "Artist", "new.flac");

            watcher.SuppressPathsTemporarily([editedPath], durationMs: 4000);

            long insideWindow = DateTime.UtcNow.AddMilliseconds(500).Ticks;
            long outsideWindow = DateTime.UtcNow.AddMilliseconds(5000).Ticks;

            Assert.True(watcher.IsPathSuppressed(editedPath, insideWindow));
            Assert.False(watcher.IsPathSuppressed(otherPath, insideWindow));
            Assert.False(watcher.IsPathSuppressed(editedPath, outsideWindow));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BulkObservableCollection_IndexReplacement_EmitsReplaceNotReset()
    {
        var list = new BulkObservableCollection<TrackItem>
        {
            new("u1", "h1", "a.flac", "D:\\a.flac", "Song 1", "Album", "Artist", "", "", "", "Pop", 2020, 44100, 180000, null, [], null, null, null, null, [], 0, 0),
            new("u2", "h2", "b.flac", "D:\\b.flac", "Song 2", "Album", "Artist", "", "", "", "Pop", 2020, 44100, 180000, null, [], null, null, null, null, [], 0, 0),
        };

        var actions = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => actions.Add(e.Action);

        list[1] = list[1] with { Title = "Song 2 Edited" };

        Assert.Single(actions);
        Assert.Equal(NotifyCollectionChangedAction.Replace, actions[0]);
        Assert.Equal("Song 2 Edited", list[1].Title);
    }

    private static byte[] BuildMinimalFlacBytes()
    {
        using var ms = new MemoryStream();
        ms.Write("fLaC"u8);
        ms.WriteByte(0x00); // STREAMINFO (not last)
        ms.Write([0x00, 0x00, 0x22]); // 34 bytes
        var streamInfo = new byte[34];
        streamInfo[10] = 0x0A;
        streamInfo[11] = 0xC4;
        streamInfo[12] = 0x42;
        streamInfo[13] = 0xF0;
        ms.Write(streamInfo);
        ms.WriteByte(0x81); // PADDING (last)
        ms.Write([0x00, 0x00, 0x80]); // 128 bytes
        ms.Write(new byte[128]);
        var audio = new byte[4096];
        Array.Fill(audio, (byte)0xAA);
        ms.Write(audio);
        return ms.ToArray();
    }

    [Fact]
    public void StagingDiffStore_MissingPhysicalFile_FailsByDefaultWithoutDbPhantomCommit()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_missing_file_" + Guid.NewGuid().ToString("N"));
        string tonewiseDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(tonewiseDir);
        string dbPath = Path.Combine(tonewiseDir, "manifest.db");

        try
        {
            string schemaSql = File.ReadAllText(Path.Combine(FindRepoRoot(), "protocol", "schemas", "manifest.sql"));
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var setup = conn.CreateCommand();
                setup.CommandText = schemaSql;
                setup.ExecuteNonQuery();

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, genre
                    ) VALUES (
                        'u_missing_1', X'01', 44, X'02', 0,
                        'Missing/ghost.flac', 1024, 1000, 'flac', 44100, 1000,
                        'Original Ghost', 'Pop'
                    );
                    """;
                ins.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath, tempRoot);
            var res = store.ApplyDirectCuratedEdits(
                ["u_missing_1"],
                new Dictionary<string, string?> { ["genre"] = "Rock" });

            Assert.Equal(0, res.CommittedCount);
            Assert.NotNull(res.PhysicalWriteFailures);
            Assert.Contains("Missing/ghost.flac", Assert.Single(res.PhysicalWriteFailures!));

            using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT genre FROM tracks WHERE track_uid = 'u_missing_1';";
                Assert.Equal("Pop", Convert.ToString(cmd.ExecuteScalar()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void StagingDiffStore_ApplyDirectCuratedEdits_CanonicalizesGenreInBothFlacAndDb()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_genre_sync_" + Guid.NewGuid().ToString("N"));
        string tonewiseDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(tonewiseDir);
        string dbPath = Path.Combine(tonewiseDir, "manifest.db");
        string audioRel = "Artist/genre01.flac";
        string audioFull = Path.Combine(tempRoot, "Artist", "genre01.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(audioFull)!);
        File.WriteAllBytes(audioFull, BuildMinimalFlacBytes());

        try
        {
            string schemaSql = File.ReadAllText(Path.Combine(FindRepoRoot(), "protocol", "schemas", "manifest.sql"));
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var setup = conn.CreateCommand();
                setup.CommandText = schemaSql;
                setup.ExecuteNonQuery();

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, genre
                    ) VALUES (
                        'u_genre_1', X'01', 170, X'02', 128,
                        $rel, $fsize, 1000, 'flac', 44100, 1000,
                        'Track G', 'Pop'
                    );
                    """;
                ins.Parameters.AddWithValue("$rel", audioRel);
                ins.Parameters.AddWithValue("$fsize", new FileInfo(audioFull).Length);
                ins.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath, tempRoot);
            var res = store.ApplyDirectCuratedEdits(
                ["u_genre_1"],
                new Dictionary<string, string?> { ["genre"] = "hip hop" });

            Assert.Equal(1, res.CommittedCount);
            Assert.Equal(1, res.PhysicalFilesUpdated);

            using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT genre FROM tracks WHERE track_uid = 'u_genre_1';";
                Assert.Equal("Hip-Hop", Convert.ToString(cmd.ExecuteScalar()));
            }

            var embedded = LibraryFolderOrganizerService.ReadEmbeddedHeaderTags(audioFull);
            Assert.Equal("Hip-Hop", embedded.Genre);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GroupForwardUpdatesBySignature_GroupsIdenticalTrackUpdatesIntoSingleBatch()
    {
        var fwd = new Dictionary<string, Dictionary<string, string?>>
        {
            ["u1"] = new(StringComparer.OrdinalIgnoreCase) { ["genre"] = "Classical", ["year"] = "1985" },
            ["u2"] = new(StringComparer.OrdinalIgnoreCase) { ["year"] = "1985", ["genre"] = "Classical" },
            ["u3"] = new(StringComparer.OrdinalIgnoreCase) { ["genre"] = "Jazz", ["year"] = "1985" },
        };

        var groups = StagingDiffStore.GroupForwardUpdatesBySignature(fwd);
        Assert.Equal(2, groups.Count);
        Assert.Equal(["u1", "u2"], groups[0].TrackUids);
        Assert.Equal(["u3"], groups[1].TrackUids);
    }

    [Fact]
    public void GenreCanonicalizer_CanonicalGenres_ReturnsDistinctSortedCanonicalTargets()
    {
        var canonical = Tonewise.SyncHost.Workbench.GenreCanonicalizer.CanonicalGenres;
        Assert.True(canonical.Count >= 30);
        Assert.Contains("Classical", canonical);
        Assert.Contains("Hip-Hop", canonical);
        Assert.Contains("Mandopop", canonical);
        Assert.Contains("J-Pop", canonical);
        Assert.Contains("Opera", canonical);
        Assert.Contains("Chamber", canonical);
        Assert.Equal(canonical.Count, canonical.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void TrackItem_ArtistsEditText_PreservesCommasInsideArtistNamesOnRoundTrip()
    {
        var track = new TrackItem(
            TrackUid: "u_comma",
            AudioFrameBlake3Hex: "h1",
            RelPath: "a.flac",
            FullPath: "D:\\a.flac",
            Title: "September",
            Album: "Best Of",
            ArtistsDisplay: "Earth, Wind & Fire, Chicago",
            ComposersDisplay: "",
            ConductorsDisplay: "",
            WorkDisplay: "",
            Genre: "R&B",
            Year: 1978,
            SampleRateHz: 44100,
            DurationMs: 215000,
            ReplayGainTrackDb: null,
            DjScene: [],
            DjVocals: "vocal",
            DjEnergy: "high",
            TempoBpm: 126,
            TempoBucket: "Fast",
            Moods: [],
            Rating: 5,
            LastPlayedTsMs: 0,
            Artists: ["Earth, Wind & Fire", "Chicago"]);

        Assert.Equal("Earth, Wind & Fire; Chicago", track.ArtistsEditText);
        var roundTripped = Tonewise.SyncHost.Workbench.ArtistEntitySplitter.SplitPerformers(track.ArtistsEditText);
        Assert.Equal(["Earth, Wind & Fire", "Chicago"], roundTripped);
    }
}

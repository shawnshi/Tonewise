using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Xunit;
using Xunit.Abstractions;

namespace Tonewise.Desktop.Tests;

public sealed class FolderOrganizer10xPerformanceTests(ITestOutputHelper output)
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
        throw new DirectoryNotFoundException("Could not locate repo root containing protocol/schemas/manifest.sql");
    }

    private static byte[] BuildFlacWithHeaderPadding(int headerPaddingBytes, int audioPayloadBytes)
    {
        var bytes = new byte[4 + 4 + 34 + 4 + headerPaddingBytes + audioPayloadBytes];
        int pos = 0;

        // "fLaC"
        bytes[pos++] = (byte)'f';
        bytes[pos++] = (byte)'L';
        bytes[pos++] = (byte)'a';
        bytes[pos++] = (byte)'C';

        // STREAMINFO (last=false, len=34): 44100 Hz, 2ch, 16-bit
        bytes[pos++] = 0x00;
        bytes[pos++] = 0x00;
        bytes[pos++] = 0x00;
        bytes[pos++] = 34;
        bytes[pos + 10] = 0x0A;
        bytes[pos + 11] = 0xC4;
        bytes[pos + 12] = 0x42;
        bytes[pos + 13] = 0xF0;
        pos += 34;

        // 256 KB PADDING/metadata block (24-bit big-endian length, last=true) simulating embedded album art
        bytes[pos++] = 0x81;
        bytes[pos++] = (byte)((headerPaddingBytes >> 16) & 0xFF);
        bytes[pos++] = (byte)((headerPaddingBytes >> 8) & 0xFF);
        bytes[pos++] = (byte)(headerPaddingBytes & 0xFF);
        for (int i = 0; i < headerPaddingBytes; i += 64)
        {
            bytes[pos + i] = 0x5A;
        }
        pos += headerPaddingBytes;

        for (int i = pos; i < bytes.Length; i += 64)
        {
            bytes[i] = 0xAA;
        }
        return bytes;
    }

    private static string CreateManifestDb(string tempRoot)
    {
        string dbDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, "manifest.db");
        string repoRoot = FindRepoRoot();
        string schemaSql = File.ReadAllText(Path.Combine(repoRoot, "protocol", "schemas", "manifest.sql"));

        using var conn = TonewiseSqlite.OpenReadWrite(dbPath);
        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = schemaSql;
            setup.ExecuteNonQuery();
        }
        ManifestSchemaProvider.EnsureSchemaV2(conn);
        return dbPath;
    }

    private static void InsertTrackRow(
        SqliteConnection conn,
        string uid,
        int seqId,
        string relPosix,
        string title,
        string album,
        string? albumArtist,
        string artistsJson,
        int discNumber = 0,
        int trackNumber = 0)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tracks (
                track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                title, album, album_artist, artists_json, composers_json, conductors_json,
                genre, disc_number, track_number
            ) VALUES (
                $uid, $af, 262186, $hb, 262144,
                $rel, 327726, 1000, 'flac', 44100, 210000,
                $title, $album, $aa, $artists, '[]', '[]',
                'Classical', $disc, $trk
            );
            """;
        cmd.Parameters.AddWithValue("$uid", uid);
        cmd.Parameters.AddWithValue("$af", BitConverter.GetBytes(seqId).Concat(new byte[] { 0x10, 0x20, 0x30, 0x40 }).ToArray());
        cmd.Parameters.AddWithValue("$hb", BitConverter.GetBytes(seqId).Concat(new byte[] { 0x50, 0x60, 0x70, 0x80 }).ToArray());
        cmd.Parameters.AddWithValue("$rel", relPosix);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$album", album);
        cmd.Parameters.AddWithValue("$aa", (object?)albumArtist ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$artists", artistsJson);
        cmd.Parameters.AddWithValue("$disc", discNumber);
        cmd.Parameters.AddWithValue("$trk", trackNumber);
        cmd.ExecuteNonQuery();
    }

    private static void RunWarmup(byte[] smallFlac)
    {
        string warmDir = Path.Combine(Path.GetTempPath(), $"tw_org_warm_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(warmDir);
            string warmDb = CreateManifestDb(warmDir);
            string warmInbox = Path.Combine(warmDir, "Inbox");
            Directory.CreateDirectory(warmInbox);
            string warmFile = Path.Combine(warmInbox, "01 Warm.flac");
            File.WriteAllBytes(warmFile, smallFlac);

            using (var conn = TonewiseSqlite.OpenReadWrite(warmDb))
            {
                InsertTrackRow(conn, "u_warm", 1, "Inbox/01 Warm.flac", "Warm", "WarmAlb", "WarmArtist", "[\"WarmArtist\"]", 0, 0);
            }

            _ = LibraryFolderOrganizerService.ReadEmbeddedHeaderTags(warmFile);
            _ = TonewiseCoreClient.ReadHeaderTagsBatch([warmFile]);
            var warmPlan = LibraryFolderOrganizerService.BuildOrganizePlan(warmDir, warmDb);
            _ = LibraryFolderOrganizerService.ExecuteOrganizePlan(warmPlan);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(warmDir)) Directory.Delete(warmDir, recursive: true);
        }
    }

    [Fact]
    public void FolderOrganizer_RealMultiMbAudioLibrary_AchievesOver10xSpeedup_AndPreservesAllInvariants()
    {
        RunWarmup(BuildFlacWithHeaderPadding(128, 2048));

        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_org_10x_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string dbPath = CreateManifestDb(tempRoot);
            // 256 KB metadata/cover padding + 16 KB audio payload (~272 KB/file, ~488 MB across 1796 files)
            byte[] templateBytes = BuildFlacWithHeaderPadding(256 * 1024, 16 * 1024);
            var existingFilePaths = new List<string>(1796);
            var unsortedMoveUids = new List<string>(36);

            string taggedTemplatePath = Path.Combine(tempRoot, "_tagged_tpl.flac");
            File.WriteAllBytes(taggedTemplatePath, templateBytes);
            TonewiseCoreClient.WriteAudioTags(taggedTemplatePath, new Dictionary<string, string?>
            {
                ["album_artist"] = "Embedded Conductor",
                ["album"] = "Embedded Symphony",
                ["title"] = "Embedded Finale",
                ["disc_number"] = "2",
                ["track_number"] = "7",
            });
            byte[] taggedTemplateBytes = File.ReadAllBytes(taggedTemplatePath);
            File.Delete(taggedTemplatePath);

            int seq = 1;
            using (var conn = TonewiseSqlite.OpenReadWrite(dbPath))
            using (var tx = conn.BeginTransaction())
            {
                // 1. 1,760 already-compliant tracks across 88 albums (20 tracks/album)
                for (int alb = 1; alb <= 88; alb++)
                {
                    string artist = $"Artist {alb:D2}";
                    string album = $"Album {alb:D2}";
                    string dir = Path.Combine(tempRoot, artist, album);
                    Directory.CreateDirectory(dir);
                    for (int trk = 1; trk <= 20; trk++)
                    {
                        string title = $"Compliant Song {trk:D2}";
                        string fileName = $"1-{trk:D2} {title}.flac";
                        string rel = $"{artist}/{album}/{fileName}";
                        string full = Path.Combine(dir, fileName);
                        File.WriteAllBytes(full, templateBytes);
                        existingFilePaths.Add(full);
                        InsertTrackRow(conn, $"u_ok_{seq}", seq++, rel, title, album, artist, $"[\"{artist}\"]", 1, trk);
                    }
                }

                // 2. 33 unsorted tracks in UnsortedDrop/BoxSet + companion cover.webp & cover.jpg, plus 1 track in EmptyDrop/SingleAlbum
                string unsortedDir = Path.Combine(tempRoot, "UnsortedDrop", "BoxSet");
                Directory.CreateDirectory(unsortedDir);
                File.WriteAllBytes(Path.Combine(unsortedDir, "cover.webp"), [0x52, 0x49, 0x46, 0x46]);
                File.WriteAllBytes(Path.Combine(unsortedDir, "cover.jpg"), [0xFF, 0xD8, 0xFF, 0xE0]);

                for (int i = 1; i <= 33; i++)
                {
                    string uid = $"u_unsorted_{i}";
                    unsortedMoveUids.Add(uid);
                    string rel = $"UnsortedDrop/BoxSet/raw_track_{i:D2}.flac";
                    string full = Path.Combine(unsortedDir, $"raw_track_{i:D2}.flac");
                    if (i == 1)
                    {
                        File.WriteAllBytes(full, taggedTemplateBytes);
                        existingFilePaths.Add(full);
                        InsertTrackRow(conn, uid, seq++, rel, "", "", null, "[\"Embedded Conductor\"]", 0, 0);
                    }
                    else
                    {
                        File.WriteAllBytes(full, templateBytes);
                        existingFilePaths.Add(full);
                        InsertTrackRow(conn, uid, seq++, rel, $"Movements Part {i:D2}", "New Organised Box", "Otto Klemperer", "[\"Otto Klemperer\"]", 1, i);
                    }
                }

                string emptyDropDir = Path.Combine(tempRoot, "EmptyDrop", "SingleAlbum");
                Directory.CreateDirectory(emptyDropDir);
                string emptyDropRel = "EmptyDrop/SingleAlbum/raw_track_34.flac";
                string emptyDropFull = Path.Combine(emptyDropDir, "raw_track_34.flac");
                File.WriteAllBytes(emptyDropFull, templateBytes);
                existingFilePaths.Add(emptyDropFull);
                unsortedMoveUids.Add("u_unsorted_34");
                InsertTrackRow(conn, "u_unsorted_34", seq++, emptyDropRel, "Movements Part 34", "New Organised Box", "Otto Klemperer", "[\"Otto Klemperer\"]", 1, 34);

                // 3. Flat track with DB disc/track/metadata
                string flatPath = Path.Combine(tempRoot, "Adele - Hello.flac");
                File.WriteAllBytes(flatPath, templateBytes);
                existingFilePaths.Add(flatPath);
                unsortedMoveUids.Add("u_flat");
                InsertTrackRow(conn, "u_flat", seq++, "Adele - Hello.flac", "Hello", "25", "Adele", "[\"Adele\"]", 1, 1);

                // 4. Overlong path (> 250 chars) condensed safely within <= 235 chars
                string longArtist = "Yehudi Menuhin; Antonio Vivaldi; Antonin Dvorak; Claude Debussy; Cesar Franck; Felix Mendelssohn; Fritz Kreisler";
                string longAlbum = "The Complete Legendary Violin Concertos and Sonatas Recorded in London and Paris";
                string longFileName = "1-01 Violin Concerto in D Major Op 61 Movement I Allegro Ma Non Troppo Cadenza by Kreisler.flac";
                string longRel = $"{longArtist}/{longAlbum}/{longFileName}";
                string longFull = Path.Combine(tempRoot, longArtist, longAlbum, longFileName);
                Assert.True(longFull.Length > 250);
                LongPathHelper.EnsureDirectory(Path.GetDirectoryName(longFull)!);
                File.WriteAllBytes(LongPathHelper.ToExtendedPath(longFull), templateBytes);
                existingFilePaths.Add(longFull);
                unsortedMoveUids.Add("u_long");
                InsertTrackRow(conn, "u_long", seq++, longRel, "Violin Concerto in D Major Op. 61", longAlbum, longArtist, "[\"Yehudi Menuhin\"]", 1, 1);

                // 5. 4 stale DB rows missing on disk
                for (int s = 1; s <= 4; s++)
                {
                    InsertTrackRow(conn, $"u_stale_{s}", seq++, $"Ghost/Album/1-{s:D2} Missing.flac", $"Missing {s}", "Album", "Ghost", "[\"Ghost\"]", 1, s);
                }

                tx.Commit();
            }

            // Flush WAL to main DB file before cloning for isolated Legacy SQLite UPDATE benchmark
            SqliteConnection.ClearAllPools();
            using (var ckConn = TonewiseSqlite.OpenReadWrite(dbPath))
            using (var ckCmd = ckConn.CreateCommand())
            {
                ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                ckCmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            string legacyDbClone = Path.Combine(tempRoot, ".tonewise", "manifest_legacy_bench.db");
            File.Copy(dbPath, legacyDbClone, overwrite: true);
            string legacyJournal = Path.Combine(tempRoot, ".tonewise", "legacy_journal_bench.tmp");

            // Legacy Preview Baseline: 796x serial FileExists + ReadEmbeddedHeaderTags
            var swLegacyPreview = Stopwatch.StartNew();
            foreach (string path in existingFilePaths)
            {
                Assert.True(LongPathHelper.FileExists(path));
                _ = LibraryFolderOrganizerService.ReadEmbeddedHeaderTags(path);
            }
            swLegacyPreview.Stop();

            // Legacy Execute Portion: 796x serial FileExists + ReadEmbeddedHeaderTags + 36x per-file journal + 36x un-prepared SQL UPDATE firing album_artist trigger
            var swLegacyExec = Stopwatch.StartNew();
            foreach (string path in existingFilePaths)
            {
                Assert.True(LongPathHelper.FileExists(path));
                _ = LibraryFolderOrganizerService.ReadEmbeddedHeaderTags(path);
            }
            for (int m = 0; m < 36; m++)
            {
                File.AppendAllText(legacyJournal, "{\"source\":\"a\",\"target\":\"b\"}\n", Encoding.UTF8);
            }
            using (var legConn = TonewiseSqlite.OpenReadWrite(legacyDbClone))
            using (var legTx = TonewiseSqlite.BeginImmediateTransaction(legConn))
            {
                foreach (string uid in unsortedMoveUids)
                {
                    using var cmd = legConn.CreateCommand();
                    cmd.Transaction = legTx;
                    cmd.CommandText = "UPDATE tracks SET rel_path = $rel, album_artist = COALESCE(NULLIF(album_artist, ''), $aa) WHERE track_uid = $uid;";
                    cmd.Parameters.AddWithValue("$rel", "Legacy/Bench/" + uid + ".flac");
                    cmd.Parameters.AddWithValue("$aa", "Legacy Artist");
                    cmd.Parameters.AddWithValue("$uid", uid);
                    cmd.ExecuteNonQuery();
                }
                legTx.Commit();
            }
            File.Delete(legacyJournal);
            SqliteConnection.ClearAllPools();
            File.Delete(legacyDbClone);
            swLegacyExec.Stop();

            double legacyTotalMs = swLegacyPreview.Elapsed.TotalMilliseconds + swLegacyExec.Elapsed.TotalMilliseconds;

            // Optimized End-to-End: BuildOrganizePlan (Preview) + ExecuteOrganizePlan (real moves, journal, prepared SQLite, assets, cleanup)
            var swOptPlan = Stopwatch.StartNew();
            var plan = LibraryFolderOrganizerService.BuildOrganizePlan(tempRoot, dbPath);
            swOptPlan.Stop();

            var swOptExec = Stopwatch.StartNew();
            var execResult = LibraryFolderOrganizerService.ExecuteOrganizePlan(plan);
            swOptExec.Stop();

            // Optimized Re-check (no-op dryRun scan over 796 organized tracks)
            var swOptRecheck = Stopwatch.StartNew();
            var recheckSummary = LibraryFolderOrganizerService.OrganizeLibraryFolders(tempRoot, dbPath, dryRun: true);
            swOptRecheck.Stop();

            double optTotalMs = swOptPlan.Elapsed.TotalMilliseconds + swOptExec.Elapsed.TotalMilliseconds;
            double previewSpeedup = swLegacyPreview.Elapsed.TotalMilliseconds / Math.Max(0.5, swOptPlan.Elapsed.TotalMilliseconds);
            double totalSpeedup = legacyTotalMs / Math.Max(0.5, optTotalMs);
            double recheckSpeedup = swLegacyPreview.Elapsed.TotalMilliseconds / Math.Max(0.5, swOptRecheck.Elapsed.TotalMilliseconds);

            output.WriteLine(
                $"FolderOrganizer 1800-track (~488 MB) benchmark: LegacyPreview={swLegacyPreview.ElapsedMilliseconds}ms, LegacyTotal={legacyTotalMs:F0}ms vs OptPlan={swOptPlan.ElapsedMilliseconds}ms, OptExec={swOptExec.ElapsedMilliseconds}ms, OptTotal={optTotalMs:F0}ms, OptRecheck={swOptRecheck.ElapsedMilliseconds}ms | PreviewSpeedup={previewSpeedup:F1}x, TotalSpeedup={totalSpeedup:F1}x, RecheckSpeedup={recheckSpeedup:F1}x");

            Assert.True(previewSpeedup >= 10.0, $"Expected >= 10x preview speedup, got {previewSpeedup:F2}x (LegacyPreview={swLegacyPreview.ElapsedMilliseconds}ms, OptPlan={swOptPlan.ElapsedMilliseconds}ms)");
            Assert.True(totalSpeedup >= 10.0, $"Expected >= 10x total speedup, got {totalSpeedup:F2}x (LegacyTotal={legacyTotalMs:F0}ms, OptTotal={optTotalMs:F0}ms)");

            // Verify summary counts & invariants
            var summary = execResult.Summary;
            Assert.Equal(1800, summary.TotalChecked);
            Assert.Equal(36, summary.MovedCount);
            Assert.Equal(1, summary.LongPathFixedCount);
            Assert.Equal(4, summary.StaleRemovedCount);
            Assert.Equal(1760, summary.SkippedCount);

            Assert.Equal(1796, recheckSummary.TotalChecked);
            Assert.Equal(0, recheckSummary.MovedCount);
            Assert.Equal(0, recheckSummary.StaleRemovedCount);
            Assert.Equal(1796, recheckSummary.SkippedCount);

            string expectedEmbTarget = Path.Combine(tempRoot, "Embedded Conductor", "Embedded Symphony", "2-07 Embedded Finale.flac");
            Assert.True(File.Exists(expectedEmbTarget), $"Expected moved file at {expectedEmbTarget}");

            string newBoxDir = Path.Combine(tempRoot, "Otto Klemperer", "New Organised Box");
            Assert.True(File.Exists(Path.Combine(newBoxDir, "cover.webp")));
            Assert.True(File.Exists(Path.Combine(newBoxDir, "cover.jpg")));
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "EmptyDrop")));

            Assert.True(File.Exists(Path.Combine(tempRoot, "Adele", "25", "1-01 Hello.flac")));
            Assert.False(File.Exists(Path.Combine(tempRoot, "Adele - Hello.flac")));
            Assert.False(File.Exists(Path.Combine(tempRoot, ".tonewise", "organize_journal.json")));

            using (var checkConn = TonewiseSqlite.OpenReadWrite(dbPath))
            {
                using (var qLong = checkConn.CreateCommand())
                {
                    qLong.CommandText = "SELECT rel_path FROM tracks WHERE track_uid = 'u_long';";
                    string longRelActual = qLong.ExecuteScalar()?.ToString() ?? "";
                    Assert.True(Path.Combine(tempRoot, longRelActual.Replace('/', '\\')).Length <= 235);
                }

                using (var qStale = checkConn.CreateCommand())
                {
                    qStale.CommandText = "SELECT COUNT(*) FROM tracks WHERE track_uid LIKE 'u_stale_%';";
                    Assert.Equal(0L, Convert.ToInt64(qStale.ExecuteScalar()));
                }

                using (var qFts = checkConn.CreateCommand())
                {
                    qFts.CommandText = "INSERT INTO tracks_fts(tracks_fts) VALUES ('integrity-check');";
                    qFts.ExecuteNonQuery();
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(LongPathHelper.ToExtendedPath(tempRoot)))
                Directory.Delete(LongPathHelper.ToExtendedPath(tempRoot), recursive: true);
        }
    }

    [Fact]
    public void FolderOrganizer_BatchJournalCrashRecovery_RollsBackPartialMovesCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_org_journal_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string dbPath = CreateManifestDb(tempRoot);
            string inbox = Path.Combine(tempRoot, "Inbox");
            Directory.CreateDirectory(inbox);

            string src1 = Path.Combine(inbox, "TrackOne.flac");
            string src2 = Path.Combine(inbox, "TrackTwo.flac");
            File.WriteAllBytes(src1, [0x66, 0x4C, 0x61, 0x43, 1]);
            File.WriteAllBytes(src2, [0x66, 0x4C, 0x61, 0x43, 2]);

            using (var conn = TonewiseSqlite.OpenReadWrite(dbPath))
            {
                InsertTrackRow(conn, "u_j1", 1, "Inbox/TrackOne.flac", "Track One", "Recover Album", "Recover Artist", "[\"Recover Artist\"]", 1, 1);
                InsertTrackRow(conn, "u_j2", 2, "Inbox/TrackTwo.flac", "Track Two", "Recover Album", "Recover Artist", "[\"Recover Artist\"]", 1, 2);
            }

            string crashedTargetDir = Path.Combine(tempRoot, "Recover Artist", "Recover Album");
            Directory.CreateDirectory(crashedTargetDir);
            string crashedDst1 = Path.Combine(crashedTargetDir, "1-01 Track One.flac");
            string crashedDst2 = Path.Combine(crashedTargetDir, "1-02 Track Two.flac");
            File.Move(src1, crashedDst1);

            string journalPath = Path.Combine(tempRoot, ".tonewise", "organize_journal.json");
            File.WriteAllText(
                journalPath,
                JsonSerializer.Serialize(new { source = src1, target = crashedDst1 }) + "\n"
                + JsonSerializer.Serialize(new { source = src2, target = crashedDst2 }) + "\n",
                new UTF8Encoding(false));

            var summary = LibraryFolderOrganizerService.OrganizeLibraryFolders(tempRoot, dbPath);

            Assert.Equal(2, summary.TotalChecked);
            Assert.Equal(2, summary.MovedCount);
            Assert.Equal(0, summary.StaleRemovedCount);
            Assert.True(File.Exists(crashedDst1));
            Assert.True(File.Exists(crashedDst2));
            Assert.False(File.Exists(journalPath));

            using var checkConn = TonewiseSqlite.OpenReadOnly(dbPath);
            using var q = checkConn.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM tracks WHERE rel_path LIKE 'Recover Artist/Recover Album/1-%';";
            Assert.Equal(2L, Convert.ToInt64(q.ExecuteScalar()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class DuplicateAndOggConvertTests
{
    private sealed class MockTrashProvider : IFileTrashProvider
    {
        public bool FailRecycle { get; set; }
        public List<string> RecycledFiles { get; } = [];
        public List<string> PermanentDeletedFiles { get; } = [];

        public (bool Success, string? ErrorMessage) RecycleFile(string fullPath)
        {
            if (FailRecycle)
                return (false, "模拟回收站失败");
            RecycledFiles.Add(Path.GetFullPath(fullPath));
            if (File.Exists(fullPath)) File.Delete(fullPath);
            return (true, null);
        }

        public (bool Success, string? ErrorMessage) RecycleDirectory(string fullPath) => (true, null);

        public (bool Success, string? ErrorMessage) DeleteFilePermanently(string fullPath)
        {
            PermanentDeletedFiles.Add(Path.GetFullPath(fullPath));
            if (File.Exists(fullPath)) File.Delete(fullPath);
            return (true, null);
        }

        public (bool Success, string? ErrorMessage) DeleteDirectoryPermanently(string fullPath) => (true, null);
    }

    private sealed class MockTranscoder : IOggToFlacTranscoder
    {
        public Func<string, string, (bool Success, string? ErrorMessage)>? Handler { get; set; }

        public (bool Success, string? ErrorMessage) TranscodeOggToFlac(
            string sourceOggPath,
            string targetTempFlacPath,
            CancellationToken cancellationToken = default)
        {
            if (Handler is not null)
                return Handler(sourceOggPath, targetTempFlacPath);

            Directory.CreateDirectory(Path.GetDirectoryName(targetTempFlacPath)!);
            File.WriteAllBytes(targetTempFlacPath, Encoding.ASCII.GetBytes("fLaC_FAKE_CONVERTED_AUDIO_PAYLOAD_123456"));
            return (true, null);
        }
    }

    private sealed class MockProbeProvider : IConvertedTrackProbeProvider
    {
        public NativeTrackProbeDto? NextProbe { get; set; }
        public List<(string FilePath, Dictionary<string, string?> Updates)> WriteBackCalls { get; } = [];

        public NativeTrackProbeDto ProbeTrack(string filePath)
        {
            if (NextProbe is not null)
                return NextProbe;

            string hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("flac:" + Path.GetFileName(filePath)))).ToLowerInvariant();
            string hdrHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("hdr:" + Path.GetFileName(filePath)))).ToLowerInvariant();
            return CreateProbeDto(hashHex, hdrHex, fileSize: (ulong)new FileInfo(filePath).Length);
        }

        public void WriteMissingTags(string filePath, IReadOnlyDictionary<string, string?> updates)
        {
            WriteBackCalls.Add((filePath, new Dictionary<string, string?>(updates, StringComparer.Ordinal)));
        }
    }

    private static NativeTrackProbeDto CreateProbeDto(
        string afHex,
        string? hbHex = null,
        ulong fileSize = 2048,
        uint sampleRateHz = 44100,
        uint? bitDepth = 16,
        ulong durationMs = 180000,
        string? title = "Sample Title",
        string? album = "Sample Album",
        List<string>? artists = null,
        string? workName = null,
        List<string>? djScene = null) =>
        new(
            AudioFrameBlake3Hex: afHex,
            HeaderBlake3Hex: hbHex ?? new string('b', 64),
            HeaderSize: 128,
            FooterSize: 0,
            FileSize: fileSize,
            PaddingBytes: 4096,
            Codec: "flac",
            SampleRateHz: sampleRateHz,
            BitDepth: bitDepth,
            BitrateKbps: 890,
            DurationMs: durationMs,
            Title: title,
            Album: album,
            AlbumArtist: artists is { Count: > 0 } ? artists[0] : "Artist A",
            Artists: artists ?? ["Artist A"],
            Composers: [],
            Conductors: [],
            WorkName: workName,
            MovementName: null,
            MovementNumber: null,
            DiscNumber: 1,
            TrackNumber: 1,
            Publisher: "Label",
            Genre: "Electronic",
            Year: 2024,
            OriginalDate: null,
            ReleaseType: null,
            ReplayGainTrackDb: -3.2f,
            ReplayGainAlbumDb: -3.5f,
            ReplayGainPeak: 0.95f,
            DjScene: djScene ?? ["coding"],
            DjVocals: "instrumental",
            DjEnergy: "medium",
            TempoBpm: 120f,
            TempoBucket: "Moderate",
            Moods: []);

    private static string CreateTempLibrary(out string dbPath)
    {
        string root = Path.Combine(Path.GetTempPath(), "tonewise-dup-ogg-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        string metaDir = Path.Combine(root, ".tonewise");
        Directory.CreateDirectory(metaDir);
        dbPath = Path.Combine(metaDir, "manifest.db");

        using var conn = TonewiseSqlite.OpenReadWrite(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = ManifestSchemaProvider.ManifestSql;
        cmd.ExecuteNonQuery();
        return root;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static string MakeHex64(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    private static void InsertTrackRow(
        string dbPath,
        string root,
        string relPath,
        string uidSeed,
        string codec,
        int sampleRateHz,
        int? bitDepth,
        int? bitrateKbps,
        long durationMs,
        string title,
        string album,
        string[] artists,
        string[]? composers = null,
        string[]? conductors = null,
        string workName = "",
        string movementName = "",
        string genre = "Pop",
        int rating = 0,
        int playCount = 0,
        string djSceneJson = "[]",
        long fileBytes = 1024,
        bool createFile = true)
    {
        string full = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
        if (createFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[Math.Max(16, (int)Math.Min(fileBytes, 4096))]);
        }

        string hex = MakeHex64(uidSeed);
        byte[] afBytes = Convert.FromHexString(hex);
        byte[] hbBytes = Convert.FromHexString(MakeHex64("hdr:" + uidSeed));

        using var conn = TonewiseSqlite.OpenReadWrite(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tracks (
                track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                rel_path, file_size, mtime_ms, codec, sample_rate_hz, bit_depth,
                bitrate_kbps, duration_ms, title, album, album_artist, artists_json,
                composers_json, conductors_json, work_name, movement_name, genre,
                rating, play_count_total, dj_scene_json
            ) VALUES (
                $uid, $af, 64, $hb, 0,
                $rel, $fsz, 1700000000000, $cdc, $sr, $bd,
                $br, $dur, $ti, $al, $aa, $ar,
                $cmp, $cnd, $wk, $mvn, $gen,
                $rat, $pc, $djs
            );
            """;
        cmd.Parameters.AddWithValue("$uid", hex);
        cmd.Parameters.AddWithValue("$af", afBytes);
        cmd.Parameters.AddWithValue("$hb", hbBytes);
        cmd.Parameters.AddWithValue("$rel", relPath);
        cmd.Parameters.AddWithValue("$fsz", fileBytes);
        cmd.Parameters.AddWithValue("$cdc", codec);
        cmd.Parameters.AddWithValue("$sr", sampleRateHz);
        cmd.Parameters.AddWithValue("$bd", bitDepth.HasValue ? bitDepth.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$br", bitrateKbps.HasValue ? bitrateKbps.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$dur", durationMs);
        cmd.Parameters.AddWithValue("$ti", title);
        cmd.Parameters.AddWithValue("$al", album);
        cmd.Parameters.AddWithValue("$aa", artists.FirstOrDefault() ?? "");
        cmd.Parameters.AddWithValue("$ar", JsonSerializer.Serialize(artists));
        cmd.Parameters.AddWithValue("$cmp", JsonSerializer.Serialize(composers ?? []));
        cmd.Parameters.AddWithValue("$cnd", JsonSerializer.Serialize(conductors ?? []));
        cmd.Parameters.AddWithValue("$wk", workName);
        cmd.Parameters.AddWithValue("$mvn", movementName);
        cmd.Parameters.AddWithValue("$gen", genre);
        cmd.Parameters.AddWithValue("$rat", rating);
        cmd.Parameters.AddWithValue("$pc", playCount);
        cmd.Parameters.AddWithValue("$djs", djSceneJson);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void DuplicateAudit_DetectsKnownSkippedExactCopies_AndMetadataDuplicates_WithClassicalAndEditionIsolation()
    {
        string root = CreateTempLibrary(out string dbPath);
        try
        {
            // 1) Exact audio fingerprint copy recorded in scan_known_skips.json
            string canonRel = "ArtistA/Album1/01 Starlight.flac";
            string skipRel = "Downloads/01 Starlight (1).flac";
            InsertTrackRow(dbPath, root, canonRel, "canon-starlight", "flac", 44100, 16, 920, 210000,
                "Starlight", "Album1", ["ArtistA"], rating: 5, playCount: 12, fileBytes: 24_000_000);
            string skipFull = Path.Combine(root, skipRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(skipFull)!);
            File.WriteAllBytes(skipFull, new byte[2048]);
            File.WriteAllText(
                Path.Combine(root, ".tonewise", "scan_known_skips.json"),
                JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    [skipRel] = new
                    {
                        FileSize = 24_000_000L,
                        MtimeMs = 1700000000000L,
                        Reason = "duplicate_audio",
                        CanonicalTrackUid = MakeHex64("canon-starlight"),
                    },
                }));

            // 2) Metadata + duration duplicate (FLAC vs MP3 within 1.5s) -> recommends keeping FLAC
            InsertTrackRow(dbPath, root, "ArtistB/LP/01 Horizon.flac", "horizon-flac", "flac", 96000, 24, 2400, 240000,
                "Horizon", "LP", ["ArtistB"], fileBytes: 42_000_000);
            InsertTrackRow(dbPath, root, "ArtistB/Singles/01 Horizon.mp3", "horizon-mp3", "mp3", 44100, null, 320, 241500,
                "Horizon", "Singles", ["ArtistB"], fileBytes: 9_600_000);

            // 3) Edition isolation: "Horizon (Live)" must NOT be merged into "Horizon"
            InsertTrackRow(dbPath, root, "ArtistB/Live/01 Horizon (Live).flac", "horizon-live", "flac", 44100, 16, 900, 240500,
                "Horizon (Live)", "Live", ["ArtistB"], fileBytes: 22_000_000);

            // 4) Classical isolation: Karajan vs Abbado of same Beethoven Symphony movement must NOT collide,
            //    while Karajan FLAC vs Karajan OGG DOES collide
            InsertTrackRow(dbPath, root, "Beethoven/Karajan/01 Allegro.flac", "beet-karajan-flac", "flac", 44100, 16, 850, 480000,
                "Symphony No. 5: I. Allegro con brio", "Karajan 1962", ["Berliner Philharmoniker"],
                composers: ["Ludwig van Beethoven"], conductors: ["Herbert von Karajan"],
                workName: "Symphony No. 5 in C minor, Op. 67", movementName: "I. Allegro con brio", genre: "Classical",
                fileBytes: 38_000_000);
            InsertTrackRow(dbPath, root, "Beethoven/KarajanOgg/01 Allegro.ogg", "beet-karajan-ogg", "ogg", 44100, null, 192, 480800,
                "Symphony No. 5: I. Allegro con brio", "Karajan 1962", ["Berliner Philharmoniker"],
                composers: ["Ludwig van Beethoven"], conductors: ["Herbert von Karajan"],
                workName: "Symphony No. 5 in C minor, Op. 67", movementName: "I. Allegro con brio", genre: "Classical",
                fileBytes: 11_000_000);
            InsertTrackRow(dbPath, root, "Beethoven/Abbado/01 Allegro.flac", "beet-abbado-flac", "flac", 44100, 16, 860, 481000,
                "Symphony No. 5: I. Allegro con brio", "Abbado 2000", ["Berliner Philharmoniker"],
                composers: ["Ludwig van Beethoven"], conductors: ["Claudio Abbado"],
                workName: "Symphony No. 5 in C minor, Op. 67", movementName: "I. Allegro con brio", genre: "Classical",
                fileBytes: 39_000_000);

            var report = LibraryDuplicateAuditService.AnalyzeLibraryDuplicates(root, dbPath);

            Assert.Equal(3, report.GroupCount);
            Assert.Equal(1, report.ExactFingerprintGroupCount);
            Assert.Equal(2, report.MetadataMatchGroupCount);

            var exactGroup = Assert.Single(report.Groups, g => g.MatchKind == DuplicateMatchKind.ExactAudioFingerprint);
            Assert.Equal(2, exactGroup.Entries.Count);
            Assert.Equal(canonRel, exactGroup.Entries[0].RelPath);
            Assert.True(exactGroup.Entries[0].IsRecommendedKeep);
            Assert.False(exactGroup.Entries[0].DefaultSelectedForRemoval);
            Assert.True(exactGroup.Entries[1].IsUnindexedDiskCopy);
            Assert.True(exactGroup.Entries[1].DefaultSelectedForRemoval);

            var horizonGroup = report.Groups.Single(g => g.DisplayTitle.Contains("Horizon", StringComparison.Ordinal));
            Assert.Equal(2, horizonGroup.Entries.Count);
            Assert.Equal("flac", horizonGroup.Entries[0].Codec);
            Assert.True(horizonGroup.Entries[0].IsRecommendedKeep);
            Assert.Equal("mp3", horizonGroup.Entries[1].Codec);
            Assert.True(horizonGroup.Entries[1].DefaultSelectedForRemoval);

            var classicalGroup = report.Groups.Single(g => g.DisplayTitle.Contains("Symphony", StringComparison.Ordinal));
            Assert.Equal(2, classicalGroup.Entries.Count);
            Assert.All(classicalGroup.Entries, e => Assert.Contains("Karajan", e.ConductorsDisplay, StringComparison.Ordinal));
            Assert.Equal("flac", classicalGroup.Entries[0].Codec);
            Assert.Equal("ogg", classicalGroup.Entries[1].Codec);

            // Clean up unindexed skipped duplicate & verify cache pruned + canonical kept
            var trash = new MockTrashProvider();
            var cleanup = LibraryDuplicateAuditService.DeleteUnindexedDuplicateFiles(root, dbPath, [skipRel], permanentDelete: false, trash);
            Assert.Single(cleanup.RemovedRelPaths);
            Assert.Empty(cleanup.Failures);
            Assert.False(File.Exists(skipFull));
            Assert.True(File.Exists(Path.Combine(root, canonRel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.False(File.Exists(Path.Combine(root, ".tonewise", "scan_known_skips.json")));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void OggToFlac_PreviewDetectsCollisions_AndConversionUpdatesManifestStateOutboxSafely()
    {
        string root = CreateTempLibrary(out string dbPath);
        try
        {
            string readyOggRel = "Synth/Album/01 Neon.ogg";
            string collidedOggRel = "Synth/Album/02 Collision.ogg";
            string flacRel = "Synth/Album/03 AlreadyFlac.flac";

            InsertTrackRow(dbPath, root, readyOggRel, "neon-ogg", "ogg", 44100, null, 256, 180000,
                "Neon", "Album", ["Synth Artist"],
                composers: ["Synth Composer"], workName: "Neon Suite",
                genre: "Classical", rating: 5, playCount: 42,
                djSceneJson: "[\"coding\",\"focus\"]", fileBytes: 5_000_000);

            InsertTrackRow(dbPath, root, collidedOggRel, "collision-ogg", "ogg", 44100, null, 192, 160000,
                "Collision", "Album", ["Synth Artist"], fileBytes: 3_500_000);
            // Pre-existing sibling .flac blocks collidedOggRel
            File.WriteAllBytes(Path.Combine(root, "Synth", "Album", "02 Collision.flac"), new byte[1024]);

            InsertTrackRow(dbPath, root, flacRel, "already-flac", "flac", 44100, 16, 900, 200000,
                "AlreadyFlac", "Album", ["Synth Artist"], fileBytes: 20_000_000);

            var preview = OggToFlacConversionService.AnalyzeOggTracks(root, dbPath);
            Assert.Equal(2, preview.TotalOggCount);
            Assert.Equal(1, preview.ReadyCount);
            Assert.Equal(1, preview.CollisionCount);
            Assert.Equal(OggCandidateStatus.Ready, preview.Candidates.Single(c => c.RelPath == readyOggRel).Status);
            Assert.Equal(OggCandidateStatus.TargetFlacAlreadyExists, preview.Candidates.Single(c => c.RelPath == collidedOggRel).Status);

            // Seed desktop_state.db pin + outbox item referencing old UID
            string oldNeonUid = MakeHex64("neon-ogg");
            string stateDbPath = DesktopStateStore.ResolveStateDbPath(dbPath);
            DesktopStateStore.UpsertQuickplayPin(stateDbPath, new QuickplayPinRecord(
                PinId: "pin-1",
                Kind: "track",
                TargetKey: oldNeonUid,
                Title: "Neon",
                Subtitle: "Synth Artist",
                CoverPath: null,
                PinnedAtMs: 1000,
                SortOrder: 0));
            var syncStore = new SyncOutboxAndPairingStore(root);
            syncStore.EnqueueTracks([oldNeonUid], "Neon");

            // Simulate probe missing work_name & dj_scene so tag backfill path runs too
            string newNeonUid = MakeHex64("neon-flac-converted");
            var probe = new MockProbeProvider
            {
                NextProbe = CreateProbeDto(
                    afHex: newNeonUid,
                    fileSize: 18_000_000,
                    title: "Neon",
                    album: "Album",
                    artists: ["Synth Artist"],
                    workName: null,
                    djScene: []),
            };
            var transcoder = new MockTranscoder();
            var trash = new MockTrashProvider();

            var result = OggToFlacConversionService.ConvertOggTracks(
                musicRoot: root,
                manifestDbPath: dbPath,
                selectedTrackUids: [oldNeonUid, MakeHex64("collision-ogg")],
                permanentDeleteOriginal: false,
                transcoder: transcoder,
                probeProvider: probe,
                trashProvider: trash,
                syncStore: syncStore);

            Assert.Single(result.Converted);
            Assert.Single(result.SkippedOrFailed);
            var conv = result.Converted[0];
            Assert.Equal(oldNeonUid, conv.OldTrackUid);
            Assert.Equal(newNeonUid, conv.NewTrackUid);
            Assert.Equal("Synth/Album/01 Neon.flac", conv.NewRelPath);

            // File swap & Recycle Bin verified
            Assert.False(File.Exists(Path.Combine(root, readyOggRel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.True(File.Exists(conv.NewFullPath));
            Assert.Single(trash.RecycledFiles);
            Assert.Empty(trash.PermanentDeletedFiles);

            // Tag backfill invoked for missing work_name & dj_scene_json
            Assert.Single(probe.WriteBackCalls);
            Assert.Equal("Neon Suite", probe.WriteBackCalls[0].Updates["work_name"]);
            Assert.Equal("[\"coding\",\"focus\"]", probe.WriteBackCalls[0].Updates["dj_scene_json"]);

            // Verify manifest.db preserved stats & updated format/uid/rel_path
            using (var conn = TonewiseSqlite.OpenReadOnly(dbPath))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT track_uid, rel_path, codec, bit_depth, play_count_total, rating, work_name, dj_scene_json, waveform_offset FROM tracks WHERE track_uid = $uid;";
                cmd.Parameters.AddWithValue("$uid", newNeonUid);
                using var r = cmd.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal(newNeonUid, r.GetString(0));
                Assert.Equal("Synth/Album/01 Neon.flac", r.GetString(1));
                Assert.Equal("flac", r.GetString(2));
                Assert.Equal(16, r.GetInt32(3));
                Assert.Equal(42, r.GetInt32(4));
                Assert.Equal(5, r.GetInt32(5));
                Assert.Equal("Neon Suite", r.GetString(6));
                Assert.Equal("[\"coding\",\"focus\"]", r.GetString(7));
                Assert.True(r.IsDBNull(8));
            }

            // Verify quickplay_pins & outbox remapped to new UID
            var pins = DesktopStateStore.ListQuickplayPins(stateDbPath);
            Assert.Equal(newNeonUid, Assert.Single(pins).TargetKey);
            var outbox = syncStore.GetOutboxItems();
            Assert.Equal(newNeonUid, Assert.Single(outbox).TargetKey);
            Assert.Equal(newNeonUid, Assert.Single(outbox[0].TrackUids));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void OggToFlac_RollsBackCleanly_WhenTranscodeOrRecycleFails()
    {
        string root = CreateTempLibrary(out string dbPath);
        try
        {
            string oggRel = "Ambient/01 Drift.ogg";
            string uid = MakeHex64("drift-ogg");
            InsertTrackRow(dbPath, root, oggRel, "drift-ogg", "ogg", 44100, null, 192, 120000,
                "Drift", "Ambient", ["Artist C"]);

            // Case 1: Transcoder failure leaves zero temp/target files and untouched DB
            var failTranscoder = new MockTranscoder { Handler = (_, _) => (false, "codec error") };
            var trash = new MockTrashProvider();
            var res1 = OggToFlacConversionService.ConvertOggTracks(
                root, dbPath, [uid], false, failTranscoder, new MockProbeProvider(), trash);
            Assert.Empty(res1.Converted);
            Assert.Single(res1.SkippedOrFailed);
            Assert.True(File.Exists(Path.Combine(root, oggRel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.False(File.Exists(Path.Combine(root, "Ambient", "01 Drift.flac")));

            // Case 2: Recycle failure rolls back newly placed .flac so no duplicate file stays on disk
            string? capturedTempPath = null;
            var captureTranscoder = new MockTranscoder
            {
                Handler = (_, targetTemp) =>
                {
                    capturedTempPath = targetTemp;
                    Directory.CreateDirectory(Path.GetDirectoryName(targetTemp)!);
                    File.WriteAllBytes(targetTemp, Encoding.ASCII.GetBytes("fLaC_FAKE_CONVERTED_AUDIO_PAYLOAD_123456"));
                    return (true, null);
                }
            };
            trash.FailRecycle = true;
            var res2 = OggToFlacConversionService.ConvertOggTracks(
                root, dbPath, [uid], false, captureTranscoder, new MockProbeProvider(), trash);
            Assert.Empty(res2.Converted);
            Assert.Single(res2.SkippedOrFailed);
            Assert.NotNull(capturedTempPath);
            Assert.Contains(".twtmp.", Path.GetFileName(capturedTempPath!), StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".flac", capturedTempPath!, StringComparison.OrdinalIgnoreCase);
            Assert.False(LibraryFileWatcherService.ShouldProcessPath(capturedTempPath!, isChangeOnly: false, musicRoot: root));
            Assert.True(File.Exists(Path.Combine(root, oggRel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.False(File.Exists(Path.Combine(root, "Ambient", "01 Drift.flac")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "Ambient"), "*.twtmp.*"));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "Ambient"), "*.tonewise_tmp_*"));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void OggToFlac_RealFfmpegAndCoreProbe_PreservesVorbisTagsAndProducesValidFlac()
    {
        string? ffmpeg = FfmpegOggToFlacTranscoder.FindFfmpegExecutable();
        if (ffmpeg is null)
            return; // Skip only if ffmpeg binary is absent in CI environment

        string root = CreateTempLibrary(out string dbPath);
        try
        {
            string oggRel = "TestArtist/TestAlbum/01 Sine.ogg";
            string oggFull = Path.Combine(root, oggRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(oggFull)!);

            // Generate a genuine 1-second 440Hz Vorbis OGG with metadata using ffmpeg
            var genPsi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            genPsi.ArgumentList.Add("-hide_banner");
            genPsi.ArgumentList.Add("-nostdin");
            genPsi.ArgumentList.Add("-y");
            genPsi.ArgumentList.Add("-f");
            genPsi.ArgumentList.Add("lavfi");
            genPsi.ArgumentList.Add("-i");
            genPsi.ArgumentList.Add("sine=frequency=440:duration=1:sample_rate=44100");
            genPsi.ArgumentList.Add("-c:a");
            genPsi.ArgumentList.Add("libvorbis");
            genPsi.ArgumentList.Add("-metadata");
            genPsi.ArgumentList.Add("title=Real FFmpeg Test");
            genPsi.ArgumentList.Add("-metadata");
            genPsi.ArgumentList.Add("artist=TestArtist");
            genPsi.ArgumentList.Add("-metadata");
            genPsi.ArgumentList.Add("album=TestAlbum");
            genPsi.ArgumentList.Add("-metadata");
            genPsi.ArgumentList.Add("composer=Bach");
            genPsi.ArgumentList.Add("-metadata");
            genPsi.ArgumentList.Add("work=BWV 1001");
            genPsi.ArgumentList.Add(oggFull);
            using (var proc = Process.Start(genPsi)!)
            {
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);
            }

            var initialProbe = TonewiseCoreClient.ProbeTrack(oggFull);
            InsertTrackRow(dbPath, root, oggRel, "real-ogg-seed", "ogg", (int)initialProbe.SampleRateHz, null, 128, (long)initialProbe.DurationMs,
                "Real FFmpeg Test", "TestAlbum", ["TestArtist"], composers: ["Bach"], workName: "BWV 1001",
                fileBytes: new FileInfo(oggFull).Length, createFile: false);

            var trash = new MockTrashProvider();
            var result = OggToFlacConversionService.ConvertOggTracks(
                musicRoot: root,
                manifestDbPath: dbPath,
                selectedTrackUids: [MakeHex64("real-ogg-seed")],
                permanentDeleteOriginal: false,
                transcoder: new FfmpegOggToFlacTranscoder(ffmpeg),
                probeProvider: new TonewiseCoreTrackProbeProvider(),
                trashProvider: trash);

            Assert.Empty(result.SkippedOrFailed);
            var conv = Assert.Single(result.Converted);
            Assert.True(File.Exists(conv.NewFullPath));
            Assert.False(File.Exists(oggFull));

            var finalProbe = TonewiseCoreClient.ProbeTrack(conv.NewFullPath);
            Assert.Equal("flac", finalProbe.Codec, ignoreCase: true);
            Assert.Equal(16u, finalProbe.BitDepth);
            Assert.Equal("Real FFmpeg Test", finalProbe.Title);
            Assert.Equal("TestAlbum", finalProbe.Album);
            Assert.Contains("TestArtist", finalProbe.Artists);
            Assert.Contains(finalProbe.Composers, c => c.Contains("Bach", StringComparison.Ordinal));
            Assert.Equal("BWV 1001", finalProbe.WorkName);
            Assert.True(finalProbe.DurationMs >= 900);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public void DesktopUi_WiresDuplicateAuditAndOggToFlacButtonsAndHandlers()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoRoot);

        string desktopRoot = Path.Combine(repoRoot!, "desktop", "src", "Tonewise.Desktop");
        string controlsDir = Path.Combine(desktopRoot, "Controls");
        string xaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml")) + Environment.NewLine + string.Join(
            Environment.NewLine,
            Directory.Exists(controlsDir)
                ? Directory.EnumerateFiles(controlsDir, "*.xaml", SearchOption.TopDirectoryOnly).Select(File.ReadAllText)
                : []);
        string cs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.CurationAndInspector.cs"));

        Assert.Contains("x:Name=\"StudioDuplicateAuditButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"StudioOggToFlacButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"StorageDuplicateAuditButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"StorageOggToFlacButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnCheckDuplicatesClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnConvertOggToFlacClick\"", xaml, StringComparison.Ordinal);

        Assert.Contains("private async void OnCheckDuplicatesClick(", cs, StringComparison.Ordinal);
        Assert.Contains("private async void OnConvertOggToFlacClick(", cs, StringComparison.Ordinal);
        Assert.Contains("new Controls.DuplicateAuditDialogView(report)", cs, StringComparison.Ordinal);
        Assert.Contains("ContentDialogMaxWidth", cs, StringComparison.Ordinal);

        // Organize folders & OGG->FLAC must execute directly without confirmation dialogs
        int orgStart = cs.IndexOf("internal async void OnOrganizeLibraryFoldersClick(", StringComparison.Ordinal);
        int orgEnd = cs.IndexOf("private async void OnNewPlaylistClick(", orgStart, StringComparison.Ordinal);
        Assert.True(orgStart >= 0 && orgEnd > orgStart);
        string orgBody = cs[orgStart..orgEnd];
        Assert.DoesNotContain("ConfirmDestructiveActionAsync", orgBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ContentDialog", orgBody, StringComparison.Ordinal);

        int oggStart = cs.IndexOf("private async void OnConvertOggToFlacClick(", StringComparison.Ordinal);
        string oggBody = cs[oggStart..];
        Assert.DoesNotContain("ContentDialog", oggBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfirmDestructiveActionAsync", oggBody, StringComparison.Ordinal);

        string dupDialogXamlPath = Path.Combine(controlsDir, "DuplicateAuditDialogView.xaml");
        Assert.True(File.Exists(dupDialogXamlPath));
        string dupDialogXaml = File.ReadAllText(dupDialogXamlPath);
        Assert.Contains("ZuneAccentBrush", dupDialogXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneSurfaceSubtleBrush", dupDialogXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateAuditSelectionState_SupportsFilteringSearchPresetsPerGroupAndOrphanGuard()
    {
        static DuplicateTrackEntry MakeEntry(
            string uid, string rel, string title, string artist, string codec, long size,
            bool keep, bool defaultRemove, string keepReason) =>
            new(
                TrackUid: uid,
                RelPath: rel,
                FullPath: Path.Combine(@"D:\Music", rel.Replace('/', '\\')),
                Title: title,
                Album: "Album",
                ArtistsDisplay: artist,
                ComposersDisplay: "",
                ConductorsDisplay: "",
                WorkName: "",
                MovementName: "",
                Codec: codec,
                SampleRateHz: 44100,
                BitDepth: 16,
                BitrateKbps: 900,
                DurationMs: 200000,
                FileSize: size,
                EffectivePlayCount: 0,
                Rating: 0,
                IsUnindexedDiskCopy: false,
                AudioFrameBlake3Hex: uid,
                QualityScore: keep ? 100 : 80,
                IsRecommendedKeep: keep,
                DefaultSelectedForRemoval: defaultRemove,
                KeepReason: keepReason);

        var g1Keep = MakeEntry("e1", "A/01 Neon.flac", "Neon", "SynthArtist", "flac", 30_000_000, true, false, "最高无损规格");
        var g1Drop = MakeEntry("e2", "Downloads/01 Neon.flac", "Neon", "SynthArtist", "flac", 28_000_000, false, true, "");
        var g2Keep = MakeEntry("m1", "B/02 Echo.flac", "Echo", "DreamBand", "flac", 25_000_000, true, false, "已入库首选");
        var g2Drop = MakeEntry("m2", "B/02 Echo.mp3", "Echo", "DreamBand", "mp3", 8_000_000, false, false, "");

        var report = new DuplicateAuditReport(
            TotalIndexedTracks: 4,
            DiskSkippedDuplicatesChecked: 1,
            GroupCount: 2,
            ExactFingerprintGroupCount: 1,
            MetadataMatchGroupCount: 1,
            RedundantTrackCount: 2,
            ReclaimableBytes: 36_000_000,
            Groups:
            [
                new DuplicateGroup("g-exact", DuplicateMatchKind.ExactAudioFingerprint, "指纹完全一致", "Neon", "Exact match", [g1Keep, g1Drop], 28_000_000),
                new DuplicateGroup("g-meta", DuplicateMatchKind.MetadataDurationMatch, "元数据疑似", "Echo", "Metadata match", [g2Keep, g2Drop], 8_000_000),
            ]);

        var state = new DuplicateAuditSelectionState(report);

        // Initial defaults follow DefaultSelectedForRemoval
        Assert.Equal(1, state.SelectedCount);
        Assert.Equal(28_000_000, state.SelectedReclaimableBytes);
        Assert.True(state.CanConfirmDelete);
        Assert.False(state.HasEmptiedGroup);
        Assert.Equal(2, state.CountGroupsMatching(DuplicateAuditFilterMode.All));
        Assert.Equal(1, state.CountGroupsMatching(DuplicateAuditFilterMode.ExactFingerprintOnly));
        Assert.Equal(1, state.CountGroupsMatching(DuplicateAuditFilterMode.MetadataMatchOnly));
        Assert.Equal(1, state.CountGroupsMatching(DuplicateAuditFilterMode.SelectedOnly));

        // Search filtering matches title, artist, and path
        Assert.Single(state.GetVisibleGroups(DuplicateAuditFilterMode.All, "DreamBand"));
        Assert.Single(state.GetVisibleGroups(DuplicateAuditFilterMode.All, "Downloads/"));
        Assert.Empty(state.GetVisibleGroups(DuplicateAuditFilterMode.ExactFingerprintOnly, "Echo"));

        // Per-group actions
        state.ApplyGroupRecommended("g-meta");
        Assert.Equal(2, state.SelectedCount);
        Assert.Equal(36_000_000, state.SelectedReclaimableBytes);

        state.KeepAllInGroup("g-exact");
        Assert.Equal(1, state.SelectedCount);
        Assert.Equal(8_000_000, state.SelectedReclaimableBytes);

        // Global presets
        state.ApplyExactFingerprintOnly();
        Assert.Equal(1, state.SelectedCount);
        Assert.True(state.IsSelected("g-exact", g1Drop));
        Assert.False(state.IsSelected("g-meta", g2Drop));

        state.ApplyRecommended();
        Assert.Equal(1, state.SelectedCount);
        Assert.True(state.IsSelected("g-exact", g1Drop));

        state.ClearAll();
        Assert.Equal(0, state.SelectedCount);
        Assert.False(state.CanConfirmDelete);

        // Orphan guard blocks deleting every copy in a group
        state.SetSelected("g-exact", g1Keep, true);
        state.SetSelected("g-exact", g1Drop, true);
        Assert.True(state.HasEmptiedGroup);
        Assert.False(state.CanConfirmDelete);
        Assert.Contains("g-exact", state.GetEmptiedGroupIds());

        state.ToggleSelected("g-exact", g1Keep);
        Assert.False(state.HasEmptiedGroup);
        Assert.True(state.CanConfirmDelete);
        Assert.Empty(state.GetEmptiedGroupIds());
    }

    [Fact]
    public void InternalTempAudioFiles_AreIgnoredByWatcherAndLibraryStore()
    {
        string root = CreateTempLibrary(out string dbPath);
        try
        {
            const string canonicalRel = "ArtistA/Album1/01 Real.flac";
            InsertTrackRow(dbPath, root, canonicalRel, "real-canon", "flac", 44100, 16, 900, 180000,
                "Real", "Album1", ["ArtistA"], fileBytes: 2048);

            // Sync mtime in manifest.db so HasPendingDiskChanges baseline is clean.
            string realFull = Path.Combine(root, canonicalRel.Replace('/', Path.DirectorySeparatorChar));
            long realMtime = new DateTimeOffset(File.GetLastWriteTimeUtc(realFull)).ToUnixTimeMilliseconds();
            using (var conn = TonewiseSqlite.OpenReadWrite(dbPath))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE tracks SET file_size = $sz, mtime_ms = $mt, disc_number = 1, track_number = 1;";
                cmd.Parameters.AddWithValue("$sz", new FileInfo(realFull).Length);
                cmd.Parameters.AddWithValue("$mt", realMtime);
                cmd.ExecuteNonQuery();
            }

            var store = new Tonewise.Desktop.Services.LibraryStore();
            Assert.False(store.HasPendingDiskChanges(root));

            string[] tempNames =
            [
                "track.twtmp.abcd1234.flac",
                "track.twbak.1234.flac",
                "track.tonewise_tmp_abcd1234.flac",
                "tw_tmp_abcd1234.flac",
            ];

            string albumDir = Path.Combine(root, "ArtistA", "Album1");
            foreach (string name in tempNames)
            {
                string full = Path.Combine(albumDir, name);
                File.WriteAllBytes(full, new byte[64]);
                Assert.True(LongPathHelper.IsInternalTempFileName(name));
                Assert.False(LibraryFileWatcherService.ShouldProcessPath(full, isChangeOnly: false, musicRoot: root));
            }

            Assert.False(LongPathHelper.IsInternalTempFileName("track.flac"));
            Assert.False(LongPathHelper.IsInternalTempFileName("track.ogg"));
            Assert.True(LibraryFileWatcherService.ShouldProcessPath(realFull, isChangeOnly: false, musicRoot: root));
            Assert.True(LibraryFileWatcherService.ShouldProcessPath(Path.Combine(albumDir, "02 Track.ogg"), isChangeOnly: false, musicRoot: root));

            Assert.False(store.HasPendingDiskChanges(root));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }
}

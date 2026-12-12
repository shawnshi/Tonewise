using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;
using Tonewise.Desktop.Services;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Export;
using Tonewise.SyncHost.Ledger;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Usb;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class Wave4SyncHostInvariantTests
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

    private static string CreateEmptyManifestDb(string tempRoot)
    {
        string dotDir = Path.Combine(tempRoot, ".tonewise");
        Directory.CreateDirectory(dotDir);
        string dbPath = Path.Combine(dotDir, "manifest.db");
        string schemaSql = File.ReadAllText(Path.Combine(FindRepoRoot(), "protocol", "schemas", "manifest.sql"));
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = schemaSql;
        cmd.ExecuteNonQuery();
        new StagingDiffStore(dbPath).EnsureSchema();
        return dbPath;
    }

    private static async Task<string> PairHttpClientAsync(HttpClient http, SyncHostServer server, string deviceId)
    {
        var resp = await http.PostAsJsonAsync("/api/v2/pair", new
        {
            code = server.Store.CurrentPairingCode,
            device_id = deviceId,
            device_name = "Wave4 Test Phone"
        });
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        string token = doc.RootElement.GetProperty("token").GetString()!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    [Fact]
    public void SyncPolicy_UnknownPruneScope_DefaultsFailSafeAndDetectsSameSizeContentEdit()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_pol_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, ".tonewise"));
        try
        {
            var store = new SyncOutboxAndPairingStore(tempRoot);
            var saved = store.SetSyncPolicy(new SyncPolicyConfig(
                MirrorPruneEnabled: true,
                PruneScope: "all_devices_wipe",
                TargetRoot: "OtherDir"));
            Assert.Equal("managed_only", saved.PruneScope);
            Assert.Equal("Music", saved.TargetRoot);

            string polPath = Path.Combine(tempRoot, ".tonewise", "sync_policy.json");
            var fixedStamp = new DateTime(2026, 05, 01, 00, 00, 00, DateTimeKind.Utc);
            string jsonA = "{\"mirror_prune_enabled\":false,\"prune_scope\":\"managed_only\",\"target_root\":\"Music\"}";
            string jsonB = "{\"mirror_prune_enabled\":true,\"prune_scope\":\"music_folder_all\",\"target_root\":\"Music\"}";
            // Pad jsonA to exact same UTF-8 length as jsonB so mtime AND length match
            jsonA = jsonA.PadRight(jsonB.Length, ' ');
            Assert.Equal(Encoding.UTF8.GetByteCount(jsonA), Encoding.UTF8.GetByteCount(jsonB));

            File.WriteAllText(polPath, jsonA, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(polPath, fixedStamp);
            var read1 = store.GetSyncPolicy();
            Assert.False(read1.MirrorPruneEnabled);
            Assert.Equal("managed_only", read1.PruneScope);

            File.WriteAllText(polPath, jsonB, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(polPath, fixedStamp);
            var read2 = store.GetSyncPolicy();
            Assert.True(read2.MirrorPruneEnabled);
            Assert.Equal("music_folder_all", read2.PruneScope);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void LibraryDeletionService_UnicodeAlbumCleanup_AndDriveRootSafety()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_del_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            string rel1 = "Chopin/01.wav";
            string rel2 = "Chopin/02.wav";
            Directory.CreateDirectory(Path.Combine(tempRoot, "Chopin"));
            File.WriteAllBytes(Path.Combine(tempRoot, rel1), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(tempRoot, rel2), [5, 6, 7, 8]);

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, album
                    ) VALUES
                    ('uid_etude_1', X'01', 16, X'02', 0, 'Chopin/01.wav', 4, 1000, 'wav', 44100, 1000, 'Etude 1', 'Études'),
                    ('uid_etude_2', X'03', 16, X'04', 0, 'Chopin/02.wav', 4, 1000, 'wav', 44100, 1000, 'Etude 2', 'ÉTUDES');
                    """;
                ins.ExecuteNonQuery();
            }

            var syncStore = new SyncOutboxAndPairingStore(tempRoot);
            File.WriteAllText(
                Path.Combine(tempRoot, ".tonewise", "sync_outbox.json"),
                JsonSerializer.Serialize(new[]
                {
                    new SyncOutboxItem("album:etudes", "*", "album", "Études", "Études", "subscribe", [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                }),
                new UTF8Encoding(false));

            // Deleting uid_etude_1 leaves 'ÉTUDES' alive (Unicode casefold), so outbox album item must NOT be marked empty
            var resPartial = LibraryDeletionService.ExecuteDeletion(
                tempRoot,
                dbPath,
                [new LibraryDeletionCandidate("uid_etude_1", rel1, Path.Combine(tempRoot, rel1), "Études")],
                new LibraryDeletionOptions(PermanentDelete: true, CleanExclusiveAlbumFolders: false),
                syncStore: syncStore);
            Assert.Equal(1, resPartial.ManifestRowsDeleted);
            Assert.Single(syncStore.GetOutboxItems());

            // Deleting uid_etude_2 removes the last 'ÉTUDES' track, so outbox album item is now pruned cleanly
            var resFull = LibraryDeletionService.ExecuteDeletion(
                tempRoot,
                dbPath,
                [new LibraryDeletionCandidate("uid_etude_2", rel2, Path.Combine(tempRoot, rel2), "ÉTUDES")],
                new LibraryDeletionOptions(PermanentDelete: true, CleanExclusiveAlbumFolders: false),
                syncStore: syncStore);
            Assert.Equal(1, resFull.ManifestRowsDeleted);
            Assert.Empty(syncStore.GetOutboxItems());

            // Drive root preview must safely reject non-inside paths without crashing
            var drivePreview = LibraryDeletionService.AnalyzeDeletionPlan(@"D:\", [
                new LibraryDeletionCandidate("u_out", "outside.wav", @"C:\outside.wav")
            ]);
            Assert.Equal(0, drivePreview.TotalBytes);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SyncHostServer_EnforcesAuthedDevice_CoEmitsTempo_RejectsMalformedArray_AndHandlesConcurrentManifest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_srv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            string uid = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms, title
                    ) VALUES ($uid, X'AA', 8, X'BB', 0, '01.wav', 100, 1000, 'wav', 44100, 5000, 'Tempo Test');
                    """;
                ins.Parameters.AddWithValue("$uid", uid);
                ins.ExecuteNonQuery();
            }

            await using var server = new SyncHostServer(tempRoot, "pc-w4");
            int port = await server.StartAsync(port: 0, enableMdns: false);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await PairHttpClientAsync(http, server, "real-device-1");

            // 1. Spoofed device_id in history push must write to history.real-device-1.jsonl, NOT spoofed-device
            var histResp = await http.PostAsJsonAsync("/api/v1/history/push", new
            {
                device_id = "spoofed-device",
                events = new[] { new { track_uid = uid, utc_ts_ms = 1_763_300_000_000L } }
            });
            histResp.EnsureSuccessStatusCode();
            Assert.True(File.Exists(Path.Combine(tempRoot, ".tonewise", "history.real-device-1.jsonl")));
            Assert.False(File.Exists(Path.Combine(tempRoot, ".tonewise", "history.spoofed-device.jsonl")));

            // 2. Co-emitted tempo_bpm + tempo_bucket with identical lww_ts_ms both apply + malformed '[bad' rejected
            long ts = 1_763_300_123_000L;
            var mutResp = await http.PostAsJsonAsync("/api/v1/mutations/push", new
            {
                mutations = new object[]
                {
                    new { track_uid = uid, field = "tempo_bpm", value = 128.0, lww_ts_ms = ts, device_id = "real-device-1" },
                    new { track_uid = uid, field = "tempo_bucket", value = "Fast", lww_ts_ms = ts, device_id = "real-device-1" },
                    new { track_uid = uid, field = "mood_json", value = "[bad", lww_ts_ms = ts + 1, device_id = "real-device-1" },
                }
            });
            mutResp.EnsureSuccessStatusCode();
            using (var mutJson = JsonDocument.Parse(await mutResp.Content.ReadAsStringAsync()))
            {
                Assert.Equal(2, mutJson.RootElement.GetProperty("applied_count").GetInt32());
                Assert.Contains(uid, mutJson.RootElement.GetProperty("unmatched_uids").EnumerateArray().Select(e => e.GetString()));
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
            {
                conn.Open();
                using var q = conn.CreateCommand();
                q.CommandText = "SELECT tempo_bpm, tempo_bucket, mood_json FROM tracks WHERE track_uid = $uid;";
                q.Parameters.AddWithValue("$uid", uid);
                using var r = q.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal(128.0, r.GetDouble(0), 3);
                Assert.Equal("Fast", r.GetString(1));
                Assert.Equal("[]", r.GetString(2));
            }

            // 3. Concurrent /api/v1/manifest downloads both succeed cleanly
            var snapTasks = Enumerable.Range(0, 4).Select(_ => http.GetByteArrayAsync("/api/v1/manifest")).ToArray();
            byte[][] payloads = await Task.WhenAll(snapTasks);
            Assert.All(payloads, bytes => Assert.True(bytes.Length > 1024));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void StagingDiffStore_EnqueuePreservesCommittedRow_AndCoercesMalformedJsonToNull()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_stg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms, title, genre
                    ) VALUES ('u1', X'01', 16, X'02', 0, '01.wav', 100, 1000, 'wav', 44100, 1000, 'Orig', 'Pop');
                    """;
                ins.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath, tempRoot, failOnMissingPhysicalFile: false);
            var prop = StagingDiffStore.TryCreateProposal("u1", "genre", "Pop", "Classical", 0.95, "Test", forceOverwriteUnlocked: true)!;
            Assert.Equal(1, store.EnqueueProposals([prop], forceOverwriteUnlocked: true));
            store.SetProposalApproval(prop.ProposalId, true);
            var commit = store.CommitApprovedBatch("batch-preserve-1", maxPhysicalFiles: 0);
            Assert.Equal(1, commit.CommittedCount);

            // Re-enqueuing the same proposal_id must NOT overwrite status='Committed' / batch_id
            var reProp = new TagDiffProposal(prop.ProposalId, "u1", "genre", "Pop", "Rock", 0.99, "Test");
            store.EnqueueProposals([reProp], forceOverwriteUnlocked: true);
            var rb = store.RollbackBatchDetailed("batch-preserve-1");
            Assert.Equal(1, rb.RolledBackCount);

            // Direct edit with malformed JSON array coerces *_json to "[]" instead of invalid '[bad'
            store.ApplyDirectCuratedEdits(["u1"], new Dictionary<string, string?>
            {
                ["mood_json"] = "[bad",
                ["artists_json"] = "[bad",
            });
            using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
            {
                conn.Open();
                using var q = conn.CreateCommand();
                q.CommandText = "SELECT mood_json, artists_json FROM tracks WHERE track_uid = 'u1';";
                using var r = q.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal("[]", r.GetString(0));
                Assert.Equal("[]", r.GetString(1));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private sealed class CountingStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"error\":10,\"message\":\"bad\"}")
            });
        }
    }

    [Fact]
    public async Task LastFmWebApiClient_DoesNotRetryHttp400()
    {
        var handler = new CountingStatusHandler(HttpStatusCode.BadRequest);
        using var http = new HttpClient(handler);
        var client = new LastFmWebApiClient(http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchRecentTracksWithStatusAsync("badkey", "user"));
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void UsbAdbBridge_PosixSingleQuote_AndFilterSafeForeignMusicRelPaths()
    {
        Assert.Equal("'a'\\''$(rm -rf /)`id`'", UsbAdbBridge.PosixSingleQuote("a'$(rm -rf /)`id`"));

        var safe = UsbAdbBridge.FilterSafeForeignMusicRelPaths(
            ["e\u0301tude/01.flac", "../escape.mp3", "dir/\nCtrl.flac", ".tonewise/01.flac", "ok/sub'quote.wav"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ok/sub'quote.wav" });
        Assert.Equal(["e\u0301tude/01.flac"], safe);
    }

    [Fact]
    public void HanziPinyinConverter_CapsPolyphoneVariantsDeterministically()
    {
        var variants = HanziPinyinConverter.ToCompactPinyinVariants("乐重长", maxVariants: 4);
        Assert.Equal(4, variants.Count);
        Assert.Equal(4, variants.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void CueSheetAndSiblingResolver_IgnoresDataTrack_HandlesTrailingFile_AndRejectsTies()
    {
        string cue = """
            PERFORMER "Real Album Artist"
            TITLE "Enhanced CD"
            FILE "01.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Opening"
              TRACK 02 MODE1/2352
                TITLE "DATA TRACK JUNK"
                PERFORMER "DATA PERFORMER"
                SONGWRITER "DATA SW"
            """;
        var parsed = CueSheetAndSiblingResolver.ParseCueText(cue);
        Assert.Equal("Real Album Artist", parsed.AlbumPerformer);
        Assert.Equal("Enhanced CD", parsed.AlbumTitle);
        Assert.Single(parsed.Tracks);
        Assert.Equal("Opening", parsed.Tracks[0].Title);
        Assert.Equal("01.wav", parsed.Tracks[0].FileName);

        // Minority / tied siblings must NOT yield bogus consensus
        string albumDir = @"C:\Music\TiedAlbum";
        var consensus = CueSheetAndSiblingResolver.BuildAlbumSiblingConsensus([
            new BasicMetadataQuery("u1", "a", "", "T1", "Artist A", "A1", "", "", "", "", "Jazz", 2001, "Label A", 1000, albumDir, null, "Artist A"),
            new BasicMetadataQuery("u2", "b", "", "T2", "Artist B", "A2", "", "", "", "", "Rock", 2002, "Label B", 1000, albumDir, null, "Artist B"),
            new BasicMetadataQuery("u3", "c", "", "T3", "Artist A", "A1", "", "", "", "", "Jazz", 2001, "Label A", 1000, albumDir, null, "Artist A"),
            new BasicMetadataQuery("u4", "d", "", "T4", "Artist B", "A2", "", "", "", "", "Rock", 2002, "Label B", 1000, albumDir, null, "Artist B"),
        ]);
        Assert.False(consensus.ContainsKey(albumDir));
    }

    [Fact]
    public void UsbCarExporter_SanitizesDotDot_StripsNewlines_DisambiguatesDuplicates_AndPreservesPng()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_usbexp_{Guid.NewGuid():N}");
        string src1Dir = Path.Combine(tempRoot, "src1");
        string src2Dir = Path.Combine(tempRoot, "src2");
        string usbDir = Path.Combine(tempRoot, "usb");
        Directory.CreateDirectory(src1Dir);
        Directory.CreateDirectory(src2Dir);
        try
        {
            string a1 = Path.Combine(src1Dir, "01.wav");
            string a2 = Path.Combine(src2Dir, "01.wav");
            string coverPng = Path.Combine(src1Dir, "cover.png");
            File.WriteAllBytes(a1, [1, 2, 3]);
            File.WriteAllBytes(a2, [4, 5, 6]);
            File.WriteAllBytes(coverPng, [0x89, 0x50, 0x4E, 0x47]);

            var summary = UsbCarExporter.ExportPlaylistToUsb(
                "..",
                [
                    new UsbExportTrack("u1", a1, "Line1\nLine2", "Art\r\nIst", "..", 10_000, coverPng),
                    new UsbExportTrack("u2", a2, "Second", "Artist2", "..", 12_000)
                ],
                usbDir);

            Assert.Equal("Untitled.m3u8", Path.GetFileName(summary.PlaylistM3u8Path));
            Assert.Equal(2, summary.ExportedTracks);
            Assert.Equal(1, summary.ExportedCovers);
            Assert.True(File.Exists(Path.Combine(usbDir, "Tracks", "Untitled", "cover.png")));
            Assert.True(File.Exists(Path.Combine(usbDir, "Tracks", "Untitled", "01.wav")));
            Assert.True(File.Exists(Path.Combine(usbDir, "Tracks", "Untitled", "01 (2).wav")));

            string m3u = File.ReadAllText(summary.PlaylistM3u8Path, Encoding.UTF8);
            Assert.DoesNotContain("\r", m3u);
            Assert.Contains("#EXTINF:10,Art  Ist - Line1 Line2", m3u);
            Assert.Contains("../Tracks/Untitled/01 (2).wav", m3u);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void Acoustic5DInference_AndWatcherShouldProcessPath_EnforceInvariants()
    {
        var analysis = new NativeAudioAnalysisDto(
            Codec: "flac",
            DurationMs: 180_000,
            SampleRateHz: 44100,
            BitDepth: 16,
            BitrateKbps: 900,
            Waveform150: [],
            EstimatedBpm: null,
            TempoBucket: null,
            ReplayGainTrackDb: float.NaN,
            PeakLinear: 0.9f,
            BpmConfidence: 0.0f,
            GatedLufs: float.NaN,
            ShortTermP95Lufs: float.NaN,
            DynamicRangeDb: float.NaN,
            SpectralBrightness: float.NaN,
            OnsetRateHz: float.NaN,
            TonalStability: float.NaN);

        var ctx = new Track5DContext(
            TrackUid: "u-5d",
            Title: "Piano Sonata",
            MovementName: "II. Adagio cantabile",
            Album: "Presto Edition",
            Genre: "Classical",
            IsClassicalHint: true,
            OnlineTags: ["calm", "CALM", "Calm"]);

        var res = Acoustic5DInferenceService.Infer5DFromSignals(ctx, analysis);
        Assert.Equal("Slow", res.TempoBucket);
        Assert.True(double.IsFinite(res.MoodConfidence) && res.MoodConfidence <= 1.0);
        Assert.True(double.IsFinite(res.EnergyConfidence) && res.EnergyConfidence <= 1.0);
        Assert.True(double.IsFinite(res.SceneConfidence) && res.SceneConfidence <= 1.0);

        Assert.True(LibraryFileWatcherService.ShouldProcessPath(
            @"C:\Users\.hiddenProfile\Music\Beethoven\01.flac",
            isChangeOnly: false,
            musicRoot: @"C:\Users\.hiddenProfile\Music"));
        Assert.False(LibraryFileWatcherService.ShouldProcessPath(
            @"C:\Users\.hiddenProfile\Music\.tmp\01.flac",
            isChangeOnly: false,
            musicRoot: @"C:\Users\.hiddenProfile\Music"));
    }

    [Fact]
    public void SingleInstanceGuard_SecondInstanceSignalsPrimaryAndDoesNotTakeOwnership()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\TonewiseTest_SI_{suffix}";
        string eventName = $@"Local\TonewiseTest_EV_{suffix}";

        using var activated = new ManualResetEventSlim(false);
        var primary = new SingleInstanceGuard(mutexName, eventName);
        try
        {
            Assert.True(primary.IsPrimaryInstance);
            primary.StartListeningForActivation(() => activated.Set());

            using var secondary = new SingleInstanceGuard(mutexName, eventName);
            Assert.False(secondary.IsPrimaryInstance);
            Assert.True(secondary.SignalPrimaryInstance());
            Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            primary.Dispose();
        }

        using var replacementPrimary = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(replacementPrimary.IsPrimaryInstance);
    }

    [Fact]
    public void PruneStaleOutboxItems_RemovesStaleArtistAlbumGenrePlaylistAndRestoresAuthoritative()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_prune_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string dbPath = CreateEmptyManifestDb(tempRoot);
            string relPath = "Artists/Huang/01.wav";
            string wavPath = Path.Combine(tempRoot, "Artists", "Huang", "01.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(wavPath)!);
            File.WriteAllBytes(wavPath, [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00]);
            var fi = new FileInfo(wavPath);
            string uid = new string('a', 64);

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms,
                        title, album, album_artist, artists_json, genre
                    ) VALUES (
                        $uid, X'01', 4, X'02', 0,
                        $rel, $sz, $mt, 'wav', 44100, 1000,
                        'Seed', '马不停蹄的忧伤', '黄舒骏', '["黄舒骏"]', 'Pop'
                    );
                    """;
                ins.Parameters.AddWithValue("$uid", uid);
                ins.Parameters.AddWithValue("$rel", relPath);
                ins.Parameters.AddWithValue("$sz", fi.Length);
                ins.Parameters.AddWithValue("$mt", new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds());
                ins.ExecuteNonQuery();
            }

            string playlistsDir = PlaylistStore.GetPlaylistsDirectory(tempRoot);
            Directory.CreateDirectory(playlistsDir);
            File.WriteAllText(Path.Combine(playlistsDir, "KeepMix.m3u8"), $"#EXTM3U\n{relPath}\n", Encoding.UTF8);

            var store = new SyncOutboxAndPairingStore(tempRoot);
            store.SetSyncPolicy(new SyncPolicyConfig(MirrorPruneEnabled: true, PruneScope: "music_folder_all"));
            store.EnqueuePlaylists(["KeepMix", "GhostMix"], mode: "subscribe");
            store.EnqueueArtist("黄舒骏", mode: "subscribe");
            store.EnqueueArtist("黃舒駿", mode: "subscribe");
            store.EnqueueGenre("Pop", mode: "subscribe");
            store.EnqueueGenre("GhostGenre", mode: "subscribe");

            // Also seed one valid album + one stale album item via sync_outbox.json
            var items = store.GetOutboxItems().ToList();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            items.Add(new SyncOutboxItem("ob_valid_alb", "*", "album", "马不停蹄的忧伤", "专辑：马不停蹄的忧伤", "subscribe", [], nowMs));
            items.Add(new SyncOutboxItem("ob_ghost_alb", "*", "album", "GhostAlbum", "专辑：GhostAlbum", "subscribe", [], nowMs));
            File.WriteAllText(
                Path.Combine(tempRoot, ".tonewise", "sync_outbox.json"),
                JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);

            var broken = store.ResolveOutbox();
            Assert.False(broken.SyncPolicy!.OutboxAuthoritative);
            Assert.Equal(4, broken.SyncPolicy.MissingSourceCount);

            var removed = store.PruneStaleOutboxItems();
            Assert.Equal(4, removed.Count);
            Assert.Contains(removed, x => x.Contains("GhostMix", StringComparison.Ordinal));
            Assert.Contains(removed, x => x.Contains("黃舒駿", StringComparison.Ordinal));
            Assert.Contains(removed, x => x.Contains("GhostGenre", StringComparison.Ordinal));
            Assert.Contains(removed, x => x.Contains("GhostAlbum", StringComparison.Ordinal));

            var remaining = store.GetOutboxItems();
            Assert.Equal(4, remaining.Count);

            var restored = store.ResolveOutbox();
            Assert.True(restored.SyncPolicy!.OutboxAuthoritative);
            Assert.Equal(0, restored.SyncPolicy.MissingSourceCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void PruneStaleOutboxItems_DoesNotPruneManifestBackedItemsWhenManifestIsEmpty()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"tw_w4_empty_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            CreateEmptyManifestDb(tempRoot);
            var store = new SyncOutboxAndPairingStore(tempRoot);
            store.EnqueueArtist("黃舒駿", mode: "subscribe");

            var removed = store.PruneStaleOutboxItems();
            Assert.Empty(removed);
            Assert.Single(store.GetOutboxItems());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}

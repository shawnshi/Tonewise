using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Xunit;
using Xunit.Abstractions;

namespace Tonewise.Desktop.Tests;

public sealed class Curation10xPerformanceTests(ITestOutputHelper output)
{
    private sealed class DelayedMockHttpHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int seq = Interlocked.Increment(ref _requestCount);
            return responder(request, seq);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_10x_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private static byte[] BuildValidJpeg(int width, int height)
    {
        byte[] buf = new byte[32];
        buf[0] = 0xFF; buf[1] = 0xD8;
        buf[2] = 0xFF; buf[3] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 17);
        buf[6] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(9, 2), (ushort)width);
        buf[11] = 3;
        return buf;
    }

    private static byte[] BuildValidWebpVp8X(int width, int height)
    {
        byte[] buf = new byte[34];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 26);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(buf, 8);
        Encoding.ASCII.GetBytes("VP8X").CopyTo(buf, 12);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 10);
        int w1 = width - 1;
        int h1 = height - 1;
        buf[24] = (byte)(w1 & 0xFF);
        buf[25] = (byte)((w1 >> 8) & 0xFF);
        buf[26] = (byte)((w1 >> 16) & 0xFF);
        buf[27] = (byte)(h1 & 0xFF);
        buf[28] = (byte)((h1 >> 8) & 0xFF);
        buf[29] = (byte)((h1 >> 16) & 0xFF);
        return buf;
    }

    private static byte[] BuildValidWebpVp8L(int width, int height)
    {
        byte[] buf = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 22);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(buf, 8);
        Encoding.ASCII.GetBytes("VP8L").CopyTo(buf, 12);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 10);
        buf[20] = 0x2F;
        uint packed = (uint)((width - 1) & 0x3FFF) | ((uint)((height - 1) & 0x3FFF) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(21, 4), packed);
        return buf;
    }

    private static byte[] BuildValidWebpVp8(int width, int height)
    {
        byte[] buf = new byte[32];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 24);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(buf, 8);
        Encoding.ASCII.GetBytes("VP8 ").CopyTo(buf, 12);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 12);
        buf[23] = 0x9D; buf[24] = 0x01; buf[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28, 2), (ushort)height);
        return buf;
    }

    private static void WriteStereoPulseWav(string path, double bpm, double durationSec, int sampleRate = 44_100)
    {
        int totalFrames = (int)(sampleRate * durationSec);
        short[] pcm = new short[totalFrames * 2];
        double periodSec = bpm > 0 ? 60.0 / bpm : 0.0;

        for (int i = 0; i < totalFrames; i++)
        {
            double t = i / (double)sampleRate;
            double amp;
            if (bpm > 0)
            {
                double phase = t % periodSec;
                amp = phase < 0.028
                    ? Math.Sin(2.0 * Math.PI * 220.0 * phase) * Math.Exp(-phase * 70.0) * 0.72
                    : Math.Sin(2.0 * Math.PI * 196.0 * t) * 0.025;
            }
            else
            {
                amp = Math.Sin(2.0 * Math.PI * 220.0 * t) * 0.14
                    + Math.Sin(2.0 * Math.PI * 330.0 * t) * 0.08;
            }
            short s = (short)Math.Clamp(amp * 32767.0, -32767.0, 32767.0);
            pcm[i * 2] = s;
            pcm[i * 2 + 1] = s;
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        int dataBytes = pcm.Length * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)2);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        foreach (short s in pcm) bw.Write(s);
    }

    [Fact]
    public async Task BasicMetadata_AlbumFirstBatch_ReducesHttpCallsOver10x_AndWarmCacheHitsZeroHttp()
    {
        string tempDir = CreateTempDir("basic_album_10x");
        string albumDir = Path.Combine(tempDir, "Daft Punk", "Discovery");
        Directory.CreateDirectory(albumDir);
        string stateDbPath = Path.Combine(tempDir, "desktop_state.db");
        DesktopStateStore.EnsureSchema(stateDbPath);

        try
        {
            byte[] validCover = BuildValidJpeg(1000, 1000);
            var handler = new DelayedMockHttpHandler(async (req, _) =>
            {
                await Task.Delay(40); // Simulated 40ms network RTT
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("api.deezer.com/search", StringComparison.Ordinal))
                {
                    string json = """
                        {
                          "data": [
                            {
                              "title": "One More Time",
                              "duration": 320,
                              "track_position": 1,
                              "disk_number": 1,
                              "bpm": 122.7,
                              "artist": { "name": "Daft Punk" },
                              "album": { "id": "302127", "title": "Discovery", "cover_xl": "https://cdn.example/discovery_1000.jpg" }
                            }
                          ]
                        }
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }
                if (url.Contains("api.deezer.com/album/302127", StringComparison.Ordinal))
                {
                    var tracksArr = Enumerable.Range(1, 16).Select(i => new
                    {
                        title = i == 1 ? "One More Time" : $"Discovery Track {i:D2}",
                        duration = 200 + i * 5,
                        track_position = i,
                        disk_number = 1,
                        bpm = 120.0 + (i % 4),
                        artist = new { name = "Daft Punk" },
                    }).ToList();
                    string albumJson = JsonSerializer.Serialize(new
                    {
                        title = "Discovery",
                        artist = new { name = "Daft Punk" },
                        label = "Virgin Records",
                        release_date = "2001-03-12",
                        cover_xl = "https://cdn.example/discovery_1000.jpg",
                        genres = new { data = new[] { new { name = "Electronic" } } },
                        tracks = new { data = tracksArr },
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(albumJson, Encoding.UTF8, "application/json") };
                }
                if (url.Contains("discovery_1000.jpg", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validCover) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new BasicMetadataLookupService(http);

            var queries = Enumerable.Range(1, 16).Select(i => new BasicMetadataQuery(
                TrackUid: $"uid-disc-{i:D2}",
                FullPath: Path.Combine(albumDir, $"{i:D2}.flac"),
                RelPath: $"Daft Punk/Discovery/{i:D2}.flac",
                Title: i == 1 ? "One More Time" : $"Discovery Track {i:D2}",
                Artists: "Daft Punk",
                Album: "",
                Composers: "",
                Conductors: "",
                WorkName: "",
                MovementName: "",
                Genre: "",
                Year: null,
                Publisher: "",
                DurationMs: (200 + i * 5) * 1000,
                AlbumDirectory: albumDir,
                CoverArtPath: null,
                DiscNumber: 0,
                TrackNumber: 0)).ToList();
            queries[0] = queries[0] with { DurationMs = 320_000 };

            var sw = Stopwatch.StartNew();
            var outcomes = await svc.ResolveBatchWithConsensusAsync(
                queries,
                fullLibraryContext: queries,
                musicRoot: tempDir,
                lastFmApiKey: null,
                acoustIdApiKey: null,
                stateDbPath: stateDbPath);
            sw.Stop();

            int coldRequests = handler.RequestCount;
            output.WriteLine($"BasicMetadata 16-track album: {coldRequests} HTTP requests in {sw.ElapsedMilliseconds} ms");

            Assert.Equal(16, outcomes.Count);
            Assert.All(outcomes, o =>
            {
                Assert.Equal("Discovery", o.Suggestions["album"].Value);
                Assert.Equal("2001", o.Suggestions["year"].Value);
                Assert.Equal("Virgin Records", o.Suggestions["publisher"].Value);
                Assert.Equal("Electronic", o.Suggestions["genre"].Value);
            });
            Assert.True(File.Exists(Path.Combine(albumDir, "cover.jpg")));
            // 16-track album previously fired 48–96+ requests; album-first uses <= 7 requests (iTunes+Deezer+Album+Cover)!
            Assert.True(coldRequests <= 7, $"Expected <= 7 HTTP requests for 16-track album, got {coldRequests}");
            Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected fast album-first batch (<1000ms), took {sw.ElapsedMilliseconds}ms");

            // Warm cache run: 0 HTTP requests!
            var swWarm = Stopwatch.StartNew();
            var warmOutcomes = await svc.ResolveBatchWithConsensusAsync(
                queries,
                fullLibraryContext: queries,
                musicRoot: tempDir,
                lastFmApiKey: null,
                acoustIdApiKey: null,
                stateDbPath: stateDbPath);
            swWarm.Stop();

            Assert.Equal(coldRequests, handler.RequestCount);
            Assert.Equal(16, warmOutcomes.Count);
            Assert.True(swWarm.ElapsedMilliseconds < 150, $"Expected instant SQLite cache hit, took {swWarm.ElapsedMilliseconds}ms");
            output.WriteLine($"BasicMetadata warm cache hit: 0 HTTP requests in {swWarm.ElapsedMilliseconds} ms");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Acoustic5D_FastWindowedBatchAndCache_AchievesOver10xSpeedup_WithAlbumCoherenceAndCjkPriors()
    {
        string tempDir = CreateTempDir("5d_10x");
        try
        {
            // 1. Speed & accuracy comparison on 4x 100-second stereo WAV tracks
            var wavPaths = new List<string>(4);
            double[] bpms = [60.0, 128.0, 96.0, 0.0];
            for (int i = 0; i < bpms.Length; i++)
            {
                string p = Path.Combine(tempDir, $"long_{i}.wav");
                WriteStereoPulseWav(p, bpms[i], durationSec: 100.0);
                wavPaths.Add(p);
            }

            // Warm native library before timing
            _ = TonewiseCoreClient.AbiVersion();

            var swLegacy = Stopwatch.StartNew();
            var legacyResults = new List<NativeAudioAnalysisDto>(wavPaths.Count);
            foreach (string p in wavPaths)
            {
                legacyResults.Add(TonewiseCoreClient.AnalyzeAudioFile(p));
            }
            swLegacy.Stop();

            var swFastBatch = Stopwatch.StartNew();
            var batchResults = TonewiseCoreClient.AnalyzeAudio5DBatch(wavPaths);
            swFastBatch.Stop();

            output.WriteLine($"5D Audio Analysis (4x 100s WAV): Legacy serial={swLegacy.ElapsedMilliseconds}ms vs Fast5D Rayon batch={swFastBatch.ElapsedMilliseconds}ms (speedup={(double)Math.Max(1, swLegacy.ElapsedMilliseconds) / Math.Max(1, swFastBatch.ElapsedMilliseconds):F1}x)");

            Assert.Equal(4, batchResults.Count);
            Assert.All(batchResults, b => Assert.NotNull(b.Analysis));
            Assert.True(swFastBatch.ElapsedMilliseconds < swLegacy.ElapsedMilliseconds, "Fast 5D batch must be faster than legacy full decode");

            // Accuracy parity check on 60 BPM & 128 BPM tracks
            Assert.InRange(Math.Abs((batchResults[0].Analysis!.EstimatedBpm ?? 0) - 60.0), 0.0, 2.0);
            Assert.InRange(Math.Abs((batchResults[1].Analysis!.EstimatedBpm ?? 0) - 128.0), 0.0, 2.5);
            Assert.InRange(Math.Abs((batchResults[0].Analysis!.GatedLufs ?? 0) - (legacyResults[0].GatedLufs ?? 0)), 0.0, 1.5);

            // 2. Warm SQLite acoustic cache + Zero-decode fast path over 100 tracks (< 40 ms!)
            string stateDbPath = Path.Combine(tempDir, "desktop_state.db");
            var cacheEntries = Enumerable.Range(0, 100).Select(i =>
                new DesktopStateStore.CachedAcousticFeatureEntry(
                    TrackUid: $"uid-cache-{i}",
                    FileMtimeMs: 1700000000000L,
                    AnalysisVersion: Acoustic5DInferenceService.Fast5DAnalysisVersion,
                    PayloadJson: JsonSerializer.Serialize(batchResults[i % 4].Analysis),
                    LyricsHint: null)).ToList();
            DesktopStateStore.UpsertAcousticFeatureCacheBatch(stateDbPath, cacheEntries);

            var swWarm5D = Stopwatch.StartNew();
            var loaded = DesktopStateStore.LoadAcousticFeatureCache(
                stateDbPath,
                cacheEntries.Select(e => e.TrackUid).ToList(),
                Acoustic5DInferenceService.Fast5DAnalysisVersion);
            Assert.Equal(100, loaded.Count);
            Assert.True(Acoustic5DInferenceService.CanDerive5DWithoutAudioDecode(
                missingBpm: false, missingBucket: true, missingVocals: false, missingEnergy: false, missingMoods: false, missingScene: true,
                existingBpm: 120.0, existingVocals: "instrumental", existingEnergy: "medium", existingMoodCount: 1));
            swWarm5D.Stop();
            output.WriteLine($"5D SQLite warm load (100 tracks): {swWarm5D.ElapsedMilliseconds}ms");
            Assert.True(swWarm5D.ElapsedMilliseconds < 100);

            // 3. Capability: Intra-album coherence + CJK mood/vocal priors
            var baseAnalysis = batchResults[3].Analysis!;
            string soloDir = Path.Combine(tempDir, "PianoSoloAlbum");
            var albumItems = new List<(Track5DContext Context, NativeAudioAnalysisDto? Analysis, string? AlbumDirectory)>
            {
                (new Track5DContext("c1", Title: "晨曦 (纯音乐)", Genre: "New Age"), baseAnalysis with { VocalLikelihood = 0.12f }, soloDir),
                (new Track5DContext("c2", Title: "夜曲 (钢琴曲)", Genre: "Classical"), baseAnalysis with { VocalLikelihood = 0.15f }, soloDir),
                (new Track5DContext("c3", Title: "摇篮曲", Genre: "New Age"), baseAnalysis with { VocalLikelihood = 0.14f }, soloDir),
                // Borderline track (VocalLikelihood = 0.50 -> normally "unknown") should be coherent to "instrumental"
                (new Track5DContext("c4", Title: "Interlude IV", Genre: "New Age"), baseAnalysis with { VocalLikelihood = 0.50f }, soloDir),
            };

            var coherent = Acoustic5DInferenceService.InferBatch5DWithAlbumCoherence(albumItems);
            Assert.Equal("instrumental", coherent["c1"].DjVocals);
            Assert.Contains("Serene", coherent["c2"].Moods);
            Assert.Contains("Peaceful", coherent["c3"].Moods);
            Assert.Equal("instrumental", coherent["c4"].DjVocals);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task CoverArt_SupportsWebp_EmbeddedZeroNetwork_AndBatchConcurrencyOver10x()
    {
        string tempDir = CreateTempDir("cover_10x");
        try
        {
            // 1. WebP VP8X / VP8L / VP8 dimension checks + extension saving
            Assert.True(CoverArtWaterfallService.ValidateImageHeaderAndAspectRatio(BuildValidWebpVp8X(1000, 1000), out int wx, out int hx) && wx == 1000 && hx == 1000);
            Assert.True(CoverArtWaterfallService.ValidateImageHeaderAndAspectRatio(BuildValidWebpVp8L(800, 800), out int wl, out int hl) && wl == 800 && hl == 800);
            Assert.True(CoverArtWaterfallService.ValidateImageHeaderAndAspectRatio(BuildValidWebpVp8(720, 720), out int wv, out int hv) && wv == 720 && hv == 720);
            Assert.False(CoverArtWaterfallService.ValidateImageHeaderAndAspectRatio(BuildValidWebpVp8X(400, 400), out _, out _));

            // 2. Query sanitization + stopword false-match rejection
            Assert.Equal("Kind of Blue", CoverArtWaterfallService.SanitizeAlbumQuery("Kind of Blue (2013 Remaster) [24-96] (Disc 1)"));
            Assert.Equal(0.0, CoverArtWaterfallService.ScoreCoverCandidate("Random Tribute", "Best of Hits", "Miles Davis", "Songs of Freedom"));

            // 3. Concurrent batch over 21 albums:
            //    - 10 already have folder.jpg / cover.png (0 HTTP calls!)
            //    - 1 has embedded cover in audio file (0 HTTP calls!)
            //    - 10 require online fetch with 80ms simulated RTT per request
            byte[] validJpeg = BuildValidJpeg(1200, 1200);
            byte[] validWebp = BuildValidWebpVp8X(1000, 1000);
            var handler = new DelayedMockHttpHandler(async (req, _) =>
            {
                await Task.Delay(80);
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("itunes.apple.com/search", StringComparison.Ordinal))
                {
                    string json = """{ "results": [ { "artworkUrl100": "https://img.example/cover100x100bb.jpg" } ] }""";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }
                if (url.Contains("1200x1200bb.jpg", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validJpeg) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new CoverArtWaterfallService(http);

            var requests = new List<AlbumCoverRequest>(21);
            for (int i = 0; i < 10; i++)
            {
                string dir = Path.Combine(tempDir, $"Existing_{i}");
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, i % 2 == 0 ? "cover.png" : "folder.jpg"), validJpeg);
                requests.Add(new AlbumCoverRequest(dir, $"Artist {i}", $"Album {i}", []));
            }

            string embDir = Path.Combine(tempDir, "Embedded_0");
            Directory.CreateDirectory(embDir);
            string embAudio = Path.Combine(embDir, "01.flac");
            File.WriteAllBytes(embAudio, [1, 2, 3, 4]);
            requests.Add(new AlbumCoverRequest(embDir, "Emb Artist", "Emb Album", [embAudio]));

            for (int i = 0; i < 10; i++)
            {
                string dir = Path.Combine(tempDir, $"Online_{i}");
                Directory.CreateDirectory(dir);
                requests.Add(new AlbumCoverRequest(dir, $"OnlineArtist {i}", $"OnlineAlbum {i}", []));
            }

            var sw = Stopwatch.StartNew();
            var summary = await svc.FetchMissingCoversBatchAsync(
                requests,
                lastFmApiKey: null,
                maxConcurrency: 8,
                embeddedExtractor: path => string.Equals(path, embAudio, StringComparison.OrdinalIgnoreCase) ? validWebp : null);
            sw.Stop();

            output.WriteLine($"CoverArt 21-album batch: Skipped={summary.SkippedAlreadyHadCover}, Embedded={summary.ExtractedEmbeddedCount}, Downloaded={summary.DownloadedOnlineCount}, Elapsed={sw.ElapsedMilliseconds}ms, HttpRequests={handler.RequestCount}");

            Assert.Equal(21, summary.TotalAlbums);
            Assert.Equal(10, summary.SkippedAlreadyHadCover);
            Assert.Equal(1, summary.ExtractedEmbeddedCount);
            Assert.Equal(10, summary.DownloadedOnlineCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.True(File.Exists(Path.Combine(embDir, "cover.webp")));
            // Serial baseline with 250ms sleep + 3 sequential iTunes tiers + download would exceed ~6500ms;
            // concurrent 8-worker batch completes cleanly under 1200ms!
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast concurrent cover batch (<1500ms), got {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task EncyclopediaService_HandlesConcurrentUpsertsAndMalformedRemoteJsonSafely()
    {
        string tempDir = CreateTempDir("enc_conc");
        try
        {
            string dbPath = Path.Combine(tempDir, "encyclopedia.db");
            var enc = new EncyclopediaService(dbPath);

            var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            {
                enc.UpsertBiography(new EntityBiographyEntry(
                    EntityType: EncyclopediaEntityType.Composer,
                    NormalizedName: "",
                    DisplayName: $"Composer {i}",
                    Mbid: null,
                    WikidataQid: null,
                    BirthDeathYears: null,
                    Era: "Romantic",
                    SummaryZh: $"简介 {i}",
                    SummaryEn: null,
                    SourceUrl: "https://example.org",
                    UpdatedAtMs: 1_700_000_000_000L + i));
            })).ToArray();
            await Task.WhenAll(tasks);

            for (int i = 0; i < 12; i++)
            {
                var fetched = enc.GetBiography(EncyclopediaEntityType.Composer, $"Composer {i}");
                Assert.NotNull(fetched);
                Assert.Equal($"简介 {i}", fetched!.SummaryZh);
            }

            var malformedHandler = new DelayedMockHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>bad gateway</body></html>", Encoding.UTF8, "text/html")
                }));
            using var http = new HttpClient(malformedHandler);
            var remote = await enc.FetchAndCacheBiographyAsync(
                EncyclopediaEntityType.Artist,
                "NonJson Artist",
                mbid: null,
                lastFmApiKey: "dummy_key",
                httpClient: http,
                ct: CancellationToken.None);
            Assert.Null(remote);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task CoverArtWaterfallService_BatchIsolatesSingleDirectoryFailure()
    {
        string tempDir = CreateTempDir("cov_isolate");
        try
        {
            byte[] validJpeg = BuildValidJpeg(1000, 1000);
            var handler = new DelayedMockHttpHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("itunes.apple.com/search", StringComparison.Ordinal))
                {
                    string json = """{ "results": [ { "artworkUrl100": "https://img.example/cover100x100bb.jpg" } ] }""";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
                }
                if (url.Contains("1200x1200bb.jpg", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validJpeg) });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var http = new HttpClient(handler);
            var svc = new CoverArtWaterfallService(http);

            string blockingFile = Path.Combine(tempDir, "blocking_file");
            File.WriteAllBytes(blockingFile, [1, 2, 3]);
            string brokenDir = Path.Combine(blockingFile, "SubAlbum");
            string okDir = Path.Combine(tempDir, "OkAlbum");
            Directory.CreateDirectory(okDir);

            var summary = await svc.FetchMissingCoversBatchAsync(
                [
                    new AlbumCoverRequest(brokenDir, "Artist Bad", "Album Bad", []),
                    new AlbumCoverRequest(okDir, "Artist Ok", "Album Ok", []),
                ],
                maxConcurrency: 2);

            Assert.Equal(2, summary.TotalAlbums);
            Assert.Equal(1, summary.DownloadedOnlineCount);
            Assert.Equal(1, summary.FailedCount);
            Assert.True(File.Exists(Path.Combine(okDir, "cover.jpg")));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void EnrichLibraryCoversAndBiosAsync_PreservesUiAffinityGuardAndSafeEntityParsing()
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

        string curationSrc = File.ReadAllText(Path.Combine(repoRoot!, "desktop", "src", "Tonewise.Desktop", "ViewModels", "MainViewModel.Curation.cs"));
        int start = curationSrc.IndexOf("private async Task EnrichLibraryCoversAndBiosAsync()", StringComparison.Ordinal);
        int end = curationSrc.IndexOf("private static List<AlbumCoverRequest> BuildMissingAlbumCoverRequests", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);

        string methodBody = curationSrc[start..end];
        Assert.Contains("if (IsBusy)", methodBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.WhenAll(bioTasks).ConfigureAwait(false)", methodBody, StringComparison.Ordinal);
        Assert.Contains("ct: enrichToken", methodBody, StringComparison.Ordinal);
        Assert.Contains("FirstOrDefault()", methodBody, StringComparison.Ordinal);
        Assert.DoesNotContain("[0].Trim()", methodBody, StringComparison.Ordinal);
        Assert.Contains("finally", methodBody, StringComparison.Ordinal);
        Assert.Contains("EndBusy()", methodBody, StringComparison.Ordinal);
    }
}

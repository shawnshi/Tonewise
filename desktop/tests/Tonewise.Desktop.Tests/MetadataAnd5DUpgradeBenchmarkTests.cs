using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class MetadataAnd5DUpgradeBenchmarkTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.ToString() ?? "";
            lock (RequestedUrls) RequestedUrls.Add(url);
            return Task.FromResult(responder(request));
        }
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteSyntheticPulseWav(string path, double bpm, double durationSec, int sampleRate = 22050)
    {
        int totalSamples = (int)(sampleRate * durationSec);
        short[] pcm = new short[totalSamples * 2];
        double periodSec = bpm > 0 ? 60.0 / bpm : 0.0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = i / (double)sampleRate;
            double amp;
            if (bpm > 0)
            {
                double phase = t % periodSec;
                amp = phase < 0.030
                    ? Math.Sin(2.0 * Math.PI * 110.0 * phase) * Math.Exp(-phase * 70.0) * 0.85
                    : Math.Sin(2.0 * Math.PI * 220.0 * t) * 0.01;
            }
            else
            {
                // Beatless steady ambient drone
                amp = (Math.Sin(2.0 * Math.PI * 220.0 * t) * 0.14
                       + Math.Sin(2.0 * Math.PI * 330.0 * t) * 0.09);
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
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)2); // Stereo
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        foreach (short s in pcm) bw.Write(s);
    }

    [Fact]
    public async Task L0_CueSheet_Gb18030_And_Utf8_ResolvesCreditsZeroNetwork()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string dir = CreateTempDir("cue_gb18030");
        try
        {
            string cueText = """
                REM GENRE Cantopop
                REM DATE 2005
                REM DISCNUMBER 1
                PERFORMER "陈奕迅"
                TITLE "U87"
                FILE "02 - 浮夸.flac" WAVE
                  TRACK 02 AUDIO
                    TITLE "浮夸"
                    PERFORMER "陈奕迅"
                    SONGWRITER "C.Y. Kong"
                    ISRC HKG120500002
                    INDEX 01 00:00:00
                """;
            // Write using GB18030 (legacy EAC Chinese rip)
            byte[] gbBytes = Encoding.GetEncoding(54936).GetBytes(cueText);
            File.WriteAllBytes(Path.Combine(dir, "U87.cue"), gbBytes);

            var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            using var http = new HttpClient(handler);
            var svc = new BasicMetadataLookupService(http);

            var q = new BasicMetadataQuery(
                TrackUid: "u-cue-1",
                FullPath: Path.Combine(dir, "02 - 浮夸.flac"),
                RelPath: "Unknown/Unknown/02 - 浮夸.flac",
                Title: "浮夸",
                Artists: "",
                Album: "",
                Composers: "",
                Conductors: "",
                WorkName: "",
                MovementName: "",
                Genre: "",
                Year: null,
                Publisher: "Cinepoly",
                DurationMs: 280_000,
                AlbumDirectory: dir,
                CoverArtPath: "cover.jpg");

            var outcome = await svc.ResolveMissingMetadataDetailedAsync(q);
            Assert.Empty(handler.RequestedUrls); // Zero network calls!
            Assert.Equal("U87", outcome.Suggestions["album"].Value);
            Assert.True(outcome.Suggestions["album"].Confidence >= 0.94);
            Assert.Equal("2005", outcome.Suggestions["year"].Value);
            Assert.Equal("1", outcome.Suggestions["disc_number"].Value);
            Assert.Equal("2", outcome.Suggestions["track_number"].Value);
            var artists = JsonSerializer.Deserialize<List<string>>(outcome.Suggestions["artists_json"].Value)!;
            Assert.Contains("陈奕迅", artists);
            var composers = JsonSerializer.Deserialize<List<string>>(outcome.Suggestions["composers_json"].Value)!;
            Assert.Contains("C.Y. Kong", composers);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task L0_AlbumSiblingConsensus_FillsMissingTrackZeroNetwork_AndSkipsGenericFolders()
    {
        string albumDir = CreateTempDir("sib_album");
        string genericDir = Path.Combine(CreateTempDir("sib_gen"), "Downloads");
        Directory.CreateDirectory(genericDir);
        try
        {
            var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            using var http = new HttpClient(handler);
            var svc = new BasicMetadataLookupService(http);

            var fullLib = new List<BasicMetadataQuery>
            {
                new("t1", "", "Miles Davis/Kind of Blue/01.flac", "So What", "Miles Davis", "Kind of Blue", "", "", "", "", "Jazz", 1959, "Columbia", 562_000, albumDir, "cover.jpg"),
                new("t2", "", "Miles Davis/Kind of Blue/02.flac", "Freddie Freeloader", "Miles Davis", "Kind of Blue", "", "", "", "", "Jazz", 1959, "Columbia", 586_000, albumDir, "cover.jpg"),
                new("t3", "", "Miles Davis/Kind of Blue/03.flac", "Blue in Green", "Miles Davis", "Kind of Blue", "", "", "", "", "Jazz", 1959, "Columbia", 337_000, albumDir, "cover.jpg"),
                new("t4", "", "Miles Davis/Kind of Blue/04.flac", "All Blues", "", "", "", "", "", "", "", null, "", 693_000, albumDir, "cover.jpg"),
                // Generic folder should NOT trigger sibling consensus
                new("g1", "", "Downloads/a.flac", "Track A", "Artist A", "Album A", "", "", "", "", "Pop", 2020, "Pub A", 200_000, genericDir, "cover.jpg"),
                new("g2", "", "Downloads/b.flac", "Track B", "Artist A", "Album A", "", "", "", "", "Pop", 2020, "Pub A", 200_000, genericDir, "cover.jpg"),
                new("g3", "", "Downloads/c.flac", "Track C", "", "", "", "", "", "", "", null, "", 200_000, genericDir, "cover.jpg"),
            };

            var consensus = CueSheetAndSiblingResolver.BuildAlbumSiblingConsensus(fullLib);
            Assert.True(consensus.ContainsKey(albumDir));
            Assert.False(consensus.ContainsKey(genericDir));

            var outcomes = await svc.ResolveBatchWithConsensusAsync([fullLib[3]], fullLib);
            Assert.Single(outcomes);
            Assert.Empty(handler.RequestedUrls);
            var sug = outcomes[0].Suggestions;
            Assert.Equal("Kind of Blue", sug["album"].Value);
            Assert.Equal("1959", sug["year"].Value);
            Assert.Equal("Jazz", sug["genre"].Value);
            Assert.Equal("Columbia", sug["publisher"].Value);
            Assert.True(sug["album"].Confidence >= 0.88);
            Assert.Contains("local:sibling_consensus", sug["album"].SourceTag);
        }
        finally
        {
            if (Directory.Exists(albumDir)) Directory.Delete(albumDir, recursive: true);
            string? genParent = Directory.GetParent(genericDir)?.FullName;
            if (genParent is not null && Directory.Exists(genParent)) Directory.Delete(genParent, recursive: true);
        }
    }

    [Fact]
    public async Task L2_StrictScoring_RejectsKaraokeAndWrongArtist_PrefersOriginalStudioYear()
    {
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("itunes.apple.com", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "results": [
                        {
                          "trackName": "Yesterday (Karaoke Version)",
                          "artistName": "The Beatles",
                          "collectionName": "Karaoke Classics",
                          "primaryGenreName": "Pop",
                          "releaseDate": "2018-01-01T00:00:00Z",
                          "trackTimeMillis": 125000
                        },
                        {
                          "trackName": "Yesterday",
                          "artistName": "Totally Different Band",
                          "collectionName": "Covers",
                          "primaryGenreName": "Rock",
                          "releaseDate": "1964-01-01T00:00:00Z",
                          "trackTimeMillis": 125000
                        },
                        {
                          "trackName": "Yesterday",
                          "artistName": "The Beatles",
                          "collectionName": "Greatest Hits (2015 Remaster)",
                          "primaryGenreName": "Rock",
                          "releaseDate": "2015-05-01T00:00:00Z",
                          "trackTimeMillis": 125000
                        },
                        {
                          "trackName": "Yesterday",
                          "artistName": "The Beatles",
                          "collectionName": "Help!",
                          "primaryGenreName": "Rock",
                          "releaseDate": "1965-08-06T00:00:00Z",
                          "trackTimeMillis": 125000,
                          "discNumber": 1,
                          "trackNumber": 13
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new BasicMetadataLookupService(http);

        var q = new BasicMetadataQuery(
            "u-beatles", "", "Unknown/Unknown/Yesterday.flac", "Yesterday", "The Beatles", "",
            "", "", "", "", "", null, "", 125_000, "", "cover.jpg");

        var outcome = await svc.ResolveMissingMetadataDetailedAsync(q);
        Assert.Equal("Help!", outcome.Suggestions["album"].Value);
        Assert.Equal("1965", outcome.Suggestions["year"].Value);
        Assert.Equal("13", outcome.Suggestions["track_number"].Value);
    }

    [Fact]
    public async Task L1_MusicBrainzDeepRelations_ExtractsComposerConductorWorkAndEarliestStudioYear()
    {
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("musicbrainz.org/ws/2/recording/?", StringComparison.Ordinal))
            {
                string searchJson = """
                    {
                      "recordings": [
                        {
                          "id": "mb-rec-beethoven-5",
                          "score": 100,
                          "title": "Symphony No. 5 in C minor, Op. 67: I. Allegro con brio",
                          "length": 442000,
                          "artist-credit": [{"name": "Berliner Philharmoniker"}],
                          "releases": [
                            {
                              "title": "Karajan Greatest Hits",
                              "date": "2008",
                              "status": "Official",
                              "release-group": {"primary-type": "Album", "secondary-types": ["Compilation"]},
                              "label-info": [{"label": {"name": "Deutsche Grammophon"}}]
                            },
                            {
                              "title": "Beethoven: Symphonies Nos. 5 & 7",
                              "date": "1963",
                              "status": "Official",
                              "release-group": {"primary-type": "Album", "secondary-types": []},
                              "label-info": [{"label": {"name": "Deutsche Grammophon"}}]
                            }
                          ]
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(searchJson, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("musicbrainz.org/ws/2/recording/mb-rec-beethoven-5", StringComparison.Ordinal))
            {
                string relJson = """
                    {
                      "id": "mb-rec-beethoven-5",
                      "genres": [{"name": "classical"}],
                      "tags": [{"name": "dramatic"}, {"name": "orchestral"}],
                      "relations": [
                        {"type": "conductor", "artist": {"name": "Herbert von Karajan"}},
                        {
                          "type": "performance",
                          "work": {
                            "title": "Symphony no. 5 in C minor, op. 67",
                            "relations": [
                              {"type": "composer", "artist": {"name": "Ludwig van Beethoven"}}
                            ]
                          }
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(relJson, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new BasicMetadataLookupService(http);

        var q = new BasicMetadataQuery(
            "u-beet5", "", "Classical/Unknown/01.flac",
            "Symphony No. 5 in C minor, Op. 67: I. Allegro con brio",
            "Berlin Philharmonic", "", "", "", "", "", "", null, "", 442_000, "", "cover.jpg");

        var outcome = await svc.ResolveMissingMetadataDetailedAsync(q);
        Assert.Equal("Beethoven: Symphonies Nos. 5 & 7", outcome.Suggestions["album"].Value);
        Assert.Equal("1963", outcome.Suggestions["year"].Value);
        Assert.Equal("Deutsche Grammophon", outcome.Suggestions["publisher"].Value);
        Assert.Contains("Ludwig van Beethoven", outcome.Suggestions["composers_json"].Value);
        Assert.Contains("Herbert von Karajan", outcome.Suggestions["conductors_json"].Value);
        Assert.Contains("Symphony", outcome.Suggestions["work_name"].Value, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(outcome.OnlineTags);
        Assert.Contains("dramatic", outcome.OnlineTags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task L2_DeezerIsrc_And_NetEaseAlbumCache_DeduplicateAlbumRequestsAndBoostConsensus()
    {
        int deezerAlbumCalls = 0;
        int neteaseAlbumCalls = 0;

        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.deezer.com/track/isrc:", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "id": 999,
                      "title": "梦醒时分",
                      "duration": 244,
                      "bpm": 76.5,
                      "disk_number": 1,
                      "track_position": 2,
                      "artist": {"name": "陈淑桦"},
                      "album": {"id": 7788, "title": "跟你说 听你说", "cover_xl": "https://cdn.example/cover.jpg"}
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("api.deezer.com/album/7788", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref deezerAlbumCalls);
                string json = """
                    {
                      "id": 7788,
                      "title": "跟你说 听你说",
                      "label": "滚石唱片",
                      "release_date": "1989-11-02",
                      "artist": {"name": "陈淑桦"},
                      "genres": {"data": [{"name": "Pop"}]}
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("music.163.com/api/search/get/web", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "result": {
                        "songs": [
                          {
                            "name": "梦醒时分",
                            "duration": 244000,
                            "no": 2,
                            "artists": [{"name": "陈淑桦"}],
                            "album": {"id": 5566, "name": "跟你说 听你说", "publishTime": 625968000000}
                          }
                        ]
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("music.163.com/api/album/5566", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref neteaseAlbumCalls);
                string json = """
                    {
                      "album": {
                        "name": "跟你说 听你说",
                        "company": "滚石唱片",
                        "publishTime": 625968000000,
                        "artist": {"name": "陈淑桦"}
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new BasicMetadataLookupService(http);

        var t1 = new BasicMetadataQuery("ne1", "", "Unknown/Unknown/02.flac", "梦醒时分", "陈淑桦", "", "", "", "", "", "", null, "", 244_000, "", "cover.jpg", Isrc: "TWB438900102");
        var t2 = t1 with { TrackUid = "ne2" };

        var r1 = await svc.ResolveMissingMetadataDetailedAsync(t1);
        var r2 = await svc.ResolveMissingMetadataDetailedAsync(t2);

        // Album detail endpoints cached across tracks!
        Assert.Equal(1, deezerAlbumCalls);
        Assert.Equal(1, neteaseAlbumCalls);

        // Cross-source consensus (Deezer + NetEase) boosts confidence >= 0.90 (auto-approve eligible!)
        Assert.Equal("跟你说 听你说", r1.Suggestions["album"].Value);
        Assert.True(r1.Suggestions["album"].Confidence >= 0.90);
        Assert.Equal("1989", r1.Suggestions["year"].Value);
        Assert.True(r1.Suggestions["year"].Confidence >= 0.90);
        Assert.Equal("滚石唱片", r1.Suggestions["publisher"].Value);
        Assert.True(r1.Suggestions["publisher"].Confidence >= 0.90);
        Assert.Equal(76.5, r1.OnlineBpm);
        Assert.Equal("滚石唱片", r2.Suggestions["publisher"].Value);
    }

    [Fact]
    public void FiveD_VocalsMultiModal_FixesOperaChoralAndRespectsSidecarLrc()
    {
        // 1. Classical Opera/Requiem/Cantata must be VOCAL (old code hardcoded 0.90 instrumental!)
        var requiem = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("c1", Title: "Requiem in D minor, K. 626: Lacrimosa", Genre: "Classical", IsClassicalHint: true),
            analysis: null);
        Assert.Equal("vocal", requiem.DjVocals);
        Assert.True(requiem.VocalsConfidence >= 0.80);

        var operaAria = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("c2", Title: "Turandot: Nessun dorma (Aria)", Artists: "Luciano Pavarotti", Genre: "Opera", IsClassicalHint: true),
            analysis: null);
        Assert.Equal("vocal", operaAria.DjVocals);

        // 2. Classical Piano Sonata / String Quartet must be INSTRUMENTAL
        var sonata = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("c3", Title: "Piano Sonata No. 14 in C-sharp minor, Op. 27 No. 2: I. Adagio sostenuto", Genre: "Classical", IsClassicalHint: true),
            analysis: null);
        Assert.Equal("instrumental", sonata.DjVocals);
        Assert.Equal("Slow", sonata.TempoBucket);
        Assert.Null(sonata.TempoBpm); // Must not fabricate fake BPM when audio absent

        // 3. Sidecar .lrc lyrics ground truth
        Assert.Equal("vocal", CueSheetAndSiblingResolver.ClassifyLyricsContent("[00:12.00]窗外的麻雀 在电线杆上多嘴\n[00:18.00]你说这一句 很有夏天的感觉"));
        Assert.Equal("instrumental", CueSheetAndSiblingResolver.ClassifyLyricsContent("[00:00.00]纯音乐，请欣赏"));

        var lrcVocal = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("c4", Title: "Unknown Track", SidecarLrcHint: "vocal"),
            analysis: null);
        Assert.Equal("vocal", lrcVocal.DjVocals);
        Assert.True(lrcVocal.VocalsConfidence >= 0.95);

        // 4. Title (Instrumental) overrides Pop genre
        var popInst = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("c5", Title: "七里香 (Instrumental)", Genre: "Pop"),
            analysis: null);
        Assert.Equal("instrumental", popInst.DjVocals);
        Assert.True(popInst.VocalsConfidence >= 0.94);
    }

    private static NativeAudioAnalysisDto MakeAnalysis(
        float? replayGainTrackDb = null,
        float peakAmp = 0.8f,
        float? estimatedBpm = null,
        float? bpmConfidence = null,
        float? gatedLufs = null,
        float? shortTermP95Lufs = null,
        float? dynamicRangeDb = null,
        float? vocalLikelihood = null,
        float? spectralBrightness = null,
        float? onsetRateHz = null,
        float? tonalStability = null) =>
        new(
            Codec: "flac",
            DurationMs: 200_000,
            SampleRateHz: 44_100,
            BitDepth: 16,
            BitrateKbps: 900,
            Waveform150: [],
            EstimatedBpm: estimatedBpm,
            TempoBucket: null,
            ReplayGainTrackDb: replayGainTrackDb,
            PeakLinear: peakAmp,
            BpmConfidence: bpmConfidence,
            GatedLufs: gatedLufs,
            ShortTermP95Lufs: shortTermP95Lufs,
            DynamicRangeDb: dynamicRangeDb,
            VocalLikelihood: vocalLikelihood,
            SpectralBrightness: spectralBrightness,
            OnsetRateHz: onsetRateHz,
            TonalStability: tonalStability);

    [Fact]
    public void FiveD_AllFiveMoodClusters_And_ClassicalTempoGlossary_And_OnlineBpmOctaveCalibration()
    {
        // Verify all 5 clusters in mood_clusters.json are reachable with distinct bitmask bits
        var calmRes = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("m1", Title: "Nocturne: Tranquillo", Genre: "Classical", IsClassicalHint: true),
            MakeAnalysis(-2.0f, 0.5f, null, bpmConfidence: 0.2f, gatedLufs: -22.0f, shortTermP95Lufs: -18.0f, dynamicRangeDb: 10.0f, vocalLikelihood: 0.12f, spectralBrightness: 0.25f, onsetRateHz: 1.0f, tonalStability: 0.78f));

        var brightRes = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("m2", Title: "Sunny Day", Genre: "Pop", OnlineBpm: 122.0, OnlineTags: ["happy", "upbeat"]),
            MakeAnalysis(-6.0f, 0.95f, 122.0f, bpmConfidence: 0.90f, gatedLufs: -11.0f, shortTermP95Lufs: -9.0f, dynamicRangeDb: 5.0f, vocalLikelihood: 0.85f, spectralBrightness: 0.68f, onsetRateHz: 4.0f, tonalStability: 0.62f));

        var deepRes = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("m3", Title: "Symphony No. 6 in B minor: IV. Adagio lamentoso", Genre: "Classical", IsClassicalHint: true),
            MakeAnalysis(4.0f, 0.4f, null, bpmConfidence: 0.2f, gatedLufs: -21.0f, shortTermP95Lufs: -16.0f, dynamicRangeDb: 12.0f, vocalLikelihood: 0.15f, spectralBrightness: 0.22f, onsetRateHz: 1.1f, tonalStability: 0.50f));

        var warmRes = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("m4", Title: "Romanze: Andante cantabile", Genre: "Classical", IsClassicalHint: true),
            MakeAnalysis(1.0f, 0.6f, 76.0f, bpmConfidence: 0.72f, gatedLufs: -17.0f, shortTermP95Lufs: -14.0f, dynamicRangeDb: 8.0f, vocalLikelihood: 0.15f, spectralBrightness: 0.34f, onsetRateHz: 1.8f, tonalStability: 0.68f));

        var tensionRes = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("m5", Title: "Symphony No. 5: Allegro con fuoco agitato", Genre: "Classical", IsClassicalHint: true),
            MakeAnalysis(-5.0f, 0.98f, 144.0f, bpmConfidence: 0.85f, gatedLufs: -11.0f, shortTermP95Lufs: -7.5f, dynamicRangeDb: 11.0f, vocalLikelihood: 0.12f, spectralBrightness: 0.52f, onsetRateHz: 4.8f, tonalStability: 0.42f));

        int unionMask = FiveDimBitmasks.ComputeMoodClusterMask(calmRes.Moods)
            | FiveDimBitmasks.ComputeMoodClusterMask(brightRes.Moods)
            | FiveDimBitmasks.ComputeMoodClusterMask(deepRes.Moods)
            | FiveDimBitmasks.ComputeMoodClusterMask(warmRes.Moods)
            | FiveDimBitmasks.ComputeMoodClusterMask(tensionRes.Moods);

        // All 5 clusters (bits 0..4 = 0b11111 = 31) activated!
        Assert.Equal(0b11111, unionMask);
        Assert.Contains("pop", brightRes.DjScenes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("energy", tensionRes.DjScenes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("relax", calmRes.DjScenes, StringComparer.OrdinalIgnoreCase);

        // Online BPM octave calibration (Rust half-time 64 BPM vs Deezer 128 BPM -> 128 BPM Fast)
        var octCal = Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext("oct1", Title: "Dance Track", Genre: "Electronic", OnlineBpm: 128.0),
            MakeAnalysis(-7.0f, 0.95f, 64.0f, bpmConfidence: 0.80f));
        Assert.Equal(128.0, octCal.TempoBpm);
        Assert.Equal("Fast", octCal.TempoBucket);
    }

    [Fact]
    public void EndToEnd_RustDspAndFfi_PreservesExtremeTemposAndLowConfidenceAmbientPad()
    {
        string dir = CreateTempDir("e2e_rust_wav");
        try
        {
            string slowWav = Path.Combine(dir, "largo_52.wav");
            string fastWav = Path.Combine(dir, "presto_168.wav");
            string padWav = Path.Combine(dir, "ambient_pad.wav");
            WriteSyntheticPulseWav(slowWav, 52.0, 14.0);
            WriteSyntheticPulseWav(fastWav, 168.0, 12.0);
            WriteSyntheticPulseWav(padWav, 0.0, 10.0);

            var slowRes = Acoustic5DInferenceService.AnalyzeAndInfer5D(new Track5DContext("w1", AudioFilePath: slowWav, Title: "Largo", Genre: "Classical", IsClassicalHint: true));
            Assert.NotNull(slowRes.TempoBpm);
            Assert.InRange(slowRes.TempoBpm!.Value, 48.0, 56.0);
            Assert.Equal("Very Slow", slowRes.TempoBucket);

            var fastRes = Acoustic5DInferenceService.AnalyzeAndInfer5D(new Track5DContext("w2", AudioFilePath: fastWav, Title: "Presto", Genre: "Classical", IsClassicalHint: true));
            Assert.NotNull(fastRes.TempoBpm);
            Assert.InRange(fastRes.TempoBpm!.Value, 160.0, 176.0);
            Assert.Equal("Very Fast", fastRes.TempoBucket);

            var padRes = Acoustic5DInferenceService.AnalyzeAndInfer5D(new Track5DContext("w3", AudioFilePath: padWav, Title: "Drift", Genre: "Ambient"));
            Assert.Null(padRes.TempoBpm); // Honest silence on beatless drone!
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SchemaV3_StagingDiffStore_KeepsSceneAndMoodBitmasksInSyncAcrossCommitAndRollback()
    {
        string root = CreateTempDir("v3_mask_sync");
        try
        {
            string twDir = Path.Combine(root, ".tonewise");
            Directory.CreateDirectory(twDir);
            string dbPath = Path.Combine(twDir, "manifest.db");

            using (var conn = TonewiseSqlite.OpenReadWrite(dbPath))
            {
                using var init = conn.CreateCommand();
                init.CommandText = ManifestSchemaProvider.ManifestSql;
                init.ExecuteNonQuery();

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_blake3, header_size, rel_path,
                        title, artists_json, album, codec, sample_rate_hz, duration_ms, file_size, mtime_ms
                    ) VALUES (
                        'u-mask-1', X'01020304', X'05060708', 128, 'test.flac',
                        'Test', '["A"]', 'Alb', 'flac', 44100, 200000, 1000, 1000
                    );
                    """;
                ins.ExecuteNonQuery();
            }

            var store = new StagingDiffStore(dbPath, musicRoot: root, failOnMissingPhysicalFile: false);
            var pScene = StagingDiffStore.TryCreateProposal("u-mask-1", "dj_scene_json", "[]", "[\"focus\",\"coding\"]", 0.92, "acoustic:5d_scene")!;
            var pMood = StagingDiffStore.TryCreateProposal("u-mask-1", "mood_json", "[]", "[\"Melancholic\",\"Serene\"]", 0.90, "acoustic:5d_mood")!;
            var pDisc = StagingDiffStore.TryCreateProposal("u-mask-1", "disc_number", null, "2", 0.95, "cue:sheet")!;
            var pTrack = StagingDiffStore.TryCreateProposal("u-mask-1", "track_number", null, "7", 0.95, "cue:sheet")!;
            store.EnqueueProposals([pScene, pMood, pDisc, pTrack]);
            store.ApproveAllHighConfidence(0.80);

            var commit = store.CommitApprovedBatch();
            Assert.Equal(4, commit.CommittedCount);

            int expectedSceneMask = FiveDimBitmasks.ComputeSceneMask(["focus", "coding"]);
            int expectedMoodMask = FiveDimBitmasks.ComputeMoodClusterMask(["Melancholic", "Serene"]);

            using (var conn = TonewiseSqlite.OpenReadOnly(dbPath))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT dj_scene_mask, mood_cluster_mask, disc_number, track_number FROM tracks WHERE track_uid = 'u-mask-1';";
                using var r = cmd.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal(expectedSceneMask, r.GetInt32(0));
                Assert.Equal(expectedMoodMask, r.GetInt32(1));
                Assert.Equal(2, r.GetInt32(2));
                Assert.Equal(7, r.GetInt32(3));
            }

            // Rollback must also clear masks back to 0!
            int rb = store.RollbackBatch(commit.BatchId);
            Assert.Equal(4, rb);

            using (var conn = TonewiseSqlite.OpenReadOnly(dbPath))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT dj_scene_mask, mood_cluster_mask FROM tracks WHERE track_uid = 'u-mask-1';";
                using var r = cmd.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal(0, r.GetInt32(0));
                Assert.Equal(0, r.GetInt32(1));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClassicalTrack_WithBasic6FieldsFilled_StillTriggersOnlineLookupWhenComposerOrWorkMissing()
    {
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("musicbrainz.org/ws/2/recording/?", StringComparison.Ordinal))
            {
                string searchJson = """
                    {
                      "recordings": [
                        {
                          "id": "mb-rec-mozart-40",
                          "score": 100,
                          "title": "I. Molto allegro",
                          "length": 480000,
                          "artist-credit": [{"name": "Vienna Philharmonic"}],
                          "releases": [
                            {
                              "title": "Mozart: Symphonies Nos. 40 & 41",
                              "date": "1986",
                              "status": "Official",
                              "release-group": {"primary-type": "Album", "secondary-types": []},
                              "label-info": [{"label": {"name": "Deutsche Grammophon"}}]
                            }
                          ]
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(searchJson, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("musicbrainz.org/ws/2/recording/mb-rec-mozart-40", StringComparison.Ordinal))
            {
                string relJson = """
                    {
                      "id": "mb-rec-mozart-40",
                      "genres": [{"name": "classical"}],
                      "relations": [
                        {"type": "conductor", "artist": {"name": "Leonard Bernstein"}},
                        {
                          "type": "performance",
                          "work": {
                            "title": "Symphony No. 40 in G minor, K. 550",
                            "relations": [
                              {"type": "composer", "artist": {"name": "Wolfgang Amadeus Mozart"}}
                            ]
                          }
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(relJson, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new BasicMetadataLookupService(http);

        var q = new BasicMetadataQuery(
            TrackUid: "cl-missing-cw",
            FullPath: "",
            RelPath: "Classical/Mozart/01.flac",
            Title: "I. Molto allegro",
            Artists: "Vienna Philharmonic",
            Album: "Mozart: Symphonies Nos. 40 & 41",
            Composers: "",
            Conductors: "",
            WorkName: "",
            MovementName: "",
            Genre: "Classical",
            Year: 1986,
            Publisher: "Deutsche Grammophon",
            DurationMs: 480_000,
            AlbumDirectory: "",
            CoverArtPath: "cover.jpg");

        var outcome = await svc.ResolveMissingMetadataDetailedAsync(q);
        Assert.NotEmpty(handler.RequestedUrls);
        Assert.All(handler.RequestedUrls, u => Assert.Contains("musicbrainz.org", u, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Wolfgang Amadeus Mozart", outcome.Suggestions["composers_json"].Value);
        Assert.Contains("Leonard Bernstein", outcome.Suggestions["conductors_json"].Value);
        Assert.Contains("Symphony No. 40", outcome.Suggestions["work_name"].Value);
    }

    [Fact]
    public async Task L0_ClassicalTitle_ExtractsMovementNumberSuggestion_ZeroNetwork()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        var svc = new BasicMetadataLookupService(http);

        var q = new BasicMetadataQuery(
            TrackUid: "cl-mvt-num",
            FullPath: "",
            RelPath: "Classical/Beethoven/02.flac",
            Title: "Symphony No. 5 in C minor, Op. 67: II. Andante con moto",
            Artists: "Berlin Philharmonic",
            Album: "Beethoven: Symphonies Nos. 5 & 7",
            Composers: "Ludwig van Beethoven",
            Conductors: "Carlos Kleiber",
            WorkName: "Symphony No. 5 in C minor, Op. 67",
            MovementName: "",
            Genre: "Classical",
            Year: 1975,
            Publisher: "Deutsche Grammophon",
            DurationMs: 600_000,
            AlbumDirectory: "",
            CoverArtPath: "cover.jpg",
            MovementNumber: null);

        var outcome = await svc.ResolveMissingMetadataDetailedAsync(q);
        Assert.Empty(handler.RequestedUrls);
        Assert.Equal("2", outcome.Suggestions["movement_number"].Value);
        Assert.Equal("Andante con moto", outcome.Suggestions["movement_name"].Value);
    }

    [Fact]
    public async Task BasicMetadataLookupService_ParallelL2Providers_AndPersistentInstanceCacheReuse()
    {
        int deezerAlbumCalls = 0;
        int neteaseAlbumCalls = 0;

        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("itunes.apple.com", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "results": [
                        {
                          "trackName": "Night Train",
                          "artistName": "Oscar Peterson Trio",
                          "collectionName": "Night Train",
                          "primaryGenreName": "Jazz",
                          "releaseDate": "1963-01-01T00:00:00Z",
                          "trackTimeMillis": 292000
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("api.deezer.com/search", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "data": [
                        {
                          "id": 1001,
                          "title": "Night Train",
                          "duration": 292,
                          "bpm": 118.0,
                          "disk_number": 1,
                          "track_position": 1,
                          "artist": {"name": "Oscar Peterson Trio"},
                          "album": {"id": 4455, "title": "Night Train"}
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("api.deezer.com/album/4455", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref deezerAlbumCalls);
                string json = """
                    {
                      "id": 4455,
                      "title": "Night Train",
                      "label": "Verve Records",
                      "release_date": "1963-01-01",
                      "artist": {"name": "Oscar Peterson Trio"},
                      "genres": {"data": [{"name": "Jazz"}]}
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("music.163.com/api/search/get/web", StringComparison.Ordinal))
            {
                string json = """
                    {
                      "result": {
                        "songs": [
                          {
                            "name": "Night Train",
                            "duration": 292000,
                            "no": 1,
                            "artists": [{"name": "Oscar Peterson Trio"}],
                            "album": {"id": 3344, "name": "Night Train", "publishTime": -220924800000}
                          }
                        ]
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (url.Contains("music.163.com/api/album/3344", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref neteaseAlbumCalls);
                string json = """
                    {
                      "album": {
                        "name": "Night Train",
                        "company": "Verve Records",
                        "publishTime": -220924800000,
                        "artist": {"name": "Oscar Peterson Trio"}
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var persistentSvc = new BasicMetadataLookupService(http);

        var q1 = new BasicMetadataQuery("p1", "", "Unknown/01.flac", "Night Train", "Oscar Peterson Trio", "", "", "", "", "", "", null, "", 292_000, "", "cover.jpg");
        var q2 = q1 with { TrackUid = "p2" };

        var r1 = await persistentSvc.ResolveMissingMetadataDetailedAsync(q1);
        var r2 = await persistentSvc.ResolveMissingMetadataDetailedAsync(q2);

        Assert.Equal("Verve Records", r1.Suggestions["publisher"].Value);
        Assert.Equal("Verve Records", r2.Suggestions["publisher"].Value);
        Assert.Equal("Jazz", r1.Suggestions["genre"].Value);
        Assert.Equal("1963", r1.Suggestions["year"].Value);
        Assert.Equal(118.0, r1.OnlineBpm);
        Assert.Equal(1, deezerAlbumCalls);
        Assert.Equal(1, neteaseAlbumCalls);
    }
}

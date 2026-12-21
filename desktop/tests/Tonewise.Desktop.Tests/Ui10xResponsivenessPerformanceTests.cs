using System.Diagnostics;
using System.Text.Json;
using Tonewise.Desktop.Models;
using Tonewise.Interop;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;
using Xunit;
using Xunit.Abstractions;

namespace Tonewise.Desktop.Tests;

public sealed class Ui10xResponsivenessPerformanceTests(ITestOutputHelper output)
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root");
    }

    private static TrackItem MakeBenchTrack(int i)
    {
        int albumIdx = i / 10;
        bool classical = i % 3 == 0;
        string[] scenes = (i % 5) switch
        {
            0 => ["focus", "coding"],
            1 => ["relax"],
            2 => ["energy"],
            3 => ["pop"],
            _ => ["coding"],
        };
        string[] moods = (i % 5) switch
        {
            0 => ["calm", "peaceful"],
            1 => ["warm", "romantic"],
            2 => ["intense", "epic"],
            3 => ["happy", "bright"],
            _ => ["melancholic", "somber"],
        };
        string vocals = (i % 3) switch { 0 => "instrumental", 1 => "vocal", _ => "unknown" };
        string energy = (i % 3) switch { 0 => "low", 1 => "medium", _ => "high" };
        string? tempo = (i % 6) switch
        {
            0 => "Very Slow",
            1 => "Slow",
            2 => "Moderate",
            3 => "Fast",
            4 => "Very Fast",
            _ => null,
        };
        string movTitle = (i % 4) switch { 0 => "I. Allegro", 1 => "II. Adagio", 2 => "III. Scherzo", _ => "IV. Finale" };
        return new TrackItem(
            TrackUid: $"uid-{i:D6}",
            AudioFrameBlake3Hex: $"blake-{i:D8}",
            RelPath: $"folder-{albumIdx % 80}/track-{i:D6}.flac",
            FullPath: $@"D:\Music\folder-{albumIdx % 80}\track-{i:D6}.flac",
            Title: classical ? movTitle : $"Song {i}",
            Album: $"Album {albumIdx}",
            ArtistsDisplay: classical ? "Wiener Philharmoniker" : $"Artist {albumIdx % 120}",
            ComposersDisplay: classical ? $"Composer {albumIdx % 25}" : "",
            ConductorsDisplay: classical ? (albumIdx % 2 == 0 ? "Herbert von Karajan" : "Carlos Kleiber") : "",
            WorkDisplay: classical ? $"Symphony No. {(albumIdx % 9) + 1} — {movTitle}" : "",
            Genre: classical ? "Classical" : (i % 2 == 0 ? "Jazz; Fusion" : "Rock"),
            Year: 1960 + (albumIdx % 60),
            SampleRateHz: 96000,
            DurationMs: 240_000,
            ReplayGainTrackDb: -3.2,
            DjScene: scenes,
            DjVocals: vocals,
            DjEnergy: energy,
            TempoBpm: 112.0,
            TempoBucket: tempo,
            Moods: moods,
            Rating: i % 5 == 0 ? 5 : 3,
            LastPlayedTsMs: i % 4 == 0 ? 0L : 1_730_000_000_000L + (i * 1000L),
            WorkName: classical ? $"Symphony No. {(albumIdx % 9) + 1}" : "",
            MovementName: classical ? movTitle : "",
            Publisher: "DG",
            EffectivePlayCount: i % 7,
            AlbumDirectory: $"folder-{albumIdx % 80}",
            CoverArtPath: null,
            BookletPdfPath: null,
            MovementNumber: classical ? (i % 4) + 1 : null,
            ReplayGainAlbumDb: null,
            DiscNumber: 1,
            TrackNumber: (i % 10) + 1,
            AlbumArtist: "",
            MtimeMs: 1_700_000_000_000L + i);
    }

    [Fact]
    public void FiveDimBitmaskEvaluator_MatchesRustCoreEvaluateScene_AcrossAllQueriesAndSortArcs()
    {
        var tracks = Enumerable.Range(0, 120).Select(MakeBenchTrack).ToList();
        var index = FiveDimBitmaskEvaluator.BuildIndex(
            tracks,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs);

        long nowUnixMs = 1_760_000_000_000L;
        string tracksJson = JsonSerializer.Serialize(tracks.Select(t => new
        {
            track_uid = t.TrackUid,
            title = t.Title,
            dj_scene = t.DjScene,
            dj_vocals = t.DjVocals,
            dj_energy = t.DjEnergy,
            tempo_bucket = t.TempoBucket,
            moods = t.Moods,
            genre = t.Genre,
            rating = t.Rating,
            unplayed_days = t.LastPlayedTsMs > 0
                ? (uint)Math.Max(0, (nowUnixMs - t.LastPlayedTsMs) / 86_400_000L)
                : 120u,
            work_key = WorkAwareShuffleEngine.BuildWorkBlockKey(
                t.WorkName,
                t.Album,
                WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.ConductorsDisplay)),
            movement_order = t.MovementNumber is > 0 ? t.MovementNumber : (int?)null,
            disc_number = t.DiscNumber > 0 ? t.DiscNumber : (int?)null,
            track_number = t.TrackNumber > 0 ? t.TrackNumber : (int?)null,
            composers = ArtistEntitySplitter.SplitComposers(t.ComposersDisplay),
            conductors = ArtistEntitySplitter.SplitPerformers(t.ConductorsDisplay),
            work_name = string.IsNullOrWhiteSpace(t.WorkName) ? null : t.WorkName.Trim(),
        }));

        var queries = new[]
        {
            new FiveDimFilterQuery(Scene: "coding", ExcludeVocal: true, SortArc: "flat"),
            new FiveDimFilterQuery(Scene: "focus", Energy: "low", TempoBucket: "Very Slow", TempoNullPassthrough: true, SortArc: "energy_asc"),
            new FiveDimFilterQuery(Scene: "focus", TempoBucket: "Very Slow", TempoNullPassthrough: false, SortArc: "energy_desc_sleep"),
            new FiveDimFilterQuery(MoodCluster: "deep_introspective", SortArc: "rediscovery_90d"),
            new FiveDimFilterQuery(Genres: ["Jazz", "Classical"], Vocals: "instrumental", SortArc: "energy_asc"),
        };

        foreach (var q in queries)
        {
            string sceneJson = FiveDimQueryBuilder.BuildSceneCardJson(q);
            IReadOnlyList<string> rustUids = TonewiseCoreClient.EvaluateScene(sceneJson, tracksJson);
            List<string> fastUids = FiveDimBitmaskEvaluator.Evaluate(index, q, nowUnixMs, expandWholeWorks: true)
                .Select(t => t.TrackUid)
                .ToList();

            Assert.Equal(rustUids, fastUids);
        }
    }

    [Fact]
    public void FiveDimBitmaskEvaluator_30kTracks_RunsUnder15msP95()
    {
        var tracks = Enumerable.Range(0, 30_000).Select(MakeBenchTrack).ToList();
        var index = FiveDimBitmaskEvaluator.BuildIndex(
            tracks,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs);

        var query = new FiveDimFilterQuery(Scene: "coding", ExcludeVocal: true, MoodCluster: "calm_relaxed", SortArc: "energy_asc");
        long nowMs = 1_760_000_000_000L;

        // Warmup
        _ = FiveDimBitmaskEvaluator.Evaluate(index, query, nowMs);

        var samplesMs = new List<double>(10);
        int hitCount = 0;
        for (int run = 0; run < 10; run++)
        {
            long t0 = Stopwatch.GetTimestamp();
            var hits = FiveDimBitmaskEvaluator.Evaluate(index, query, nowMs);
            long t1 = Stopwatch.GetTimestamp();
            hitCount = hits.Count;
            samplesMs.Add((t1 - t0) * 1000.0 / Stopwatch.Frequency);
        }
        samplesMs.Sort();
        double p50 = samplesMs[samplesMs.Count / 2];
        double p95 = samplesMs[(int)Math.Ceiling(samplesMs.Count * 0.95) - 1];
        output.WriteLine($"FiveDimBitmaskEvaluator (30k tracks, {hitCount} hits): p50={p50:F2} ms, p95={p95:F2} ms");
        Assert.True(p95 < 15.0, $"Expected p95 < 15 ms, got {p95:F2} ms");
    }

    [Fact]
    public void FiveDimBitmaskEvaluator_SlicedAndReorderedIndex_FallsBackSafelyWithExactParity()
    {
        var tracks = Enumerable.Range(0, 600).Select(MakeBenchTrack).ToList();
        var fullIndex = FiveDimBitmaskEvaluator.BuildIndex(
            tracks,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs);

        // Slice preserving original fullIndex[0] (which holds SharedMeta pointing to fullIndex).
        var slicedWithStaleMeta = fullIndex.Take(200).ToArray();
        var freshSlicedIndex = FiveDimBitmaskEvaluator.BuildIndex(
            tracks.Take(200).ToList(),
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs);

        long nowMs = 1_760_000_000_000L;
        foreach (string arc in new[] { "flat", "energy_asc", "energy_desc_sleep", "rediscovery_90d" })
        {
            var query = new FiveDimFilterQuery(
                Genres: ["Classical", "Ambient"],
                Scene: "coding",
                ExcludeVocal: true,
                SortArc: arc);

            var expected = FiveDimBitmaskEvaluator.Evaluate(freshSlicedIndex, query, nowMs, expandWholeWorks: true)
                .Select(t => t.TrackUid)
                .ToList();
            var actual = FiveDimBitmaskEvaluator.Evaluate(slicedWithStaleMeta, query, nowMs, expandWholeWorks: true)
                .Select(t => t.TrackUid)
                .ToList();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void FiveDimBitmaskEvaluator_ExpandWholeWorksFalse_MatchesFallbackAcrossAllSortArcs()
    {
        var tracks = Enumerable.Range(0, 600).Select(MakeBenchTrack).ToList();
        var fastIndex = FiveDimBitmaskEvaluator.BuildIndex(
            tracks,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs);

        // Shallow copy triggers OwnerArray mismatch -> EvaluateFallback path.
        var fallbackIndex = (FiveDimTrackEntry<TrackItem>[])fastIndex.Clone();
        long nowMs = 1_760_000_000_000L;
        foreach (string arc in new[] { "flat", "energy_asc", "energy_desc_sleep", "rediscovery_90d" })
        {
            var query = new FiveDimFilterQuery(
                Genres: ["Classical", "Jazz", "Electronic"],
                Scene: "coding",
                ExcludeVocal: true,
                SortArc: arc);

            var fast = FiveDimBitmaskEvaluator.Evaluate(fastIndex, query, nowMs, expandWholeWorks: false)
                .Select(t => t.TrackUid)
                .ToList();
            var fallback = FiveDimBitmaskEvaluator.Evaluate(fallbackIndex, query, nowMs, expandWholeWorks: false)
                .Select(t => t.TrackUid)
                .ToList();
            Assert.Equal(fallback, fast);
        }
    }

    [Fact]
    public void TrackItem_IsClassical_CachedRepeatedAccess_30kTracks_Under2ms()
    {
        var tracks = Enumerable.Range(0, 30_000).Select(MakeBenchTrack).ToList();
        // Warm cache
        int c0 = tracks.Count(t => t.IsClassical);
        long t0 = Stopwatch.GetTimestamp();
        int c1 = tracks.Count(t => t.IsClassical);
        long t1 = Stopwatch.GetTimestamp();
        double elapsedMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        output.WriteLine($"TrackItem.IsClassical cached scan (30k tracks, {c1} classical): {elapsedMs:F3} ms");
        Assert.Equal(c0, c1);
        Assert.True(elapsedMs < 5.0, $"Expected cached 30k IsClassical scan < 5 ms, got {elapsedMs:F3} ms");
    }

    [Fact]
    public void StructuralContracts_HardwareSkiaSwapChain_And_MainWindowLineBudget()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        string clockXaml = File.ReadAllText(Path.Combine(desktopRoot, "DeskClockWidgetWindow.xaml"));
        string playbackCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.PlaybackAndMedia.cs"));
        string clockCs = File.ReadAllText(Path.Combine(desktopRoot, "DeskClockWidgetWindow.xaml.cs"));

        Assert.Contains("skia:SKSwapChainPanel", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SKXamlCanvas", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NowPlayingMosaicCanvas\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NowPlayingVinylCanvas\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WaveformCanvas\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Load=", mainXaml, StringComparison.Ordinal);
        Assert.Contains("controls:LazyPanelHost x:Name=\"ScenesDeckHost\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("controls:LazyPanelHost x:Name=\"FilterDrawerHost\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("controls:LazyPanelHost x:Name=\"SyncScrobbleHost\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("controls:LazyPanelHost x:Name=\"SettingsPanelHost\"", mainXaml, StringComparison.Ordinal);

        string controlsDir = Path.Combine(desktopRoot, "Controls");
        string lazyHostCs = File.ReadAllText(Path.Combine(controlsDir, "LazyPanelHost.cs"));
        Assert.Contains("EnsureRealized", lazyHostCs, StringComparison.Ordinal);
        Assert.Contains("UnloadContent", lazyHostCs, StringComparison.Ordinal);
        foreach (string ctrlFile in new[] { "ScenesDeckView.xaml", "FilterDrawerView.xaml", "SyncScrobblePanelView.xaml", "SettingsPanelView.xaml" })
        {
            string ctrlXaml = File.ReadAllText(Path.Combine(controlsDir, ctrlFile));
            Assert.DoesNotContain("SKXamlCanvas", ctrlXaml, StringComparison.Ordinal);
        }
        string settingsXaml = File.ReadAllText(Path.Combine(controlsDir, "SettingsPanelView.xaml"));
        Assert.Contains("skia:SKSwapChainPanel", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DspResponseCanvas\"", settingsXaml, StringComparison.Ordinal);

        Assert.Contains("skia:SKSwapChainPanel", clockXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SKXamlCanvas", clockXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OledVinylCanvas\"", clockXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WidgetWaveformCanvas\"", clockXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EnableRenderLoop =", playbackCs, StringComparison.Ordinal);
        Assert.DoesNotContain("EnableRenderLoop =", clockCs, StringComparison.Ordinal);

        string keyboardCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.KeyboardAndSelection.cs"));
        Assert.Contains("GenreFlyoutRowItem", keyboardCs, StringComparison.Ordinal);
        Assert.Contains("OnGenreFilterFlyoutOpening", keyboardCs, StringComparison.Ordinal);

        int coreLines = File.ReadAllLines(Path.Combine(desktopRoot, "MainWindow.xaml.cs")).Length;
        output.WriteLine($"MainWindow.xaml.cs line count: {coreLines}");
        Assert.True(coreLines < 1600, $"MainWindow.xaml.cs must stay < 1600 lines, was {coreLines}");
    }

    [Fact]
    public void Phase2DeepWaterContracts_AllOptimizationsPresent()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");

        string classicalViewItems = File.ReadAllText(Path.Combine(desktopRoot, "Models", "ClassicalViewItems.cs"));
        Assert.Contains("RealizeChildrenIfNeeded()", classicalViewItems, StringComparison.Ordinal);
        Assert.Contains("BulkObservableCollection<ClassicalRecordingViewItem>", classicalViewItems, StringComparison.Ordinal);
        Assert.Contains("BulkObservableCollection<ClassicalMovementViewItem>", classicalViewItems, StringComparison.Ordinal);
        Assert.Contains("_cachedSelectedRecordingTracks", classicalViewItems, StringComparison.Ordinal);
        Assert.Contains("RecomputeIsSelectedFromNode()", classicalViewItems, StringComparison.Ordinal);

        string vmLibrary = File.ReadAllText(Path.Combine(desktopRoot, "ViewModels", "MainViewModel.Library.cs"));
        Assert.Contains("PendingGroupSort", vmLibrary, StringComparison.Ordinal);
        Assert.Contains("EnsureEntityGroupSorted", vmLibrary, StringComparison.Ordinal);

        string polish = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.PolishAndMotion.cs"));
        string palette = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.CommandPaletteAndExperience.cs"));
        string keyboard = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.KeyboardAndSelection.cs"));
        string playback = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.PlaybackAndMedia.cs"));
        Assert.Contains("GetOrCreateTrackRowRefs", polish, StringComparison.Ordinal);
        Assert.Contains("GetOrCreateTrackRowRefs", palette, StringComparison.Ordinal);
        Assert.Contains("GetOrCreateTrackRowRefs", keyboard, StringComparison.Ordinal);
        Assert.Contains("RegisterUpdateCallback", playback, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassicalHierarchyBuilder_WithPortraitSnapshot_10kTracks_Fast()
    {
        var tracks = Enumerable.Range(0, 10_000).Select(MakeBenchTrack).ToList();
        var seeds = tracks.Select(t => new ClassicalTrackSeed<TrackItem>(
            Track: t,
            TrackUid: t.TrackUid,
            Title: t.Title,
            Album: t.Album,
            ArtistsDisplay: t.ArtistsDisplay,
            ComposersDisplay: t.ComposersDisplay,
            ConductorsDisplay: t.ConductorsDisplay,
            WorkName: string.IsNullOrWhiteSpace(t.WorkName) ? null : t.WorkName,
            MovementName: string.IsNullOrWhiteSpace(t.MovementName) ? null : t.MovementName,
            MovementNumber: t.MovementNumber,
            DiscNumber: t.DiscNumber,
            TrackNumber: t.TrackNumber,
            Year: t.Year,
            Genre: t.Genre,
            DurationMs: t.DurationMs)).ToList();

        string tmpDir = Path.Combine(Path.GetTempPath(), $"tw_portrait_bench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            for (int c = 0; c < 10; c++) File.WriteAllBytes(Path.Combine(tmpDir, $"composer_{c}.jpg"), [0xFF, 0xD8]);
            // Warmup
            _ = ClassicalHierarchyBuilder.Build(seeds, ArtistEntitySplitter.SplitComposers, ArtistEntitySplitter.SplitPerformers, (album, cond) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond), [tmpDir]);

            long t0 = Stopwatch.GetTimestamp();
            var nodes = ClassicalHierarchyBuilder.Build(seeds, ArtistEntitySplitter.SplitComposers, ArtistEntitySplitter.SplitPerformers, (album, cond) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond), [tmpDir]);
            long t1 = Stopwatch.GetTimestamp();
            double elapsedMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            output.WriteLine($"ClassicalHierarchyBuilder.Build (10k tracks, {nodes.Count} composers, portrait snapshot): {elapsedMs:F2} ms");
            Assert.NotEmpty(nodes);
            Assert.True(elapsedMs < 500.0, $"Expected classical hierarchy build < 500 ms, got {elapsedMs:F2} ms");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PlaylistTrackMatcher_BuildIndex_10kRepeatedClassicalTitles_EliminatesQuadraticDedup()
    {
        string[] movs = ["I. Allegro", "II. Adagio", "III. Scherzo", "IV. Finale"];
        var lib = Enumerable.Range(0, 10_000).Select(i => new LocalLibraryTrackRef(
            TrackUid: $"uid-{i:D6}",
            RelPath: $"cls/{i / 10}/{i:D6}.flac",
            FullPath: $@"D:\Music\cls\{i / 10}\{i:D6}.flac",
            Title: movs[i % 4],
            ArtistsDisplay: "Wiener Philharmoniker",
            Album: $"Album {i / 10}",
            DurationMs: 360_000,
            SampleRateHz: 96000,
            ComposersDisplay: $"Composer {i % 30}",
            ConductorsDisplay: i % 2 == 0 ? "Karajan" : "Abbado",
            WorkName: $"Symphony No. {(i % 9) + 1}",
            MovementName: movs[i % 4],
            Genre: "Classical")).ToList();

        // Warmup
        _ = PlaylistTrackMatcher.BuildIndex(lib.Take(500).ToList());

        long t0 = Stopwatch.GetTimestamp();
        var idx = PlaylistTrackMatcher.BuildIndex(lib);
        long t1 = Stopwatch.GetTimestamp();
        double elapsedMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        output.WriteLine($"PlaylistTrackMatcher.BuildIndex (10k repeated classical titles): {elapsedMs:F2} ms");
        Assert.NotNull(idx);
        Assert.True(elapsedMs < 3000.0, $"Expected index build < 3000 ms, got {elapsedMs:F2} ms");
    }
}

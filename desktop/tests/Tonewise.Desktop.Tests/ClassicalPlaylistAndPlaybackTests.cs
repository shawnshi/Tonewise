using Tonewise.Desktop.Models;
using Tonewise.Desktop.Services;
using Tonewise.Interop;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class ClassicalPlaylistAndPlaybackTests
{
    [Fact]
    public void AutoDj_KeepsMultiMovementSymphonyAtomicAcrossPoolsAndSmoothing()
    {
        var candidates = new List<AutoDjTrackCandidate>
        {
            // Beethoven Symphony No. 5 across 4 movements with conflicting play counts and tempos,
            // same conductor (normally maxPerArtist = 2 would chop off movements 3 & 4).
            new(
                "sym_m3",
                "Symphony No. 5 - III. Allegro",
                "Herbert von Karajan",
                EffectivePlayCount: 0,
                Rating: 5,
                TempoBpm: 145,
                TempoBucket: "Fast",
                DjEnergy: "high",
                DjVocals: "instrumental",
                ["focus"],
                ["Energetic"],
                WorkKey: "symphony no. 5 (karajan)|herbert von karajan::symphony no. 5",
                MovementNumber: 3,
                DiscNumber: 1,
                TrackNumber: 3,
                RelPath: "Karajan/03.flac"),
            new(
                "sym_m1",
                "Symphony No. 5 - I. Allegro con brio",
                "Herbert von Karajan",
                EffectivePlayCount: 8,
                Rating: 5,
                TempoBpm: 108,
                TempoBucket: "Moderate",
                DjEnergy: "high",
                DjVocals: "instrumental",
                ["focus"],
                ["Dramatic"],
                WorkKey: "symphony no. 5 (karajan)|herbert von karajan::symphony no. 5",
                MovementNumber: 1,
                DiscNumber: 1,
                TrackNumber: 1,
                RelPath: "Karajan/01.flac"),
            new(
                "sym_m2",
                "Symphony No. 5 - II. Andante con moto",
                "Herbert von Karajan",
                EffectivePlayCount: 1,
                Rating: 5,
                TempoBpm: 62,
                TempoBucket: "Slow",
                DjEnergy: "low",
                DjVocals: "instrumental",
                ["focus"],
                ["Calm"],
                WorkKey: "symphony no. 5 (karajan)|herbert von karajan::symphony no. 5",
                MovementNumber: 2,
                DiscNumber: 1,
                TrackNumber: 2,
                RelPath: "Karajan/02.flac"),
            new(
                "sym_m4",
                "Symphony No. 5 - IV. Allegro",
                "Herbert von Karajan",
                EffectivePlayCount: 4,
                Rating: 5,
                TempoBpm: 132,
                TempoBucket: "Fast",
                DjEnergy: "high",
                DjVocals: "instrumental",
                ["focus"],
                ["Triumphant"],
                WorkKey: "symphony no. 5 (karajan)|herbert von karajan::symphony no. 5",
                MovementNumber: 4,
                DiscNumber: 1,
                TrackNumber: 4,
                RelPath: "Karajan/04.flac"),
            new("pop_1", "Pop One", "Artist A", 5, 4, 100, "Moderate", "medium", "vocal", ["pop"], ["Calm"]),
            new("pop_2", "Pop Two", "Artist B", 5, 4, 102, "Moderate", "medium", "vocal", ["pop"], ["Calm"]),
            new("pop_3", "Pop Three", "Artist C", 0, 4, 98, "Moderate", "medium", "vocal", ["pop"], ["Calm"]),
            new("pop_4", "Pop Four", "Artist D", 0, 4, 104, "Moderate", "medium", "vocal", ["pop"], ["Calm"]),
        };

        var result = AutoDjPlaylistGenerator.Generate(
            candidates,
            new DateTime(2026, 11, 19, 10, 0, 0, DateTimeKind.Local),
            targetCount: 8,
            randomSeed: 7);

        Assert.Equal(8, result.OrderedTrackUids.Count);
        int m1Pos = result.OrderedTrackUids.ToList().IndexOf("sym_m1");
        Assert.True(m1Pos >= 0);
        Assert.Equal(
            new[] { "sym_m1", "sym_m2", "sym_m3", "sym_m4" },
            result.OrderedTrackUids.Skip(m1Pos).Take(4).ToArray());
    }

    [Fact]
    public void ReplayGainDynamic_PrefersAlbumGainWithinContiguousClassicalWorkEvenWhenShuffled()
    {
        var workAlb = "Beethoven 5 (Karajan)";
        var workKey = WorkAwareShuffleEngine.BuildWorkBlockKey(
            "Symphony No. 5", workAlb, WorkAwareShuffleEngine.BuildAlbumScope(workAlb, "Karajan"));

        var queue = new[]
        {
            (Album: "Pop Singles", WorkKey: (string?)null),
            (Album: workAlb, WorkKey: workKey),
            (Album: workAlb, WorkKey: workKey),
            (Album: "Rock Mix", WorkKey: (string?)null),
        };

        // Playing Mvt 1 inside WorkShuffle (isShuffleEnabled = true) -> uses Album Gain
        Assert.True(ReplayGainResolver.ShouldUseAlbumReplayGain(
            isShuffleEnabled: true,
            queueCount: queue.Length,
            currentIndex: 1,
            albumAt: i => queue[i].Album,
            workKeyAt: i => queue[i].WorkKey,
            currentAlbum: workAlb,
            currentWorkKey: workKey));

        // Playing standalone Pop Singles in mixed queue -> uses Track Gain
        Assert.False(ReplayGainResolver.ShouldUseAlbumReplayGain(
            isShuffleEnabled: true,
            queueCount: queue.Length,
            currentIndex: 0,
            albumAt: i => queue[i].Album,
            workKeyAt: i => queue[i].WorkKey,
            currentAlbum: "Pop Singles",
            currentWorkKey: null));

        // Playing single pop album unshuffled -> Album Gain; shuffled -> Track Gain
        var singlePopAlbum = new[] { ("Abbey Road", (string?)null), ("Abbey Road", (string?)null) };
        Assert.True(ReplayGainResolver.ShouldUseAlbumReplayGain(
            false, 2, 0, i => singlePopAlbum[i].Item1, i => singlePopAlbum[i].Item2, "Abbey Road", null));
        Assert.False(ReplayGainResolver.ShouldUseAlbumReplayGain(
            true, 2, 0, i => singlePopAlbum[i].Item1, i => singlePopAlbum[i].Item2, "Abbey Road", null));
    }

    [Fact]
    public void WorkAwareShuffleEngine_SeparatesIdenticalAlbumTitlesByConductorAndOrdersByDiscAndNaturalPath()
    {
        string scopeKarajan = WorkAwareShuffleEngine.BuildAlbumScope("Symphony No. 5", "Herbert von Karajan");
        string scopeBernstein = WorkAwareShuffleEngine.BuildAlbumScope("Symphony No. 5", "Leonard Bernstein");
        Assert.NotEqual(scopeKarajan, scopeBernstein);

        var list = new List<ShuffleTrackDescriptor>
        {
            new("k_10", "Symphony No. 5", "Symphony No. 5", MovementNumber: null, "CD2/10 Finale.flac", scopeKarajan, DiscNumber: 2, TrackNumber: 10),
            new("k_2", "Symphony No. 5", "Symphony No. 5", MovementNumber: null, "CD2/2 Scherzo.flac", scopeKarajan, DiscNumber: 2, TrackNumber: 2),
            new("k_1", "Symphony No. 5", "Symphony No. 5", MovementNumber: null, "CD1/01 Allegro.flac", scopeKarajan, DiscNumber: 1, TrackNumber: 1),
            new("b_1", "Symphony No. 5", "Symphony No. 5", MovementNumber: 1, "Bernstein/01.flac", scopeBernstein, DiscNumber: 1, TrackNumber: 1),
            new("b_2", "Symphony No. 5", "Symphony No. 5", MovementNumber: 2, "Bernstein/02.flac", scopeBernstein, DiscNumber: 1, TrackNumber: 2),
        };

        int[] order = WorkAwareShuffleEngine.BuildWorkAwareOrder(list, anchorIndex: 2, new Random(19));
        var uids = order.Select(i => list[i].TrackUid).ToArray();

        // Anchor block (Karajan) stays together and in Disc -> NaturalPath/Track order (1 -> 2 -> 10),
        // strictly separate from Bernstein's identically titled album.
        Assert.Equal(new[] { "k_1", "k_2", "k_10", "b_1", "b_2" }, uids);
    }

    [Fact]
    public void ClassicalAbSwitch_MatchesByMovementNumberAndReplacesWorkBlockInQueue()
    {
        var queue = new[]
        {
            new TrackItem("pop0", "h0", "p.flac", "/p.flac", "Intro Pop", "Alb0", "Pop", "", "", "", "Pop", 2020, 44100, 180_000, null, [], null, null, null, null, [], 0, 0),
            new TrackItem("k_m1", "h1", "k1.flac", "/k1.flac", "I. Allegro", "Beethoven 5 (Karajan)", "BPO", "Beethoven", "Karajan", "Sym 5 — I", "Classical", 1963, 44100, 420_000, null, [], null, null, null, null, [], 5, 0, WorkName: "Symphony No. 5", MovementName: "I. Allegro", MovementNumber: 1),
            new TrackItem("k_m2", "h2", "k2.flac", "/k2.flac", "II. Andante", "Beethoven 5 (Karajan)", "BPO", "Beethoven", "Karajan", "Sym 5 — II", "Classical", 1963, 44100, 600_000, null, [], null, null, null, null, [], 5, 0, WorkName: "Symphony No. 5", MovementName: "II. Andante", MovementNumber: 2),
            new TrackItem("pop1", "h3", "p1.flac", "/p1.flac", "Outro Pop", "Alb1", "Pop", "", "", "", "Pop", 2021, 44100, 200_000, null, [], null, null, null, null, [], 0, 0),
        };
        var bernsteinWork = new[]
        {
            new TrackItem("b_m1", "h4", "b1.flac", "/b1.flac", "I. Allegro con brio", "Beethoven 5 (Bernstein)", "VPO", "Beethoven", "Bernstein", "Sym 5 — I", "Classical", 1980, 44100, 440_000, null, [], null, null, null, null, [], 5, 0, WorkName: "Symphony No. 5", MovementName: "I. Allegro con brio", MovementNumber: 1),
            new TrackItem("b_m2", "h5", "b2.flac", "/b2.flac", "II. Andante con moto", "Beethoven 5 (Bernstein)", "VPO", "Beethoven", "Bernstein", "Sym 5 — II", "Classical", 1980, 44100, 610_000, null, [], null, null, null, null, [], 5, 0, WorkName: "Symphony No. 5", MovementName: "II. Andante con moto", MovementNumber: 2),
        };

        var library = queue.Concat(bernsteinWork).ToList();
        var alts = ClassicalAbSwitchHelper.FindAlternateRecordings(
            queue[2],
            library,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.MovementName,
            t => t.MovementNumber,
            t => WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.ConductorsDisplay));

        Assert.Single(alts);
        Assert.Equal("b_m2", alts[0].TrackUid);

        var (updated, newIdx) = ClassicalAbSwitchHelper.ReplaceWorkBlockInQueue(
            queue,
            currentIndex: 2,
            targetTrack: alts[0],
            targetWorkOrderedTracks: bernsteinWork,
            t => t.TrackUid,
            t => t.WorkName,
            t => WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.ConductorsDisplay));

        Assert.Equal(2, newIdx);
        Assert.Equal(new[] { "pop0", "b_m1", "b_m2", "pop1" }, updated.Select(t => t.TrackUid).ToArray());
    }

    [Fact]
    public void TrackItem_ClassifyIsClassical_DoesNotMisclassifyPopOrSoundtrackWithComposer()
    {
        Assert.False(TrackItem.ClassifyIsClassical("Pop", "", "Max Martin", ""));
        Assert.False(TrackItem.ClassifyIsClassical("Anime; Soundtrack", "", "Hiroyuki Sawano", ""));
        Assert.True(TrackItem.ClassifyIsClassical("Classical", "", "", ""));
        Assert.True(TrackItem.ClassifyIsClassical("Pop", "Goldberg Variations", "J.S. Bach", ""));
        Assert.True(TrackItem.ClassifyIsClassical("", "", "Johannes Brahms", ""));
        Assert.True(TrackItem.ClassifyIsClassical("Orchestral", "", "", "Carlos Kleiber"));
        Assert.False(TrackItem.ClassifyIsClassical("R&B", "End of Time", "Beyoncé", ""));
        Assert.False(TrackItem.ClassifyIsClassical("Jazz", "Stella by Starlight", "Victor Young", ""));
        Assert.False(TrackItem.ClassifyIsClassical("Cantopop", "海闊天空", "黃家駒", ""));
        Assert.False(TrackItem.ClassifyIsClassical("Soundtrack", "The Girl Who Fell from the Sky", "久石譲", ""));
        Assert.False(TrackItem.ClassifyIsClassical("New Age", "Only Time", "Enya", ""));
        Assert.False(TrackItem.ClassifyIsClassical("Traditional", "Ave Verum Corpus", "Côr Meibion Caernarfon", ""));
    }

    [Fact]
    public void PlaylistMatcher_And_PathParser_HandleClassicalFormats()
    {
        Assert.Equal((2, 3), LibraryStore.ParseDiscAndTrackFromRelPath("Beethoven/CD2/03 Scherzo.flac"));
        Assert.Equal((1, 2), LibraryStore.ParseDiscAndTrackFromRelPath("Karajan/1-02 Adagio.flac"));

        var library = new[]
        {
            new LocalLibraryTrackRef(
                TrackUid: "u1",
                RelPath: "Beethoven/01.flac",
                FullPath: @"D:\Music\Beethoven\01.flac",
                Title: "I. Allegro con brio",
                ArtistsDisplay: "Berliner Philharmoniker",
                Album: "Symphony No. 5",
                DurationMs: 420_000,
                SampleRateHz: 96000,
                ComposersDisplay: "Ludwig van Beethoven",
                ConductorsDisplay: "Herbert von Karajan",
                WorkName: "Symphony No. 5 in C Minor",
                MovementName: "I. Allegro con brio"),
        };

        var seeds = new[]
        {
            new ImportedTrackSeed(
                Title: "Beethoven: Symphony No. 5 in C Minor - I. Allegro con brio",
                Artist: "Ludwig van Beethoven; Herbert von Karajan",
                Album: "Symphony No. 5"),
        };

        var resolved = PlaylistTrackMatcher.ResolveSeeds(seeds, library);
        Assert.Single(resolved);
        Assert.True(resolved[0].IsLocalMatched);
        Assert.Equal("u1", resolved[0].MatchedTrackUid);
    }

    [Fact]
    public void CoreFfi_EvaluateScene_KeepsClassicalWorksAtomicUnderEnergyArc()
    {
        const string sceneJson = """
            {
              "id": "classical_arc",
              "title": "Classical Energy Arc",
              "updated_at_ms": 0,
              "sort_arc": "energy_asc",
              "tempo_null_passthrough": true,
              "rule": {
                "predicate": {
                  "field": "composer",
                  "op": "in",
                  "values": ["Beethoven", "Chopin"]
                }
              }
            }
            """;
        const string tracksJson = """
            [
              {
                "track_uid": "sym_m2",
                "title": "Sym 5 II",
                "dj_energy": "low",
                "work_key": "beethoven_sym5",
                "movement_order": 2,
                "composers": ["Ludwig van Beethoven"]
              },
              {
                "track_uid": "chopin_mid",
                "title": "Ballade",
                "dj_energy": "medium",
                "composers": ["Frederic Chopin"]
              },
              {
                "track_uid": "sym_m1",
                "title": "Sym 5 I",
                "dj_energy": "high",
                "work_key": "beethoven_sym5",
                "movement_order": 1,
                "composers": ["Ludwig van Beethoven"]
              }
            ]
            """;

        var uids = TonewiseCoreClient.EvaluateScene(sceneJson, tracksJson);
        Assert.Equal(3, uids.Count);
        int posM1 = uids.ToList().IndexOf("sym_m1");
        Assert.True(posM1 >= 0);
        Assert.Equal("sym_m2", uids[posM1 + 1]);
    }

    [Fact]
    public void CoreFfi_EvaluateScene_ExpandsPartialWorkUnderFlatAndOrdersByDiscMovementTrack()
    {
        const string sceneJson = """
            {
              "id": "flat_expand",
              "title": "Flat Partial Work Expand",
              "updated_at_ms": 0,
              "sort_arc": "flat",
              "tempo_null_passthrough": true,
              "rule": {
                "predicate": {
                  "field": "dj_energy",
                  "op": "eq",
                  "values": ["low"]
                }
              }
            }
            """;
        const string tracksJson = """
            [
              {
                "track_uid": "cd2_m1",
                "title": "Act II.1",
                "dj_energy": "high",
                "work_key": "opera|cond::figaro",
                "disc_number": 2,
                "movement_order": 1,
                "track_number": 1
              },
              {
                "track_uid": "cd1_m2",
                "title": "Act I.2",
                "dj_energy": "low",
                "work_key": "opera|cond::figaro",
                "disc_number": 1,
                "movement_order": 2,
                "track_number": 2
              },
              {
                "track_uid": "cd1_m1",
                "title": "Act I.1",
                "dj_energy": "medium",
                "work_key": "opera|cond::figaro",
                "disc_number": 1,
                "movement_order": 1,
                "track_number": 1
              }
            ]
            """;

        var uids = TonewiseCoreClient.EvaluateScene(sceneJson, tracksJson);
        Assert.Equal(new[] { "cd1_m1", "cd1_m2", "cd2_m1" }, uids.ToArray());
    }

    [Fact]
    public void AutoDj_DoesNotTruncateSingleLongWorkExceedingTargetCount()
    {
        string scope = WorkAwareShuffleEngine.BuildAlbumScope("Partitas", "Andras Schiff");
        string workKey = WorkAwareShuffleEngine.BuildWorkBlockKey("Partita No. 4", "Partitas", scope)!;
        var candidates = Enumerable.Range(1, 6)
            .Reverse()
            .Select(m => new AutoDjTrackCandidate(
                $"p4_{m}",
                $"Partita No. 4 - {m}",
                "Andras Schiff",
                EffectivePlayCount: 2,
                Rating: 5,
                TempoBpm: 95,
                TempoBucket: "Moderate",
                DjEnergy: "low",
                DjVocals: "instrumental",
                ["focus"],
                ["Calm"],
                WorkKey: workKey,
                MovementNumber: m,
                DiscNumber: 1,
                TrackNumber: m,
                RelPath: $"Bach/0{m}.flac"))
            .ToList();

        var res = AutoDjPlaylistGenerator.Generate(
            candidates,
            new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Local),
            targetCount: 4,
            randomSeed: 3);

        Assert.Equal(new[] { "p4_1", "p4_2", "p4_3", "p4_4", "p4_5", "p4_6" }, res.OrderedTrackUids.ToArray());
    }

    [Fact]
    public void SleepTimer_EndOfWork_StopsOnWrapAroundAndDifferentWork()
    {
        var timer = new SleepTimerEngine();
        string workA = "album_a|karajan::symphony no. 5";
        string workB = "album_b|kleiber::symphony no. 7";
        timer.SetEndOfWork(workA);

        Assert.False(timer.WillStopAtTransition(workA, workA, isQueueWrapAround: false));
        Assert.True(timer.WillStopAtTransition(workA, workA, isQueueWrapAround: true));
        Assert.True(timer.ShouldStopAtTrackTransition(workA, workA, isQueueWrapAround: true));
        Assert.Equal(SleepTimerMode.Off, timer.Mode);

        timer.SetEndOfWork(workA);
        Assert.True(timer.ShouldStopAtTrackTransition(workA, workB, isQueueWrapAround: false));
    }

    [Fact]
    public void QuickplayAggregator_AndPinMatcher_OrderMovementsAndScopeConductorWorks()
    {
        var seeds = new[]
        {
            new QuickplayTrackSeed("m2", "II. Adagio", "Compilations", "BPO", "Symphony No. 9", "Karajan", 5, 3, 2000L, 2000L, 1977, null, DiscNumber: 1, MovementNumber: 2, TrackNumber: 2),
            new QuickplayTrackSeed("m1", "I. Allegro", "Compilations", "BPO", "Symphony No. 9", "Karajan", 5, 3, 1000L, 1000L, 1977, null, DiscNumber: 1, MovementNumber: 1, TrackNumber: 1),
            new QuickplayTrackSeed("b1", "I. Allegro", "Compilations", "VPO", "Symphony No. 9", "Bernstein", 4, 1, 500L, 500L, 1980, null, DiscNumber: 1, MovementNumber: 1, TrackNumber: 3),
        };

        var (hist, _, _) = QuickplayAggregator.BuildAll(seeds, nowMs: 3000L, maxCount: 8);
        Assert.Equal(2, hist.Count);
        Assert.Equal(new[] { "m1", "m2" }, hist[0].TrackUids.ToArray());

        string karajanKey = WorkAwareShuffleEngine.BuildWorkBlockKey(
            "Symphony No. 9",
            "Compilations",
            WorkAwareShuffleEngine.BuildAlbumScope("Compilations", "Karajan"))!;
        var scopedPin = new QuickplayPinRecord("work::" + karajanKey, "work", karajanKey, "Symphony No. 9", "Karajan", null, 0, 0);

        Assert.True(QuickplayPinMatcher.MatchesTrack(scopedPin, "m1", "Compilations", "Symphony No. 9", "Classical", "BPO", "Beethoven", "Karajan", "Comp", "01.flac"));
        Assert.False(QuickplayPinMatcher.MatchesTrack(scopedPin, "b1", "Compilations", "Symphony No. 9", "Classical", "VPO", "Beethoven", "Bernstein", "Comp", "03.flac"));
    }

    [Fact]
    public void EnqueueNext_SkipsRemainingMovementsOfCurrentWork()
    {
        var queue = new[]
        {
            (Uid: "m1", Album: "Alb", Work: "Sym 5", Cond: "Karajan"),
            (Uid: "m2", Album: "Alb", Work: "Sym 5", Cond: "Karajan"),
            (Uid: "m3", Album: "Alb", Work: "Sym 5", Cond: "Karajan"),
            (Uid: "other", Album: "Alb", Work: "Overture", Cond: "Karajan"),
        };

        int insertIdx = WorkAwareShuffleEngine.ComputeWorkSafeInsertNextIndex(
            queue,
            0,
            x => x.Work,
            x => x.Album,
            x => WorkAwareShuffleEngine.BuildAlbumScope(x.Album, x.Cond));
        Assert.Equal(3, insertIdx);
    }

    private sealed record ScopeTestTrack(
        string Uid,
        string Title,
        string Album,
        string AlbumArtist,
        string Conductor,
        string? WorkName,
        int? MovementNumber,
        int DiscNumber,
        int TrackNumber,
        string Genre = "Classical");

    [Fact]
    public void BuildAlbumScope_WithAlbumArtist_SeparatesIdenticalTitleSoloRecordings()
    {
        var tracks = new List<ScopeTestTrack>
        {
            new("g2", "Var. II", "Goldberg Variations", "Glenn Gould", "", "Goldberg Variations, BWV 988", 2, 1, 2),
            new("p1", "Var. I", "Goldberg Variations", "Murray Perahia", "", "Goldberg Variations, BWV 988", 1, 1, 1),
            new("g1", "Var. I", "Goldberg Variations", "Glenn Gould", "", "Goldberg Variations, BWV 988", 1, 1, 1),
            new("p2", "Var. II", "Goldberg Variations", "Murray Perahia", "", "Goldberg Variations, BWV 988", 2, 1, 2),
        };

        var scopeGould = WorkAwareShuffleEngine.BuildAlbumScope("Goldberg Variations", "", "Glenn Gould");
        var scopePerahia = WorkAwareShuffleEngine.BuildAlbumScope("Goldberg Variations", "", "Murray Perahia");
        Assert.NotEqual(scopeGould, scopePerahia);

        // WorkAwareShuffle keeps both recordings contiguous and un-interleaved in movement order
        var descriptors = tracks.Select(t => new ShuffleTrackDescriptor(
            t.Uid,
            t.Album,
            t.WorkName ?? "",
            t.MovementNumber,
            $"{t.Uid}.flac",
            WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.Conductor, t.AlbumArtist),
            t.DiscNumber,
            t.TrackNumber)).ToList();
        var shuffled = WorkAwareShuffleEngine.BuildWorkAwareOrder(descriptors, -1, new Random(13))
            .Select(i => tracks[i].Uid)
            .ToList();
        int g1Idx = shuffled.IndexOf("g1");
        int p1Idx = shuffled.IndexOf("p1");
        Assert.Equal("g2", shuffled[g1Idx + 1]);
        Assert.Equal("p2", shuffled[p1Idx + 1]);

        // AutoDjPlaylistGenerator keeps each recording separate and ordered
        var candidates = tracks.Select(t => new AutoDjTrackCandidate(
            TrackUid: t.Uid,
            Title: t.Title,
            Artist: t.AlbumArtist,
            EffectivePlayCount: 3,
            Rating: 5,
            TempoBpm: 90,
            TempoBucket: "Moderate",
            DjEnergy: "low",
            DjVocals: "instrumental",
            DjScene: ["focus"],
            Moods: ["calm"],
            WorkKey: WorkAwareShuffleEngine.BuildWorkBlockKey(
                t.WorkName,
                t.Album,
                WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.Conductor, t.AlbumArtist)),
            MovementNumber: t.MovementNumber,
            DiscNumber: t.DiscNumber,
            TrackNumber: t.TrackNumber)).ToList();
        var djRes = AutoDjPlaylistGenerator.Generate(candidates, new DateTime(2026, 11, 18, 10, 0, 0), targetCount: 4, randomSeed: 13);
        int dg1 = djRes.OrderedTrackUids.ToList().IndexOf("g1");
        int dp1 = djRes.OrderedTrackUids.ToList().IndexOf("p1");
        Assert.Equal("g2", djRes.OrderedTrackUids[dg1 + 1]);
        Assert.Equal("p2", djRes.OrderedTrackUids[dp1 + 1]);

        // FiveDimBitmaskEvaluator keeps Gould and Perahia separate when AlbumArtist selector is provided
        var idx = FiveDimBitmaskEvaluator.BuildIndex(
            tracks,
            t => t.Uid,
            t => t.WorkName,
            t => t.Album,
            t => t.Conductor,
            _ => ["focus"],
            _ => "instrumental",
            _ => "low",
            _ => "Moderate",
            _ => ["calm"],
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            _ => 0L,
            getAlbumArtist: t => t.AlbumArtist,
            getTitle: t => t.Title);
        var evaluated = FiveDimBitmaskEvaluator.Evaluate(idx, new FiveDimFilterQuery(SortArc: "flat"), 10_000L, expandWholeWorks: true)
            .Select(t => t.Uid)
            .ToList();
        int eg1 = evaluated.IndexOf("g1");
        int ep1 = evaluated.IndexOf("p1");
        Assert.Equal("g2", evaluated[eg1 + 1]);
        Assert.Equal("p2", evaluated[ep1 + 1]);
    }

    [Fact]
    public void ResolveEffectiveWorkAndMovement_FallsBackToRomanNumeralsInTitle()
    {
        var tracks = new List<ScopeTestTrack>
        {
            new("m4", "IV. Finale", "Sonatas", "Argerich", "", "", null, 1, 0),
            new("m2", "II. Adagio", "Sonatas", "Argerich", "", "Piano Sonata No. 1", null, 1, 0),
            new("m3", "III. Scherzo", "Sonatas", "Argerich", "", "Piano Sonata No. 1", null, 1, 0),
            new("m1", "I. Allegro", "Sonatas", "Argerich", "", "Piano Sonata No. 1", null, 1, 0),
        };

        var r1 = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement("I. Allegro", "Piano Sonata No. 1", null, null, "Classical");
        var r2 = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement("II. Adagio", "Piano Sonata No. 1", null, null, "Classical");
        var r3 = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement("III. Scherzo", "Piano Sonata No. 1", null, null, "Classical");
        var r4 = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement("IV. Finale", "Piano Sonata No. 1", null, null, "Classical");
        Assert.Equal(1, r1.MovementNumber);
        Assert.Equal(2, r2.MovementNumber);
        Assert.Equal(3, r3.MovementNumber);
        Assert.Equal(4, r4.MovementNumber);

        // Derived work + movement when WorkName is completely empty
        var derived = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement(
            "Symphony No. 5: IV. Finale", "", null, null, "Classical", "Beethoven", "Karajan");
        Assert.False(string.IsNullOrWhiteSpace(derived.WorkName));
        Assert.Equal(4, derived.MovementNumber);

        var idx = FiveDimBitmaskEvaluator.BuildIndex(
            tracks.Take(4).Select((t, i) => i == 0 ? t with { WorkName = "Piano Sonata No. 1" } : t).ToList(),
            t => t.Uid,
            t => t.WorkName,
            t => t.Album,
            t => t.Conductor,
            _ => ["focus"],
            _ => "instrumental",
            _ => "low",
            _ => "Moderate",
            _ => ["calm"],
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            _ => 0L,
            getAlbumArtist: t => t.AlbumArtist,
            getTitle: t => t.Title);
        var evaluated = FiveDimBitmaskEvaluator.Evaluate(idx, new FiveDimFilterQuery(SortArc: "flat"), 10_000L, expandWholeWorks: true)
            .Select(t => t.Uid)
            .ToList();
        Assert.Equal(["m1", "m2", "m3", "m4"], evaluated);
    }

    [Fact]
    public void AvoidLeadingRepeatPreservingWorkBlock_SingleWorkQueue_PreservesMovementOrder()
    {
        var singleWork = new List<ShuffleTrackDescriptor>
        {
            new("m1", "Beethoven 5", "Symphony No. 5", 1, "01.flac"),
            new("m2", "Beethoven 5", "Symphony No. 5", 2, "02.flac"),
            new("m3", "Beethoven 5", "Symphony No. 5", 3, "03.flac"),
            new("m4", "Beethoven 5", "Symphony No. 5", 4, "04.flac"),
        };
        string? prevKey = WorkAwareShuffleEngine.BuildWorkBlockKey("Symphony No. 5", "Beethoven 5");

        WorkAwareShuffleEngine.AvoidLeadingRepeatPreservingWorkBlock(
            singleWork,
            previousTrackUid: "m4",
            x => x.TrackUid,
            x => x.Album,
            x => x.WorkName,
            previousWorkKey: prevKey);

        Assert.Equal(["m1", "m2", "m3", "m4"], singleWork.Select(x => x.TrackUid).ToList());
    }

    [Fact]
    public void NowPlayingWorkMovementResolver_SortsMissingDiscZeroAfterDiscOne()
    {
        var items = new[]
        {
            (Uid: "unknown_disc", Work: "Suite", Alb: "Alb", Cond: "", Artist: "", Disc: 0, Mov: (int?)3, Track: 3, Title: "III"),
            (Uid: "disc1_m1", Work: "Suite", Alb: "Alb", Cond: "", Artist: "", Disc: 1, Mov: (int?)1, Track: 1, Title: "I"),
            (Uid: "disc1_m2", Work: "Suite", Alb: "Alb", Cond: "", Artist: "", Disc: 1, Mov: (int?)2, Track: 2, Title: "II"),
        };
        var resolved = NowPlayingWorkMovementResolver.ResolveMovements(
            items[1],
            items,
            isClassical: true,
            uidSelector: x => x.Uid,
            workNameSelector: x => x.Work,
            albumSelector: x => x.Alb,
            conductorSelector: x => x.Cond,
            albumArtistSelector: x => x.Artist,
            discNumberSelector: x => x.Disc,
            movementNumberSelector: x => x.Mov,
            trackNumberSelector: x => x.Track,
            movementNameSelector: x => x.Title,
            titleSelector: x => x.Title,
            durationMsSelector: _ => 180_000);

        Assert.Equal(["disc1_m1", "disc1_m2", "unknown_disc"], resolved.Select(x => x.Track.Uid).ToList());
    }
}

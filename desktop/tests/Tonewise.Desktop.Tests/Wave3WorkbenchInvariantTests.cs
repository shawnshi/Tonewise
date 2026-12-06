using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class Wave3WorkbenchInvariantTests
{
    [Fact]
    public void NaturalPathCompare_SatisfiesTransitivityWithFullWidthDigits()
    {
        // Previously char.IsDigit("０") grouped full-width digits as numeric "0" causing cycle "10" < "a" < "０" < "10"
        int cmp1 = WorkAwareShuffleEngine.NaturalPathCompare("10", "a");
        int cmp2 = WorkAwareShuffleEngine.NaturalPathCompare("a", "０");
        int cmp3 = WorkAwareShuffleEngine.NaturalPathCompare("10", "０");

        Assert.True(cmp1 < 0);
        Assert.True(cmp2 < 0);
        Assert.True(cmp3 < 0);
    }

    [Fact]
    public void ClassicalMetadataEngine_AbbreviateEnsemble_PrefersRsoAndGuardsTraversal()
    {
        Assert.Equal("Swedish RSO", ClassicalMetadataEngine.AbbreviateEnsemble("Swedish Radio Symphony Orchestra"));

        string root = Path.Combine(Path.GetTempPath(), $"tw_portrait_{Guid.NewGuid():N}");
        string secretDir = Path.GetDirectoryName(root)!;
        string secretName = $"secret_{Guid.NewGuid():N}";
        string secretFile = Path.Combine(secretDir, secretName + ".jpg");
        Directory.CreateDirectory(root);
        File.WriteAllText(secretFile, "x");
        try
        {
            string? resolved = ClassicalHierarchyBuilder.ResolveLocalComposerPortrait("../" + secretName, [root]);
            Assert.Null(resolved);
        }
        finally
        {
            try { File.Delete(secretFile); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ClassicalHierarchyBuilder_BuildByEnsemble_RetainsComposerConductors()
    {
        var tracks = new[]
        {
            new ClassicalTrackSeed<string>(
                Track: "t1",
                TrackUid: "u1",
                Title: "I. Allegro con brio",
                Album: "Beethoven: Symphony No. 5",
                ArtistsDisplay: "Leonard Bernstein; Wiener Philharmoniker",
                ComposersDisplay: "Ludwig van Beethoven",
                ConductorsDisplay: "Leonard Bernstein",
                WorkName: "Symphony No. 5 in C minor, Op. 67",
                MovementName: "I. Allegro con brio",
                MovementNumber: 1,
                DiscNumber: 1,
                TrackNumber: 1,
                Year: 1978,
                Genre: "Classical",
                DurationMs: 420_000)
        };

        var nodes = ClassicalHierarchyBuilder.BuildByEnsemble(
            tracks,
            ArtistEntitySplitter.SplitComposers,
            ArtistEntitySplitter.SplitPerformers,
            (album, conductors) => WorkAwareShuffleEngine.BuildAlbumScope(album, conductors));

        Assert.Contains(nodes, n => n.ComposerName.Contains("Vienna Philharmonic", StringComparison.OrdinalIgnoreCase));
        // If Bernstein is sole listed performer (no orchestra tag), he must not be stripped just for also being a composer!
        var soloConductorTracks = new[]
        {
            tracks[0] with { ArtistsDisplay = "Leonard Bernstein", ConductorsDisplay = "" }
        };
        var soloNodes = ClassicalHierarchyBuilder.BuildByEnsemble(
            soloConductorTracks,
            ArtistEntitySplitter.SplitComposers,
            ArtistEntitySplitter.SplitPerformers,
            (album, conductors) => WorkAwareShuffleEngine.BuildAlbumScope(album, conductors));
        Assert.Contains(soloNodes, n => n.ComposerName.Equals("Leonard Bernstein", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void QuickplayPinMatcherAndIndex_SupportPrefixedKeysAndRejectEmptyTarget()
    {
        var albumPrefixed = new QuickplayPinRecord("p1", "album", "album::Kind of Blue", "Kind of Blue", "Album", null, 0, 1);
        var workPrefixed = new QuickplayPinRecord("p2", "work", "work::Goldberg Variations", "Goldberg", "Work", null, 0, 1);
        var emptyArtist = new QuickplayPinRecord("p3", "artist", "   ", "Blank", "Artist", null, 0, 1);

        Assert.True(QuickplayPinMatcher.MatchesTrack(albumPrefixed, "u1", "Kind of Blue", "", "Jazz", "Miles Davis", "", "", "Jazz/KOB", "Jazz/KOB/01.flac"));
        Assert.True(QuickplayPinMatcher.MatchesTrack(workPrefixed, "u2", "Bach", "Goldberg Variations", "Classical", "Gould", "Bach", "", "Bach", "01.flac"));
        Assert.False(QuickplayPinMatcher.MatchesTrack(emptyArtist, "u1", "Kind of Blue", "", "Jazz", "Miles Davis", "", "", "Jazz/KOB", "Jazz/KOB/01.flac"));

        var idx = new QuickplayLookupIndex<string>(
            ["u1", "u2"],
            t => t,
            t => t == "u1" ? "Kind of Blue" : "Bach",
            t => t == "u1" ? "" : "Goldberg Variations",
            t => t == "u1" ? "Jazz" : "Classical",
            t => t == "u1" ? "Miles Davis" : "Gould",
            t => t == "u1" ? "" : "Bach",
            _ => "",
            t => t == "u1" ? "Jazz/KOB" : "Bach",
            t => t == "u1" ? "Jazz/KOB/01.flac" : "01.flac");

        Assert.Equal(["u1"], idx.MatchTracks(albumPrefixed).ToArray());
        Assert.Equal(["u2"], idx.MatchTracks(workPrefixed).ToArray());
        Assert.Empty(idx.MatchTracks(emptyArtist));
    }

    [Fact]
    public void ZuneMosaicWallState_HandlesCoprimeStrideAndNaNDelta()
    {
        var wall = new ZuneMosaicWallState();
        // Find a small layout where cell count n > 7 is divisible by 7 so naive stride=7 would collide
        for (int h = 100; h <= 600; h += 20)
        {
            wall.EnsureLayout(1200, h, 8);
            if (wall.Cells.Count > 7 && wall.Cells.Count % 7 == 0) break;
        }
        Assert.False(wall.Advance(double.NaN, 8));

        // Repeated manual swaps should transition more than (n / 7) distinct cells when n % 7 == 0
        int n = wall.Cells.Count;
        var transitionedOnce = new HashSet<int>();
        for (int step = 0; step < Math.Min(n, 10); step++)
        {
            wall.TriggerManualSwap(8);
            for (int i = 0; i < wall.Cells.Count; i++)
            {
                if (wall.Cells[i].IsTransitioning) transitionedOnce.Add(i);
            }
        }
        Assert.True(transitionedOnce.Count > 2);
    }

    [Fact]
    public void Guards_HandleFloatHalfLifeAbSwitchOverflowFiveDimAndInboxAudit()
    {
        Assert.Equal(0.5f, VinylMaterialMath.StepDampedValue(0.5f, 1.0f, 0.016, float.PositiveInfinity));
        Assert.Equal(0.5f, VinylMaterialMath.StepDampedValue(0.5f, 1.0f, 0.016, float.NaN));

        Assert.Equal(long.MaxValue, ClassicalAbSwitchHelper.ComputeTargetPositionMs(long.MaxValue, long.MaxValue, long.MaxValue));

        var uppercaseAll = new FiveDimFilterQuery(Scene: "ALL", Energy: "All", Vocals: "all", TempoBucket: "ALL", MoodCluster: "All", SortArc: "FLAT");
        Assert.False(FiveDimQueryBuilder.RequiresFilterOrSort(uppercaseAll));
        string json = FiveDimQueryBuilder.BuildSceneCardJson(uppercaseAll);
        Assert.DoesNotContain("ALL", json, StringComparison.Ordinal);

        Assert.True(InboxAuditEvaluator.MatchesMode("audit_missing_tempo", "Jazz", "", "", "Alb", "Pub", 1, "   ", 0.0, null, "vocal", 0, 1000));
        var counts = InboxAuditEvaluator.ComputeCounts([new InboxAuditTrackSeed("Jazz", "", "", "Alb", "Pub", 1, "  ", -1.0, null, "vocal", 0)], 1000);
        Assert.Equal(1, counts.MissingTempo);
    }
}

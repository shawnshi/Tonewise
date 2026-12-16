using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class NowPlaying10xUpgradeTests
{
    private sealed record DummyTrack(
        string TrackUid,
        string WorkName,
        string Album,
        string ConductorsDisplay,
        string AlbumArtist,
        int DiscNumber,
        int? MovementNumber,
        int TrackNumber,
        string MovementName,
        string Title,
        int DurationMs);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tonewise repository root.");
    }

    [Fact]
    public void NowPlayingBackdropModeCodec_NormalizesResolvesAndCyclesCorrectly()
    {
        Assert.Equal("auto", NowPlayingBackdropModeCodec.Normalize(null));
        Assert.Equal("auto", NowPlayingBackdropModeCodec.Normalize("invalid"));
        Assert.Equal("ambient", NowPlayingBackdropModeCodec.Normalize("AMBIENT"));
        Assert.Equal("mosaic", NowPlayingBackdropModeCodec.Normalize("Mosaic"));
        Assert.Equal("pure", NowPlayingBackdropModeCodec.Normalize("pure"));

        Assert.Equal("ambient", NowPlayingBackdropModeCodec.ResolveEffective("auto", isVinylMode: false, vinylUseAmbientBackdrop: false));
        Assert.Equal("ambient", NowPlayingBackdropModeCodec.ResolveEffective("auto", isVinylMode: true, vinylUseAmbientBackdrop: true));
        Assert.Equal("mosaic", NowPlayingBackdropModeCodec.ResolveEffective("auto", isVinylMode: true, vinylUseAmbientBackdrop: false));
        Assert.Equal("pure", NowPlayingBackdropModeCodec.ResolveEffective("pure", isVinylMode: true, vinylUseAmbientBackdrop: true));

        Assert.Equal("mosaic", NowPlayingBackdropModeCodec.NextExplicit("ambient"));
        Assert.Equal("pure", NowPlayingBackdropModeCodec.NextExplicit("mosaic"));
        Assert.Equal("ambient", NowPlayingBackdropModeCodec.NextExplicit("pure"));

        Assert.Equal("背景：纯黑", NowPlayingBackdropModeCodec.DisplayLabel("pure", isDarkTheme: true));
        Assert.Equal("背景：纯白", NowPlayingBackdropModeCodec.DisplayLabel("pure", isDarkTheme: false));
        Assert.Equal("背景：拼贴", NowPlayingBackdropModeCodec.DisplayLabel("mosaic", isDarkTheme: true));
        Assert.Equal("背景：光晕", NowPlayingBackdropModeCodec.DisplayLabel("ambient", isDarkTheme: true));
    }

    [Fact]
    public void NowPlayingWorkMovementResolver_IsolatesRecordingScopeAndOrdersMovements()
    {
        var current = new DummyTrack("m4", "Symphony No. 5", "Mahler 5 (DG 1993)", "Claudio Abbado", "", 1, 4, 4, "IV. Adagietto. Sehr langsam", "Symphony No. 5: IV. Adagietto", 618_000);
        var m1 = new DummyTrack("m1", "Symphony No. 5", "Mahler 5 (DG 1993)", "Claudio Abbado", "", 1, 1, 1, "I. Trauermarsch", "Symphony No. 5: I. Trauermarsch", 761_000);
        var m2 = new DummyTrack("m2", "Symphony No. 5", "Mahler 5 (DG 1993)", "Claudio Abbado", "", 1, 2, 2, "II. Stürmisch bewegt", "Symphony No. 5: II. Stürmisch bewegt", 892_000);
        var otherConductor = new DummyTrack("other", "Symphony No. 5", "Mahler 5 (DG 1993)", "Leonard Bernstein", "", 1, 1, 1, "I. Trauermarsch", "Symphony No. 5: I. Trauermarsch", 800_000);

        var resolved = NowPlayingWorkMovementResolver.ResolveMovements(
            current,
            [current, otherConductor, m2, m1],
            isClassical: true,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.AlbumArtist,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.MovementName,
            t => t.Title,
            t => t.DurationMs);

        Assert.Equal(3, resolved.Count);
        Assert.Equal(["m1", "m2", "m4"], resolved.Select(x => x.Track.TrackUid).ToArray());
        Assert.Equal(["I", "II", "IV"], resolved.Select(x => x.RomanLabel).ToArray());
        Assert.True(resolved[0].IsCompleted);
        Assert.True(resolved[1].IsCompleted);
        Assert.True(resolved[2].IsCurrent);
        Assert.Equal("10:18", resolved[2].DurationDisplay);

        var nonClassical = NowPlayingWorkMovementResolver.ResolveMovements(
            current,
            [current, m1],
            isClassical: false,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.AlbumArtist,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.MovementName,
            t => t.Title,
            t => t.DurationMs);
        Assert.Empty(nonClassical);
    }

    [Fact]
    public void NowPlayingStageFormatter_FormatsEyebrowTagsTelemetryAndRemainingDuration()
    {
        Assert.Equal(
            "GUSTAV MAHLER · 乐章 4/5",
            NowPlayingStageFormatter.BuildEyebrow(true, "Gustav Mahler", "Classical", "DG", 1993, 4, 5));
        Assert.Equal(
            "JAZZ · 1959",
            NowPlayingStageFormatter.BuildEyebrow(false, "", "Jazz, Modal Jazz", "Columbia", 1959, 0, 0));

        var tags = NowPlayingStageFormatter.BuildAcousticMicroTags(
            djScenes: ["专注", "编程"],
            moods: ["沉静", "专注"],
            djVocals: "纯器乐",
            djEnergy: "低能",
            tempoBpm: 72.4,
            publisher: "Deutsche Grammophon",
            maxCount: 4);
        Assert.Equal(4, tags.Count);
        Assert.Equal(["专注", "沉静", "纯器乐", "低能"], tags.Select(t => t.Label).ToArray());

        var healthy = NowPlayingStageFormatter.FormatSignalChainTelemetry(
            hasTrack: true,
            isPlaying: true,
            peakTruePeakDb: -1.42,
            bufferFillRatio: 0.916,
            underrunCount: 0,
            truePeakClipCount: 0,
            replayGainTrackDb: -6.4,
            replayGainAlbumDb: -5.8,
            replayGainMode: "dynamic");
        Assert.Equal("-1.4 dBTP", healthy.PeakLabel);
        Assert.Equal("RG -6.4 dB", healthy.RgLabel);
        Assert.Equal("BUF 92%", healthy.BufferLabel);
        Assert.False(healthy.HasAlert);

        var alert = NowPlayingStageFormatter.FormatSignalChainTelemetry(
            hasTrack: true,
            isPlaying: true,
            peakTruePeakDb: 0.2,
            bufferFillRatio: 0.40,
            underrunCount: 1,
            truePeakClipCount: 3,
            replayGainTrackDb: null,
            replayGainAlbumDb: null,
            replayGainMode: "off");
        Assert.True(alert.HasAlert);
        Assert.Equal("ISP 3 · XRUN 1", alert.AlertLabel);
        Assert.Equal("RG OFF", alert.RgLabel);

        Assert.Equal("剩余 1:01:05", NowPlayingStageFormatter.FormatQueueRemainingDuration([3_600_000, 65_000]));
    }

    [Fact]
    public void Desktop10xNowPlayingContracts_HoldAcrossXamlViewModelAndCodeBehind()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        string mainCs = string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(desktopRoot, "MainWindow*.cs", SearchOption.TopDirectoryOnly)
                .Select(File.ReadAllText));
        string vmFiles = string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(Path.Combine(desktopRoot, "ViewModels"), "MainViewModel*.cs")
                .Select(File.ReadAllText));

        Assert.Contains("x:Name=\"NowPlayingMovementStrip\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("NowPlayingStageWaveformCanvas", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NowPlayingSignalTelemetryButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NowPlayingBackdropModeButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NowPlayingLoveButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("CanReorderItems=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"notes\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxHeight=\"380\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("VirtualKey.M", mainCs, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Q", mainCs, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.L", mainCs, StringComparison.Ordinal);
        Assert.Contains("SetTrackProgress", mainCs, StringComparison.Ordinal);
        Assert.Contains("JumpToWorkMovement", vmFiles, StringComparison.Ordinal);
        Assert.Contains("CycleNowPlayingBackdropMode", vmFiles, StringComparison.Ordinal);
    }
}

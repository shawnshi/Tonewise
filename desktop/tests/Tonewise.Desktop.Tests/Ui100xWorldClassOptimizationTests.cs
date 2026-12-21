using Tonewise.Audio;
using Tonewise.Desktop.Services;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class Ui100xWorldClassOptimizationTests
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

    [Fact]
    public void ParseStringArrayFast_MatchesExpectedResultsAcrossEmptySingleEscapedAndMulti()
    {
        Assert.Empty(LibraryStore.ParseStringArrayFast(""));
        Assert.Empty(LibraryStore.ParseStringArrayFast("[]"));
        Assert.Equal(["Berlin Philharmonic"], LibraryStore.ParseStringArrayFast("[\"Berlin Philharmonic\"]"));
        Assert.Equal(["A \"Quote\" \\ B"], LibraryStore.ParseStringArrayFast("[\"A \\\"Quote\\\" \\\\ B\"]"));
        Assert.Equal(["Mahler", "Abbado"], LibraryStore.ParseStringArrayFast("[\"Mahler\",\"Abbado\"]"));
        Assert.Empty(LibraryStore.ParseStringArrayFast("{invalid"));
    }

    [Fact]
    public void CoverArtImageCache_ContainsKeysByPathEvictionAndIgnoreImageCache()
    {
        string repoRoot = FindRepoRoot();
        string coverCacheCs = File.ReadAllText(Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop", "Services", "CoverArtImageCache.cs"));
        Assert.Contains("KeysByPath", coverCacheCs, StringComparison.Ordinal);
        Assert.Contains("ForceRefreshPaths", coverCacheCs, StringComparison.Ordinal);
        Assert.Contains("BitmapCreateOptions.IgnoreImageCache", coverCacheCs, StringComparison.Ordinal);
    }

    [Fact]
    public void TonewiseAudioEngine_TruePeakClipCount_IsAccessibleWithoutResettingPeakDb()
    {
        using var engine = new TonewiseAudioEngine();
        Assert.Equal(0L, engine.TruePeakClipCount);
        var h1 = engine.GetHealthTelemetry();
        var h2 = engine.GetHealthTelemetry();
        Assert.Equal(-120.0, h1.PeakTruePeakDb);
        Assert.Equal(-120.0, h2.PeakTruePeakDb);
    }

    [Fact]
    public void Desktop100xStructuralContracts_HoldAcrossAllOptimizedFiles()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");

        string vmPlayback = File.ReadAllText(Path.Combine(desktopRoot, "ViewModels", "MainViewModel.Playback.cs"));
        Assert.Contains("long ispClips = _engine.TruePeakClipCount;", vmPlayback, StringComparison.Ordinal);
        Assert.DoesNotContain("_engine.GetHealthTelemetry().TruePeakClipCount", vmPlayback, StringComparison.Ordinal);
        Assert.Contains("_biographyLookupGen", vmPlayback, StringComparison.Ordinal);

        string dupCs = File.ReadAllText(Path.Combine(desktopRoot, "Controls", "DuplicateAuditDialogView.xaml.cs"));
        Assert.Contains("MergedDictionaries", dupCs, StringComparison.Ordinal);
        Assert.Contains("RefreshInPlaceAfterToggle", dupCs, StringComparison.Ordinal);
        Assert.Contains("PrecomputeFileExistsAsync", dupCs, StringComparison.Ordinal);

        string vinylCs = File.ReadAllText(Path.Combine(desktopRoot, "Rendering", "VinylTurntableRenderer.cs"));
        Assert.Contains("_cachedLabelClipPath", vinylCs, StringComparison.Ordinal);
        Assert.Contains("_cachedArmPath", vinylCs, StringComparison.Ordinal);

        string motionCs = File.ReadAllText(Path.Combine(desktopRoot, "Motion", "ZuneMotionHelper.cs"));
        Assert.Contains("ElementCompositionPreview.SetIsTranslationEnabled(target, false);", motionCs, StringComparison.Ordinal);

        string cmdCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.CommandPaletteAndExperience.cs"));
        Assert.Contains("ViewModel.SearchTracksQuick", cmdCs, StringComparison.Ordinal);
        Assert.Contains("ViewModel.PlayFromBrowseView(track);", cmdCs, StringComparison.Ordinal);
        Assert.Contains("AttachAllContextFlyoutThemeSync", cmdCs, StringComparison.Ordinal);

        string coverCacheCs = File.ReadAllText(Path.Combine(desktopRoot, "Services", "CoverArtImageCache.cs"));
        Assert.Contains("KeysByPath", coverCacheCs, StringComparison.Ordinal);
        Assert.Contains("BitmapCreateOptions.IgnoreImageCache", coverCacheCs, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml.cs"));
        Assert.Contains("DisposeCachedSkiaResources", mainCs, StringComparison.Ordinal);
        Assert.Contains("NowPlayingLoveIcon", mainCs, StringComparison.Ordinal);
        int coreLines = File.ReadAllLines(Path.Combine(desktopRoot, "MainWindow.xaml.cs")).Length;
        Assert.True(coreLines < 1600, $"MainWindow.xaml.cs must stay < 1600 lines, was {coreLines}");
    }

    [Fact]
    public void Wave2DesktopContracts_LazyPanelsWrapPanelDragDropAndAudioExtHold()
    {
        Assert.True(LibraryStore.IsSupportedAudioPath(@"D:\Music\symphony.flac"));
        Assert.True(LibraryStore.IsSupportedAudioPath(@"D:\Music\track.DSF"));
        Assert.True(LibraryStore.IsSupportedAudioPath(@"D:\Music\song.opus"));
        Assert.False(LibraryStore.IsSupportedAudioPath(@"D:\Music\cover.jpg"));
        Assert.False(LibraryStore.IsSupportedAudioPath(@"D:\Music\notes.txt"));
        Assert.False(LibraryStore.IsSupportedAudioPath(""));

        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        Assert.DoesNotContain("x:Load=", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ClassicalCollectionHost\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<controls:LazyPanelHost\r\n            x:Name=\"CommandPaletteOverlay\"", mainXaml.Replace("\r\n", "\n").Replace("\n", "\r\n"), StringComparison.Ordinal);
        Assert.Contains("AllowDrop=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("DragOver=\"OnRootWorkbenchDragOver\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Drop=\"OnRootWorkbenchDrop\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("controls:WrapPanel", mainXaml, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(desktopRoot, "Controls", "ClassicalCollectionView.xaml")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "Controls", "CommandPaletteView.xaml")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "Controls", "WrapPanel.cs")));

        string settingsXaml = File.ReadAllText(Path.Combine(desktopRoot, "Controls", "SettingsPanelView.xaml"));
        Assert.Contains("controls:WrapPanel", settingsXaml, StringComparison.Ordinal);

        string cmdCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.CommandPaletteAndExperience.cs"));
        Assert.Contains("StandardDataFormats.StorageItems", cmdCs, StringComparison.Ordinal);
        Assert.Contains("PlayDroppedAudioFiles", cmdCs, StringComparison.Ordinal);
    }
}

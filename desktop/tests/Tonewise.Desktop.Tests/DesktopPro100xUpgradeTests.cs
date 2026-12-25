using System.Xml.Linq;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class DesktopPro100xUpgradeTests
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
        throw new DirectoryNotFoundException("Could not locate Tonewise repository root.");
    }

    [Fact]
    public void OmniboxQueryParser_ParsesCommandModeAndStructuredFacets()
    {
        var cmd = OmniboxQueryParser.Parse("> toggle wasapi");
        Assert.True(cmd.IsCommandMode);
        Assert.Equal("toggle wasapi", cmd.FreeText);
        Assert.False(cmd.HasStructuredFacets);

        var faceted = OmniboxQueryParser.Parse("scene:focus composer:Mahler bpm:60..90 format:flac Adagietto");
        Assert.False(faceted.IsCommandMode);
        Assert.True(faceted.HasStructuredFacets);
        Assert.Equal("focus", faceted.SceneFilter);
        Assert.Equal("Mahler", faceted.ComposerFilter);
        Assert.Equal(60, faceted.BpmMin);
        Assert.Equal(90, faceted.BpmMax);
        Assert.Equal("flac", faceted.FormatFilter);
        Assert.Equal("Adagietto", faceted.FreeText);

        var missing = OmniboxQueryParser.Parse("missing:cover");
        Assert.Equal("cover", missing.MissingFacet);

        var swapped = OmniboxQueryParser.Parse("bpm:120-80");
        Assert.Equal(80, swapped.BpmMin);
        Assert.Equal(120, swapped.BpmMax);
    }

    [Fact]
    public void SignalPathNodeBuilder_ClassifiesBitPerfectLosslessDspAndSharedMixer()
    {
        var idle = SignalPathNodeBuilder.Build(
            hasTrack: false, null, 0, 0, true, false, false, false, false, false,
            "off", null, 0.0, "Off", true, true, "DAC", "Flat");
        Assert.Equal(SignalPurityTier.Idle, idle.OverallTier);
        Assert.Single(idle.Nodes);

        var bp = SignalPathNodeBuilder.Build(
            hasTrack: true, "FLAC", 96000, 24, isExclusive: true, isDspEnabled: false, isGainMatchedBypass: false,
            hasEqOrAutoEq: false, isCrossfeedEnabled: false, hasFirImpulse: false,
            replayGainMode: "off", replayGainDb: null, headroomDb: 0.0, upsamplingMode: "Off",
            isTpdfDitherEnabled: false, isVolumeLockedAtZeroDb: true, endpointName: "Topping D90", activePresetName: "Flat");
        Assert.Equal(SignalPurityTier.BitPerfect, bp.OverallTier);
        Assert.Equal(5, bp.Nodes.Count);
        Assert.Contains("Bit-Perfect", bp.TierLabel, StringComparison.Ordinal);

        var dsp = SignalPathNodeBuilder.Build(
            hasTrack: true, "FLAC", 44100, 16, isExclusive: true, isDspEnabled: true, isGainMatchedBypass: false,
            hasEqOrAutoEq: true, isCrossfeedEnabled: true, hasFirImpulse: false,
            replayGainMode: "album", replayGainDb: -5.2, headroomDb: -1.0, upsamplingMode: "Integer2x",
            isTpdfDitherEnabled: true, isVolumeLockedAtZeroDb: false, endpointName: "HD800S", activePresetName: "ClassicalCrossfeed");
        Assert.Equal(SignalPurityTier.LosslessDsp, dsp.OverallTier);
        Assert.Contains(dsp.Nodes, n => n.Stage == "DSP" && !n.IsBypassed);

        var shared = SignalPathNodeBuilder.Build(
            hasTrack: true, "MP3", 44100, 16, isExclusive: false, isDspEnabled: false, isGainMatchedBypass: false,
            hasEqOrAutoEq: false, isCrossfeedEnabled: false, hasFirImpulse: false,
            replayGainMode: "off", replayGainDb: null, headroomDb: 0.0, upsamplingMode: "Off",
            isTpdfDitherEnabled: true, isVolumeLockedAtZeroDb: false, endpointName: "Speakers", activePresetName: "Flat");
        Assert.Equal(SignalPurityTier.SharedMixer, shared.OverallTier);
        Assert.Contains(shared.Nodes, n => n.Stage == "系统混音");
    }

    [Fact]
    public void ClassicalCatalogNumberExtractor_ExtractsCommonCatalogPrefixes()
    {
        Assert.Equal("BWV 988", ClassicalCatalogNumberExtractor.ExtractBadge("Goldberg Variations, BWV 988"));
        Assert.Equal("Op. 67", ClassicalCatalogNumberExtractor.ExtractBadge("Symphony No. 5 in C minor, Op. 67"));
        Assert.Equal("K. 550", ClassicalCatalogNumberExtractor.ExtractBadge("Symphony No. 40, K. 550"));
        Assert.Equal("Hob. I:94", ClassicalCatalogNumberExtractor.ExtractBadge("Symphony No. 94 'Surprise', Hob. I:94"));
        Assert.Equal("", ClassicalCatalogNumberExtractor.ExtractBadge("Kind of Blue"));
    }

    [Fact]
    public void DesktopUserSettings_ProWorkbenchFields_RoundTripAndDefaultSafely()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"tonewise_pro_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, """{"AppTheme":"dark"}""");
            var legacy = DesktopSettingsStore.Load(settingsPath);
            Assert.Equal(252.0, legacy.MasterIndexPaneWidth);
            Assert.True(legacy.IsMasterIndexOpen);
            Assert.Equal(360.0, legacy.InspectorPaneWidth);
            Assert.Equal(380.0, legacy.NowPlayingQueueWidth);
            Assert.Equal("standard", legacy.TrackRowDensity);
            Assert.False(legacy.UseStudioSlateDark);
            Assert.Equal("percent", legacy.VolumeDisplayUnit);

            var updated = legacy with
            {
                MasterIndexPaneWidth = 288.0,
                IsMasterIndexOpen = false,
                InspectorPaneWidth = 420.0,
                NowPlayingQueueWidth = 410.0,
                TrackRowDensity = "compact",
                UseStudioSlateDark = true,
                VolumeDisplayUnit = "db",
            };
            DesktopSettingsStore.Save(updated, settingsPath);

            var reloaded = DesktopSettingsStore.Load(settingsPath);
            Assert.Equal(288.0, reloaded.MasterIndexPaneWidth);
            Assert.False(reloaded.IsMasterIndexOpen);
            Assert.Equal(420.0, reloaded.InspectorPaneWidth);
            Assert.Equal(410.0, reloaded.NowPlayingQueueWidth);
            Assert.Equal("compact", reloaded.TrackRowDensity);
            Assert.True(reloaded.UseStudioSlateDark);
            Assert.Equal("db", reloaded.VolumeDisplayUnit);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopPro100x_StructuralAndTokenParityContractsHold()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");

        Assert.True(File.Exists(Path.Combine(desktopRoot, "Controls", "ResizableSplitterBar.cs")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "Controls", "SignalPathPopoverView.xaml")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "MainWindow.ProWorkbench.cs")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "MainWindow.SignalPathAndTheater.cs")));
        Assert.True(File.Exists(Path.Combine(desktopRoot, "ViewModels", "MainViewModel.ProWorkbench.cs")));

        int coreLines = File.ReadAllLines(Path.Combine(desktopRoot, "MainWindow.xaml.cs")).Length;
        Assert.True(coreLines < 1600, $"MainWindow.xaml.cs must stay < 1600 lines, was {coreLines}");

        string tokensPath = Path.Combine(desktopRoot, "Themes", "ZuneTokens.xaml");
        var doc = XDocument.Load(tokensPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace pres = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var themeDicts = doc.Root!
            .Element(pres + "ResourceDictionary.ThemeDictionaries")!
            .Elements(pres + "ResourceDictionary")
            .ToDictionary(
                e => (string)e.Attribute(x + "Key")!,
                e => e.Elements()
                    .Select(el => (string?)el.Attribute(x + "Key"))
                    .Where(k => !string.IsNullOrWhiteSpace(k))
                    .Cast<string>()
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList(),
                StringComparer.Ordinal);
        Assert.Equal(themeDicts["Default"], themeDicts["Light"]);
        Assert.Equal(themeDicts["Default"], themeDicts["HighContrast"]);
        Assert.Contains("ZuneSignalBitPerfectBrush", themeDicts["Default"]);
        Assert.Contains("ZuneStudioSlateCanvasBrush", themeDicts["Default"]);
        Assert.Contains("ZuneNowPlayingTextScrimBrush", themeDicts["Default"]);
    }

    [Fact]
    public void NowPlayingTelemetry_UsesFixedWidthSlotsAndLockedCreditsHost_ToPreventLayoutJitter()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        string mediaCs = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.PlaybackAndMedia.cs"));

        Assert.Contains("NowPlayingCreditsHost.Width =", mediaCs, StringComparison.Ordinal);
        int peakIdx = mainXaml.IndexOf("NowPlayingSignalPeakText", StringComparison.Ordinal);
        Assert.True(peakIdx > 0);
        string peakSnippet = mainXaml.Substring(peakIdx, Math.Min(220, mainXaml.Length - peakIdx));
        Assert.Contains("Width=\"82\"", peakSnippet, StringComparison.Ordinal);
    }
}

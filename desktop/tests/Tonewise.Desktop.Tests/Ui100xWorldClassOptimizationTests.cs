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

    [Fact]
    public void Wave3_QuickplayPanorama_StudioCalmTriage_And_SettingsMuseRack_ContractsHold()
    {
        // 1. Behavioral verification of new UI presentation models
        var pinWork = new Tonewise.Desktop.Models.QuickplayTileItem(
            TileId: "work::mahler5",
            Kind: "work",
            TargetKey: "work::mahler5",
            Title: "Symphony No. 5",
            Subtitle: "Claudio Abbado",
            BadgeText: "5 首",
            CoverArtPath: "m5.jpg",
            Tracks: [],
            IsPinned: true);
        Assert.Equal("作品", pinWork.KindMicroLabel);
        Assert.Equal("作品 · Claudio Abbado", pinWork.EditorialSubline);

        var relayPopulated = new Tonewise.Desktop.Models.SessionRelayCardItem(
            SlotIndex: 1,
            SlotCode: "01",
            Title: "深夜古典 · Mahler 5",
            ProgressMeta: "第 3 / 18 首",
            SceneBadge: "放松",
            CoverArtPath: "m5.jpg",
            IsActive: false,
            IsPopulated: true);
        var relayEmpty = new Tonewise.Desktop.Models.SessionRelayCardItem(
            SlotIndex: 5,
            SlotCode: "05",
            Title: "接力槽 05",
            ProgressMeta: "空槽位 · 待存入队列",
            SceneBadge: "空闲",
            CoverArtPath: null,
            IsActive: false,
            IsPopulated: false);
        Assert.Equal(1.0, relayPopulated.CardOpacity);
        Assert.True(relayEmpty.CardOpacity < 1.0);
        Assert.Equal("接续 ▶", relayPopulated.PrimaryActionLabel);
        Assert.Equal("存入 ↓", relayEmpty.PrimaryActionLabel);

        var diffItem = new Tonewise.Desktop.Models.StagingProposalViewItem(
            ProposalId: "p1",
            TrackUid: "u1",
            TrackDisplay: "Symphony No. 5 · Abbado",
            FieldName: "流派",
            ValueTransition: "未设置 → Classical",
            SourceBadge: "MusicBrainz (95%)",
            Status: "Approved",
            OriginalDisplay: "",
            SuggestedDisplay: "Classical",
            ConfidenceFraction: 0.95,
            ConfidenceText: "95%",
            SourceOnlyLabel: "MusicBrainz");
        Assert.True(diffItem.IsApprovedState);
        Assert.Equal("未设置", diffItem.EffectiveOriginalDisplay);
        Assert.Equal("Classical", diffItem.EffectiveSuggestedDisplay);
        Assert.Equal("MusicBrainz", diffItem.EffectiveSourceLabel);
        Assert.InRange(diffItem.ConfidenceBarWidth, 48.0, 52.0);

        // 2. Structural & architectural guardrails across XAML and ViewModels
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");
        string tokensXaml = File.ReadAllText(Path.Combine(desktopRoot, "Themes", "ZuneTokens.xaml"));
        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        string syncXaml = File.ReadAllText(Path.Combine(desktopRoot, "Controls", "SyncScrobblePanelView.xaml"));
        string settingsXaml = File.ReadAllText(Path.Combine(desktopRoot, "Controls", "SettingsPanelView.xaml"));
        string proVmCs = File.ReadAllText(Path.Combine(desktopRoot, "ViewModels", "MainViewModel.ProWorkbench.cs"));

        // Borderless tonal hierarchy & keycap / preference row styles
        Assert.Contains("ZuneTonalSurfaceStyle", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZunePreferenceRowStyle", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneKeycapStyle", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneGhostButtonStyle", tokensXaml, StringComparison.Ordinal);

        // Quickplay 2.0: 3-band zero-void panorama, live AutoDJ cover stage, idle-only resume, dual-hotzone covers, cover relay strip
        Assert.Contains("x:Name=\"QuickplaySonicStageGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"QuickplayDiscoveryGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.AutoDjOpenerCoverPath", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsQuickplayIdleResumeVisible", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnQuickplayTileDirectPlayClick", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnQuickplayTileDoubleTapped", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.SessionRelayCards", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("RESUME LISTENING", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SMART MIX · 50 TRACKS", mainXaml, StringComparison.Ordinal);

        // Studio 2.0: Compact health ribbon, semantic diff columns, calm-by-default Mirror Prune, centered MaxWidth
        Assert.Contains("ViewModel.LibraryHealthPercent", mainXaml, StringComparison.Ordinal);
        Assert.Contains("EffectiveOriginalDisplay", mainXaml, StringComparison.Ordinal);
        Assert.Contains("EffectiveSuggestedDisplay", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MaxWidth=\"1380\"", syncXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.MirrorPruneCalmBadgeText", syncXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.UsbExportScopeSummary", syncXaml, StringComparison.Ordinal);

        // Settings 2.0: Spatial back header, 5-stage inline signal ribbon, 6-module Roon Muse rack, zero nested Expanders, visual swatches & keycaps
        Assert.Contains("MaxWidth=\"1260\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ExitSettingsOrGoBackCommand", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.SignalPathNodes", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackOutputVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackEqVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackAutoEqVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackSpaceVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackResamplerVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ViewModel.IsRackLoudnessVisible", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"196\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("OnSelectThemeCardClick", settingsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Expander", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("InspectOrOpenQuickplayTile", proVmCs, StringComparison.Ordinal);

        // 3. Behavioral regression guards for Red-Team findings (Inbox Y/N triage skipping Approved, Theme preset mapping, WCAG AA contrast)
        var proposals = new[]
        {
            new Tonewise.Desktop.Models.StagingProposalViewItem("p_app", "u1", "Track 1", "流派", "未设置 → Classical", "MB", "Approved"),
            new Tonewise.Desktop.Models.StagingProposalViewItem("p_pend", "u2", "Track 2", "作曲", "未设置 → Mahler", "MB", "Pending"),
        };
        var nextTarget = Tonewise.Desktop.Models.StagingProposalViewItem.SelectNextUnapproved(proposals);
        Assert.NotNull(nextTarget);
        Assert.Equal("p_pend", nextTarget!.ProposalId);
        Assert.Null(Tonewise.Desktop.Models.StagingProposalViewItem.SelectNextUnapproved((Tonewise.Desktop.Models.StagingProposalViewItem[])[proposals[0]]));

        Assert.Equal("oled_black", Tonewise.Desktop.Models.ZuneThemePresetSelector.ResolveActivePresetId("dark", useStudioSlateDark: false));
        Assert.Equal("studio_slate", Tonewise.Desktop.Models.ZuneThemePresetSelector.ResolveActivePresetId("dark", useStudioSlateDark: true));
        Assert.Equal("warm_paper", Tonewise.Desktop.Models.ZuneThemePresetSelector.ResolveActivePresetId("light", useStudioSlateDark: true));
        Assert.Equal("system", Tonewise.Desktop.Models.ZuneThemePresetSelector.ResolveActivePresetId("system", useStudioSlateDark: false));

        // WCAG AA (>= 4.5:1) deterministic verification for Light ZuneInkTertiaryBrush (#595751) on ZuneSurfaceSectionBrush (#EFEDE8)
        // and Dark ZuneInkSecondaryBrush (#A6A6B0) on ZuneSurfaceSectionBrush (#0F0F12)
        double lightTertiaryContrast = Tonewise.SyncHost.Workbench.ZuneColorMath.ComputeContrastRatio((0x59, 0x57, 0x51), (0xEF, 0xED, 0xE8));
        double darkSecondaryContrast = Tonewise.SyncHost.Workbench.ZuneColorMath.ComputeContrastRatio((0xA6, 0xA6, 0xB0), (0x0F, 0x0F, 0x12));
        Assert.True(lightTertiaryContrast >= 4.5, $"Light tertiary ink contrast on tonal section must be >= 4.5, was {lightTertiaryContrast:F2}");
        Assert.True(darkSecondaryContrast >= 4.5, $"Dark secondary ink contrast on tonal section must be >= 4.5, was {darkSecondaryContrast:F2}");
        Assert.Contains("ZuneTonalBorderBrush", tokensXaml, StringComparison.Ordinal);
    }
}

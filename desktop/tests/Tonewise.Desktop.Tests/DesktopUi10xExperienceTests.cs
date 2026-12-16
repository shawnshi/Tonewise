using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class DesktopUi10xExperienceTests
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
    public void CommandPaletteMatcher_RanksExactPrefix_Subsequence_AndMultiTokenQueriesAccurately()
    {
        var entries = new List<CommandPaletteEntry>
        {
            new("nav.quickplay", "导航视图", "前往 quickplay 速播全景", "固定馆藏与 AutoDJ", "Alt+1", "\uE80F", "quickplay home"),
            new("tool.organize", "工坊极速工具", "文件夹整理", "按规范归档曲库并收敛超长路径", "", "\uE8B7", "organize folder tidy 整理"),
            new("tool.covers", "工坊极速工具", "极速补全缺失封面", "内嵌提取与并发抓取", "", "\uEB9F", "cover art missing"),
            new("ui.theme", "界面偏好", "快速切换深色 / 浅色主题", "OLED 与纸质美学切换", "Ctrl+Shift+T", "\uE790", "theme dark light 暗色 亮色"),
            new("play.locate", "播控定位", "定位当前播放曲目", "跳转曲目表并脉冲高亮", "Ctrl+L", "\uE81D", "locate playing scroll"),
            new("scene.coding", "一键场景", "心流编程混音", "排除人声专注模式", "Ctrl+Shift+K", "\uE943", "coding instrumental focus"),
        };

        // Empty query preserves curated order & respects maxResults cap
        var emptyTop3 = CommandPaletteMatcher.FilterAndRank(entries, "", maxResults: 3);
        Assert.Equal(3, emptyTop3.Count);
        Assert.Equal(["nav.quickplay", "tool.organize", "tool.covers"], emptyTop3.Select(e => e.Id).ToArray());

        // CJK prefix / substring queries
        var folderHits = CommandPaletteMatcher.FilterAndRank(entries, "文件夹");
        Assert.Single(folderHits);
        Assert.Equal("tool.organize", folderHits[0].Id);

        var coverHits = CommandPaletteMatcher.FilterAndRank(entries, "封面");
        Assert.Single(coverHits);
        Assert.Equal("tool.covers", coverHits[0].Id);

        var themeHits = CommandPaletteMatcher.FilterAndRank(entries, "暗色 切换");
        Assert.Single(themeHits);
        Assert.Equal("ui.theme", themeHits[0].Id);

        // Multi-token + ordered subsequence match ("loc play")
        var fuzzyHits = CommandPaletteMatcher.FilterAndRank(entries, "loc play");
        Assert.NotEmpty(fuzzyHits);
        Assert.Equal("play.locate", fuzzyHits[0].Id);

        // Exact prefix ranks above secondary keyword matches
        var exactPrefixList = new List<CommandPaletteEntry>
        {
            new("other", "工具", "批量导出", "包含 coding 关键字", "", "\uE700", "coding"),
            new("exact", "场景", "coding 专注", "直达模式", "", "\uE700", "focus"),
        };
        var ranked = CommandPaletteMatcher.FilterAndRank(exactPrefixList, "coding");
        Assert.Equal("exact", ranked[0].Id);
    }

    [Fact]
    public void DesktopUi10x_TokensTransitionsCommandPaletteInlineRowActionsAndTransportContractsHold()
    {
        string repoRoot = FindRepoRoot();
        string desktopRoot = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop");

        string tokensXaml = File.ReadAllText(Path.Combine(desktopRoot, "Themes", "ZuneTokens.xaml"));
        Assert.Contains("BrushTransition", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneSurfaceCardBrush", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneHairlineSubtleBrush", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneRowPlayingBgBrush", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneScrimBottomBrush", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneTrackHeaderButtonStyle", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("ZuneStudioGroupCardStyle", tokensXaml, StringComparison.Ordinal);

        string motionCs = File.ReadAllText(Path.Combine(desktopRoot, "Motion", "ZuneMotionHelper.cs"));
        Assert.Contains("AnimateHoverLift", motionCs, StringComparison.Ordinal);
        Assert.Contains("PlayHighlightPulse", motionCs, StringComparison.Ordinal);

        string mainXaml = File.ReadAllText(Path.Combine(desktopRoot, "MainWindow.xaml"));
        Assert.Contains("x:Name=\"CommandPaletteOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CommandPaletteButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ThemeQuickToggleButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"LocatePlayingTrackToolbarButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PivotNowPlayingDot\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RowCoverPlayOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RowHoverActionsPanel\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EntityCoverHoverScrim\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"StudioOrganizeFoldersButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TransportLocateButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TransportCoverHoverOverlay\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WaveformHostBorder\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnTransportVolumePointerWheelChanged", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnOpenCommandPaletteShortcut", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnLocatePlayingTrackShortcut", mainXaml, StringComparison.Ordinal);
        Assert.Contains("OnToggleThemeShortcut", mainXaml, StringComparison.Ordinal);

        string cmdCsPath = Path.Combine(desktopRoot, "MainWindow.CommandPaletteAndExperience.cs");
        Assert.True(File.Exists(cmdCsPath), "MainWindow.CommandPaletteAndExperience.cs must exist");

        int coreLines = File.ReadAllLines(Path.Combine(desktopRoot, "MainWindow.xaml.cs")).Length;
        Assert.True(coreLines < 1600, $"MainWindow.xaml.cs must stay < 1600 lines, was {coreLines}");
    }
}

using System.Xml.Linq;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class WindowTitleAndSearchImeTests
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
    public void FormatTaskbarWindowTitle_ReturnsAppName_WhenNoActiveTrack()
    {
        string result = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: null,
            artistsDisplay: null,
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: null,
            composersDisplay: null,
            conductorsDisplay: null,
            year: 0,
            isPlaying: false);

        Assert.Equal("Tonewise", result);

        string whitespaceResult = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "   ",
            artistsDisplay: "Someone",
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: null,
            composersDisplay: null,
            conductorsDisplay: null,
            year: 0,
            isPlaying: true);

        Assert.Equal("Tonewise", whitespaceResult);
    }

    [Fact]
    public void FormatTaskbarWindowTitle_FormatsPopularAndNoArtistStates()
    {
        string playing = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "夜曲",
            artistsDisplay: "周杰伦",
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: "十一月的萧邦",
            composersDisplay: null,
            conductorsDisplay: null,
            year: 2005,
            isPlaying: true);
        Assert.Equal("夜曲 - 周杰伦 · Tonewise", playing);

        string paused = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "夜曲",
            artistsDisplay: "周杰伦",
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: "十一月的萧邦",
            composersDisplay: null,
            conductorsDisplay: null,
            year: 2005,
            isPlaying: false);
        Assert.Equal("夜曲 - 周杰伦 (已暂停) · Tonewise", paused);

        string noArtist = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "Instrumental Track",
            artistsDisplay: "",
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: null,
            composersDisplay: null,
            conductorsDisplay: null,
            year: 0,
            isPlaying: true);
        Assert.Equal("Instrumental Track · Tonewise", noArtist);
    }

    [Fact]
    public void FormatTaskbarWindowTitle_FormatsClassicalWorkAndTruncatesOverlongLabels()
    {
        string classical = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "Symphony No. 5 in C minor, Op. 67: I. Allegro con brio",
            artistsDisplay: "Berlin Philharmonic",
            isClassical: true,
            workName: "Symphony No. 5 in C minor, Op. 67",
            movementName: "I. Allegro con brio",
            movementNumber: 1,
            album: "Beethoven: Symphonies Nos. 5 & 7",
            composersDisplay: "Ludwig van Beethoven",
            conductorsDisplay: "Carlos Kleiber",
            year: 1975,
            isPlaying: true);

        Assert.EndsWith(" · Tonewise", classical);
        Assert.Contains("Symphony No. 5", classical);
        Assert.Contains("I. Allegro con brio", classical);

        string classicalPaused = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: "Symphony No. 5 in C minor, Op. 67: I. Allegro con brio",
            artistsDisplay: "Berlin Philharmonic",
            isClassical: true,
            workName: "Symphony No. 5 in C minor, Op. 67",
            movementName: "I. Allegro con brio",
            movementNumber: 1,
            album: "Beethoven: Symphonies Nos. 5 & 7",
            composersDisplay: "Ludwig van Beethoven",
            conductorsDisplay: "Carlos Kleiber",
            year: 1975,
            isPlaying: false);

        Assert.EndsWith(" (已暂停) · Tonewise", classicalPaused);

        string veryLongTitle = new('A', 150);
        string truncated = WindowTitleFormatter.FormatTaskbarWindowTitle(
            title: veryLongTitle,
            artistsDisplay: "Artist",
            isClassical: false,
            workName: null,
            movementName: null,
            movementNumber: 0,
            album: null,
            composersDisplay: null,
            conductorsDisplay: null,
            year: 0,
            isPlaying: true);

        Assert.EndsWith("… · Tonewise", truncated);
        Assert.True(truncated.Length <= 120 + " · Tonewise".Length);
    }

    [Fact]
    public void ContainsCjk_DistinguishesLatinFromChineseJapaneseKorean()
    {
        Assert.False(SearchQueryDslParser.ContainsCjk(null));
        Assert.False(SearchQueryDslParser.ContainsCjk(""));
        Assert.False(SearchQueryDslParser.ContainsCjk("Beethoven Symphony No. 9"));
        Assert.False(SearchQueryDslParser.ContainsCjk("scene:focus"));

        Assert.True(SearchQueryDslParser.ContainsCjk("周杰伦"));
        Assert.True(SearchQueryDslParser.ContainsCjk("肖邦 夜曲"));
        Assert.True(SearchQueryDslParser.ContainsCjk("久石譲"));
        Assert.True(SearchQueryDslParser.ContainsCjk("ひらがな"));
        Assert.True(SearchQueryDslParser.ContainsCjk("한국어"));
    }

    [Fact]
    public void MainWindow_WiresDynamicTaskbarTitle_AndImeSafeOneWaySearchBinding()
    {
        string repoRoot = FindRepoRoot();
        string xamlPath = Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml");
        var doc = XDocument.Load(xamlPath);
        var searchBox = doc.Descendants().First(e =>
            e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "GlobalSearchBox"));

        string? textBinding = searchBox.Attribute("Text")?.Value;
        Assert.NotNull(textBinding);
        Assert.Contains("Mode=OneWay", textBinding);
        Assert.DoesNotContain("Mode=TwoWay", textBinding);
        Assert.Equal("OnGlobalSearchBoxLoaded", searchBox.Attribute("Loaded")?.Value);
        Assert.Equal("OnGlobalSearchBoxLostFocus", searchBox.Attribute("LostFocus")?.Value);

        string curationCs = File.ReadAllText(Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop", "MainWindow.CurationAndInspector.cs"));
        Assert.Contains("TextCompositionStarted", curationCs);
        Assert.Contains("TextCompositionEnded", curationCs);
        Assert.Contains("_isSearchImeComposing", curationCs);

        string mainCs = File.ReadAllText(Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml.cs"));
        Assert.Contains("SyncWindowTaskbarTitle()", mainCs);
        Assert.Contains("syncSearchBoxText: false", mainCs);

        string playbackCs = File.ReadAllText(Path.Combine(repoRoot, "desktop", "src", "Tonewise.Desktop", "MainWindow.PlaybackAndMedia.cs"));
        Assert.Contains("WindowTitleFormatter.FormatTaskbarWindowTitle", playbackCs);
    }
}

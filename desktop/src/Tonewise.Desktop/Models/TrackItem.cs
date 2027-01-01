using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.Models;

public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        bool any = false;
        foreach (var item in items)
        {
            Items.Add(item);
            any = true;
        }
        if (!any) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void InsertRange(int index, IEnumerable<T> items)
    {
        CheckReentrancy();
        int cursor = Math.Clamp(index, 0, Items.Count);
        bool any = false;
        foreach (var item in items)
        {
            Items.Insert(cursor++, item);
            any = true;
        }
        if (!any) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed record TrackItem(
    string TrackUid,
    string AudioFrameBlake3Hex,
    string RelPath,
    string FullPath,
    string Title,
    string Album,
    string ArtistsDisplay,
    string ComposersDisplay,
    string ConductorsDisplay,
    string WorkDisplay,
    string Genre,
    int? Year,
    int SampleRateHz,
    int DurationMs,
    double? ReplayGainTrackDb,
    IReadOnlyList<string> DjScene,
    string? DjVocals,
    string? DjEnergy,
    double? TempoBpm,
    string? TempoBucket,
    IReadOnlyList<string> Moods,
    int Rating,
    long LastPlayedTsMs,
    string WorkName = "",
    string MovementName = "",
    string Publisher = "",
    int EffectivePlayCount = 0,
    string AlbumDirectory = "",
    string? CoverArtPath = null,
    string? BookletPdfPath = null,
    int? MovementNumber = null,
    double? ReplayGainAlbumDb = null,
    int DiscNumber = 0,
    int TrackNumber = 0,
    string AlbumArtist = "",
    long MtimeMs = 0,
    double? ReplayGainPeak = null,
    IReadOnlyList<string>? Artists = null,
    IReadOnlyList<string>? Composers = null,
    IReadOnlyList<string>? Conductors = null
)
{
    public bool IsLoved => Rating >= 5;
    public string LoveHeartGlyph => IsLoved ? "\uEB52" : "\uEB51";
    public string ArtistsEditText => Artists is { Count: > 0 } ? string.Join("; ", Artists) : ArtistsDisplay;
    public string ComposersEditText => Composers is { Count: > 0 } ? string.Join("; ", Composers) : ComposersDisplay;
    public string ConductorsEditText => Conductors is { Count: > 0 } ? string.Join("; ", Conductors) : ConductorsDisplay;
    public string AccessibilitySummary =>
        string.IsNullOrWhiteSpace(ArtistsDisplay)
            ? $"{Title} · {DurationDisplay}"
            : $"{Title} · {ArtistsDisplay} · {DurationDisplay}";
    public override string ToString() => AccessibilitySummary;
    public static bool IsClassicalGenre(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return false;
        string g = genre.Trim();
        return g.Contains("Classical", StringComparison.OrdinalIgnoreCase)
               || g.Contains("古典", StringComparison.OrdinalIgnoreCase)
               || g.Contains("交响", StringComparison.OrdinalIgnoreCase)
               || g.Contains("协奏", StringComparison.OrdinalIgnoreCase)
               || g.Contains("奏鸣", StringComparison.OrdinalIgnoreCase)
               || g.Contains("室内乐", StringComparison.OrdinalIgnoreCase)
               || g.Contains("歌剧", StringComparison.OrdinalIgnoreCase)
               || g.Contains("巴洛克", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Orchestra", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Symphon", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Concerto", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Sonata", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Chamber", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Opera", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Baroque", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsClassicalByGenre => IsClassicalGenre(Genre);

    public string PlayCountDisplay =>
        Rating >= 5
            ? (EffectivePlayCount > 0 ? $"♥ {EffectivePlayCount}" : "♥")
            : (EffectivePlayCount > 0 ? $"{EffectivePlayCount}" : "");

    public string WorkAndConductorSubline =>
        !string.IsNullOrWhiteSpace(WorkDisplay) && !string.IsNullOrWhiteSpace(ConductorsDisplay)
            ? $"{WorkDisplay} · {ConductorsDisplay}"
            : (!string.IsNullOrWhiteSpace(WorkDisplay) ? WorkDisplay : ConductorsDisplay);

    public static bool IsExplicitNonClassicalGenre(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return false;
        string g = genre.Trim();
        return g.Contains("Pop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Rock", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Metal", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Jazz", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Hip-Hop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Hip Hop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Rap", StringComparison.OrdinalIgnoreCase)
               || g.Contains("R&B", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Electronic", StringComparison.OrdinalIgnoreCase)
               || g.Contains("EDM", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Dance", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Country", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Folk", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Blues", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Reggae", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Indie", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Punk", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Soul", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Funk", StringComparison.OrdinalIgnoreCase)
               || g.Contains("K-Pop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("J-Pop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("C-Pop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Mandopop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Cantopop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Tai-Pop", StringComparison.OrdinalIgnoreCase)
               || g.Contains("New Age", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Ambient", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Traditional", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Latin", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Ballad", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Disco", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Alternative", StringComparison.OrdinalIgnoreCase)
               || g.Contains("World Music", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Acoustic", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Fado", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Reggaeton", StringComparison.OrdinalIgnoreCase)
               || g.Contains("ACG", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Anime", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Soundtrack", StringComparison.OrdinalIgnoreCase)
               || g.Contains("OST", StringComparison.OrdinalIgnoreCase)
               || g.Contains("Game", StringComparison.OrdinalIgnoreCase)
               || g.Contains("流行", StringComparison.OrdinalIgnoreCase)
               || g.Contains("摇滚", StringComparison.OrdinalIgnoreCase)
               || g.Contains("爵士", StringComparison.OrdinalIgnoreCase)
               || g.Contains("电子", StringComparison.OrdinalIgnoreCase)
               || g.Contains("民谣", StringComparison.OrdinalIgnoreCase)
               || g.Contains("说唱", StringComparison.OrdinalIgnoreCase)
               || g.Contains("嘻哈", StringComparison.OrdinalIgnoreCase)
               || g.Contains("原声", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsClassicalWorkSignal(string? workName)
    {
        if (string.IsNullOrWhiteSpace(workName)) return false;
        string w = workName.Trim();
        return w.Contains("Symphony", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Symphonie", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Concerto", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Konzert", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Sonata", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Sonate", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Quartet", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Quintet", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Trio", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Variation", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Prelude", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Prélude", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Nocturne", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Etude", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Étude", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Fugue", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Toccata", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Suite", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Partita", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Requiem", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Cantata", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Oratorio", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Overture", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Ouvertüre", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Rhapsody", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Serenade", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Divertimento", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Scherzo", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Chaconne", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Passacaglia", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Mass in", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Op.", StringComparison.OrdinalIgnoreCase)
               || w.Contains("BWV", StringComparison.OrdinalIgnoreCase)
               || w.Contains("KV", StringComparison.OrdinalIgnoreCase)
               || w.Contains("K.", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Hob.", StringComparison.OrdinalIgnoreCase)
               || w.Contains("RV ", StringComparison.OrdinalIgnoreCase)
               || w.Contains("交响", StringComparison.OrdinalIgnoreCase)
               || w.Contains("协奏", StringComparison.OrdinalIgnoreCase)
               || w.Contains("奏鸣", StringComparison.OrdinalIgnoreCase)
               || w.Contains("四重奏", StringComparison.OrdinalIgnoreCase)
               || w.Contains("变奏曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("前奏曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("夜曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("练习曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("组曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("弥撒", StringComparison.OrdinalIgnoreCase)
               || w.Contains("安魂曲", StringComparison.OrdinalIgnoreCase)
               || w.Contains("歌剧", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ClassifyIsClassical(
        string? genre,
        string? workName,
        string? composersDisplay,
        string? conductorsDisplay,
        string? title = null)
        => ClassicalMetadataEngine.IsClassicalTrack(genre, workName, composersDisplay, conductorsDisplay, title);

    private bool _hasIsClassical;
    private bool _cachedIsClassical;
    private string? _cachedIsClassicalGenre;
    private string? _cachedIsClassicalWork;
    private string? _cachedIsClassicalComposers;
    private string? _cachedIsClassicalConductors;
    private string? _cachedIsClassicalTitle;

    public bool IsClassical
    {
        get
        {
            if (_hasIsClassical
                && ReferenceEquals(_cachedIsClassicalGenre, Genre)
                && ReferenceEquals(_cachedIsClassicalWork, WorkName)
                && ReferenceEquals(_cachedIsClassicalComposers, ComposersDisplay)
                && ReferenceEquals(_cachedIsClassicalConductors, ConductorsDisplay)
                && ReferenceEquals(_cachedIsClassicalTitle, Title))
            {
                return _cachedIsClassical;
            }
            bool value = ClassifyIsClassical(Genre, WorkName, ComposersDisplay, ConductorsDisplay, Title);
            _cachedIsClassicalGenre = Genre;
            _cachedIsClassicalWork = WorkName;
            _cachedIsClassicalComposers = ComposersDisplay;
            _cachedIsClassicalConductors = ConductorsDisplay;
            _cachedIsClassicalTitle = Title;
            _cachedIsClassical = value;
            _hasIsClassical = true;
            return value;
        }
    }

    public string ClassicalFourLevelSummary =>
        IsClassical
            ? string.Join(" · ", new[]
            {
                string.IsNullOrWhiteSpace(ComposersDisplay) ? ArtistsDisplay : ComposersDisplay,
                string.IsNullOrWhiteSpace(WorkName) ? Album : WorkName,
                string.IsNullOrWhiteSpace(MovementName) ? Title : MovementName,
                ConductorsDisplay
            }.Where(s => !string.IsNullOrWhiteSpace(s)))
            : $"{ArtistsDisplay} — {Album}";

    public string AlternateVersionLabel =>
        $"{(string.IsNullOrWhiteSpace(ConductorsDisplay) ? ArtistsDisplay : ConductorsDisplay)}"
        + (Year.HasValue ? $" ({Year.Value})" : "")
        + (string.IsNullOrWhiteSpace(Publisher) ? "" : $" · {Publisher}");

    public string SpecsDisplay =>
        string.IsNullOrWhiteSpace(FullPath) || SampleRateHz <= 0
            ? "[未匹配本地曲库]" + (string.IsNullOrWhiteSpace(Album) ? "" : $" · {Album}")
            : $"{SampleRateHz / 1000.0:0.#} kHz"
              + (TempoBucket is not null ? $" · {TempoBucket}" : "")
              + (DjEnergy is not null ? $" · {DjEnergy}" : "")
              + (DjVocals is not null ? $" · {DjVocals}" : "")
              + (DjScene.Count > 0 ? $" · {string.Join(", ", DjScene)}" : "")
              + (EffectivePlayCount > 0 ? $" · {EffectivePlayCount}x" : "");

    private string? _cachedDurationDisplay;
    private int _cachedDurationMs = int.MinValue;
    private bool _cachedDurationEmptyPath;

    public string DurationDisplay
    {
        get
        {
            bool emptyPath = string.IsNullOrWhiteSpace(FullPath);
            if (_cachedDurationDisplay is not null
                && _cachedDurationMs == DurationMs
                && _cachedDurationEmptyPath == emptyPath)
            {
                return _cachedDurationDisplay;
            }
            string display;
            if (DurationMs <= 0 && emptyPath)
            {
                display = "--:--";
            }
            else
            {
                var ts = TimeSpan.FromMilliseconds(DurationMs);
                display = $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
            }
            _cachedDurationMs = DurationMs;
            _cachedDurationEmptyPath = emptyPath;
            _cachedDurationDisplay = display;
            return display;
        }
    }

    public string TitleAlbumLine => string.IsNullOrWhiteSpace(Album) ? Title : $"{Title} · {Album}";

    private string? _cachedYearDisplay;
    private int? _cachedYearValue;
    private bool _hasCachedYear;

    public string YearDisplay
    {
        get
        {
            if (_hasCachedYear && _cachedYearValue == Year)
            {
                return _cachedYearDisplay!;
            }
            string val = Year.HasValue && Year.Value > 0 ? Year.Value.ToString() : "";
            _cachedYearValue = Year;
            _cachedYearDisplay = val;
            _hasCachedYear = true;
            return val;
        }
    }

    private string? _cachedEnergyBadge;
    private string? _cachedEnergySource;

    public string EnergyBadge
    {
        get
        {
            if (_cachedEnergyBadge is not null && ReferenceEquals(_cachedEnergySource, DjEnergy))
            {
                return _cachedEnergyBadge;
            }
            string val = (DjEnergy ?? "").ToLowerInvariant() switch
            {
                "low" => "低能",
                "medium" => "中能",
                "high" => "高能",
                _ => "",
            };
            _cachedEnergySource = DjEnergy;
            _cachedEnergyBadge = val;
            return val;
        }
    }

    private string? _cachedSceneBadge;
    private IReadOnlyList<string>? _cachedSceneSource;

    public string SceneBadge
    {
        get
        {
            if (_cachedSceneBadge is not null && ReferenceEquals(_cachedSceneSource, DjScene))
            {
                return _cachedSceneBadge;
            }
            string val = DjScene.Count > 0
                ? string.Join(" · ", DjScene.Select(LocalizeSceneToken))
                : "";
            _cachedSceneSource = DjScene;
            _cachedSceneBadge = val;
            return val;
        }
    }

    private static string LocalizeSceneToken(string s) => s.Trim().ToLowerInvariant() switch
    {
        "focus" => "专注",
        "coding" => "编程",
        "relax" => "放松",
        "energy" => "活力",
        "pop" => "流行",
        _ => s.Trim(),
    };

    private string? _cachedVocalsBadge;
    private string? _cachedVocalsSource;

    public string VocalsBadge
    {
        get
        {
            if (_cachedVocalsBadge is not null && ReferenceEquals(_cachedVocalsSource, DjVocals))
            {
                return _cachedVocalsBadge;
            }
            string val = (DjVocals ?? "").ToLowerInvariant() switch
            {
                "instrumental" => "纯器乐",
                "vocal" => "含人声",
                _ => "",
            };
            _cachedVocalsSource = DjVocals;
            _cachedVocalsBadge = val;
            return val;
        }
    }

    private string? _cachedTempoDisplay;
    private string? _cachedTempoBucketSource;
    private double? _cachedTempoBpmSource;

    public string TempoDisplay
    {
        get
        {
            if (_cachedTempoDisplay is not null
                && ReferenceEquals(_cachedTempoBucketSource, TempoBucket)
                && _cachedTempoBpmSource == TempoBpm)
            {
                return _cachedTempoDisplay;
            }
            string val = !string.IsNullOrWhiteSpace(TempoBucket)
                ? (TempoBucket.Trim() switch
                {
                    "Very Slow" => "极慢",
                    "Slow" => "慢速",
                    "Moderate" => "中速",
                    "Fast" => "快速",
                    "Very Fast" => "极快",
                    _ => TempoBucket.Trim(),
                })
                : (TempoBpm is > 0 ? $"{TempoBpm.Value:0} BPM" : "");
            _cachedTempoBucketSource = TempoBucket;
            _cachedTempoBpmSource = TempoBpm;
            _cachedTempoDisplay = val;
            return val;
        }
    }

    private string? _cachedMoodBadge;
    private IReadOnlyList<string>? _cachedMoodSource;

    public string MoodBadge
    {
        get
        {
            if (_cachedMoodBadge is not null && ReferenceEquals(_cachedMoodSource, Moods))
            {
                return _cachedMoodBadge;
            }
            string val = Moods.Count > 0 ? string.Join(" · ", Moods.Take(2)) : "";
            _cachedMoodSource = Moods;
            _cachedMoodBadge = val;
            return val;
        }
    }

    public string ReplayGainBadge =>
        ReplayGainTrackDb.HasValue
            ? $"RG2 {ReplayGainTrackDb.Value:+0.0;-0.0;0.0} dB"
            : "RG2 --";
}

public sealed record StagingProposalViewItem(
    string ProposalId,
    string TrackUid,
    string TrackDisplay,
    string FieldName,
    string ValueTransition,
    string SourceBadge,
    string Status,
    string OriginalDisplay = "",
    string SuggestedDisplay = "",
    double ConfidenceFraction = 0.0,
    string ConfidenceText = "",
    string SourceOnlyLabel = ""
)
{
    public bool IsApprovedState => string.Equals(Status, "Approved", StringComparison.OrdinalIgnoreCase);
    public double ConfidenceBarWidth => Math.Clamp(ConfidenceFraction, 0.08, 1.0) * 52.0;
    public string EffectiveOriginalDisplay => string.IsNullOrWhiteSpace(OriginalDisplay) ? "未设置" : OriginalDisplay;
    public string EffectiveSuggestedDisplay => string.IsNullOrWhiteSpace(SuggestedDisplay) ? ValueTransition : SuggestedDisplay;
    public string EffectiveSourceLabel => string.IsNullOrWhiteSpace(SourceOnlyLabel) ? SourceBadge : SourceOnlyLabel;

    public static StagingProposalViewItem? SelectNextUnapproved(IReadOnlyList<StagingProposalViewItem>? items)
    {
        if (items is null || items.Count == 0) return null;
        for (int i = 0; i < items.Count; i++)
        {
            if (!items[i].IsApprovedState)
            {
                return items[i];
            }
        }
        return null;
    }

    public override string ToString() => $"{TrackDisplay} · {FieldName}: {ValueTransition} ({Status})";
}

public static class ZuneThemePresetSelector
{
    public static string ResolveActivePresetId(string? appTheme, bool useStudioSlateDark) =>
        (appTheme ?? "dark").Trim().ToLowerInvariant() switch
        {
            "light" => "warm_paper",
            "system" => "system",
            _ => useStudioSlateDark ? "studio_slate" : "oled_black",
        };
}

public sealed record EntityGroupItem(
    string Key,
    string Title,
    string Subtitle,
    string BadgeText,
    IReadOnlyList<TrackItem> Tracks,
    string? CoverArtPath = null
)
{
    public override string ToString() =>
        string.IsNullOrWhiteSpace(Subtitle) ? $"{Title} {BadgeText}".Trim() : $"{Title} · {Subtitle} {BadgeText}".Trim();
}

public sealed record QuickplayTileItem(
    string TileId,
    string Kind,
    string TargetKey,
    string Title,
    string Subtitle,
    string BadgeText,
    string? CoverArtPath,
    IReadOnlyList<TrackItem> Tracks,
    bool IsPinned = false
)
{
    public string KindMicroLabel => (Kind ?? "").ToLowerInvariant() switch
    {
        "work" => "作品",
        "playlist" => "歌单",
        "folder" => "目录",
        "genre" => "流派",
        "track" => "单曲",
        "entity" => "艺术家",
        _ => "专辑",
    };

    public string EditorialSubline =>
        IsPinned
            ? (string.IsNullOrWhiteSpace(Subtitle) ? $"{KindMicroLabel} · {BadgeText}" : $"{KindMicroLabel} · {Subtitle}")
            : (string.IsNullOrWhiteSpace(Subtitle) ? BadgeText : Subtitle);

    public override string ToString() =>
        string.IsNullOrWhiteSpace(Subtitle) ? Title : $"{Title} · {Subtitle}";
}

public sealed record SessionRelayCardItem(
    int SlotIndex,
    string SlotCode,
    string Title,
    string ProgressMeta,
    string SceneBadge,
    string? CoverArtPath,
    bool IsActive,
    bool IsPopulated
)
{
    public double CardOpacity => IsPopulated || IsActive ? 1.0 : 0.68;
    public string PrimaryActionLabel => IsPopulated ? "接续 ▶" : "存入 ↓";
    public override string ToString() => $"{SlotCode} · {Title} ({ProgressMeta})";
}

public sealed record QuickplayMaterializedSnapshot(
    IReadOnlyList<QuickplayTileItem> History,
    IReadOnlyList<QuickplayTileItem> NewAlbums,
    IReadOnlyList<QuickplayTileItem> Rediscovery,
    IReadOnlyList<QuickplayTileItem> Pins,
    long DataVersion
);

public static class QuickplayTileCollectionHelper
{
    public static bool AreEquivalent(QuickplayTileItem a, QuickplayTileItem b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (!string.Equals(a.TileId, b.TileId, StringComparison.Ordinal)
            || !string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            || !string.Equals(a.TargetKey, b.TargetKey, StringComparison.Ordinal)
            || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)
            || !string.Equals(a.Subtitle, b.Subtitle, StringComparison.Ordinal)
            || !string.Equals(a.BadgeText, b.BadgeText, StringComparison.Ordinal)
            || !string.Equals(a.CoverArtPath, b.CoverArtPath, StringComparison.Ordinal)
            || a.IsPinned != b.IsPinned
            || a.Tracks.Count != b.Tracks.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Tracks.Count; i++)
        {
            if (!string.Equals(a.Tracks[i].TrackUid, b.Tracks[i].TrackUid, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    public static int ApplyDiff(ObservableCollection<QuickplayTileItem> dest, IReadOnlyList<QuickplayTileItem> src)
    {
        int changes = 0;
        int shared = Math.Min(dest.Count, src.Count);
        for (int i = 0; i < shared; i++)
        {
            if (!AreEquivalent(dest[i], src[i]))
            {
                dest[i] = src[i];
                changes++;
            }
        }
        while (dest.Count > src.Count)
        {
            dest.RemoveAt(dest.Count - 1);
            changes++;
        }
        for (int i = shared; i < src.Count; i++)
        {
            dest.Add(src[i]);
            changes++;
        }
        return changes;
    }
}

public sealed record SubTabOption(
    string Id,
    string Label,
    bool IsActive
);

public sealed record SyncTargetDeviceOption(
    string DeviceId,
    string DisplayName,
    string BadgeText,
    bool IsShared,
    bool IsSelected
)
{
    public override string ToString() => $"{DisplayName} ({BadgeText})";
}

public sealed record PairedDeviceViewItem(
    string DeviceId,
    string DeviceName,
    string LastSyncDisplay,
    string PolicySummary = "沿用默认",
    string QueueSummary = "",
    bool IsSelected = false
)
{
    public override string ToString() => $"{DeviceName} · {LastSyncDisplay}";
}

public sealed record SyncOutboxViewItem(
    string Id,
    string KindLabel,
    string DisplayName,
    string ModeBadge,
    string DetailText,
    string DeviceId = "*",
    string ScopeBadge = "共享"
)
{
    public override string ToString() => $"{KindLabel}: {DisplayName} · {DetailText}";
}

public sealed record QueueSlotChipItem(
    int SlotIndex,
    string Label,
    string TooltipText,
    bool IsActive,
    bool IsPopulated
)
{
    public override string ToString() => Label;
}

public sealed record NowPlayingMovementItem(
    string TrackUid,
    int Index,
    string RomanLabel,
    string MovementTitle,
    string DurationDisplay,
    bool IsCurrent,
    bool IsCompleted,
    TrackItem Track
)
{
    public double LabelOpacity => IsCurrent ? 1.0 : (IsCompleted ? 0.56 : 0.84);
    public string TooltipSummary => $"{RomanLabel}. {MovementTitle} ({DurationDisplay})";
    public override string ToString() => TooltipSummary;
}

public sealed record NowPlayingMicroTagItem(
    string Label,
    string Kind,
    string Payload
)
{
    public override string ToString() => Label;
}

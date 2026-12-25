using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tonewise.Desktop.Models;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private double _masterIndexPaneWidth = 252.0;

    [ObservableProperty]
    private bool _isMasterIndexOpen = true;

    [ObservableProperty]
    private double _inspectorPaneWidth = 360.0;

    [ObservableProperty]
    private double _nowPlayingQueueWidth = 380.0;

    /// <summary>"compact" | "standard" | "comfortable".</summary>
    [ObservableProperty]
    private string _trackRowDensity = "standard";

    [ObservableProperty]
    private bool _useStudioSlateDark;

    /// <summary>"percent" | "db".</summary>
    [ObservableProperty]
    private string _volumeDisplayUnit = "percent";

    [ObservableProperty]
    private bool _isNowPlayingBookletStageMode;

    [ObservableProperty]
    private bool _isColumnFormatVisible;

    [ObservableProperty]
    private bool _isColumnReplayGainVisible;

    [ObservableProperty]
    private bool _isColumnRatingVisible;

    [ObservableProperty]
    private bool _isColumnYearVisible = true;

    [ObservableProperty]
    private bool _isColumnSceneVisible = true;

    [ObservableProperty]
    private bool _isColumnEnergyVisible = true;

    [ObservableProperty]
    private string _activeColumnPreset = "balanced";

    [ObservableProperty]
    private string _autoDjPreviewOpenerText = "点击「换一首开场」预览本次时段智能推荐首曲";

    [ObservableProperty]
    private string _autoDjActiveSlotLabel = "时段智能 AutoDJ";

    [ObservableProperty]
    private string _deepFocusCountBadge = "—";

    [ObservableProperty]
    private string _codingCountBadge = "—";

    [ObservableProperty]
    private string _relaxCountBadge = "—";

    [ObservableProperty]
    private string _sleepCountBadge = "—";

    [ObservableProperty]
    private string _quickplayResumeTitle = "尚未开始聆听";

    [ObservableProperty]
    private string _quickplayResumeSubtitle = "双击任意曲目或启动 AutoDJ 开启无损播放";

    [ObservableProperty]
    private string _quickplayResumeCoverPath = "";

    [ObservableProperty]
    private bool _isLeftMasterIndexVisible;

    partial void OnIsLeftMasterIndexVisibleChanged(bool value) =>
        ProWorkbenchStateChanged?.Invoke();

    [ObservableProperty]
    private bool _isAlbumEditorialBannerVisible;

    [ObservableProperty]
    private string _albumEditorialTitle = "";

    [ObservableProperty]
    private string _albumEditorialSubtitle = "";

    [ObservableProperty]
    private string _albumEditorialMetaLine = "";

    [ObservableProperty]
    private string _albumEditorialCoverPath = "";

    [ObservableProperty]
    private bool _albumEditorialHasBooklet;

    [ObservableProperty]
    private string _signalPathTierLabel = "待机 (Idle)";

    [ObservableProperty]
    private string _signalPathTierSummary = "未加载音频流";

    [ObservableProperty]
    private SignalPurityTier _signalPathOverallTier = SignalPurityTier.Idle;

    public ObservableCollection<SignalPathNodeItem> SignalPathNodes { get; } = [];

    public bool IsTrackDensityCompact => string.Equals(TrackRowDensity, "compact", StringComparison.OrdinalIgnoreCase);
    public bool IsTrackDensityStandard => !IsTrackDensityCompact && !IsTrackDensityComfortable;
    public bool IsTrackDensityComfortable => string.Equals(TrackRowDensity, "comfortable", StringComparison.OrdinalIgnoreCase);

    public string TrackRowDensityLabel => TrackRowDensity switch
    {
        "compact" => "紧凑 34px",
        "comfortable" => "舒展 60px",
        _ => "标准 48px",
    };

    public double ComputedTrackRowPaddingY => TrackRowDensity switch
    {
        "compact" => 3.0,
        "comfortable" => 10.0,
        _ => 6.0,
    };

    public double ComputedTrackRowCoverSize => TrackRowDensity switch
    {
        "compact" => 0.0,
        "comfortable" => 48.0,
        _ => 36.0,
    };

    public string ComputedTrackRowCoverVisibilityText => IsTrackDensityCompact ? "Collapsed" : "Visible";

    public string VolumeUnitReadoutLabel =>
        IsMuted
            ? "MUTE"
            : (string.Equals(VolumeDisplayUnit, "db", StringComparison.OrdinalIgnoreCase)
                ? $"{VolumeAttenuationDb:+0.0;-0.0;0.0} dB"
                : $"{Math.Clamp(Math.Round(VolumePercent), 0, 100):0}%");

    public string CurrentTrackCompactCodecBadge
    {
        get
        {
            var t = CurrentTrack;
            if (t is null) return "";
            string ext = Path.GetExtension(t.RelPath).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = "PCM";
            if (t.SampleRateHz > 0)
            {
                return $"{ext} {t.SampleRateHz / 1000.0:0.#}k";
            }
            return ext;
        }
    }

    public bool HasCurrentTrackCompactCodecBadge => !string.IsNullOrEmpty(CurrentTrackCompactCodecBadge);

    partial void OnMasterIndexPaneWidthChanged(double value)
    {
        double clamped = Math.Clamp(value, 196.0, 380.0);
        if (Math.Abs(clamped - value) > 0.1)
        {
            _masterIndexPaneWidth = clamped;
        }
        SaveUserSettings(placementOnly: true);
    }

    partial void OnIsMasterIndexOpenChanged(bool value)
    {
        RefreshLeftMasterIndexVisibility();
        SaveUserSettings(placementOnly: true);
    }

    partial void OnInspectorPaneWidthChanged(double value)
    {
        double clamped = Math.Clamp(value, 296.0, 520.0);
        if (Math.Abs(clamped - value) > 0.1)
        {
            _inspectorPaneWidth = clamped;
        }
        SaveUserSettings(placementOnly: true);
    }

    partial void OnNowPlayingQueueWidthChanged(double value)
    {
        double clamped = Math.Clamp(value, 310.0, 520.0);
        if (Math.Abs(clamped - value) > 0.1)
        {
            _nowPlayingQueueWidth = clamped;
        }
        SaveUserSettings(placementOnly: true);
    }

    partial void OnTrackRowDensityChanged(string value)
    {
        OnPropertyChanged(nameof(IsTrackDensityCompact));
        OnPropertyChanged(nameof(IsTrackDensityStandard));
        OnPropertyChanged(nameof(IsTrackDensityComfortable));
        OnPropertyChanged(nameof(TrackRowDensityLabel));
        OnPropertyChanged(nameof(ComputedTrackRowPaddingY));
        OnPropertyChanged(nameof(ComputedTrackRowCoverSize));
        OnPropertyChanged(nameof(ComputedTrackRowCoverVisibilityText));
        SaveUserSettings();
        ProWorkbenchStateChanged?.Invoke();
    }

    partial void OnUseStudioSlateDarkChanged(bool value)
    {
        SaveUserSettings();
        ProWorkbenchStateChanged?.Invoke();
    }

    partial void OnVolumeDisplayUnitChanged(string value)
    {
        OnPropertyChanged(nameof(VolumeUnitReadoutLabel));
        SaveUserSettings();
    }

    public event Action? ProWorkbenchStateChanged;

    [RelayCommand]
    public void ToggleMasterIndexPane() => IsMasterIndexOpen = !IsMasterIndexOpen;

    [RelayCommand]
    public void CycleTrackRowDensity()
    {
        TrackRowDensity = TrackRowDensity switch
        {
            "compact" => "standard",
            "standard" => "comfortable",
            _ => "compact",
        };
        Notify($"表格密度：{TrackRowDensityLabel}", "info");
    }

    [RelayCommand]
    public void ToggleVolumeDisplayUnit()
    {
        VolumeDisplayUnit = string.Equals(VolumeDisplayUnit, "db", StringComparison.OrdinalIgnoreCase)
            ? "percent"
            : "db";
        OnPropertyChanged(nameof(VolumeUnitReadoutLabel));
    }

    [RelayCommand]
    public void ToggleNowPlayingBookletStage()
    {
        if (!HasBookletPdf)
        {
            Notify("当前专辑未附带数字册页 PDF。", "info");
            return;
        }
        IsNowPlayingBookletStageMode = !IsNowPlayingBookletStageMode;
        ProWorkbenchStateChanged?.Invoke();
    }

    public void RefreshLeftMasterIndexVisibility()
    {
        bool shouldShow = IsMasterIndexOpen
            && IsEntityBrowserVisible
            && !IsAlbumsGridMode
            && !IsClassicalComposerViewVisible
            && !IsSyncScrobbleViewVisible
            && !IsSettingsViewVisible;
        if (IsLeftMasterIndexVisible != shouldShow)
        {
            IsLeftMasterIndexVisible = shouldShow;
        }
        RefreshAlbumEditorialBannerState();
    }

    public void RefreshAlbumEditorialBannerState()
    {
        var selected = SelectedEntityGroup;
        bool show = IsAlbumsGridMode && HasSelectedEntityGroup && selected is not null && IsTrackTableVisible;
        if (!show || selected is null)
        {
            IsAlbumEditorialBannerVisible = false;
            return;
        }

        var tracks = selected.Tracks;
        int totalMs = tracks.Sum(t => Math.Max(0, t.DurationMs));
        var durSpan = TimeSpan.FromMilliseconds(totalMs);
        string durLabel = durSpan.TotalHours >= 1
            ? $"{(int)durSpan.TotalHours}:{durSpan.Minutes:D2}:{durSpan.Seconds:D2}"
            : $"{(int)durSpan.TotalMinutes}:{durSpan.Seconds:D2}";
        var first = tracks.FirstOrDefault();
        string yearLabel = first?.Year is > 0 ? first.Year.ToString()! : "";
        string publisherLabel = first?.Publisher ?? "";
        string formatLabel = first is not null
            ? Path.GetExtension(first.RelPath).TrimStart('.').ToUpperInvariant()
            : "";
        string rateLabel = first is not null && first.SampleRateHz > 0
            ? $"{first.SampleRateHz / 1000.0:0.#} kHz"
            : "";
        string rgLabel = first?.ReplayGainAlbumDb is double albRg
            ? $"RG {albRg:+0.0;-0.0;0.0} dB"
            : (first?.ReplayGainTrackDb is double trkRg ? $"RG {trkRg:+0.0;-0.0;0.0} dB" : "");

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(yearLabel)) parts.Add(yearLabel);
        if (!string.IsNullOrWhiteSpace(publisherLabel)) parts.Add(publisherLabel);
        parts.Add($"{tracks.Count} 首 · {durLabel}");
        if (!string.IsNullOrWhiteSpace(formatLabel) && !string.IsNullOrWhiteSpace(rateLabel))
            parts.Add($"{formatLabel} {rateLabel}");
        if (!string.IsNullOrWhiteSpace(rgLabel)) parts.Add(rgLabel);

        AlbumEditorialTitle = selected.Title;
        AlbumEditorialSubtitle = selected.Subtitle;
        AlbumEditorialMetaLine = string.Join(" · ", parts);
        AlbumEditorialCoverPath = tracks.Select(t => t.CoverArtPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? "";
        AlbumEditorialHasBooklet = tracks.Any(t => !string.IsNullOrWhiteSpace(t.BookletPdfPath));
        IsAlbumEditorialBannerVisible = true;
    }

    public void PlaySelectedAlbumFromStart()
    {
        var tracks = SelectedEntityGroup?.Tracks;
        if (tracks is null || tracks.Count == 0) return;
        PlaySelectedTracksImmediate(tracks);
    }

    public void RefreshSignalPathGraph()
    {
        var track = CurrentTrack;
        bool hasTrack = track is not null;
        string codec = hasTrack ? Path.GetExtension(track!.RelPath).TrimStart('.').ToUpperInvariant() : "";
        int sampleRate = track?.SampleRateHz ?? 0;
        int bitDepth = sampleRate >= 88200 || string.Equals(codec, "FLAC", StringComparison.OrdinalIgnoreCase) ? 24 : 16;
        double? rgDb = ReplayGainMode switch
        {
            "album" => track?.ReplayGainAlbumDb ?? track?.ReplayGainTrackDb,
            "track" => track?.ReplayGainTrackDb,
            "dynamic" => IsShuffleEnabled ? track?.ReplayGainTrackDb : (track?.ReplayGainAlbumDb ?? track?.ReplayGainTrackDb),
            _ => null,
        };
        bool hasEq = Math.Abs(EqBand0Db) > 0.05 || Math.Abs(EqBand1Db) > 0.05 || Math.Abs(EqBand2Db) > 0.05
            || Math.Abs(EqBand3Db) > 0.05 || Math.Abs(EqBand4Db) > 0.05 || Math.Abs(EqBand5Db) > 0.05
            || Math.Abs(EqBand6Db) > 0.05 || Math.Abs(EqBand7Db) > 0.05 || Math.Abs(EqBand8Db) > 0.05
            || Math.Abs(EqBand9Db) > 0.05 || _usingExternalEqFile || IsAutoEqEnabled;

        var graph = SignalPathNodeBuilder.Build(
            hasTrack: hasTrack,
            codecLabel: codec,
            sampleRateHz: sampleRate,
            bitDepth: bitDepth,
            isExclusive: PreferWasapiExclusive,
            isDspEnabled: IsDspEnabled,
            isGainMatchedBypass: IsGainMatchedBypass,
            hasEqOrAutoEq: hasEq,
            isCrossfeedEnabled: IsCrossfeedEnabled,
            hasFirImpulse: HasFirImpulse,
            replayGainMode: ReplayGainMode,
            replayGainDb: rgDb,
            headroomDb: HeadroomDb,
            upsamplingMode: UpsamplingMode,
            isTpdfDitherEnabled: IsTpdfDitherEnabled,
            isVolumeLockedAtZeroDb: IsVolumeLockedByBitPerfect,
            endpointName: SelectedEndpoint?.FriendlyName,
            activePresetName: DspPresetId);

        SignalPathOverallTier = graph.OverallTier;
        SignalPathTierLabel = graph.TierLabel;
        SignalPathTierSummary = graph.TierSummary;
        SignalPathNodes.Clear();
        foreach (var node in graph.Nodes)
        {
            SignalPathNodes.Add(node);
        }
        OnPropertyChanged(nameof(CurrentTrackCompactCodecBadge));
        OnPropertyChanged(nameof(HasCurrentTrackCompactCodecBadge));
        OnPropertyChanged(nameof(VolumeUnitReadoutLabel));
    }

    public void RefreshQuickplayDashboardTelemetry()
    {
        var all = _allTracks;
        if (all.Count == 0)
        {
            DeepFocusCountBadge = "0 首";
            CodingCountBadge = "0 首";
            RelaxCountBadge = "0 首";
            SleepCountBadge = "0 首";
            return;
        }

        int focus = 0, coding = 0, relax = 0, sleep = 0;
        for (int i = 0; i < all.Count; i++)
        {
            var t = all[i];
            bool vocal = string.Equals(t.DjVocals, "vocal", StringComparison.OrdinalIgnoreCase);
            bool lowEnergy = string.Equals(t.DjEnergy, "low", StringComparison.OrdinalIgnoreCase);
            if (!vocal && lowEnergy && t.DjScene.Any(s => s.Equals("focus", StringComparison.OrdinalIgnoreCase))) focus++;
            if (!vocal && t.DjScene.Any(s => s.Equals("coding", StringComparison.OrdinalIgnoreCase))) coding++;
            if (t.DjScene.Any(s => s.Equals("relax", StringComparison.OrdinalIgnoreCase))) relax++;
            if (lowEnergy || (t.TempoBpm is > 0 and <= 78)) sleep++;
        }
        DeepFocusCountBadge = $"{focus} 首";
        CodingCountBadge = $"{coding} 首";
        RelaxCountBadge = $"{relax} 首";
        SleepCountBadge = $"{sleep} 首";

        if (CurrentTrack is { } cur)
        {
            QuickplayResumeTitle = cur.Title;
            QuickplayResumeSubtitle = $"{cur.ArtistsDisplay} · {cur.Album}";
            QuickplayResumeCoverPath = cur.CoverArtPath ?? "";
        }
        else if (QuickplayHistory.Count > 0)
        {
            var hist = QuickplayHistory[0];
            QuickplayResumeTitle = hist.Title;
            QuickplayResumeSubtitle = hist.Subtitle;
            QuickplayResumeCoverPath = hist.CoverArtPath ?? "";
        }

        int hour = DateTime.Now.Hour;
        AutoDjActiveSlotLabel = hour switch
        {
            >= 5 and < 11 => "晨间唤醒 · AutoDJ",
            >= 11 and < 14 => "午间小憩 · AutoDJ",
            >= 14 and < 18 => "午后心流 · AutoDJ",
            >= 18 and < 22 => "晚间鉴赏 · AutoDJ",
            _ => "深夜助眠 · AutoDJ",
        };
    }

    private string? _lastRerolledOpenerUid;

    [RelayCommand]
    public void RerollAutoDjOpener()
    {
        var playable = _allTracks.Where(t => !string.IsNullOrWhiteSpace(t.FullPath)).ToList();
        if (playable.Count == 0)
        {
            AutoDjPreviewOpenerText = "请先加载本地音乐目录";
            return;
        }

        var now = DateTime.Now;
        var candidates = playable
            .Where(t => !string.Equals(t.TrackUid, _lastRerolledOpenerUid, StringComparison.Ordinal))
            .OrderByDescending(t =>
            {
                bool matchesHour = now.Hour switch
                {
                    >= 22 or < 6 => string.Equals(t.DjEnergy, "low", StringComparison.OrdinalIgnoreCase),
                    >= 9 and < 18 => t.DjScene.Any(s => s.Equals("focus", StringComparison.OrdinalIgnoreCase) || s.Equals("coding", StringComparison.OrdinalIgnoreCase)),
                    _ => true,
                };
                return (matchesHour ? 2 : 0) + (t.Rating >= 4 ? 1 : 0);
            })
            .Take(Math.Min(40, playable.Count))
            .ToList();

        if (candidates.Count == 0) candidates = playable;
        var picked = candidates[Random.Shared.Next(candidates.Count)];
        _lastRerolledOpenerUid = picked.TrackUid;
        string bpm = picked.TempoBpm is > 0 ? $" · {picked.TempoBpm:0} BPM" : "";
        AutoDjPreviewOpenerText = $"推荐开场：{picked.Title} — {picked.ArtistsDisplay}{bpm}";
    }

    public void ApplyColumnPreset(string presetId)
    {
        ActiveColumnPreset = presetId;
        switch (presetId)
        {
            case "classical":
                IsColumnYearVisible = true;
                IsColumnSceneVisible = false;
                IsColumnEnergyVisible = false;
                IsColumnFormatVisible = true;
                IsColumnReplayGainVisible = false;
                IsColumnRatingVisible = true;
                break;
            case "engineering":
                IsColumnYearVisible = false;
                IsColumnSceneVisible = false;
                IsColumnEnergyVisible = true;
                IsColumnFormatVisible = true;
                IsColumnReplayGainVisible = true;
                IsColumnRatingVisible = false;
                break;
            default:
                IsColumnYearVisible = true;
                IsColumnSceneVisible = true;
                IsColumnEnergyVisible = true;
                IsColumnFormatVisible = false;
                IsColumnReplayGainVisible = false;
                IsColumnRatingVisible = false;
                break;
        }
        ProWorkbenchStateChanged?.Invoke();
    }

    public void RateTracksQuick(IReadOnlyList<TrackItem> tracks, int rating)
    {
        if (tracks is null || tracks.Count == 0) return;
        int clamped = Math.Clamp(rating, 0, 5);
        _ = ApplyLexiconTagsToTracksAsync(tracks, new Dictionary<string, string?>
        {
            ["rating"] = clamped.ToString(),
        });
        Notify(clamped == 0
            ? $"已清空 {tracks.Count} 首曲目星级"
            : $"已将 {tracks.Count} 首曲目设为 {clamped} 星", "success");
    }

    public void AddTracksToOutboxByDrop(IReadOnlyList<TrackItem> tracks)
    {
        if (tracks.Count == 0) return;
        _ = SendTracksToPhoneAsync(tracks);
    }

    public void RestoreProWorkbenchSettings(DesktopUserSettings saved)
    {
        MasterIndexPaneWidth = Math.Clamp(saved.MasterIndexPaneWidth, 196.0, 380.0);
        IsMasterIndexOpen = saved.IsMasterIndexOpen;
        InspectorPaneWidth = Math.Clamp(saved.InspectorPaneWidth, 296.0, 520.0);
        NowPlayingQueueWidth = Math.Clamp(saved.NowPlayingQueueWidth, 310.0, 520.0);
        TrackRowDensity = saved.TrackRowDensity is "compact" or "comfortable" ? saved.TrackRowDensity : "standard";
        UseStudioSlateDark = saved.UseStudioSlateDark;
        VolumeDisplayUnit = string.Equals(saved.VolumeDisplayUnit, "db", StringComparison.OrdinalIgnoreCase) ? "db" : "percent";
    }
}

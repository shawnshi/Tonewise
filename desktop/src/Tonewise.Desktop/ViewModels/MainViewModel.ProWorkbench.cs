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
    private string _autoDjOpenerTitle = "尚未加载本地曲库";

    [ObservableProperty]
    private string _autoDjOpenerSubtitle = "选择音乐文件夹后，将按当前时段编排 50 首平滑过渡曲单";

    [ObservableProperty]
    private string _autoDjOpenerCoverPath = "";

    [ObservableProperty]
    private string _autoDjFormulaSummary = "常听 60% · 沉睡唤醒 40% · 邻曲节奏平滑 · 作品整部连播";

    [ObservableProperty]
    private double _autoDjArcH1 = 12.0;

    [ObservableProperty]
    private double _autoDjArcH2 = 18.0;

    [ObservableProperty]
    private double _autoDjArcH3 = 22.0;

    [ObservableProperty]
    private double _autoDjArcH4 = 19.0;

    [ObservableProperty]
    private double _autoDjArcH5 = 15.0;

    public ObservableCollection<SessionRelayCardItem> SessionRelayCards { get; } = [];

    public bool IsQuickplayIdleResumeVisible =>
        !IsPlaying && (CurrentTrack is not null || QuickplayHistory.Count > 0);

    public bool HasNoLanOutboxItems => !HasLanOutboxItems;
    public bool HasNoPairedDevices => !HasPairedDevices;
    public bool IsMirrorPruneCalmSafe => !IsMirrorPruneEnabled;

    public string MirrorPruneCalmBadgeText =>
        IsMirrorPruneEnabled
            ? "镜像清理已启用 · 同步时将移除手机端不在清单中的曲目"
            : "安全只增模式 · 仅推送新增与变更，不删除手机既有文件";

    [ObservableProperty]
    private double _libraryHealthPercent = 100.0;

    [ObservableProperty]
    private string _libraryHealthLabel = "馆藏完整度 100%";

    [ObservableProperty]
    private string _usbExportScopeSummary = "待导出曲目：0 首";

    [ObservableProperty]
    private string _usbExportSpecsSummary = "选择本地曲库后自动计算导出体量与 .m3u8 列表规格";

    [ObservableProperty]
    private string _selectedDspRackModule = "eq";

    [ObservableProperty]
    private string _settingsSectionSubtitle = "64-bit 浮点声学信号机架、独占传输与响度校准";

    [ObservableProperty]
    private string _rackOutputStatusBadge = "输出端点就绪";

    [ObservableProperty]
    private string _rackSpaceStatusBadge = "原生立体声";

    [ObservableProperty]
    private string _rackResamplerStatusBadge = "128-Tap 线性相位 · 原生采样率";

    [ObservableProperty]
    private string _rackLoudnessStatusBadge = "动态 ReplayGain";

    [ObservableProperty]
    private string _storageLibraryStatsHeadline = "尚未加载本地无损音乐目录";

    [ObservableProperty]
    private string _storageCodecBreakdownText = "支持 FLAC · DSD (DSF/DFF/SACD ISO) · ALAC · WAV · AIFF · CUE · OGG/Opus";

    public bool IsRackOutputVisible => string.Equals(SelectedDspRackModule, "output", StringComparison.OrdinalIgnoreCase);
    public bool IsRackEqVisible => string.Equals(SelectedDspRackModule, "eq", StringComparison.OrdinalIgnoreCase);
    public bool IsRackAutoEqVisible => string.Equals(SelectedDspRackModule, "autoeq", StringComparison.OrdinalIgnoreCase);
    public bool IsRackSpaceVisible => string.Equals(SelectedDspRackModule, "space", StringComparison.OrdinalIgnoreCase);
    public bool IsRackResamplerVisible => string.Equals(SelectedDspRackModule, "resampler", StringComparison.OrdinalIgnoreCase);
    public bool IsRackLoudnessVisible => string.Equals(SelectedDspRackModule, "loudness", StringComparison.OrdinalIgnoreCase);

    public double RackOutputBarOpacity => IsRackOutputVisible ? 1.0 : 0.0;
    public double RackEqBarOpacity => IsRackEqVisible ? 1.0 : 0.0;
    public double RackAutoEqBarOpacity => IsRackAutoEqVisible ? 1.0 : 0.0;
    public double RackSpaceBarOpacity => IsRackSpaceVisible ? 1.0 : 0.0;
    public double RackResamplerBarOpacity => IsRackResamplerVisible ? 1.0 : 0.0;
    public double RackLoudnessBarOpacity => IsRackLoudnessVisible ? 1.0 : 0.0;

    partial void OnSelectedDspRackModuleChanged(string value)
    {
        OnPropertyChanged(nameof(IsRackOutputVisible));
        OnPropertyChanged(nameof(IsRackEqVisible));
        OnPropertyChanged(nameof(IsRackAutoEqVisible));
        OnPropertyChanged(nameof(IsRackSpaceVisible));
        OnPropertyChanged(nameof(IsRackResamplerVisible));
        OnPropertyChanged(nameof(IsRackLoudnessVisible));
        OnPropertyChanged(nameof(RackOutputBarOpacity));
        OnPropertyChanged(nameof(RackEqBarOpacity));
        OnPropertyChanged(nameof(RackAutoEqBarOpacity));
        OnPropertyChanged(nameof(RackSpaceBarOpacity));
        OnPropertyChanged(nameof(RackResamplerBarOpacity));
        OnPropertyChanged(nameof(RackLoudnessBarOpacity));
    }

    [RelayCommand]
    public void ExitSettingsOrGoBack()
    {
        if (CanNavigateBack)
        {
            GoBack();
            if (!IsNavSettings) return;
        }
        NavigateToPrimary("collection", "tracks");
    }

    private long _cachedStorageStatsVersion = -1;
    private int _cachedStorageStatsCount = -1;
    private string _cachedStorageHeadline = "";
    private string _cachedStorageCodecBreakdown = "";
    private long _cachedQuickplayCountsVersion = -1;
    private int _cachedQuickplayCountsCount = -1;
    private string _cachedDeepFocusBadge = "0 首";
    private string _cachedCodingBadge = "0 首";
    private string _cachedRelaxBadge = "0 首";
    private string _cachedSleepBadge = "0 首";

    public void RefreshSettingsRackAndStorageTelemetry()
    {
        string epName = string.IsNullOrWhiteSpace(SelectedEndpoint?.FriendlyName) ? "系统默认声卡" : SelectedEndpoint!.FriendlyName;
        string modeText = PreferWasapiExclusive ? "WASAPI 独占" : "WASAPI 共享";
        string lockText = (PreferWasapiExclusive && LockVolumeOnBitPerfect) ? " · 0dB 直通锁" : "";
        RackOutputStatusBadge = $"{modeText}{lockText} · {epName}";

        if (IsCrossfeedEnabled || LeftDelayUs > 0.5 || RightDelayUs > 0.5 || IsMonoFoldEnabled)
        {
            var parts = new List<string>(3);
            if (IsCrossfeedEnabled) parts.Add($"{CrossfeedModel} {CrossfeedFeedDb:0.0} dB");
            if (LeftDelayUs > 0.5 || RightDelayUs > 0.5) parts.Add($"延时 L{LeftDelayUs:0}/R{RightDelayUs:0} μs");
            if (IsMonoFoldEnabled) parts.Add("单声道折叠");
            RackSpaceStatusBadge = string.Join(" · ", parts);
        }
        else
        {
            RackSpaceStatusBadge = "声场旁路 · 原生立体声分离度";
        }

        string upText = UpsamplingMode switch
        {
            "Integer2x" => "2× 整数倍频",
            "Integer4x" => "4× 整数倍频",
            "MaxIntegerMultiple" => "最大整数倍频",
            _ => "原生采样率",
        };
        string dsdText = string.Equals(DsdPlaybackMode, "DoP", StringComparison.OrdinalIgnoreCase) ? "DoP v1.1" : "64-bit DXD";
        RackResamplerStatusBadge = $"{ResamplerPhaseMode} · {upText} · {dsdText}";

        string rgText = ReplayGainMode switch
        {
            "track" => "单曲 RG",
            "album" => "专辑 RG",
            "off" => "RG 关闭",
            _ => "动态智能 RG",
        };
        string isoText = IsIso226Enabled ? "ISO 226 开" : "等响度关";
        RackLoudnessStatusBadge = $"{rgText} · {isoText} · 余量 {HeadroomDb:+0.0;-0.0;0.0} dB";

        int total = _allTracks.Count;
        if (total <= 0)
        {
            StorageLibraryStatsHeadline = "尚未加载本地无损音乐目录";
            StorageCodecBreakdownText = "支持 FLAC · DSD (DSF/DFF/SACD ISO) · ALAC · WAV · AIFF · CUE · OGG/Opus";
            _cachedStorageStatsVersion = _libraryDataVersion;
            _cachedStorageStatsCount = 0;
            _cachedStorageHeadline = StorageLibraryStatsHeadline;
            _cachedStorageCodecBreakdown = StorageCodecBreakdownText;
            return;
        }

        if (_cachedStorageStatsVersion == _libraryDataVersion && _cachedStorageStatsCount == total)
        {
            StorageLibraryStatsHeadline = _cachedStorageHeadline;
            StorageCodecBreakdownText = _cachedStorageCodecBreakdown;
            return;
        }

        int flac = 0, dsd = 0, pcmWavAiff = 0, m4aAlac = 0, other = 0;
        var albums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < total; i++)
        {
            var t = _allTracks[i];
            if (!string.IsNullOrWhiteSpace(t.Album)) albums.Add(t.Album.Trim());
            string ext = Path.GetExtension(t.RelPath).TrimStart('.').ToLowerInvariant();
            switch (ext)
            {
                case "flac": flac++; break;
                case "dsf" or "dff" or "iso": dsd++; break;
                case "wav" or "aiff" or "aif": pcmWavAiff++; break;
                case "m4a" or "alac": m4aAlac++; break;
                default: other++; break;
            }
        }

        StorageLibraryStatsHeadline = $"已索引 {total:N0} 首音轨 · {albums.Count:N0} 张专辑";
        var codecParts = new List<string>(5);
        if (flac > 0) codecParts.Add($"FLAC {flac:N0} 首 ({100.0 * flac / total:0.#}%)");
        if (dsd > 0) codecParts.Add($"DSD {dsd:N0} 首 ({100.0 * dsd / total:0.#}%)");
        if (pcmWavAiff > 0) codecParts.Add($"WAV/AIFF {pcmWavAiff:N0} 首");
        if (m4aAlac > 0) codecParts.Add($"ALAC/M4A {m4aAlac:N0} 首");
        if (other > 0) codecParts.Add($"其他格式 {other:N0} 首");
        StorageCodecBreakdownText = string.Join("  ·  ", codecParts);
        _cachedStorageStatsVersion = _libraryDataVersion;
        _cachedStorageStatsCount = total;
        _cachedStorageHeadline = StorageLibraryStatsHeadline;
        _cachedStorageCodecBreakdown = StorageCodecBreakdownText;
    }

    public void RefreshUsbExportPreviewTelemetry()
    {
        var source = FilteredTracks.Count > 0 ? FilteredTracks : (IReadOnlyList<TrackItem>)_allTracks;
        int count = source.Count;
        long totalDurationMs = 0;
        int losslessCount = 0;
        for (int i = 0; i < count; i++)
        {
            var t = source[i];
            totalDurationMs += Math.Max(0, t.DurationMs);
            string ext = Path.GetExtension(t.RelPath).TrimStart('.').ToLowerInvariant();
            if (ext is "flac" or "wav" or "aiff" or "aif" or "alac" or "m4a" or "dsf" or "dff" or "ape" or "wv")
            {
                losslessCount++;
            }
        }

        double totalHours = totalDurationMs / 3_600_000.0;
        // Conservative lossless bitrate estimate (~950 kbps avg across CD/Hi-Res) when raw file size isn't cached in TrackItem
        double estMb = (totalDurationMs / 1000.0) * (losslessCount > count / 2 ? 0.115 : 0.038);
        string sizeLabel = estMb >= 1024.0 ? $"{estMb / 1024.0:F2} GB" : $"{estMb:F0} MB";
        string durLabel = totalHours >= 1.0 ? $"{totalHours:F1} 小时" : $"{totalDurationMs / 60_000.0:F0} 分钟";
        string scopeSource = FilteredTracks.Count > 0 && FilteredTracks.Count < _allTracks.Count
            ? "当前筛选范围"
            : "全量曲库范围";

        UsbExportScopeSummary = $"{scopeSource}：{count:N0} 首曲目 · 累计播放时长 {durLabel}";
        UsbExportSpecsSummary = count > 0
            ? $"预估占用空间约 {sizeLabel}（无损占比 {(100.0 * losslessCount / count):F0}%） · 自动生成 UTF-8 无 BOM 车机 .m3u8 与规范尺寸封面"
            : "当前列表暂无可导出曲目，请先加载音乐目录或放宽筛选条件";
    }

    [RelayCommand]
    public void CopyLanHostUrl()
    {
        if (string.IsNullOrWhiteSpace(LanHostUrlsText) || !LanHostUrlsText.Contains("http", StringComparison.OrdinalIgnoreCase))
        {
            Notify("请先开启局域网同步服务以获取本机地址。", "info");
            return;
        }
        try
        {
            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(LanHostUrlsText.Trim());
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            Notify($"已复制局域网服务地址：{LanHostUrlsText.Trim()}", "success");
        }
        catch (Exception ex)
        {
            Notify($"复制地址失败：{ex.Message}", "warning");
        }
    }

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
        NotifyThemePresetSelectionChanged();
        SaveUserSettings();
        ProWorkbenchStateChanged?.Invoke();
    }

    public static string ResolveActiveThemePresetId(string? appTheme, bool useStudioSlateDark) =>
        ZuneThemePresetSelector.ResolveActivePresetId(appTheme, useStudioSlateDark);

    public bool IsThemeOledBlackSelected => ResolveActiveThemePresetId(AppTheme, UseStudioSlateDark) == "oled_black";
    public bool IsThemeStudioSlateSelected => ResolveActiveThemePresetId(AppTheme, UseStudioSlateDark) == "studio_slate";
    public bool IsThemeWarmPaperSelected => ResolveActiveThemePresetId(AppTheme, UseStudioSlateDark) == "warm_paper";
    public bool IsThemeSystemSelected => ResolveActiveThemePresetId(AppTheme, UseStudioSlateDark) == "system";

    public void NotifyThemePresetSelectionChanged()
    {
        OnPropertyChanged(nameof(IsThemeOledBlackSelected));
        OnPropertyChanged(nameof(IsThemeStudioSlateSelected));
        OnPropertyChanged(nameof(IsThemeWarmPaperSelected));
        OnPropertyChanged(nameof(IsThemeSystemSelected));
    }

    public static StagingProposalViewItem? SelectNextUnapprovedProposal(IReadOnlyList<StagingProposalViewItem>? items) =>
        StagingProposalViewItem.SelectNextUnapproved(items);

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
        RefreshSettingsRackAndStorageTelemetry();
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

        if (_cachedQuickplayCountsVersion != _libraryDataVersion || _cachedQuickplayCountsCount != all.Count)
        {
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
            _cachedDeepFocusBadge = $"{focus} 首";
            _cachedCodingBadge = $"{coding} 首";
            _cachedRelaxBadge = $"{relax} 首";
            _cachedSleepBadge = $"{sleep} 首";
            _cachedQuickplayCountsVersion = _libraryDataVersion;
            _cachedQuickplayCountsCount = all.Count;
        }
        DeepFocusCountBadge = _cachedDeepFocusBadge;
        CodingCountBadge = _cachedCodingBadge;
        RelaxCountBadge = _cachedRelaxBadge;
        SleepCountBadge = _cachedSleepBadge;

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
            >= 5 and < 11 => "晨间唤醒 · 50 首无损编排",
            >= 11 and < 14 => "午间小憩 · 50 首无损编排",
            >= 14 and < 18 => "午后心流 · 50 首无损编排",
            >= 18 and < 22 => "晚间鉴赏 · 50 首无损编排",
            _ => "深夜沉静 · 50 首无损编排",
        };
        (AutoDjArcH1, AutoDjArcH2, AutoDjArcH3, AutoDjArcH4, AutoDjArcH5) = hour switch
        {
            >= 5 and < 11 => (9.0, 13.0, 18.0, 22.0, 25.0),
            >= 11 and < 14 => (15.0, 17.0, 18.0, 16.0, 13.0),
            >= 14 and < 18 => (16.0, 22.0, 25.0, 23.0, 19.0),
            >= 18 and < 22 => (18.0, 23.0, 25.0, 20.0, 14.0),
            _ => (23.0, 18.0, 14.0, 10.0, 7.0),
        };

        if (string.IsNullOrEmpty(_lastRerolledOpenerUid)
            || !all.Any(t => string.Equals(t.TrackUid, _lastRerolledOpenerUid, StringComparison.Ordinal)))
        {
            RerollAutoDjOpener();
        }
        RefreshSessionRelayCards();
        OnPropertyChanged(nameof(IsQuickplayIdleResumeVisible));
    }

    public void NotifyQuickplayPlaybackStateChanged()
    {
        OnPropertyChanged(nameof(IsQuickplayIdleResumeVisible));
        RefreshSessionRelayCards();
    }

    public void RefreshSessionRelayCards()
    {
        var byUid = GetTrackByUidMap();

        var nextCards = new List<SessionRelayCardItem>(5);
        for (int idx = 1; idx <= 5; idx++)
        {
            var slot = SessionSlots.FirstOrDefault(s => s.SlotIndex == idx);
            int total = slot?.QueueTrackUids.Count ?? 0;
            bool populated = total > 0;
            bool active = ActiveSessionSlotIndex == idx;
            string? coverPath = null;
            string? activeTrackTitle = null;
            if (populated && slot is not null)
            {
                int curIdx = Math.Clamp(slot.CurrentIndex, 0, total - 1);
                if (byUid.TryGetValue(slot.QueueTrackUids[curIdx], out var curTrack))
                {
                    activeTrackTitle = curTrack.Title;
                    if (!string.IsNullOrWhiteSpace(curTrack.CoverArtPath))
                    {
                        coverPath = curTrack.CoverArtPath;
                    }
                }
                if (string.IsNullOrWhiteSpace(coverPath))
                {
                    foreach (string uid in slot.QueueTrackUids)
                    {
                        if (byUid.TryGetValue(uid, out var fallback) && !string.IsNullOrWhiteSpace(fallback.CoverArtPath))
                        {
                            coverPath = fallback.CoverArtPath;
                            break;
                        }
                    }
                }
            }

            string title = populated && !string.IsNullOrWhiteSpace(slot?.Name)
                ? slot!.Name
                : $"接力槽 {idx:D2}";
            string progress = populated && slot is not null
                ? $"第 {Math.Clamp(slot.CurrentIndex + 1, 1, total)} / {total} 首"
                : "空槽位 · 待存入队列";
            string rawSceneId = (slot?.SceneId ?? "").Trim().ToLowerInvariant();
            string mappedScene = rawSceneId switch
            {
                "focus" or "11111111-1111-4111-8111-111111111111" => "专注",
                "coding" or "22222222-2222-4222-8222-222222222222" => "编程",
                "relax" or "33333333-3333-4333-8333-333333333333" => "松弛",
                "night" or "sleep" or "44444444-4444-4444-8444-444444444444" => "深夜",
                "energy" or "55555555-5555-4555-8555-555555555555" => "活力",
                "pop" or "66666666-6666-4666-8666-666666666666" => "流行",
                "" or "all" => populated ? "跨端队列" : "空闲",
                _ => Guid.TryParse(rawSceneId, out _) ? "跨端接力" : rawSceneId,
            };
            string sceneBadge = !string.IsNullOrWhiteSpace(activeTrackTitle)
                ? activeTrackTitle
                : mappedScene;

            nextCards.Add(new SessionRelayCardItem(
                SlotIndex: idx,
                SlotCode: $"{idx:D2}",
                Title: title,
                ProgressMeta: progress,
                SceneBadge: sceneBadge,
                CoverArtPath: coverPath,
                IsActive: active,
                IsPopulated: populated));
        }

        if (SessionRelayCards.Count != nextCards.Count)
        {
            SessionRelayCards.Clear();
            foreach (var c in nextCards) SessionRelayCards.Add(c);
            return;
        }

        for (int i = 0; i < nextCards.Count; i++)
        {
            if (SessionRelayCards[i] != nextCards[i])
            {
                SessionRelayCards[i] = nextCards[i];
            }
        }
    }

    public void InspectOrOpenQuickplayTile(QuickplayTileItem? tile)
    {
        if (tile is null) return;
        string kind = (tile.Kind ?? "").Trim().ToLowerInvariant();

        if (kind == "playlist")
        {
            NavigateToPrimary("collection", "playlists");
            var pl = Playlists.FirstOrDefault(p =>
                string.Equals(p.Name, tile.TargetKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, tile.Title, StringComparison.OrdinalIgnoreCase));
            if (pl is not null)
            {
                SelectPlaylist(pl);
            }
            return;
        }

        if (kind == "work")
        {
            var first = tile.Tracks.FirstOrDefault();
            string? composer = first is not null ? SplitComposers(first.ComposersDisplay).FirstOrDefault() : null;
            if (!string.IsNullOrWhiteSpace(composer))
            {
                ShowClassicalEnsembles = false;
                NavigateToPrimary("collection", "classical");
                OpenClassicalComposerByName(composer);
                return;
            }
            if (tile.Tracks.Count > 0)
            {
                NavigateToPrimary("collection", "tracks");
                FilteredTracks.ReplaceAll(tile.Tracks);
                CurrentViewHeader = $"{tile.Title} ({tile.Tracks.Count} 首)";
                InspectTrack(tile.Tracks[0]);
                return;
            }
        }

        if (kind is "album" or "genre" or "folder" or "entity")
        {
            string targetSubTab = kind switch
            {
                "genre" => "genres",
                "folder" => "folders",
                "entity" => "artists",
                _ => "albums",
            };
            NavigateToPrimary("collection", targetSubTab);
            string strippedKey = tile.TargetKey.Contains("::", StringComparison.Ordinal)
                ? tile.TargetKey[(tile.TargetKey.IndexOf("::", StringComparison.Ordinal) + 2)..]
                : tile.TargetKey;
            var match = CurrentEntityGroups.FirstOrDefault(g =>
                    string.Equals(g.Key, strippedKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(g.Title, tile.Title, StringComparison.OrdinalIgnoreCase))
                ?? CurrentEntityGroups.FirstOrDefault(g =>
                    g.Title.Contains(tile.Title, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectEntityGroup(match);
                return;
            }
        }

        NavigateToPrimary("collection", "tracks");
        if (tile.Tracks.Count > 0)
        {
            InspectTrack(tile.Tracks[0]);
            if (!string.IsNullOrWhiteSpace(tile.Title))
            {
                ApplySearchSuggestionOrQuery(tile.Title);
            }
        }
    }

    private string? _lastRerolledOpenerUid;

    [RelayCommand]
    public void RerollAutoDjOpener()
    {
        var playable = _allTracks.Where(t => !string.IsNullOrWhiteSpace(t.FullPath)).ToList();
        if (playable.Count == 0)
        {
            AutoDjPreviewOpenerText = "请先加载本地音乐目录";
            AutoDjOpenerTitle = "尚未加载本地曲库";
            AutoDjOpenerSubtitle = "打开音乐目录后自动生成 50 首时段编排";
            AutoDjOpenerCoverPath = "";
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
                return (matchesHour ? 2 : 0) + (t.Rating >= 4 ? 1 : 0) + (!string.IsNullOrWhiteSpace(t.CoverArtPath) ? 1 : 0);
            })
            .Take(Math.Min(40, playable.Count))
            .ToList();

        if (candidates.Count == 0) candidates = playable;
        var picked = candidates[Random.Shared.Next(candidates.Count)];
        _lastRerolledOpenerUid = picked.TrackUid;
        string bpm = picked.TempoBpm is > 0 ? $" · {picked.TempoBpm:0} BPM" : "";
        string artistOrComposer = picked.IsClassical && !string.IsNullOrWhiteSpace(picked.ComposersDisplay)
            ? $"{picked.ComposersDisplay} · {(string.IsNullOrWhiteSpace(picked.ConductorsDisplay) ? picked.ArtistsDisplay : picked.ConductorsDisplay)}"
            : picked.ArtistsDisplay;
        AutoDjOpenerTitle = picked.IsClassical && !string.IsNullOrWhiteSpace(picked.WorkName)
            ? $"{picked.WorkName} — {picked.Title}"
            : picked.Title;
        AutoDjOpenerSubtitle = string.IsNullOrWhiteSpace(artistOrComposer)
            ? $"{picked.Album}{bpm}"
            : $"{artistOrComposer}{bpm}";
        AutoDjOpenerCoverPath = picked.CoverArtPath ?? "";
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

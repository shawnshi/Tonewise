using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tonewise.Audio;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Services;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Export;
using Tonewise.SyncHost.Ledger;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public async Task RefreshEndpointsAsync(bool handleLostSelection = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var endpoints = await Task.Run(AudioDeviceRouter.EnumerateRenderEndpoints).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) != 0) return;

        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    ApplyEndpointsOnUiThread(endpoints, handleLostSelection);
                }
            }, null);
        }
        else
        {
            ApplyEndpointsOnUiThread(endpoints, handleLostSelection);
        }
    }

    public void RefreshEndpoints(bool handleLostSelection = false)
    {
        var endpoints = AudioDeviceRouter.EnumerateRenderEndpoints();
        ApplyEndpointsOnUiThread(endpoints, handleLostSelection);
    }

    private void ApplyEndpointsOnUiThread(IReadOnlyList<AudioOutputEndpoint> endpoints, bool handleLostSelection)
    {
        string? previousId = !string.IsNullOrWhiteSpace(SelectedEndpoint?.Id)
            ? SelectedEndpoint.Id
            : _pendingSavedEndpointId;
        EndpointReconcileResult reconciled;
        bool prevSup = _suppressDspSync;
        bool prevSaveSup = _suppressSettingsSave;
        _suppressDspSync = true;
        _suppressSettingsSave = true;
        try
        {
            reconciled = AudioEndpointReconciler.ReconcileInPlace(OutputEndpoints, endpoints, previousId);
            if (!string.Equals(SelectedEndpoint?.Id, reconciled.TargetSelection?.Id, StringComparison.Ordinal))
            {
                SelectedEndpoint = reconciled.TargetSelection;
            }
            if (!string.IsNullOrWhiteSpace(_pendingSavedEndpointId) && SelectedEndpoint is not null)
            {
                _pendingSavedEndpointId = null;
                LoadOutputSettingsForCurrentEndpoint();
                LoadDspConfigForCurrentEndpoint(_store.MusicRoot);
                _appliedEngineEndpointId = SelectedEndpoint.Id;
                RefreshBitPerfectVolumeLockState();
                IsHardwareVolumeSupported = TonewiseAudioEngine.ProbeHardwareVolumeSupport(SelectedEndpoint.Id);
                PushEnginePreferences();
                PushAcousticPipeline();
            }
        }
        finally
        {
            _suppressDspSync = prevSup;
            _suppressSettingsSave = prevSaveSup;
        }
        RefreshSettingsRackAndStorageTelemetry();

        if (handleLostSelection && reconciled.LostPreviousSelection && SelectedEndpoint is not null)
        {
            LoadOutputSettingsForCurrentEndpoint();
            LoadDspConfigForCurrentEndpoint(_store.MusicRoot);
            PushEnginePreferences();
            PushAcousticPipeline();
            if (_engine.CurrentFilePath is not null)
            {
                ReopenCurrentOutputAtCurrentPosition();
            }
            else if (_pendingEndpointReturnInterruption is not null
                && DateTime.UtcNow <= _pendingEndpointReturnDeadlineUtc
                && !_isAutoRecoveringPlayback)
            {
                TryResumeAfterEndpointReturn();
            }
        }
        else if (handleLostSelection
            && _pendingEndpointReturnInterruption is not null
            && DateTime.UtcNow <= _pendingEndpointReturnDeadlineUtc
            && OutputEndpoints.Count > 0
            && !_isAutoRecoveringPlayback)
        {
            TryResumeAfterEndpointReturn();
        }
    }

    private static EqualizerApoProfile ParseApoWithRustParity(string text)
    {
        var fallback = EqualizerApoProfile.Parse(text);
        try
        {
            var rustDto = TonewiseCoreClient.ParseEqualizerApo(text);
            var specs = rustDto.Filters.Select(MapDtoToBiquadSpec).ToList();
            return fallback with
            {
                PreampDb = Math.Clamp(rustDto.PreampDb, -48.0, 24.0),
                Filters = specs,
            };
        }
        catch
        {
            return fallback;
        }
    }

    public void LoadEqualizerApoFile(string filePath)
    {
        string text = File.ReadAllText(filePath);
        _eqProfile = ParseApoWithRustParity(text);
        _activeEqFilePath = filePath;
        _usingExternalEqFile = true;
        if (_eqProfile.EnableIso226) IsIso226Enabled = true;
        if (!string.IsNullOrWhiteSpace(_eqProfile.FirImpulsePath))
        {
            string resolved = Path.IsPathRooted(_eqProfile.FirImpulsePath)
                ? _eqProfile.FirImpulsePath
                : Path.Combine(Path.GetDirectoryName(filePath) ?? "", _eqProfile.FirImpulsePath);
            if (File.Exists(resolved))
            {
                LoadFirImpulseFile(resolved);
            }
        }

        ActiveEqSummary =
            $"EQ: {Path.GetFileName(filePath)} ({_eqProfile.Filters.Count} L/R bands, Preamp {_eqProfile.PreampDb:+0.0;-0.0;0.0} dB)";
        if (!_suppressSettingsSave && !_suppressDspSync)
        {
            PersistCurrentEndpointOutputSettings();
        }
        PushEnginePreferences();
        SaveUserSettings();
    }

    [RelayCommand]
    public void ClearFirImpulse()
    {
        _engine.SetFirImpulseFile(null);
        _firImpulseFilePath = null;
        FirImpulseFileName = "FIR: 未加载";
        OnPropertyChanged(nameof(HasFirImpulse));
        if (!_suppressSettingsSave && !_suppressDspSync)
        {
            PersistCurrentEndpointOutputSettings();
        }
        RefreshSignalPathGraph();
        DspCurveChanged?.Invoke();
        SaveUserSettings();
    }

    public void LoadFirImpulseFile(string wavPath)
    {
        _engine.SetFirImpulseFile(wavPath, FirDryWetMix);
        _firImpulseFilePath = wavPath;
        FirImpulseFileName = $"FIR: {Path.GetFileName(wavPath)}";
        OnPropertyChanged(nameof(HasFirImpulse));
        if (!_suppressSettingsSave && !_suppressDspSync)
        {
            PersistCurrentEndpointOutputSettings();
        }
        RefreshSignalPathGraph();
        DspCurveChanged?.Invoke();
        SaveUserSettings();
    }

    public bool HasCustomBuiltInEqDraft =>
        !_usingExternalEqFile
        && IsDspEnabled
        && string.Equals(DspPresetId, "Custom", StringComparison.OrdinalIgnoreCase);

    public event Action? DspCurveChanged;

    [ObservableProperty] private double _replayGainTargetLufs = -18.0;

    partial void OnReplayGainTargetLufsChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, -23.0, -10.0) : -18.0;
        if (Math.Abs(clamped - value) > 1e-4)
        {
            ReplayGainTargetLufs = clamped;
            return;
        }
        // Resolve TargetLufs inside ReplayGainResolver so "off" mode stays strictly 0.0 dB Bit-Perfect
        // and peak clipping guards apply after target LUFS shift; keep engine Lufs offset neutral (-18.0).
        _engine.ReplayGainTargetLufs = -18.0;
        if (!_suppressSettingsSave && !_suppressDspSync)
        {
            PushEnginePreferences();
            PreloadNextGaplessTrack();
            SaveUserSettings();
        }
    }

    [RelayCommand]
    private void SetReplayGainTargetPreset(string? presetLufs)
    {
        if (double.TryParse(presetLufs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double target))
        {
            ReplayGainTargetLufs = target;
        }
    }

    [RelayCommand]
    private void ResetDspParameter(string? parameterKey)
    {
        switch (parameterKey)
        {
            case "Preamp": DspPreampDb = 0.0; break;
            case "Balance": DspBalanceDb = 0.0; break;
            case "Volume":
                if (IsSoftwareVolumeControlEnabled) VolumeAttenuationDb = 0.0;
                break;
            case "RgWithTag": ReplayGainPreAmpWithTagDb = 0.0; break;
            case "RgWithoutTag": ReplayGainPreAmpWithoutTagDb = 0.0; break;
            case "Band0": EqBand0Db = 0.0; break;
            case "Band1": EqBand1Db = 0.0; break;
            case "Band2": EqBand2Db = 0.0; break;
            case "Band3": EqBand3Db = 0.0; break;
            case "Band4": EqBand4Db = 0.0; break;
            case "Band5": EqBand5Db = 0.0; break;
            case "Band6": EqBand6Db = 0.0; break;
            case "Band7": EqBand7Db = 0.0; break;
            case "Band8": EqBand8Db = 0.0; break;
            case "Band9": EqBand9Db = 0.0; break;
        }
    }

    public (double[] FreqsHz, double[] LayerADb, double[] CombinedDb) GetDspFrequencyResponseCurve(int bins = 96)
    {
        double[] freqs = new double[bins];
        double[] layerADb = new double[bins];
        double[] combinedDb = new double[bins];
        double fMin = 20.0;
        double fMax = 20000.0;
        for (int i = 0; i < bins; i++)
        {
            double frac = bins > 1 ? (double)i / (bins - 1) : 0.0;
            freqs[i] = fMin * Math.Pow(fMax / fMin, frac);
        }

        var extDsp = BuildCurrentExtendedDspConfig();
        var layerA = _usingExternalEqFile
            ? _eqProfile
            : (extDsp.Enabled ? extDsp.ToEqualizerApoProfile() : null);
        var (composed, _) = ComposeActiveDspProfile(extDsp, layerA, _activeAutoEqResolution);

        EvaluateProfileCurve(layerA, freqs, layerADb);
        EvaluateProfileCurve(composed, freqs, combinedDb);
        return (freqs, layerADb, combinedDb);
    }

    private static void EvaluateProfileCurve(EqualizerApoProfile? profile, double[] freqs, double[] outDb)
    {
        if (profile is null)
        {
            Array.Clear(outDb);
            return;
        }

        const double fs = 48000.0;
        var coeffs = new (double b0, double b1, double b2, double a1, double a2)[profile.Filters.Count];
        for (int idx = 0; idx < profile.Filters.Count; idx++)
        {
            var spec = profile.Filters[idx];
            double fc = Math.Clamp(spec.FrequencyHz, 10.0, fs * 0.49);
            double w0 = 2.0 * Math.PI * fc / fs;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double q = Math.Max(spec.Q, 0.05);
            double alpha = sinW0 / (2.0 * q);
            double a = Math.Pow(10.0, spec.GainDb / 40.0);

            double b0, b1, b2, a0, a1, a2;
            switch (spec.Kind)
            {
                case BiquadKind.Peaking:
                    b0 = 1.0 + alpha * a; b1 = -2.0 * cosW0; b2 = 1.0 - alpha * a;
                    a0 = 1.0 + alpha / a; a1 = -2.0 * cosW0; a2 = 1.0 - alpha / a;
                    break;
                case BiquadKind.LowShelf:
                {
                    double t = 2.0 * Math.Sqrt(a) * alpha;
                    b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + t);
                    b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
                    b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - t);
                    a0 = (a + 1.0) + (a - 1.0) * cosW0 + t;
                    a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
                    a2 = (a + 1.0) + (a - 1.0) * cosW0 - t;
                    break;
                }
                case BiquadKind.HighShelf:
                {
                    double t = 2.0 * Math.Sqrt(a) * alpha;
                    b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + t);
                    b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
                    b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - t);
                    a0 = (a + 1.0) - (a - 1.0) * cosW0 + t;
                    a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
                    a2 = (a + 1.0) - (a - 1.0) * cosW0 - t;
                    break;
                }
                case BiquadKind.LowPass:
                    b0 = (1.0 - cosW0) / 2.0; b1 = 1.0 - cosW0; b2 = b0;
                    a0 = 1.0 + alpha; a1 = -2.0 * cosW0; a2 = 1.0 - alpha;
                    break;
                case BiquadKind.HighPass:
                    b0 = (1.0 + cosW0) / 2.0; b1 = -(1.0 + cosW0); b2 = b0;
                    a0 = 1.0 + alpha; a1 = -2.0 * cosW0; a2 = 1.0 - alpha;
                    break;
                case BiquadKind.Notch:
                    b0 = 1.0; b1 = -2.0 * cosW0; b2 = 1.0;
                    a0 = 1.0 + alpha; a1 = -2.0 * cosW0; a2 = 1.0 - alpha;
                    break;
                default:
                    b0 = 1.0; b1 = 0.0; b2 = 0.0; a0 = 1.0; a1 = 0.0; a2 = 0.0;
                    break;
            }
            coeffs[idx] = (b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
        }

        for (int i = 0; i < freqs.Length; i++)
        {
            double w = 2.0 * Math.PI * freqs[i] / fs;
            double cosW = Math.Cos(w);
            double sinW = Math.Sin(w);
            double cos2W = Math.Cos(2.0 * w);
            double sin2W = Math.Sin(2.0 * w);
            double totalDb = profile.PreampDb;
            foreach (var (b0, b1, b2, a1, a2) in coeffs)
            {
                double numRe = b0 + b1 * cosW + b2 * cos2W;
                double numIm = -(b1 * sinW + b2 * sin2W);
                double denRe = 1.0 + a1 * cosW + a2 * cos2W;
                double denIm = -(a1 * sinW + a2 * sin2W);
                double magSq = (numRe * numRe + numIm * numIm) / Math.Max(1e-18, denRe * denRe + denIm * denIm);
                totalDb += 10.0 * Math.Log10(Math.Max(1e-9, magSq));
            }
            outDb[i] = Math.Clamp(totalDb, -24.0, 24.0);
        }
    }

    private string GetCurrentDspProfileKey()
    {
        string raw = SelectedEndpoint?.FriendlyName ?? SelectedEndpoint?.Id ?? "Default";
        return raw.Trim();
    }

    private void OnBuiltInDspChanged(bool markCustomEq, bool autoEnableExtended = false)
    {
        if (_suppressDspSync) return;
        _suppressDspSync = true;
        try
        {
            if (markCustomEq)
            {
                _usingExternalEqFile = false;
                _activeEqFilePath = null;
                DspPresetId = "Custom";
                if (!IsDspEnabled) IsDspEnabled = true;
                PersistCurrentEndpointOutputSettings();
            }
            else if (autoEnableExtended && !IsDspEnabled)
            {
                IsDspEnabled = true;
            }
            var cfg = BuildCurrentExtendedDspConfig();
            if (!_usingExternalEqFile)
            {
                _eqProfile = IsDspEnabled ? cfg.ToEqualizerApoProfile() : null;
                ActiveEqSummary = IsDspEnabled
                    ? $"内置 DSP ({DspPresetId}, {_eqProfile?.Filters.Count ?? 0} 段, Preamp {DspPreampDb:+0.0;-0.0;0.0} dB)"
                    : "EQ: Flat (已旁路)";
            }
            _deviceDspProfiles[GetCurrentDspProfileKey()] = cfg;
        }
        finally
        {
            _suppressDspSync = false;
        }
        ScheduleThrottledDspPush();
        SaveUserSettings();
    }

    private readonly object _dspPushLock = new();
    private System.Threading.Timer? _dspPushDebounceTimer;

    private void ScheduleThrottledDspPush()
    {
        if (_uiContext is null)
        {
            PushEnginePreferences();
            return;
        }
        DspCurveChanged?.Invoke();
        lock (_dspPushLock)
        {
            _dspPushDebounceTimer ??= new System.Threading.Timer(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _uiContext.Post(__ =>
                {
                    if (Volatile.Read(ref _disposed) == 0) PushEnginePreferences();
                }, null);
            }, null, Timeout.Infinite, Timeout.Infinite);
            _dspPushDebounceTimer.Change(45, Timeout.Infinite);
        }
    }

    [RelayCommand]
    public void SelectDspPreset(string presetName)
    {
        if (!Enum.TryParse<DesktopDspPresetId>(presetName, ignoreCase: true, out var preset))
        {
            preset = DesktopDspPresetId.Flat;
        }

        var cfg = DesktopDspChainConfig.CreatePreset(preset);
        _suppressDspSync = true;
        try
        {
            _usingExternalEqFile = false;
            _activeEqFilePath = null;
            PersistCurrentEndpointOutputSettings();
            ApplyDspChainConfigToViewModel(cfg);
            _eqProfile = cfg.Enabled ? cfg.ToEqualizerApoProfile() : null;
            ActiveEqSummary = cfg.Enabled
                ? $"内置 DSP ({cfg.PresetId}, {_eqProfile?.Filters.Count ?? 0} 段, Preamp {cfg.PreampDb:+0.0;-0.0;0.0} dB)"
                : "EQ: Flat (已旁路)";
            _deviceDspProfiles[GetCurrentDspProfileKey()] = cfg;
        }
        finally
        {
            _suppressDspSync = false;
        }
        PushEnginePreferences();
        SaveUserSettings();
        Notify($"已切换 DSP 预设：{cfg.PresetId}", "info");
    }

    [RelayCommand]
    private void ResetTenBandEq()
    {
        _suppressDspSync = true;
        try
        {
            _usingExternalEqFile = false;
            _activeEqFilePath = null;
            PersistCurrentEndpointOutputSettings();
            _activeBandTemplates = null;
            EqBand0Db = 0; EqBand1Db = 0; EqBand2Db = 0; EqBand3Db = 0; EqBand4Db = 0;
            EqBand5Db = 0; EqBand6Db = 0; EqBand7Db = 0; EqBand8Db = 0; EqBand9Db = 0;
            DspPreampDb = 0.0;
            DspPresetId = "Flat";
            var cfg = BuildCurrentExtendedDspConfig();
            _eqProfile = IsDspEnabled ? cfg.ToEqualizerApoProfile() : null;
            ActiveEqSummary = "EQ: Flat (已归零)";
            _deviceDspProfiles[GetCurrentDspProfileKey()] = cfg;
        }
        finally
        {
            _suppressDspSync = false;
        }
        ScheduleThrottledDspPush();
        SaveUserSettings();
    }

    private void ApplyDspChainConfigToViewModel(DesktopDspChainConfig cfg)
    {
        DspPresetId = cfg.PresetId.ToString();
        IsDspEnabled = cfg.Enabled;
        IsGainMatchedBypass = cfg.GainMatchedBypass;
        DspPreampDb = cfg.PreampDb;
        IsCrossfeedEnabled = cfg.CrossfeedEnabled;
        CrossfeedCutoffHz = cfg.CrossfeedCutoffHz;
        CrossfeedFeedDb = cfg.CrossfeedFeedDb;
        DspBalanceDb = cfg.BalanceDb;
        IsMonoFoldEnabled = cfg.MonoFold;
        IsLimiterEnabled = cfg.LimiterEnabled;
        HeadroomDb = Math.Clamp(cfg.HeadroomDb, -6.0, 0.0);
        LeftDelayUs = Math.Clamp(cfg.LeftDelayUs, 0.0, 2000.0);
        RightDelayUs = Math.Clamp(cfg.RightDelayUs, 0.0, 2000.0);
        CrossfeedModel = cfg.CrossfeedModel.ToString();
        NightDrcStrength = Math.Clamp(cfg.NightDrcStrength, 0, 3);

        var bands = cfg.EffectiveBands;
        _activeBandTemplates = [.. bands];
        double BandGain(int idx) => idx < bands.Count ? bands[idx].GainDb : 0.0;
        EqBand0Db = BandGain(0);
        EqBand1Db = BandGain(1);
        EqBand2Db = BandGain(2);
        EqBand3Db = BandGain(3);
        EqBand4Db = BandGain(4);
        EqBand5Db = BandGain(5);
        EqBand6Db = BandGain(6);
        EqBand7Db = BandGain(7);
        EqBand8Db = BandGain(8);
        EqBand9Db = BandGain(9);
    }

    private DesktopDspChainConfig BuildCurrentExtendedDspConfig()
    {
        Enum.TryParse<DesktopDspPresetId>(DspPresetId, ignoreCase: true, out var preset);
        var template = _activeBandTemplates is { Count: > 0 }
            ? _activeBandTemplates
            : DesktopDspChainConfig.CreatePreset(preset).EffectiveBands;
        double[] gains = [EqBand0Db, EqBand1Db, EqBand2Db, EqBand3Db, EqBand4Db, EqBand5Db, EqBand6Db, EqBand7Db, EqBand8Db, EqBand9Db];
        var bands = new List<DesktopPeqBand>(10);
        for (int i = 0; i < 10; i++)
        {
            var t = i < template.Count
                ? template[i]
                : new DesktopPeqBand(BiquadKind.Peaking, DesktopDspChainConfig.StandardTenBandFrequencies[i], 0.0);
            bands.Add(t with { GainDb = Math.Clamp(gains[i], -12.0, 12.0) });
        }
        return new DesktopDspChainConfig(
            PresetId: preset,
            Enabled: IsDspEnabled,
            GainMatchedBypass: IsGainMatchedBypass,
            PreampDb: Math.Clamp(DspPreampDb, -15.0, 6.0),
            Bands: bands,
            CrossfeedEnabled: IsCrossfeedEnabled,
            CrossfeedCutoffHz: Math.Clamp(CrossfeedCutoffHz, 450.0, 950.0),
            CrossfeedFeedDb: Math.Clamp(CrossfeedFeedDb, 1.5, 9.5),
            CrossfeedDelayMs: 0.28,
            BalanceDb: Math.Clamp(DspBalanceDb, -6.0, 6.0),
            MonoFold: IsMonoFoldEnabled,
            LimiterEnabled: IsLimiterEnabled,
            LimiterCeilingDb: -0.2,
            HeadroomDb: Math.Clamp(HeadroomDb, -6.0, 0.0),
            LeftDelayUs: Math.Clamp(LeftDelayUs, 0.0, 2000.0),
            RightDelayUs: Math.Clamp(RightDelayUs, 0.0, 2000.0),
            CrossfeedModel: Enum.TryParse<Tonewise.Audio.CrossfeedModel>(CrossfeedModel, true, out var cfModel) ? cfModel : Tonewise.Audio.CrossfeedModel.Bauer,
            NightDrcStrength: Math.Clamp(NightDrcStrength, 0, 3));
    }

    private string GetCurrentOutputSettingsKey()
    {
        string raw = SelectedEndpoint?.Id ?? "__default__";
        return string.IsNullOrWhiteSpace(raw) ? "__default__" : raw.Trim();
    }

    private EndpointAudioSettings BuildCurrentEndpointOutputSettings(string? friendlyName = null) =>
        new(
            FriendlyName: string.IsNullOrWhiteSpace(friendlyName) ? SelectedEndpoint?.FriendlyName : friendlyName,
            PreferWasapiExclusive: PreferWasapiExclusive,
            LockVolumeOnBitPerfect: LockVolumeOnBitPerfect,
            UseHardwareEndpointVolume: UseHardwareEndpointVolume,
            IsIso226Enabled: IsIso226Enabled,
            IsTpdfDitherEnabled: IsTpdfDitherEnabled,
            NoiseShapingMode: NoiseShapingMode,
            UpsamplingMode: UpsamplingMode,
            ResamplerPhaseMode: ResamplerPhaseMode,
            DsdPlaybackMode: DsdPlaybackMode,
            DsdLowPassCutoffKhz: DsdLowPassCutoffKhz,
            SampleRateResyncDelayMs: SampleRateResyncDelayMs,
            IncludeLfeInDownmix: IncludeLfeInDownmix,
            ActiveEqFilePath: _usingExternalEqFile ? _activeEqFilePath : null,
            FirImpulseFilePath: _firImpulseFilePath,
            FirDryWetMix: FirDryWetMix);

    private void PersistCurrentEndpointOutputSettings(string? overrideKey = null, string? overrideFriendlyName = null)
    {
        string key = string.IsNullOrWhiteSpace(overrideKey) ? GetCurrentOutputSettingsKey() : overrideKey.Trim();
        _deviceOutputSettings[key] = BuildCurrentEndpointOutputSettings(overrideFriendlyName);
        _cachedDeviceOutputSettingsJson = null;
    }

    private void LoadOutputSettingsForCurrentEndpoint()
    {
        bool prevSaveSup = _suppressSettingsSave;
        bool prevDspSup = _suppressDspSync;
        _suppressSettingsSave = true;
        _suppressDspSync = true;
        try
        {
            if (DesktopSettingsStore.TryResolveDeviceOutputSettings(
                _deviceOutputSettings,
                SelectedEndpoint?.Id,
                SelectedEndpoint?.FriendlyName,
                out var saved) && saved is not null)
            {
                PreferWasapiExclusive = saved.PreferWasapiExclusive;
                LockVolumeOnBitPerfect = saved.LockVolumeOnBitPerfect;
                UseHardwareEndpointVolume = saved.UseHardwareEndpointVolume;
                IsIso226Enabled = saved.IsIso226Enabled;
                IsTpdfDitherEnabled = saved.IsTpdfDitherEnabled;
                NoiseShapingMode = Enum.TryParse<Tonewise.Audio.NoiseShapingMode>(saved.NoiseShapingMode, true, out var nsm) ? nsm.ToString() : "Ath5th";
                UpsamplingMode = Enum.TryParse<Tonewise.Audio.UpsamplingMode>(saved.UpsamplingMode, true, out var um) ? um.ToString() : "Off";
                ResamplerPhaseMode = Enum.TryParse<Tonewise.Audio.ResamplerPhaseMode>(saved.ResamplerPhaseMode, true, out var rpm) ? rpm.ToString() : "LinearPhase";
                DsdPlaybackMode = Enum.TryParse<Tonewise.Audio.DsdPlaybackMode>(saved.DsdPlaybackMode, true, out var dpm) ? dpm.ToString() : "PcmDxd";
                DsdLowPassCutoffKhz = saved.DsdLowPassCutoffKhz >= 45 ? 50 : 30;
                SampleRateResyncDelayMs = Math.Clamp(saved.SampleRateResyncDelayMs, 0, 500);
                IncludeLfeInDownmix = saved.IncludeLfeInDownmix;
                FirDryWetMix = double.IsFinite(saved.FirDryWetMix) ? Math.Clamp(saved.FirDryWetMix, 0.0, 1.0) : 1.0;

                if (!string.IsNullOrWhiteSpace(saved.ActiveEqFilePath) && File.Exists(saved.ActiveEqFilePath))
                {
                    try
                    {
                        string text = File.ReadAllText(saved.ActiveEqFilePath);
                        _eqProfile = ParseApoWithRustParity(text);
                        _activeEqFilePath = saved.ActiveEqFilePath;
                        _usingExternalEqFile = true;
                        ActiveEqSummary =
                            $"EQ: {Path.GetFileName(saved.ActiveEqFilePath)} ({_eqProfile.Filters.Count} L/R bands, Preamp {_eqProfile.PreampDb:+0.0;-0.0;0.0} dB)";
                    }
                    catch
                    {
                        _usingExternalEqFile = false;
                        _activeEqFilePath = null;
                    }
                }
                else
                {
                    _usingExternalEqFile = false;
                    _activeEqFilePath = null;
                }

                if (!string.IsNullOrWhiteSpace(saved.FirImpulseFilePath) && File.Exists(saved.FirImpulseFilePath))
                {
                    try
                    {
                        _engine.SetFirImpulseFile(saved.FirImpulseFilePath, FirDryWetMix);
                        _firImpulseFilePath = saved.FirImpulseFilePath;
                        FirImpulseFileName = $"FIR: {Path.GetFileName(saved.FirImpulseFilePath)}";
                    }
                    catch
                    {
                        _engine.SetFirImpulseFile(null);
                        _firImpulseFilePath = null;
                        FirImpulseFileName = "FIR: 未加载";
                    }
                }
                else
                {
                    _engine.SetFirImpulseFile(null);
                    _firImpulseFilePath = null;
                    FirImpulseFileName = "FIR: 未加载";
                }
                OnPropertyChanged(nameof(HasFirImpulse));
                return;
            }

            // First time seeing this endpoint: clear external EQ/FIR so prior device curves never bleed over.
            _usingExternalEqFile = false;
            _activeEqFilePath = null;
            _engine.SetFirImpulseFile(null);
            _firImpulseFilePath = null;
            FirImpulseFileName = "FIR: 未加载";
            OnPropertyChanged(nameof(HasFirImpulse));

            if (SelectedEndpoint?.IsAirPlay == true)
            {
                UpsamplingMode = "Off";
                IsIso226Enabled = false;
                UseHardwareEndpointVolume = true;
            }
        }
        finally
        {
            _suppressDspSync = prevDspSup;
            _suppressSettingsSave = prevSaveSup;
        }
    }

    private void LoadDspConfigForCurrentEndpoint(string? fallbackAutoFileRoot)
    {
        string key = GetCurrentDspProfileKey();
        if (_deviceDspProfiles.TryGetValue(key, out var cfg))
        {
            bool prevSup = _suppressDspSync;
            _suppressDspSync = true;
            try
            {
                ApplyDspChainConfigToViewModel(cfg);
                if (!_usingExternalEqFile)
                {
                    _eqProfile = cfg.Enabled ? cfg.ToEqualizerApoProfile() : null;
                    ActiveEqSummary = cfg.Enabled
                        ? $"内置 DSP ({cfg.PresetId}, {_eqProfile?.Filters.Count ?? 0} 段, {key})"
                        : $"EQ: Flat ({key})";
                }
            }
            finally
            {
                _suppressDspSync = prevSup;
            }
            return;
        }

        // Unconfigured endpoint: start from a clean Flat profile instead of inheriting the previous device's EQ.
        var flat = DesktopDspChainConfig.CreatePreset(DesktopDspPresetId.Flat) with
        {
            CrossfeedEnabled = SelectedEndpoint?.IsAirPlay != true,
        };
        bool prevSupNew = _suppressDspSync;
        _suppressDspSync = true;
        try
        {
            ApplyDspChainConfigToViewModel(flat);
            if (!_usingExternalEqFile)
            {
                _eqProfile = null;
                ActiveEqSummary = $"EQ: Flat ({key})";
            }
        }
        finally
        {
            _suppressDspSync = prevSupNew;
        }

        if (!_usingExternalEqFile
            && !string.IsNullOrWhiteSpace(fallbackAutoFileRoot)
            && !string.IsNullOrWhiteSpace(SelectedEndpoint?.FriendlyName))
        {
            string? autoEq = _engine.TryAutoLoadDeviceDspProfile(fallbackAutoFileRoot, SelectedEndpoint.FriendlyName);
            if (autoEq is not null)
            {
                _eqProfile = _engine.ActiveProfile;
                _usingExternalEqFile = true;
                _activeEqFilePath = autoEq;
                ActiveEqSummary = $"Auto EQ: {Path.GetFileName(autoEq)}";
            }
        }
    }
    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    private void SyncVolumePercentFromDb(double db)
    {
        if (!_syncingVolume)
        {
            _syncingVolume = true;
            try
            {
                VolumePercent = db <= -79.5
                    ? 0.0
                    : Math.Round(Math.Clamp(100.0 * Math.Pow(10.0, db / 40.0), 0.0, 100.0), 0);
            }
            finally
            {
                _syncingVolume = false;
            }
        }
        UpdateVolumeToolTip();
    }

    private void UpdateVolumeToolTip()
    {
        if (IsVolumeLockedByBitPerfect)
        {
            VolumeToolTip = "Bit-Perfect 0.0 dB 硬件直通锁已启用（点击锁标可解锁软件音量）";
            return;
        }
        VolumeToolTip = IsMuted
            ? "已静音 (点击取消静音)"
            : $"音量 {VolumePercent:0}% ({VolumeAttenuationDb:0.0} dB 数字衰减)";
    }

    private bool ShouldUseAlbumGainForTrack(TrackItem track)
    {
        if (string.IsNullOrWhiteSpace(track.Album)) return false;
        IList<TrackItem> q = PlaybackQueue.Count > 0 ? PlaybackQueue : FilteredTracks;
        int idx = -1;
        for (int i = 0; i < q.Count; i++)
        {
            if (string.Equals(q[i].TrackUid, track.TrackUid, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }
        string? currentWorkKey = BuildTrackWorkKey(track);
        return ReplayGainResolver.ShouldUseAlbumReplayGain(
            IsShuffleEnabled,
            q.Count,
            idx,
            i => q[i].Album,
            i => BuildTrackWorkKey(q[i]),
            track.Album,
            currentWorkKey);
    }

    private double ResolveReplayGainForTrack(TrackItem? track)
    {
        if (track is null) return 0.0;
        return ReplayGainResolver.ResolveGainDb(
            ReplayGainMode,
            track.ReplayGainTrackDb,
            track.ReplayGainAlbumDb,
            ShouldUseAlbumGainForTrack(track),
            ReplayGainPreAmpWithTagDb,
            ReplayGainPreAmpWithoutTagDb,
            track.ReplayGainPeak,
            ReplayGainPreventClipping,
            ReplayGainTargetLufs);
    }

    private void PushEnginePreferences(bool applyToActiveStream = true)
    {
        var extDsp = BuildCurrentExtendedDspConfig();
        var layerAProfile = _usingExternalEqFile
            ? _eqProfile
            : (extDsp.Enabled ? extDsp.ToEqualizerApoProfile() : null);

        var (composedProfile, effectiveCrossfeed) = ComposeActiveDspProfile(
            extDsp,
            layerAProfile,
            _activeAutoEqResolution,
            _engine.CurrentSignalPath.SampleRateHz > 0 ? _engine.CurrentSignalPath.SampleRateHz : 48000);

        _appliedEngineEndpointId = SelectedEndpoint?.Id;
        var resamplerPhase = Enum.TryParse<Tonewise.Audio.ResamplerPhaseMode>(ResamplerPhaseMode, true, out var rpm) ? rpm : Tonewise.Audio.ResamplerPhaseMode.LinearPhase;
        var upsampling = Enum.TryParse<Tonewise.Audio.UpsamplingMode>(UpsamplingMode, true, out var um) ? um : Tonewise.Audio.UpsamplingMode.Off;
        var dsdMode = Enum.TryParse<Tonewise.Audio.DsdPlaybackMode>(DsdPlaybackMode, true, out var dpm) ? dpm : Tonewise.Audio.DsdPlaybackMode.PcmDxd;
        var noiseShaping = Enum.TryParse<Tonewise.Audio.NoiseShapingMode>(NoiseShapingMode, true, out var nsm) ? nsm : Tonewise.Audio.NoiseShapingMode.Ath5th;
        _engine.SetPreferencesBatch(
            preferExclusive: PreferWasapiExclusive,
            deviceId: SelectedEndpoint?.Id,
            profile: composedProfile,
            replayGainDb: ResolveReplayGainForTrack(CurrentTrack),
            extendedDsp: extDsp with
            {
                Enabled = extDsp.Enabled || _usingExternalEqFile,
                CrossfeedEnabled = effectiveCrossfeed,
            },
            iso226Enabled: IsIso226Enabled,
            referenceSplDb: _eqProfile?.ReferenceSplDb ?? 80.0,
            volumeAttenuationDb: VolumeAttenuationDb,
            tpdfDitherEnabled: IsTpdfDitherEnabled,
            firDryWetMix: FirDryWetMix,
            applyToActiveStream: applyToActiveStream,
            resamplerPhaseMode: resamplerPhase,
            upsamplingMode: upsampling,
            dsdPlaybackMode: dsdMode,
            dsdLowPassCutoffKhz: DsdLowPassCutoffKhz,
            noiseShapingMode: noiseShaping,
            sampleRateResyncDelayMs: SampleRateResyncDelayMs,
            useHardwareEndpointVolume: UseHardwareEndpointVolume,
            includeLfeInDownmix: IncludeLfeInDownmix,
            isVolumeLockedAtUnity: IsVolumeLockedByBitPerfect
        );
        UpdateAutoEqBadge();
        RefreshSignalPathGraph();
        DspCurveChanged?.Invoke();
    }

    private void PushAcousticPipeline(bool writeHardwareVolume = true)
    {
        _engine.SetAcousticPipeline(
            iso226Enabled: IsIso226Enabled,
            referenceSplDb: _eqProfile?.ReferenceSplDb ?? 80.0,
            volumeAttenuationDb: VolumeAttenuationDb,
            tpdfDitherEnabled: IsTpdfDitherEnabled,
            firDryWetMix: FirDryWetMix,
            writeHardwareVolume: writeHardwareVolume && !IsVolumeLockedByBitPerfect
        );
        RefreshSignalPathGraph();
    }

    private static string BuildAutoEqMetaFingerprint(TrackItem track) =>
        $"{track.Genre}|{track.DjVocals}|{track.WorkName}|{track.Album}|{track.ConductorsDisplay}";

    private static TrackAutoEqInputDto BuildTrackAutoEqInput(TrackItem track)
    {
        var genres = string.IsNullOrWhiteSpace(track.Genre)
            ? []
            : track.Genre
                .Split([';', '/', ',', '、', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        return new TrackAutoEqInputDto(
            Genres: genres,
            DjVocals: track.DjVocals,
            WorkName: track.WorkName,
            WorkKey: BuildTrackWorkKey(track));
    }

    private void ResolveAndUpdateCurrentAutoEq(
        TrackItem? track,
        bool keepWorkLockFromPrevious,
        string? previousWorkKeyOverride = null)
    {
        if (track is null)
        {
            _activeAutoEqResolution = null;
            _lastAutoEqWorkKey = null;
            _activeAutoEqTrackUid = null;
            _activeAutoEqTrackMetaKey = null;
            UpdateAutoEqBadge();
            return;
        }

        if (!_autoEqPolicy.Enabled && _activeAutoEqResolution is null)
        {
            _lastAutoEqWorkKey = BuildTrackWorkKey(track);
            _activeAutoEqTrackUid = track.TrackUid;
            _activeAutoEqTrackMetaKey = BuildAutoEqMetaFingerprint(track);
            return;
        }

        string? prevWorkKey = keepWorkLockFromPrevious
            ? (previousWorkKeyOverride ?? _lastAutoEqWorkKey)
            : null;
        var prevRes = keepWorkLockFromPrevious ? _activeAutoEqResolution : null;

        _activeAutoEqResolution = TonewiseCoreClient.ResolveAutoEq(
            _autoEqPolicy,
            BuildTrackAutoEqInput(track),
            prevWorkKey,
            prevRes);
        _lastAutoEqWorkKey = BuildTrackWorkKey(track);
        _activeAutoEqTrackUid = track.TrackUid;
        _activeAutoEqTrackMetaKey = BuildAutoEqMetaFingerprint(track);
        UpdateAutoEqBadge();
    }

    private sealed record GaplessTransitionContext(
        DesktopDspChainConfig ExtDsp,
        EqualizerApoProfile? LayerAProfile,
        bool UsingExternalEq,
        AutoEqPolicyDto Policy,
        TrackAutoEqInputDto TrackInput,
        string? LastWorkKey,
        ResolvedAutoEqDto? PrevResolution,
        double NextReplayGainDb);

    private GaplessTransitionContext CaptureGaplessTransitionContext(TrackItem nextTrack, double nextReplayGainDb)
    {
        var extDsp = BuildCurrentExtendedDspConfig();
        var layerAProfile = _usingExternalEqFile
            ? _eqProfile
            : (extDsp.Enabled ? extDsp.ToEqualizerApoProfile() : null);
        return new GaplessTransitionContext(
            extDsp,
            layerAProfile,
            _usingExternalEqFile,
            _autoEqPolicy,
            BuildTrackAutoEqInput(nextTrack),
            _lastAutoEqWorkKey,
            _activeAutoEqResolution,
            nextReplayGainDb);
    }

    private GaplessDspTransition ComputeGaplessDspTransition(GaplessTransitionContext ctx)
    {
        ResolvedAutoEqDto? nextResolved = ctx.Policy.Enabled
            ? TonewiseCoreClient.ResolveAutoEq(ctx.Policy, ctx.TrackInput, ctx.LastWorkKey, ctx.PrevResolution)
            : null;
        var (composedProfile, effectiveCrossfeed) = ComposeActiveDspProfile(
            ctx.ExtDsp,
            ctx.LayerAProfile,
            nextResolved,
            ctx.UsingExternalEq,
            ctx.Policy,
            _engine.CurrentSignalPath.SampleRateHz > 0 ? _engine.CurrentSignalPath.SampleRateHz : 48000);

        return new GaplessDspTransition(
            ReplayGainDb: ctx.NextReplayGainDb,
            ComposedProfile: composedProfile,
            HasProfileOverride: true,
            CrossfeedEnabled: effectiveCrossfeed);
    }

    private GaplessDspTransition BuildGaplessDspTransition(TrackItem nextTrack, double nextReplayGainDb) =>
        ComputeGaplessDspTransition(CaptureGaplessTransitionContext(nextTrack, nextReplayGainDb));

    private (EqualizerApoProfile? Profile, bool EffectiveCrossfeed) ComposeActiveDspProfile(
        DesktopDspChainConfig layerAConfig,
        EqualizerApoProfile? externalLayerA,
        ResolvedAutoEqDto? layerB,
        int sampleRateHz = 48000) =>
        ComposeActiveDspProfile(layerAConfig, externalLayerA, layerB, _usingExternalEqFile, _autoEqPolicy, sampleRateHz);

    private static (EqualizerApoProfile? Profile, bool EffectiveCrossfeed) ComposeActiveDspProfile(
        DesktopDspChainConfig layerAConfig,
        EqualizerApoProfile? externalLayerA,
        ResolvedAutoEqDto? layerB,
        bool usingExternalEqFile,
        AutoEqPolicyDto autoEqPolicy,
        int sampleRateHz = 48000)
    {
        bool masterActive = layerAConfig.Enabled || usingExternalEqFile;
        if (!masterActive)
        {
            return (null, false);
        }

        bool layerBActive = autoEqPolicy.Enabled && layerB is { Applied: true };
        if (!layerBActive || layerB is null)
        {
            return (externalLayerA ?? layerAConfig.ToEqualizerApoProfile(), layerAConfig.CrossfeedEnabled);
        }

        var deviceFilters = usingExternalEqFile && externalLayerA is not null
            ? externalLayerA.Filters
                .Select(f => new AutoEqBiquadDto(f.Kind.ToString(), (float)f.FrequencyHz, (float)f.GainDb, (float)f.Q, f.Channel.ToString()))
                .ToList()
            : layerAConfig.EffectiveBands
                .Where(b => b.Enabled)
                .Select(b => new AutoEqBiquadDto(b.Kind.ToString(), (float)b.FrequencyHz, (float)b.GainDb, (float)b.Q, "All"))
                .ToList();
        float devicePreamp = (float)(usingExternalEqFile && externalLayerA is not null
            ? externalLayerA.PreampDb
            : layerAConfig.PreampDb);

        var composed = TonewiseCoreClient.ComposeDsp(
            new DspProfileDto(devicePreamp, deviceFilters),
            new DspProfileDto(layerB.PreampDb, layerB.Filters),
            sampleRateHz > 0 ? sampleRateHz : 48000);

        var specs = composed.Filters.Select(MapDtoToBiquadSpec).ToList();
        var mergedProfile = new EqualizerApoProfile(
            PreampDb: composed.PreampDb,
            Filters: specs,
            BoundDeviceName: externalLayerA?.BoundDeviceName,
            FirImpulsePath: externalLayerA?.FirImpulsePath,
            EnableIso226: externalLayerA?.EnableIso226 ?? false,
            ReferenceSplDb: externalLayerA?.ReferenceSplDb ?? 80.0);

        bool effectiveCrossfeed = layerAConfig.CrossfeedEnabled || layerB.EnableCrossfeed;
        return (mergedProfile, effectiveCrossfeed);
    }

    private static BiquadSpec MapDtoToBiquadSpec(AutoEqBiquadDto f)
    {
        var kind = f.Kind.Trim().ToLowerInvariant() switch
        {
            "lowshelf" or "low_shelf" or "lsc" or "ls" => BiquadKind.LowShelf,
            "highshelf" or "high_shelf" or "hsc" or "hs" => BiquadKind.HighShelf,
            "lowpass" or "low_pass" or "lp" or "lpq" => BiquadKind.LowPass,
            "highpass" or "high_pass" or "hp" or "hpq" => BiquadKind.HighPass,
            "notch" or "no" => BiquadKind.Notch,
            _ => BiquadKind.Peaking,
        };
        var channel = (f.Channel ?? "All").Trim().ToLowerInvariant() switch
        {
            "left" or "l" => BiquadChannelScope.Left,
            "right" or "r" => BiquadChannelScope.Right,
            _ => BiquadChannelScope.All,
        };
        return new BiquadSpec(kind, f.FreqHz, f.GainDb, f.Q, channel);
    }

    private void UpdateAutoEqBadge()
    {
        if (!_autoEqPolicy.Enabled)
        {
            ActiveAutoEqBadge = "自动内容 EQ：已关闭";
            return;
        }
        if (!IsDspEnabled && !_usingExternalEqFile)
        {
            ActiveAutoEqBadge = "自动内容 EQ：随内置 DSP 旁路";
            return;
        }
        var res = _activeAutoEqResolution;
        if (res is null || !res.Applied)
        {
            ActiveAutoEqBadge = "自动内容 EQ：就绪（等待曲目）";
            return;
        }
        string modeDetail = !res.HasNonZeroEq && res.EnableCrossfeed
            ? "Flat + Crossfeed"
            : !res.HasNonZeroEq
                ? "Flat 0 dB"
                : res.EnableCrossfeed
                    ? "EQ + Crossfeed"
                    : "已叠加 EQ";
        string lockNote = res.LockedToPreviousWork ? " · 作品锁定" : "";
        ActiveAutoEqBadge = $"自动内容层：{res.DisplayLabel}（{modeDetail}{lockNote}）";
    }

    public void RefreshAutoEqAndPush()
    {
        ResolveAndUpdateCurrentAutoEq(CurrentTrack, keepWorkLockFromPrevious: false);
        PushEnginePreferences();
        PreloadNextGaplessTrack();
    }

    private void ApplyAutoEqPolicyToViewModel(AutoEqPolicyDto policy, bool fromSync = false)
    {
        _autoEqPolicy = policy with { CustomRules = policy.CustomRules ?? [] };
        bool prevSync = _suppressAutoEqSync;
        _suppressAutoEqSync = true;
        try
        {
            IsAutoEqEnabled = _autoEqPolicy.Enabled;
            IsAutoEqClassicalCrossfeedEnabled = _autoEqPolicy.ClassicalAutoCrossfeed;
            IsAutoEqLockClassicalWorkEnabled = _autoEqPolicy.LockWithinClassicalWork;
        }
        finally
        {
            _suppressAutoEqSync = prevSync;
        }
        LoadSelectedAutoEqRuleSlots();
        ResolveAndUpdateCurrentAutoEq(CurrentTrack, keepWorkLockFromPrevious: false);
        if (fromSync)
        {
            PushEnginePreferences();
            PreloadNextGaplessTrack();
        }
        else
        {
            UpdateAutoEqBadge();
        }
    }

    private void OnAutoEqToggleChanged(bool autoEnableDsp)
    {
        if (_suppressAutoEqSync) return;
        _autoEqPolicy = _autoEqPolicy with
        {
            Enabled = IsAutoEqEnabled,
            ClassicalAutoCrossfeed = IsAutoEqClassicalCrossfeedEnabled,
            LockWithinClassicalWork = IsAutoEqLockClassicalWorkEnabled,
            UpdatedAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CustomRules = _autoEqPolicy.CustomRules ?? [],
        };
        if (autoEnableDsp && !IsDspEnabled)
        {
            _suppressDspSync = true;
            try
            {
                IsDspEnabled = true;
                var cfg = BuildCurrentExtendedDspConfig();
                _deviceDspProfiles[GetCurrentDspProfileKey()] = cfg;
            }
            finally
            {
                _suppressDspSync = false;
            }
        }
        PersistAutoEqPolicyToWorkspaceAndSettings();
        RefreshAutoEqAndPush();
    }

    private void PersistAutoEqPolicyToWorkspaceAndSettings()
    {
        SaveUserSettings();
        if (!string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            try
            {
                var host = new SyncHostServer(_store.MusicRoot, store: _syncStore);
                host.WriteAutoEqPolicy(_autoEqPolicy);
            }
            catch
            {
                // Non-fatal if library root is temporarily read-only
            }
        }
    }

    private void SyncAutoEqPolicyWithLibraryRoot()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot)) return;
        try
        {
            var host = new SyncHostServer(_store.MusicRoot, store: _syncStore);
            var (winner, changed) = host.MergeAutoEqPolicyWithChangeFlag(_autoEqPolicy);
            if (!changed && winner.UpdatedAtMs > _autoEqPolicy.UpdatedAtMs)
            {
                ApplyAutoEqPolicyToViewModel(winner, fromSync: true);
                SaveUserSettings();
            }
        }
        catch
        {
            // Non-fatal fallback
        }
    }

    private string CurrentRuleSlotKey =>
        $"{(string.IsNullOrWhiteSpace(SelectedAutoEqGenre) ? "classical" : SelectedAutoEqGenre.Trim().ToLowerInvariant())}:{(string.IsNullOrWhiteSpace(SelectedAutoEqVocal) ? "instrumental" : SelectedAutoEqVocal.Trim().ToLowerInvariant())}";

    private void LoadSelectedAutoEqRuleSlots()
    {
        string key = CurrentRuleSlotKey;
        AutoEqRuleOverrideDto? custom = null;
        bool isCustom = _autoEqPolicy.CustomRules is { } rulesMap &&
            rulesMap.TryGetValue(key, out custom) &&
            custom is not null;
        IReadOnlyList<AutoEqBiquadDto> bands;
        bool? crossOverride;
        if (isCustom && custom is not null)
        {
            bands = custom.Filters;
            crossOverride = custom.CrossfeedOverride;
            SelectedAutoEqRuleStatusText = "已自定义（Layer B 跨端同步）";
        }
        else
        {
            var cat = TonewiseCoreClient.GetDefaultAutoEqCatalog()
                .FirstOrDefault(e => string.Equals(e.SlotKey, key, StringComparison.OrdinalIgnoreCase));
            bands = cat?.DefaultFilters ?? [];
            crossOverride = null;
            SelectedAutoEqRuleStatusText = cat is not null
                ? $"默认规则 ({cat.Label})"
                : "默认规则";
        }

        double Gain(int idx) => idx < bands.Count ? Math.Round(bands[idx].GainDb, 1) : 0.0;
        bool prevRuleSup = _suppressAutoEqRuleSync;
        _suppressAutoEqRuleSync = true;
        try
        {
            AutoEqRuleBand0Db = Gain(0);
            AutoEqRuleBand1Db = Gain(1);
            AutoEqRuleBand2Db = Gain(2);
            AutoEqRuleBand3Db = Gain(3);
            AutoEqRuleBand4Db = Gain(4);
            AutoEqRuleBand5Db = Gain(5);
            AutoEqRuleBand6Db = Gain(6);
            AutoEqRuleBand7Db = Gain(7);
            AutoEqRuleBand8Db = Gain(8);
            AutoEqRuleBand9Db = Gain(9);
            AutoEqRuleCrossfeedMode = crossOverride switch
            {
                true => "on",
                false => "off",
                _ => "auto",
            };
        }
        finally
        {
            _suppressAutoEqRuleSync = prevRuleSup;
        }
    }

    private System.Threading.Timer? _autoEqSliderDebounceTimer;

    private void OnAutoEqRuleSliderEdited()
    {
        if (_suppressAutoEqRuleSync) return;
        if (_uiContext is null)
        {
            SaveSelectedAutoEqRule();
            return;
        }
        _autoEqSliderDebounceTimer ??= new System.Threading.Timer(
            _ => PostToUi(SaveSelectedAutoEqRule),
            null,
            Timeout.Infinite,
            Timeout.Infinite);
        _autoEqSliderDebounceTimer.Change(180, Timeout.Infinite);
    }

    [RelayCommand]
    private void SaveSelectedAutoEqRule()
    {
        string key = CurrentRuleSlotKey;
        var cat = TonewiseCoreClient.GetDefaultAutoEqCatalog()
            .FirstOrDefault(e => string.Equals(e.SlotKey, key, StringComparison.OrdinalIgnoreCase));
        var template = cat?.DefaultFilters ?? [];
        double[] gains =
        [
            AutoEqRuleBand0Db, AutoEqRuleBand1Db, AutoEqRuleBand2Db, AutoEqRuleBand3Db, AutoEqRuleBand4Db,
            AutoEqRuleBand5Db, AutoEqRuleBand6Db, AutoEqRuleBand7Db, AutoEqRuleBand8Db, AutoEqRuleBand9Db,
        ];
        var filters = new List<AutoEqBiquadDto>(10);
        for (int i = 0; i < 10; i++)
        {
            var t = i < template.Count
                ? template[i]
                : new AutoEqBiquadDto("Peaking", (float)DesktopDspChainConfig.StandardTenBandFrequencies[i], 0f, 1.41f);
            filters.Add(t with { GainDb = (float)Math.Clamp(gains[i], -12.0, 12.0) });
        }
        bool? crossOverride = AutoEqRuleCrossfeedMode switch
        {
            "on" => true,
            "off" => false,
            _ => null,
        };
        var rules = new Dictionary<string, AutoEqRuleOverrideDto>(_autoEqPolicy.CustomRules ?? [], StringComparer.OrdinalIgnoreCase)
        {
            [key] = new AutoEqRuleOverrideDto(0f, filters, crossOverride),
        };
        _autoEqPolicy = _autoEqPolicy with
        {
            UpdatedAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CustomRules = rules,
        };
        SelectedAutoEqRuleStatusText = "已自定义（Layer B 跨端同步）";
        PersistAutoEqPolicyToWorkspaceAndSettings();
        RefreshAutoEqAndPush();
    }

    [RelayCommand]
    private void ResetSelectedAutoEqRule()
    {
        string key = CurrentRuleSlotKey;
        var rules = new Dictionary<string, AutoEqRuleOverrideDto>(_autoEqPolicy.CustomRules ?? [], StringComparer.OrdinalIgnoreCase);
        if (rules.Remove(key))
        {
            _autoEqPolicy = _autoEqPolicy with
            {
                UpdatedAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CustomRules = rules,
            };
            PersistAutoEqPolicyToWorkspaceAndSettings();
            RefreshAutoEqAndPush();
        }
        LoadSelectedAutoEqRuleSlots();
        Notify($"已恢复「{key}」为默认规则", "info");
    }

    public void ImportApoToSelectedAutoEqRule(string filePath)
    {
        string text = File.ReadAllText(filePath);
        var parsed = ParseApoWithRustParity(text);
        string key = CurrentRuleSlotKey;
        var filters = parsed.Filters
            .Select(f => new AutoEqBiquadDto(f.Kind.ToString(), (float)f.FrequencyHz, (float)f.GainDb, (float)f.Q, f.Channel.ToString()))
            .ToList();
        bool? crossOverride = AutoEqRuleCrossfeedMode switch
        {
            "on" => true,
            "off" => false,
            _ => null,
        };
        var rules = new Dictionary<string, AutoEqRuleOverrideDto>(_autoEqPolicy.CustomRules ?? [], StringComparer.OrdinalIgnoreCase)
        {
            [key] = new AutoEqRuleOverrideDto((float)parsed.PreampDb, filters, crossOverride),
        };
        _autoEqPolicy = _autoEqPolicy with
        {
            UpdatedAtMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CustomRules = rules,
        };
        LoadSelectedAutoEqRuleSlots();
        PersistAutoEqPolicyToWorkspaceAndSettings();
        RefreshAutoEqAndPush();
        Notify($"已导入 EqualizerAPO 至规则「{key}」（{filters.Count} 段）", "success");
    }

}

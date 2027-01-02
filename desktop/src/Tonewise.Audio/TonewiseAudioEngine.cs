using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Tonewise.Audio;

public sealed record AudioPlaybackInterruption(
    string FilePath,
    TimeSpan Position,
    TimeSpan Duration,
    bool WasExclusive,
    int HResult,
    string Reason);

public sealed record DesktopSignalPathState(
    string OutputDeviceName,
    string ShareModeLabel,
    int SampleRateHz,
    int BitsPerSample,
    bool IsExclusive,
    bool DspBypassed,
    int BiquadCount,
    double EffectivePreampDb,
    bool Iso226Active = false,
    int FirTapCount = 0,
    bool TpdfDitherActive = false,
    bool HasSystemApoConflict = false,
    string? SystemApoWarning = null,
    string SignalPathBadge = "Idle — Standby",
    bool CrossfeedActive = false,
    bool GainMatchedBypass = false,
    bool LimiterActive = false,
    bool IsResampled = false,
    bool IsBitPerfect = false,
    string? AsioFallbackWarning = null,
    bool IsBluetoothRoute = false,
    double EffectiveLimiterCeilingDb = -0.2
);

public sealed class TonewiseAudioEngine : IDisposable
{
    private static readonly FieldInfo? WasapiAudioClientField =
        typeof(WasapiOut).GetField("audioClient", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly Lock _engineLock = new();
    private readonly IPlaybackPowerGuard _powerGuard;
    private readonly bool _ownsPowerGuard;
    private HighResolutionTimerGuard? _timerGuard;
    private IWavePlayer? _output;
    private ZeroAllocPcmSampleToWaveProvider? _activeWaveProvider;
    private WaveStream? _sourceWaveStream;
    private ISampleProvider? _sourceSamples;
    private DecodeReadAheadSampleProvider? _activeReadAhead;
    private DoPStreamProvider? _activeDoPProvider;
    private HighPrecisionResamplerProvider? _sharedResampler;
    private HighPrecisionResamplerProvider? _exclusiveUpsampler;
    private GaplessSampleProvider? _gapless;
    private IDisposable? _sourceDisposable;
    private DspSampleProvider? _dsp;
    private ChannelCountSampleProvider? _activeChannelAdapter;
    private MMDevice? _device;
    private string? _cachedDeviceName;
    private string? _cachedDeviceId;
    private ApoConflictStatus _cachedApoStatus = new(false, null);
    private string? _asioFallbackWarning;
    private int _playbackEndedSignaled;

    private EqualizerApoProfile? _activeProfile;
    private DesktopDspChainConfig _extendedDsp = new();
    private double _activeReplayGainDb;
    private double _replayGainTargetLufs = -18.0;
    private bool _isBluetoothRoute;
    private bool _isAsioNativeDsdActive;
    private double _effectiveLimiterCeilingDb = -0.2;
    private bool _preferExclusive = true;
    private string? _selectedDeviceId;
    private string? _asioDriverName;
    private bool _iso226Enabled;
    private double _iso226RefSplDb = 80.0;
    private double _volumeAttenuationDb;
    private string? _firWavPath;
    private volatile bool _hasFirWavFile;
    private double[]? _firLeftIr;
    private double[]? _firRightIr;
    private string? _firLabel;
    private double _firDryWetMix = 1.0;
    private bool _tpdfDitherEnabled = true;
    private int _activeDitherBitDepth = 24;
    private bool _includeLfeInDownmix;
    private ResamplerPhaseMode _resamplerPhaseMode = ResamplerPhaseMode.LinearPhase;
    private UpsamplingMode _upsamplingMode = UpsamplingMode.Off;
    private DsdPlaybackMode _dsdPlaybackMode = DsdPlaybackMode.PcmDxd;
    private int _dsdLowPassCutoffKhz = 30;
    private NoiseShapingMode _noiseShapingMode = NoiseShapingMode.Ath5th;
    private int _sampleRateResyncDelayMs;
    private int _lastOutputSampleRateHz;
    private int _lastOutputBitsPerSample;
    private bool _useHardwareEndpointVolume;
    private bool _isVolumeLockedAtUnity;
    private HardwareEndpointVolumeController? _hwVolumeController;
    private bool _isDoPActive;
    private volatile bool _isDsdSource;
    private bool _isAsioActive;
    private bool _isAirPlayActive;
    private string? _airPlayDeviceName;
    private TonewiseAirPlayOutput? _airPlayOutput;
    private volatile bool _pausePending;
    private volatile bool _pauseRequested;
    private long _transportOpGen;
    private long _playSessionGen;
    private int _outputLatencyMs = 100;
    private int _outputPeriodMs = 30;
    private int _outputDrainLatencyMs = 60;
    private Task? _pendingErrorTeardown;
    private volatile BypassSnapshot _bypassSnapshot = new(false, 0.0, false, false, false, false);

    public TonewiseAudioEngine() : this(null)
    {
    }

    internal TonewiseAudioEngine(IPlaybackPowerGuard? powerGuard)
    {
        _ownsPowerGuard = powerGuard is null;
        _powerGuard = powerGuard ?? new WindowsPlaybackPowerGuard("Tonewise Audio Playback");
    }

    private sealed record BypassSnapshot(
        bool HasEq,
        double ProfilePreampDb,
        bool HasIso,
        bool HasVolume,
        bool HasFir,
        bool HasExtended);

    public event Action<DesktopSignalPathState>? SignalPathChanged;
    public event Action<bool>? ExternalMuteChanged;
    public event Action<double>? ExternalVolumeChanged;
    public event Action? PlaybackEnded;
    public event Action<string>? GaplessTrackAdvanced;
    public event Action<string>? PlaybackError;
    public event Action<AudioPlaybackInterruption>? PlaybackInterrupted;

    public void ReleasePowerKeepAlive() => _powerGuard.ReleaseImmediate();

    public string? CurrentFilePath { get; private set; }
    public bool IsPlaying
    {
        get
        {
            var output = Volatile.Read(ref _output);
            return !_pausePending && output?.PlaybackState == PlaybackState.Playing;
        }
    }

    public EqualizerApoProfile? ActiveProfile
    {
        get
        {
            lock (_engineLock)
            {
                return _activeProfile;
            }
        }
    }

    private sealed record HealthTargetsSnapshot(
        DecodeReadAheadSampleProvider? ReadAhead,
        GaplessSampleProvider? Gapless,
        DspSampleProvider? Dsp,
        ZeroAllocPcmSampleToWaveProvider? WaveProvider,
        HighPrecisionResamplerProvider? Resampler,
        int InputRate,
        int OutputRate);

    private volatile HealthTargetsSnapshot _healthTargets = new(null, null, null, null, null, 0, 0);
    private volatile bool _isHardwareVolumeSupportedSnapshot;

    public bool IsHardwareVolumeSupported => _isHardwareVolumeSupportedSnapshot;

    public static bool ProbeHardwareVolumeSupport(string? deviceId)
    {
        if (AudioDeviceRouter.IsAirPlayEndpoint(deviceId))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(deviceId)
            && deviceId.StartsWith(AudioDeviceRouter.AsioIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            using var dev = AudioDeviceRouter.ResolveDevice(deviceId);
            if (dev is null) return false;
            var ep = dev.AudioEndpointVolume;
            return ep is not null && (((int)ep.HardwareSupport & HardwareEndpointVolumeController.EndpointHardwareSupportVolume) != 0);
        }
        catch
        {
            return false;
        }
    }

    public TimeSpan Position
    {
        get
        {
            try
            {
                var dop = Volatile.Read(ref _activeDoPProvider);
                if (dop is not null) return dop.CurrentTime;
                var gapless = Volatile.Read(ref _gapless);
                if (gapless is not null) return gapless.Position;
                var sourceWaveStream = Volatile.Read(ref _sourceWaveStream);
                if (sourceWaveStream is not null) return sourceWaveStream.CurrentTime;
                var sourceSamples = Volatile.Read(ref _sourceSamples);
                return sourceSamples switch
                {
                    AudioFileReader afr => afr.CurrentTime,
                    DsdStreamReader dsd => dsd.CurrentTime,
                    _ => TimeSpan.Zero,
                };
            }
            catch
            {
                return TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            try
            {
                var dop = Volatile.Read(ref _activeDoPProvider);
                if (dop is not null) return dop.TotalTime;
                var gapless = Volatile.Read(ref _gapless);
                if (gapless is not null) return gapless.Duration;
                var sourceWaveStream = Volatile.Read(ref _sourceWaveStream);
                if (sourceWaveStream is not null) return sourceWaveStream.TotalTime;
                var sourceSamples = Volatile.Read(ref _sourceSamples);
                return sourceSamples switch
                {
                    AudioFileReader afr => afr.TotalTime,
                    DsdStreamReader dsd => dsd.TotalTime,
                    _ => TimeSpan.Zero,
                };
            }
            catch
            {
                return TimeSpan.Zero;
            }
        }
    }

    public string SignalPathStatus => CurrentSignalPath.SignalPathBadge;

    public double ReplayGainTargetLufs
    {
        get
        {
            lock (_engineLock) return _replayGainTargetLufs;
        }
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, -23.0, -10.0) : -18.0;
            DesktopSignalPathState? changed = null;
            lock (_engineLock)
            {
                if (Math.Abs(_replayGainTargetLufs - clamped) < 1e-4) return;
                _replayGainTargetLufs = clamped;
                if (_dsp is not null)
                {
                    ConfigureDspLocked(_dsp, reloadFir: false);
                    changed = UpdateSignalPathSnapshotLocked(_output is WasapiOut or TonewiseWasapiOut && CurrentSignalPath.IsExclusive);
                }
            }
            if (changed is not null) SignalPathChanged?.Invoke(changed);
        }
    }

    internal double ResolveEffectiveReplayGainDb(double baseReplayGainDb)
    {
        double offset = _replayGainTargetLufs - (-18.0);
        return Math.Clamp(baseReplayGainDb + offset, -48.0, 24.0);
    }

    internal double ComputeEffectiveLimiterCeilingDb(double configuredCeilingDb, bool isBluetoothRoute) =>
        isBluetoothRoute ? Math.Min(configuredCeilingDb, -1.0) : configuredCeilingDb;

    public double VolumeAttenuationDb
    {
        get
        {
            lock (_engineLock)
            {
                return _volumeAttenuationDb;
            }
        }
        set
        {
            DesktopSignalPathState? changed;
            lock (_engineLock)
            {
                double safeVol = double.IsFinite(value) ? value : -80.0;
                _volumeAttenuationDb = Math.Clamp(safeVol, -80.0, 0.0);
                changed = ApplyVolumeAndIso226Locked(writeHardwareVolume: !_isVolumeLockedAtUnity);
            }
            if (changed is not null) SignalPathChanged?.Invoke(changed);
        }
    }

    private bool _isMuted;
    private bool _explicitUnmutePendingForNextOpen;
    private float? _savedPreDopHardwareDb;
    private double? _savedPreDopLogicalAttenDb;
    private string? _savedPreDopDeviceId;
    private double _sleepFadeLinear = 1.0;

    public void SetSleepFadeLinear(double linear)
    {
        double clamped = double.IsFinite(linear) ? Math.Clamp(linear, 0.0, 1.0) : 1.0;
        if (Math.Abs(Volatile.Read(ref _sleepFadeLinear) - clamped) < 1e-6) return;
        DesktopSignalPathState? changed = null;
        lock (_engineLock)
        {
            if (Math.Abs(_sleepFadeLinear - clamped) < 1e-6) return;
            _sleepFadeLinear = clamped;
            if (_dsp is not null)
            {
                _dsp.SetSleepFadeLinear(clamped);
                UpdateBypassSnapshotLocked();
                _dsp.IsBypassed = !_isDoPActive && ShouldBypassDspLocked(CurrentSignalPath.IsExclusive);
                changed = UpdateSignalPathSnapshotLocked(CurrentSignalPath.IsExclusive);
            }
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public bool IsMuted
    {
        get
        {
            lock (_engineLock)
            {
                return _isMuted;
            }
        }
        set => SetMuted(value, explicitUserAction: true);
    }

    public void SetMuted(bool muted, bool explicitUserAction)
    {
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            bool explicitUnmute = explicitUserAction && (_isMuted || _hwVolumeController is null) && !muted;
            if (_isMuted == muted && !explicitUnmute) return;
            _isMuted = muted;
            if (muted)
            {
                _explicitUnmutePendingForNextOpen = false;
            }
            else if (explicitUserAction && _useHardwareEndpointVolume && _hwVolumeController is null)
            {
                _explicitUnmutePendingForNextOpen = true;
            }
            changed = ApplyRuntimeDspConfigLocked(
                allowUnmute: explicitUnmute,
                writeHardwareVolume: explicitUserAction && !_isVolumeLockedAtUnity);
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public DesktopSignalPathState CurrentSignalPath { get; private set; } =
        new("System Default", "Idle — Standby", 0, 0, false, false, 0, 0.0);

    public void SetPreferences(bool preferExclusive, string? deviceId, EqualizerApoProfile? profile, double replayGainDb)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            _preferExclusive = preferExclusive;
            _selectedDeviceId = deviceId;
            _activeProfile = profile;
            _activeReplayGainDb = safeRg;

            bool reloadFir = false;
            if (profile is not null)
            {
                if (profile.EnableIso226)
                {
                    _iso226Enabled = true;
                    _iso226RefSplDb = profile.ReferenceSplDb;
                }
                if (!string.IsNullOrWhiteSpace(profile.FirImpulsePath) && File.Exists(profile.FirImpulsePath))
                {
                    reloadFir = !string.Equals(_firWavPath, profile.FirImpulsePath, StringComparison.OrdinalIgnoreCase);
                    _firWavPath = profile.FirImpulsePath;
                    _hasFirWavFile = true;
                    _firLeftIr = null;
                    _firRightIr = null;
                }
            }

            changed = ApplyRuntimeDspConfigLocked(reloadFir);
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetAcousticPipeline(
        bool iso226Enabled,
        double referenceSplDb,
        double volumeAttenuationDb,
        bool tpdfDitherEnabled,
        double firDryWetMix = 1.0,
        bool writeHardwareVolume = true)
    {
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            double safeRef = double.IsFinite(referenceSplDb) ? referenceSplDb : 80.0;
            double safeVol = double.IsFinite(volumeAttenuationDb) ? volumeAttenuationDb : -80.0;
            double safeMix = double.IsFinite(firDryWetMix) ? firDryWetMix : 1.0;
            _iso226Enabled = iso226Enabled;
            _iso226RefSplDb = Math.Clamp(safeRef, 70.0, 90.0);
            _volumeAttenuationDb = Math.Clamp(safeVol, -80.0, 0.0);
            _tpdfDitherEnabled = tpdfDitherEnabled;
            _firDryWetMix = Math.Clamp(safeMix, 0.0, 1.0);
            changed = ApplyRuntimeDspConfigLocked(writeHardwareVolume: writeHardwareVolume && !_isVolumeLockedAtUnity);
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetExtendedDsp(DesktopDspChainConfig config)
    {
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            _extendedDsp = config ?? new DesktopDspChainConfig();
            changed = ApplyRuntimeDspConfigLocked();
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetPreferencesBatch(
        bool preferExclusive,
        string? deviceId,
        EqualizerApoProfile? profile,
        double replayGainDb,
        DesktopDspChainConfig extendedDsp,
        bool iso226Enabled,
        double referenceSplDb,
        double volumeAttenuationDb,
        bool tpdfDitherEnabled,
        double firDryWetMix = 1.0,
        bool applyToActiveStream = true,
        ResamplerPhaseMode? resamplerPhaseMode = null,
        UpsamplingMode? upsamplingMode = null,
        DsdPlaybackMode? dsdPlaybackMode = null,
        int? dsdLowPassCutoffKhz = null,
        NoiseShapingMode? noiseShapingMode = null,
        int? sampleRateResyncDelayMs = null,
        bool? useHardwareEndpointVolume = null,
        bool? includeLfeInDownmix = null,
        bool? isVolumeLockedAtUnity = null)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        double safeRef = double.IsFinite(referenceSplDb) ? referenceSplDb : 80.0;
        double safeVol = double.IsFinite(volumeAttenuationDb) ? volumeAttenuationDb : -80.0;
        double safeMix = double.IsFinite(firDryWetMix) ? firDryWetMix : 1.0;

        DesktopSignalPathState? changed = null;
        bool? syncedExternalMute = null;
        double? syncedExternalVolume = null;
        lock (_engineLock)
        {
            _preferExclusive = preferExclusive;
            _selectedDeviceId = deviceId;
            _activeProfile = profile;
            _activeReplayGainDb = safeRg;
            _extendedDsp = extendedDsp ?? new DesktopDspChainConfig();
            _iso226Enabled = iso226Enabled;
            _iso226RefSplDb = Math.Clamp(safeRef, 70.0, 90.0);
            _volumeAttenuationDb = Math.Clamp(safeVol, -80.0, 0.0);
            _tpdfDitherEnabled = tpdfDitherEnabled;
            _firDryWetMix = Math.Clamp(safeMix, 0.0, 1.0);
            if (isVolumeLockedAtUnity.HasValue) _isVolumeLockedAtUnity = isVolumeLockedAtUnity.Value;
            if (resamplerPhaseMode.HasValue) _resamplerPhaseMode = resamplerPhaseMode.Value;
            if (upsamplingMode.HasValue) _upsamplingMode = upsamplingMode.Value;
            if (dsdPlaybackMode.HasValue) _dsdPlaybackMode = dsdPlaybackMode.Value;
            if (dsdLowPassCutoffKhz.HasValue) _dsdLowPassCutoffKhz = dsdLowPassCutoffKhz.Value >= 45 ? 50 : 30;
            if (noiseShapingMode.HasValue) _noiseShapingMode = noiseShapingMode.Value;
            if (sampleRateResyncDelayMs.HasValue) _sampleRateResyncDelayMs = Math.Clamp(sampleRateResyncDelayMs.Value, 0, 500);
            if (useHardwareEndpointVolume.HasValue)
            {
                if (useHardwareEndpointVolume.Value && !_useHardwareEndpointVolume && _hwVolumeController is { } hwCtl)
                {
                    if (hwCtl.IsMuteSupported && hwCtl.TryGetMute(out bool osMuted) && osMuted != _isMuted)
                    {
                        _isMuted = osMuted;
                        syncedExternalMute = osMuted;
                    }
                    if (!_isVolumeLockedAtUnity
                        && hwCtl.IsSupported
                        && hwCtl.TryGetAttenuationDb(out double osAttenDb)
                        && Math.Abs(_volumeAttenuationDb - osAttenDb) > 0.05)
                    {
                        _volumeAttenuationDb = osAttenDb;
                        syncedExternalVolume = osAttenDb;
                    }
                }
                _useHardwareEndpointVolume = useHardwareEndpointVolume.Value;
            }
            if (includeLfeInDownmix.HasValue) _includeLfeInDownmix = includeLfeInDownmix.Value;

            bool reloadFir = false;
            if (profile is not null)
            {
                if (profile.EnableIso226)
                {
                    _iso226Enabled = true;
                    _iso226RefSplDb = profile.ReferenceSplDb;
                }
                if (!string.IsNullOrWhiteSpace(profile.FirImpulsePath) && File.Exists(profile.FirImpulsePath))
                {
                    reloadFir = !string.Equals(_firWavPath, profile.FirImpulsePath, StringComparison.OrdinalIgnoreCase);
                    _firWavPath = profile.FirImpulsePath;
                    _hasFirWavFile = true;
                    _firLeftIr = null;
                    _firRightIr = null;
                }
            }

            if (applyToActiveStream)
            {
                changed = ApplyRuntimeDspConfigLocked(reloadFir, allowUnmute: false, writeHardwareVolume: false);
            }
        }
        if (syncedExternalMute.HasValue) ExternalMuteChanged?.Invoke(syncedExternalMute.Value);
        if (syncedExternalVolume.HasValue) ExternalVolumeChanged?.Invoke(syncedExternalVolume.Value);
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetFirImpulseFile(string? wavPath, double dryWetMix = 1.0)
    {
        bool fileExists = !string.IsNullOrWhiteSpace(wavPath) && File.Exists(wavPath);
        int? targetSr = null;
        lock (_engineLock)
        {
            targetSr = _dsp?.WaveFormat.SampleRate;
        }
        // Perform disk I/O, Sinc resampling, and FFT partitioning outside _engineLock so RT callers never stall.
        PartitionedFirConvolver.PreparedImpulseSpec? prepared = null;
        if (fileExists)
        {
            try
            {
                prepared = PartitionedFirConvolver.PrepareImpulseFromSofaOrWav(wavPath!, normalizeEnergy: false, targetSampleRateHz: targetSr);
            }
            catch
            {
                prepared = null;
            }
        }
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            _firWavPath = wavPath;
            _hasFirWavFile = fileExists && prepared is not null;
            _firLeftIr = null;
            _firRightIr = null;
            _firDryWetMix = Math.Clamp(dryWetMix, 0.0, 1.0);
            if (_dsp is not null && fileExists && prepared is not null)
            {
                _dsp.SetFirDryWetMix(_firDryWetMix);
                _dsp.ApplyPreparedFirImpulse(prepared, _firDryWetMix);
                changed = ApplyRuntimeDspConfigLocked(reloadFir: false);
            }
            else
            {
                changed = ApplyRuntimeDspConfigLocked(reloadFir: true);
            }
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetFirImpulseMemory(double[]? leftIr, double[]? rightIr, double dryWetMix = 1.0, string? label = null)
    {
        DesktopSignalPathState? changed;
        lock (_engineLock)
        {
            _firWavPath = null;
            _hasFirWavFile = false;
            _firLeftIr = leftIr;
            _firRightIr = rightIr;
            _firLabel = label;
            _firDryWetMix = Math.Clamp(dryWetMix, 0.0, 1.0);
            changed = ApplyRuntimeDspConfigLocked(reloadFir: true);
        }
        if (changed is not null) SignalPathChanged?.Invoke(changed);
    }

    public void SetIncludeLfeInDownmix(bool enabled)
    {
        lock (_engineLock)
        {
            _includeLfeInDownmix = enabled;
            if (_activeChannelAdapter is not null)
            {
                _activeChannelAdapter.IncludeLfeInDownmix = enabled;
            }
        }
    }

    public void SetResamplingAndDsdOptions(
        ResamplerPhaseMode phaseMode,
        UpsamplingMode upsamplingMode,
        DsdPlaybackMode dsdPlaybackMode,
        int dsdLowPassCutoffKhz)
    {
        lock (_engineLock)
        {
            _resamplerPhaseMode = phaseMode;
            _upsamplingMode = upsamplingMode;
            _dsdPlaybackMode = dsdPlaybackMode;
            _dsdLowPassCutoffKhz = dsdLowPassCutoffKhz >= 45 ? 50 : 30;
        }
    }

    public void ResetTruePeakClipCount()
    {
        lock (_engineLock)
        {
            _dsp?.ResetTruePeakClipCount();
        }
    }

    public string? TryAutoLoadDeviceDspProfile(string musicRootPath, string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(musicRootPath) || string.IsNullOrWhiteSpace(deviceName))
            return null;

        string profilesDir = Path.Combine(musicRootPath, ".tonewise", "dsp_profiles");
        if (!Directory.Exists(profilesDir))
            return null;

        foreach (string txtPath in Directory.EnumerateFiles(profilesDir, "*.txt"))
        {
            string raw = File.ReadAllText(txtPath);
            var parsed = EqualizerApoProfile.Parse(raw);
            string stem = Path.GetFileNameWithoutExtension(txtPath);

            bool deviceMatches =
                (!string.IsNullOrWhiteSpace(parsed.BoundDeviceName) &&
                 deviceName.Contains(parsed.BoundDeviceName, StringComparison.OrdinalIgnoreCase))
                || deviceName.Contains(stem, StringComparison.OrdinalIgnoreCase);

            if (!deviceMatches) continue;

            if (!string.IsNullOrWhiteSpace(parsed.FirImpulsePath) && !Path.IsPathRooted(parsed.FirImpulsePath))
            {
                string resolvedFir = Path.Combine(profilesDir, parsed.FirImpulsePath);
                parsed = parsed with { FirImpulsePath = resolvedFir };
            }

            bool preferExclusive;
            string? selectedDeviceId;
            double activeRg;
            lock (_engineLock)
            {
                preferExclusive = _preferExclusive;
                selectedDeviceId = _selectedDeviceId;
                activeRg = _activeReplayGainDb;
            }
            SetPreferences(preferExclusive, selectedDeviceId, parsed, activeRg);
            return txtPath;
        }

        return null;
    }

    public void PlayFile(string filePath, double initialSeekFraction = 0.0, bool startPaused = false, TimeSpan? initialPosition = null, bool allowExclusive = true)
    {
        // Smoothly fade out any currently playing output and drain the full DMA latency window
        // before detaching/stopping hardware DMA so track switches never pop.
        DrainActiveFadeOutBeforeTeardown();

        DetachedPlaybackHandles oldHandles;
        Task? pendingTeardown;
        ResamplerPhaseMode peekPhaseMode;
        UpsamplingMode peekUpsamplingMode;
        bool peekPreferExclusive;
        string? peekDeviceId;
        int peekDsdCutoffKhz;
        lock (_engineLock)
        {
            oldHandles = DetachPlaybackHandlesLocked();
            pendingTeardown = _pendingErrorTeardown;
            _pendingErrorTeardown = null;
            peekPhaseMode = _resamplerPhaseMode;
            peekUpsamplingMode = _upsamplingMode;
            peekPreferExclusive = _preferExclusive;
            peekDeviceId = _selectedDeviceId;
            peekDsdCutoffKhz = _dsdLowPassCutoffKhz;
        }
        DisposeDetachedHandles(oldHandles);
        if (pendingTeardown is not null)
        {
            try { pendingTeardown.Wait(500); } catch { }
        }

        bool isCueVirtual = CueSheetParser.TryParseVirtualPath(filePath, out var cueRange);
        string physicalPath = isCueVirtual ? cueRange.AudioFilePath : filePath;
        string ext = Path.GetExtension(physicalPath).ToLowerInvariant();
        bool isDsdSource = !isCueVirtual && ext is ".dsf" or ".dff" or ".iso";
        WaveStream? openedWaveStream = null;
        ISampleProvider? openedSourceSamples = null;
        IDisposable? openedSourceDisposable = null;
        MMDevice? preResolvedDevice = null;

        try
        {
            if (isDsdSource)
            {
                var dsd = new DsdStreamReader(ToExtendedPathIfLong(physicalPath), peekDsdCutoffKhz);
                openedSourceSamples = dsd;
                openedSourceDisposable = dsd;
            }
            else if (isCueVirtual)
            {
                (openedWaveStream, openedSourceSamples, openedSourceDisposable) =
                    OpenCueRangeSource(cueRange);
            }
            else
            {
                (openedWaveStream, openedSourceSamples, openedSourceDisposable) = OpenPcmSourceWithLongPathFallback(filePath);
            }

            // Prewarm MinimumPhase/Apodizing/Linear polyphase table outside _engineLock so large FFT cepstrum
            // synthesis never blocks transport/DSP setters inside the audio lock.
            bool isAsioSelectedPeek = !string.IsNullOrWhiteSpace(peekDeviceId)
                && peekDeviceId.StartsWith(AudioDeviceRouter.AsioIdPrefix, StringComparison.OrdinalIgnoreCase);
            bool isAirPlaySelectedPeek = AudioDeviceRouter.IsAirPlayEndpoint(peekDeviceId);
            if (!isAsioSelectedPeek && !isAirPlaySelectedPeek)
            {
                preResolvedDevice = AudioDeviceRouter.ResolveDevice(peekDeviceId);
            }
            if (openedSourceSamples is not null && preResolvedDevice is not null)
            {
                int inRate = openedSourceSamples.WaveFormat.SampleRate;
                int ch = openedSourceSamples.WaveFormat.Channels;
                if (allowExclusive && peekPreferExclusive)
                {
                    try
                    {
                        bool SupportsPrewarmRate(int rate) =>
                            ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
                                rate,
                                ch,
                                fmt => preResolvedDevice.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, fmt)) is not null
                            || (ch > 2 && ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
                                rate,
                                2,
                                fmt => preResolvedDevice.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, fmt)) is not null);

                        int targetExclRate = inRate;
                        if (!isDsdSource && peekUpsamplingMode != UpsamplingMode.Off)
                        {
                            int upRate = HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(
                                inRate,
                                peekUpsamplingMode,
                                SupportsPrewarmRate);
                            if (upRate > inRate) targetExclRate = upRate;
                        }
                        if (targetExclRate == inRate && !SupportsPrewarmRate(inRate))
                        {
                            targetExclRate = HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(
                                inRate,
                                SupportsPrewarmRate);
                        }
                        if (targetExclRate != inRate)
                        {
                            HighPrecisionResamplerProvider.PrewarmPolyphaseTable(inRate, targetExclRate, peekPhaseMode);
                        }
                    }
                    catch { }
                }
                try
                {
                    int mixRate = preResolvedDevice.AudioClient?.MixFormat?.SampleRate ?? 0;
                    if (mixRate >= 8000 && mixRate != inRate)
                    {
                        HighPrecisionResamplerProvider.PrewarmPolyphaseTable(inRate, mixRate, peekPhaseMode);
                    }
                }
                catch { }
            }
        }
        catch
        {
            try { openedSourceDisposable?.Dispose(); } catch { }
            try { preResolvedDevice?.Dispose(); } catch { }
            DesktopSignalPathState standbyOnOpenFail;
            lock (_engineLock)
            {
                standbyOnOpenFail = ResetSignalPathToStandbyLocked();
            }
            _powerGuard.ReleaseImmediate();
            SignalPathChanged?.Invoke(standbyOnOpenFail);
            throw;
        }

        DesktopSignalPathState? signalSnapshotToNotify = null;
        bool? syncedExternalMuteOnOpen = null;
        double? syncedExternalVolumeOnOpen = null;
        HardwareEndpointVolumeController? replacedHwCtlToDispose = null;
        DetachedPlaybackHandles failedHandles = default;
        ExceptionDispatchInfo? capturedException = null;
        bool shouldAcquirePower = false;
        bool shouldReleasePower = false;

        lock (_engineLock)
        {
            Interlocked.Exchange(ref _playbackEndedSignaled, 0);
            _pausePending = false;
            _pauseRequested = startPaused;
            _asioFallbackWarning = null;
            _isDsdSource = isDsdSource;

            WaveStream? sourceWaveStream = openedWaveStream;
            ISampleProvider? sourceSamples = openedSourceSamples;
            DecodeReadAheadSampleProvider? readAhead = null;
            DoPStreamProvider? doPProvider = null;
            GaplessSampleProvider? gapless = null;
            IDisposable? sourceDisposable = openedSourceDisposable;
            DspSampleProvider? dsp = null;
            HighPrecisionResamplerProvider? sharedResampler = null;
            HighPrecisionResamplerProvider? exclusiveUpsampler = null;
            IWavePlayer? player = null;
            ZeroAllocPcmSampleToWaveProvider? activeWaveProvider = null;
            MMDevice? device = preResolvedDevice;
            preResolvedDevice = null;
            string? resolvedDeviceName = null;
            string? resolvedDeviceId = null;
            ApoConflictStatus resolvedApoStatus = new(false, null);
            bool exclusiveOk = false;
            bool asioOk = false;
            bool airPlayOk = false;
            bool doPOk = false;
            TonewiseAirPlayOutput? activeAirPlay = null;
            string? activeAirPlayName = null;

            try
            {
                bool isAirPlaySelected = AudioDeviceRouter.IsAirPlayEndpoint(_selectedDeviceId);
                bool isAsioSelected = allowExclusive
                    && !isAirPlaySelected
                    && !string.IsNullOrWhiteSpace(_selectedDeviceId)
                    && _selectedDeviceId.StartsWith(AudioDeviceRouter.AsioIdPrefix, StringComparison.OrdinalIgnoreCase);

                if (device is null && !isAsioSelected && !isAirPlaySelected)
                {
                    device = AudioDeviceRouter.ResolveDevice(_selectedDeviceId);
                }
                if (device is not null)
                {
                    string? devFriendly = null;
                    try { resolvedDeviceName = device.FriendlyName; } catch { }
                    try { devFriendly = device.DeviceFriendlyName; } catch { }
                    try { resolvedDeviceId = device.ID; } catch { }
                    _isBluetoothRoute = AudioDeviceRouter.IsBluetoothEndpoint(resolvedDeviceId, resolvedDeviceName, devFriendly);
                    AttachHardwareVolumeControllerLocked(device, out syncedExternalMuteOnOpen, out syncedExternalVolumeOnOpen, out replacedHwCtlToDispose);
                }
                else
                {
                    _isBluetoothRoute = false;
                }
                _isAsioNativeDsdActive = false;

                // ASIO Native DSD fast-path (DSD64..DSD512 raw 1-bit stream; falls back to PCM DXD on rejection).
                if (_isDsdSource
                    && allowExclusive
                    && _dsdPlaybackMode == DsdPlaybackMode.AsioNativeDsd
                    && isAsioSelected
                    && sourceSamples is DsdStreamReader dsdAsio)
                {
                    string asioDriver = _selectedDeviceId![AudioDeviceRouter.AsioIdPrefix.Length..];
                    AsioNativeDsdOutput? asioDsd = null;
                    try
                    {
                        asioDsd = new AsioNativeDsdOutput(asioDriver, dsdAsio);
                        asioDsd.Init(null!);
                        player = asioDsd;
                        asioDsd = null;
                        asioOk = true;
                        exclusiveOk = true;
                        _isAsioNativeDsdActive = true;
                        _asioDriverName = asioDriver;
                    }
                    catch (Exception ex)
                    {
                        _asioFallbackWarning = $"ASIO Native DSD ({asioDriver}) 不可用，已回退 PCM DXD：{ex.Message}";
                        try { asioDsd?.Dispose(); } catch { }
                        _isAsioNativeDsdActive = false;
                    }
                }

                // DoP fast-path: stream DSD packets directly from DsdStreamReader into DoPStreamProvider,
                // bypassing DecodeReadAheadSampleProvider, GaplessSampleProvider, and DspSampleProvider entirely.
                if (_isDsdSource
                    && !_isAsioNativeDsdActive
                    && allowExclusive
                    && _preferExclusive
                    && _dsdPlaybackMode == DsdPlaybackMode.DoP
                    && !isAsioSelected
                    && device is not null
                    && sourceSamples is DsdStreamReader dsdDirect)
                {
                    int dopPcmRate = Math.Max(44100, dsdDirect.DsdSampleRateHz / 16);
                    WaveFormat? dopFmt = ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
                        dopPcmRate,
                        dsdDirect.Channels,
                        fmt => !ZeroAllocPcmSampleToWaveProvider.IsIeeeFloatFormat(fmt)
                            && ZeroAllocPcmSampleToWaveProvider.ResolveValidBitsPerSample(fmt) >= 24
                            && (device.AudioClient?.IsFormatSupported(AudioClientShareMode.Exclusive, fmt) ?? false));
                    if (dopFmt is not null)
                    {
                        var (dopEventMs, dopPollMs) = ResolveExclusiveLatencyMs(dopPcmRate);
                        var candidateDop = new DoPStreamProvider(dsdDirect, dopFmt);
                        TonewiseWasapiOut? wasapiDop = null;
                        try
                        {
                            wasapiDop = new TonewiseWasapiOut(device, AudioClientShareMode.Exclusive, true, dopEventMs);
                            _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(wasapiDop);
                            wasapiDop.Init(candidateDop);
                            _outputPeriodMs = wasapiDop.SinglePullPeriodMs;
                            _outputDrainLatencyMs = wasapiDop.EffectiveDrainLatencyMs;
                            _outputLatencyMs = _outputDrainLatencyMs;
                            player = wasapiDop;
                            wasapiDop = null;
                            doPProvider = candidateDop;
                            exclusiveOk = true;
                            doPOk = true;
                            // Save pre-DoP hardware attenuation in ALL volume modes before resetting DAC to unity 0 dB.
                            if (_hwVolumeController is { IsSupported: true } dopHw1
                                && dopHw1.TryGetMasterVolumeDb(out float preDopDb1)
                                && preDopDb1 < -0.05f)
                            {
                                _savedPreDopHardwareDb ??= preDopDb1;
                                _savedPreDopDeviceId ??= resolvedDeviceId;
                                if (_useHardwareEndpointVolume)
                                {
                                    _savedPreDopLogicalAttenDb ??= _volumeAttenuationDb;
                                }
                            }
                            _hwVolumeController?.TryResetToUnityDb(allowUnmute: false);
                        }
                        catch
                        {
                            try { wasapiDop?.Dispose(); } catch { }
                            player = null;
                        }

                        if (player is null)
                        {
                            TonewiseWasapiOut? dopFallback = null;
                            try
                            {
                                dopFallback = new TonewiseWasapiOut(device, AudioClientShareMode.Exclusive, false, dopPollMs);
                                _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(dopFallback);
                                dopFallback.Init(candidateDop);
                                _outputPeriodMs = dopFallback.SinglePullPeriodMs;
                                _outputDrainLatencyMs = dopFallback.EffectiveDrainLatencyMs;
                                _outputLatencyMs = _outputDrainLatencyMs;
                                player = dopFallback;
                                dopFallback = null;
                                doPProvider = candidateDop;
                                exclusiveOk = true;
                                doPOk = true;
                                if (_hwVolumeController is { IsSupported: true } dopHw2
                                    && dopHw2.TryGetMasterVolumeDb(out float preDopDb2)
                                    && preDopDb2 < -0.05f)
                                {
                                    _savedPreDopHardwareDb ??= preDopDb2;
                                    _savedPreDopDeviceId ??= resolvedDeviceId;
                                    if (_useHardwareEndpointVolume)
                                    {
                                        _savedPreDopLogicalAttenDb ??= _volumeAttenuationDb;
                                    }
                                }
                                _hwVolumeController?.TryResetToUnityDb(allowUnmute: false);
                            }
                            catch
                            {
                                try { dopFallback?.Dispose(); } catch { }
                                player = null;
                            }
                        }
                    }
                }

                if (!doPOk && !_isAsioNativeDsdActive)
                {
                    if (_savedPreDopHardwareDb is float restorePreDopDb)
                    {
                        if (string.Equals(resolvedDeviceId, _savedPreDopDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (_useHardwareEndpointVolume && _savedPreDopLogicalAttenDb is double restoreLogicalDb)
                            {
                                _volumeAttenuationDb = restoreLogicalDb;
                                _hwVolumeController?.TrySetMasterVolumeDb(restoreLogicalDb, _isMuted, out _, allowUnmute: false);
                            }
                            else
                            {
                                _hwVolumeController?.TrySetMasterVolumeDb(restorePreDopDb, _isMuted, out _, allowUnmute: false);
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(_savedPreDopDeviceId))
                        {
                            try
                            {
                                using var prevDev = AudioDeviceRouter.ResolveDevice(_savedPreDopDeviceId);
                                if (prevDev is not null)
                                {
                                    using var prevCtl = new HardwareEndpointVolumeController(prevDev);
                                    prevCtl.TrySetMasterVolumeDb(restorePreDopDb, _isMuted, out _, allowUnmute: false);
                                }
                            }
                            catch { }
                        }
                        _savedPreDopHardwareDb = null;
                        _savedPreDopLogicalAttenDb = null;
                        _savedPreDopDeviceId = null;
                    }
                    if (sourceSamples is null)
                    {
                        throw new InvalidOperationException("Failed to open audio sample stream.");
                    }
                    readAhead = new DecodeReadAheadSampleProvider(sourceWaveStream, sourceSamples, sourceDisposable);
                    sourceDisposable = readAhead;

                    GaplessSampleProvider? capturedGaplessForTransition = null;
                    gapless = new GaplessSampleProvider(
                        filePath,
                        sourceWaveStream,
                        readAhead,
                        readAhead,
                        onTransitionSync: (newPath, transition) =>
                        {
                            bool nextIsDsd = !CueSheetParser.TryParseVirtualPath(newPath, out _)
                                && Path.GetExtension(newPath).ToLowerInvariant() is ".dsf" or ".dff" or ".iso";
                            double newRgDb = double.IsFinite(transition.ReplayGainDb) ? transition.ReplayGainDb : 0.0;
                            lock (_engineLock)
                            {
                                if (capturedGaplessForTransition is null || !ReferenceEquals(_gapless, capturedGaplessForTransition))
                                {
                                    return;
                                }
                                CurrentFilePath = newPath;
                                _isDsdSource = nextIsDsd;
                                _activeReplayGainDb = newRgDb;
                                if (_gapless is { } activeGapless)
                                {
                                    Volatile.Write(ref _sourceWaveStream, activeGapless.CurrentWaveStream);
                                    if (activeGapless.CurrentSamples is { } nextSamples)
                                    {
                                        Volatile.Write(ref _sourceSamples, nextSamples);
                                    }
                                }
                                var activeDsp = _dsp;
                                bool dspChanged = false;
                                if (transition.HasProfileOverride)
                                {
                                    _activeProfile = transition.ComposedProfile;
                                    dspChanged = true;
                                }
                                if (transition.CrossfeedEnabled.HasValue && _extendedDsp.CrossfeedEnabled != transition.CrossfeedEnabled.Value)
                                {
                                    _extendedDsp = _extendedDsp with { CrossfeedEnabled = transition.CrossfeedEnabled.Value };
                                    dspChanged = true;
                                }
                                double effectiveRgDb = ResolveEffectiveReplayGainDb(newRgDb);
                                bool hasLufsOffset = Math.Abs(effectiveRgDb - newRgDb) > 1e-4;
                                if (dspChanged && activeDsp is not null)
                                {
                                    activeDsp.Configure(
                                        _activeProfile,
                                        effectiveRgDb,
                                        hasLufsOffset ? null : transition.PrecomputedEffectivePreampDb,
                                        transition.PrecomputedRmsShiftDb);
                                    ConfigureExtendedDspForCurrentStateLocked(activeDsp, newRgDb);
                                    UpdateBypassSnapshotLocked();
                                }
                                else
                                {
                                    if (activeDsp is not null)
                                    {
                                        activeDsp.SetReplayGainDb(effectiveRgDb);
                                        ConfigureExtendedDspForCurrentStateLocked(activeDsp, newRgDb);
                                    }
                                    UpdateBypassSnapshotLocked();
                                }
                                if (activeDsp is not null)
                                {
                                    activeDsp.IsBypassed = ShouldBypassDspLocked(exclusiveOk);
                                }
                            }
                        });
                    capturedGaplessForTransition = gapless;
                    gapless.TrackTransitioned += nextPath =>
                    {
                        try
                        {
                            DesktopSignalPathState? transitionedSnap = null;
                            lock (_engineLock)
                            {
                                if (ReferenceEquals(_gapless, capturedGaplessForTransition))
                                {
                                    transitionedSnap = UpdateSignalPathSnapshotLocked(exclusiveOk);
                                }
                            }
                            if (transitionedSnap is not null)
                            {
                                SignalPathChanged?.Invoke(transitionedSnap);
                            }
                            GaplessTrackAdvanced?.Invoke(nextPath);
                        }
                        catch
                        {
                            // Guard background ThreadPool transition notifications from terminating host process
                        }
                    };
                    sourceDisposable = gapless;
                    dsp = new DspSampleProvider(gapless);

                    _activeDitherBitDepth = 24;
                    ConfigureDspLocked(dsp, reloadFir: true);

                    _asioDriverName = null;

                    if (isAirPlaySelected)
                    {
                        var apDev = AudioDeviceRouter.ResolveAirPlayDevice(_selectedDeviceId)
                            ?? throw new InvalidOperationException("所选 AirPlay 2 设备当前离线或未在局域网发现，请确认音箱已开机并连接同一 Wi-Fi。");
                        TonewiseAirPlayOutput? ap = null;
                        try
                        {
                            ap = new TonewiseAirPlayOutput(apDev.Host, apDev.Port, apDev.Name, latencyMs: 250);
                            ISampleProvider apSource = gapless;
                            if (apSource.WaveFormat.Channels != 2)
                            {
                                var adapter = new ChannelCountSampleProvider(apSource, 2, _includeLfeInDownmix);
                                _activeChannelAdapter = adapter;
                                apSource = adapter;
                            }
                            if (apSource.WaveFormat.SampleRate != 44_100)
                            {
                                sharedResampler = new HighPrecisionResamplerProvider(apSource, 44_100, _resamplerPhaseMode);
                                apSource = sharedResampler;
                            }
                            if (!ReferenceEquals(apSource, gapless))
                            {
                                dsp.Dispose();
                                dsp = new DspSampleProvider(apSource);
                            }
                            _activeDitherBitDepth = 16;
                            ConfigureDspLocked(dsp, reloadFir: true);
                            var apFmt = new WaveFormat(44_100, 16, 2);
                            var apWaveProvider = new ZeroAllocPcmSampleToWaveProvider(dsp, apFmt, registerRenderThreadMmcss: false);
                            apWaveProvider.ConfigureDither(_tpdfDitherEnabled, _noiseShapingMode);
                            ap.Init(apWaveProvider);
                            player = ap;
                            activeWaveProvider = apWaveProvider;
                            activeAirPlay = ap;
                            activeAirPlayName = apDev.Name;
                            resolvedDeviceName = $"AirPlay: {apDev.Name}";
                            resolvedDeviceId = _selectedDeviceId;
                            ap = null;
                            airPlayOk = true;
                        }
                        catch
                        {
                            try { ap?.Dispose(); } catch { }
                            throw;
                        }
                    }
                    else if (isAsioSelected)
                    {
                        string driver = _selectedDeviceId![AudioDeviceRouter.AsioIdPrefix.Length..];
                        TonewiseAsioOutput? asio = null;
                        try
                        {
                            asio = new TonewiseAsioOutput(driver);
                            int inAsioRate = gapless.WaveFormat.SampleRate;
                            int targetAsioRate = inAsioRate;
                            if (!_isDsdSource && _upsamplingMode != UpsamplingMode.Off)
                            {
                                int upAsio = HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(
                                    inAsioRate,
                                    _upsamplingMode,
                                    rate => asio.IsSampleRateSupported(rate));
                                if (upAsio > inAsioRate) targetAsioRate = upAsio;
                            }
                            if (targetAsioRate == inAsioRate && !asio.IsSampleRateSupported(inAsioRate))
                            {
                                targetAsioRate = HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(
                                    inAsioRate,
                                    rate => asio.IsSampleRateSupported(rate));
                            }
                            if (targetAsioRate != inAsioRate)
                            {
                                exclusiveUpsampler = new HighPrecisionResamplerProvider(gapless, targetAsioRate, _resamplerPhaseMode);
                                dsp.Dispose();
                                dsp = new DspSampleProvider(exclusiveUpsampler);
                                _activeDitherBitDepth = 24;
                                ConfigureDspLocked(dsp, reloadFir: true);
                            }
                            var asioFloatFmt = WaveFormat.CreateIeeeFloatWaveFormat(dsp.WaveFormat.SampleRate, dsp.WaveFormat.Channels);
                            var asioWaveProvider = new ZeroAllocPcmSampleToWaveProvider(dsp, asioFloatFmt, registerRenderThreadMmcss: false);
                            asioWaveProvider.ConfigureDither(false, _noiseShapingMode);
                            asio.Init(asioWaveProvider);
                            player = asio;
                            activeWaveProvider = asioWaveProvider;
                            asio = null;
                            asioOk = true;
                            exclusiveOk = true;
                            _asioDriverName = driver;
                        }
                        catch (Exception asioEx)
                        {
                            _asioFallbackWarning = $"ASIO ({driver}) 初始化失败，已回退 WASAPI：{asioEx.Message}";
                            try { asio?.Dispose(); } catch { }
                            player?.Dispose();
                            player = null;
                            activeWaveProvider = null;
                            if (exclusiveUpsampler is not null)
                            {
                                exclusiveUpsampler = null;
                                dsp.Dispose();
                                dsp = new DspSampleProvider(gapless);
                                _activeDitherBitDepth = 24;
                                ConfigureDspLocked(dsp, reloadFir: true);
                            }
                        }
                    }

                    if (player is null)
                    {
                        if (device is null)
                        {
                            device = AudioDeviceRouter.ResolveDevice(_selectedDeviceId);
                            if (device is not null)
                            {
                                string? fallbackDevFriendly = null;
                                try { resolvedDeviceName = device.FriendlyName; } catch { }
                                try { fallbackDevFriendly = device.DeviceFriendlyName; } catch { }
                                try { resolvedDeviceId = device.ID; } catch { }
                                _isBluetoothRoute = AudioDeviceRouter.IsBluetoothEndpoint(resolvedDeviceId, resolvedDeviceName, fallbackDevFriendly);
                                AttachHardwareVolumeControllerLocked(device, out syncedExternalMuteOnOpen, out syncedExternalVolumeOnOpen, out var prevHwFallback);
                                replacedHwCtlToDispose ??= prevHwFallback;
                                ConfigureExtendedDspForCurrentStateLocked(dsp, _activeReplayGainDb);
                            }
                        }

                        int activeExclusiveLatencyMs = 60;
                        int activeExclusivePeriodMs = 30;
                        int activeSharedLatencyMs = 120;
                        int activeSharedPeriodMs = 10;
                        if (allowExclusive && device is not null && _preferExclusive)
                        {
                            int inExclRate = gapless.WaveFormat.SampleRate;
                            int inExclCh = gapless.WaveFormat.Channels;
                            bool SupportsExclusiveAt(int rate, int ch) =>
                                ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
                                    rate,
                                    ch,
                                    fmt => device.AudioClient?.IsFormatSupported(AudioClientShareMode.Exclusive, fmt) ?? false) is not null;
                            bool SupportsExclusiveRateAnyCh(int rate) =>
                                SupportsExclusiveAt(rate, inExclCh) || (inExclCh > 2 && SupportsExclusiveAt(rate, 2));

                            int targetExclusiveRate = inExclRate;
                            if (!_isDsdSource && _upsamplingMode != UpsamplingMode.Off)
                            {
                                int upRate = HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(
                                    inExclRate,
                                    _upsamplingMode,
                                    SupportsExclusiveRateAnyCh);
                                if (upRate > inExclRate) targetExclusiveRate = upRate;
                            }
                            if (targetExclusiveRate == inExclRate && !SupportsExclusiveRateAnyCh(inExclRate))
                            {
                                targetExclusiveRate = HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(
                                    inExclRate,
                                    SupportsExclusiveRateAnyCh);
                            }

                            ISampleProvider exclSource = gapless;
                            ChannelCountSampleProvider? exclChannelAdapter = null;
                            if (!SupportsExclusiveAt(targetExclusiveRate, inExclCh)
                                && inExclCh > 2
                                && SupportsExclusiveAt(targetExclusiveRate, 2))
                            {
                                exclChannelAdapter = new ChannelCountSampleProvider(exclSource, 2, _includeLfeInDownmix);
                                exclSource = exclChannelAdapter;
                            }
                            if (targetExclusiveRate != inExclRate)
                            {
                                exclusiveUpsampler = new HighPrecisionResamplerProvider(exclSource, targetExclusiveRate, _resamplerPhaseMode);
                                exclSource = exclusiveUpsampler;
                            }
                            if (!ReferenceEquals(exclSource, gapless))
                            {
                                dsp.Dispose();
                                dsp = new DspSampleProvider(exclSource);
                                _activeChannelAdapter = exclChannelAdapter;
                                _activeDitherBitDepth = 24;
                                ConfigureDspLocked(dsp, reloadFir: true);
                            }

                            var (exclEventLatencyMs, exclPollLatencyMs) = ResolveExclusiveLatencyMs(dsp.WaveFormat.SampleRate);
                            var (exclusiveProvider, ditherBitDepth) = ZeroAllocPcmSampleToWaveProvider.CreateExclusiveProvider(device, dsp, registerRenderThreadMmcss: false);
                            _activeDitherBitDepth = ditherBitDepth;
                            (exclusiveProvider as ZeroAllocPcmSampleToWaveProvider)?.ConfigureDither(_tpdfDitherEnabled, _noiseShapingMode);

                            if (exclusiveProvider is not null)
                            {
                                TonewiseWasapiOut? wasapi = null;
                                try
                                {
                                    wasapi = new TonewiseWasapiOut(device, AudioClientShareMode.Exclusive, true, exclEventLatencyMs);
                                    _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(wasapi);
                                    wasapi.Init(exclusiveProvider);
                                    activeExclusivePeriodMs = wasapi.SinglePullPeriodMs;
                                    activeExclusiveLatencyMs = wasapi.EffectiveDrainLatencyMs;
                                    player = wasapi;
                                    activeWaveProvider = exclusiveProvider as ZeroAllocPcmSampleToWaveProvider;
                                    wasapi = null;
                                    exclusiveOk = true;
                                }
                                catch
                                {
                                    try { wasapi?.Dispose(); } catch { }
                                    player?.Dispose();
                                    player = null;
                                    activeWaveProvider = null;
                                }

                                if (player is null)
                                {
                                    TonewiseWasapiOut? exclusiveFallback = null;
                                    try
                                    {
                                        exclusiveFallback = new TonewiseWasapiOut(device, AudioClientShareMode.Exclusive, false, exclPollLatencyMs);
                                        _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(exclusiveFallback);
                                        exclusiveFallback.Init(exclusiveProvider);
                                        activeExclusivePeriodMs = exclusiveFallback.SinglePullPeriodMs;
                                        activeExclusiveLatencyMs = exclusiveFallback.EffectiveDrainLatencyMs;
                                        player = exclusiveFallback;
                                        activeWaveProvider = exclusiveProvider as ZeroAllocPcmSampleToWaveProvider;
                                        exclusiveFallback = null;
                                        exclusiveOk = true;
                                    }
                                    catch
                                    {
                                        try { exclusiveFallback?.Dispose(); } catch { }
                                        player?.Dispose();
                                        player = null;
                                        activeWaveProvider = null;
                                    }
                                }
                            }

                            if (player is null)
                            {
                                if (exclusiveUpsampler is not null || _activeChannelAdapter is not null)
                                {
                                    exclusiveUpsampler = null;
                                    _activeChannelAdapter = null;
                                    dsp.Dispose();
                                    dsp = new DspSampleProvider(gapless);
                                    _activeDitherBitDepth = 24;
                                    ConfigureDspLocked(dsp, reloadFir: true);
                                }
                                else if (ditherBitDepth != 24)
                                {
                                    _activeDitherBitDepth = 24;
                                }
                            }
                        }

                        if (player is null)
                        {
                            int targetMixRate = 0;
                            int targetMixChannels = 0;
                            try
                            {
                                var mixFmt = device?.AudioClient?.MixFormat;
                                targetMixRate = mixFmt?.SampleRate ?? 0;
                                targetMixChannels = mixFmt?.Channels ?? 0;
                            }
                            catch
                            {
                                targetMixRate = 0;
                                targetMixChannels = 0;
                            }

                            ISampleProvider sharedInput;
                            if (targetMixRate >= 8000 && targetMixRate != gapless.WaveFormat.SampleRate)
                            {
                                sharedResampler = new HighPrecisionResamplerProvider(gapless, targetMixRate, _resamplerPhaseMode);
                                dsp.Dispose();
                                dsp = new DspSampleProvider(sharedResampler);
                                _activeDitherBitDepth = 24;
                                ConfigureDspLocked(dsp, reloadFir: true);
                                sharedInput = dsp;
                            }
                            else
                            {
                                sharedInput = dsp;
                            }
                            if (targetMixChannels > 0 && targetMixChannels != sharedInput.WaveFormat.Channels)
                            {
                                var adapter = new ChannelCountSampleProvider(sharedInput, targetMixChannels, _includeLfeInDownmix);
                                _activeChannelAdapter = adapter;
                                sharedInput = adapter;
                            }
                            else
                            {
                                _activeChannelAdapter = null;
                            }
                            var sharedWaveProvider = ZeroAllocPcmSampleToWaveProvider.CreateSharedFloatProvider(sharedInput, registerRenderThreadMmcss: false);
                            sharedWaveProvider.ConfigureDither(false, _noiseShapingMode);

                            TonewiseWasapiOut? shared = null;
                            try
                            {
                                device ??= AudioDeviceRouter.ResolveDevice(null);
                                var sharedDevice = device
                                    ?? throw new InvalidOperationException("No active WASAPI audio render endpoint found.");
                                shared = new TonewiseWasapiOut(sharedDevice, AudioClientShareMode.Shared, true, 120);
                                _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(shared);
                                shared.Init(sharedWaveProvider);
                                activeSharedPeriodMs = shared.SinglePullPeriodMs;
                                activeSharedLatencyMs = shared.EffectiveDrainLatencyMs;
                                player = shared;
                                activeWaveProvider = sharedWaveProvider;
                                shared = null;
                            }
                            catch
                            {
                                try { shared?.Dispose(); } catch { }
                                shared = null;
                                activeWaveProvider = null;
                            }

                            if (player is null)
                            {
                                try
                                {
                                    device ??= AudioDeviceRouter.ResolveDevice(null);
                                    var sharedDevice = device
                                        ?? throw new InvalidOperationException("No active WASAPI audio render endpoint found.");
                                    shared = new TonewiseWasapiOut(sharedDevice, AudioClientShareMode.Shared, false, 150);
                                    _ = WasapiMediaCategoryHelper.TryConfigureMediaCategory(shared);
                                    shared.Init(sharedWaveProvider);
                                    activeSharedPeriodMs = shared.SinglePullPeriodMs;
                                    activeSharedLatencyMs = shared.EffectiveDrainLatencyMs;
                                    player = shared;
                                    activeWaveProvider = sharedWaveProvider;
                                    shared = null;
                                }
                                catch
                                {
                                    try { shared?.Dispose(); } catch { }
                                    throw;
                                }
                            }
                        }
                        _outputPeriodMs = asioOk ? 20 : (exclusiveOk ? activeExclusivePeriodMs : activeSharedPeriodMs);
                        _outputDrainLatencyMs = asioOk ? 40 : (exclusiveOk ? activeExclusiveLatencyMs : activeSharedLatencyMs);
                        _outputLatencyMs = _outputDrainLatencyMs;
                    }
                    else
                    {
                        _outputPeriodMs = 20;
                        _outputDrainLatencyMs = 40;
                        _outputLatencyMs = 40;
                    }
                }

                resolvedApoStatus = (airPlayOk || asioOk || doPOk || exclusiveOk)
                    ? new ApoConflictStatus(false, null)
                    : SystemApoConflictDetector.CheckEndpointConflict(
                        resolvedDeviceId ?? _selectedDeviceId,
                        AudioOutputMode.WasapiShared);

                _isAirPlayActive = airPlayOk;
                _airPlayDeviceName = activeAirPlayName;
                _airPlayOutput = activeAirPlay;
                _isAsioActive = asioOk;
                _isDoPActive = doPOk;
                if (dsp is not null)
                {
                    dsp.IsBypassed = !doPOk && ShouldBypassDspLocked(exclusiveOk || airPlayOk);
                }

                if (player is null)
                {
                    throw new InvalidOperationException("No active audio output player was initialized.");
                }
                var capturedSource = sourceSamples;
                var capturedWaveStream = sourceWaveStream;
                var capturedGapless = gapless;
                var capturedDoP = doPProvider;
                var capturedDsp = dsp;
                var capturedPlayer = player;
                var capturedWaveProvider = activeWaveProvider;
                player.PlaybackStopped += (_, args) =>
                {
                    try
                    {
                        capturedWaveProvider?.RevertRenderThreadMmcssIfCurrentThread();
                        bool isActiveOutput;
                        bool finished = false;
                        bool raiseError = false;
                        string? errorMsg = null;
                        AudioPlaybackInterruption? interruption = null;
                        DetachedPlaybackHandles errorDetach = default;
                        DesktopSignalPathState? standbySnap = null;
                        lock (_engineLock)
                        {
                            isActiveOutput = ReferenceEquals(_output, capturedPlayer);
                            if (isActiveOutput)
                            {
                                if (args.Exception is null)
                                {
                                    try
                                    {
                                        finished = (capturedDsp?.ReachedEndOfStream ?? false)
                                            || (capturedDoP is not null
                                                ? (capturedDoP.ReachedEndOfStream
                                                   || (capturedDoP.TotalTime.TotalSeconds > 0
                                                       && capturedDoP.CurrentTime >= capturedDoP.TotalTime - TimeSpan.FromMilliseconds(500)))
                                                : (capturedGapless is not null
                                                    ? (capturedGapless.ReachedEndOfStream
                                                       || (capturedGapless.StagedNextPath is null
                                                           && capturedGapless.Duration.TotalSeconds > 0
                                                           && capturedGapless.Position >= capturedGapless.Duration - TimeSpan.FromMilliseconds(500)))
                                                    : (capturedWaveStream is { TotalTime.TotalSeconds: > 0 } ws
                                                        ? ws.CurrentTime >= ws.TotalTime - TimeSpan.FromMilliseconds(500)
                                                        : capturedSource is DsdStreamReader dsd
                                                          && dsd.TotalTime.TotalSeconds > 0
                                                          && dsd.CurrentTime >= dsd.TotalTime - TimeSpan.FromMilliseconds(500))));
                                    }
                                    catch
                                    {
                                        finished = (capturedDsp?.ReachedEndOfStream ?? false) || (capturedDoP?.ReachedEndOfStream ?? false);
                                    }
                                }

                                bool unexpectedStop = args.Exception is not null
                                    || (!finished && !_pausePending && !_pauseRequested && capturedPlayer.PlaybackState == PlaybackState.Stopped);

                                if (unexpectedStop)
                                {
                                    string interruptedPath = CurrentFilePath ?? "";
                                    TimeSpan interruptedPos = CapturePositionSafely(capturedGapless, capturedWaveStream, capturedSource);
                                    TimeSpan interruptedDur = CaptureDurationSafely(capturedGapless, capturedWaveStream, capturedSource);
                                    bool wasExclusive = CurrentSignalPath.IsExclusive;
                                    int hresult = (args.Exception as COMException)?.HResult ?? args.Exception?.HResult ?? 0;
                                    errorMsg = args.Exception?.Message ?? "音频输出流意外中断";
                                    interruption = new AudioPlaybackInterruption(
                                        interruptedPath,
                                        interruptedPos,
                                        interruptedDur,
                                        wasExclusive,
                                        hresult,
                                        errorMsg);
                                    errorDetach = DetachPlaybackHandlesLocked();
                                    standbySnap = ResetSignalPathToStandbyLocked();
                                    raiseError = true;
                                }
                            }
                        }
                        if (errorDetach.HasAny)
                        {
                            var handlesToDispose = errorDetach;
                            Task teardownTask = Task.Run(() => DisposeDetachedHandles(handlesToDispose));
                            lock (_engineLock)
                            {
                                _pendingErrorTeardown = teardownTask;
                            }
                        }
                        if (standbySnap is not null)
                        {
                            SignalPathChanged?.Invoke(standbySnap);
                        }
                        if (raiseError)
                        {
                            if (!string.IsNullOrWhiteSpace(interruption?.FilePath))
                            {
                                _powerGuard.ScheduleDeferredRelease(TimeSpan.FromSeconds(8));
                            }
                            else
                            {
                                _powerGuard.ReleaseImmediate();
                            }
                            if (interruption is not null)
                            {
                                PlaybackInterrupted?.Invoke(interruption);
                            }
                            PlaybackError?.Invoke(errorMsg ?? "Audio output device error");
                            return;
                        }
                        if (isActiveOutput && args.Exception is null && finished && Interlocked.CompareExchange(ref _playbackEndedSignaled, 1, 0) == 0)
                        {
                            _powerGuard.ScheduleDeferredRelease(TimeSpan.FromSeconds(5));
                            PlaybackEnded?.Invoke();
                        }
                    }
                    catch
                    {
                        // Guard audio callback thread against unhandled subscriber errors
                    }
                };

                if (doPOk && doPProvider is not null)
                {
                    if (initialPosition.HasValue && initialPosition.Value > TimeSpan.Zero && doPProvider.TotalTime.TotalSeconds > 0)
                    {
                        doPProvider.Seek(initialPosition.Value);
                    }
                    else if (initialSeekFraction > 0.0 && doPProvider.TotalTime.TotalSeconds > 0)
                    {
                        double frac = Math.Clamp(initialSeekFraction, 0.0, 0.999);
                        doPProvider.Seek(TimeSpan.FromSeconds(doPProvider.TotalTime.TotalSeconds * frac));
                    }
                }
                else if (gapless is not null)
                {
                    if (initialPosition.HasValue && initialPosition.Value > TimeSpan.Zero && gapless.Duration.TotalSeconds > 0)
                    {
                        double frac = Math.Clamp(initialPosition.Value.TotalSeconds / gapless.Duration.TotalSeconds, 0.0, 0.999);
                        gapless.Seek(frac);
                    }
                    else if (initialSeekFraction > 0.0)
                    {
                        gapless.Seek(Math.Clamp(initialSeekFraction, 0.0, 0.999));
                    }
                }

                _playSessionGen++;
                CurrentFilePath = filePath;
                Volatile.Write(ref _sourceWaveStream, sourceWaveStream);
                Volatile.Write(ref _sourceSamples, sourceSamples);
                _activeReadAhead = readAhead;
                Volatile.Write(ref _activeDoPProvider, doPProvider);
                _sharedResampler = sharedResampler;
                _exclusiveUpsampler = exclusiveUpsampler;
                Volatile.Write(ref _gapless, gapless);
                _sourceDisposable = sourceDisposable;
                _dsp = dsp;
                _device = device;
                _cachedDeviceName = resolvedDeviceName;
                _cachedDeviceId = resolvedDeviceId;
                _cachedApoStatus = resolvedApoStatus;
                _activeWaveProvider = activeWaveProvider;
                Volatile.Write(ref _output, player);

                signalSnapshotToNotify = UpdateSignalPathSnapshotLocked(exclusiveOk);

                // Route master volume to UAC2/endpoint hardware control if opted-in and supported
                bool pendingOpenUnmute = _explicitUnmutePendingForNextOpen;
                _explicitUnmutePendingForNextOpen = false;
                ApplyVolumeTargetLocked(
                    dsp,
                    allowUnmute: pendingOpenUnmute && !_isMuted,
                    writeHardwareVolume: pendingOpenUnmute && !_isMuted && !_isVolumeLockedAtUnity);

                // Inject silent DAC PLL/relay lock buffer when hardware sample rate or bit depth switches
                if ((exclusiveOk || asioOk) && _sampleRateResyncDelayMs > 0)
                {
                    int outSr = signalSnapshotToNotify.SampleRateHz;
                    int outBits = signalSnapshotToNotify.BitsPerSample;
                    if (_lastOutputSampleRateHz != outSr || _lastOutputBitsPerSample != outBits)
                    {
                        int silenceFrames = (int)Math.Round(outSr * (Math.Clamp(_sampleRateResyncDelayMs, 0, 500) / 1000.0));
                        dsp?.PrimeLeadingSilenceFrames(silenceFrames);
                        if (doPOk)
                        {
                            doPProvider?.BeginSilencePriming(_sampleRateResyncDelayMs);
                        }
                    }
                    _lastOutputSampleRateHz = outSr;
                    _lastOutputBitsPerSample = outBits;
                }
                else
                {
                    _lastOutputSampleRateHz = signalSnapshotToNotify.SampleRateHz;
                    _lastOutputBitsPerSample = signalSnapshotToNotify.BitsPerSample;
                }

                if (!startPaused)
                {
                    if (readAhead is not null)
                    {
                        int prewarmTargetMs = Math.Clamp(_outputLatencyMs + 50, 160, 260);
                        readAhead.PrewarmInitialBuffer(targetMs: prewarmTargetMs, maxWaitMs: 250);
                    }
                    _timerGuard ??= new HighResolutionTimerGuard();
                    // Preserve bit-exact sample 0 in Bit-Perfect bypass when starting from track beginning.
                    bool skipBitPerfectStartFade = (dsp?.IsBypassed ?? true)
                        && (!initialPosition.HasValue || initialPosition.Value <= TimeSpan.Zero)
                        && initialSeekFraction <= 0.0;
                    if (!skipBitPerfectStartFade)
                    {
                        dsp?.BeginTransportFadeIn(durationMs: 10.0, startFromZero: true);
                    }
                    player.Play();
                    shouldAcquirePower = true;
                }
                else
                {
                    dsp?.BeginTransportFadeIn(durationMs: 15.0, startFromZero: true);
                    shouldReleasePower = true;
                }
                PublishLockFreeSnapshotsLocked();
            }
            catch (Exception ex)
            {
                var failedHw = _hwVolumeController;
                _hwVolumeController = null;
                failedHandles = new DetachedPlaybackHandles(player, sourceDisposable, device, dsp, _timerGuard, failedHw);
                _timerGuard = null;
                CurrentFilePath = null;
                _gapless = null;
                _sourceWaveStream = null;
                _sourceSamples = null;
                _activeReadAhead = null;
                Volatile.Write(ref _activeDoPProvider, null);
                _sharedResampler = null;
                _exclusiveUpsampler = null;
                _sourceDisposable = null;
                _dsp = null;
                _activeChannelAdapter = null;
                _device = null;
                _cachedDeviceName = null;
                _cachedDeviceId = null;
                _cachedApoStatus = new(false, null);
                _activeWaveProvider = null;
                _output = null;
                _isAirPlayActive = false;
                _airPlayDeviceName = null;
                _airPlayOutput = null;
                _isAsioActive = false;
                _isDoPActive = false;
                _pausePending = false;
                _pauseRequested = false;
                shouldAcquirePower = false;
                shouldReleasePower = true;
                signalSnapshotToNotify = ResetSignalPathToStandbyLocked();
                PublishLockFreeSnapshotsLocked();
                capturedException = ExceptionDispatchInfo.Capture(ex);
            }
        }

        try { replacedHwCtlToDispose?.Dispose(); } catch { }
        if (failedHandles.HasAny)
        {
            DisposeDetachedHandles(failedHandles);
        }
        if (shouldAcquirePower)
        {
            _powerGuard.Acquire();
        }
        else if (shouldReleasePower)
        {
            _powerGuard.ReleaseImmediate();
        }
        if (syncedExternalMuteOnOpen.HasValue)
        {
            ExternalMuteChanged?.Invoke(syncedExternalMuteOnOpen.Value);
        }
        if (syncedExternalVolumeOnOpen.HasValue)
        {
            ExternalVolumeChanged?.Invoke(syncedExternalVolumeOnOpen.Value);
        }
        if (signalSnapshotToNotify is not null)
        {
            SignalPathChanged?.Invoke(signalSnapshotToNotify);
        }
        capturedException?.Throw();
    }

    public bool PreloadNextFile(string? nextFilePath, double nextReplayGainDb) =>
        PreloadNextFile(nextFilePath, nextReplayGainDb, null);

    public bool PreloadNextFile(string? nextFilePath, double nextReplayGainDb, GaplessDspTransition? dspTransition)
    {
        GaplessSampleProvider? activeGapless;
        bool currentIsDsd;
        lock (_engineLock)
        {
            if (_isDoPActive || _gapless is null || _output is null) return false;
            currentIsDsd = _isDsdSource;
            activeGapless = _gapless;
        }

        if (string.IsNullOrWhiteSpace(nextFilePath))
        {
            activeGapless.ClearStagedNext();
            return false;
        }

        var effectiveTransition = dspTransition ?? new GaplessDspTransition(nextReplayGainDb);
        if (string.Equals(activeGapless.StagedNextPath, nextFilePath, StringComparison.OrdinalIgnoreCase))
        {
            activeGapless.TryUpdateStagedTransition(nextFilePath, effectiveTransition);
            return true;
        }

        string ext = Path.GetExtension(nextFilePath).ToLowerInvariant();
        bool nextIsDsd = !CueSheetParser.TryParseVirtualPath(nextFilePath, out _)
            && ext is ".dsf" or ".dff" or ".iso";
        if (currentIsDsd != nextIsDsd)
        {
            activeGapless.ClearStagedNext();
            return false;
        }

        try
        {
            WaveStream? ws = null;
            ISampleProvider sp;
            IDisposable disp;
            if (nextIsDsd)
            {
                var dsd = new DsdStreamReader(ToExtendedPathIfLong(nextFilePath), _dsdLowPassCutoffKhz);
                sp = dsd;
                disp = dsd;
            }
            else
            {
                (ws, sp, disp) = OpenPcmSourceWithLongPathFallback(nextFilePath);
            }

            if (sp.WaveFormat.SampleRate != activeGapless.WaveFormat.SampleRate
                || sp.WaveFormat.Channels != activeGapless.WaveFormat.Channels)
            {
                disp.Dispose();
                return false;
            }

            if (effectiveTransition.HasProfileOverride && effectiveTransition.PrecomputedEffectivePreampDb is null)
            {
                double safeNextRg = double.IsFinite(effectiveTransition.ReplayGainDb)
                    ? Math.Clamp(effectiveTransition.ReplayGainDb, -48.0, 24.0)
                    : 0.0;
                double effectiveNextRg;
                lock (_engineLock)
                {
                    effectiveNextRg = ResolveEffectiveReplayGainDb(safeNextRg);
                }
                double precomputedPreamp = effectiveTransition.ComposedProfile is not null
                    ? effectiveTransition.ComposedProfile.ComputeEffectivePreampDb(effectiveNextRg, sp.WaveFormat.SampleRate)
                    : effectiveNextRg;
                double precomputedRms = DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(
                    effectiveTransition.ComposedProfile,
                    sp.WaveFormat.SampleRate);
                effectiveTransition = effectiveTransition with
                {
                    PrecomputedEffectivePreampDb = precomputedPreamp,
                    PrecomputedRmsShiftDb = precomputedRms,
                };
            }

            var nextReadAhead = new DecodeReadAheadSampleProvider(ws, sp, disp);
            nextReadAhead.PrewarmInitialBuffer(targetMs: 140, maxWaitMs: 200);
            lock (_engineLock)
            {
                if (!ReferenceEquals(_gapless, activeGapless))
                {
                    nextReadAhead.Dispose();
                    return false;
                }
                return activeGapless.TryStageNext(nextFilePath, ws, nextReadAhead, nextReadAhead, effectiveTransition);
            }
        }
        catch
        {
            return false;
        }
    }

    public void ClearPreloadedNext()
    {
        lock (_engineLock)
        {
            _gapless?.ClearStagedNext();
        }
    }

    public IDisposable SuspendIfPlayingFile(IEnumerable<string> targetFullPaths)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in targetFullPaths)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                try { targets.Add(Path.GetFullPath(p)); } catch { targets.Add(p); }
            }
        }
        if (targets.Count == 0) return NoopDisposable.Instance;

        DetachedPlaybackHandles detached;
        string savedPath;
        TimeSpan savedPos = TimeSpan.Zero;
        bool wasPlaying;
        long suspendGen;
        lock (_engineLock)
        {
            _gapless?.ClearStagedNextIfMatching(targets);
            if (string.IsNullOrWhiteSpace(CurrentFilePath))
                return NoopDisposable.Instance;

            string activeFull;
            try { activeFull = Path.GetFullPath(CurrentFilePath); } catch { activeFull = CurrentFilePath; }
            if (!targets.Contains(activeFull))
                return NoopDisposable.Instance;

            try
            {
                savedPos = _gapless is not null
                    ? _gapless.Position
                    : _sourceSamples switch
                    {
                        AudioFileReader afr => afr.CurrentTime,
                        DsdStreamReader dsd => dsd.CurrentTime,
                        _ => TimeSpan.Zero,
                    };
            }
            catch { }

            wasPlaying = IsPlaying;
            savedPath = CurrentFilePath;
            suspendGen = _playSessionGen;
            detached = DetachPlaybackHandlesLocked();
        }
        DisposeDetachedHandles(detached);
        return new ResumePlaybackToken(this, savedPath, savedPos, wasPlaying, suspendGen);
    }

    private void ResumeSuspendedPlayback(string filePath, TimeSpan position, bool shouldPlay, long expectedSessionGen)
    {
        try
        {
            lock (_engineLock)
            {
                if (_playSessionGen != expectedSessionGen) return;
            }
            string probePath = ToExtendedPathIfLong(filePath);
            if (!File.Exists(filePath) && !File.Exists(probePath)) return;
            PlayFile(filePath, startPaused: !shouldPlay, initialPosition: position);
        }
        catch
        {
            // Do not crash on resume token Dispose if audio file became temporarily unavailable
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ResumePlaybackToken(TonewiseAudioEngine engine, string path, TimeSpan pos, bool play, long expectedSessionGen) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                engine.ResumeSuspendedPlayback(path, pos, play, expectedSessionGen);
            }
        }
    }

    private DesktopSignalPathState? ApplyVolumeAndIso226Locked(bool writeHardwareVolume = false)
    {
        UpdateBypassSnapshotLocked();
        if (_dsp is null) return null;
        _dsp.ConfigureIso226(_iso226Enabled, _iso226RefSplDb, _volumeAttenuationDb);
        ApplyVolumeTargetLocked(_dsp, allowUnmute: false, writeHardwareVolume: writeHardwareVolume);
        _dsp.IsBypassed = !_isDoPActive && ShouldBypassDspLocked(CurrentSignalPath.IsExclusive);
        return UpdateSignalPathSnapshotLocked(CurrentSignalPath.IsExclusive);
    }

    private DesktopSignalPathState? ApplyRuntimeDspConfigLocked(bool reloadFir = false, bool allowUnmute = false, bool writeHardwareVolume = false)
    {
        UpdateBypassSnapshotLocked();
        _activeWaveProvider?.ConfigureDither(_tpdfDitherEnabled, _noiseShapingMode);
        if (_dsp is null) return null;
        ConfigureDspLocked(_dsp, reloadFir, allowUnmute, writeHardwareVolume);
        _dsp.IsBypassed = ShouldBypassDspLocked(CurrentSignalPath.IsExclusive);
        return UpdateSignalPathSnapshotLocked(CurrentSignalPath.IsExclusive);
    }

    private static bool HasNonIdentityFilter(BiquadSpec f) =>
        Math.Abs(f.GainDb) > 1e-4 || f.Kind is BiquadKind.LowPass or BiquadKind.HighPass or BiquadKind.Notch;

    private void AttachHardwareVolumeControllerLocked(
        MMDevice device,
        out bool? syncedExternalMute,
        out double? syncedExternalVolume,
        out HardwareEndpointVolumeController? previousToDispose)
    {
        var ctl = new HardwareEndpointVolumeController(device);
        AttachHardwareVolumeControllerCoreLocked(ctl, out syncedExternalMute, out syncedExternalVolume, out previousToDispose);
    }

    internal void AttachHardwareVolumeControllerForTesting(
        HardwareEndpointVolumeController ctl,
        out bool? syncedExternalMute,
        out double? syncedExternalVolume)
    {
        HardwareEndpointVolumeController? prev;
        lock (_engineLock)
        {
            AttachHardwareVolumeControllerCoreLocked(ctl, out syncedExternalMute, out syncedExternalVolume, out prev);
        }
        prev?.Dispose();
    }

    internal void ApplyVolumeTargetForTesting(DspSampleProvider dsp, bool allowUnmute = false, bool writeHardwareVolume = false)
    {
        lock (_engineLock)
        {
            ApplyVolumeTargetLocked(dsp, allowUnmute, writeHardwareVolume);
        }
    }

    internal void SetDspForTesting(DspSampleProvider? dsp)
    {
        lock (_engineLock)
        {
            _dsp = dsp;
        }
    }

    private void AttachHardwareVolumeControllerCoreLocked(
        HardwareEndpointVolumeController ctl,
        out bool? syncedExternalMute,
        out double? syncedExternalVolume,
        out HardwareEndpointVolumeController? previousToDispose)
    {
        syncedExternalMute = null;
        syncedExternalVolume = null;
        previousToDispose = _hwVolumeController;
        _hwVolumeController = ctl;
        if (!ctl.IsSupported && !ctl.IsMuteSupported) return;

        if (_useHardwareEndpointVolume
            && ctl.IsMuteSupported
            && ctl.TryGetMute(out bool initialOsMuted))
        {
            if (_explicitUnmutePendingForNextOpen && !_isMuted && initialOsMuted)
            {
                // User explicitly clicked unmute during the async open window; preserve their explicit unmute intent.
            }
            else if (initialOsMuted != _isMuted)
            {
                _isMuted = initialOsMuted;
                syncedExternalMute = initialOsMuted;
            }
        }

        if (_useHardwareEndpointVolume
            && ctl.IsSupported
            && !_isVolumeLockedAtUnity
            && ctl.TryGetAttenuationDb(out double initialOsAttenDb)
            && Math.Abs(_volumeAttenuationDb - initialOsAttenDb) > 0.05)
        {
            _volumeAttenuationDb = initialOsAttenDb;
            syncedExternalVolume = initialOsAttenDb;
        }

        ctl.ExternalVolumeOrMuteChanged += (osMuted, osMasterDb) =>
        {
            DesktopSignalPathState? changedSnap = null;
            bool notifyMute = false;
            bool notifyVolume = false;
            double osAttenDb = 0.0;
            lock (_engineLock)
            {
                if (!ReferenceEquals(_hwVolumeController, ctl) || !_useHardwareEndpointVolume) return;
                if (_isMuted != osMuted)
                {
                    _isMuted = osMuted;
                    notifyMute = true;
                }
                if (ctl.IsSupported)
                {
                    osAttenDb = ctl.ConvertMasterDbToAttenuationDb(osMasterDb);
                    if (!_isVolumeLockedAtUnity && Math.Abs(_volumeAttenuationDb - osAttenDb) > 0.05)
                    {
                        _volumeAttenuationDb = osAttenDb;
                        notifyVolume = true;
                    }
                }
                if (notifyMute || notifyVolume)
                {
                    UpdateBypassSnapshotLocked();
                    if (_dsp is not null)
                    {
                        if (ctl.IsSupported && !_isAsioActive)
                        {
                            _dsp.ConfigureHardwareVolumeAttenuation(osAttenDb);
                            _dsp.ConfigureIso226(_iso226Enabled, _iso226RefSplDb, osAttenDb);
                            _dsp.ConfigureMasterVolume(0.0, muted: _isMuted || osAttenDb <= -79.5);
                        }
                        else
                        {
                            ApplyVolumeTargetLocked(_dsp, allowUnmute: false, writeHardwareVolume: false);
                        }
                        _dsp.IsBypassed = !_isDoPActive && ShouldBypassDspLocked(CurrentSignalPath.IsExclusive);
                        changedSnap = UpdateSignalPathSnapshotLocked(CurrentSignalPath.IsExclusive);
                    }
                }
            }
            if (notifyMute) ExternalMuteChanged?.Invoke(osMuted);
            if (notifyVolume) ExternalVolumeChanged?.Invoke(osAttenDb);
            if (changedSnap is not null) SignalPathChanged?.Invoke(changedSnap);
        };
    }

    private void ApplyVolumeTargetLocked(DspSampleProvider? dsp, bool allowUnmute = false, bool writeHardwareVolume = false)
    {
        if (dsp is null) return;
        if (_isAirPlayActive && _airPlayOutput is { } ap)
        {
            if (_useHardwareEndpointVolume)
            {
                if (!writeHardwareVolume && !_isMuted && _volumeAttenuationDb >= -0.05)
                {
                    // Avoid blasting 0 dB (100% speaker volume) on initial connect before user moves the slider.
                    dsp.ConfigureHardwareVolumeAttenuation(0.0);
                    dsp.ConfigureMasterVolume(0.0, muted: false);
                }
                else if (ap.TrySetVolumeDb(_volumeAttenuationDb, _isMuted))
                {
                    dsp.ConfigureHardwareVolumeAttenuation(_volumeAttenuationDb);
                    dsp.ConfigureMasterVolume(0.0, muted: _isMuted || _volumeAttenuationDb <= -79.5);
                }
                else
                {
                    dsp.ConfigureHardwareVolumeAttenuation(0.0);
                    dsp.ConfigureMasterVolume(_volumeAttenuationDb, _isMuted);
                }
            }
            else
            {
                _ = ap.TrySetVolumeDb(0.0, muted: false);
                dsp.ConfigureHardwareVolumeAttenuation(0.0);
                dsp.ConfigureMasterVolume(_volumeAttenuationDb, _isMuted);
            }
            return;
        }
        bool useHw = _useHardwareEndpointVolume && !_isAsioActive && _hwVolumeController is { IsSupported: true };
        if (useHw)
        {
            if (writeHardwareVolume && !_isVolumeLockedAtUnity)
            {
                if (_hwVolumeController!.TrySetMasterVolumeDb(_volumeAttenuationDb, _isMuted, out _, allowUnmute))
                {
                    dsp.ConfigureHardwareVolumeAttenuation(_volumeAttenuationDb);
                    dsp.ConfigureMasterVolume(0.0, muted: _isMuted || _volumeAttenuationDb <= -79.5);
                }
                else
                {
                    dsp.ConfigureHardwareVolumeAttenuation(0.0);
                    dsp.ConfigureMasterVolume(_volumeAttenuationDb, _isMuted);
                }
            }
            else
            {
                double liveHwDb = _hwVolumeController!.TryGetAttenuationDb(out double osAttenDb)
                    ? osAttenDb
                    : _volumeAttenuationDb;
                dsp.ConfigureHardwareVolumeAttenuation(liveHwDb);
                dsp.ConfigureMasterVolume(0.0, muted: _isMuted || liveHwDb <= -79.5);
            }
        }
        else
        {
            dsp.ConfigureHardwareVolumeAttenuation(0.0);
            dsp.ConfigureMasterVolume(_volumeAttenuationDb, _isMuted);
        }
    }

    private void UpdateBypassSnapshotLocked()
    {
        bool useHw = (_isAirPlayActive && _airPlayOutput is not null && _useHardwareEndpointVolume)
            || (_useHardwareEndpointVolume && !_isAsioActive && _hwVolumeController is { IsSupported: true });
        bool hasAlwaysOnPro = Math.Abs(_extendedDsp.HeadroomDb) > 1e-4
            || _extendedDsp.LeftDelayUs > 0.1
            || _extendedDsp.RightDelayUs > 0.1
            || _extendedDsp.NightDrcStrength > 0;
        _bypassSnapshot = new BypassSnapshot(
            HasEq: _activeProfile is not null && _activeProfile.Filters.Any(HasNonIdentityFilter),
            ProfilePreampDb: _activeProfile?.PreampDb ?? 0.0,
            HasIso: _iso226Enabled && _volumeAttenuationDb < -0.5,
            HasVolume: !useHw && (_isMuted || _volumeAttenuationDb < -0.05 || _sleepFadeLinear < 0.9999),
            HasFir: _hasFirWavFile || (_firLeftIr is not null && _firRightIr is not null),
            HasExtended: (_extendedDsp.Enabled && _extendedDsp.HasNonIdentityProcessing()) || hasAlwaysOnPro);
    }

    private void ConfigureExtendedDspForCurrentStateLocked(DspSampleProvider dsp, double replayGainDb)
    {
        bool extActive = _extendedDsp.Enabled;
        bool firLoaded = _hasFirWavFile || (_firLeftIr is not null && _firRightIr is not null);
        bool hasEq = _activeProfile is not null && _activeProfile.Filters.Any(HasNonIdentityFilter);
        bool hasIso = _iso226Enabled && _volumeAttenuationDb < -0.5;
        double effectiveRgDb = ResolveEffectiveReplayGainDb(replayGainDb);
        bool hasBoostOrGain = Math.Abs(effectiveRgDb) > 1e-4 || Math.Abs(_activeProfile?.PreampDb ?? 0.0) > 1e-4;
        double effectiveCeilingDb = ComputeEffectiveLimiterCeilingDb(_extendedDsp.LimiterCeilingDb, _isBluetoothRoute);
        _effectiveLimiterCeilingDb = effectiveCeilingDb;
        dsp.ConfigureExtendedDsp(
            gainMatchedBypass: extActive && _extendedDsp.GainMatchedBypass,
            rmsShiftDbOverride: null,
            crossfeedEnabled: extActive && _extendedDsp.CrossfeedEnabled,
            crossfeedCutoffHz: _extendedDsp.CrossfeedCutoffHz,
            crossfeedFeedDb: _extendedDsp.CrossfeedFeedDb,
            crossfeedDelayMs: _extendedDsp.CrossfeedDelayMs,
            balanceDb: extActive ? _extendedDsp.BalanceDb : 0.0,
            monoFold: extActive && _extendedDsp.MonoFold,
            limiterEnabled: _extendedDsp.LimiterEnabled && (extActive || hasEq || firLoaded || hasIso || hasBoostOrGain || Math.Abs(_extendedDsp.HeadroomDb) > 1e-4 || _extendedDsp.NightDrcStrength > 0),
            limiterCeilingDb: effectiveCeilingDb,
            headroomDb: _extendedDsp.HeadroomDb,
            leftDelayUs: _extendedDsp.LeftDelayUs,
            rightDelayUs: _extendedDsp.RightDelayUs,
            crossfeedModel: _extendedDsp.CrossfeedModel,
            nightDrcStrength: _extendedDsp.NightDrcStrength);
    }

    private void ConfigureDspLocked(DspSampleProvider dsp, bool reloadFir, bool allowUnmute = false, bool writeHardwareVolume = false)
    {
        UpdateBypassSnapshotLocked();
        double effectiveRgDb = ResolveEffectiveReplayGainDb(_activeReplayGainDb);
        dsp.Configure(_activeProfile, effectiveRgDb);
        dsp.ConfigureIso226(_iso226Enabled, _iso226RefSplDb, _volumeAttenuationDb);
        ApplyVolumeTargetLocked(dsp, allowUnmute, writeHardwareVolume);
        dsp.SetSleepFadeLinear(_sleepFadeLinear);
        // Final-stage TPDF + Noise Shaping is applied on double samples inside ZeroAllocPcmSampleToWaveProvider
        // immediately before integer quantization so Float32/Shared/ASIO never double-dither.
        dsp.ConfigureDither(false, 24, _noiseShapingMode);
        _activeWaveProvider?.ConfigureDither(_tpdfDitherEnabled, _noiseShapingMode);
        ConfigureExtendedDspForCurrentStateLocked(dsp, _activeReplayGainDb);
        if (reloadFir)
        {
            bool wavExists = !string.IsNullOrWhiteSpace(_firWavPath) && File.Exists(_firWavPath);
            _hasFirWavFile = wavExists;
            if (wavExists)
            {
                dsp.ConfigureFirFromWav(_firWavPath!, _firDryWetMix);
            }
            else if (_firLeftIr is not null && _firRightIr is not null)
            {
                dsp.ConfigureFirImpulse(_firLeftIr, _firRightIr, _firDryWetMix, _firLabel);
            }
            else
            {
                dsp.ConfigureFirImpulse(null, null);
            }
            UpdateBypassSnapshotLocked();
        }
        else
        {
            dsp.SetFirDryWetMix(_firDryWetMix);
        }
    }

    private static bool ShouldBypassDspFromSnapshot(BypassSnapshot snapshot, bool exclusiveOk, bool isDsd, double replayGainDb)
    {
        if (!exclusiveOk || isDsd) return false;
        bool hasPreampOrRg = Math.Abs(snapshot.ProfilePreampDb) >= 1e-6 || Math.Abs(replayGainDb) >= 1e-6;
        return !snapshot.HasEq && !hasPreampOrRg && !snapshot.HasIso && !snapshot.HasFir && !snapshot.HasVolume && !snapshot.HasExtended;
    }

    private bool ShouldBypassDspLocked(bool exclusiveOk) =>
        ShouldBypassDspFromSnapshot(_bypassSnapshot, exclusiveOk, _isDsdSource, ResolveEffectiveReplayGainDb(_activeReplayGainDb));

    public void TogglePlayPause()
    {
        bool acquirePower = false;
        bool releasePower = false;
        IWavePlayer? outputToPlay = null;
        lock (_engineLock)
        {
            if (_output is null) return;
            if (!_pausePending && _output.PlaybackState == PlaybackState.Playing)
            {
                BeginSmoothPauseLocked();
                releasePower = true;
            }
            else
            {
                outputToPlay = PrepareResumeFromPauseLocked();
                acquirePower = true;
            }
        }
        if (outputToPlay is not null)
        {
            try
            {
                if (outputToPlay.PlaybackState != PlaybackState.Playing)
                {
                    outputToPlay.Play();
                }
            }
            catch
            {
                // Ignore transient device resume failures during teardown
            }
        }
        if (releasePower) _powerGuard.ReleaseImmediate();
        else if (acquirePower) _powerGuard.Acquire();
    }

    public void Pause()
    {
        bool releasePower = false;
        lock (_engineLock)
        {
            if (_output is not null && !_pausePending && _output.PlaybackState == PlaybackState.Playing)
            {
                BeginSmoothPauseLocked();
                releasePower = true;
            }
        }
        if (releasePower) _powerGuard.ReleaseImmediate();
    }

    private void BeginSmoothPauseLocked()
    {
        if (_output is null || _pausePending || _output.PlaybackState != PlaybackState.Playing)
        {
            return;
        }

        _pauseRequested = true;
        _pausePending = true;
        long gen = Interlocked.Increment(ref _transportOpGen);
        IWavePlayer capturedOutput = _output;
        DspSampleProvider? capturedDsp = _dsp;
        DoPStreamProvider? capturedDoP = _activeDoPProvider;
        int sampleRate = Math.Max(capturedDsp?.WaveFormat.SampleRate ?? capturedDoP?.WaveFormat.SampleRate ?? 48000, 8000);
        int drainMs = Math.Clamp(_outputDrainLatencyMs, 40, 260);
        int periodMs = Math.Clamp(_outputPeriodMs, 10, 150);
        int requiredSilenceFrames = (int)Math.Ceiling(sampleRate * ((drainMs + periodMs) / 1000.0));
        int maxWaitMs = Math.Clamp(drainMs + periodMs + 50, 90, 360);

        capturedDsp?.BeginTransportFadeOut(durationMs: 15.0);
        capturedDoP?.BeginPauseFadeOut();

        _ = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (Volatile.Read(ref _transportOpGen) != gen)
                {
                    return;
                }
                bool dspDrained = capturedDsp is null || capturedDsp.HasDrainedPauseSilence(requiredSilenceFrames);
                bool dopDrained = capturedDoP is null || capturedDoP.HasDrainedPauseSilence(requiredSilenceFrames);
                if (dspDrained && dopDrained)
                {
                    break;
                }
                Thread.Sleep(5);
            }

            bool shouldPause = false;
            lock (_engineLock)
            {
                if (Volatile.Read(ref _transportOpGen) == gen && ReferenceEquals(_output, capturedOutput))
                {
                    shouldPause = capturedOutput.PlaybackState == PlaybackState.Playing;
                }
            }
            if (shouldPause)
            {
                try
                {
                    // Invoke Pause() outside _engineLock to prevent AB-BA deadlock with gapless onTransitionSync / ASIO STA.
                    capturedOutput.Pause();
                }
                catch
                {
                    // Ignore device pause transient during teardown
                }
            }
            lock (_engineLock)
            {
                if (Volatile.Read(ref _transportOpGen) == gen && ReferenceEquals(_output, capturedOutput))
                {
                    Interlocked.Exchange(ref _timerGuard, null)?.Dispose();
                    _pausePending = false;
                }
            }
        });
    }

    private IWavePlayer? PrepareResumeFromPauseLocked()
    {
        if (_output is null) return null;
        Interlocked.Increment(ref _transportOpGen);
        _pauseRequested = false;
        _timerGuard ??= new HighResolutionTimerGuard();

        if (_pausePending)
        {
            _pausePending = false;
            _dsp?.BeginTransportFadeIn(durationMs: 15.0, startFromZero: false);
            _activeDoPProvider?.ResetTransportFadeFull();
            return _output.PlaybackState != PlaybackState.Playing ? _output : null;
        }
        // Clear stale FIR/Crossfeed/Limiter tails before resuming from paused silence
        if (_output.PlaybackState != PlaybackState.Playing)
        {
            _dsp?.ResetFilterStatesAndBeginFadeIn(durationMs: 15.0, startFromZero: true);
            _activeDoPProvider?.ResetTransportFadeFull();
            return _output;
        }
        return null;
    }

    public bool ConsumePendingNaturalEnd()
    {
        lock (_engineLock)
        {
            if ((_dsp?.ReachedEndOfStream == true || _gapless?.ReachedEndOfStream == true || _activeDoPProvider?.ReachedEndOfStream == true) && !IsPlaying)
            {
                return Interlocked.CompareExchange(ref _playbackEndedSignaled, 1, 0) == 0;
            }
            return false;
        }
    }

    public void Seek(double fraction)
    {
        if (!double.IsFinite(fraction)) return;

        DspSampleProvider? fadingDsp = null;
        DoPStreamProvider? fadingDoP = null;
        int fadeWaitMs = 0;
        int requiredFadeFrames = 0;
        lock (_engineLock)
        {
            if (_output is not null && !_pausePending && _output.PlaybackState == PlaybackState.Playing)
            {
                if (_dsp is not null)
                {
                    fadingDsp = _dsp;
                    int sr = Math.Max(_dsp.WaveFormat.SampleRate, 8000);
                    int periodMs = Math.Clamp(_outputPeriodMs, 10, 150);
                    requiredFadeFrames = Math.Max(1, sr * 4 / 1000);
                    fadeWaitMs = Math.Clamp(periodMs * 2 + 25, 45, 220);
                    _dsp.BeginTransportFadeOut(durationMs: 6.0);
                }
                else if (_activeDoPProvider is not null)
                {
                    fadingDoP = _activeDoPProvider;
                    int sr = Math.Max(_activeDoPProvider.WaveFormat.SampleRate, 8000);
                    int periodMs = Math.Clamp(_outputPeriodMs, 10, 150);
                    requiredFadeFrames = Math.Max(1, sr * 4 / 1000);
                    fadeWaitMs = Math.Clamp(periodMs * 2 + 25, 45, 220);
                    _activeDoPProvider.BeginPauseFadeOut();
                }
            }
        }
        if (fadingDsp is not null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < fadeWaitMs && !fadingDsp.HasDrainedPauseSilence(requiredFadeFrames))
            {
                Thread.Sleep(2);
            }
        }
        else if (fadingDoP is not null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < fadeWaitMs && !fadingDoP.HasDrainedPauseSilence(requiredFadeFrames))
            {
                Thread.Sleep(2);
            }
        }

        lock (_engineLock)
        {
            bool resumeFadeIn = !_pausePending && _output?.PlaybackState == PlaybackState.Playing;
            if (resumeFadeIn)
            {
                _dsp?.BeginSeekSilenceHold();
            }
            try
            {
                _dsp?.ResetEndOfStream();
                Interlocked.Exchange(ref _playbackEndedSignaled, 0);
                double clamped = Math.Clamp(fraction, 0.0, 1.0);
                if (_activeDoPProvider is not null)
                {
                    var total = _activeDoPProvider.TotalTime;
                    if (total.TotalSeconds > 0)
                    {
                        _activeDoPProvider.Seek(TimeSpan.FromSeconds(total.TotalSeconds * clamped));
                    }
                    _activeDoPProvider.ResetTransportFadeFull();
                }
                else if (_gapless is not null)
                {
                    _gapless.Seek(clamped);
                }
                else if (_sourceWaveStream is not null && _sourceWaveStream.TotalTime.TotalSeconds > 0)
                {
                    _sourceWaveStream.CurrentTime = TimeSpan.FromSeconds(_sourceWaveStream.TotalTime.TotalSeconds * clamped);
                }
                else if (_sourceSamples is DsdStreamReader dsd)
                {
                    dsd.SeekFraction(clamped);
                }
                var readAhead = _gapless?.CurrentReadAhead ?? _activeReadAhead;
                readAhead?.PrewarmInitialBuffer(targetMs: 80, maxWaitMs: 120);
                _sharedResampler?.Reset();
                _exclusiveUpsampler?.Reset();
                _activeChannelAdapter?.Reset();
                _activeWaveProvider?.ResetDither();
                _airPlayOutput?.Flush();
            }
            finally
            {
                if (resumeFadeIn)
                {
                    _dsp?.ResetFilterStatesAndBeginFadeIn(durationMs: 10.0, startFromZero: true);
                }
                else
                {
                    _dsp?.ResetFilterStates();
                }
            }
        }
    }

    private void PublishLockFreeSnapshotsLocked()
    {
        var resampler = _sharedResampler ?? _exclusiveUpsampler;
        int inputRate = _sourceSamples?.WaveFormat.SampleRate ?? 0;
        int outputRate = resampler?.WaveFormat.SampleRate
            ?? _output?.OutputWaveFormat?.SampleRate
            ?? inputRate;
        _healthTargets = new HealthTargetsSnapshot(
            _activeReadAhead,
            _gapless,
            _dsp,
            _activeWaveProvider,
            resampler,
            inputRate,
            outputRate);
        _isHardwareVolumeSupportedSnapshot = (_isAirPlayActive && _airPlayOutput is not null)
            || (!_isAsioActive && _hwVolumeController is { IsSupported: true });
    }

    public long TruePeakClipCount => _healthTargets.Dsp?.TruePeakClipCount ?? 0;

    public AudioHealthTelemetry GetHealthTelemetry()
    {
        var snap = _healthTargets;
        var readAhead = snap.Gapless?.CurrentReadAhead ?? snap.ReadAhead;
        var dsp = snap.Dsp;
        var waveProvider = snap.WaveProvider;
        return new AudioHealthTelemetry(
            UnderrunCount: readAhead?.UnderrunCount ?? 0,
            BufferedMs: readAhead?.BufferedMs ?? 0,
            BufferFillRatio: readAhead?.BufferFillRatio ?? 0.0,
            PeakTruePeakDb: dsp?.ReadAndResetPeakTruePeakDb() ?? -120.0,
            IsHighPrecisionResampling: snap.Resampler is not null,
            InputSampleRateHz: snap.InputRate,
            OutputSampleRateHz: snap.OutputRate,
            IsProAudioMmcssActive: readAhead?.IsProAudioMmcssActive ?? false,
            IsTruePeakLimiterActive: dsp is not null && !dsp.IsBypassed && dsp.IsLimiterActive,
            IsNoiseShapingActive: waveProvider?.IsNoiseShapingActive ?? false,
            TruePeakClipCount: dsp?.TruePeakClipCount ?? 0);
    }

    public void Stop()
    {
        // Smooth fade-out and full DMA buffer drain before detaching active playback so Stop() never clicks hardware DMA.
        DrainActiveFadeOutBeforeTeardown();

        DetachedPlaybackHandles detached;
        Task? pendingTeardown;
        DesktopSignalPathState standby;
        lock (_engineLock)
        {
            _playSessionGen++;
            if (_isDoPActive
                && _savedPreDopHardwareDb is float restoreOnStopDb)
            {
                if (string.Equals(_cachedDeviceId, _savedPreDopDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    if (_useHardwareEndpointVolume && _savedPreDopLogicalAttenDb is double restoreStopLogicalDb)
                    {
                        _volumeAttenuationDb = restoreStopLogicalDb;
                        _hwVolumeController?.TrySetMasterVolumeDb(restoreStopLogicalDb, _isMuted, out _, allowUnmute: false);
                    }
                    else
                    {
                        _hwVolumeController?.TrySetMasterVolumeDb(restoreOnStopDb, _isMuted, out _, allowUnmute: false);
                    }
                }
            }
            _savedPreDopHardwareDb = null;
            _savedPreDopLogicalAttenDb = null;
            _savedPreDopDeviceId = null;
            detached = DetachPlaybackHandlesLocked();
            pendingTeardown = _pendingErrorTeardown;
            _pendingErrorTeardown = null;
            standby = ResetSignalPathToStandbyLocked();
            PublishLockFreeSnapshotsLocked();
        }
        DisposeDetachedHandles(detached);
        if (pendingTeardown is not null)
        {
            try { pendingTeardown.Wait(500); } catch { }
        }
        _powerGuard.ReleaseImmediate();
        SignalPathChanged?.Invoke(standby);
    }

    private void DrainActiveFadeOutBeforeTeardown()
    {
        DspSampleProvider? fadingDsp = null;
        DoPStreamProvider? fadingDoP = null;
        int fadeWaitMs = 0;
        int requiredFadeSilenceFrames = 0;
        lock (_engineLock)
        {
            if (_output is not null && !_pausePending && _output.PlaybackState == PlaybackState.Playing)
            {
                if (_dsp is not null)
                {
                    fadingDsp = _dsp;
                    int sr = Math.Max(_dsp.WaveFormat.SampleRate, 8000);
                    int drainMs = Math.Clamp(_outputDrainLatencyMs, 40, 260);
                    int periodMs = Math.Clamp(_outputPeriodMs, 10, 150);
                    requiredFadeSilenceFrames = (int)Math.Ceiling(sr * (drainMs / 1000.0));
                    fadeWaitMs = Math.Clamp(drainMs + periodMs + 50, 90, 360);
                    _dsp.BeginTransportFadeOut(durationMs: 10.0);
                }
                else if (_activeDoPProvider is not null)
                {
                    fadingDoP = _activeDoPProvider;
                    int sr = Math.Max(_activeDoPProvider.WaveFormat.SampleRate, 8000);
                    int drainMs = Math.Clamp(_outputDrainLatencyMs, 40, 260);
                    int periodMs = Math.Clamp(_outputPeriodMs, 10, 150);
                    requiredFadeSilenceFrames = (int)Math.Ceiling(sr * (drainMs / 1000.0));
                    fadeWaitMs = Math.Clamp(drainMs + periodMs + 50, 90, 360);
                    _activeDoPProvider.BeginPauseFadeOut();
                }
            }
        }
        if (fadingDsp is not null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < fadeWaitMs && !fadingDsp.HasDrainedPauseSilence(requiredFadeSilenceFrames))
            {
                Thread.Sleep(2);
            }
        }
        else if (fadingDoP is not null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < fadeWaitMs && !fadingDoP.HasDrainedPauseSilence(requiredFadeSilenceFrames))
            {
                Thread.Sleep(2);
            }
        }
    }

    private static int ResolveWasapiBufferLatencyMs(WasapiOut? wasapi, int sampleRateHz, int fallbackMs)
    {
        try
        {
            if (wasapi is not null && WasapiAudioClientField?.GetValue(wasapi) is AudioClient client && sampleRateHz > 0)
            {
                int frames = client.BufferSize;
                if (frames > 0)
                {
                    int actualMs = (int)Math.Ceiling(frames * 1000.0 / sampleRateHz);
                    return Math.Clamp(Math.Max(fallbackMs, actualMs), 40, 220);
                }
            }
        }
        catch
        {
            // Fall back to requested latency
        }
        return Math.Clamp(fallbackMs, 40, 220);
    }

    private DesktopSignalPathState ResetSignalPathToStandbyLocked()
    {
        CurrentSignalPath = new DesktopSignalPathState(
            "System Default",
            "Idle — Standby",
            0,
            0,
            false,
            false,
            0,
            0.0,
            SignalPathBadge: "Idle — Standby");
        return CurrentSignalPath;
    }

    private DesktopSignalPathState UpdateSignalPathSnapshotLocked(bool isExclusive)
    {
        var source = _sourceSamples;
        var dsp = _dsp;
        WaveFormat? outFmt = null;
        try
        {
            outFmt = (_output as TonewiseWasapiOut)?.OutputWaveFormat
                ?? (_output as WasapiOut)?.OutputWaveFormat
                ?? _output?.OutputWaveFormat;
        }
        catch
        {
            outFmt = null;
        }

        string devName = _isAirPlayActive && !string.IsNullOrWhiteSpace(_airPlayDeviceName)
            ? $"AirPlay: {_airPlayDeviceName}"
            : (_isAsioActive && !string.IsNullOrWhiteSpace(_asioDriverName)
                ? $"ASIO: {_asioDriverName}"
                : (_cachedDeviceName ?? "System Default"));
        string shareMode = _isAirPlayActive
            ? "AirPlay 2 · ALAC Lossless"
            : (_isAsioActive
                ? "ASIO Direct Hardware"
                : (isExclusive ? "WASAPI Exclusive" : "WASAPI Shared"));
        bool bypassed = _isDoPActive || (dsp?.IsBypassed ?? false);
        bool identityPassthrough = _isDoPActive || (dsp?.IsIdentityPassthrough ?? false);
        var waveProvider = _activeWaveProvider;
        bool tpdfDitherOnInt = !_isDoPActive
            && !bypassed
            && !identityPassthrough
            && waveProvider is { IsIeeeFloatOutput: false }
            && _tpdfDitherEnabled;
        var apoStatus = (_isAirPlayActive || _isAsioActive) ? new ApoConflictStatus(false, null) : _cachedApoStatus;

        int sourceRate = source is DsdStreamReader dsdReader
            ? dsdReader.DsdSampleRateHz
            : (source?.WaveFormat.SampleRate ?? 0);
        bool sincResampled = _sharedResampler is not null || _exclusiveUpsampler is not null;
        bool sharedResampled = _sharedResampler is not null || (!_isDsdSource && !isExclusive && !_isAsioActive && outFmt is not null && source is not null && outFmt.SampleRate != source.WaveFormat.SampleRate);

        string badge;
        if (_isAirPlayActive)
        {
            if (_isDsdSource)
                badge = $"DSD → 44.1kHz ALAC (AirPlay 2 · {_dsdLowPassCutoffKhz}kHz LPF)";
            else if (bypassed && !sincResampled)
                badge = "AirPlay 2 · ALAC Lossless (44.1kHz)";
            else if (sincResampled)
                badge = "AirPlay 2 · ALAC + 64-Bit DSP (Sinc → 44.1kHz)";
            else
                badge = tpdfDitherOnInt
                    ? "AirPlay 2 · ALAC + 64-Bit DSP (16-Bit TPDF)"
                    : "AirPlay 2 · ALAC + 64-Bit DSP";
        }
        else if (_isDsdSource)
        {
            if (_isDoPActive)
                badge = "DoP v1.1 DSD Native · WASAPI Exclusive";
            else if (_isAsioActive)
                badge = $"DSD → 352.8kHz DXD ({_dsdLowPassCutoffKhz}kHz LPF · ASIO)";
            else if (isExclusive)
                badge = _exclusiveUpsampler is not null
                    ? $"DSD → {_exclusiveUpsampler.OutputSampleRateHz / 1000.0:0.#}kHz PCM ({_dsdLowPassCutoffKhz}kHz LPF · WASAPI Exclusive · Sinc)"
                    : $"DSD → 352.8kHz DXD ({_dsdLowPassCutoffKhz}kHz LPF · WASAPI Exclusive)";
            else
            {
                string outRateLabel = outFmt is { SampleRate: > 0 }
                    ? $"{outFmt.SampleRate / 1000.0:0.#}kHz PCM"
                    : "352.8kHz DXD PCM";
                badge = _sharedResampler is not null
                    ? $"DSD → {outRateLabel} ({_dsdLowPassCutoffKhz}kHz LPF · Shared · Sinc)"
                    : $"DSD → {outRateLabel} (WASAPI Shared · Resampled)";
            }
        }
        else if (_isAsioActive)
        {
            badge = bypassed ? "ASIO · Bit-Perfect" : "ASIO · 64-Bit DSP";
        }
        else if (isExclusive && _exclusiveUpsampler is not null)
        {
            bool isIntRatio = (_exclusiveUpsampler.OutputSampleRateHz % Math.Max(1, _exclusiveUpsampler.InputSampleRateHz) == 0)
                || (_exclusiveUpsampler.InputSampleRateHz % Math.Max(1, _exclusiveUpsampler.OutputSampleRateHz) == 0);
            string ratioKind = isIntRatio ? "Integer" : "Sinc";
            badge = $"WASAPI Exclusive · {ratioKind} {_exclusiveUpsampler.InputSampleRateHz / 1000.0:0.#}→{_exclusiveUpsampler.OutputSampleRateHz / 1000.0:0.#} kHz ({_exclusiveUpsampler.PhaseMode})";
        }
        else if (isExclusive && bypassed)
        {
            badge = "WASAPI Exclusive · Bit-Perfect";
        }
        else if (isExclusive)
        {
            badge = tpdfDitherOnInt
                ? $"WASAPI Exclusive · 64-Bit DSP + {waveProvider!.ValidBitsPerSample}-Bit TPDF"
                : "WASAPI Exclusive · 64-Bit DSP";
        }
        else if (apoStatus.HasConflict)
        {
            badge = sincResampled
                ? "WASAPI Shared · 64-Bit DSP + Sinc Resampler (APO Conflict Guard)"
                : (sharedResampled
                    ? "WASAPI Shared · 64-Bit DSP (APO Conflict Guard · Resampled)"
                    : "WASAPI Shared · 64-Bit DSP (APO Conflict Guard)");
        }
        else
        {
            badge = sincResampled
                ? "WASAPI Shared · 64-Bit DSP + Sinc Resampler"
                : (sharedResampled
                    ? "WASAPI Shared · 64-Bit DSP (Resampled)"
                    : "WASAPI Shared · 64-Bit DSP");
        }

        int bitsPerSample = _isDoPActive ? 24 : (outFmt?.BitsPerSample ?? (_isDsdSource ? 32 : (source?.WaveFormat.BitsPerSample ?? 0)));
        int sampleRate = _isDoPActive
            ? (outFmt?.SampleRate ?? Math.Max(44100, sourceRate / 16))
            : (outFmt?.SampleRate ?? _exclusiveUpsampler?.OutputSampleRateHz ?? _sharedResampler?.OutputSampleRateHz ?? (_isDsdSource ? 352_800 : sourceRate));

        bool isBitPerfect = _isDoPActive || ((_isAsioActive || isExclusive) && bypassed && !sincResampled && !_isDsdSource);
        string? combinedWarning = !string.IsNullOrWhiteSpace(_asioFallbackWarning)
            ? (_asioFallbackWarning + (string.IsNullOrWhiteSpace(apoStatus.WarningMessage) ? "" : " | " + apoStatus.WarningMessage))
            : apoStatus.WarningMessage;

        CurrentSignalPath = new DesktopSignalPathState(
            OutputDeviceName: devName,
            ShareModeLabel: shareMode,
            SampleRateHz: sampleRate,
            BitsPerSample: bitsPerSample,
            IsExclusive: isExclusive,
            DspBypassed: bypassed,
            BiquadCount: dsp?.ActiveFilterCount ?? 0,
            EffectivePreampDb: dsp?.EffectivePreampDb ?? 0.0,
            Iso226Active: dsp?.IsIso226Active ?? false,
            FirTapCount: dsp?.FirTapCount ?? 0,
            TpdfDitherActive: tpdfDitherOnInt,
            HasSystemApoConflict: apoStatus.HasConflict || !string.IsNullOrWhiteSpace(_asioFallbackWarning),
            SystemApoWarning: combinedWarning,
            SignalPathBadge: badge,
            CrossfeedActive: !bypassed && (dsp?.IsCrossfeedActive ?? false),
            GainMatchedBypass: !bypassed && (dsp?.IsGainMatchedBypass ?? false),
            LimiterActive: !bypassed && (dsp?.IsLimiterActive ?? false),
            IsResampled: sincResampled || sharedResampled,
            IsBitPerfect: isBitPerfect || _isAsioNativeDsdActive,
            AsioFallbackWarning: _asioFallbackWarning,
            IsBluetoothRoute: _isBluetoothRoute,
            EffectiveLimiterCeilingDb: _effectiveLimiterCeilingDb
        );
        return CurrentSignalPath;
    }

    private readonly record struct DetachedPlaybackHandles(
        IWavePlayer? Output,
        IDisposable? SourceDisposable,
        MMDevice? Device,
        DspSampleProvider? Dsp = null,
        HighResolutionTimerGuard? TimerGuard = null,
        HardwareEndpointVolumeController? HwVolumeController = null)
    {
        public bool HasAny => Output is not null || SourceDisposable is not null || Device is not null || Dsp is not null || TimerGuard is not null || HwVolumeController is not null;
    }

    private DetachedPlaybackHandles DetachPlaybackHandlesLocked()
    {
        Interlocked.Increment(ref _transportOpGen);
        _pausePending = false;
        _pauseRequested = false;
        CurrentFilePath = null;
        var detached = new DetachedPlaybackHandles(_output, _sourceDisposable, _device, _dsp, _timerGuard, _hwVolumeController);
        _timerGuard = null;
        _activeWaveProvider = null;
        Volatile.Write(ref _output, null);
        _sourceDisposable = null;
        Volatile.Write(ref _gapless, null);
        Volatile.Write(ref _sourceWaveStream, null);
        Volatile.Write(ref _sourceSamples, null);
        _activeReadAhead = null;
        Volatile.Write(ref _activeDoPProvider, null);
        _sharedResampler = null;
        _exclusiveUpsampler = null;
        _dsp = null;
        _activeChannelAdapter = null;
        _device = null;
        _hwVolumeController = null;
        _cachedDeviceName = null;
        _cachedDeviceId = null;
        _cachedApoStatus = new(false, null);
        _asioFallbackWarning = null;
        _isAirPlayActive = false;
        _airPlayDeviceName = null;
        _airPlayOutput = null;
        _isAsioActive = false;
        _isDoPActive = false;
        return detached;
    }

    private static void DisposeDetachedHandles(DetachedPlaybackHandles detached)
    {
        try { detached.Output?.Stop(); } catch { }
        try { detached.Output?.Dispose(); } catch { }
        try { detached.Dsp?.Dispose(); } catch { }
        try { detached.SourceDisposable?.Dispose(); } catch { }
        try { detached.HwVolumeController?.Dispose(); } catch { }
        try { detached.Device?.Dispose(); } catch { }
        try { detached.TimerGuard?.Dispose(); } catch { }
    }

    private static TimeSpan CapturePositionSafely(GaplessSampleProvider? gapless, WaveStream? waveStream, ISampleProvider? sourceSamples)
    {
        try
        {
            if (gapless is not null) return gapless.Position;
            if (waveStream is not null) return waveStream.CurrentTime;
            return sourceSamples switch
            {
                AudioFileReader afr => afr.CurrentTime,
                DsdStreamReader dsd => dsd.CurrentTime,
                _ => TimeSpan.Zero,
            };
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    private static TimeSpan CaptureDurationSafely(GaplessSampleProvider? gapless, WaveStream? waveStream, ISampleProvider? sourceSamples)
    {
        try
        {
            if (gapless is not null) return gapless.Duration;
            if (waveStream is not null) return waveStream.TotalTime;
            return sourceSamples switch
            {
                AudioFileReader afr => afr.TotalTime,
                DsdStreamReader dsd => dsd.TotalTime,
                _ => TimeSpan.Zero,
            };
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>
    /// High sample rates (192 kHz+) push 120 ms exclusive buffers past common HDAudio DMA/BDL limits
    /// (~138 KB at 192 kHz 24-bit stereo) and make 150 ms polling sleeps (75 ms) exceed hardware rings.
    /// </summary>
    internal static (int EventSyncMs, int PollingMs) ResolveExclusiveLatencyMs(int sampleRateHz) =>
        sampleRateHz switch
        {
            >= 176_400 => (30, 50),
            >= 88_200 => (30, 60),
            _ => (30, 80),
        };

    internal static string ToExtendedPathIfLong(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        if (!Path.IsPathRooted(path) || path.Length < 240)
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path.AsSpan(2).ToString()
            : @"\\?\" + path;
    }

    private static (WaveStream? Stream, ISampleProvider Samples, IDisposable Disposable) OpenCueRangeSource(VirtualTrackRange range)
    {
        string physical = range.AudioFilePath;
        string ext = Path.GetExtension(physical);
        if (SymphoniaStreamReader.IsSupportedExtension(ext))
        {
            string symPath = physical.Length < 240 ? physical : ToExtendedPathIfLong(physical);
            try
            {
                var sym = new SymphoniaStreamReader(symPath, range.StartMs, range.EndMs);
                return (sym, sym, sym);
            }
            catch
            {
                // Fall back to bounded slice over NAudio reader
            }
        }
        var (ws, sp, disp) = OpenPcmSourceWithLongPathFallback(physical);
        if (range.StartMs > 0 && ws is not null)
        {
            try { ws.CurrentTime = TimeSpan.FromMilliseconds(range.StartMs); } catch { }
        }
        var sliced = new BoundedRangeSampleProvider(sp, range.StartMs, range.EndMs);
        return (ws, sliced, disp);
    }

    private static (WaveStream Stream, ISampleProvider Samples, IDisposable Disposable) OpenPcmSourceWithLongPathFallback(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (SymphoniaStreamReader.IsSupportedExtension(ext))
        {
            string symPath = filePath.Length < 240 ? filePath : ToExtendedPathIfLong(filePath);
            try
            {
                var sym = new SymphoniaStreamReader(symPath);
                return (sym, sym, sym);
            }
            catch
            {
                // Fall back to MediaFoundation / AudioFileReader if native DLL is unavailable or codec fails probe
            }
        }

        if (filePath.Length < 240)
        {
            try
            {
                var reader = new AudioFileReader(filePath);
                return (reader, reader, reader);
            }
            catch (Exception ex) when (ex is PathTooLongException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
            {
            }
        }

        string extPath = pathPrefixEnsure(filePath);
        try
        {
            var reader = new AudioFileReader(extPath);
            return (reader, reader, reader);
        }
        catch
        {
            var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                var mf = new StreamMediaFoundationReader(fs);
                return (mf, mf.ToSampleProvider(), new CompositeSourceDisposable(mf, fs));
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        static string pathPrefixEnsure(string raw)
        {
            if (raw.StartsWith(@"\\?\", StringComparison.Ordinal) || !Path.IsPathRooted(raw)) return raw;
            return raw.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + raw.AsSpan(2).ToString()
                : @"\\?\" + raw;
        }
    }

    private sealed class CompositeSourceDisposable(IDisposable primary, IDisposable secondary) : IDisposable
    {
        public void Dispose()
        {
            try { primary.Dispose(); } finally { secondary.Dispose(); }
        }
    }

    public void Dispose()
    {
        Stop();
        if (_ownsPowerGuard)
        {
            _powerGuard.Dispose();
        }
    }
}

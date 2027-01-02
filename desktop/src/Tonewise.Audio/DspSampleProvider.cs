using NAudio.Wave;
using Tonewise.Interop;

namespace Tonewise.Audio;

/// <summary>
/// 64-bit IEEE-754 floating-point DSP stage backed by the unified Rust <c>TonewiseRtDspEngine</c>
/// (<c>tonewise_core.dll</c>) for DF2T Biquad64, 4-model Crossfeed, Classical Night DRC, and
/// 3 ms Lookahead 4x True Peak Limiter, interleaved with desktop-specific ISO 226, Partitioned FIR,
/// L/R microsecond delay alignment, and transport micro-fades.
/// </summary>
public sealed class DspSampleProvider : IDoubleSampleProvider, IDisposable
{
    private readonly ISampleProvider _source;
    private readonly bool _sourceIsResampler;
    private readonly Lock _dspLock = new();
    private readonly TonewiseNativeDsp _nativeDsp;
    private readonly Iso226LoudnessNode _iso226;
    private readonly PartitionedFirConvolver _firConvolver;
    private readonly SandboxedVst3HostBridge _vst3Bridge = new();
    private readonly TpdfDitherProcessor _dither = new();

    private double _targetPreampLinear = 1.0;
    private double _currentPreampLinear = 1.0;
    private double _cachedPeakBoostDb;
    private double _baseEffectivePreampDb;
    private double _headroomDb;
    private double _hwVolumeAttenuationDb;
    private double _userMasterLinear = 1.0;
    private double _sleepFadeLinear = 1.0;
    private double _targetMasterLinear = 1.0;
    private double _currentMasterLinear = 1.0;
    private double _gainRampCoeff = 0.002;
    private bool _hasActiveDspSamples;
    private bool _hasAnyAudioStreamed;
    private EqualizerApoProfile? _lastProfile;
    private double _lastReplayGainDb;
    private volatile bool _bypass;
    private volatile bool _effectiveBypass;
    private volatile bool _reachedEndOfStream;

    private double _targetBypassDryMix;
    private double _currentBypassDryMix;
    private double _targetAbBypassMix;
    private double _currentAbBypassMix;
    private double _targetMonoMix;
    private double _currentMonoMix;
    private bool _iso226Requested;
    private double _iso226LastRefSplDb = 80.0;
    private double _iso226LastVolDb;
    private double _targetIsoMix;
    private double _currentIsoMix;
    private double _targetFirMix = 1.0;
    private double _currentFirMix = 1.0;

    private enum TransportFadeState
    {
        SteadyFull,
        FadingOut,
        HoldingSilence,
        FadingIn,
    }

    private TransportFadeState _transportFadeState = TransportFadeState.SteadyFull;
    private volatile int _transportFadeStateInt = (int)TransportFadeState.SteadyFull;
    private int _transportFadePosFrames;
    private int _transportFadeTotalFrames;
    private long _transportSilenceEmittedFrames;
    private double _transportFadeCurrentGain = 1.0;
    private double _transportFadeStartGain = 1.0;

    // Extended stereo acoustic state
    private bool _gainMatchedBypass;
    private double _rmsShiftDb;
    private double _targetGainMatchedBypassLinear = 1.0;
    private double _currentGainMatchedBypassLinear = 1.0;
    private bool _crossfeedEnabled;
    private CrossfeedModel _crossfeedModel = CrossfeedModel.Bauer;
    private double _lastCrossfeedCutoffHz = 700.0;
    private double _lastCrossfeedFeedDb = 4.5;
    private double _lastCrossfeedDelayMs = 0.28;
    private bool _hasActiveNonZeroFilter;
    private int _activeFilterCount;

    // L/R sub-sample fractional delay alignment (integer delay + 1st-order Thiran Allpass, flat 0.000 dB to Nyquist)
    private double _targetDelaySamplesL;
    private double _targetDelaySamplesR;
    private double _curDelaySamplesL;
    private double _curDelaySamplesR;
    private int _delayIntL, _delayIntR;
    private double _delayThiranAL, _delayThiranAR;
    private double _delayThiranStateL, _delayThiranStateR;
    private int _delayFadeOldIntL, _delayFadeOldIntR;
    private double _delayFadeOldAL, _delayFadeOldAR;
    private double _delayFadeOldStateL, _delayFadeOldStateR;
    private double _delaySwapFade;
    private double[] _chanDelayBufL = new double[512];
    private double[] _chanDelayBufR = new double[512];
    private int _chanDelayWritePos;

    private int _nightDrcStrength;
    private double _balanceDb;
    private double _leftBalanceGain = 1.0;
    private double _rightBalanceGain = 1.0;
    private double _currentLeftBalanceGain = 1.0;
    private double _currentRightBalanceGain = 1.0;
    private bool _monoFold;
    private bool _limiterEnabled;
    private double _limiterCeilingDb = -0.2;
    private int _leadingSilenceFramesRemaining;

    // Pre-allocated RT scratch buffers (0 heap allocations in steady state)
    private float[] _floatReadScratch = [];
    private double[] _segmentDoubleScratch = [];
    private double[] _offsetWorkScratch = [];
    private double[] _drySegmentScratch = [];
    private double[] _abSegmentScratch = [];
    private readonly NativeBiquadBand[] _nativeBandScratch = new NativeBiquadBand[64];
    private int _nativeBandCount;

    public DspSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _sourceIsResampler = source is HighPrecisionResamplerProvider;
        int sr = Math.Max(source.WaveFormat.SampleRate, 8000);
        int ch = Math.Clamp(source.WaveFormat.Channels, 1, 8);
        _nativeDsp = new TonewiseNativeDsp(sr, ch);
        _dither.SampleRateHz = sr;
        _dither.NoiseShapingEnabled = true;
        _iso226 = new Iso226LoudnessNode(sr, ch);
        _firConvolver = new PartitionedFirConvolver(ch);
        InitExtendedBuffersUnlocked(sr, ch);
        PushNativeConfigUnlocked();
    }

    private void InitExtendedBuffersUnlocked(int sampleRateHz, int channels)
    {
        int maxDelayLen = Math.Max(512, (int)Math.Ceiling(sampleRateHz * 0.0025) + 16);
        if (_chanDelayBufL.Length < maxDelayLen)
        {
            _chanDelayBufL = new double[maxDelayLen];
            _chanDelayBufR = new double[maxDelayLen];
        }
        Array.Clear(_chanDelayBufL);
        Array.Clear(_chanDelayBufR);
        _chanDelayWritePos = 0;

        _dither.SampleRateHz = sampleRateHz;
        _gainRampCoeff = 1.0 - Math.Exp(-1.0 / (0.012 * sampleRateHz));
    }

    private static byte MapKind(BiquadKind kind) => kind switch
    {
        BiquadKind.LowShelf => 1,
        BiquadKind.HighShelf => 2,
        BiquadKind.LowPass => 3,
        BiquadKind.HighPass => 4,
        BiquadKind.Notch => 5,
        _ => 0,
    };

    private static byte MapCrossfeedModel(CrossfeedModel m) => m switch
    {
        CrossfeedModel.Bs2bCmoy => 1,
        CrossfeedModel.Bs2bJmeier => 2,
        CrossfeedModel.Linkwitz => 3,
        _ => 0,
    };

    private void PushNativeConfigUnlocked()
    {
        var cfg = new NativeDspConfig(
            Enabled: true,
            ExternalBridgeMode: false,
            GainMatchedBypass: false,
            CrossfeedEnabled: _crossfeedEnabled,
            CrossfeedModel: MapCrossfeedModel(_crossfeedModel),
            InvertLeftPhase: false,
            InvertRightPhase: false,
            MonoFold: false,
            NightDrcStrength: (byte)Math.Clamp(_nightDrcStrength, 0, 3),
            LimiterEnabled: _limiterEnabled,
            PreampDb: 0.0,
            HeadroomDb: 0.0,
            CrossfeedCutoffHz: _lastCrossfeedCutoffHz,
            CrossfeedFeedDb: _lastCrossfeedFeedDb,
            CrossfeedDelayMs: _lastCrossfeedDelayMs,
            BalanceDb: 0.0,
            LimiterCeilingDb: _limiterCeilingDb,
            PrecomputedMaxBoostDb: 0.0,
            PrecomputedRmsShiftDb: 0.0);
        _nativeDsp.Configure(in cfg, _nativeBandScratch.AsSpan(0, _nativeBandCount));
    }

    private void UpdateGainMatchedBypassLinearUnlocked()
    {
        double db = double.IsFinite(_lastReplayGainDb + _rmsShiftDb + _headroomDb)
            ? Math.Clamp(_lastReplayGainDb + _rmsShiftDb + _headroomDb, -48.0, 24.0)
            : 0.0;
        _targetGainMatchedBypassLinear = Math.Pow(10.0, db / 20.0);
        _currentGainMatchedBypassLinear = _targetGainMatchedBypassLinear;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool ReachedEndOfStream => _reachedEndOfStream;

    public void ResetEndOfStream()
    {
        _reachedEndOfStream = false;
    }

    public void BeginTransportFadeOut(double durationMs = 15.0)
    {
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        int frames = Math.Max(1, (int)Math.Round(Math.Clamp(durationMs, 2.0, 100.0) / 1000.0 * sr));
        lock (_dspLock)
        {
            if (_transportFadeState == TransportFadeState.HoldingSilence)
            {
                return;
            }
            _transportFadeStartGain = _transportFadeCurrentGain;
            _transportFadePosFrames = 0;
            _transportFadeTotalFrames = frames;
            _transportSilenceEmittedFrames = 0;
            _transportFadeState = TransportFadeState.FadingOut;
            _transportFadeStateInt = (int)TransportFadeState.FadingOut;
        }
    }

    public void BeginSeekSilenceHold()
    {
        lock (_dspLock)
        {
            _transportFadeStartGain = 0.0;
            _transportFadeCurrentGain = 0.0;
            _transportFadePosFrames = 0;
            _transportFadeTotalFrames = 0;
            _transportSilenceEmittedFrames = 0;
            _transportFadeState = TransportFadeState.HoldingSilence;
            _transportFadeStateInt = (int)TransportFadeState.HoldingSilence;
        }
    }

    public void BeginTransportFadeIn(double durationMs = 15.0, bool startFromZero = false)
    {
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        int frames = Math.Max(1, (int)Math.Round(Math.Clamp(durationMs, 2.0, 100.0) / 1000.0 * sr));
        lock (_dspLock)
        {
            BeginTransportFadeInUnlocked(frames, startFromZero);
        }
    }

    private void BeginTransportFadeInUnlocked(int frames, bool startFromZero)
    {
        _transportFadeStartGain = startFromZero ? 0.0 : _transportFadeCurrentGain;
        _transportFadeCurrentGain = _transportFadeStartGain;
        _transportFadePosFrames = 0;
        _transportFadeTotalFrames = frames;
        _transportSilenceEmittedFrames = 0;
        _transportFadeState = TransportFadeState.FadingIn;
        _transportFadeStateInt = (int)TransportFadeState.FadingIn;
    }

    public void ResetTransportFadeFull()
    {
        lock (_dspLock)
        {
            _transportFadeState = TransportFadeState.SteadyFull;
            _transportFadeStateInt = (int)TransportFadeState.SteadyFull;
            _transportFadeCurrentGain = 1.0;
            _transportFadeStartGain = 1.0;
            _transportFadePosFrames = 0;
            _transportSilenceEmittedFrames = 0;
        }
    }

    public bool HasDrainedPauseSilence(int requiredSilenceFrames)
    {
        int threshold = Math.Max(1, requiredSilenceFrames);
        lock (_dspLock)
        {
            return _transportFadeState == TransportFadeState.HoldingSilence
                && _transportSilenceEmittedFrames >= threshold;
        }
    }

    public bool IsBypassed
    {
        get => _bypass;
        set
        {
            lock (_dspLock)
            {
                if (_bypass == value && _effectiveBypass == value) return;
                _bypass = value;
                if (!_hasAnyAudioStreamed)
                {
                    _effectiveBypass = value;
                    _targetBypassDryMix = value ? 1.0 : 0.0;
                    _currentBypassDryMix = _targetBypassDryMix;
                }
                else
                {
                    _targetBypassDryMix = value ? 1.0 : 0.0;
                    if (!value)
                    {
                        if (_effectiveBypass)
                        {
                            ResetFilterStatesUnlocked();
                            _currentBypassDryMix = 1.0;
                        }
                        _effectiveBypass = false;
                    }
                }
            }
        }
    }

    public double EffectivePreampDb { get; private set; }

    public int ActiveFilterCount
    {
        get
        {
            lock (_dspLock) return _activeFilterCount;
        }
    }

    public bool IsIso226Active
    {
        get
        {
            lock (_dspLock) return _iso226.IsEnabled && _iso226.VolumeAttenuationDb < -0.5;
        }
    }

    public int FirTapCount
    {
        get
        {
            lock (_dspLock) return _firConvolver.IsEnabled ? _firConvolver.LoadedTapCount : 0;
        }
    }

    public bool IsTpdfDitherEnabled
    {
        get => _dither.IsEnabled;
        set => _dither.IsEnabled = value;
    }

    public bool IsNoiseShapingActive => _dither.IsNoiseShapingActive;

    public NoiseShapingMode NoiseShapingMode
    {
        get => _dither.NoiseShapingMode;
        set => _dither.NoiseShapingMode = value;
    }

    public bool NoiseShapingEnabled
    {
        get => _dither.NoiseShapingEnabled;
        set => _dither.NoiseShapingEnabled = value;
    }

    public long TruePeakClipCount
    {
        get
        {
            lock (_dspLock) return (long)_nativeDsp.GetTelemetry(resetPeak: false).TruePeakClipCount;
        }
    }

    public void ResetTruePeakClipCount()
    {
        lock (_dspLock) _nativeDsp.ResetClipCount();
    }

    /// <summary>
    /// Primes silent output frames ahead of the audio stream (e.g. DAC PLL/relay lock on sample-rate switch).
    /// </summary>
    public void PrimeLeadingSilenceFrames(int frames)
    {
        if (frames <= 0) return;
        lock (_dspLock)
        {
            _leadingSilenceFramesRemaining = Math.Max(_leadingSilenceFramesRemaining, frames);
        }
    }

    /// <summary>
    /// Returns the peak True Peak level (dBTP) observed since the last call and resets the accumulator.
    /// </summary>
    public double ReadAndResetPeakTruePeakDb()
    {
        lock (_dspLock) return _nativeDsp.GetTelemetry(resetPeak: true).PeakTruePeakDb;
    }

    public int ActiveVst3Count
    {
        get
        {
            lock (_dspLock) return _vst3Bridge.ActiveSlotCount;
        }
    }

    public bool IsVst3FaultedBypass => _vst3Bridge.IsFaultedBypass;

    public bool IsCrossfeedActive
    {
        get { lock (_dspLock) return _crossfeedEnabled && WaveFormat.Channels == 2 && !_gainMatchedBypass; }
    }

    public bool IsGainMatchedBypass
    {
        get { lock (_dspLock) return _gainMatchedBypass; }
    }

    public bool IsLimiterActive
    {
        get { lock (_dspLock) return _limiterEnabled; }
    }

    public void ConfigureVst3Slots(
        IEnumerable<Vst3SlotConfig> slots,
        Func<double, int, int, double>? externalWorkerCallback = null)
    {
        lock (_dspLock)
        {
            _vst3Bridge.ConfigureSlots(slots, externalWorkerCallback);
        }
    }

    private void UpdateTargetPreampLinearUnlocked()
    {
        double effectiveDb = _baseEffectivePreampDb + _headroomDb;
        if (!double.IsFinite(effectiveDb)) effectiveDb = 0.0;
        EffectivePreampDb = effectiveDb;
        double linear = Math.Pow(10.0, effectiveDb / 20.0);
        _targetPreampLinear = linear;
        if (!_hasActiveDspSamples)
        {
            _currentPreampLinear = linear;
        }
    }

    public void Configure(
        EqualizerApoProfile? profile,
        double replayGainDb,
        double? precomputedEffectivePreampDb = null,
        double? precomputedRmsShiftDb = null)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        double baseEffectiveDb = precomputedEffectivePreampDb.HasValue && double.IsFinite(precomputedEffectivePreampDb.Value)
            ? precomputedEffectivePreampDb.Value
            : (profile is not null
                ? profile.ComputeEffectivePreampDb(safeRg, sr)
                : safeRg);
        if (!double.IsFinite(baseEffectiveDb)) baseEffectiveDb = 0.0;
        double rmsShift = precomputedRmsShiftDb.HasValue && double.IsFinite(precomputedRmsShiftDb.Value)
            ? precomputedRmsShiftDb.Value
            : DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(profile, sr);

        lock (_dspLock)
        {
            _lastProfile = profile;
            _lastReplayGainDb = safeRg;
            double profilePreamp = profile?.PreampDb ?? 0.0;
            _cachedPeakBoostDb = profile is not null
                ? Math.Max(0.0, (safeRg + profilePreamp) - baseEffectiveDb)
                : 0.0;
            _baseEffectivePreampDb = baseEffectiveDb;
            UpdateTargetPreampLinearUnlocked();
            _rmsShiftDb = rmsShift;
            UpdateGainMatchedBypassLinearUnlocked();

            int count = profile?.Filters is null ? 0 : Math.Min(profile.Filters.Count, 64);
            bool anyNonZero = false;
            for (int i = 0; i < count; i++)
            {
                var spec = profile!.Filters[i];
                bool active = Math.Abs(spec.GainDb) > 1e-4
                    || spec.Kind is BiquadKind.LowPass or BiquadKind.HighPass or BiquadKind.Notch;
                if (active) anyNonZero = true;
                _nativeBandScratch[i] = new NativeBiquadBand(
                    Kind: MapKind(spec.Kind),
                    Channel: (byte)spec.Channel,
                    Enabled: true,
                    FreqHz: spec.FrequencyHz,
                    GainDb: spec.GainDb,
                    Q: spec.Q);
            }
            _nativeBandCount = count;
            _activeFilterCount = count;
            _hasActiveNonZeroFilter = anyNonZero;
            PushNativeConfigUnlocked();
        }
    }

    public void SetReplayGainDb(double replayGainDb)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        lock (_dspLock)
        {
            _lastReplayGainDb = safeRg;
            // Reuse cached peak boost to keep gapless track transitions O(1) and zero-allocation.
            double baseEffectiveDb = _lastProfile is not null
                ? Math.Min(safeRg - _cachedPeakBoostDb, safeRg + _lastProfile.PreampDb)
                : safeRg;
            if (!double.IsFinite(baseEffectiveDb)) baseEffectiveDb = 0.0;
            _baseEffectivePreampDb = baseEffectiveDb;
            UpdateTargetPreampLinearUnlocked();
            UpdateGainMatchedBypassLinearUnlocked();
        }
    }

    public void ConfigureExtendedDsp(
        bool gainMatchedBypass,
        double? rmsShiftDbOverride,
        bool crossfeedEnabled,
        double crossfeedCutoffHz,
        double crossfeedFeedDb,
        double crossfeedDelayMs,
        double balanceDb,
        bool monoFold,
        bool limiterEnabled,
        double limiterCeilingDb = -0.2,
        double headroomDb = 0.0,
        double leftDelayUs = 0.0,
        double rightDelayUs = 0.0,
        CrossfeedModel crossfeedModel = CrossfeedModel.Bauer,
        int nightDrcStrength = 0)
    {
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        double safeCutoff = double.IsFinite(crossfeedCutoffHz) ? crossfeedCutoffHz : 700.0;
        double safeFeed = double.IsFinite(crossfeedFeedDb) ? crossfeedFeedDb : 4.5;
        double safeDelay = double.IsFinite(crossfeedDelayMs) ? crossfeedDelayMs : 0.28;
        double safeBalance = double.IsFinite(balanceDb) ? balanceDb : 0.0;
        double safeCeiling = double.IsFinite(limiterCeilingDb) ? limiterCeilingDb : -0.2;
        double safeHeadroom = double.IsFinite(headroomDb) ? Math.Clamp(headroomDb, -6.0, 0.0) : 0.0;
        double safeDelayLUs = double.IsFinite(leftDelayUs) ? Math.Clamp(leftDelayUs, 0.0, 2000.0) : 0.0;
        double safeDelayRUs = double.IsFinite(rightDelayUs) ? Math.Clamp(rightDelayUs, 0.0, 2000.0) : 0.0;
        int safeNightDrc = Math.Clamp(nightDrcStrength, 0, 3);

        lock (_dspLock)
        {
            _headroomDb = safeHeadroom;
            UpdateTargetPreampLinearUnlocked();

            _gainMatchedBypass = gainMatchedBypass;
            _targetAbBypassMix = gainMatchedBypass ? 1.0 : 0.0;
            if (!_hasAnyAudioStreamed)
            {
                _currentAbBypassMix = _targetAbBypassMix;
            }
            if (rmsShiftDbOverride.HasValue && double.IsFinite(rmsShiftDbOverride.Value))
            {
                _rmsShiftDb = Math.Clamp(rmsShiftDbOverride.Value, -24.0, 12.0);
            }
            UpdateGainMatchedBypassLinearUnlocked();

            _crossfeedEnabled = crossfeedEnabled;
            _crossfeedModel = crossfeedModel;
            _lastCrossfeedCutoffHz = safeCutoff;
            _lastCrossfeedFeedDb = safeFeed;
            _lastCrossfeedDelayMs = safeDelay;

            double nextDelayL = safeDelayLUs * 1e-6 * sr;
            double nextDelayR = safeDelayRUs * 1e-6 * sr;
            bool delayChanged = Math.Abs(nextDelayL - _targetDelaySamplesL) > 1e-4
                || Math.Abs(nextDelayR - _targetDelaySamplesR) > 1e-4;
            _targetDelaySamplesL = nextDelayL;
            _targetDelaySamplesR = nextDelayR;
            if (!_hasAnyAudioStreamed)
            {
                _curDelaySamplesL = _targetDelaySamplesL;
                _curDelaySamplesR = _targetDelaySamplesR;
                ComputeThiranParams(_targetDelaySamplesL, _chanDelayBufL.Length, out _delayIntL, out _delayThiranAL);
                ComputeThiranParams(_targetDelaySamplesR, _chanDelayBufR.Length, out _delayIntR, out _delayThiranAR);
                _delaySwapFade = 0.0;
            }
            else if (delayChanged)
            {
                // Crossfade between old & new integer+Thiran taps over ~15 ms (zero Doppler pitch bend!)
                _delayFadeOldIntL = _delayIntL;
                _delayFadeOldAL = _delayThiranAL;
                _delayFadeOldStateL = _delayThiranStateL;
                _delayFadeOldIntR = _delayIntR;
                _delayFadeOldAR = _delayThiranAR;
                _delayFadeOldStateR = _delayThiranStateR;
                ComputeThiranParams(_targetDelaySamplesL, _chanDelayBufL.Length, out _delayIntL, out _delayThiranAL);
                ComputeThiranParams(_targetDelaySamplesR, _chanDelayBufR.Length, out _delayIntR, out _delayThiranAR);
                _curDelaySamplesL = _targetDelaySamplesL;
                _curDelaySamplesR = _targetDelaySamplesR;
                _delaySwapFade = 1.0;
            }

            _nightDrcStrength = safeNightDrc;
            _balanceDb = Math.Clamp(safeBalance, -6.0, 6.0);
            _leftBalanceGain = _balanceDb > 0.0 ? Math.Pow(10.0, -_balanceDb / 20.0) : 1.0;
            _rightBalanceGain = _balanceDb < 0.0 ? Math.Pow(10.0, _balanceDb / 20.0) : 1.0;
            if (!_hasAnyAudioStreamed)
            {
                _currentLeftBalanceGain = _leftBalanceGain;
                _currentRightBalanceGain = _rightBalanceGain;
            }
            _monoFold = monoFold;
            _targetMonoMix = monoFold ? 1.0 : 0.0;
            if (!_hasAnyAudioStreamed)
            {
                _currentMonoMix = _targetMonoMix;
            }
            _limiterEnabled = limiterEnabled;
            _limiterCeilingDb = safeCeiling;

            PushNativeConfigUnlocked();
        }
    }

    public void ConfigureIso226(bool isEnabled, double referenceSplDb, double volumeAttenuationDb)
    {
        lock (_dspLock)
        {
            _iso226Requested = isEnabled;
            _iso226LastRefSplDb = referenceSplDb;
            _iso226LastVolDb = volumeAttenuationDb;
            _targetIsoMix = isEnabled ? 1.0 : 0.0;
            if (!_hasAnyAudioStreamed)
            {
                _currentIsoMix = _targetIsoMix;
                _iso226.Configure(isEnabled, referenceSplDb, volumeAttenuationDb);
            }
            else if (isEnabled)
            {
                _iso226.Configure(true, referenceSplDb, volumeAttenuationDb);
            }
            else if (!_iso226.IsEnabled)
            {
                _currentIsoMix = 0.0;
            }
        }
    }

    public void ConfigureHardwareVolumeAttenuation(double hwAttenuationDb)
    {
        lock (_dspLock)
        {
            _hwVolumeAttenuationDb = double.IsFinite(hwAttenuationDb)
                ? Math.Clamp(hwAttenuationDb, -80.0, 0.0)
                : 0.0;
        }
    }

    public void ConfigureMasterVolume(double attenuationDb, bool muted)
    {
        double clamped = double.IsFinite(attenuationDb) ? Math.Clamp(attenuationDb, -80.0, 0.0) : -80.0;
        double linear = (muted || clamped <= -79.5)
            ? 0.0
            : (clamped >= -0.05 ? 1.0 : Math.Pow(10.0, clamped / 20.0));
        lock (_dspLock)
        {
            _userMasterLinear = linear;
            _targetMasterLinear = _userMasterLinear * _sleepFadeLinear;
            if (!_hasAnyAudioStreamed)
            {
                _currentMasterLinear = _targetMasterLinear;
            }
        }
    }

    public void SetSleepFadeLinear(double linear)
    {
        double clamped = double.IsFinite(linear) ? Math.Clamp(linear, 0.0, 1.0) : 1.0;
        lock (_dspLock)
        {
            _sleepFadeLinear = clamped;
            _targetMasterLinear = _userMasterLinear * _sleepFadeLinear;
            if (!_hasAnyAudioStreamed)
            {
                _currentMasterLinear = _targetMasterLinear;
            }
        }
    }

    public void Dispose()
    {
        lock (_dspLock)
        {
            _vst3Bridge.Dispose();
            _nativeDsp.Dispose();
        }
    }

    public double MasterLinearGain
    {
        get { lock (_dspLock) return _targetMasterLinear; }
    }

    public void SetFirDryWetMix(double dryWetMix)
    {
        double clamped = double.IsFinite(dryWetMix) ? Math.Clamp(dryWetMix, 0.0, 1.0) : 0.0;
        lock (_dspLock)
        {
            _targetFirMix = clamped;
            if (!_hasAnyAudioStreamed)
            {
                _currentFirMix = clamped;
                _firConvolver.DryWetMix = clamped;
            }
        }
    }

    public void ResetFilterStates()
    {
        lock (_dspLock)
        {
            ResetFilterStatesUnlocked();
        }
    }

    public void ResetFilterStatesAndBeginFadeIn(double durationMs = 12.0, bool startFromZero = true)
    {
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        int frames = Math.Max(1, (int)Math.Round(Math.Clamp(durationMs, 2.0, 100.0) / 1000.0 * sr));
        lock (_dspLock)
        {
            ResetFilterStatesUnlocked();
            BeginTransportFadeInUnlocked(frames, startFromZero);
        }
    }

    private void ResetFilterStatesUnlocked()
    {
        _nativeDsp.Reset();
        _iso226.Reset();
        _firConvolver.ResetState();
        Array.Clear(_chanDelayBufL);
        Array.Clear(_chanDelayBufR);
        _chanDelayWritePos = 0;
        _delayThiranStateL = 0.0;
        _delayThiranStateR = 0.0;
        _delayFadeOldStateL = 0.0;
        _delayFadeOldStateR = 0.0;
        _delaySwapFade = 0.0;
        _curDelaySamplesL = _targetDelaySamplesL;
        _curDelaySamplesR = _targetDelaySamplesR;
        ComputeThiranParams(_targetDelaySamplesL, _chanDelayBufL.Length, out _delayIntL, out _delayThiranAL);
        ComputeThiranParams(_targetDelaySamplesR, _chanDelayBufR.Length, out _delayIntR, out _delayThiranAR);
        _dither.Reset();
        _currentPreampLinear = _targetPreampLinear;
        _currentMasterLinear = _targetMasterLinear;
        _currentGainMatchedBypassLinear = _targetGainMatchedBypassLinear;
        _currentLeftBalanceGain = _leftBalanceGain;
        _currentRightBalanceGain = _rightBalanceGain;
        _currentAbBypassMix = _targetAbBypassMix;
        _currentMonoMix = _targetMonoMix;
        _currentIsoMix = _targetIsoMix;
        _currentFirMix = _targetFirMix;
        _firConvolver.DryWetMix = _targetFirMix;
        _currentBypassDryMix = _targetBypassDryMix;
        _effectiveBypass = _bypass;
        if (!_iso226Requested)
        {
            _iso226.Configure(false, _iso226LastRefSplDb, _iso226LastVolDb);
        }
    }

    public void ConfigureFirImpulse(double[]? leftIr, double[]? rightIr, double dryWetMix = 1.0, string? sourceLabel = null)
    {
        double clamped = double.IsFinite(dryWetMix) ? Math.Clamp(dryWetMix, 0.0, 1.0) : 0.0;
        lock (_dspLock)
        {
            if (leftIr is null || rightIr is null || leftIr.Length == 0 || rightIr.Length == 0)
            {
                _firConvolver.Clear();
            }
            else
            {
                _targetFirMix = clamped;
                _currentFirMix = clamped;
                _firConvolver.DryWetMix = clamped;
                _firConvolver.LoadImpulse(leftIr, rightIr, normalizeEnergy: false, sourceLabel: sourceLabel, crossfade: _hasAnyAudioStreamed);
            }
        }
    }

    public void ApplyPreparedFirImpulse(PartitionedFirConvolver.PreparedImpulseSpec? prepared, double dryWetMix = 1.0)
    {
        double clamped = double.IsFinite(dryWetMix) ? Math.Clamp(dryWetMix, 0.0, 1.0) : 0.0;
        lock (_dspLock)
        {
            if (prepared is null)
            {
                _firConvolver.Clear();
                return;
            }
            _targetFirMix = clamped;
            if (!_hasAnyAudioStreamed)
            {
                _currentFirMix = clamped;
                _firConvolver.DryWetMix = clamped;
            }
            _firConvolver.ApplyPreparedImpulse(prepared, crossfade: _hasAnyAudioStreamed);
        }
    }

    public void ConfigureFirFromWav(string? wavPath, double dryWetMix = 1.0)
    {
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            lock (_dspLock)
            {
                _firConvolver.Clear();
            }
            return;
        }

        double clamped = double.IsFinite(dryWetMix) ? Math.Clamp(dryWetMix, 0.0, 1.0) : 0.0;
        // Perform all disk I/O, Sinc resampling, and FFT preparation outside _dspLock so RT render never stalls.
        var prepared = PartitionedFirConvolver.PrepareImpulseFromSofaOrWav(
            wavPath,
            normalizeEnergy: false,
            targetSampleRateHz: WaveFormat.SampleRate);
        lock (_dspLock)
        {
            _targetFirMix = clamped;
            _currentFirMix = clamped;
            _firConvolver.DryWetMix = clamped;
            _firConvolver.ApplyPreparedImpulse(prepared, crossfade: _hasAnyAudioStreamed);
        }
    }

    public void ConfigureDither(bool isEnabled, int targetBitDepth = 24, NoiseShapingMode? noiseShapingMode = null)
    {
        lock (_dspLock)
        {
            _dither.IsEnabled = isEnabled;
            _dither.TargetBitDepth = targetBitDepth;
            if (noiseShapingMode.HasValue)
            {
                _dither.NoiseShapingMode = noiseShapingMode.Value;
            }
        }
    }

    private bool IsIdentityLocked(int channels)
    {
        if (_bypass != _effectiveBypass || _currentBypassDryMix > 1e-6) return false;
        if (_nativeDsp.IsSettling()) return false;
        if (_currentIsoMix > 1e-6 || _iso226.HasActiveOrSettlingFilters) return false;
        if (_currentAbBypassMix > 1e-6) return false;

        bool abBypass = _gainMatchedBypass;
        bool anyEq = !abBypass && _hasActiveNonZeroFilter;
        bool anyIso = !abBypass && _iso226.IsEnabled && _iso226.VolumeAttenuationDb < -0.5;
        bool anyFir = !abBypass && _firConvolver.IsEnabled && _firConvolver.LoadedTapCount > 0;
        bool anyVst3 = !abBypass && _vst3Bridge.ActiveSlotCount > 0 && _vst3Bridge.IsWorkerConnected;
        bool anyCrossfeed = !abBypass && channels == 2 && _crossfeedEnabled;
        bool anyDelay = !abBypass && (_targetDelaySamplesL > 1e-4 || _targetDelaySamplesR > 1e-4 || _curDelaySamplesL > 1e-4 || _curDelaySamplesR > 1e-4);
        bool anyNightDrc = !abBypass && _nightDrcStrength > 0;
        bool anyBalanceMono = !abBypass && (Math.Abs(_balanceDb) > 1e-4
            || Math.Abs(_currentLeftBalanceGain - 1.0) > 1e-6
            || Math.Abs(_currentRightBalanceGain - 1.0) > 1e-6
            || _monoFold
            || _currentMonoMix > 1e-6);

        double targetGain = abBypass ? _targetGainMatchedBypassLinear : _targetPreampLinear;
        double currentGain = abBypass ? _currentGainMatchedBypassLinear : _currentPreampLinear;
        bool anyGain = Math.Abs(targetGain * _targetMasterLinear - 1.0) >= 1e-9
            || Math.Abs(currentGain * _currentMasterLinear - 1.0) >= 1e-9;
        bool runLimiter = _limiterEnabled && (_sourceIsResampler || anyEq || anyGain || anyIso || anyFir || anyVst3 || anyCrossfeed || anyNightDrc || abBypass);

        return !anyEq && !anyGain && !anyIso && !anyFir && !anyVst3 && !anyCrossfeed && !anyDelay && !anyNightDrc && !anyBalanceMono && !runLimiter;
    }

    public bool IsIdentityPassthrough
    {
        get
        {
            if (_effectiveBypass) return true;
            lock (_dspLock)
            {
                if (_bypass != _effectiveBypass || _currentBypassDryMix > 1e-6) return false;
                return IsIdentityLocked(Math.Max(WaveFormat.Channels, 1));
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        if (_segmentDoubleScratch.Length < count)
        {
            _segmentDoubleScratch = new double[count];
        }
        int read = ReadDoublesCore(_segmentDoubleScratch, 0, count, applyLegacyFloatDither: true);
        for (int i = 0; i < read; i++)
        {
            buffer[offset + i] = (float)_segmentDoubleScratch[i];
        }
        return read;
    }

    public int ReadDoubles(double[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        return ReadDoublesCore(buffer, offset, count, applyLegacyFloatDither: false);
    }

    private int ReadSourceDoubles(double[] buffer, int offset, int count)
    {
        if (_floatReadScratch.Length < count)
        {
            _floatReadScratch = new float[count];
        }
        int n = _source.Read(_floatReadScratch, 0, count);
        for (int i = 0; i < n; i++)
        {
            buffer[offset + i] = _floatReadScratch[i];
        }
        return n;
    }

    private int ReadDoublesCore(double[] buffer, int offset, int count, bool applyLegacyFloatDither)
    {
        int channels = Math.Max(WaveFormat.Channels, 1);
        if (TryServeSilenceHold(buffer, offset, count, channels))
        {
            return count;
        }

        int leadingZeroSamples = 0;
        if (_leadingSilenceFramesRemaining > 0)
        {
            lock (_dspLock)
            {
                if (_leadingSilenceFramesRemaining > 0)
                {
                    int framesRequested = count / channels;
                    int zeroFrames = Math.Min(framesRequested, _leadingSilenceFramesRemaining);
                    leadingZeroSamples = zeroFrames * channels;
                    Array.Clear(buffer, offset, leadingZeroSamples);
                    _leadingSilenceFramesRemaining -= zeroFrames;
                    if (leadingZeroSamples >= count)
                    {
                        return leadingZeroSamples;
                    }
                    offset += leadingZeroSamples;
                    count -= leadingZeroSamples;
                }
            }
        }

        if (_source is GaplessSampleProvider gapless)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                if (TryServeSilenceHold(buffer, offset + totalRead, count - totalRead, channels))
                {
                    totalRead = count;
                    break;
                }
                int want = count - totalRead;
                if (_floatReadScratch.Length < want)
                {
                    _floatReadScratch = new float[want];
                }
                int seg = gapless.ReadSegment(_floatReadScratch, 0, want);
                if (seg <= 0)
                {
                    int tail = TryFlushLimiterEofTail(buffer, offset + totalRead, want, channels, applyLegacyFloatDither);
                    if (tail > 0)
                    {
                        ApplyTransportFade(buffer, offset + totalRead, tail, channels);
                        totalRead += tail;
                        continue;
                    }
                    if (totalRead == 0 && leadingZeroSamples == 0)
                    {
                        _reachedEndOfStream = true;
                    }
                    break;
                }
                for (int i = 0; i < seg; i++)
                {
                    buffer[offset + totalRead + i] = _floatReadScratch[i];
                }
                if (!_effectiveBypass)
                {
                    ProcessSegmentDoubles(buffer, offset + totalRead, seg, applyLegacyFloatDither);
                }
                else
                {
                    lock (_dspLock)
                    {
                        _hasAnyAudioStreamed = true;
                        _nativeDsp.MarkProcessed();
                    }
                }
                ApplyTransportFade(buffer, offset + totalRead, seg, channels);
                totalRead += seg;
            }
            return leadingZeroSamples + totalRead;
        }

        int read = ReadSourceDoubles(buffer, offset, count);
        if (read <= 0)
        {
            int tail = TryFlushLimiterEofTail(buffer, offset, count, channels, applyLegacyFloatDither);
            if (tail > 0)
            {
                ApplyTransportFade(buffer, offset, tail, channels);
                return leadingZeroSamples + tail;
            }
            if (leadingZeroSamples == 0) _reachedEndOfStream = true;
            return leadingZeroSamples + read;
        }
        if (!_effectiveBypass)
        {
            ProcessSegmentDoubles(buffer, offset, read, applyLegacyFloatDither);
        }
        else
        {
            lock (_dspLock)
            {
                _hasAnyAudioStreamed = true;
                _nativeDsp.MarkProcessed();
            }
        }
        ApplyTransportFade(buffer, offset, read, channels);
        return leadingZeroSamples + read;
    }

    private int TryFlushLimiterEofTail(double[] buffer, int offset, int maxSamples, int channels, bool applyLegacyFloatDither)
    {
        int maxFrames = maxSamples / channels;
        if (maxFrames <= 0) return 0;

        int drainedFrames;
        lock (_dspLock)
        {
            if (_effectiveBypass)
            {
                return 0;
            }
            if (_drySegmentScratch.Length < maxSamples)
            {
                _drySegmentScratch = new double[maxSamples];
            }
            drainedFrames = _nativeDsp.DrainLimiterF64(_drySegmentScratch, maxFrames);
            if (drainedFrames <= 0)
            {
                return 0;
            }
            int samples = drainedFrames * channels;
            for (int i = 0; i < samples; i++)
            {
                double s = _drySegmentScratch[i];
                buffer[offset + i] = applyLegacyFloatDither ? _dither.ProcessSample(s, i % channels) : s;
            }
            return samples;
        }
    }

    private bool TryServeSilenceHold(double[] buffer, int offset, int sampleCount, int channels)
    {
        if (_transportFadeStateInt != (int)TransportFadeState.HoldingSilence)
        {
            return false;
        }
        lock (_dspLock)
        {
            if (_transportFadeState != TransportFadeState.HoldingSilence)
            {
                return false;
            }
            Array.Clear(buffer, offset, sampleCount);
            _transportSilenceEmittedFrames += sampleCount / channels;
            return true;
        }
    }

    private void ApplyTransportFade(double[] buffer, int offset, int sampleCount, int channels)
    {
        if (sampleCount <= 0 || _transportFadeStateInt == (int)TransportFadeState.SteadyFull) return;
        lock (_dspLock)
        {
            if (_transportFadeState == TransportFadeState.SteadyFull)
            {
                return;
            }

            int frameCount = sampleCount / channels;
            for (int frame = 0; frame < frameCount; frame++)
            {
                int baseIdx = offset + frame * channels;
                switch (_transportFadeState)
                {
                    case TransportFadeState.HoldingSilence:
                        for (int c = 0; c < channels; c++)
                        {
                            buffer[baseIdx + c] = 0.0;
                        }
                        _transportSilenceEmittedFrames++;
                        break;

                    case TransportFadeState.FadingOut:
                        _transportFadePosFrames++;
                        if (_transportFadePosFrames >= _transportFadeTotalFrames)
                        {
                            _transportFadeCurrentGain = 0.0;
                            _transportFadeState = TransportFadeState.HoldingSilence;
                            _transportFadeStateInt = (int)TransportFadeState.HoldingSilence;
                            for (int c = 0; c < channels; c++)
                            {
                                buffer[baseIdx + c] = 0.0;
                            }
                            _transportSilenceEmittedFrames++;
                        }
                        else
                        {
                            double tOut = _transportFadePosFrames / (double)_transportFadeTotalFrames;
                            double gainOut = _transportFadeStartGain * 0.5 * (1.0 + Math.Cos(Math.PI * tOut));
                            _transportFadeCurrentGain = gainOut;
                            for (int c = 0; c < channels; c++)
                            {
                                buffer[baseIdx + c] *= gainOut;
                            }
                        }
                        break;

                    case TransportFadeState.FadingIn:
                        _transportFadePosFrames++;
                        if (_transportFadePosFrames >= _transportFadeTotalFrames)
                        {
                            _transportFadeCurrentGain = 1.0;
                            _transportFadeState = TransportFadeState.SteadyFull;
                            _transportFadeStateInt = (int)TransportFadeState.SteadyFull;
                        }
                        else
                        {
                            double tIn = _transportFadePosFrames / (double)_transportFadeTotalFrames;
                            double gainIn = _transportFadeStartGain
                                + (1.0 - _transportFadeStartGain) * 0.5 * (1.0 - Math.Cos(Math.PI * tIn));
                            _transportFadeCurrentGain = gainIn;
                            for (int c = 0; c < channels; c++)
                            {
                                buffer[baseIdx + c] *= gainIn;
                            }
                        }
                        break;
                }
            }

            int remStart = frameCount * channels;
            if (remStart < sampleCount && _transportFadeState != TransportFadeState.SteadyFull)
            {
                double gf = _transportFadeState == TransportFadeState.HoldingSilence
                    ? 0.0
                    : _transportFadeCurrentGain;
                for (int i = remStart; i < sampleCount; i++)
                {
                    buffer[offset + i] *= gf;
                }
            }
        }
    }

    private void ProcessSegmentDoubles(double[] buffer, int offset, int read, bool applyLegacyFloatDither)
    {
        int channels = Math.Max(WaveFormat.Channels, 1);
        int frameCount = read / channels;
        if (frameCount <= 0) return;

        lock (_dspLock)
        {
            bool isFirstAudio = !_hasAnyAudioStreamed;
            _hasAnyAudioStreamed = true;
            if (IsIdentityLocked(channels))
            {
                _nativeDsp.MarkProcessed();
                return;
            }
            _hasActiveDspSamples = true;

            bool abBypass = _gainMatchedBypass;
            bool abActiveOrSettling = abBypass || _currentAbBypassMix > 1e-6;
            bool runWetBranch = !abBypass || _currentAbBypassMix < 1.0 - 1e-6;
            bool rampingBypass = _bypass != _effectiveBypass || _currentBypassDryMix > 1e-6;

            bool anyEq = runWetBranch && (_activeFilterCount > 0 || _nativeDsp.IsSettling());
            bool anyIso = runWetBranch && (_iso226Requested || _currentIsoMix > 1e-6 || _iso226.HasActiveOrSettlingFilters);
            bool anyFir = runWetBranch && _firConvolver.IsEnabled && _firConvolver.LoadedTapCount > 0;
            bool anyVst3 = runWetBranch && _vst3Bridge.ActiveSlotCount > 0 && _vst3Bridge.IsWorkerConnected;
            bool anyCrossfeed = runWetBranch && channels == 2 && _crossfeedEnabled;
            bool anyDelay = runWetBranch && (_targetDelaySamplesL > 1e-4 || _targetDelaySamplesR > 1e-4 || _curDelaySamplesL > 1e-4 || _curDelaySamplesR > 1e-4);
            bool anyNightDrc = runWetBranch && _nightDrcStrength > 0;
            bool anyBalanceMono = runWetBranch && (Math.Abs(_balanceDb) > 1e-4
                || Math.Abs(_currentLeftBalanceGain - 1.0) > 1e-6
                || Math.Abs(_currentRightBalanceGain - 1.0) > 1e-6
                || _monoFold
                || _currentMonoMix > 1e-6);

            double targetGain = abBypass ? _targetGainMatchedBypassLinear : _targetPreampLinear;
            double targetMaster = _targetMasterLinear;
            bool anyGain = Math.Abs(targetGain * targetMaster - 1.0) >= 1e-9
                || Math.Abs((abBypass ? _currentGainMatchedBypassLinear : _currentPreampLinear) * _currentMasterLinear - 1.0) >= 1e-9;
            bool runLimiter = !_bypass && _limiterEnabled
                && (_sourceIsResampler || _hasActiveNonZeroFilter || anyGain || (_iso226.IsEnabled && _iso226.VolumeAttenuationDb < -0.5)
                    || anyFir || anyVst3 || _crossfeedEnabled || anyNightDrc || abBypass);

            if (isFirstAudio)
            {
                _currentAbBypassMix = _targetAbBypassMix;
                _currentMonoMix = _targetMonoMix;
                _currentIsoMix = _targetIsoMix;
                _currentFirMix = _targetFirMix;
                _currentBypassDryMix = _targetBypassDryMix;
                _firConvolver.DryWetMix = _currentFirMix;
            }

            int usedSamples = frameCount * channels;
            if (_drySegmentScratch.Length < usedSamples) _drySegmentScratch = new double[usedSamples];
            if (_abSegmentScratch.Length < usedSamples) _abSegmentScratch = new double[usedSamples];

            bool needDryCopy = rampingBypass;
            bool needAbCopy = abActiveOrSettling;
            bool isoMixRamping = Math.Abs(_targetIsoMix - _currentIsoMix) > 1e-6 || (_currentIsoMix > 1e-6 && _currentIsoMix < 1.0 - 1e-6);
            bool firMixRamping = Math.Abs(_targetFirMix - _currentFirMix) > 1e-6;

            // Stage 1: Preamp + save Dry/AB references (ISO 226 runs at Stage 4.85 after Night DRC & Master Volume!)
            for (int f = 0; f < frameCount; f++)
            {
                _currentPreampLinear += (_targetPreampLinear - _currentPreampLinear) * _gainRampCoeff;
                if (Math.Abs(_targetPreampLinear - _currentPreampLinear) < 1e-6) _currentPreampLinear = _targetPreampLinear;
                _currentGainMatchedBypassLinear += (_targetGainMatchedBypassLinear - _currentGainMatchedBypassLinear) * _gainRampCoeff;
                if (Math.Abs(_targetGainMatchedBypassLinear - _currentGainMatchedBypassLinear) < 1e-6) _currentGainMatchedBypassLinear = _targetGainMatchedBypassLinear;

                int segBase = f * channels;
                int bufBase = offset + segBase;
                for (int c = 0; c < channels; c++)
                {
                    double raw = double.IsFinite(buffer[bufBase + c]) ? buffer[bufBase + c] : 0.0;
                    if (needDryCopy) _drySegmentScratch[segBase + c] = raw;
                    if (needAbCopy) _abSegmentScratch[segBase + c] = raw * _currentGainMatchedBypassLinear;
                    buffer[bufBase + c] = runWetBranch ? raw * _currentPreampLinear : _abSegmentScratch[segBase + c];
                }
            }

            // Copy working slice into offset=0 scratch when offset != 0 for native FFI pointer simplicity
            double[] workBuf;
            int workBase;
            if (offset == 0)
            {
                workBuf = buffer;
                workBase = 0;
            }
            else
            {
                if (_abSegmentScratch.Length < usedSamples * 2) { } // kept distinct
                // Reuse _segmentDoubleScratch only if buffer != _segmentDoubleScratch
                if (!ReferenceEquals(buffer, _segmentDoubleScratch))
                {
                    if (_segmentDoubleScratch.Length < usedSamples) _segmentDoubleScratch = new double[usedSamples];
                    Array.Copy(buffer, offset, _segmentDoubleScratch, 0, usedSamples);
                    workBuf = _segmentDoubleScratch;
                    workBase = 0;
                }
                else
                {
                    // Shift to start or slice via Span not pinnable with offset; pin &buffer[offset] via fixed below
                    workBuf = buffer;
                    workBase = offset;
                }
            }

            // If workBase != 0, process via pre-allocated offset=0 scratch (zero RT heap allocation)
            if (workBase != 0)
            {
                if (_offsetWorkScratch.Length < usedSamples) _offsetWorkScratch = new double[usedSamples];
                Array.Copy(workBuf, workBase, _offsetWorkScratch, 0, usedSamples);
                RunRustAndDesktopMiddleStages(_offsetWorkScratch, frameCount, channels, runWetBranch, anyEq, anyIso, anyFir, anyVst3, anyCrossfeed, anyDelay, anyNightDrc, anyBalanceMono, abActiveOrSettling, isoMixRamping, firMixRamping, rampingBypass, runLimiter, applyLegacyFloatDither);
                Array.Copy(_offsetWorkScratch, 0, buffer, offset, usedSamples);
            }
            else
            {
                RunRustAndDesktopMiddleStages(workBuf, frameCount, channels, runWetBranch, anyEq, anyIso, anyFir, anyVst3, anyCrossfeed, anyDelay, anyNightDrc, anyBalanceMono, abActiveOrSettling, isoMixRamping, firMixRamping, rampingBypass, runLimiter, applyLegacyFloatDither);
                if (!ReferenceEquals(workBuf, buffer))
                {
                    Array.Copy(workBuf, 0, buffer, offset, usedSamples);
                }
            }

            if (!_iso226Requested && _currentIsoMix <= 1e-6 && _iso226.IsEnabled)
            {
                _currentIsoMix = 0.0;
                _iso226.Configure(false, _iso226LastRefSplDb, _iso226LastVolDb);
            }
            if (_bypass && _currentBypassDryMix >= 1.0 - 1e-6)
            {
                _currentBypassDryMix = 1.0;
                _effectiveBypass = true;
            }
        }
    }

    private void RunRustAndDesktopMiddleStages(
        double[] work,
        int frameCount,
        int channels,
        bool runWetBranch,
        bool anyEq,
        bool anyIso,
        bool anyFir,
        bool anyVst3,
        bool anyCrossfeed,
        bool anyDelay,
        bool anyNightDrc,
        bool anyBalanceMono,
        bool abActiveOrSettling,
        bool isoMixRamping,
        bool firMixRamping,
        bool rampingBypass,
        bool runLimiter,
        bool applyLegacyFloatDither)
    {
        // Stage 2: Rust 64-bit DF2T Biquad PEQ
        if (runWetBranch && anyEq)
        {
            _nativeDsp.ProcessBiquadF64(work, frameCount);
        }

        // Desktop-only Stage 2.5: Partitioned FIR + VST3 bridge
        if (runWetBranch && (anyFir || firMixRamping))
        {
            for (int f = 0; f < frameCount; f++)
            {
                if (firMixRamping || Math.Abs(_targetFirMix - _currentFirMix) > 1e-6)
                {
                    _currentFirMix += (_targetFirMix - _currentFirMix) * _gainRampCoeff;
                    if (Math.Abs(_targetFirMix - _currentFirMix) < 1e-6) _currentFirMix = _targetFirMix;
                    _firConvolver.DryWetMix = _currentFirMix;
                }
                int b = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    if (anyFir) work[b + c] = _firConvolver.ProcessSample(work[b + c], c);
                }
            }
        }
        if (runWetBranch && anyVst3)
        {
            for (int f = 0; f < frameCount; f++)
            {
                int b = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    work[b + c] = _vst3Bridge.ProcessSample(work[b + c], c);
                }
            }
        }

        // Stage 3: Rust 4-model Crossfeed (with BS2B shelf comp + clickless model crossfade)
        if (runWetBranch && (anyCrossfeed || _nativeDsp.IsSettling()))
        {
            _nativeDsp.ProcessCrossfeedF64(work, frameCount, anyCrossfeed);
        }

        // Desktop-only Stage 3.5: L/R Microsecond Fractional Delay (Always-written buffer + 1st-order Thiran Allpass + clickless crossfade)
        {
            int dLen = _chanDelayBufL.Length;
            bool needDelayRead = runWetBranch && (anyDelay || _delaySwapFade > 1e-6);
            for (int f = 0; f < frameCount; f++)
            {
                int b = f * channels;
                int wPos = _chanDelayWritePos;
                double inL = double.IsFinite(work[b]) ? work[b] : 0.0;
                _chanDelayBufL[wPos] = inL;
                double inR = channels >= 2 ? (double.IsFinite(work[b + 1]) ? work[b + 1] : 0.0) : 0.0;
                if (channels >= 2)
                {
                    _chanDelayBufR[wPos] = inR;
                }
                if (needDelayRead)
                {
                    double outL = _curDelaySamplesL > 1e-4
                        ? ReadThiranAllpass(_chanDelayBufL, dLen, wPos, _delayIntL, _delayThiranAL, ref _delayThiranStateL)
                        : inL;
                    double outR = channels >= 2
                        ? (_curDelaySamplesR > 1e-4
                            ? ReadThiranAllpass(_chanDelayBufR, dLen, wPos, _delayIntR, _delayThiranAR, ref _delayThiranStateR)
                            : inR)
                        : 0.0;
                    if (_delaySwapFade > 1e-6)
                    {
                        double oldL = ReadThiranAllpass(_chanDelayBufL, dLen, wPos, _delayFadeOldIntL, _delayFadeOldAL, ref _delayFadeOldStateL);
                        outL += (oldL - outL) * _delaySwapFade;
                        if (channels >= 2)
                        {
                            double oldR = ReadThiranAllpass(_chanDelayBufR, dLen, wPos, _delayFadeOldIntR, _delayFadeOldAR, ref _delayFadeOldStateR);
                            outR += (oldR - outR) * _delaySwapFade;
                        }
                        _delaySwapFade += (0.0 - _delaySwapFade) * _gainRampCoeff;
                        if (_delaySwapFade <= 1e-6)
                        {
                            _delaySwapFade = 0.0;
                            _delayFadeOldStateL = 0.0;
                            _delayFadeOldStateR = 0.0;
                        }
                    }
                    work[b] = outL;
                    if (channels >= 2) work[b + 1] = outR;
                }
                _chanDelayWritePos = (wPos + 1) % dLen;
            }
        }

        // Stage 4: Rust Unified RMS Classical Night DRC
        if (runWetBranch && (anyNightDrc || _nativeDsp.IsSettling()))
        {
            _nativeDsp.ProcessNightDrcF64(work, frameCount, anyNightDrc);
        }

        // Stage 4.5 + 4.8: Balance/Mono, A/B Gain-Matched Blend, Master Volume (* SleepFade)
        double targetMaster = _targetMasterLinear;
        for (int f = 0; f < frameCount; f++)
        {
            int b = f * channels;
            if (runWetBranch && anyBalanceMono)
            {
                _currentLeftBalanceGain += (_leftBalanceGain - _currentLeftBalanceGain) * _gainRampCoeff;
                _currentRightBalanceGain += (_rightBalanceGain - _currentRightBalanceGain) * _gainRampCoeff;
                if (Math.Abs(_currentLeftBalanceGain - _leftBalanceGain) < 1e-7) _currentLeftBalanceGain = _leftBalanceGain;
                if (Math.Abs(_currentRightBalanceGain - _rightBalanceGain) < 1e-7) _currentRightBalanceGain = _rightBalanceGain;
                _currentMonoMix += (_targetMonoMix - _currentMonoMix) * _gainRampCoeff;
                if (Math.Abs(_currentMonoMix - _targetMonoMix) < 1e-7) _currentMonoMix = _targetMonoMix;

                if (channels >= 2)
                {
                    double l = work[b] * _currentLeftBalanceGain;
                    double r = work[b + 1] * _currentRightBalanceGain;
                    if (_currentMonoMix > 1e-7)
                    {
                        double m = 0.5 * (l + r);
                        l += (m - l) * _currentMonoMix;
                        r += (m - r) * _currentMonoMix;
                    }
                    work[b] = l;
                    work[b + 1] = r;
                }
                else
                {
                    work[b] *= _currentLeftBalanceGain;
                }
            }

            if (runWetBranch && abActiveOrSettling)
            {
                _currentAbBypassMix += (_targetAbBypassMix - _currentAbBypassMix) * _gainRampCoeff;
                if (Math.Abs(_currentAbBypassMix - _targetAbBypassMix) < 1e-6) _currentAbBypassMix = _targetAbBypassMix;
                double abMix = _currentAbBypassMix;
                if (abMix > 1e-6)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        work[b + c] += (_abSegmentScratch[b + c] - work[b + c]) * abMix;
                    }
                }
            }

            _currentMasterLinear += (targetMaster - _currentMasterLinear) * _gainRampCoeff;
            if (Math.Abs(targetMaster - _currentMasterLinear) < 1e-6) _currentMasterLinear = targetMaster;
            double mGain = _currentMasterLinear;

            // Stage 4.85: ISO 226 equal-loudness AFTER Night DRC & Master Volume
            // with HW-endpoint headroom guard so digital output never clips when HW volume handles attenuation.
            if (isoMixRamping || Math.Abs(_targetIsoMix - _currentIsoMix) > 1e-6)
            {
                _currentIsoMix += (_targetIsoMix - _currentIsoMix) * _gainRampCoeff;
                if (Math.Abs(_targetIsoMix - _currentIsoMix) < 1e-6) _currentIsoMix = _targetIsoMix;
            }
            bool applyIsoHere = runWetBranch && anyIso;
            double isoHeadroomGuard = 1.0;
            if (applyIsoHere && _hwVolumeAttenuationDb < -0.5)
            {
                double maxBoostDb = Math.Max(_iso226.ActiveLowBoostDb, _iso226.ActiveHighBoostDb);
                if (maxBoostDb > 0.01)
                {
                    isoHeadroomGuard = Math.Pow(10.0, -maxBoostDb / 20.0);
                }
            }
            for (int c = 0; c < channels; c++)
            {
                double s = work[b + c] * mGain;
                if (applyIsoHere)
                {
                    double isoOut = _iso226.ProcessSample(s * isoHeadroomGuard, c);
                    s = _currentIsoMix >= 1.0 - 1e-6 ? isoOut : s + (isoOut - s) * _currentIsoMix;
                }
                work[b + c] = s;
            }
        }

        // Stage 5: Rust 3 ms Lookahead 4x True Peak Limiter (transparent when runLimiter == false)
        _nativeDsp.ProcessLimiterF64(work, frameCount, runLimiter);

        // Stage 6: Bypass Dry Mix + Optional legacy float dither
        if (rampingBypass || applyLegacyFloatDither)
        {
            for (int f = 0; f < frameCount; f++)
            {
                if (rampingBypass)
                {
                    _currentBypassDryMix += (_targetBypassDryMix - _currentBypassDryMix) * _gainRampCoeff;
                    if (Math.Abs(_targetBypassDryMix - _currentBypassDryMix) < 1e-6) _currentBypassDryMix = _targetBypassDryMix;
                }
                int b = f * channels;
                double dryMix = _currentBypassDryMix;
                for (int c = 0; c < channels; c++)
                {
                    double s = work[b + c];
                    if (dryMix > 1e-7)
                    {
                        s += (_drySegmentScratch[b + c] - s) * dryMix;
                        if (dryMix >= 1.0 - 1e-6)
                        {
                            work[b + c] = _drySegmentScratch[b + c];
                            continue;
                        }
                    }
                    work[b + c] = applyLegacyFloatDither ? _dither.ProcessSample(s, c) : s;
                }
            }
        }
    }

    private static void ComputeThiranParams(double delaySamples, int bufLen, out int intDelay, out double thiranA)
    {
        double clamped = Math.Clamp(delaySamples, 0.0, bufLen - 4);
        if (clamped < 1e-4)
        {
            intDelay = 0;
            thiranA = 0.0;
            return;
        }
        // Choose integer delay so fractional part mu stays in [0.5, 1.5] when delay >= 0.5
        // (optimal stability & maximally flat group delay for 1st-order Thiran allpass).
        int dInt = clamped >= 0.5 ? Math.Max(0, (int)Math.Floor(clamped - 0.5)) : 0;
        double mu = clamped - dInt;
        intDelay = dInt;
        thiranA = (1.0 - mu) / (1.0 + mu);
    }

    private static double ReadThiranAllpass(double[] buf, int bufLen, int writePos, int intDelay, double a, ref double state)
    {
        int readIdx = writePos - intDelay;
        if (readIdx < 0) readIdx += bufLen;
        double x = buf[readIdx];
        if (Math.Abs(a) < 1e-12 && intDelay == 0)
        {
            state = x;
            return x;
        }
        double y = a * x + state;
        state = x - a * y;
        if (!double.IsFinite(state) || Math.Abs(state) < 1e-25) state = 0.0;
        return double.IsFinite(y) ? y : 0.0;
    }

    public static double SoftLimitSample(double normalized, double ceiling)
    {
        double c = Math.Clamp(double.IsFinite(ceiling) ? ceiling : 0.98, 0.1, 1.0);
        if (!double.IsFinite(normalized))
        {
            return double.IsNaN(normalized) ? 0.0 : (normalized > 0.0 ? c : -c);
        }
        // Strictly linear & 0.000% THD below ceiling; only catch samples strictly exceeding ceiling.
        return Math.Clamp(normalized, -c, c);
    }
}

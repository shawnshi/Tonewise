using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// 64-bit floating-point DSP stage supporting ReplayGain, anti-clipping preamp,
/// ISO 226 dynamic equal-loudness, dual-channel L/R 64-band Biquad PEQ,
/// partitioned FIR convolution, ±1 LSB TPDF dithering, and bit-perfect bypass.
/// </summary>
public sealed class DspSampleProvider : ISampleProvider, IDisposable
{
    private readonly ISampleProvider _source;
    private readonly Lock _dspLock = new();
    private readonly DualChannelBiquadNode _biquadNode = new();
    private readonly Iso226LoudnessNode _iso226;
    private readonly PartitionedFirConvolver _firConvolver;
    private readonly SandboxedVst3HostBridge _vst3Bridge = new();
    private readonly TpdfDitherProcessor _dither = new();

    private double _targetPreampLinear = 1.0;
    private double _currentPreampLinear = 1.0;
    private double _userMasterLinear = 1.0;
    private double _sleepFadeLinear = 1.0;
    private double _targetMasterLinear = 1.0;
    private double _currentMasterLinear = 1.0;
    private double _gainRampCoeff = 0.002;
    private bool _hasProcessedSamples;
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

    // Extended stereo acoustic stages (Gain-Matched A/B, Bauer Crossfeed, Balance/Mono, 3ms Lookahead Limiter)
    private bool _gainMatchedBypass;
    private double _rmsShiftDb;
    private double _targetGainMatchedBypassLinear = 1.0;
    private double _currentGainMatchedBypassLinear = 1.0;
    private bool _crossfeedEnabled;
    private double _targetCrossfeedMix;
    private double _currentCrossfeedMix;
    private double _lastCrossfeedCutoffHz = 700.0;
    private double _lastCrossfeedFeedDb = 4.5;
    private double _lastCrossfeedDelayMs = 0.28;
    private int _configuredSampleRateHz;
    private int _configuredChannels;
    private double _crossLpL;
    private double _crossLpR;
    private double _crossAlphaLp;
    private double _crossDirectGain = 1.0;
    private double _crossFeedGain;
    private int _crossDelaySamples = 12;
    private double[] _crossDelayBufL = new double[64];
    private double[] _crossDelayBufR = new double[64];
    private int _crossDelayPos;
    private double _balanceDb;
    private double _leftBalanceGain = 1.0;
    private double _rightBalanceGain = 1.0;
    private double _currentLeftBalanceGain = 1.0;
    private double _currentRightBalanceGain = 1.0;
    private bool _monoFold;
    private bool _limiterEnabled;
    private double _limiterCeilingDb = -0.2;
    private double _limiterCeilingLinear = Math.Pow(10.0, -0.2 / 20.0);
    private int _limiterDelaySamples = 144;
    private double[][] _limiterDelayBuf = [];
    private long[] _limiterDequePos = new long[162];
    private double[] _limiterDequeVal = new double[162];
    private int _limiterDequeCapacity = 162;
    private int _limiterDequeHead;
    private int _limiterDequeTail;
    private long _limiterSampleClock;
    private int _limiterDelayPos;
    private int _limiterBufferedFrames;
    private double[] _limiterAvgBuf = [];
    private int _limiterAvgPos;
    private double _limiterAvgSum;
    private double _limiterReleaseEnv = 1.0;
    private double _limiterAttackCoeff = 0.98;
    private double _limiterReleaseCoeff = 0.999;
    private double _currentLimiterMix;
    private double[] _frameWork = new double[8];
    private double[] _dryFrameWork = new double[8];
    private double[] _abFrameWork = new double[8];

    // 4x oversampled True Peak estimator (ITU-R BS.1770-4 style 12-tap x 3 fractional polyphase FIR)
    private const int TruePeakTaps = 12;
    private static readonly double[][] TruePeakSubPhases = BuildTruePeakPolyphaseTable();
    private double[][] _tpHistory = [];
    private int _tpPos;
    private double _peakTruePeakLinear;

    public DspSampleProvider(ISampleProvider source)
    {
        _source = source;
        _dither.NoiseShapingEnabled = true;
        int sr = Math.Max(source.WaveFormat.SampleRate, 8000);
        int ch = Math.Max(source.WaveFormat.Channels, 1);
        _iso226 = new Iso226LoudnessNode(sr, ch);
        _firConvolver = new PartitionedFirConvolver(ch);
        InitExtendedBuffersUnlocked(sr, ch, 700.0, 4.5, 0.28, -0.2);
    }

    private void InitExtendedBuffersUnlocked(
        int sampleRateHz,
        int channels,
        double crossfeedCutoffHz,
        double crossfeedFeedDb,
        double crossfeedDelayMs,
        double limiterCeilingDb)
    {
        _configuredSampleRateHz = sampleRateHz;
        _configuredChannels = channels;
        _lastCrossfeedCutoffHz = crossfeedCutoffHz;
        _lastCrossfeedFeedDb = crossfeedFeedDb;
        _lastCrossfeedDelayMs = crossfeedDelayMs;

        double cutoff = Math.Clamp(crossfeedCutoffHz, 450.0, 950.0);
        _crossAlphaLp = Math.Clamp(1.0 - Math.Exp(-2.0 * Math.PI * cutoff / sampleRateHz), 0.001, 0.999);
        double feedDb = Math.Clamp(crossfeedFeedDb, 1.5, 9.5);
        double rawFeed = Math.Pow(10.0, -feedDb / 20.0);
        double norm = 1.0 / Math.Sqrt(1.0 + rawFeed * rawFeed);
        _crossDirectGain = norm;
        _crossFeedGain = rawFeed * norm;
        _crossDelaySamples = Math.Clamp((int)Math.Round(Math.Clamp(crossfeedDelayMs, 0.15, 0.45) / 1000.0 * sampleRateHz), 1, 256);
        if (_crossDelayBufL.Length < _crossDelaySamples)
        {
            _crossDelayBufL = new double[_crossDelaySamples];
            _crossDelayBufR = new double[_crossDelaySamples];
        }
        Array.Clear(_crossDelayBufL);
        Array.Clear(_crossDelayBufR);
        _crossDelayPos = 0;
        _crossLpL = 0.0;
        _crossLpR = 0.0;

        _gainRampCoeff = 1.0 - Math.Exp(-1.0 / (0.012 * sampleRateHz));
        _limiterDelaySamples = Math.Clamp((int)Math.Round(0.003 * sampleRateHz), 8, 2048);
        if (_limiterDelayBuf.Length != channels || _limiterDelayBuf[0].Length < _limiterDelaySamples)
        {
            _limiterDelayBuf = new double[channels][];
            for (int c = 0; c < channels; c++)
            {
                _limiterDelayBuf[c] = new double[_limiterDelaySamples];
            }
        }
        else
        {
            for (int c = 0; c < channels; c++) Array.Clear(_limiterDelayBuf[c]);
        }
        int neededDequeCap = _limiterDelaySamples + 2;
        if (_limiterDequePos.Length < neededDequeCap)
        {
            _limiterDequePos = new long[neededDequeCap];
            _limiterDequeVal = new double[neededDequeCap];
        }
        _limiterDequeCapacity = Math.Max(neededDequeCap, _limiterDequePos.Length);
        _limiterDequeHead = 0;
        _limiterDequeTail = 0;
        _limiterSampleClock = 0;
        _limiterDelayPos = 0;
        _limiterBufferedFrames = 0;
        if (_limiterAvgBuf.Length < _limiterDelaySamples)
        {
            _limiterAvgBuf = new double[_limiterDelaySamples];
        }
        Array.Fill(_limiterAvgBuf, 1.0, 0, _limiterDelaySamples);
        _limiterAvgPos = 0;
        _limiterAvgSum = _limiterDelaySamples;
        _limiterReleaseEnv = 1.0;
        _limiterAttackCoeff = Math.Exp(-Math.Log(20.0) / Math.Max(_limiterDelaySamples, 1));
        _limiterReleaseCoeff = Math.Exp(-1.0 / (0.08 * sampleRateHz));
        _limiterCeilingLinear = Math.Pow(10.0, Math.Clamp(limiterCeilingDb, -3.0, -0.05) / 20.0);
        if (_dryFrameWork.Length < channels) _dryFrameWork = new double[channels];
        if (_abFrameWork.Length < channels) _abFrameWork = new double[channels];

        if (_tpHistory.Length != channels)
        {
            _tpHistory = new double[channels][];
            for (int c = 0; c < channels; c++)
            {
                _tpHistory[c] = new double[TruePeakTaps];
            }
        }
        else
        {
            for (int c = 0; c < channels; c++) Array.Clear(_tpHistory[c]);
        }
        _tpPos = 0;
        _peakTruePeakLinear = 0.0;
    }

    private void UpdateGainMatchedBypassLinearUnlocked()
    {
        double db = double.IsFinite(_lastReplayGainDb + _rmsShiftDb)
            ? Math.Clamp(_lastReplayGainDb + _rmsShiftDb, -24.0, 12.0)
            : 0.0;
        _targetGainMatchedBypassLinear = Math.Pow(10.0, db / 20.0);
        _currentGainMatchedBypassLinear = _targetGainMatchedBypassLinear;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool ReachedEndOfStream => _reachedEndOfStream;

    public void ResetEndOfStream() => _reachedEndOfStream = false;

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
                            _currentLimiterMix = 0.0;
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
            lock (_dspLock) return _biquadNode.TotalSpecCount;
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

    public bool NoiseShapingEnabled
    {
        get => _dither.NoiseShapingEnabled;
        set => _dither.NoiseShapingEnabled = value;
    }

    /// <summary>
    /// Returns the peak True Peak level (dBTP) observed since the last call and resets the accumulator.
    /// </summary>
    public double ReadAndResetPeakTruePeakDb()
    {
        double peak;
        lock (_dspLock)
        {
            peak = _peakTruePeakLinear;
            _peakTruePeakLinear = 0.0;
        }
        return peak > 1e-6 ? 20.0 * Math.Log10(peak) : -120.0;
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

    public void Configure(EqualizerApoProfile? profile, double replayGainDb)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        double effectiveDb = profile is not null
            ? profile.ComputeEffectivePreampDb(safeRg)
            : safeRg;
        if (!double.IsFinite(effectiveDb)) effectiveDb = 0.0;
        double linear = Math.Pow(10.0, effectiveDb / 20.0);
        double rmsShift = DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(profile, WaveFormat.SampleRate);

        lock (_dspLock)
        {
            _lastProfile = profile;
            _lastReplayGainDb = safeRg;
            EffectivePreampDb = effectiveDb;
            _targetPreampLinear = linear;
            if (!_hasProcessedSamples)
            {
                _currentPreampLinear = linear;
            }
            _rmsShiftDb = rmsShift;
            UpdateGainMatchedBypassLinearUnlocked();
            _biquadNode.Configure(profile, WaveFormat.SampleRate, WaveFormat.Channels, smoothTransition: _hasAnyAudioStreamed);
        }
    }

    public void SetReplayGainDb(double replayGainDb)
    {
        double safeRg = double.IsFinite(replayGainDb) ? Math.Clamp(replayGainDb, -48.0, 24.0) : 0.0;
        lock (_dspLock)
        {
            _lastReplayGainDb = safeRg;
            double effectiveDb = _lastProfile is not null
                ? _lastProfile.ComputeEffectivePreampDb(safeRg)
                : safeRg;
            if (!double.IsFinite(effectiveDb)) effectiveDb = 0.0;
            EffectivePreampDb = effectiveDb;
            double linear = Math.Pow(10.0, effectiveDb / 20.0);
            _targetPreampLinear = linear;
            if (!_hasProcessedSamples)
            {
                _currentPreampLinear = linear;
            }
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
        double limiterCeilingDb = -0.2)
    {
        int sr = Math.Max(WaveFormat.SampleRate, 8000);
        int ch = Math.Max(WaveFormat.Channels, 1);
        double safeCutoff = double.IsFinite(crossfeedCutoffHz) ? crossfeedCutoffHz : 700.0;
        double safeFeed = double.IsFinite(crossfeedFeedDb) ? crossfeedFeedDb : 4.5;
        double safeDelay = double.IsFinite(crossfeedDelayMs) ? crossfeedDelayMs : 0.28;
        double safeBalance = double.IsFinite(balanceDb) ? balanceDb : 0.0;
        double safeCeiling = double.IsFinite(limiterCeilingDb) ? limiterCeilingDb : -0.2;

        lock (_dspLock)
        {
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
            bool formatChanged = _configuredSampleRateHz != sr || _configuredChannels != ch || _limiterDelayBuf.Length != ch;
            bool crossDelayChanged = Math.Abs(_lastCrossfeedDelayMs - safeDelay) > 1e-4;
            bool crossTurnedOn = !_crossfeedEnabled && crossfeedEnabled;

            _crossfeedEnabled = crossfeedEnabled;
            _targetCrossfeedMix = crossfeedEnabled ? 1.0 : 0.0;
            if (!_hasAnyAudioStreamed)
            {
                _currentCrossfeedMix = _targetCrossfeedMix;
            }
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

            if (formatChanged)
            {
                InitExtendedBuffersUnlocked(sr, ch, safeCutoff, safeFeed, safeDelay, safeCeiling);
            }
            else
            {
                _lastCrossfeedCutoffHz = safeCutoff;
                _lastCrossfeedFeedDb = safeFeed;
                _lastCrossfeedDelayMs = safeDelay;

                double cutoff = Math.Clamp(safeCutoff, 450.0, 950.0);
                _crossAlphaLp = Math.Clamp(1.0 - Math.Exp(-2.0 * Math.PI * cutoff / sr), 0.001, 0.999);
                double feedDb = Math.Clamp(safeFeed, 1.5, 9.5);
                double rawFeed = Math.Pow(10.0, -feedDb / 20.0);
                double norm = 1.0 / Math.Sqrt(1.0 + rawFeed * rawFeed);
                _crossDirectGain = norm;
                _crossFeedGain = rawFeed * norm;

                if (crossDelayChanged || (crossTurnedOn && !_hasProcessedSamples))
                {
                    _crossDelaySamples = Math.Clamp((int)Math.Round(Math.Clamp(safeDelay, 0.15, 0.45) / 1000.0 * sr), 1, 256);
                    if (_crossDelayBufL.Length < _crossDelaySamples)
                    {
                        _crossDelayBufL = new double[_crossDelaySamples];
                        _crossDelayBufR = new double[_crossDelaySamples];
                    }
                    Array.Clear(_crossDelayBufL);
                    Array.Clear(_crossDelayBufR);
                    _crossDelayPos = 0;
                    _crossLpL = 0.0;
                    _crossLpR = 0.0;
                }

                _limiterCeilingLinear = Math.Pow(10.0, Math.Clamp(safeCeiling, -3.0, -0.05) / 20.0);
            }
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

    /// <summary>
    /// Master digital volume stage (applied after preamp/ReplayGain). Muted or 0% forces exact silence.
    /// </summary>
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
            if (!_hasProcessedSamples)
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

    private void ResetLimiterStateUnlocked()
    {
        for (int c = 0; c < _limiterDelayBuf.Length; c++)
        {
            Array.Clear(_limiterDelayBuf[c]);
        }
        _limiterDequeHead = 0;
        _limiterDequeTail = 0;
        _limiterSampleClock = 0;
        _limiterDelayPos = 0;
        _limiterBufferedFrames = 0;
        if (_limiterAvgBuf.Length >= _limiterDelaySamples)
        {
            Array.Fill(_limiterAvgBuf, 1.0, 0, _limiterDelaySamples);
        }
        _limiterAvgPos = 0;
        _limiterAvgSum = _limiterDelaySamples;
        _limiterReleaseEnv = 1.0;
        for (int c = 0; c < _tpHistory.Length; c++)
        {
            Array.Clear(_tpHistory[c]);
        }
        _tpPos = 0;
    }

    private void ResetFilterStatesUnlocked()
    {
        _biquadNode.Reset();
        _iso226.Reset();
        _firConvolver.ResetState();
        Array.Clear(_crossDelayBufL);
        Array.Clear(_crossDelayBufR);
        _crossDelayPos = 0;
        _crossLpL = 0.0;
        _crossLpR = 0.0;
        ResetLimiterStateUnlocked();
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
                _firConvolver.LoadImpulse(leftIr, rightIr, normalizeEnergy: true, sourceLabel: sourceLabel);
            }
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
        lock (_dspLock)
        {
            _targetFirMix = clamped;
            _currentFirMix = clamped;
            _firConvolver.DryWetMix = clamped;
            _firConvolver.LoadImpulseFromSofaOrWav(wavPath, normalizeEnergy: true, targetSampleRateHz: WaveFormat.SampleRate);
        }
    }

    public void ConfigureDither(bool isEnabled, int targetBitDepth = 24)
    {
        lock (_dspLock)
        {
            _dither.IsEnabled = isEnabled;
            _dither.TargetBitDepth = targetBitDepth;
        }
    }

    private bool IsIdentityLocked(int channels)
    {
        if (_bypass != _effectiveBypass || _currentBypassDryMix > 1e-6) return false;
        if (_currentLimiterMix > 1e-6) return false;
        if (_biquadNode.HasSettlingFilters) return false;
        if (_currentIsoMix > 1e-6 || _iso226.HasActiveOrSettlingFilters) return false;
        if (_currentAbBypassMix > 1e-6) return false;

        bool abBypass = _gainMatchedBypass;
        bool anyEq = !abBypass && _biquadNode.HasActiveNonZeroFilter;
        bool anyIso = !abBypass && _iso226.IsEnabled && _iso226.VolumeAttenuationDb < -0.5;
        bool anyFir = !abBypass && _firConvolver.IsEnabled && _firConvolver.LoadedTapCount > 0;
        bool anyVst3 = !abBypass && _vst3Bridge.ActiveSlotCount > 0 && _vst3Bridge.IsWorkerConnected;
        bool anyCrossfeed = !abBypass && channels == 2 && (_crossfeedEnabled || _currentCrossfeedMix > 1e-6);
        bool anyBalanceMono = !abBypass && (Math.Abs(_balanceDb) > 1e-4
            || Math.Abs(_currentLeftBalanceGain - 1.0) > 1e-6
            || Math.Abs(_currentRightBalanceGain - 1.0) > 1e-6
            || _monoFold
            || _currentMonoMix > 1e-6);

        double targetGain = abBypass ? _targetGainMatchedBypassLinear : _targetPreampLinear;
        double currentGain = abBypass ? _currentGainMatchedBypassLinear : _currentPreampLinear;
        bool anyGain = Math.Abs(targetGain * _targetMasterLinear - 1.0) >= 1e-9
            || Math.Abs(currentGain * _currentMasterLinear - 1.0) >= 1e-9;
        bool runLimiter = _limiterEnabled && (anyEq || anyGain || anyIso || anyFir || anyVst3 || anyCrossfeed || abBypass);

        return !anyEq && !anyGain && !anyIso && !anyFir && !anyVst3 && !anyCrossfeed && !anyBalanceMono && !runLimiter;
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
        int channels = Math.Max(WaveFormat.Channels, 1);
        if (TryServeSilenceHold(buffer, offset, count, channels))
        {
            return count;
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
                int seg = gapless.ReadSegment(buffer, offset + totalRead, count - totalRead);
                if (seg <= 0)
                {
                    if (totalRead == 0)
                    {
                        _reachedEndOfStream = true;
                    }
                    break;
                }
                if (!_effectiveBypass)
                {
                    ProcessSegment(buffer, offset + totalRead, seg);
                }
                else
                {
                    lock (_dspLock) { _hasAnyAudioStreamed = true; }
                }
                ApplyTransportFade(buffer, offset + totalRead, seg, channels);
                totalRead += seg;
            }
            return totalRead;
        }

        int read = _source.Read(buffer, offset, count);
        if (read <= 0)
        {
            _reachedEndOfStream = true;
            return read;
        }
        if (!_effectiveBypass)
        {
            ProcessSegment(buffer, offset, read);
        }
        else
        {
            lock (_dspLock) { _hasAnyAudioStreamed = true; }
        }
        ApplyTransportFade(buffer, offset, read, channels);
        return read;
    }

    private bool TryServeSilenceHold(float[] buffer, int offset, int sampleCount, int channels)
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
            // Element-wise zeroing required: NAudio's WaveBuffer aliases byte[] as float[], where
            // Array.Clear would zero byte counts instead of float sample counts.
            for (int i = 0; i < sampleCount; i++)
            {
                buffer[offset + i] = 0f;
            }
            _transportSilenceEmittedFrames += sampleCount / channels;
            return true;
        }
    }

    private void ApplyTransportFade(float[] buffer, int offset, int sampleCount, int channels)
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
                            buffer[baseIdx + c] = 0.0f;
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
                                buffer[baseIdx + c] = 0.0f;
                            }
                            _transportSilenceEmittedFrames++;
                        }
                        else
                        {
                            double tOut = _transportFadePosFrames / (double)_transportFadeTotalFrames;
                            double gainOut = _transportFadeStartGain * 0.5 * (1.0 + Math.Cos(Math.PI * tOut));
                            _transportFadeCurrentGain = gainOut;
                            float gf = (float)gainOut;
                            for (int c = 0; c < channels; c++)
                            {
                                buffer[baseIdx + c] *= gf;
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
                            float gf = (float)gainIn;
                            for (int c = 0; c < channels; c++)
                            {
                                buffer[baseIdx + c] *= gf;
                            }
                        }
                        break;
                }
            }

            // Handle any trailing odd samples if sampleCount is not a multiple of channels.
            int remStart = frameCount * channels;
            if (remStart < sampleCount && _transportFadeState != TransportFadeState.SteadyFull)
            {
                float gf = _transportFadeState == TransportFadeState.HoldingSilence
                    ? 0.0f
                    : (float)_transportFadeCurrentGain;
                for (int i = remStart; i < sampleCount; i++)
                {
                    buffer[offset + i] *= gf;
                }
            }
        }
    }

    private void ProcessSegment(float[] buffer, int offset, int read)
    {
        int channels = Math.Max(WaveFormat.Channels, 1);
        lock (_dspLock)
        {
            bool isFirstAudio = !_hasAnyAudioStreamed;
            _hasAnyAudioStreamed = true;
            if (IsIdentityLocked(channels))
            {
                return;
            }
            _hasProcessedSamples = true;

            bool abBypass = _gainMatchedBypass;
            bool abActiveOrSettling = abBypass || _currentAbBypassMix > 1e-6;
            bool runWetBranch = !abBypass || _currentAbBypassMix < 1.0 - 1e-6;
            bool rampingBypass = _bypass != _effectiveBypass || _currentBypassDryMix > 1e-6;

            bool anyEq = runWetBranch && (_biquadNode.TotalSpecCount > 0 || _biquadNode.HasSettlingFilters);
            bool anyIso = runWetBranch && (_iso226Requested || _currentIsoMix > 1e-6 || _iso226.HasActiveOrSettlingFilters);
            bool anyFir = runWetBranch && _firConvolver.IsEnabled && _firConvolver.LoadedTapCount > 0;
            bool anyVst3 = runWetBranch && _vst3Bridge.ActiveSlotCount > 0 && _vst3Bridge.IsWorkerConnected;
            bool anyCrossfeed = runWetBranch && channels == 2 && (_crossfeedEnabled || _currentCrossfeedMix > 1e-6);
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
                && (_biquadNode.HasActiveNonZeroFilter || anyGain || (_iso226.IsEnabled && _iso226.VolumeAttenuationDb < -0.5)
                    || anyFir || anyVst3 || _crossfeedEnabled || abBypass);

            if (isFirstAudio)
            {
                _currentLimiterMix = runLimiter ? 1.0 : 0.0;
                _currentAbBypassMix = _targetAbBypassMix;
                _currentMonoMix = _targetMonoMix;
                _currentIsoMix = _targetIsoMix;
                _currentFirMix = _targetFirMix;
                _currentBypassDryMix = _targetBypassDryMix;
                _firConvolver.DryWetMix = _currentFirMix;
            }

            bool needLimiterLoop = runLimiter || _currentLimiterMix > 1e-6;
            bool firMixRamping = Math.Abs(_targetFirMix - _currentFirMix) > 1e-6;
            bool isoMixRamping = Math.Abs(_targetIsoMix - _currentIsoMix) > 1e-6 || (_currentIsoMix > 1e-6 && _currentIsoMix < 1.0 - 1e-6);

            if (!needLimiterLoop && !anyCrossfeed && !anyBalanceMono && !abActiveOrSettling && !rampingBypass && !firMixRamping && !isoMixRamping)
            {
                for (int i = 0; i < read; i++)
                {
                    int ch = i % channels;
                    if (ch == 0)
                    {
                        _currentPreampLinear += (_targetPreampLinear - _currentPreampLinear) * _gainRampCoeff;
                        if (Math.Abs(_targetPreampLinear - _currentPreampLinear) < 1e-6) _currentPreampLinear = _targetPreampLinear;
                        _currentMasterLinear += (targetMaster - _currentMasterLinear) * _gainRampCoeff;
                        if (Math.Abs(targetMaster - _currentMasterLinear) < 1e-6) _currentMasterLinear = targetMaster;
                    }
                    double sample = (double.IsFinite(buffer[offset + i]) ? buffer[offset + i] : 0.0) * _currentPreampLinear;
                    if (anyIso) sample = _iso226.ProcessSample(sample, ch);
                    if (anyEq) sample = _biquadNode.ProcessSample(sample, ch);
                    if (anyFir) sample = _firConvolver.ProcessSample(sample, ch);
                    if (anyVst3) sample = _vst3Bridge.ProcessSample(sample, ch);
                    sample *= _currentMasterLinear;
                    double absS = Math.Abs(sample);
                    if (absS > _peakTruePeakLinear) _peakTruePeakLinear = absS;
                    if (absS > 0.965) sample = SoftLimitSample(sample, 0.995);
                    sample = _dither.ProcessSample(sample, ch);
                    buffer[offset + i] = (float)sample;
                }
                _biquadNode.PruneSettledSurplusFilters();
                return;
            }

            if (_frameWork.Length < channels) _frameWork = new double[channels];
            if (_dryFrameWork.Length < channels) _dryFrameWork = new double[channels];
            if (_abFrameWork.Length < channels) _abFrameWork = new double[channels];

            int frameCount = read / channels;
            double[] frameWork = _frameWork;
            double[] dryWork = _dryFrameWork;
            double[] abWork = _abFrameWork;

            for (int frame = 0; frame < frameCount; frame++)
            {
                _currentPreampLinear += (_targetPreampLinear - _currentPreampLinear) * _gainRampCoeff;
                if (Math.Abs(_targetPreampLinear - _currentPreampLinear) < 1e-6) _currentPreampLinear = _targetPreampLinear;
                _currentGainMatchedBypassLinear += (_targetGainMatchedBypassLinear - _currentGainMatchedBypassLinear) * _gainRampCoeff;
                if (Math.Abs(_targetGainMatchedBypassLinear - _currentGainMatchedBypassLinear) < 1e-6) _currentGainMatchedBypassLinear = _targetGainMatchedBypassLinear;
                _currentMasterLinear += (targetMaster - _currentMasterLinear) * _gainRampCoeff;
                if (Math.Abs(targetMaster - _currentMasterLinear) < 1e-6) _currentMasterLinear = targetMaster;

                if (abActiveOrSettling)
                {
                    _currentAbBypassMix += (_targetAbBypassMix - _currentAbBypassMix) * _gainRampCoeff;
                    if (Math.Abs(_currentAbBypassMix - _targetAbBypassMix) < 1e-6) _currentAbBypassMix = _targetAbBypassMix;
                }

                if (isoMixRamping || Math.Abs(_targetIsoMix - _currentIsoMix) > 1e-6)
                {
                    _currentIsoMix += (_targetIsoMix - _currentIsoMix) * _gainRampCoeff;
                    if (Math.Abs(_currentIsoMix - _targetIsoMix) < 1e-6) _currentIsoMix = _targetIsoMix;
                }

                if (firMixRamping || Math.Abs(_targetFirMix - _currentFirMix) > 1e-6)
                {
                    _currentFirMix += (_targetFirMix - _currentFirMix) * _gainRampCoeff;
                    if (Math.Abs(_currentFirMix - _targetFirMix) < 1e-6) _currentFirMix = _targetFirMix;
                    _firConvolver.DryWetMix = _currentFirMix;
                }

                if (rampingBypass)
                {
                    _currentBypassDryMix += (_targetBypassDryMix - _currentBypassDryMix) * _gainRampCoeff;
                    if (Math.Abs(_currentBypassDryMix - _targetBypassDryMix) < 1e-6) _currentBypassDryMix = _targetBypassDryMix;
                }

                int baseIdx = offset + frame * channels;
                for (int c = 0; c < channels; c++)
                {
                    double raw = double.IsFinite(buffer[baseIdx + c]) ? buffer[baseIdx + c] : 0.0;
                    dryWork[c] = raw;

                    if (_currentAbBypassMix > 1e-6)
                    {
                        abWork[c] = raw * _currentGainMatchedBypassLinear;
                    }

                    if (runWetBranch)
                    {
                        double sample = raw * _currentPreampLinear;
                        if (anyIso)
                        {
                            double isoOut = _iso226.ProcessSample(sample, c);
                            sample = _currentIsoMix >= 1.0 - 1e-6
                                ? isoOut
                                : sample + (isoOut - sample) * _currentIsoMix;
                        }
                        if (anyEq) sample = _biquadNode.ProcessSample(sample, c);
                        if (anyFir) sample = _firConvolver.ProcessSample(sample, c);
                        if (anyVst3) sample = _vst3Bridge.ProcessSample(sample, c);
                        frameWork[c] = sample;
                    }
                    else
                    {
                        frameWork[c] = abWork[c];
                    }
                }

                if (runWetBranch && anyCrossfeed)
                {
                    _currentCrossfeedMix += (_targetCrossfeedMix - _currentCrossfeedMix) * _gainRampCoeff;
                    if (_currentCrossfeedMix < 1e-6 && _targetCrossfeedMix == 0.0) _currentCrossfeedMix = 0.0;
                    double inL = double.IsFinite(frameWork[0]) ? frameWork[0] : 0.0;
                    double inR = double.IsFinite(frameWork[1]) ? frameWork[1] : 0.0;
                    _crossLpL += _crossAlphaLp * (inL - _crossLpL);
                    _crossLpR += _crossAlphaLp * (inR - _crossLpR);
                    if (!double.IsFinite(_crossLpL) || Math.Abs(_crossLpL) < 1e-25) _crossLpL = 0.0;
                    if (!double.IsFinite(_crossLpR) || Math.Abs(_crossLpR) < 1e-25) _crossLpR = 0.0;
                    double delayedR = _crossDelayBufR[_crossDelayPos];
                    double delayedL = _crossDelayBufL[_crossDelayPos];
                    _crossDelayBufL[_crossDelayPos] = _crossLpL;
                    _crossDelayBufR[_crossDelayPos] = _crossLpR;
                    _crossDelayPos = (_crossDelayPos + 1) % _crossDelaySamples;
                    double wetL = inL * _crossDirectGain + delayedR * _crossFeedGain;
                    double wetR = inR * _crossDirectGain + delayedL * _crossFeedGain;
                    double mix = _currentCrossfeedMix;
                    frameWork[0] = inL + (wetL - inL) * mix;
                    frameWork[1] = inR + (wetR - inR) * mix;
                }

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
                        double l = frameWork[0] * _currentLeftBalanceGain;
                        double r = frameWork[1] * _currentRightBalanceGain;
                        if (_currentMonoMix > 1e-7)
                        {
                            double m = 0.5 * (l + r);
                            l += (m - l) * _currentMonoMix;
                            r += (m - r) * _currentMonoMix;
                        }
                        frameWork[0] = l;
                        frameWork[1] = r;
                    }
                    else
                    {
                        frameWork[0] *= _currentLeftBalanceGain;
                    }
                }

                if (runWetBranch && _currentAbBypassMix > 1e-6)
                {
                    double abMix = _currentAbBypassMix;
                    for (int c = 0; c < channels; c++)
                    {
                        frameWork[c] = frameWork[c] + (abWork[c] - frameWork[c]) * abMix;
                    }
                }

                for (int c = 0; c < channels; c++)
                {
                    frameWork[c] *= _currentMasterLinear;
                }

                if (needLimiterLoop)
                {
                    double futurePeak = 0.0;
                    int tpIdx = _tpPos;
                    for (int c = 0; c < channels; c++)
                    {
                        double s = frameWork[c];
                        abWork[c] = s; // hold dry pre-delay sample in abWork while limiter primes/ramps
                        double delayed = _limiterDelayBuf[c][_limiterDelayPos];
                        _limiterDelayBuf[c][_limiterDelayPos] = s;
                        double absS = Math.Abs(s);
                        double tp = EstimateTruePeakUnlocked(s, c, tpIdx);
                        double peak = tp > absS ? tp : absS;
                        if (peak > futurePeak) futurePeak = peak;
                        frameWork[c] = delayed;
                    }
                    _tpPos = (tpIdx + 1) % TruePeakTaps;
                    _limiterDelayPos = (_limiterDelayPos + 1) % _limiterDelaySamples;
                    if (_limiterBufferedFrames < _limiterDelaySamples)
                    {
                        _limiterBufferedFrames++;
                    }

                    long clock = _limiterSampleClock++;
                    long minValidClock = clock - _limiterDelaySamples + 1;
                    int cap = _limiterDequeCapacity;
                    while (_limiterDequeHead != _limiterDequeTail && _limiterDequePos[_limiterDequeHead] < minValidClock)
                    {
                        _limiterDequeHead = (_limiterDequeHead + 1) % cap;
                    }
                    while (_limiterDequeHead != _limiterDequeTail)
                    {
                        int back = (_limiterDequeTail - 1 + cap) % cap;
                        if (_limiterDequeVal[back] <= futurePeak)
                        {
                            _limiterDequeTail = back;
                        }
                        else
                        {
                            break;
                        }
                    }
                    _limiterDequePos[_limiterDequeTail] = clock;
                    _limiterDequeVal[_limiterDequeTail] = futurePeak;
                    _limiterDequeTail = (_limiterDequeTail + 1) % cap;
                    double windowPeak = _limiterDequeVal[_limiterDequeHead];

                    double delayedPeak = 0.0;
                    for (int c = 0; c < channels; c++)
                    {
                        double absD = Math.Abs(frameWork[c]);
                        if (absD > delayedPeak) delayedPeak = absD;
                    }
                    double maxPeak = Math.Max(windowPeak, delayedPeak);
                    double rawGain = maxPeak > _limiterCeilingLinear
                        ? _limiterCeilingLinear / maxPeak
                        : 1.0;
                    _limiterReleaseEnv = rawGain < _limiterReleaseEnv
                        ? rawGain
                        : _limiterReleaseEnv * _limiterReleaseCoeff + rawGain * (1.0 - _limiterReleaseCoeff);

                    _limiterAvgSum -= _limiterAvgBuf[_limiterAvgPos];
                    _limiterAvgBuf[_limiterAvgPos] = _limiterReleaseEnv;
                    _limiterAvgSum += _limiterReleaseEnv;
                    _limiterAvgPos = (_limiterAvgPos + 1) % _limiterDelaySamples;
                    if (_limiterAvgPos == 0)
                    {
                        double exactSum = 0.0;
                        for (int k = 0; k < _limiterDelaySamples; k++) exactSum += _limiterAvgBuf[k];
                        _limiterAvgSum = exactSum;
                    }
                    double smoothGain = Math.Clamp(_limiterAvgSum / _limiterDelaySamples, 0.0, 1.0);

                    if (runLimiter)
                    {
                        if (_limiterBufferedFrames >= _limiterDelaySamples && _currentLimiterMix < 1.0)
                        {
                            _currentLimiterMix += (1.0 - _currentLimiterMix) * _gainRampCoeff;
                            if (1.0 - _currentLimiterMix < 1e-6) _currentLimiterMix = 1.0;
                        }
                    }
                    else
                    {
                        _currentLimiterMix += (0.0 - _currentLimiterMix) * _gainRampCoeff;
                        if (_currentLimiterMix <= 1e-6) _currentLimiterMix = 0.0;
                    }

                    double postLimiterTp = maxPeak * smoothGain;
                    if (postLimiterTp > _limiterCeilingLinear) postLimiterTp = _limiterCeilingLinear;
                    if (postLimiterTp > _peakTruePeakLinear && _currentLimiterMix > 1e-6) _peakTruePeakLinear = postLimiterTp;

                    for (int c = 0; c < channels; c++)
                    {
                        double limited = SoftLimitSample(frameWork[c] * smoothGain, _limiterCeilingLinear);
                        double outSample;
                        if (_currentLimiterMix >= 1.0 - 1e-7)
                        {
                            outSample = limited;
                        }
                        else if (_currentLimiterMix <= 1e-7)
                        {
                            double dryVal = abWork[c];
                            outSample = Math.Abs(dryVal) > 0.965 ? SoftLimitSample(dryVal, _limiterCeilingLinear) : dryVal;
                        }
                        else
                        {
                            double dryVal = abWork[c];
                            double safeDry = Math.Abs(dryVal) > 0.965 ? SoftLimitSample(dryVal, _limiterCeilingLinear) : dryVal;
                            outSample = safeDry + (limited - safeDry) * _currentLimiterMix;
                        }

                        if (_currentBypassDryMix > 1e-7)
                        {
                            outSample = outSample + (dryWork[c] - outSample) * _currentBypassDryMix;
                            buffer[baseIdx + c] = _currentBypassDryMix >= 1.0 - 1e-6
                                ? (float)dryWork[c]
                                : (float)_dither.ProcessSample(outSample, c);
                        }
                        else
                        {
                            buffer[baseIdx + c] = (float)_dither.ProcessSample(outSample, c);
                        }
                    }
                }
                else
                {
                    for (int c = 0; c < channels; c++)
                    {
                        double outSample = frameWork[c];
                        double absS = Math.Abs(outSample);
                        if (absS > _peakTruePeakLinear) _peakTruePeakLinear = absS;
                        if (absS > 0.965) outSample = SoftLimitSample(outSample, 0.995);

                        if (_currentBypassDryMix > 1e-7)
                        {
                            outSample = outSample + (dryWork[c] - outSample) * _currentBypassDryMix;
                            buffer[baseIdx + c] = _currentBypassDryMix >= 1.0 - 1e-6
                                ? (float)dryWork[c]
                                : (float)_dither.ProcessSample(outSample, c);
                        }
                        else
                        {
                            buffer[baseIdx + c] = (float)_dither.ProcessSample(outSample, c);
                        }
                    }
                }
            }

            if (!_iso226Requested && _currentIsoMix <= 1e-6 && _iso226.IsEnabled)
            {
                _currentIsoMix = 0.0;
                _iso226.Configure(false, _iso226LastRefSplDb, _iso226LastVolDb);
            }
            if (!runLimiter && _currentLimiterMix <= 1e-6 && _limiterBufferedFrames > 0)
            {
                _currentLimiterMix = 0.0;
                ResetLimiterStateUnlocked();
            }
            if (_bypass && _currentBypassDryMix >= 1.0 - 1e-6)
            {
                _currentBypassDryMix = 1.0;
                _effectiveBypass = true;
            }
            _biquadNode.PruneSettledSurplusFilters();

            int remStart = frameCount * channels;
            for (int i = remStart; i < read; i++)
            {
                int c = i % channels;
                double sample = (double.IsFinite(buffer[offset + i]) ? buffer[offset + i] : 0.0)
                    * (abBypass ? _currentGainMatchedBypassLinear : _currentPreampLinear);
                if (anyIso) sample = _iso226.ProcessSample(sample, c);
                if (anyEq) sample = _biquadNode.ProcessSample(sample, c);
                if (anyFir) sample = _firConvolver.ProcessSample(sample, c);
                if (anyVst3) sample = _vst3Bridge.ProcessSample(sample, c);
                sample *= _currentMasterLinear;
                if (runLimiter)
                {
                    sample = SoftLimitSample(sample, _limiterCeilingLinear);
                }
                else if (Math.Abs(sample) > 0.965)
                {
                    sample = SoftLimitSample(sample, 0.995);
                }
                buffer[offset + i] = (float)_dither.ProcessSample(sample, c);
            }
        }
    }

    private double EstimateTruePeakUnlocked(double sample, int channel, int writePos)
    {
        if (channel >= _tpHistory.Length) return Math.Abs(sample);
        double[] hist = _tpHistory[channel];
        hist[writePos] = sample;

        double maxAbs = Math.Abs(sample);
        for (int p = 0; p < 3; p++)
        {
            double[] taps = TruePeakSubPhases[p];
            double acc = 0.0;
            int idx = writePos;
            for (int k = 0; k < TruePeakTaps; k++)
            {
                acc += hist[idx] * taps[k];
                if (--idx < 0) idx = TruePeakTaps - 1;
            }
            double absAcc = Math.Abs(acc);
            if (absAcc > maxAbs) maxAbs = absAcc;
        }
        return maxAbs;
    }

    private static double[][] BuildTruePeakPolyphaseTable()
    {
        // 3 fractional sub-phases (0.25, 0.50, 0.75) of a 12-tap Kaiser-windowed sinc (beta = 6.5)
        // for ITU-R BS.1770-4 style 4x inter-sample True Peak detection.
        const double beta = 6.5;
        const int half = TruePeakTaps / 2;
        double invI0 = 1.0 / BesselI0(beta);
        double[][] table = new double[3][];
        for (int p = 0; p < 3; p++)
        {
            double mu = (p + 1) * 0.25;
            double[] taps = new double[TruePeakTaps];
            double sum = 0.0;
            for (int k = 0; k < TruePeakTaps; k++)
            {
                double x = (k - (half - 1)) - mu;
                double sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
                double norm = (x + half) / TruePeakTaps * 2.0 - 1.0;
                double arg = 1.0 - norm * norm;
                double win = arg > 0.0 ? BesselI0(beta * Math.Sqrt(arg)) * invI0 : 0.0;
                double w = sinc * win;
                taps[k] = w;
                sum += w;
            }
            double invSum = Math.Abs(sum) > 1e-12 ? 1.0 / sum : 1.0;
            for (int k = 0; k < TruePeakTaps; k++) taps[k] *= invSum;
            table[p] = taps;
        }
        return table;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double halfX = 0.5 * x;
        for (int k = 1; k <= 24; k++)
        {
            double ratio = halfX / k;
            term *= ratio * ratio;
            sum += term;
            if (term < 1e-15 * sum) break;
        }
        return sum;
    }

    public static double SoftLimitSample(double normalized, double ceiling)
    {
        double c = Math.Clamp(double.IsFinite(ceiling) ? ceiling : 0.98, 0.1, 1.0);
        if (!double.IsFinite(normalized))
        {
            return double.IsNaN(normalized) ? 0.0 : (normalized > 0.0 ? c : -c);
        }
        double knee = c * 0.97;
        double absX = Math.Abs(normalized);
        if (absX <= knee) return normalized;
        double headroom = c - knee;
        double shaped = knee + headroom * Math.Tanh((absX - knee) / headroom);
        return normalized >= 0.0 ? shaped : -shaped;
    }
}

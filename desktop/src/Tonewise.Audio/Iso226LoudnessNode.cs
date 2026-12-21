namespace Tonewise.Audio;

/// <summary>
/// ISO 226:2023 3-band dynamic equal-loudness contour compensator operating in 64-bit IEEE-754 double precision.
/// Computes perceptual deltas at 50 Hz, 160 Hz, and 10 kHz relative to 1 kHz (matching Rust <c>iso226.rs</c>),
/// applying clickless 95 Hz LowShelf + 175 Hz Peaking warmth + 11 kHz HighShelf filtering.
/// </summary>
public sealed class Iso226LoudnessNode
{
    private static readonly double[] Iso226Af = [0.440, 0.312, 0.250, 0.264];
    private static readonly double[] Iso226Lu = [-31.5, -13.3, 0.0, -7.8];
    private static readonly double[] Iso226Tf = [44.0, 15.2, 2.4, 13.9];

    private readonly int _sampleRateHz;
    private readonly int _channels;
    private bool _isEnabled;
    private double _referenceSplDb = 80.0;
    private double _volumeAttenuationDb;
    private BiquadFilter64? _lowShelf;
    private BiquadFilter64? _warmthPeak;
    private BiquadFilter64? _highShelf;

    public Iso226LoudnessNode(int sampleRateHz, int channels)
    {
        _sampleRateHz = Math.Max(sampleRateHz, 8000);
        _channels = Math.Max(channels, 1);
    }

    public bool IsEnabled => _isEnabled;
    public double ReferenceSplDb => _referenceSplDb;
    public double VolumeAttenuationDb => _volumeAttenuationDb;
    public double ActiveLowBoostDb { get; private set; }
    public double ActiveWarmthBoostDb { get; private set; }
    public double ActiveHighBoostDb { get; private set; }
    internal bool HasActiveOrSettlingFilters =>
        _lowShelf is not null || _warmthPeak is not null || _highShelf is not null;

    public static double SplAtAnchor(int anchorIndex, double phon)
    {
        int idx = Math.Clamp(anchorIndex, 0, 3);
        double lnSafe = Math.Clamp(phon, 0.0, 100.0);
        double af = Iso226Af[idx];
        double lu = Iso226Lu[idx];
        double tf = Iso226Tf[idx];
        double bf = Math.Pow(0.4 * Math.Pow(10.0, ((tf + lu) / 10.0) - 9.0), af);
        double termPhon = Math.Pow(10.0, 0.025 * lnSafe);
        double inner = 4.47e-3 * (termPhon - 1.15) + bf;
        if (!double.IsFinite(inner) || inner <= 0.0)
        {
            return lnSafe;
        }
        return ((10.0 / af) * Math.Log10(inner)) - lu + 94.0;
    }

    public static (double LowDb, double WarmthDb, double HighDb) ComputeIso226GainsDb(
        double referenceSplDb,
        double volumeAttenuationDb)
    {
        double refSpl = double.IsFinite(referenceSplDb) ? Math.Clamp(referenceSplDb, 70.0, 90.0) : 80.0;
        double volAtten = double.IsFinite(volumeAttenuationDb) ? Math.Clamp(volumeAttenuationDb, -60.0, 0.0) : 0.0;
        if (volAtten >= -0.5)
        {
            return (0.0, 0.0, 0.0);
        }
        double listeningPhon = Math.Clamp(refSpl + volAtten, 20.0, refSpl);
        double ref1k = SplAtAnchor(2, refSpl);
        double cur1k = SplAtAnchor(2, listeningPhon);

        double delta50 = (SplAtAnchor(0, listeningPhon) - cur1k) - (SplAtAnchor(0, refSpl) - ref1k);
        double delta160 = (SplAtAnchor(1, listeningPhon) - cur1k) - (SplAtAnchor(1, refSpl) - ref1k);
        double delta10k = (SplAtAnchor(3, listeningPhon) - cur1k) - (SplAtAnchor(3, refSpl) - ref1k);

        double lowDb = Math.Clamp(Math.Max(0.0, delta50) * 0.72, 0.0, 12.0);
        double warmthDb = Math.Clamp(Math.Max(0.0, delta160) * 0.45, 0.0, 3.0);
        double highDb = Math.Clamp(Math.Max(0.0, delta10k) * 2.05, 0.0, 4.0);
        return (lowDb, warmthDb, highDb);
    }

    public void Configure(bool isEnabled, double referenceSplDb, double volumeAttenuationDb)
    {
        double clampedSpl = double.IsFinite(referenceSplDb) ? Math.Clamp(referenceSplDb, 70.0, 90.0) : 80.0;
        double clampedVol = double.IsFinite(volumeAttenuationDb) ? Math.Clamp(volumeAttenuationDb, -60.0, 0.0) : 0.0;

        bool changed = _isEnabled != isEnabled
            || Math.Abs(_referenceSplDb - clampedSpl) > 0.05
            || Math.Abs(_volumeAttenuationDb - clampedVol) > 0.05;

        _isEnabled = isEnabled;
        _referenceSplDb = clampedSpl;
        _volumeAttenuationDb = clampedVol;

        if (!changed) return;

        if (!_isEnabled)
        {
            ActiveLowBoostDb = 0.0;
            ActiveWarmthBoostDb = 0.0;
            ActiveHighBoostDb = 0.0;
            _lowShelf = null;
            _warmthPeak = null;
            _highShelf = null;
            return;
        }

        if (_volumeAttenuationDb >= -0.5)
        {
            ActiveLowBoostDb = 0.0;
            ActiveWarmthBoostDb = 0.0;
            ActiveHighBoostDb = 0.0;
            if (_lowShelf is not null && _warmthPeak is not null && _highShelf is not null)
            {
                _lowShelf.UpdateCoefficients(new BiquadSpec(BiquadKind.LowShelf, 95.0, 0.0, 0.707), _sampleRateHz);
                _warmthPeak.UpdateCoefficients(new BiquadSpec(BiquadKind.Peaking, 175.0, 0.0, 0.9), _sampleRateHz);
                _highShelf.UpdateCoefficients(new BiquadSpec(BiquadKind.HighShelf, 11_000.0, 0.0, 0.707), _sampleRateHz);
            }
            return;
        }

        var (lowDb, warmthDb, highDb) = ComputeIso226GainsDb(_referenceSplDb, _volumeAttenuationDb);
        ActiveLowBoostDb = lowDb;
        ActiveWarmthBoostDb = warmthDb;
        ActiveHighBoostDb = highDb;

        var lowSpec = new BiquadSpec(BiquadKind.LowShelf, 95.0, ActiveLowBoostDb, 0.707);
        var warmthSpec = new BiquadSpec(BiquadKind.Peaking, 175.0, ActiveWarmthBoostDb, 0.9);
        var highSpec = new BiquadSpec(BiquadKind.HighShelf, 11_000.0, ActiveHighBoostDb, 0.707);
        if (_lowShelf is not null && _warmthPeak is not null && _highShelf is not null)
        {
            _lowShelf.UpdateCoefficients(lowSpec, _sampleRateHz);
            _warmthPeak.UpdateCoefficients(warmthSpec, _sampleRateHz);
            _highShelf.UpdateCoefficients(highSpec, _sampleRateHz);
        }
        else
        {
            // Seed at 0 dB with target (fc, Q) so poles never collapse from IDENTITY on sample 1.
            _lowShelf = new BiquadFilter64(new BiquadSpec(BiquadKind.LowShelf, 95.0, 0.0, 0.707), _sampleRateHz, _channels);
            _warmthPeak = new BiquadFilter64(new BiquadSpec(BiquadKind.Peaking, 175.0, 0.0, 0.9), _sampleRateHz, _channels);
            _highShelf = new BiquadFilter64(new BiquadSpec(BiquadKind.HighShelf, 11_000.0, 0.0, 0.707), _sampleRateHz, _channels);
            _lowShelf.UpdateCoefficients(lowSpec, _sampleRateHz);
            _warmthPeak.UpdateCoefficients(warmthSpec, _sampleRateHz);
            _highShelf.UpdateCoefficients(highSpec, _sampleRateHz);
        }
    }

    public double ProcessSample(double sample, int channel)
    {
        var ls = _lowShelf;
        var wp = _warmthPeak;
        var hs = _highShelf;
        if (!_isEnabled || ls is null || wp is null || hs is null)
        {
            return double.IsFinite(sample) ? sample : 0.0;
        }
        int safeCh = Math.Clamp(channel, 0, _channels - 1);
        double s = ls.ProcessSample(sample, safeCh);
        s = wp.ProcessSample(s, safeCh);
        double outSample = hs.ProcessSample(s, safeCh);
        if (_volumeAttenuationDb >= -0.5 && ls.IsSteadyIdentity && wp.IsSteadyIdentity && hs.IsSteadyIdentity)
        {
            _lowShelf = null;
            _warmthPeak = null;
            _highShelf = null;
        }
        return outSample;
    }

    public void Reset()
    {
        _lowShelf?.Reset();
        _warmthPeak?.Reset();
        _highShelf?.Reset();
    }
}

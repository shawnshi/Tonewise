using System.Globalization;

namespace Tonewise.Audio;

public enum BiquadKind
{
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
    Notch,
}

public enum BiquadChannelScope
{
    All = 0,
    Left = 1,
    Right = 2,
}

public sealed record BiquadSpec(
    BiquadKind Kind,
    double FrequencyHz,
    double GainDb,
    double Q,
    BiquadChannelScope Channel = BiquadChannelScope.All
);

public sealed record EqualizerApoProfile(
    double PreampDb,
    IReadOnlyList<BiquadSpec> Filters,
    string? BoundDeviceName = null,
    string? FirImpulsePath = null,
    bool EnableIso226 = false,
    double ReferenceSplDb = 80.0
)
{
    public const int MaxBandsPerChannel = 64;

    public double ComputeEffectivePreampDb(double replayGainDb, int sampleRateHz = 48000)
    {
        double safeRg = double.IsFinite(replayGainDb) ? replayGainDb : 0.0;
        double safePreamp = double.IsFinite(PreampDb) ? PreampDb : 0.0;
        double peakBoost = Math.Max(
            ComputeChannelPeakBoostDb(BiquadChannelScope.Left, sampleRateHz),
            ComputeChannelPeakBoostDb(BiquadChannelScope.Right, sampleRateHz));
        double rgEnvelope = safeRg - peakBoost;
        return Math.Min(rgEnvelope, safePreamp + safeRg);
    }

    private double ComputeChannelPeakBoostDb(BiquadChannelScope channelSide, int sampleRateHz)
    {
        var active = new List<BiquadFilter64>();
        double maxSingleGain = 0.0;
        foreach (var f in Filters)
        {
            if (f.Channel != BiquadChannelScope.All && f.Channel != channelSide) continue;
            bool isPass = f.Kind is BiquadKind.LowPass or BiquadKind.HighPass;
            double safeGain = double.IsFinite(f.GainDb) ? f.GainDb : 0.0;
            if (!isPass && Math.Abs(safeGain) <= 1e-4) continue;
            if (!isPass && safeGain > maxSingleGain) maxSingleGain = safeGain;
            active.Add(new BiquadFilter64(f, sampleRateHz, 1));
        }
        if (active.Count == 0) return 0.0;

        int fs = Math.Max(sampleRateHz, 8000);
        double fMin = Math.Log(10.0);
        double fMax = Math.Log(Math.Max(100.0, Math.Min(22000.0, fs * 0.48)));
        const int steps = 128;
        var freqs = new List<double>(steps + active.Count);
        for (int i = 0; i < steps; i++)
        {
            freqs.Add(Math.Exp(fMin + (fMax - fMin) * i / (steps - 1)));
        }
        foreach (var f in Filters)
        {
            if ((f.Channel == BiquadChannelScope.All || f.Channel == channelSide) && double.IsFinite(f.FrequencyHz))
            {
                freqs.Add(Math.Clamp(f.FrequencyHz, 10.0, fs * 0.49));
            }
        }

        double maxDb = maxSingleGain;
        foreach (double freq in freqs)
        {
            double mag = 1.0;
            foreach (var bq in active)
            {
                mag *= bq.MagnitudeAtHz(freq, fs);
            }
            if (mag > 1.0 && double.IsFinite(mag))
            {
                double db = 20.0 * Math.Log10(mag);
                if (db > maxDb) maxDb = db;
            }
        }
        return maxDb;
    }

    public static EqualizerApoProfile Parse(string text)
    {
        double preampDb = 0.0;
        var filters = new List<BiquadSpec>();
        var currentScope = BiquadChannelScope.All;
        int leftCount = 0;
        int rightCount = 0;
        string? boundDevice = null;
        string? firPath = null;
        bool enableIso226 = false;
        double refSpl = 80.0;

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (string.IsNullOrEmpty(line) || line.StartsWith('*')) continue;

            if (line.StartsWith('#'))
            {
                if (line.StartsWith("# Tonewise-Meta:", StringComparison.OrdinalIgnoreCase))
                {
                    ParseMetaHeader(
                        line["# Tonewise-Meta:".Length..],
                        ref boundDevice,
                        ref firPath,
                        ref enableIso226,
                        ref refSpl
                    );
                }
                continue;
            }

            if (line.StartsWith("Channel:", StringComparison.OrdinalIgnoreCase))
            {
                string chan = line["Channel:".Length..].Trim().ToUpperInvariant();
                currentScope = chan switch
                {
                    "L" or "1" or "LEFT" => BiquadChannelScope.Left,
                    "R" or "2" or "RIGHT" => BiquadChannelScope.Right,
                    _ => BiquadChannelScope.All,
                };
            }
            else if (line.StartsWith("Preamp:", StringComparison.OrdinalIgnoreCase))
            {
                string num = line["Preamp:".Length..].Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double db)
                    && double.IsFinite(db))
                {
                    preampDb = Math.Clamp(db, -48.0, 24.0);
                }
            }
            else if (TryExtractFilterPayload(line, out string payload))
            {
                string[] tokens = payload.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 4 || !tokens[0].Equals("ON", StringComparison.OrdinalIgnoreCase))
                    continue;

                BiquadKind? kind = tokens[1].ToUpperInvariant() switch
                {
                    "PK" or "PEQ" => BiquadKind.Peaking,
                    "LSC" or "LS" or "LSQ" => BiquadKind.LowShelf,
                    "HSC" or "HS" or "HSQ" => BiquadKind.HighShelf,
                    "LP" or "LPQ" => BiquadKind.LowPass,
                    "HP" or "HPQ" => BiquadKind.HighPass,
                    "NO" or "NOTCH" => BiquadKind.Notch,
                    _ => null,
                };
                if (kind is null) continue;

                double? fc = null;
                double gain = 0.0;
                double q = 0.707;
                for (int i = 2; i + 1 < tokens.Length;)
                {
                    if (tokens[i].Equals("Fc", StringComparison.OrdinalIgnoreCase))
                    {
                        string fcTok = tokens[i + 1].TrimEnd('H', 'h', 'Z', 'z');
                        if (double.TryParse(fcTok, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) && double.IsFinite(f) && f > 0.0)
                        {
                            fc = f;
                        }
                        i += 2;
                    }
                    else if (tokens[i].Equals("Gain", StringComparison.OrdinalIgnoreCase))
                    {
                        string gTok = tokens[i + 1].Replace("dB", "", StringComparison.OrdinalIgnoreCase);
                        if (double.TryParse(gTok, NumberStyles.Float, CultureInfo.InvariantCulture, out double g) && double.IsFinite(g))
                        {
                            gain = Math.Clamp(g, -48.0, 48.0);
                        }
                        i += 2;
                    }
                    else if (tokens[i].Equals("Q", StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(tokens[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double qv)
                        && double.IsFinite(qv)
                        && qv > 0.0)
                    {
                        q = Math.Clamp(qv, 0.05, 30.0);
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                if (fc is > 0 && double.IsFinite(fc.Value) && double.IsFinite(gain) && double.IsFinite(q))
                {
                    bool allow = currentScope switch
                    {
                        BiquadChannelScope.Left => leftCount < MaxBandsPerChannel,
                        BiquadChannelScope.Right => rightCount < MaxBandsPerChannel,
                        _ => leftCount < MaxBandsPerChannel && rightCount < MaxBandsPerChannel,
                    };
                    if (!allow) continue;

                    if (currentScope is BiquadChannelScope.All or BiquadChannelScope.Left) leftCount++;
                    if (currentScope is BiquadChannelScope.All or BiquadChannelScope.Right) rightCount++;

                    filters.Add(new BiquadSpec(kind.Value, fc.Value, gain, Math.Clamp(q, 0.05, 30.0), currentScope));
                }
            }
        }

        return new EqualizerApoProfile(preampDb, filters, boundDevice, firPath, enableIso226, refSpl);
    }

    private static void ParseMetaHeader(
        string metaBody,
        ref string? boundDevice,
        ref string? firPath,
        ref bool enableIso226,
        ref double refSpl)
    {
        foreach (string part in metaBody.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eqIdx = part.IndexOf('=');
            if (eqIdx <= 0) continue;
            string key = part[..eqIdx].Trim();
            string val = part[(eqIdx + 1)..].Trim();
            if (key.Equals("Device", StringComparison.OrdinalIgnoreCase))
            {
                boundDevice = string.IsNullOrWhiteSpace(val) ? null : val;
            }
            else if (key.Equals("FirPath", StringComparison.OrdinalIgnoreCase))
            {
                firPath = string.IsNullOrWhiteSpace(val) ? null : val;
            }
            else if (key.Equals("Iso226", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool iso))
            {
                enableIso226 = iso;
            }
            else if (key.Equals("RefSpl", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double spl))
            {
                refSpl = Math.Clamp(spl, 70.0, 90.0);
            }
        }
    }

    private static bool TryExtractFilterPayload(string line, out string payload)
    {
        payload = "";
        if (!line.StartsWith("Filter", StringComparison.OrdinalIgnoreCase)) return false;
        int colonIdx = line.IndexOf(':');
        if (colonIdx < 6) return false;
        ReadOnlySpan<char> mid = line.AsSpan(6, colonIdx - 6).Trim();
        if (!mid.IsEmpty)
        {
            foreach (char c in mid)
            {
                if (!char.IsAsciiDigit(c)) return false;
            }
        }
        payload = line[(colonIdx + 1)..];
        return true;
    }
}

/// <summary>
/// 64-bit IEEE-754 double-precision Direct Form II Transposed Biquad IIR filter.
/// </summary>
public sealed class BiquadFilter64
{
    private double _b0, _b1, _b2, _a1, _a2;
    private double _tb0, _tb1, _tb2, _ta1, _ta2;
    private double _db0, _db1, _db2, _da1, _da2;
    private int _rampRemaining;
    private bool _initialized;
    private readonly int _channels;
    private readonly double[] _z1;
    private readonly double[] _z2;

    public BiquadChannelScope ChannelScope { get; private set; }

    public BiquadFilter64(BiquadSpec spec, int sampleRateHz, int channels)
    {
        _channels = Math.Max(channels, 1);
        _z1 = new double[_channels];
        _z2 = new double[_channels];
        UpdateCoefficients(spec, sampleRateHz);
    }

    public void UpdateCoefficients(BiquadSpec spec, int sampleRateHz)
    {
        ChannelScope = spec.Channel;
        double fs = Math.Max(sampleRateHz, 8000);
        double rawFc = double.IsFinite(spec.FrequencyHz) ? spec.FrequencyHz : 1000.0;
        double rawQ = double.IsFinite(spec.Q) ? spec.Q : 0.707;
        double rawGain = double.IsFinite(spec.GainDb) ? spec.GainDb : 0.0;
        double fc = Math.Clamp(rawFc, 10.0, fs * 0.49);
        double w0 = 2.0 * Math.PI * fc / fs;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double q = Math.Clamp(rawQ, 0.05, 30.0);
        double alpha = sinW0 / (2.0 * q);
        double a = Math.Pow(10.0, Math.Clamp(rawGain, -48.0, 48.0) / 40.0);

        double b0, b1, b2, a0, a1, a2;
        switch (spec.Kind)
        {
            case BiquadKind.Peaking:
                b0 = 1.0 + alpha * a;
                b1 = -2.0 * cosW0;
                b2 = 1.0 - alpha * a;
                a0 = 1.0 + alpha / a;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha / a;
                break;
            case BiquadKind.LowShelf:
            {
                double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
                a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }
            case BiquadKind.HighShelf:
            {
                double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
                b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
                b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
                a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
                a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
                a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;
                break;
            }
            case BiquadKind.LowPass:
                b0 = (1.0 - cosW0) / 2.0;
                b1 = 1.0 - cosW0;
                b2 = (1.0 - cosW0) / 2.0;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;
            case BiquadKind.HighPass:
                b0 = (1.0 + cosW0) / 2.0;
                b1 = -(1.0 + cosW0);
                b2 = (1.0 + cosW0) / 2.0;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;
            case BiquadKind.Notch:
                b0 = 1.0;
                b1 = -2.0 * cosW0;
                b2 = 1.0;
                a0 = 1.0 + alpha;
                a1 = -2.0 * cosW0;
                a2 = 1.0 - alpha;
                break;
            default:
                b0 = 1.0; b1 = 0.0; b2 = 0.0; a0 = 1.0; a1 = 0.0; a2 = 0.0;
                break;
        }

        if (!double.IsFinite(a0) || Math.Abs(a0) < 1e-18 ||
            !double.IsFinite(b0) || !double.IsFinite(b1) || !double.IsFinite(b2) ||
            !double.IsFinite(a1) || !double.IsFinite(a2))
        {
            _tb0 = 1.0;
            _tb1 = 0.0;
            _tb2 = 0.0;
            _ta1 = 0.0;
            _ta2 = 0.0;
        }
        else
        {
            _tb0 = b0 / a0;
            _tb1 = b1 / a0;
            _tb2 = b2 / a0;
            _ta1 = a1 / a0;
            _ta2 = a2 / a0;
        }

        if (!_initialized)
        {
            _b0 = _tb0;
            _b1 = _tb1;
            _b2 = _tb2;
            _a1 = _ta1;
            _a2 = _ta2;
            _rampRemaining = 0;
            _initialized = true;
            return;
        }

        double maxDiff = Math.Max(
            Math.Abs(_tb0 - _b0),
            Math.Max(Math.Abs(_tb1 - _b1),
                Math.Max(Math.Abs(_tb2 - _b2), Math.Max(Math.Abs(_ta1 - _a1), Math.Abs(_ta2 - _a2)))));
        if (maxDiff < 1e-10)
        {
            _b0 = _tb0;
            _b1 = _tb1;
            _b2 = _tb2;
            _a1 = _ta1;
            _a2 = _ta2;
            _rampRemaining = 0;
            return;
        }

        int rampSamples = Math.Max(1, (int)Math.Round(0.015 * Math.Max(sampleRateHz, 8000)));
        _rampRemaining = rampSamples;
        _db0 = (_tb0 - _b0) / rampSamples;
        _db1 = (_tb1 - _b1) / rampSamples;
        _db2 = (_tb2 - _b2) / rampSamples;
        _da1 = (_ta1 - _a1) / rampSamples;
        _da2 = (_ta2 - _a2) / rampSamples;
    }

    public double ProcessSample(double x, int channel)
    {
        if ((uint)channel >= (uint)_channels)
        {
            return double.IsFinite(x) ? x : 0.0;
        }
        if (!double.IsFinite(x))
        {
            x = 0.0;
        }
        if (_rampRemaining > 0)
        {
            int stepChannel = (_channels > 1 && ChannelScope == BiquadChannelScope.Right) ? 1 : 0;
            if (channel == stepChannel || _channels == 1)
            {
                if (--_rampRemaining == 0)
                {
                    _b0 = _tb0;
                    _b1 = _tb1;
                    _b2 = _tb2;
                    _a1 = _ta1;
                    _a2 = _ta2;
                }
                else
                {
                    _b0 += _db0;
                    _b1 += _db1;
                    _b2 += _db2;
                    _a1 += _da1;
                    _a2 += _da2;
                }
            }
        }

        double y = _b0 * x + _z1[channel];
        double z1 = _b1 * x - _a1 * y + _z2[channel];
        double z2 = _b2 * x - _a2 * y;
        if (!double.IsFinite(y) || !double.IsFinite(z1) || !double.IsFinite(z2))
        {
            _z1[channel] = 0.0;
            _z2[channel] = 0.0;
            return 0.0;
        }
        if (Math.Abs(z1) < 1e-25 && Math.Abs(z2) < 1e-25)
        {
            _z1[channel] = 0.0;
            _z2[channel] = 0.0;
        }
        else
        {
            _z1[channel] = z1;
            _z2[channel] = z2;
        }
        return y;
    }

    public double MagnitudeAtHz(double freqHz, int sampleRateHz)
    {
        double w = 2.0 * Math.PI * freqHz / Math.Max(sampleRateHz, 8000);
        double cw = Math.Cos(w);
        double sw = Math.Sin(w);
        double c2w = Math.Cos(2.0 * w);
        double s2w = Math.Sin(2.0 * w);
        double numRe = _tb0 + _tb1 * cw + _tb2 * c2w;
        double numIm = -(_tb1 * sw + _tb2 * s2w);
        double denRe = 1.0 + _ta1 * cw + _ta2 * c2w;
        double denIm = -(_ta1 * sw + _ta2 * s2w);
        double numMag = Math.Sqrt(numRe * numRe + numIm * numIm);
        double denMag = Math.Sqrt(denRe * denRe + denIm * denIm);
        return denMag > 1e-12 ? numMag / denMag : 1.0;
    }

    public void Reset()
    {
        _b0 = _tb0;
        _b1 = _tb1;
        _b2 = _tb2;
        _a1 = _ta1;
        _a2 = _ta2;
        _rampRemaining = 0;
        Array.Clear(_z1);
        Array.Clear(_z2);
    }

    public bool IsSteadyIdentity =>
        _rampRemaining == 0
        && Math.Abs(_b0 - _tb0) < 1e-12
        && Math.Abs(_b1 - _tb1) < 1e-12
        && Math.Abs(_b2 - _tb2) < 1e-12
        && Math.Abs(_a1 - _ta1) < 1e-12
        && Math.Abs(_a2 - _ta2) < 1e-12
        && Math.Abs(_tb0 - 1.0) < 1e-12
        && Math.Abs(_tb1 - _ta1) < 1e-12
        && Math.Abs(_tb2 - _ta2) < 1e-12;

    private BiquadFilter64(BiquadChannelScope scope, int channels)
    {
        ChannelScope = scope;
        _channels = Math.Max(channels, 1);
        _z1 = new double[_channels];
        _z2 = new double[_channels];
        _b0 = _tb0 = 1.0;
    }

    public static BiquadFilter64 CreateIdentity(BiquadChannelScope scope, int channels) =>
        new(scope, channels);

    public void RampToIdentity(int sampleRateHz) =>
        UpdateCoefficients(new BiquadSpec(BiquadKind.Peaking, 1000.0, 0.0, 1.0, ChannelScope), sampleRateHz);
}

/// <summary>
/// Dual-channel 64-bit PEQ bank supporting stereo-linked (`All`) and independent `L`/`R` bands.
/// </summary>
public sealed class DualChannelBiquadNode
{
    private readonly List<BiquadFilter64> _leftChain = [];
    private readonly List<BiquadFilter64> _rightChain = [];
    private List<BiquadFilter64>[] _extraChains = [];
    private int _configuredSampleRateHz;
    private int _configuredChannels;
    private int _logicalLeftCount;
    private int _logicalRightCount;
    private int _logicalExtraCount;

    public int TotalSpecCount { get; private set; }
    public bool HasActiveNonZeroFilter { get; private set; }
    public int LeftBandCount => _leftChain.Count;
    public int RightBandCount => _rightChain.Count;

    public bool HasSettlingFilters
    {
        get
        {
            for (int i = 0; i < _leftChain.Count; i++)
            {
                if (!_leftChain[i].IsSteadyIdentity) return true;
            }
            for (int i = 0; i < _rightChain.Count; i++)
            {
                if (!_rightChain[i].IsSteadyIdentity) return true;
            }
            for (int ec = 0; ec < _extraChains.Length; ec++)
            {
                var chain = _extraChains[ec];
                for (int i = 0; i < chain.Count; i++)
                {
                    if (!chain[i].IsSteadyIdentity) return true;
                }
            }
            return false;
        }
    }

    public void Configure(EqualizerApoProfile? profile, int sampleRateHz, int channels, bool smoothTransition = false)
    {
        bool sameFormat = _configuredSampleRateHz == sampleRateHz && _configuredChannels == channels;

        if (profile is null)
        {
            TotalSpecCount = 0;
            HasActiveNonZeroFilter = false;
            _logicalLeftCount = 0;
            _logicalRightCount = 0;
            _logicalExtraCount = 0;
            if (smoothTransition && sameFormat)
            {
                foreach (var f in _leftChain) f.RampToIdentity(sampleRateHz);
                foreach (var f in _rightChain) f.RampToIdentity(sampleRateHz);
                foreach (var ch in _extraChains)
                {
                    foreach (var f in ch) f.RampToIdentity(sampleRateHz);
                }
                return;
            }

            _leftChain.Clear();
            _rightChain.Clear();
            _extraChains = [];
            _configuredSampleRateHz = sampleRateHz;
            _configuredChannels = channels;
            return;
        }

        var leftSpecs = new List<BiquadSpec>(profile.Filters.Count);
        var rightSpecs = new List<BiquadSpec>(profile.Filters.Count);
        var extraSpecs = new List<BiquadSpec>();
        bool anyActive = false;

        foreach (var spec in profile.Filters)
        {
            if ((double.IsFinite(spec.GainDb) && Math.Abs(spec.GainDb) > 1e-4)
                || spec.Kind is BiquadKind.LowPass or BiquadKind.HighPass or BiquadKind.Notch)
            {
                anyActive = true;
            }
            if (spec.Channel is BiquadChannelScope.All or BiquadChannelScope.Left) leftSpecs.Add(spec);
            if (spec.Channel is BiquadChannelScope.All or BiquadChannelScope.Right) rightSpecs.Add(spec);
            if (channels > 2 && spec.Channel == BiquadChannelScope.All) extraSpecs.Add(spec);
        }

        TotalSpecCount = profile.Filters.Count;
        HasActiveNonZeroFilter = anyActive;
        _logicalLeftCount = leftSpecs.Count;
        _logicalRightCount = rightSpecs.Count;
        _logicalExtraCount = extraSpecs.Count;
        int extraChCount = Math.Max(0, channels - 2);
        bool canHotUpdate = sameFormat
            && _leftChain.Count == leftSpecs.Count
            && _rightChain.Count == rightSpecs.Count
            && _extraChains.Length == extraChCount
            && (extraChCount == 0 || _extraChains[0].Count == extraSpecs.Count);

        if (canHotUpdate)
        {
            for (int i = 0; i < leftSpecs.Count; i++) _leftChain[i].UpdateCoefficients(leftSpecs[i], sampleRateHz);
            for (int i = 0; i < rightSpecs.Count; i++) _rightChain[i].UpdateCoefficients(rightSpecs[i], sampleRateHz);
            for (int ec = 0; ec < _extraChains.Length; ec++)
            {
                var ecChain = _extraChains[ec];
                for (int i = 0; i < extraSpecs.Count; i++) ecChain[i].UpdateCoefficients(extraSpecs[i], sampleRateHz);
            }
            return;
        }

        if (smoothTransition && sameFormat && _extraChains.Length == extraChCount)
        {
            ReconcileChainSmooth(_leftChain, leftSpecs, sampleRateHz);
            ReconcileChainSmooth(_rightChain, rightSpecs, sampleRateHz);
            for (int ec = 0; ec < _extraChains.Length; ec++)
            {
                ReconcileChainSmooth(_extraChains[ec], extraSpecs, sampleRateHz);
            }
            return;
        }

        _configuredSampleRateHz = sampleRateHz;
        _configuredChannels = channels;
        _leftChain.Clear();
        _rightChain.Clear();

        foreach (var s in leftSpecs) _leftChain.Add(new BiquadFilter64(s, sampleRateHz, channels: 1));
        foreach (var s in rightSpecs) _rightChain.Add(new BiquadFilter64(s, sampleRateHz, channels: 1));
        _extraChains = new List<BiquadFilter64>[extraChCount];
        for (int ec = 0; ec < extraChCount; ec++)
        {
            var chain = new List<BiquadFilter64>(extraSpecs.Count);
            foreach (var s in extraSpecs) chain.Add(new BiquadFilter64(s, sampleRateHz, channels: 1));
            _extraChains[ec] = chain;
        }
    }

    private static void ReconcileChainSmooth(List<BiquadFilter64> chain, List<BiquadSpec> specs, int sampleRateHz)
    {
        int oldCount = chain.Count;
        int common = Math.Min(oldCount, specs.Count);
        for (int i = 0; i < common; i++)
        {
            chain[i].UpdateCoefficients(specs[i], sampleRateHz);
        }
        for (int i = common; i < specs.Count; i++)
        {
            var filter = BiquadFilter64.CreateIdentity(specs[i].Channel, channels: 1);
            filter.UpdateCoefficients(specs[i], sampleRateHz);
            chain.Add(filter);
        }
        for (int i = specs.Count; i < oldCount; i++)
        {
            chain[i].RampToIdentity(sampleRateHz);
        }
    }

    public void PruneSettledSurplusFilters()
    {
        for (int i = _leftChain.Count - 1; i >= _logicalLeftCount; i--)
        {
            if (_leftChain[i].IsSteadyIdentity) _leftChain.RemoveAt(i);
        }
        for (int i = _rightChain.Count - 1; i >= _logicalRightCount; i--)
        {
            if (_rightChain[i].IsSteadyIdentity) _rightChain.RemoveAt(i);
        }
        for (int ec = 0; ec < _extraChains.Length; ec++)
        {
            var chain = _extraChains[ec];
            for (int i = chain.Count - 1; i >= _logicalExtraCount; i--)
            {
                if (chain[i].IsSteadyIdentity) chain.RemoveAt(i);
            }
        }
    }

    public double ProcessSample(double x, int channel)
    {
        List<BiquadFilter64>? chain;
        switch (channel)
        {
            case 0:
                chain = _leftChain;
                break;
            case 1:
                chain = _rightChain;
                break;
            default:
                int extraIdx = channel - 2;
                chain = (uint)extraIdx < (uint)_extraChains.Length ? _extraChains[extraIdx] : null;
                break;
        }
        if (chain is null) return double.IsFinite(x) ? x : 0.0;

        double sample = x;
        for (int i = 0; i < chain.Count; i++)
        {
            sample = chain[i].ProcessSample(sample, 0);
        }
        return sample;
    }

    public void Reset()
    {
        foreach (var f in _leftChain) f.Reset();
        foreach (var f in _rightChain) f.Reset();
        foreach (var ch in _extraChains)
        {
            foreach (var f in ch) f.Reset();
        }
    }
}

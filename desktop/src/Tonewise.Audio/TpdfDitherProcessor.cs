namespace Tonewise.Audio;

public enum NoiseShapingMode
{
    Off,
    Lipshitz2,
    Ath5th,
}

/// <summary>
/// ±1 LSB Triangular Probability Density Function (TPDF) dither with selectable
/// 2nd-order Lipshitz or sample-rate-adaptive 5th-order ATH psychoacoustic noise shaping
/// for 16-bit (and optional 24-bit) quantization.
/// </summary>
public sealed class TpdfDitherProcessor
{
    private const double LipshitzC1 = 1.623;
    private const double LipshitzC2 = -0.982;
    private const int MaxChannels = 8;

    private sealed record QuantConfig(int TargetBitDepth, double QuantScale, double Lsb);

    private ulong _rngState;
    private volatile bool _isEnabled = true;
    private int _noiseShapingMode = (int)NoiseShapingMode.Off;
    private int _sampleRateHz = 44100;
    private QuantConfig _quant = new(24, 1L << 23, 1.0 / (1L << 23));
    private readonly double[] _err1 = new double[MaxChannels];
    private readonly double[] _err2 = new double[MaxChannels];
    private readonly double[] _err3 = new double[MaxChannels];
    private readonly double[] _err4 = new double[MaxChannels];
    private readonly double[] _err5 = new double[MaxChannels];

    public TpdfDitherProcessor(int? deterministicSeed = null)
    {
        ulong seed = deterministicSeed.HasValue
            ? (uint)deterministicSeed.Value ^ 0x9E3779B97F4A7C15UL
            : (ulong)Random.Shared.NextInt64();
        _rngState = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public NoiseShapingMode NoiseShapingMode
    {
        get => (NoiseShapingMode)Volatile.Read(ref _noiseShapingMode);
        set => Volatile.Write(ref _noiseShapingMode, (int)value);
    }

    /// <summary>
    /// Backward-compatible toggle mapping <c>true</c> -> <see cref="NoiseShapingMode.Ath5th"/> and <c>false</c> -> <see cref="NoiseShapingMode.Off"/>.
    /// </summary>
    public bool NoiseShapingEnabled
    {
        get => NoiseShapingMode != NoiseShapingMode.Off;
        set
        {
            if (value)
            {
                if (NoiseShapingMode == NoiseShapingMode.Off)
                {
                    NoiseShapingMode = NoiseShapingMode.Ath5th;
                }
            }
            else
            {
                NoiseShapingMode = NoiseShapingMode.Off;
            }
        }
    }

    public int SampleRateHz
    {
        get => _sampleRateHz;
        set => _sampleRateHz = Math.Clamp(value, 8000, 768_000);
    }

    public bool IsNoiseShapingActive =>
        _isEnabled
        && NoiseShapingMode != NoiseShapingMode.Off
        && Volatile.Read(ref _quant).TargetBitDepth == 16;

    public int TargetBitDepth
    {
        get => Volatile.Read(ref _quant).TargetBitDepth;
        set
        {
            int depth = value switch
            {
                16 => 16,
                20 => 20,
                32 => 32,
                _ => 24,
            };
            double scale = 1L << (depth - 1);
            Volatile.Write(ref _quant, new QuantConfig(depth, scale, 1.0 / scale));
        }
    }

    public void Reset()
    {
        Array.Clear(_err1);
        Array.Clear(_err2);
        Array.Clear(_err3);
        Array.Clear(_err4);
        Array.Clear(_err5);
    }

    public double ProcessSample(double sample) => ProcessSample(sample, 0);

    public double ProcessSample(double sample, int channel)
    {
        if (!double.IsFinite(sample))
        {
            sample = 0.0;
        }
        var quant = Volatile.Read(ref _quant);
        if (!_isEnabled)
        {
            return Math.Clamp(sample, -1.0, 1.0 - quant.Lsb);
        }

        const double Inv2Pow53 = 1.0 / (1UL << 53);
        double u1 = ((NextUInt64() >> 11) * Inv2Pow53) - 0.5;
        double u2 = ((NextUInt64() >> 11) * Inv2Pow53) - 0.5;
        double dither = (u1 + u2) * quant.Lsb;

        var mode = (NoiseShapingMode)Volatile.Read(ref _noiseShapingMode);
        if (mode != NoiseShapingMode.Off && quant.TargetBitDepth == 16 && (uint)channel < MaxChannels)
        {
            double shaped;
            if (mode == NoiseShapingMode.Lipshitz2)
            {
                (double l1, double l2) = ResolveLipshitz2Coefficients(_sampleRateHz);
                shaped = sample + l1 * _err1[channel] + l2 * _err2[channel];
            }
            else
            {
                (double c1, double c2, double c3, double c4, double c5) = ResolveAth5thCoefficients(_sampleRateHz);
                shaped = sample
                    + c1 * _err1[channel]
                    + c2 * _err2[channel]
                    + c3 * _err3[channel]
                    + c4 * _err4[channel]
                    + c5 * _err5[channel];
            }

            double quantized = Math.Round((shaped + dither) * quant.QuantScale) * quant.Lsb;
            double err = shaped - quantized;
            double maxErr = 2.5 * quant.Lsb;
            if (!double.IsFinite(err) || Math.Abs(err) < 1e-25) err = 0.0;
            else if (err > maxErr) err = maxErr;
            else if (err < -maxErr) err = -maxErr;

            _err5[channel] = _err4[channel];
            _err4[channel] = _err3[channel];
            _err3[channel] = _err2[channel];
            _err2[channel] = _err1[channel];
            _err1[channel] = err;
            return Math.Clamp(quantized, -1.0, 1.0 - quant.Lsb);
        }

        return Math.Clamp(sample + dither, -1.0, 1.0 - quant.Lsb);
    }

    private static (double C1, double C2) ResolveLipshitz2Coefficients(int sampleRateHz) =>
        sampleRateHz switch
        {
            <= 50_000 => (LipshitzC1, LipshitzC2),
            <= 100_000 => (1.28, -0.58),
            _ => (0.95, -0.28),
        };

    // Wannamaker 5th-order psychoacoustic E-weighted / ATH noise shaper coefficients
    // with sample-rate-adaptive pole pullback for 96/192 kHz stability.
    private static (double C1, double C2, double C3, double C4, double C5) ResolveAth5thCoefficients(int sampleRateHz) =>
        sampleRateHz switch
        {
            <= 50_000 => (2.033, -2.165, 1.959, -1.590, 0.6149),
            <= 100_000 => (1.55, -0.95, 0.32, -0.05, 0.0),
            _ => (1.05, -0.35, 0.0, 0.0, 0.0),
        };

    private ulong NextUInt64()
    {
        ulong x = _rngState;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _rngState = x;
        return x * 0x2545F4914F6CDD1DUL;
    }
}

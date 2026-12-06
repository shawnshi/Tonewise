namespace Tonewise.Audio;

/// <summary>
/// ±1 LSB Triangular Probability Density Function (TPDF) dither with optional 2nd-order
/// psychoacoustic noise shaping for 16-bit quantization. Eliminates deterministic harmonic
/// truncation distortion when dropping from 64-bit DSP float to 16/24-bit DACs, and pushes
/// 16-bit quantization noise out of the ear's 2-5 kHz sensitivity band into ultrasonic frequencies.
/// </summary>
public sealed class TpdfDitherProcessor
{
    // 2nd-order E-weighted / Lipshitz psychoacoustic error-feedback coefficients:
    // NTF(z) = 1 - 1.623*z^-1 + 0.982*z^-2 (~ -15 dB noise reduction at 3 kHz, unconditionally BIBO stable).
    private const double ShapeC1 = 1.623;
    private const double ShapeC2 = -0.982;
    private const int MaxChannels = 8;

    private sealed record QuantConfig(int TargetBitDepth, double QuantScale, double Lsb);

    private ulong _rngState;
    private volatile bool _isEnabled = true;
    private volatile bool _noiseShapingEnabled;
    private QuantConfig _quant = new(24, 1L << 23, 1.0 / (1L << 23));
    private readonly double[] _err1 = new double[MaxChannels];
    private readonly double[] _err2 = new double[MaxChannels];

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

    /// <summary>
    /// Enables 2nd-order psychoacoustic noise shaping when <see cref="TargetBitDepth"/> is 16-bit.
    /// 20/24-bit outputs remain pure flat ±1 LSB TPDF dither.
    /// </summary>
    public bool NoiseShapingEnabled
    {
        get => _noiseShapingEnabled;
        set => _noiseShapingEnabled = value;
    }

    public bool IsNoiseShapingActive => _isEnabled && _noiseShapingEnabled && Volatile.Read(ref _quant).TargetBitDepth == 16;

    public int TargetBitDepth
    {
        get => Volatile.Read(ref _quant).TargetBitDepth;
        set
        {
            int depth = value switch
            {
                16 => 16,
                20 => 20,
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

        if (_noiseShapingEnabled && quant.TargetBitDepth == 16 && (uint)channel < MaxChannels)
        {
            double shaped = sample + ShapeC1 * _err1[channel] + ShapeC2 * _err2[channel];
            double quantized = Math.Round((shaped + dither) * quant.QuantScale) * quant.Lsb;
            double err = shaped - quantized;
            // Guard against NaN poisoning and clamp error feedback to prevent oscillation on saturation.
            double maxErr = 2.0 * quant.Lsb;
            if (!double.IsFinite(err) || Math.Abs(err) < 1e-25) err = 0.0;
            else if (err > maxErr) err = maxErr;
            else if (err < -maxErr) err = -maxErr;

            _err2[channel] = _err1[channel];
            _err1[channel] = err;
            return Math.Clamp(quantized, -1.0, 1.0 - quant.Lsb);
        }

        return Math.Clamp(sample + dither, -1.0, 1.0 - quant.Lsb);
    }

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

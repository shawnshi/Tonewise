using System.Collections.Concurrent;
using System.Numerics;
using NAudio.Wave;

namespace Tonewise.Audio;

public enum ResamplerPhaseMode
{
    LinearPhase,
    MinimumPhase,
    IntermediatePhase,
    Apodizing,
}

public enum UpsamplingMode
{
    Off,
    Integer2x,
    Integer4x,
    MaxIntegerMultiple,
}

/// <summary>
/// Zero-steady-state-allocation 128-tap 64-bit Kaiser-Windowed Sinc polyphase audio resampler (&gt;144 dB stopband).
/// Supports Linear-Phase, Minimum-Phase (FFT real-cepstrum), Intermediate-Phase, and Apodizing impulse filters,
/// plus family-locked integer-ratio exclusive upsampling.
/// </summary>
public sealed class HighPrecisionResamplerProvider : ISampleProvider
{
    private const int BaseTaps = 128;
    private const int MaxTaps = 1024;
    private const int PhaseSteps = 256;
    private const double KaiserBeta = 14.5; // > 144 dB stopband attenuation
    private const int OversampleFactor = PhaseSteps; // Exact 1:1 phase alignment (zero linear-interp spurs)
    private const int CepstrumFftSize = 131072;
    private const int MaxCachedTables = 16;

    private static readonly ConcurrentDictionary<(int InRate, int OutRate, ResamplerPhaseMode Mode, int Taps), double[][]> TableCache = new();

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _inRate;
    private readonly int _outRate;
    private readonly int _taps;
    private readonly int _halfTaps;
    private readonly double _step;
    private readonly double[][] _phaseTable; // [PhaseSteps + 1][_taps]
    private readonly double[] _interpWeights; // hoisted per-frame kernel interpolation buffer
    private readonly int _leadingZeroFrames;

    private float[] _inBuf;
    private int _inCountFrames;
    private double _srcPos;
    private bool _sourceEof;
    private int _tailFramesRemaining;
    private int _resetRequested;

    public HighPrecisionResamplerProvider(
        ISampleProvider source,
        int targetSampleRateHz,
        ResamplerPhaseMode phaseMode = ResamplerPhaseMode.LinearPhase)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (targetSampleRateHz < 8000 || targetSampleRateHz > 768_000)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSampleRateHz), "Target sample rate must be between 8000 and 768000 Hz.");
        }

        _channels = Math.Max(source.WaveFormat.Channels, 1);
        _inRate = Math.Max(source.WaveFormat.SampleRate, 1);
        _outRate = targetSampleRateHz;
        PhaseMode = phaseMode;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_outRate, _channels);

        _taps = ResolveTapCount(_inRate, _outRate, phaseMode);
        _halfTaps = _taps / 2;
        _step = (double)_inRate / _outRate;
        _phaseTable = GetOrBuildPolyphaseTable(_inRate, _outRate, phaseMode, _taps);
        _interpWeights = new double[_taps];
        _leadingZeroFrames = ResolveLeadingZeroFrames(phaseMode, _taps);

        // Pre-allocate input history + chunk buffer once (zero steady-state heap allocations)
        int initialBufferFrames = 4096 + _taps * 2;
        _inBuf = new float[initialBufferFrames * _channels];

        // Pre-seed leading zeros aligned to each phase mode's causal impulse peak so frame 0 is never truncated.
        _inCountFrames = _leadingZeroFrames;
        _srcPos = _halfTaps;
        _tailFramesRemaining = _taps;
    }

    private static int ResolveTapCount(int inRate, int outRate, ResamplerPhaseMode mode)
    {
        if (outRate >= inRate)
        {
            return BaseTaps;
        }
        // Scale tap count inversely with downsampling ratio (capped at 1024) so DXD 352.8->48 kHz
        // and 192->48 kHz keep crisp anti-aliasing stopbands and flat passband edges.
        double ratio = Math.Max(0.05, (double)outRate / inRate);
        int scaled = (int)Math.Ceiling(BaseTaps / ratio);
        if ((scaled & 1) != 0) scaled++;
        // Cap cepstral modes at 512 so CepstrumFftSize (131072) always accommodates Taps * PhaseSteps.
        int cap = mode is ResamplerPhaseMode.LinearPhase or ResamplerPhaseMode.Apodizing ? MaxTaps : 512;
        return Math.Clamp(scaled, BaseTaps, cap);
    }

    public static void PrewarmPolyphaseTable(int inRate, int outRate, ResamplerPhaseMode mode)
    {
        if (inRate > 0 && outRate > 0 && inRate != outRate)
        {
            int taps = ResolveTapCount(inRate, outRate, mode);
            _ = GetOrBuildPolyphaseTable(inRate, outRate, mode, taps);
        }
    }

    private static int ResolveLeadingZeroFrames(ResamplerPhaseMode mode, int taps) => mode switch
    {
        ResamplerPhaseMode.MinimumPhase => taps,
        ResamplerPhaseMode.IntermediatePhase => taps - taps / 4,
        _ => taps / 2,
    };

    public WaveFormat WaveFormat { get; }

    public int InputSampleRateHz => _inRate;

    public int OutputSampleRateHz => _outRate;

    public ResamplerPhaseMode PhaseMode { get; }

    /// <summary>
    /// Selects the highest same-family integer multiple output sample rate supported by the endpoint.
    /// Keeps 44.1 kHz and 48 kHz clock families strictly isolated.
    /// </summary>
    public static int ResolveIntegerUpsampleTargetRate(
        int sourceRateHz,
        UpsamplingMode mode,
        Func<int, bool> isRateSupported)
    {
        if (mode == UpsamplingMode.Off || sourceRateHz <= 0) return sourceRateHz;
        ArgumentNullException.ThrowIfNull(isRateSupported);

        int maxFactor = mode switch
        {
            UpsamplingMode.Integer2x => 2,
            UpsamplingMode.Integer4x => 4,
            UpsamplingMode.MaxIntegerMultiple => 16,
            _ => 1,
        };
        if (maxFactor <= 1) return sourceRateHz;

        int[] candidates;
        if (sourceRateHz % 44100 == 0)
        {
            candidates = [352_800, 176_400, 88_200];
        }
        else if (sourceRateHz % 48000 == 0)
        {
            candidates = [384_000, 192_000, 96_000];
        }
        else
        {
            return sourceRateHz;
        }

        long maxAllowedRate = (long)sourceRateHz * maxFactor;
        foreach (int candidate in candidates)
        {
            if (candidate > sourceRateHz && candidate <= maxAllowedRate)
            {
                try
                {
                    if (isRateSupported(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Probe next lower supported multiple
                }
            }
        }
        return sourceRateHz;
    }

    /// <summary>
    /// Resolves an exclusive-compatible fallback sample rate when the endpoint rejects the source's
    /// native rate (e.g. 352.8 kHz DXD/DSD or 384 kHz PCM on 192 kHz-max DACs), preferring exact
    /// same-clock-family integer divisors (2:1, 4:1, 8:1) before cross-family high-rate fallbacks so
    /// playback remains in WASAPI Exclusive / ASIO and bypasses Windows Shared Mixer &amp; OEM APOs.
    /// </summary>
    public static int ResolveExclusiveFallbackRate(
        int sourceRateHz,
        Func<int, bool> isRateSupported)
    {
        if (sourceRateHz <= 0) return sourceRateHz;
        ArgumentNullException.ThrowIfNull(isRateSupported);

        try
        {
            if (isRateSupported(sourceRateHz))
            {
                return sourceRateHz;
            }
        }
        catch
        {
            // Proceed to fallback candidates
        }

        // Tier 1: Exact same-clock-family integer decimation (e.g. 352.8 -> 176.4 -> 88.2 -> 44.1 kHz)
        for (int div = 2; div <= 16; div *= 2)
        {
            if (sourceRateHz % div != 0) continue;
            int candidate = sourceRateHz / div;
            if (candidate < 44_100) break;
            try
            {
                if (isRateSupported(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Probe next divisor
            }
        }

        // Tier 2: Highest supported standard audiophile rate across families (stays Exclusive, avoiding Shared APOs)
        ReadOnlySpan<int> standardRates = [192_000, 176_400, 96_000, 88_200, 48_000, 44_100];
        foreach (int candidate in standardRates)
        {
            if (candidate == sourceRateHz) continue;
            try
            {
                if (isRateSupported(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Probe next standard rate
            }
        }

        return sourceRateHz;
    }

    /// <summary>
    /// Thread-safe reset request (safe to call from UI thread during Seek while WASAPI audio thread pulls Read).
    /// </summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _resetRequested, 1);
    }

    private void ApplyPendingResetOnAudioThread()
    {
        Array.Clear(_inBuf);
        _inCountFrames = _leadingZeroFrames;
        _srcPos = _halfTaps;
        _sourceEof = false;
        _tailFramesRemaining = _taps;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        if (Interlocked.Exchange(ref _resetRequested, 0) != 0)
        {
            ApplyPendingResetOnAudioThread();
        }
        if (_inRate == _outRate)
        {
            return _source.Read(buffer, offset, count);
        }

        int requestedFrames = count / _channels;
        if (requestedFrames <= 0) return 0;

        int outFrames = 0;
        int taps = _taps;
        int halfTaps = _halfTaps;
        double[] weights = _interpWeights;
        while (outFrames < requestedFrames)
        {
            int intPos = (int)Math.Floor(_srcPos);
            int neededFrames = intPos + halfTaps + 1;

            if (neededFrames > _inCountFrames)
            {
                if (!RefillInputBuffer(neededFrames))
                {
                    break;
                }
                intPos = (int)Math.Floor(_srcPos);
                neededFrames = intPos + halfTaps + 1;
                if (neededFrames > _inCountFrames)
                {
                    break;
                }
            }

            double frac = _srcPos - intPos;
            double scaledPhase = frac * PhaseSteps;
            int phaseIdx = (int)scaledPhase;
            if (phaseIdx >= PhaseSteps) phaseIdx = PhaseSteps - 1;
            double phaseFrac = scaledPhase - phaseIdx;

            double[] c0 = _phaseTable[phaseIdx];
            double[] c1 = _phaseTable[phaseIdx + 1];
            // Hoist kernel phase interpolation out of the channel loop.
            for (int k = 0; k < taps; k++)
            {
                weights[k] = c0[k] + (c1[k] - c0[k]) * phaseFrac;
            }

            int startFrame = intPos - halfTaps + 1;
            int outBase = offset + outFrames * _channels;

            for (int ch = 0; ch < _channels; ch++)
            {
                double acc = 0.0;
                int sampleIdx = startFrame * _channels + ch;
                for (int k = 0; k < taps; k++)
                {
                    acc += _inBuf[sampleIdx] * weights[k];
                    sampleIdx += _channels;
                }
                if (!double.IsFinite(acc)) acc = 0.0;
                buffer[outBase + ch] = (float)acc;
            }

            _srcPos += _step;
            outFrames++;
        }

        return outFrames * _channels;
    }

    private bool RefillInputBuffer(int neededFrames)
    {
        // Shift consumed frames out, keeping (_halfTaps - 1) lookback frames before floor(_srcPos)
        int intPos = (int)Math.Floor(_srcPos);
        int keepFromFrame = Math.Max(0, intPos - _halfTaps + 1);
        if (keepFromFrame > 0)
        {
            if (keepFromFrame <= _inCountFrames)
            {
                int remainFrames = _inCountFrames - keepFromFrame;
                if (remainFrames > 0)
                {
                    Array.Copy(_inBuf, keepFromFrame * _channels, _inBuf, 0, remainFrames * _channels);
                }
                _inCountFrames = remainFrames;
                _srcPos -= keepFromFrame;
                neededFrames -= keepFromFrame;
            }
            else
            {
                int framesToSkip = keepFromFrame - _inCountFrames;
                _inCountFrames = 0;
                _srcPos -= keepFromFrame;
                neededFrames -= keepFromFrame;
                while (framesToSkip > 0 && !_sourceEof)
                {
                    int maxChunkFrames = Math.Max(1, _inBuf.Length / _channels);
                    int wantFrames = Math.Min(framesToSkip, maxChunkFrames);
                    int skippedSamples = _source.Read(_inBuf, 0, wantFrames * _channels);
                    int skippedFrames = skippedSamples / _channels;
                    if (skippedFrames <= 0)
                    {
                        _sourceEof = true;
                        break;
                    }
                    framesToSkip -= skippedFrames;
                }
            }
        }

        int maxFrames = _inBuf.Length / _channels;
        if (neededFrames > maxFrames)
        {
            int newCapFrames = Math.Max(neededFrames + 2048, maxFrames * 2);
            var resized = new float[newCapFrames * _channels];
            if (_inCountFrames > 0)
            {
                Array.Copy(_inBuf, 0, resized, 0, _inCountFrames * _channels);
            }
            _inBuf = resized;
            maxFrames = newCapFrames;
        }

        while (_inCountFrames < neededFrames)
        {
            if (_sourceEof)
            {
                if (_tailFramesRemaining <= 0)
                {
                    return false;
                }
                int padFrames = Math.Min(_tailFramesRemaining, maxFrames - _inCountFrames);
                Array.Clear(_inBuf, _inCountFrames * _channels, padFrames * _channels);
                _inCountFrames += padFrames;
                _tailFramesRemaining -= padFrames;
                continue;
            }

            int freeFrames = maxFrames - _inCountFrames;
            if (freeFrames <= 0) break;

            int samplesToRead = Math.Min(freeFrames, 2048) * _channels;
            int readSamples = _source.Read(_inBuf, _inCountFrames * _channels, samplesToRead);
            if (readSamples <= 0)
            {
                _sourceEof = true;
                continue;
            }

            int readFrames = readSamples / _channels;
            if (readFrames <= 0)
            {
                _sourceEof = true;
                continue;
            }
            _inCountFrames += readFrames;
        }

        return _inCountFrames >= neededFrames;
    }

    private static double[][] GetOrBuildPolyphaseTable(int inRate, int outRate, ResamplerPhaseMode mode, int taps)
    {
        var key = (inRate, outRate, mode, taps);
        if (TableCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        double ratio = Math.Min(1.0, (double)outRate / inRate);
        double cutoff = mode == ResamplerPhaseMode.Apodizing ? ratio * 0.875 : ratio * 0.94;
        double[][] built = mode is ResamplerPhaseMode.LinearPhase or ResamplerPhaseMode.Apodizing
            ? BuildLinearPolyphaseTable(cutoff, taps)
            : BuildCepstralPolyphaseTable(cutoff, taps, intermediate: mode == ResamplerPhaseMode.IntermediatePhase);

        if (TableCache.Count >= MaxCachedTables)
        {
            TableCache.Clear();
        }
        TableCache.TryAdd(key, built);
        return built;
    }

    private static double[][] BuildLinearPolyphaseTable(double cutoff, int taps)
    {
        int halfTaps = taps / 2;
        double[][] table = new double[PhaseSteps + 1][];
        double i0Beta = BesselI0(KaiserBeta);

        for (int p = 0; p <= PhaseSteps; p++)
        {
            double frac = (double)p / PhaseSteps;
            double[] coeffs = new double[taps];
            double sum = 0.0;

            for (int k = 0; k < taps; k++)
            {
                double x = (k - (halfTaps - 1)) - frac;
                double normPos = x / halfTaps;
                double w = Math.Abs(normPos) >= 1.0
                    ? 0.0
                    : BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - normPos * normPos))) / i0Beta;
                double s = Sinc(x * cutoff) * cutoff;
                double val = s * w;
                coeffs[k] = val;
                sum += val;
            }

            NormalizeDcGain(coeffs, sum);
            table[p] = coeffs;
        }

        return table;
    }

    private static double[][] BuildCepstralPolyphaseTable(double cutoff, int taps, bool intermediate)
    {
        int halfTaps = taps / 2;
        // Build oversampled symmetric Kaiser-sinc prototype of odd length M = taps * OS + 1
        int protoLen = taps * OversampleFactor + 1;
        int center = protoLen / 2;
        int fftSize = CepstrumFftSize;
        while (fftSize < protoLen * 4) fftSize <<= 1;
        double i0Beta = BesselI0(KaiserBeta);

        var spectrum = new Complex[fftSize];
        double protoSum = 0.0;
        for (int i = 0; i < protoLen; i++)
        {
            double x = (i - center) / (double)OversampleFactor;
            double normPos = x / halfTaps;
            double w = Math.Abs(normPos) >= 1.0
                ? 0.0
                : BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - normPos * normPos))) / i0Beta;
            double val = Sinc(x * cutoff) * (cutoff / OversampleFactor) * w;
            spectrum[i] = new Complex(val, 0.0);
            protoSum += val;
        }
        if (Math.Abs(protoSum) > 1e-12)
        {
            double inv = 1.0 / protoSum;
            for (int i = 0; i < protoLen; i++)
            {
                spectrum[i] *= inv;
            }
        }

        // Forward FFT of symmetric prototype
        Radix2Fft(spectrum, inverse: false);

        // Log-magnitude spectrum (floor at -240 dB to keep real cepstrum strictly finite & smooth)
        var cepstrum = new Complex[fftSize];
        for (int k = 0; k < fftSize; k++)
        {
            double mag = Math.Max(spectrum[k].Magnitude, 1e-12);
            cepstrum[k] = new Complex(Math.Log(mag), 0.0);
        }
        Radix2Fft(cepstrum, inverse: true);

        // Shape cepstrum: minimum-phase doubles causal half and zeroes anti-causal half;
        // intermediate-phase blends 50% Hilbert phase while keeping identical magnitude response.
        double causalScale = intermediate ? 1.5 : 2.0;
        double antiCausalScale = intermediate ? 0.5 : 0.0;
        for (int n = 1; n < fftSize / 2; n++)
        {
            cepstrum[n] *= causalScale;
            cepstrum[fftSize - n] *= antiCausalScale;
        }

        Radix2Fft(cepstrum, inverse: false);
        for (int k = 0; k < fftSize; k++)
        {
            cepstrum[k] = Complex.Exp(cepstrum[k]);
        }
        Radix2Fft(cepstrum, inverse: true);

        // Extract causal impulse array with optional small pre-shift for IntermediatePhase so pre-ringing fits in [0..taps-1]
        int maxProtoOs = taps * OversampleFactor;
        double[] hShaped = new double[maxProtoOs + OversampleFactor + 4];
        int circularPreShift = intermediate ? (taps / 4) * OversampleFactor : 0;
        for (int i = 0; i < hShaped.Length; i++)
        {
            int srcIdx = (i - circularPreShift + fftSize) % fftSize;
            hShaped[i] = cepstrum[srcIdx].Real;
        }

        double[][] table = new double[PhaseSteps + 1][];
        for (int p = 0; p <= PhaseSteps; p++)
        {
            double[] coeffs = new double[taps];
            double sum = 0.0;

            for (int k = 0; k < taps; k++)
            {
                // Exact 1:1 phase grid since OversampleFactor == PhaseSteps; p shifts causal peak rightward cleanly.
                int idx = (taps - 1 - k) * OversampleFactor + p;
                double val = (uint)idx < (uint)hShaped.Length ? hShaped[idx] : 0.0;
                coeffs[k] = val;
                sum += val;
            }

            NormalizeDcGain(coeffs, sum);
            table[p] = coeffs;
        }

        return table;
    }

    private static void NormalizeDcGain(double[] coeffs, double sum)
    {
        if (Math.Abs(sum) > 1e-12)
        {
            double inv = 1.0 / sum;
            for (int k = 0; k < coeffs.Length; k++)
            {
                coeffs[k] *= inv;
            }
        }
    }

    private static void Radix2Fft(Complex[] buffer, bool inverse)
    {
        int n = buffer.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }
        }

        double sign = inverse ? 1.0 : -1.0;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = sign * 2.0 * Math.PI / len;
            var wLen = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    Complex u = buffer[i + j];
                    Complex v = buffer[i + j + half] * w;
                    buffer[i + j] = u + v;
                    buffer[i + j + half] = u - v;
                    w *= wLen;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                buffer[i] *= invN;
            }
        }
    }

    private static double Sinc(double x)
    {
        if (Math.Abs(x) < 1e-12) return 1.0;
        double pix = Math.PI * x;
        return Math.Sin(pix) / pix;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double halfX = 0.5 * x;
        for (int k = 1; k <= 25; k++)
        {
            double r = halfX / k;
            term *= r * r;
            sum += term;
            if (term < sum * 1e-15) break;
        }
        return sum;
    }
}

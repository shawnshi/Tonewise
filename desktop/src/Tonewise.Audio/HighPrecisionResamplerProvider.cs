using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Zero-steady-state-allocation 64-bit Kaiser-Windowed Sinc polyphase audio resampler.
/// Replaces Windows/NAudio <c>ResamplerDmoStream</c> in WASAPI Shared mode when the track's
/// sample rate differs from the mixer rate, eliminating >85 KB LOH allocations per pull and
/// providing linear-phase, &gt;95 dB stopband-attenuated sample rate conversion.
/// </summary>
public sealed class HighPrecisionResamplerProvider : ISampleProvider
{
    private const int Taps = 32;
    private const int HalfTaps = Taps / 2;
    private const int PhaseSteps = 256;
    private const double KaiserBeta = 9.0; // ~90-100 dB stopband attenuation

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _inRate;
    private readonly int _outRate;
    private readonly double _step;
    private readonly double[][] _phaseTable; // [PhaseSteps + 1][Taps]

    private float[] _inBuf;
    private int _inCountFrames;
    private double _srcPos;
    private bool _sourceEof;
    private int _tailFramesRemaining;

    public HighPrecisionResamplerProvider(ISampleProvider source, int targetSampleRateHz)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (targetSampleRateHz < 8000 || targetSampleRateHz > 768_000)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSampleRateHz), "Target sample rate must be between 8000 and 768000 Hz.");
        }

        _channels = Math.Max(source.WaveFormat.Channels, 1);
        _inRate = Math.Max(source.WaveFormat.SampleRate, 1);
        _outRate = targetSampleRateHz;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_outRate, _channels);

        _step = (double)_inRate / _outRate;
        double cutoff = Math.Min(1.0, (double)_outRate / _inRate) * 0.94;
        _phaseTable = BuildPolyphaseTable(cutoff);

        // Pre-allocate input history + chunk buffer once (zero steady-state heap allocations)
        const int InitialBufferFrames = 4096 + Taps * 2;
        _inBuf = new float[InitialBufferFrames * _channels];

        // Pre-seed leading HalfTaps zeros so initial output frames align with zero startup transient
        _inCountFrames = HalfTaps;
        _srcPos = HalfTaps;
        _tailFramesRemaining = HalfTaps;
    }

    public WaveFormat WaveFormat { get; }

    public int InputSampleRateHz => _inRate;

    public int OutputSampleRateHz => _outRate;

    private int _resetRequested;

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
        _inCountFrames = HalfTaps;
        _srcPos = HalfTaps;
        _sourceEof = false;
        _tailFramesRemaining = HalfTaps;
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
        while (outFrames < requestedFrames)
        {
            int intPos = (int)Math.Floor(_srcPos);
            int neededFrames = intPos + HalfTaps + 1;

            if (neededFrames > _inCountFrames)
            {
                if (!RefillInputBuffer(neededFrames))
                {
                    break;
                }
                intPos = (int)Math.Floor(_srcPos);
                neededFrames = intPos + HalfTaps + 1;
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

            int startFrame = intPos - HalfTaps + 1;
            int outBase = offset + outFrames * _channels;

            for (int ch = 0; ch < _channels; ch++)
            {
                double acc = 0.0;
                for (int k = 0; k < Taps; k++)
                {
                    double w = c0[k] + (c1[k] - c0[k]) * phaseFrac;
                    acc += _inBuf[(startFrame + k) * _channels + ch] * w;
                }
                if (!double.IsFinite(acc)) acc = 0.0;
                else if (Math.Abs(acc) > 0.965) acc = DspSampleProvider.SoftLimitSample(acc, 0.995);
                buffer[outBase + ch] = (float)acc;
            }

            _srcPos += _step;
            outFrames++;
        }

        return outFrames * _channels;
    }

    private bool RefillInputBuffer(int neededFrames)
    {
        // Shift consumed frames out, keeping (HalfTaps - 1) lookback frames before floor(_srcPos)
        int intPos = (int)Math.Floor(_srcPos);
        int keepFromFrame = Math.Max(0, intPos - HalfTaps + 1);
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

    private static double[][] BuildPolyphaseTable(double cutoff)
    {
        double[][] table = new double[PhaseSteps + 1][];
        double i0Beta = BesselI0(KaiserBeta);

        for (int p = 0; p <= PhaseSteps; p++)
        {
            double frac = (double)p / PhaseSteps;
            double[] coeffs = new double[Taps];
            double sum = 0.0;

            for (int k = 0; k < Taps; k++)
            {
                // Tap k corresponds to relative offset (k - (HalfTaps - 1)) - frac
                double x = (k - (HalfTaps - 1)) - frac;
                double normPos = x / HalfTaps;
                double w = Math.Abs(normPos) >= 1.0
                    ? 0.0
                    : BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - normPos * normPos))) / i0Beta;
                double s = Sinc(x * cutoff) * cutoff;
                double val = s * w;
                coeffs[k] = val;
                sum += val;
            }

            // Normalize DC gain to exactly 1.0 per phase
            if (Math.Abs(sum) > 1e-12)
            {
                double inv = 1.0 / sum;
                for (int k = 0; k < Taps; k++)
                {
                    coeffs[k] *= inv;
                }
            }
            table[p] = coeffs;
        }

        return table;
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

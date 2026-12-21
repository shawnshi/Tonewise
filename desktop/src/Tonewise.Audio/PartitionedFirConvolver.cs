using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Zero-latency 64-bit double-precision partitioned FIR convolver (up to 262,144 taps per channel)
/// using direct circular convolution for the initial 256-tap head and Overlap-Add radix-2 FFT for tails.
/// </summary>
public sealed class PartitionedFirConvolver
{
    public const int MaxTaps = 262_144;
    private const int PartitionSize = 256;
    private const int FftSize = PartitionSize * 2;
    private const int ImpulseCacheLimit = 16;

    public sealed record PreparedImpulseSpec(
        double[] LeftHeadIr,
        Complex[][] LeftTailFfts,
        double[] RightHeadIr,
        Complex[][] RightTailFfts,
        int MaxTapCount,
        string? SourceLabel,
        int PeakDelaySamples = 0);

    private sealed class ConvolverState
    {
        public required ChannelConvolver[] Channels { get; init; }
        public required int PeakDelaySamples { get; init; }
        public required double[][] DryDelayBuf { get; init; }
        public required int[] DryDelayPos { get; init; }
    }

    private static readonly ConcurrentDictionary<(string Path, DateTime WriteUtc, int? SampleRateHz, bool NormalizeEnergy), PreparedImpulseSpec> s_preparedImpulseCache = new();
    private static readonly ConcurrentDictionary<(string Path, DateTime WriteUtc, int? SampleRateHz), (double[] Left, double[] Right)> s_impulseArrayCache = new();

    private readonly int _channels;
    private ConvolverState? _state;
    private ConvolverState? _fadeOldState;
    private int _swapFadeRemaining;
    private const int SwapFadeTotalFrames = 720; // ~15 ms @ 48 kHz clickless IR swap
    private volatile bool _isEnabled;
    private double _dryWetMix = 1.0;

    public PartitionedFirConvolver(int channels)
    {
        _channels = Math.Clamp(channels, 1, 8);
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public double DryWetMix
    {
        get => Volatile.Read(ref _dryWetMix);
        set => Volatile.Write(ref _dryWetMix, double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0);
    }

    public int LoadedTapCount { get; private set; }
    public string? LoadedImpulsePath { get; private set; }

    public void Clear()
    {
        Volatile.Write(ref _state, null);
        Volatile.Write(ref _fadeOldState, null);
        Volatile.Write(ref _swapFadeRemaining, 0);
        LoadedTapCount = 0;
        LoadedImpulsePath = null;
        _isEnabled = false;
    }

    private static int EstimatePeakDelaySamples(double[] leftIr, double[] rightIr)
    {
        int bestIdx = 0;
        double bestMag = 0.0;
        int limit = Math.Min(Math.Max(leftIr.Length, rightIr.Length), 4096);
        for (int i = 0; i < limit; i++)
        {
            double l = i < leftIr.Length ? Math.Abs(leftIr[i]) : 0.0;
            double r = i < rightIr.Length ? Math.Abs(rightIr[i]) : 0.0;
            double m = Math.Max(l, r);
            if (m > bestMag)
            {
                bestMag = m;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private ConvolverState CreateState(ChannelConvolver[] convolvers, int peakDelay)
    {
        int delayLen = Math.Max(1, peakDelay);
        var dryBuf = new double[_channels][];
        for (int ch = 0; ch < _channels; ch++)
        {
            dryBuf[ch] = peakDelay > 0 ? new double[delayLen] : [];
        }
        return new ConvolverState
        {
            Channels = convolvers,
            PeakDelaySamples = peakDelay,
            DryDelayBuf = dryBuf,
            DryDelayPos = new int[_channels],
        };
    }

    public void LoadImpulse(double[] leftIr, double[] rightIr, bool normalizeEnergy = false, string? sourceLabel = null, bool crossfade = false)
    {
        ArgumentNullException.ThrowIfNull(leftIr);
        ArgumentNullException.ThrowIfNull(rightIr);
        if (leftIr.Length == 0 || rightIr.Length == 0)
        {
            Clear();
            return;
        }

        double[] lTrimmed = TrimToMaxTaps(leftIr);
        double[] rTrimmed = TrimToMaxTaps(rightIr);
        if (normalizeEnergy)
        {
            double sharedNorm = Math.Max(ComputeL2Energy(lTrimmed), ComputeL2Energy(rTrimmed));
            if (sharedNorm > 1e-12 && Math.Abs(sharedNorm - 1.0) > 1e-6)
            {
                ScaleByInverseNorm(lTrimmed, sharedNorm);
                ScaleByInverseNorm(rTrimmed, sharedNorm);
            }
        }

        var convolvers = new ChannelConvolver[_channels];
        for (int ch = 0; ch < _channels; ch++)
        {
            double[] ir = (ch % 2 == 0) ? lTrimmed : rTrimmed;
            convolvers[ch] = new ChannelConvolver(ir);
        }

        int peakDelay = EstimatePeakDelaySamples(lTrimmed, rTrimmed);
        var nextState = CreateState(convolvers, peakDelay);
        var prevState = Volatile.Read(ref _state);
        if (crossfade && prevState is not null && _isEnabled)
        {
            Volatile.Write(ref _fadeOldState, prevState);
            Volatile.Write(ref _swapFadeRemaining, SwapFadeTotalFrames * _channels);
        }
        else
        {
            Volatile.Write(ref _fadeOldState, null);
            Volatile.Write(ref _swapFadeRemaining, 0);
        }
        Volatile.Write(ref _state, nextState);
        LoadedTapCount = Math.Max(lTrimmed.Length, rTrimmed.Length);
        LoadedImpulsePath = sourceLabel;
        _isEnabled = true;
    }

    public void LoadImpulseFromWav(string wavPath, bool normalizeEnergy = false, int? targetSampleRateHz = null)
    {
        var (left, right) = ReadImpulseArraysFromWav(wavPath, targetSampleRateHz);
        LoadImpulse(left, right, normalizeEnergy, wavPath);
    }

    public static (double[] Left, double[] Right) ReadImpulseArraysFromWav(string wavPath, int? targetSampleRateHz = null)
    {
        if (!File.Exists(wavPath))
        {
            throw new FileNotFoundException("FIR impulse file not found", wavPath);
        }

        using var reader = new AudioFileReader(wavPath);
        int srcRate = reader.WaveFormat.SampleRate;
        int wavChannels = Math.Max(reader.WaveFormat.Channels, 1);
        int chunkLen = Math.Max(wavChannels, (8192 / wavChannels) * wavChannels);
        float[] temp = new float[chunkLen];
        int carry = 0;
        var left = new List<double>();
        var right = new List<double>();

        while (left.Count < MaxTaps)
        {
            int read = reader.Read(temp, carry, temp.Length - carry);
            int avail = carry + Math.Max(0, read);
            if (avail == 0) break;

            int usable = (avail / wavChannels) * wavChannels;
            for (int i = 0; i + wavChannels <= usable && left.Count < MaxTaps; i += wavChannels)
            {
                double lVal = double.IsFinite(temp[i]) ? temp[i] : 0.0;
                double rVal = wavChannels > 1 ? (double.IsFinite(temp[i + 1]) ? temp[i + 1] : 0.0) : lVal;
                left.Add(lVal);
                right.Add(rVal);
            }
            carry = avail - usable;
            if (carry > 0)
            {
                Array.Copy(temp, usable, temp, 0, carry);
            }
            if (read <= 0) break;
        }

        double[] lArr = left.ToArray();
        double[] rArr = right.ToArray();
        if (targetSampleRateHz is > 0 && srcRate > 0 && srcRate != targetSampleRateHz.Value && lArr.Length > 0)
        {
            lArr = ResampleImpulseSinc(lArr, srcRate, targetSampleRateHz.Value);
            rArr = ResampleImpulseSinc(rArr, srcRate, targetSampleRateHz.Value);
        }

        return (lArr, rArr);
    }

    /// <summary>
    /// Prepares a `.wav` or `.sofa` impulse completely off the audio thread (disk I/O, Sinc resampling,
    /// and FFT partitioning) so the audio path only performs an atomic reference swap.
    /// </summary>
    public static PreparedImpulseSpec? PrepareImpulseFromSofaOrWav(
        string filePath,
        bool normalizeEnergy = false,
        int? targetSampleRateHz = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Impulse file not found", filePath);

        string fullPath;
        DateTime writeUtc;
        try
        {
            fullPath = Path.GetFullPath(filePath);
            writeUtc = File.GetLastWriteTimeUtc(fullPath);
        }
        catch
        {
            fullPath = filePath;
            writeUtc = DateTime.MinValue;
        }

        var cacheKey = (fullPath, writeUtc, targetSampleRateHz, normalizeEnergy);
        if (!s_preparedImpulseCache.TryGetValue(cacheKey, out var prepared))
        {
            var (left, right) = ReadImpulseArraysFromSofaOrWav(filePath, targetSampleRateHz);
            if (left.Length == 0 || right.Length == 0)
            {
                return null;
            }
            double[] lTrimmed = TrimToMaxTaps(left);
            double[] rTrimmed = TrimToMaxTaps(right);
            if (normalizeEnergy)
            {
                double sharedNorm = Math.Max(ComputeL2Energy(lTrimmed), ComputeL2Energy(rTrimmed));
                if (sharedNorm > 1e-12 && Math.Abs(sharedNorm - 1.0) > 1e-6)
                {
                    ScaleByInverseNorm(lTrimmed, sharedNorm);
                    ScaleByInverseNorm(rTrimmed, sharedNorm);
                }
            }
            int peakDelay = EstimatePeakDelaySamples(lTrimmed, rTrimmed);
            var (lHead, lTail) = BuildChannelSpecParts(lTrimmed);
            var (rHead, rTail) = BuildChannelSpecParts(rTrimmed);
            prepared = new PreparedImpulseSpec(
                lHead,
                lTail,
                rHead,
                rTail,
                Math.Max(lTrimmed.Length, rTrimmed.Length),
                filePath,
                peakDelay);
            if (s_preparedImpulseCache.Count >= ImpulseCacheLimit)
            {
                s_preparedImpulseCache.Clear();
            }
            s_preparedImpulseCache[cacheKey] = prepared;
        }

        return prepared;
    }

    public void ApplyPreparedImpulse(PreparedImpulseSpec? prepared, bool crossfade = false)
    {
        if (prepared is null || prepared.MaxTapCount <= 0)
        {
            Clear();
            return;
        }
        var convolvers = new ChannelConvolver[_channels];
        for (int ch = 0; ch < _channels; ch++)
        {
            bool isLeft = ch % 2 == 0;
            convolvers[ch] = new ChannelConvolver(
                isLeft ? prepared.LeftHeadIr : prepared.RightHeadIr,
                isLeft ? prepared.LeftTailFfts : prepared.RightTailFfts);
        }
        var nextState = CreateState(convolvers, prepared.PeakDelaySamples);
        var prevState = Volatile.Read(ref _state);
        if (crossfade && prevState is not null && _isEnabled)
        {
            Volatile.Write(ref _fadeOldState, prevState);
            Volatile.Write(ref _swapFadeRemaining, SwapFadeTotalFrames * _channels);
        }
        else
        {
            Volatile.Write(ref _fadeOldState, null);
            Volatile.Write(ref _swapFadeRemaining, 0);
        }
        Volatile.Write(ref _state, nextState);
        LoadedTapCount = prepared.MaxTapCount;
        LoadedImpulsePath = prepared.SourceLabel;
        _isEnabled = true;
    }

    /// <summary>
    /// Loads either a `.wav` impulse file or a `.sofa` (TW-SOFA JSON/binary HRIR or HDF5 BRIR) impulse.
    /// Reuses cached resampled/FFT-partitioned specs by `(path, mtimeUtc, targetSampleRateHz, normalizeEnergy)`.
    /// </summary>
    public void LoadImpulseFromSofaOrWav(string filePath, bool normalizeEnergy = false, int? targetSampleRateHz = null)
    {
        var prepared = PrepareImpulseFromSofaOrWav(filePath, normalizeEnergy, targetSampleRateHz);
        ApplyPreparedImpulse(prepared);
    }

    public static (double[] Left, double[] Right) ReadImpulseArraysFromSofaOrWav(string filePath, int? targetSampleRateHz = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Impulse file not found", filePath);

        string fullPath;
        DateTime writeUtc;
        try
        {
            fullPath = Path.GetFullPath(filePath);
            writeUtc = File.GetLastWriteTimeUtc(fullPath);
        }
        catch
        {
            fullPath = filePath;
            writeUtc = DateTime.MinValue;
        }

        var arrayKey = (fullPath, writeUtc, targetSampleRateHz);
        if (s_impulseArrayCache.TryGetValue(arrayKey, out var cached))
        {
            return (cached.Left.ToArray(), cached.Right.ToArray());
        }

        (double[] Left, double[] Right) loaded;
        if (!filePath.EndsWith(".sofa", StringComparison.OrdinalIgnoreCase))
        {
            loaded = ReadImpulseArraysFromWav(filePath, targetSampleRateHz);
        }
        else
        {
            loaded = ReadSofaImpulseUncached(filePath, targetSampleRateHz);
        }

        if (s_impulseArrayCache.Count >= ImpulseCacheLimit)
        {
            s_impulseArrayCache.Clear();
        }
        s_impulseArrayCache[arrayKey] = loaded;
        return (loaded.Left.ToArray(), loaded.Right.ToArray());
    }

    private static (double[] Left, double[] Right) ReadSofaImpulseUncached(string filePath, int? targetSampleRateHz)
    {

        byte[] raw = File.ReadAllBytes(filePath);
        ReadOnlySpan<byte> jsonSpan = raw;
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan[3..];
        }
        while (jsonSpan.Length > 0 && (jsonSpan[0] == (byte)' ' || jsonSpan[0] == (byte)'\t' || jsonSpan[0] == (byte)'\r' || jsonSpan[0] == (byte)'\n'))
        {
            jsonSpan = jsonSpan[1..];
        }
        // 1. Compact TW-SOFA JSON envelope (`{ "left_ir": [...], "right_ir": [...] }`)
        if (jsonSpan.Length > 0 && jsonSpan[0] == (byte)'{')
        {
            using var doc = JsonDocument.Parse(jsonSpan.ToArray());
            double[] l = ReadJsonDoubleArray(doc.RootElement, "left_ir");
            double[] r = doc.RootElement.TryGetProperty("right_ir", out _)
                ? ReadJsonDoubleArray(doc.RootElement, "right_ir")
                : l.ToArray();
            int srcRate = 0;
            if ((doc.RootElement.TryGetProperty("sample_rate_hz", out var srEl)
                    || doc.RootElement.TryGetProperty("sampleRateHz", out srEl))
                && srEl.ValueKind == JsonValueKind.Number
                && srEl.TryGetDouble(out double srVal)
                && double.IsFinite(srVal) && srVal > 0)
            {
                srcRate = (int)Math.Clamp(Math.Round(srVal), 1.0, int.MaxValue);
            }
            if (targetSampleRateHz is > 0 && srcRate > 0 && srcRate != targetSampleRateHz.Value && l.Length > 0)
            {
                l = ResampleImpulseSinc(l, srcRate, targetSampleRateHz.Value);
                r = ResampleImpulseSinc(r, srcRate, targetSampleRateHz.Value);
            }
            return (l, r);
        }

        // 2. Validate HDF5 SOFA signature (\x89HDF\r\n\x1a\n) or TW-SOFA binary impulse block
        ReadOnlySpan<byte> hdfMagic = [0x89, (byte)'H', (byte)'D', (byte)'F', 0x0D, 0x0A, 0x1A, 0x0A];
        if (raw.Length >= 8 && raw.AsSpan(0, 8).SequenceEqual(hdfMagic))
        {
            // Look for trailing TWIR float32 stereo payload marker if present in ASH/SOFA exports
            int markerIdx = raw.AsSpan().IndexOf("TWIR"u8);
            if (markerIdx >= 0 && markerIdx + 12 <= raw.Length)
            {
                int taps = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(markerIdx + 4, 4)), 1, MaxTaps);
                int chCount = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(markerIdx + 8, 4)), 1, 2);
                int dataPos = markerIdx + 12;
                double[] l = new double[taps];
                double[] r = new double[taps];
                for (int i = 0; i < taps && dataPos + 4 <= raw.Length; i++)
                {
                    float lv = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(dataPos, 4)));
                    l[i] = double.IsFinite(lv) ? lv : 0.0;
                    dataPos += 4;
                    if (chCount == 2 && dataPos + 4 <= raw.Length)
                    {
                        float rv = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(dataPos, 4)));
                        r[i] = double.IsFinite(rv) ? rv : 0.0;
                        dataPos += 4;
                    }
                    else
                    {
                        r[i] = l[i];
                    }
                }
                return (l, r);
            }
            throw new InvalidDataException("HDF5 .sofa dataset requires pre-extracted WAV or TWIR stereo impulse block");
        }

        throw new InvalidDataException("Unrecognized .sofa impulse container");
    }

    private static double[] ReadJsonDoubleArray(JsonElement root, string propName)
    {
        var list = new List<double>();
        if (root.TryGetProperty(propName, out var arr))
        {
            foreach (var v in arr.EnumerateArray())
            {
                double val = v.GetDouble();
                list.Add(double.IsFinite(val) ? val : 0.0);
            }
        }
        return list.ToArray();
    }

    public double ProcessSample(double drySample, int channel)
    {
        if (!double.IsFinite(drySample))
        {
            drySample = 0.0;
        }
        var state = Volatile.Read(ref _state);
        if (!_isEnabled || state is null || channel < 0 || channel >= state.Channels.Length)
        {
            return drySample;
        }

        double wet = state.Channels[channel].ProcessSample(drySample);
        if (!double.IsFinite(wet))
        {
            wet = drySample;
        }
        int fadeRem = Volatile.Read(ref _swapFadeRemaining);
        var oldState = Volatile.Read(ref _fadeOldState);
        if (fadeRem > 0 && oldState is not null && channel < oldState.Channels.Length)
        {
            double oldWet = oldState.Channels[channel].ProcessSample(drySample);
            double f = fadeRem / (double)(SwapFadeTotalFrames * _channels);
            if (double.IsFinite(oldWet))
            {
                wet = wet + (oldWet - wet) * f;
            }
            int nextFade = fadeRem - 1;
            Volatile.Write(ref _swapFadeRemaining, nextFade);
            if (nextFade <= 0)
            {
                Volatile.Write(ref _fadeOldState, null);
            }
        }

        double mix = DryWetMix;
        if (mix >= 1.0 - 1e-9)
        {
            // Still feed dry alignment delay buffer when active so live dry/wet changes never glitch.
            if (state.PeakDelaySamples > 0)
            {
                var dBuf = state.DryDelayBuf[channel];
                int dPos = state.DryDelayPos[channel];
                dBuf[dPos] = drySample;
                state.DryDelayPos[channel] = (dPos + 1) % state.PeakDelaySamples;
            }
            return wet;
        }
        double alignedDry = drySample;
        if (state.PeakDelaySamples > 0)
        {
            var dBuf = state.DryDelayBuf[channel];
            int dPos = state.DryDelayPos[channel];
            alignedDry = dBuf[dPos];
            dBuf[dPos] = drySample;
            state.DryDelayPos[channel] = (dPos + 1) % state.PeakDelaySamples;
        }
        return alignedDry * (1.0 - mix) + wet * mix;
    }

    public void Reset()
    {
        var state = Volatile.Read(ref _state);
        if (state is null) return;
        foreach (var conv in state.Channels)
        {
            conv.Reset();
        }
        for (int ch = 0; ch < state.DryDelayBuf.Length; ch++)
        {
            Array.Clear(state.DryDelayBuf[ch]);
            state.DryDelayPos[ch] = 0;
        }
        Volatile.Write(ref _fadeOldState, null);
        Volatile.Write(ref _swapFadeRemaining, 0);
    }

    public void ResetState() => Reset();

    private static double[] ResampleImpulseSinc(double[] ir, int srcRate, int dstRate)
    {
        if (ir.Length <= 1 || srcRate <= 0 || dstRate <= 0 || srcRate == dstRate) return ir;
        double ratio = dstRate / (double)srcRate;
        const int halfTaps = 32;
        const double beta = 10.0;
        double cutoff = Math.Min(1.0, ratio) * 0.94;
        double invI0 = 1.0 / BesselI0(beta);
        double gainScale = (srcRate / (double)dstRate) * cutoff;

        // Detect minimum-phase IRs (peak near index 0) and shift the sinc window inside the exact
        // resampled length so the left half of the symmetric sinc kernel is preserved without changing outLen.
        int peakIdx = 0;
        double peakMag = 0.0;
        int scan = Math.Min(ir.Length, 32);
        for (int i = 0; i < scan; i++)
        {
            double m = Math.Abs(ir[i]);
            if (m > peakMag) { peakMag = m; peakIdx = i; }
        }
        int outLen = (int)Math.Clamp(Math.Round(ir.Length * ratio), 1.0, MaxTaps);
        int prePad = peakIdx < 8 ? Math.Clamp((int)Math.Ceiling(16 * ratio), 0, Math.Max(0, outLen / 2)) : 0;
        double[] resampled = new double[outLen];

        for (int i = 0; i < outLen; i++)
        {
            double srcPos = (i - prePad) / ratio;
            int center = (int)Math.Floor(srcPos);
            double acc = 0.0;
            for (int k = center - halfTaps + 1; k <= center + halfTaps; k++)
            {
                if ((uint)k >= (uint)ir.Length) continue;
                double x = srcPos - k;
                double normPos = x / halfTaps;
                if (Math.Abs(normPos) >= 1.0) continue;
                double sincArg = x * cutoff;
                double sinc = Math.Abs(sincArg) < 1e-12 ? 1.0 : Math.Sin(Math.PI * sincArg) / (Math.PI * sincArg);
                double win = BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - normPos * normPos))) * invI0;
                acc += ir[k] * sinc * win;
            }
            resampled[i] = acc * gainScale;
        }
        return resampled;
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

    private static double[] TrimToMaxTaps(double[] ir)
    {
        int len = Math.Min(ir.Length, MaxTaps);
        double[] copy = new double[len];
        for (int i = 0; i < len; i++)
        {
            copy[i] = double.IsFinite(ir[i]) ? ir[i] : 0.0;
        }
        return copy;
    }

    private static double ComputeL2Energy(double[] ir)
    {
        double sumSq = 0.0;
        for (int i = 0; i < ir.Length; i++)
        {
            sumSq += ir[i] * ir[i];
        }
        return Math.Sqrt(sumSq);
    }

    private static void ScaleByInverseNorm(double[] ir, double norm)
    {
        for (int i = 0; i < ir.Length; i++)
        {
            ir[i] /= norm;
        }
    }

    private static (double[] HeadIr, Complex[][] TailIrFfts) BuildChannelSpecParts(double[] ir)
    {
        int headLen = Math.Min(ir.Length, PartitionSize);
        double[] headIr = new double[headLen];
        Array.Copy(ir, headIr, headLen);

        int tailRemaining = Math.Max(0, ir.Length - PartitionSize);
        int tailCount = (tailRemaining + PartitionSize - 1) / PartitionSize;
        var tailIrFfts = new Complex[tailCount][];
        for (int p = 0; p < tailCount; p++)
        {
            int srcStart = (p + 1) * PartitionSize;
            int copyLen = Math.Min(PartitionSize, ir.Length - srcStart);
            var spectrum = new Complex[FftSize];
            for (int i = 0; i < copyLen; i++)
            {
                spectrum[i] = new Complex(ir[srcStart + i], 0.0);
            }
            FftInPlace(spectrum, inverse: false);
            tailIrFfts[p] = spectrum;
        }
        return (headIr, tailIrFfts);
    }

    private sealed class ChannelConvolver
    {
        private readonly double[] _headIr;
        private readonly double[] _headRing;
        private int _headCursor;

        private readonly Complex[][] _tailIrFfts;
        private readonly Complex[][] _fdl;
        private readonly double[] _blockIn;
        private readonly double[] _tailOutReady;
        private readonly double[] _prevUpperHalf;
        private readonly Complex[] _fftScratch;
        private int _blockPos;
        private int _fdlCursor;

        public ChannelConvolver(double[] ir)
        {
            (_headIr, _tailIrFfts) = BuildChannelSpecParts(ir);
            _headRing = new double[_headIr.Length];
            int tailCount = _tailIrFfts.Length;
            _fdl = new Complex[tailCount][];
            _blockIn = new double[PartitionSize];
            _tailOutReady = new double[PartitionSize];
            _prevUpperHalf = new double[PartitionSize];
            _fftScratch = new Complex[FftSize];
            for (int p = 0; p < tailCount; p++)
            {
                _fdl[p] = new Complex[FftSize];
            }
        }

        public ChannelConvolver(double[] headIr, Complex[][] tailIrFfts)
        {
            _headIr = headIr;
            _headRing = new double[_headIr.Length];
            _tailIrFfts = tailIrFfts;

            int tailCount = _tailIrFfts.Length;
            _fdl = new Complex[tailCount][];
            _blockIn = new double[PartitionSize];
            _tailOutReady = new double[PartitionSize];
            _prevUpperHalf = new double[PartitionSize];
            _fftScratch = new Complex[FftSize];
            for (int p = 0; p < tailCount; p++)
            {
                _fdl[p] = new Complex[FftSize];
            }
        }

        public double ProcessSample(double x)
        {
            int headLen = _headIr.Length;
            _headRing[_headCursor] = x;

            double headSum = 0.0;
            int idx = _headCursor;
            for (int m = 0; m < headLen; m++)
            {
                headSum += _headRing[idx] * _headIr[m];
                idx--;
                if (idx < 0) idx = headLen - 1;
            }
            _headCursor = (_headCursor + 1) % headLen;

            if (_tailIrFfts.Length == 0)
            {
                return headSum;
            }

            double tailContribution = _tailOutReady[_blockPos];
            _blockIn[_blockPos] = x;
            _blockPos++;

            if (_blockPos == PartitionSize)
            {
                ComputeNextTailBlock();
                _blockPos = 0;
            }

            return headSum + tailContribution;
        }

        private void ComputeNextTailBlock()
        {
            int tailCount = _tailIrFfts.Length;
            var currentFft = _fdl[_fdlCursor];
            for (int i = 0; i < PartitionSize; i++)
            {
                currentFft[i] = new Complex(_blockIn[i], 0.0);
            }
            Array.Clear(currentFft, PartitionSize, PartitionSize);
            FftInPlace(currentFft, inverse: false);

            Array.Clear(_fftScratch);
            for (int p = 0; p < tailCount; p++)
            {
                int slot = (_fdlCursor - p + tailCount) % tailCount;
                Complex[] xSpec = _fdl[slot];
                Complex[] hSpec = _tailIrFfts[p];
                for (int k = 0; k < FftSize; k++)
                {
                    _fftScratch[k] += xSpec[k] * hSpec[k];
                }
            }

            FftInPlace(_fftScratch, inverse: true);
            for (int i = 0; i < PartitionSize; i++)
            {
                _tailOutReady[i] = _prevUpperHalf[i] + _fftScratch[i].Real;
                _prevUpperHalf[i] = _fftScratch[PartitionSize + i].Real;
            }

            _fdlCursor = (_fdlCursor + 1) % tailCount;
        }

        public void Reset()
        {
            Array.Clear(_headRing);
            _headCursor = 0;
            Array.Clear(_blockIn);
            Array.Clear(_tailOutReady);
            Array.Clear(_prevUpperHalf);
            _blockPos = 0;
            _fdlCursor = 0;
            for (int p = 0; p < _fdl.Length; p++)
            {
                Array.Clear(_fdl[p]);
            }
        }
    }

    private static void FftInPlace(Complex[] data, bool inverse)
    {
        int n = data.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (data[i], data[j]) = (data[j], data[i]);
            }
        }

        double sign = inverse ? 2.0 * Math.PI : -2.0 * Math.PI;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = sign / len;
            var wLen = new Complex(Math.Cos(ang), Math.Sin(ang));
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                Complex w = Complex.One;
                for (int j = 0; j < half; j++)
                {
                    Complex u = data[i + j];
                    Complex v = data[i + j + half] * w;
                    data[i + j] = u + v;
                    data[i + j + half] = u - v;
                    w *= wLen;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                data[i] *= invN;
            }
        }
    }
}

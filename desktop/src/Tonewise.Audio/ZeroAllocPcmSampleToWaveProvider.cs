using System.Buffers.Binary;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Tonewise.Audio;

internal interface IDoubleSampleProvider : ISampleProvider
{
    int ReadDoubles(double[] buffer, int offset, int count);
}

/// <summary>
/// Zero-steady-state-allocation 64-bit/32-bit-to-PCM/float adapter for WASAPI Exclusive &amp; Shared output.
/// Matches the endpoint's native format directly so NAudio's <see cref="WasapiOut"/>
/// bypasses <c>ResamplerDmoStream</c>, applies final-stage TPDF dithering + noise shaping directly
/// on 64-bit doubles for integer outputs (bypassing dither for IEEE Float32 and bit-perfect bypass),
/// and optionally elevates the render thread to MMCSS <c>"Pro Audio"</c> critical priority.
/// </summary>
internal sealed class ZeroAllocPcmSampleToWaveProvider : IWaveProvider
{
    private static readonly FieldInfo? ExtensibleValidBitsField =
        typeof(WaveFormatExtensible).GetField("wValidBitsPerSample", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ExtensibleSubFormatField =
        typeof(WaveFormatExtensible).GetField("subFormat", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly ISampleProvider _source;
    private readonly IDoubleSampleProvider? _doubleSource;
    private readonly DspSampleProvider? _dspSource;
    private readonly TpdfDitherProcessor _dither = new();
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly int _bytesPerFrame;
    private readonly int _validBitsPerSample;
    private readonly bool _isIeeeFloat;
    private readonly bool _registerRenderThreadMmcss;
    private MmcssThreadGuard? _renderMmcssGuard;
    private int _mmcssThreadId;
    private bool _mmcssAttempted;
    private float[] _floatBuffer = [];
    private double[] _doubleBuffer = [];

    public ZeroAllocPcmSampleToWaveProvider(
        ISampleProvider source,
        WaveFormat targetFormat,
        bool registerRenderThreadMmcss = false)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _doubleSource = source as IDoubleSampleProvider;
        _dspSource = source as DspSampleProvider;
        WaveFormat = targetFormat ?? throw new ArgumentNullException(nameof(targetFormat));
        _registerRenderThreadMmcss = registerRenderThreadMmcss;

        if (source.WaveFormat.SampleRate != targetFormat.SampleRate
            || source.WaveFormat.Channels != targetFormat.Channels)
        {
            throw new ArgumentException(
                $"Sample rate/channel mismatch: source={source.WaveFormat}, target={targetFormat}.",
                nameof(targetFormat));
        }

        _isIeeeFloat = IsIeeeFloatFormat(targetFormat);
        if (!_isIeeeFloat && targetFormat.BitsPerSample is not (16 or 24 or 32))
        {
            throw new NotSupportedException(
                $"Unsupported PCM bit depth {targetFormat.BitsPerSample} for direct exclusive output.");
        }
        if (_isIeeeFloat && targetFormat.BitsPerSample != 32)
        {
            throw new NotSupportedException(
                $"Unsupported IEEE float bit depth {targetFormat.BitsPerSample}.");
        }

        _channels = Math.Max(targetFormat.Channels, 1);
        _bytesPerSample = targetFormat.BitsPerSample / 8;
        _bytesPerFrame = _channels * _bytesPerSample;
        _validBitsPerSample = ResolveValidBitsPerSample(targetFormat);

        _dither.SampleRateHz = Math.Max(targetFormat.SampleRate, 8000);
        _dither.TargetBitDepth = _validBitsPerSample <= 16 ? 16 : (_validBitsPerSample >= 32 ? 32 : 24);
        _dither.IsEnabled = false;
        _dither.NoiseShapingEnabled = true;
    }

    public WaveFormat WaveFormat { get; }

    public bool IsIeeeFloatOutput => _isIeeeFloat;

    public int ValidBitsPerSample => _validBitsPerSample;

    public bool IsNoiseShapingActive =>
        !_isIeeeFloat
        && _dither.IsNoiseShapingActive
        && (_dspSource is null || (!_dspSource.IsBypassed && !_dspSource.IsIdentityPassthrough));

    public void ConfigureDither(bool isEnabled, NoiseShapingMode? noiseShapingMode = null)
    {
        // IEEE Float32 outputs never need quantization dithering.
        _dither.IsEnabled = !_isIeeeFloat && isEnabled;
        if (noiseShapingMode.HasValue)
        {
            _dither.NoiseShapingMode = noiseShapingMode.Value;
        }
    }

    public void ResetDither() => _dither.Reset();

    public void RevertRenderThreadMmcssIfCurrentThread()
    {
        var guard = _renderMmcssGuard;
        if (guard is not null && Environment.CurrentManagedThreadId == Volatile.Read(ref _mmcssThreadId))
        {
            _renderMmcssGuard = null;
            guard.Dispose();
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;

        if (_registerRenderThreadMmcss && !_mmcssAttempted)
        {
            _mmcssAttempted = true;
            Volatile.Write(ref _mmcssThreadId, Environment.CurrentManagedThreadId);
            _renderMmcssGuard = MmcssThreadGuard.RegisterProAudio(MmcssThreadGuard.AvrtPriorityCritical);
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
        }

        int requestedFrames = count / _bytesPerFrame;
        if (requestedFrames <= 0) return 0;

        int requestedSamples = requestedFrames * _channels;
        int totalSamplesRead = 0;

        if (!_isIeeeFloat && _doubleSource is not null)
        {
            if (_doubleBuffer.Length < requestedSamples)
            {
                _doubleBuffer = new double[requestedSamples];
            }
            while (totalSamplesRead < requestedSamples)
            {
                int n = _doubleSource.ReadDoubles(_doubleBuffer, totalSamplesRead, requestedSamples - totalSamplesRead);
                if (n <= 0) break;
                totalSamplesRead += n;
            }
        }
        else
        {
            if (_floatBuffer.Length < requestedSamples)
            {
                _floatBuffer = new float[requestedSamples];
            }
            while (totalSamplesRead < requestedSamples)
            {
                int n = _source.Read(_floatBuffer, totalSamplesRead, requestedSamples - totalSamplesRead);
                if (n <= 0) break;
                totalSamplesRead += n;
            }
        }

        int completeFrames = totalSamplesRead / _channels;
        if (completeFrames <= 0) return 0;

        int sampleCount = completeFrames * _channels;
        int outPos = offset;

        if (_isIeeeFloat)
        {
            Span<byte> dest = buffer.AsSpan(offset, completeFrames * _bytesPerFrame);
            for (int i = 0; i < sampleCount; i++)
            {
                float s = _floatBuffer[i];
                if (!float.IsFinite(s)) s = 0f;
                BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(i * 4, 4), s);
            }
            return completeFrames * _bytesPerFrame;
        }

        bool applyDither = _dither.IsEnabled
            && (_dspSource is null || (!_dspSource.IsBypassed && !_dspSource.IsIdentityPassthrough));
        bool useDoubles = _doubleSource is not null;

        switch (_bytesPerSample)
        {
            case 3: // 24-bit little-endian signed PCM
                for (int i = 0; i < sampleCount; i++)
                {
                    double raw = useDoubles ? _doubleBuffer[i] : _floatBuffer[i];
                    double s = !double.IsFinite(raw) ? 0.0 : (applyDither ? _dither.ProcessSample(raw, i % _channels) : raw);
                    int q = (int)Math.Clamp(Math.Round(Math.Clamp(s, -1.0, 1.0) * 8388608.0), -8388608.0, 8388607.0);
                    buffer[outPos++] = (byte)q;
                    buffer[outPos++] = (byte)(q >> 8);
                    buffer[outPos++] = (byte)(q >> 16);
                }
                break;

            case 4: // 32-bit little-endian signed PCM (or 24-in-32)
            {
                Span<byte> dest = buffer.AsSpan(offset, completeFrames * _bytesPerFrame);
                if (_validBitsPerSample == 24)
                {
                    for (int i = 0; i < sampleCount; i++)
                    {
                        double raw = useDoubles ? _doubleBuffer[i] : _floatBuffer[i];
                        double s = !double.IsFinite(raw) ? 0.0 : (applyDither ? _dither.ProcessSample(raw, i % _channels) : raw);
                        int q24 = (int)Math.Clamp(Math.Round(Math.Clamp(s, -1.0, 1.0) * 8388608.0), -8388608.0, 8388607.0);
                        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(i * 4, 4), q24 << 8);
                    }
                }
                else
                {
                    for (int i = 0; i < sampleCount; i++)
                    {
                        double raw = useDoubles ? _doubleBuffer[i] : _floatBuffer[i];
                        double s = !double.IsFinite(raw) ? 0.0 : (applyDither ? _dither.ProcessSample(raw, i % _channels) : raw);
                        int q = (int)Math.Clamp(Math.Round(Math.Clamp(s, -1.0, 1.0) * 2147483648.0), -2147483648.0, 2147483647.0);
                        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(i * 4, 4), q);
                    }
                }
                break;
            }

            case 2: // 16-bit little-endian signed PCM
            {
                Span<byte> dest = buffer.AsSpan(offset, completeFrames * _bytesPerFrame);
                for (int i = 0; i < sampleCount; i++)
                {
                    double raw = useDoubles ? _doubleBuffer[i] : _floatBuffer[i];
                    double s = !double.IsFinite(raw) ? 0.0 : (applyDither ? _dither.ProcessSample(raw, i % _channels) : raw);
                    short q = (short)Math.Clamp(Math.Round(Math.Clamp(s, -1.0, 1.0) * 32768.0), -32768.0, 32767.0);
                    BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * 2, 2), q);
                }
                break;
            }
        }

        return completeFrames * _bytesPerFrame;
    }

    internal static int ResolveValidBitsPerSample(WaveFormat fmt)
    {
        if (fmt is WaveFormatExtensible ext && ExtensibleValidBitsField?.GetValue(ext) is short valid && valid > 0)
        {
            return valid;
        }
        return fmt.BitsPerSample;
    }

    internal static WaveFormat? CreatePcmExtensible(int sampleRateHz, int containerBits, int validBits, int channels)
    {
        try
        {
            var fmt = new WaveFormatExtensible(sampleRateHz, containerBits, channels);
            if (ExtensibleSubFormatField is null || ExtensibleValidBitsField is null)
            {
                return containerBits == 32 ? null : fmt;
            }
            ExtensibleSubFormatField.SetValue(fmt, AudioSubtypes.PCM);
            ExtensibleValidBitsField.SetValue(fmt, (short)validBits);
            return fmt;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsIeeeFloatFormat(WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        if (fmt is WaveFormatExtensible ext)
        {
            return ext.SubFormat == AudioSubtypes.IEEE_FLOAT;
        }
        return false;
    }

    internal static WaveFormat? SelectNativeExclusiveFormat(
        int sampleRateHz,
        int channels,
        Func<WaveFormat, bool> isSupported)
    {
        var list = new List<WaveFormat>(8)
        {
            WaveFormat.CreateIeeeFloatWaveFormat(sampleRateHz, channels),
            new WaveFormatExtensible(sampleRateHz, 24, channels),
            new WaveFormat(sampleRateHz, 24, channels),
        };
        if (CreatePcmExtensible(sampleRateHz, 32, 24, channels) is { } pcm24In32) list.Add(pcm24In32);
        if (CreatePcmExtensible(sampleRateHz, 32, 32, channels) is { } pcm32Ext) list.Add(pcm32Ext);
        list.Add(new WaveFormat(sampleRateHz, 32, channels));
        list.Add(new WaveFormatExtensible(sampleRateHz, 16, channels));
        list.Add(new WaveFormat(sampleRateHz, 16, channels));

        foreach (var candidate in list)
        {
            try
            {
                if (isSupported(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Probe next format if driver throws on a specific WaveFormat descriptor
            }
        }
        return null;
    }

    internal static (IWaveProvider? Provider, int DitherBitDepth) CreateExclusiveProvider(
        MMDevice device,
        ISampleProvider source,
        bool registerRenderThreadMmcss = false)
    {
        WaveFormat? nativeFormat = SelectNativeExclusiveFormat(
            source.WaveFormat.SampleRate,
            source.WaveFormat.Channels,
            fmt => device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, fmt));

        if (nativeFormat is null)
        {
            return (null, 24);
        }

        int validBits = ResolveValidBitsPerSample(nativeFormat);
        int ditherBits = IsIeeeFloatFormat(nativeFormat) ? 32 : (validBits == 16 ? 16 : (validBits >= 32 ? 32 : 24));
        return (new ZeroAllocPcmSampleToWaveProvider(source, nativeFormat, registerRenderThreadMmcss), ditherBits);
    }

    internal static ZeroAllocPcmSampleToWaveProvider CreateSharedFloatProvider(
        ISampleProvider source,
        bool registerRenderThreadMmcss = true)
    {
        var floatFmt = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, source.WaveFormat.Channels);
        return new ZeroAllocPcmSampleToWaveProvider(source, floatFmt, registerRenderThreadMmcss);
    }

    private static class AudioSubtypes
    {
        public static readonly Guid PCM = new("00000001-0000-0010-8000-00aa00389b71");
        public static readonly Guid IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    }
}

/// <summary>
/// Zero-steady-state-allocation channel adapter for WASAPI Shared mode so mono or multi-channel
/// tracks match the Windows mixer channel count without triggering NAudio's <c>ResamplerDmoStream</c>.
/// </summary>
internal sealed class ChannelCountSampleProvider : ISampleProvider
{
    private const double InvSqrt2 = 0.7071067811865475;
    private const double LfeGain = 0.31622776601683794; // -10 dB

    private readonly ISampleProvider _source;
    private readonly int _srcChannels;
    private readonly int _dstChannels;
    private volatile bool _includeLfeInDownmix;
    private readonly double _lfeB0, _lfeB1, _lfeB2, _lfeA1, _lfeA2;
    private double _lfeZ1, _lfeZ2;
    private float[] _srcScratch = [];

    public bool IncludeLfeInDownmix
    {
        get => _includeLfeInDownmix;
        set => _includeLfeInDownmix = value;
    }

    public void Reset()
    {
        _lfeZ1 = 0.0;
        _lfeZ2 = 0.0;
    }

    public ChannelCountSampleProvider(ISampleProvider source, int targetChannels, bool includeLfeInDownmix = false)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _srcChannels = Math.Max(source.WaveFormat.Channels, 1);
        _dstChannels = Math.Max(targetChannels, 1);
        _includeLfeInDownmix = includeLfeInDownmix;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, _dstChannels);

        // 2nd-order 120 Hz Butterworth LPF for optional LFE fold-in (DF2T)
        double fs = Math.Max(source.WaveFormat.SampleRate, 8000);
        double fc = Math.Min(120.0, fs * 0.4);
        double w0 = 2.0 * Math.PI * fc / fs;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * InvSqrt2);
        double a0 = 1.0 + alpha;
        _lfeB0 = ((1.0 - cosW0) * 0.5) / a0;
        _lfeB1 = (1.0 - cosW0) / a0;
        _lfeB2 = _lfeB0;
        _lfeA1 = (-2.0 * cosW0) / a0;
        _lfeA2 = (1.0 - alpha) / a0;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        if (_srcChannels == _dstChannels)
        {
            return _source.Read(buffer, offset, count);
        }

        int frames = count / _dstChannels;
        if (frames <= 0) return 0;

        int srcSamplesNeeded = frames * _srcChannels;
        if (_srcScratch.Length < srcSamplesNeeded)
        {
            _srcScratch = new float[srcSamplesNeeded];
        }

        int srcRead = _source.Read(_srcScratch, 0, srcSamplesNeeded);
        int readFrames = srcRead / _srcChannels;
        if (readFrames <= 0) return 0;

        for (int f = 0; f < readFrames; f++)
        {
            int sBase = f * _srcChannels;
            int dBase = offset + f * _dstChannels;

            if (_srcChannels == 1)
            {
                float mono = _srcScratch[sBase];
                for (int c = 0; c < _dstChannels; c++)
                {
                    buffer[dBase + c] = mono;
                }
            }
            else if (_dstChannels == 1)
            {
                double sum = 0.0;
                double weightSum = 0.0;
                for (int c = 0; c < _srcChannels; c++)
                {
                    if (_srcChannels >= 6 && c == 3)
                    {
                        if (_includeLfeInDownmix)
                        {
                            double xLfe = _srcScratch[sBase + 3];
                            if (!double.IsFinite(xLfe)) xLfe = 0.0;
                            double yLfe = _lfeB0 * xLfe + _lfeZ1;
                            _lfeZ1 = _lfeB1 * xLfe - _lfeA1 * yLfe + _lfeZ2;
                            _lfeZ2 = _lfeB2 * xLfe - _lfeA2 * yLfe;
                            sum += yLfe * LfeGain;
                            weightSum += LfeGain;
                        }
                        continue;
                    }
                    double s = _srcScratch[sBase + c];
                    sum += double.IsFinite(s) ? s : 0.0;
                    weightSum += 1.0;
                }
                buffer[dBase] = (float)(weightSum > 0.0 ? sum / weightSum : 0.0);
            }
            else if (_dstChannels == 2 && _srcChannels > 2)
            {
                double l = _srcScratch[sBase + 0];
                double r = _srcScratch[sBase + 1];
                double lfeFiltered = 0.0;
                if (_includeLfeInDownmix && _srcChannels >= 6)
                {
                    double xLfe = _srcScratch[sBase + 3];
                    if (!double.IsFinite(xLfe)) xLfe = 0.0;
                    double yLfe = _lfeB0 * xLfe + _lfeZ1;
                    _lfeZ1 = _lfeB1 * xLfe - _lfeA1 * yLfe + _lfeZ2;
                    _lfeZ2 = _lfeB2 * xLfe - _lfeA2 * yLfe;
                    lfeFiltered = yLfe * LfeGain;
                }

                double norm;
                if (_srcChannels == 3)
                {
                    double c = _srcScratch[sBase + 2] * InvSqrt2;
                    l += c;
                    r += c;
                    norm = 1.0 / (1.0 + InvSqrt2);
                }
                else if (_srcChannels == 4)
                {
                    l += _srcScratch[sBase + 2] * InvSqrt2;
                    r += _srcScratch[sBase + 3] * InvSqrt2;
                    norm = 1.0 / (1.0 + InvSqrt2);
                }
                else if (_srcChannels == 5)
                {
                    double c = _srcScratch[sBase + 2] * InvSqrt2;
                    l += c + _srcScratch[sBase + 3] * InvSqrt2;
                    r += c + _srcScratch[sBase + 4] * InvSqrt2;
                    norm = 1.0 / (1.0 + 2.0 * InvSqrt2);
                }
                else if (_srcChannels == 6)
                {
                    // 5.1 WAVEFORMATEXTENSIBLE: L(0), R(1), C(2), LFE(3), BL/Ls(4), BR/Rs(5)
                    double c = _srcScratch[sBase + 2] * InvSqrt2;
                    l += c + _srcScratch[sBase + 4] * InvSqrt2 + lfeFiltered;
                    r += c + _srcScratch[sBase + 5] * InvSqrt2 + lfeFiltered;
                    norm = 1.0 / (1.0 + 2.0 * InvSqrt2 + (_includeLfeInDownmix ? LfeGain : 0.0));
                }
                else if (_srcChannels == 7)
                {
                    // 6.1 WAVEFORMATEXTENSIBLE: L(0), R(1), C(2), LFE(3), BC(4), SL(5), SR(6)
                    double c = _srcScratch[sBase + 2] * InvSqrt2;
                    double bc = _srcScratch[sBase + 4] * 0.5;
                    l += c + bc + _srcScratch[sBase + 5] * InvSqrt2 + lfeFiltered;
                    r += c + bc + _srcScratch[sBase + 6] * InvSqrt2 + lfeFiltered;
                    norm = 1.0 / (1.0 + 2.0 * InvSqrt2 + 0.5 + (_includeLfeInDownmix ? LfeGain : 0.0));
                }
                else
                {
                    double c = _srcScratch[sBase + 2] * InvSqrt2;
                    l += c + _srcScratch[sBase + 4] * InvSqrt2 + _srcScratch[sBase + 6] * InvSqrt2 + lfeFiltered;
                    r += c + _srcScratch[sBase + 5] * InvSqrt2 + _srcScratch[sBase + 7] * InvSqrt2 + lfeFiltered;
                    norm = 1.0 / (1.0 + 3.0 * InvSqrt2 + (_includeLfeInDownmix ? LfeGain : 0.0));
                }

                buffer[dBase + 0] = (float)(l * norm);
                buffer[dBase + 1] = (float)(r * norm);
            }
            else
            {
                int copy = Math.Min(_srcChannels, _dstChannels);
                for (int c = 0; c < copy; c++) buffer[dBase + c] = _srcScratch[sBase + c];
                for (int c = copy; c < _dstChannels; c++) buffer[dBase + c] = 0f;
            }
        }

        return readFrames * _dstChannels;
    }
}

using System.Buffers.Binary;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Zero-steady-state-allocation float-to-PCM/float adapter for WASAPI Exclusive & Shared output.
/// Matches the endpoint's native format directly so NAudio's <see cref="WasapiOut"/>
/// bypasses <c>ResamplerDmoStream</c> (which allocates &gt;85 KB LOH byte arrays per 192 kHz pull
/// and re-quantizes over our 24-bit TPDF dither), and optionally elevates the render thread to
/// MMCSS <c>"Pro Audio"</c> critical priority.
/// </summary>
internal sealed class ZeroAllocPcmSampleToWaveProvider : IWaveProvider
{
    private static readonly FieldInfo? ExtensibleValidBitsField =
        typeof(WaveFormatExtensible).GetField("wValidBitsPerSample", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ExtensibleSubFormatField =
        typeof(WaveFormatExtensible).GetField("subFormat", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly ISampleProvider _source;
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

    public ZeroAllocPcmSampleToWaveProvider(
        ISampleProvider source,
        WaveFormat targetFormat,
        bool registerRenderThreadMmcss = false)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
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
    }

    public WaveFormat WaveFormat { get; }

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
        if (_floatBuffer.Length < requestedSamples)
        {
            _floatBuffer = new float[requestedSamples];
        }

        // Loop until full frame count or EOF to prevent non-EOF short reads from causing
        // WasapiOut.FillBuffer to hard zero-fill the remainder of an exclusive hardware buffer.
        int totalSamplesRead = 0;
        while (totalSamplesRead < requestedSamples)
        {
            int n = _source.Read(_floatBuffer, totalSamplesRead, requestedSamples - totalSamplesRead);
            if (n <= 0) break;
            totalSamplesRead += n;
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

        switch (_bytesPerSample)
        {
            case 3: // 24-bit little-endian signed PCM
                for (int i = 0; i < sampleCount; i++)
                {
                    float s = _floatBuffer[i];
                    int q = !float.IsFinite(s)
                        ? 0
                        : (int)Math.Clamp(Math.Round(Math.Clamp((double)s, -1.0, 1.0) * 8388608.0), -8388608.0, 8388607.0);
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
                        float s = _floatBuffer[i];
                        int q24 = !float.IsFinite(s)
                            ? 0
                            : (int)Math.Clamp(Math.Round(Math.Clamp((double)s, -1.0, 1.0) * 8388608.0), -8388608.0, 8388607.0);
                        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(i * 4, 4), q24 << 8);
                    }
                }
                else
                {
                    for (int i = 0; i < sampleCount; i++)
                    {
                        float s = _floatBuffer[i];
                        int q = !float.IsFinite(s)
                            ? 0
                            : (int)Math.Clamp(Math.Round(Math.Clamp((double)s, -1.0, 1.0) * 2147483648.0), -2147483648.0, 2147483647.0);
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
                    float s = _floatBuffer[i];
                    short q = !float.IsFinite(s)
                        ? (short)0
                        : (short)Math.Clamp(Math.Round(Math.Clamp((double)s, -1.0, 1.0) * 32768.0), -32768.0, 32767.0);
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

    internal static (IWaveProvider Provider, int DitherBitDepth) CreateExclusiveProvider(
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
            return (source.ToWaveProvider(), 24);
        }

        int validBits = ResolveValidBitsPerSample(nativeFormat);
        int ditherBits = validBits == 16 ? 16 : 24;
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
    private readonly ISampleProvider _source;
    private readonly int _srcChannels;
    private readonly int _dstChannels;
    private float[] _srcBuffer = [];

    public ChannelCountSampleProvider(ISampleProvider source, int targetChannels)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _srcChannels = Math.Max(source.WaveFormat.Channels, 1);
        _dstChannels = Math.Max(targetChannels, 1);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, _dstChannels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_srcChannels == _dstChannels)
        {
            return _source.Read(buffer, offset, count);
        }

        int requestedFrames = count / _dstChannels;
        if (requestedFrames <= 0) return 0;

        int srcNeeded = requestedFrames * _srcChannels;
        if (_srcBuffer.Length < srcNeeded)
        {
            _srcBuffer = new float[srcNeeded];
        }

        int srcRead = _source.Read(_srcBuffer, 0, srcNeeded);
        int frames = srcRead / _srcChannels;
        if (frames <= 0) return 0;

        for (int f = 0; f < frames; f++)
        {
            int srcBase = f * _srcChannels;
            int dstBase = offset + f * _dstChannels;
            if (_srcChannels == 1)
            {
                float mono = _srcBuffer[srcBase];
                for (int c = 0; c < _dstChannels; c++)
                {
                    buffer[dstBase + c] = mono;
                }
            }
            else if (_dstChannels == 1)
            {
                double sum = 0.0;
                for (int c = 0; c < _srcChannels; c++) sum += _srcBuffer[srcBase + c];
                buffer[dstBase] = (float)(sum / _srcChannels);
            }
            else if (_dstChannels == 2 && _srcChannels > 2)
            {
                // Standard stereo downmix (L/R + -3 dB Center + -3 dB Surrounds)
                float l = _srcBuffer[srcBase];
                float r = _srcBuffer[srcBase + 1];
                if (_srcChannels >= 3)
                {
                    float c = _srcBuffer[srcBase + 2] * 0.70710678f;
                    l += c;
                    r += c;
                }
                if (_srcChannels >= 6)
                {
                    // Skip LFE (index 3), fold Ls/Rs (4, 5)
                    l += _srcBuffer[srcBase + 4] * 0.70710678f;
                    r += _srcBuffer[srcBase + 5] * 0.70710678f;
                }
                buffer[dstBase] = l;
                buffer[dstBase + 1] = r;
            }
            else
            {
                int copy = Math.Min(_srcChannels, _dstChannels);
                for (int c = 0; c < copy; c++) buffer[dstBase + c] = _srcBuffer[srcBase + c];
                for (int c = copy; c < _dstChannels; c++) buffer[dstBase + c] = 0f;
            }
        }

        return frames * _dstChannels;
    }
}

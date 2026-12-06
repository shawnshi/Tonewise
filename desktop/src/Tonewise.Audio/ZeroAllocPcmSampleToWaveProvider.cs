using System.Buffers.Binary;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Zero-steady-state-allocation float-to-PCM/float adapter for WASAPI Exclusive output.
/// Matches the endpoint's native exclusive format directly so NAudio's <see cref="WasapiOut"/>
/// bypasses <c>ResamplerDmoStream</c> (which allocates &gt;85 KB LOH byte arrays per 192 kHz pull
/// and re-quantizes over our 24-bit TPDF dither).
/// </summary>
internal sealed class ZeroAllocPcmSampleToWaveProvider : IWaveProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly int _bytesPerFrame;
    private readonly bool _isIeeeFloat;
    private float[] _floatBuffer = [];

    public ZeroAllocPcmSampleToWaveProvider(ISampleProvider source, WaveFormat targetFormat)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = targetFormat ?? throw new ArgumentNullException(nameof(targetFormat));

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
    }

    public WaveFormat WaveFormat { get; }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;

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

            case 4: // 32-bit little-endian signed PCM
            {
                Span<byte> dest = buffer.AsSpan(offset, completeFrames * _bytesPerFrame);
                for (int i = 0; i < sampleCount; i++)
                {
                    float s = _floatBuffer[i];
                    int q = !float.IsFinite(s)
                        ? 0
                        : (int)Math.Clamp(Math.Round(Math.Clamp((double)s, -1.0, 1.0) * 2147483648.0), -2147483648.0, 2147483647.0);
                    BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(i * 4, 4), q);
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
        WaveFormat[] candidates =
        [
            WaveFormat.CreateIeeeFloatWaveFormat(sampleRateHz, channels),
            new WaveFormatExtensible(sampleRateHz, 24, channels),
            new WaveFormat(sampleRateHz, 24, channels),
            new WaveFormatExtensible(sampleRateHz, 32, channels),
            new WaveFormat(sampleRateHz, 32, channels),
            new WaveFormatExtensible(sampleRateHz, 16, channels),
            new WaveFormat(sampleRateHz, 16, channels),
        ];

        foreach (var candidate in candidates)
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
        ISampleProvider source)
    {
        WaveFormat? nativeFormat = SelectNativeExclusiveFormat(
            source.WaveFormat.SampleRate,
            source.WaveFormat.Channels,
            fmt => device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, fmt));

        if (nativeFormat is null)
        {
            return (source.ToWaveProvider(), 24);
        }

        int ditherBits = nativeFormat.BitsPerSample == 16 ? 16 : 24;
        return (new ZeroAllocPcmSampleToWaveProvider(source, nativeFormat), ditherBits);
    }

    private static class AudioSubtypes
    {
        public static readonly Guid IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    }
}

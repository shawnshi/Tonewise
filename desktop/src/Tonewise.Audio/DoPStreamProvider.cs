using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// DSD over PCM (DoP v1.1) lossless encapsulation stream packing 16 raw MSB-first DSD bits
/// into 24-bit PCM containers (or 24-in-32) with alternating 0x05 / 0xFA MSB markers
/// at <c>dsdRate / 16</c> Hz (e.g. DSD64 -> 176.4 kHz, DSD128 -> 352.8 kHz).
/// </summary>
public sealed class DoPStreamProvider : IWaveProvider
{
    private readonly DsdStreamReader _reader;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly int _bytesPerFrame;
    private byte _marker = 0x05;
    private byte[] _pairScratch = [];

    public DoPStreamProvider(DsdStreamReader reader, WaveFormat targetPcmFormat)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        WaveFormat = targetPcmFormat ?? throw new ArgumentNullException(nameof(targetPcmFormat));

        int expectedPcmRate = Math.Max(44100, reader.DsdSampleRateHz / 16);
        if (targetPcmFormat.SampleRate != expectedPcmRate || targetPcmFormat.Channels != reader.Channels)
        {
            throw new ArgumentException(
                $"DoP format mismatch: expected {expectedPcmRate} Hz/{reader.Channels}ch, got {targetPcmFormat.SampleRate} Hz/{targetPcmFormat.Channels}ch.");
        }
        if (ZeroAllocPcmSampleToWaveProvider.IsIeeeFloatFormat(targetPcmFormat)
            || targetPcmFormat.BitsPerSample is not (24 or 32)
            || ZeroAllocPcmSampleToWaveProvider.ResolveValidBitsPerSample(targetPcmFormat) < 24)
        {
            throw new NotSupportedException("DoP v1.1 requires 24-bit integer PCM (packed 24-bit or 24-in-32).");
        }

        _channels = reader.Channels;
        _bytesPerSample = targetPcmFormat.BitsPerSample / 8;
        _bytesPerFrame = _channels * _bytesPerSample;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        int requestedFrames = count / _bytesPerFrame;
        if (requestedFrames <= 0) return 0;

        int neededPairsBytes = requestedFrames * _channels * 2;
        if (_pairScratch.Length < neededPairsBytes)
        {
            _pairScratch = new byte[neededPairsBytes];
        }

        int framesRead = _reader.ReadRawDsdMsbPairs(_pairScratch, 0, requestedFrames);
        if (framesRead <= 0) return 0;

        int inIdx = 0;
        int outIdx = offset;
        for (int f = 0; f < framesRead; f++)
        {
            byte m = _marker;
            for (int ch = 0; ch < _channels; ch++)
            {
                byte earlyMsb = _pairScratch[inIdx++];
                byte lateMsb = _pairScratch[inIdx++];
                if (_bytesPerSample == 4)
                {
                    buffer[outIdx++] = 0x00;
                    buffer[outIdx++] = lateMsb;
                    buffer[outIdx++] = earlyMsb;
                    buffer[outIdx++] = m;
                }
                else
                {
                    buffer[outIdx++] = lateMsb;
                    buffer[outIdx++] = earlyMsb;
                    buffer[outIdx++] = m;
                }
            }
            _marker = m == 0x05 ? (byte)0xFA : (byte)0x05;
        }

        return framesRead * _bytesPerFrame;
    }
}

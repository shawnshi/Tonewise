using System.Runtime.InteropServices;
using NAudio.Wave;
using Tonewise.Interop;

namespace Tonewise.Audio;

/// <summary>
/// Streaming NAudio <see cref="WaveStream"/> + <see cref="ISampleProvider"/> backed by the
/// Rust Symphonia decoder (<c>tonewise_core.dll</c>). Preserves native bit-depth metadata,
/// supports gapless packet decoding, and avoids MediaFoundation/COM decoder stalls.
/// </summary>
public sealed class SymphoniaStreamReader : WaveStream, ISampleProvider
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".m4a", ".aac", ".alac", ".ogg", ".wav", ".mp4", ".aiff", ".aif"
    };

    private readonly SymphoniaNativeDecoder _decoder;
    private readonly WaveFormat _waveFormat;
    private readonly long _lengthBytes;
    private readonly int _channels;
    private readonly int _bytesPerFloatFrame;
    private long _positionBytes;
    private float[] _byteReadScratch = [];

    public static bool IsSupportedExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && SupportedExtensions.Contains(ext);

    public SymphoniaStreamReader(string filePath) : this(filePath, 0, null)
    {
    }

    public SymphoniaStreamReader(string filePath, long startMs, long? endMs)
    {
        _decoder = new SymphoniaNativeDecoder(filePath, startMs, endMs);
        int sr = (int)_decoder.SampleRate;
        int ch = (int)_decoder.Channels;
        if (sr <= 0 || ch <= 0)
        {
            _decoder.Dispose();
            throw new InvalidDataException($"Invalid audio geometry sr={sr}, ch={ch} in '{filePath}'.");
        }

        _channels = ch;
        SourceBitsPerSample = (int)_decoder.BitsPerSample;
        _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sr, ch);
        _bytesPerFloatFrame = ch * sizeof(float);

        long estimatedFrames = _decoder.DurationMs > 0
            ? (long)Math.Round(_decoder.DurationMs * (sr / 1000.0))
            : sr * 600L; // Fallback estimate if stream lacks duration
        _lengthBytes = Math.Max(0L, estimatedFrames) * _bytesPerFloatFrame;
    }

    public int SourceBitsPerSample { get; }

    public override WaveFormat WaveFormat => _waveFormat;

    public override long Length => _lengthBytes;

    public override long Position
    {
        get => Volatile.Read(ref _positionBytes);
        set
        {
            long clampedBytes = Math.Clamp(value, 0L, Math.Max(_lengthBytes, 0L));
            long frameAligned = clampedBytes - (clampedBytes % _bytesPerFloatFrame);
            long targetFrame = frameAligned / _bytesPerFloatFrame;
            ulong targetMs = _waveFormat.SampleRate > 0
                ? (ulong)Math.Round(targetFrame * 1000.0 / _waveFormat.SampleRate)
                : 0UL;
            ulong actualMs = _decoder.SeekMs(targetMs);
            long actualFrame = (long)Math.Round(actualMs * (_waveFormat.SampleRate / 1000.0));
            long actualBytes = Math.Clamp(actualFrame * _bytesPerFloatFrame, 0L, Math.Max(_lengthBytes, frameAligned));
            Volatile.Write(ref _positionBytes, actualBytes);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _decoder.Read(buffer, offset, count);
        if (read > 0)
        {
            Interlocked.Add(ref _positionBytes, (long)read * sizeof(float));
        }
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int frames = count / _bytesPerFloatFrame;
        if (frames <= 0) return 0;

        int floatSamples = frames * _channels;
        if (_byteReadScratch.Length < floatSamples)
        {
            _byteReadScratch = new float[floatSamples];
        }

        int readFloats = Read(_byteReadScratch, 0, floatSamples);
        int bytesRead = readFloats * sizeof(float);
        if (bytesRead > 0)
        {
            MemoryMarshal.AsBytes(_byteReadScratch.AsSpan(0, readFloats))
                .CopyTo(buffer.AsSpan(offset, bytesRead));
        }
        return bytesRead;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _decoder.Dispose();
        }
        base.Dispose(disposing);
    }
}

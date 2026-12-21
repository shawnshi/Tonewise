using System.Runtime.InteropServices;

namespace Tonewise.Interop;

/// <summary>
/// Thread-safe managed wrapper around Rust <c>SymphoniaStreamDecoder</c> C ABI.
/// Guarantees zero steady-state allocations on audio read calls and deterministic cleanup.
/// </summary>
public sealed class SymphoniaNativeDecoder : IDisposable
{
    private readonly object _sync = new();
    private IntPtr _handle;
    private bool _disposed;

    public uint SampleRate { get; }
    public uint Channels { get; }
    public uint BitsPerSample { get; }
    public ulong DurationMs { get; }

    public SymphoniaNativeDecoder(string filePath) : this(filePath, 0, null)
    {
    }

    public SymphoniaNativeDecoder(string filePath, long startMs, long? endMs)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        }

        IntPtr utf8Ptr = TonewiseCoreNative.AllocUtf8(filePath);
        try
        {
            unsafe
            {
                uint sr = 0;
                uint ch = 0;
                uint bps = 0;
                ulong dur = 0;
                IntPtr handle = (startMs > 0 || endMs.HasValue)
                    ? TonewiseCoreNative.tonewise_stream_open_range(
                        utf8Ptr,
                        (ulong)Math.Max(0L, startMs),
                        (ulong)Math.Max(0L, endMs ?? 0L),
                        endMs.HasValue ? 1 : 0,
                        &sr, &ch, &bps, &dur)
                    : TonewiseCoreNative.tonewise_decoder_open(utf8Ptr, &sr, &ch, &bps, &dur);
                if (handle == IntPtr.Zero)
                {
                    throw new InvalidDataException($"Symphonia native decoder failed to open '{filePath}'.");
                }
                _handle = handle;
                SampleRate = sr;
                Channels = ch;
                BitsPerSample = bps;
                DurationMs = dur;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(utf8Ptr);
        }
    }

    ~SymphoniaNativeDecoder()
    {
        Dispose(disposing: false);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        if (count == 0) return 0;

        lock (_sync)
        {
            if (_disposed || _handle == IntPtr.Zero) return 0;
            unsafe
            {
                fixed (float* p = &buffer[offset])
                {
                    nint read = TonewiseCoreNative.tonewise_decoder_read_f32(_handle, p, (nuint)count);
                    if (read < 0)
                    {
                        throw new InvalidDataException("Symphonia native decode error.");
                    }
                    return (int)read;
                }
            }
        }
    }

    public int ReadDoubles(double[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        if (count == 0) return 0;

        lock (_sync)
        {
            if (_disposed || _handle == IntPtr.Zero) return 0;
            unsafe
            {
                fixed (double* p = &buffer[offset])
                {
                    nint read = TonewiseCoreNative.tonewise_decoder_read_f64(_handle, p, (nuint)count);
                    if (read < 0)
                    {
                        throw new InvalidDataException("Symphonia native decode error.");
                    }
                    return (int)read;
                }
            }
        }
    }

    public ulong SeekMs(ulong targetMs)
    {
        lock (_sync)
        {
            if (_disposed || _handle == IntPtr.Zero) return 0;
            unsafe
            {
                ulong actualMs = targetMs;
                int rc = TonewiseCoreNative.tonewise_decoder_seek_ms(_handle, targetMs, &actualMs);
                if (rc != 0)
                {
                    throw new InvalidDataException($"Symphonia native seek failed for {targetMs} ms.");
                }
                return actualMs;
            }
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        IntPtr handleToClose;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            handleToClose = _handle;
            _handle = IntPtr.Zero;
        }
        if (handleToClose != IntPtr.Zero)
        {
            TonewiseCoreNative.tonewise_decoder_close(handleToClose);
        }
    }

    public static string ParseCueJson(string cueText)
    {
        IntPtr pCue = TonewiseCoreNative.AllocUtf8(cueText);
        IntPtr pJson = IntPtr.Zero;
        try
        {
            pJson = TonewiseCoreNative.tonewise_parse_cue_json(pCue);
            return pJson == IntPtr.Zero ? "{}" : (Marshal.PtrToStringUTF8(pJson) ?? "{}");
        }
        finally
        {
            if (pJson != IntPtr.Zero) TonewiseCoreNative.tonewise_free_string(pJson);
            Marshal.FreeHGlobal(pCue);
        }
    }

    public static string ProbeSacdIsoJson(string filePath)
    {
        IntPtr pPath = TonewiseCoreNative.AllocUtf8(filePath);
        IntPtr pJson = IntPtr.Zero;
        try
        {
            pJson = TonewiseCoreNative.tonewise_probe_sacd_iso_json(pPath);
            return pJson == IntPtr.Zero ? "{}" : (Marshal.PtrToStringUTF8(pJson) ?? "{}");
        }
        finally
        {
            if (pJson != IntPtr.Zero) TonewiseCoreNative.tonewise_free_string(pJson);
            Marshal.FreeHGlobal(pPath);
        }
    }
}

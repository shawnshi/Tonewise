using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Tonewise.Interop;

public sealed record AirPlayDeviceInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("port")] ushort Port,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("firmware")] string? Firmware = null,
    [property: JsonPropertyName("srcvers")] string? SrcVers = null,
    [property: JsonPropertyName("features")] string? Features = null,
    [property: JsonPropertyName("supports_alac")] bool SupportsAlac = true,
    [property: JsonPropertyName("is_manual")] bool IsManual = false
);

public sealed record AirPlaySessionStatus(
    [property: JsonPropertyName("connected")] bool Connected,
    [property: JsonPropertyName("timing_protocol")] string? TimingProtocol = null,
    [property: JsonPropertyName("ptp_locked")] bool PtpLocked = false,
    [property: JsonPropertyName("ptp_packets")] ulong PtpPackets = 0,
    [property: JsonPropertyName("packets_sent")] ulong PacketsSent = 0,
    [property: JsonPropertyName("retransmits_sent")] ulong RetransmitsSent = 0,
    [property: JsonPropertyName("last_error")] string? LastError = null
);

public static class TonewiseAirPlayDiscoveryClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool Start()
    {
        try
        {
            return TonewiseCoreNative.tonewise_airplay_start_discovery() == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void Stop()
    {
        try
        {
            TonewiseCoreNative.tonewise_airplay_stop_discovery();
        }
        catch
        {
            // Ignore shutdown errors in headless/test hosts
        }
    }

    public static ulong GetGeneration()
    {
        try
        {
            return TonewiseCoreNative.tonewise_airplay_discovery_generation();
        }
        catch
        {
            return 0;
        }
    }

    public static IReadOnlyList<AirPlayDeviceInfo> ListDevices()
    {
        try
        {
            string json = TonewiseCoreNative.ConsumeOwnedUtf8(
                TonewiseCoreNative.tonewise_airplay_list_devices_json()
            );
            if (string.IsNullOrWhiteSpace(json)) return [];
            return JsonSerializer.Deserialize<List<AirPlayDeviceInfo>>(json, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static AirPlayDeviceInfo? AddManualDevice(string name, string host, ushort port = 7000)
    {
        IntPtr namePtr = IntPtr.Zero;
        IntPtr hostPtr = IntPtr.Zero;
        try
        {
            namePtr = TonewiseCoreNative.AllocUtf8(name);
            hostPtr = TonewiseCoreNative.AllocUtf8(host);
            string json = TonewiseCoreNative.ConsumeOwnedUtf8(
                TonewiseCoreNative.tonewise_airplay_add_manual_device_json(namePtr, hostPtr, port)
            );
            if (string.IsNullOrWhiteSpace(json) || json.Contains("\"error\"", StringComparison.Ordinal))
            {
                return null;
            }
            return JsonSerializer.Deserialize<AirPlayDeviceInfo>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
            if (hostPtr != IntPtr.Zero) Marshal.FreeHGlobal(hostPtr);
        }
    }
}

public sealed class TonewiseNativeAirPlaySession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed class NativeAirPlaySafeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeAirPlaySafeHandle(IntPtr handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle()
        {
            if (handle != IntPtr.Zero)
            {
                try
                {
                    TonewiseCoreNative.tonewise_airplay_close(handle);
                }
                catch
                {
                    // Ignore native teardown faults during shutdown
                }
            }
            return true;
        }
    }

    private readonly NativeAirPlaySafeHandle _handle;
    private int _disposed;

    private TonewiseNativeAirPlaySession(IntPtr handle, string host, ushort port, string name)
    {
        _handle = new NativeAirPlaySafeHandle(handle);
        Host = host;
        Port = port;
        Name = name;
    }

    private bool TryAcquireHandle(out IntPtr raw, out bool addedRef)
    {
        raw = IntPtr.Zero;
        addedRef = false;
        if (Volatile.Read(ref _disposed) != 0 || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            raw = _handle.DangerousGetHandle();
            if (raw == IntPtr.Zero)
            {
                if (addedRef) { _handle.DangerousRelease(); addedRef = false; }
                return false;
            }
            return true;
        }
        catch (ObjectDisposedException)
        {
            if (addedRef) { _handle.DangerousRelease(); addedRef = false; }
            return false;
        }
    }

    public string Host { get; }
    public ushort Port { get; }
    public string Name { get; }

    public static TonewiseNativeAirPlaySession Open(
        string host,
        ushort port,
        string name,
        uint latencyMs = 250
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        IntPtr hostPtr = IntPtr.Zero;
        IntPtr namePtr = IntPtr.Zero;
        try
        {
            hostPtr = TonewiseCoreNative.AllocUtf8(host);
            namePtr = TonewiseCoreNative.AllocUtf8(string.IsNullOrWhiteSpace(name) ? host : name);
            byte[] errBuf = new byte[512];
            IntPtr handle;
            unsafe
            {
                fixed (byte* pErr = errBuf)
                {
                    handle = TonewiseCoreNative.tonewise_airplay_open(
                        hostPtr,
                        port == 0 ? (ushort)7000 : port,
                        namePtr,
                        latencyMs,
                        pErr,
                        (nuint)errBuf.Length
                    );
                }
            }
            if (handle == IntPtr.Zero)
            {
                int nul = Array.IndexOf(errBuf, (byte)0);
                string msg = Encoding.UTF8.GetString(errBuf, 0, nul >= 0 ? nul : errBuf.Length);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(msg)
                        ? $"Failed to open AirPlay 2 session to {host}:{port}"
                        : msg
                );
            }
            return new TonewiseNativeAirPlaySession(handle, host, port, name);
        }
        finally
        {
            if (hostPtr != IntPtr.Zero) Marshal.FreeHGlobal(hostPtr);
            if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
        }
    }

    public int WritePcm16(ReadOnlySpan<short> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0) return 0;
        if (!TryAcquireHandle(out IntPtr raw, out bool added)) return -1;
        try
        {
            unsafe
            {
                fixed (short* p = interleavedStereo)
                {
                    return TonewiseCoreNative.tonewise_airplay_write_pcm16(raw, p, (nuint)frames);
                }
            }
        }
        finally
        {
            if (added) _handle.DangerousRelease();
        }
    }

    public bool SetVolumeDb(float db)
    {
        if (!TryAcquireHandle(out IntPtr raw, out bool added)) return false;
        try
        {
            return TonewiseCoreNative.tonewise_airplay_set_volume_db(raw, db) == 0;
        }
        finally
        {
            if (added) _handle.DangerousRelease();
        }
    }

    public bool SetPaused(bool paused)
    {
        if (!TryAcquireHandle(out IntPtr raw, out bool added)) return false;
        try
        {
            return TonewiseCoreNative.tonewise_airplay_set_paused(raw, paused ? 1 : 0) == 0;
        }
        finally
        {
            if (added) _handle.DangerousRelease();
        }
    }

    public bool Flush()
    {
        if (!TryAcquireHandle(out IntPtr raw, out bool added)) return false;
        try
        {
            return TonewiseCoreNative.tonewise_airplay_flush(raw) == 0;
        }
        finally
        {
            if (added) _handle.DangerousRelease();
        }
    }

    public AirPlaySessionStatus GetStatus()
    {
        if (!TryAcquireHandle(out IntPtr raw, out bool added))
        {
            return new AirPlaySessionStatus(Connected: false, LastError: "disposed");
        }
        try
        {
            string json = TonewiseCoreNative.ConsumeOwnedUtf8(
                TonewiseCoreNative.tonewise_airplay_get_status_json(raw)
            );
            return JsonSerializer.Deserialize<AirPlaySessionStatus>(json, JsonOpts)
                ?? new AirPlaySessionStatus(Connected: false);
        }
        catch (Exception ex)
        {
            return new AirPlaySessionStatus(Connected: false, LastError: ex.Message);
        }
        finally
        {
            if (added) _handle.DangerousRelease();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _handle.Dispose();
    }
}

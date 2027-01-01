using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    private IntPtr _handle;
    private int _disposed;

    private TonewiseNativeAirPlaySession(IntPtr handle, string host, ushort port, string name)
    {
        _handle = handle;
        Host = host;
        Port = port;
        Name = name;
    }

    ~TonewiseNativeAirPlaySession()
    {
        Dispose(disposing: false);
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
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return -1;
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0) return 0;
        unsafe
        {
            fixed (short* p = interleavedStereo)
            {
                return TonewiseCoreNative.tonewise_airplay_write_pcm16(_handle, p, (nuint)frames);
            }
        }
    }

    public bool SetVolumeDb(float db)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return false;
        return TonewiseCoreNative.tonewise_airplay_set_volume_db(_handle, db) == 0;
    }

    public bool SetPaused(bool paused)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return false;
        return TonewiseCoreNative.tonewise_airplay_set_paused(_handle, paused ? 1 : 0) == 0;
    }

    public bool Flush()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return false;
        return TonewiseCoreNative.tonewise_airplay_flush(_handle) == 0;
    }

    public AirPlaySessionStatus GetStatus()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero)
        {
            return new AirPlaySessionStatus(Connected: false, LastError: "disposed");
        }
        try
        {
            string json = TonewiseCoreNative.ConsumeOwnedUtf8(
                TonewiseCoreNative.tonewise_airplay_get_status_json(_handle)
            );
            return JsonSerializer.Deserialize<AirPlaySessionStatus>(json, JsonOpts)
                ?? new AirPlaySessionStatus(Connected: false);
        }
        catch (Exception ex)
        {
            return new AirPlaySessionStatus(Connected: false, LastError: ex.Message);
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            try
            {
                TonewiseCoreNative.tonewise_airplay_close(h);
            }
            catch
            {
                // Ignore native teardown faults during shutdown
            }
        }
    }
}

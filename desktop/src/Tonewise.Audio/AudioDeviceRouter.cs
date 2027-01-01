using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using Tonewise.Interop;

namespace Tonewise.Audio;

public sealed record AudioOutputEndpoint(
    string Id,
    string FriendlyName,
    bool IsUsbDevice,
    bool IsDefault,
    bool IsAsio = false,
    bool IsBluetooth = false,
    bool IsAirPlay = false
);

public static class AudioDeviceRouter
{
    public const string AsioIdPrefix = "asio:";
    public const string AirPlayIdPrefix = "airplay:";

    public static bool IsAirPlayEndpoint(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.StartsWith(AirPlayIdPrefix, StringComparison.OrdinalIgnoreCase);

    public static AirPlayDeviceInfo? ResolveAirPlayDevice(string? endpointId)
    {
        if (!IsAirPlayEndpoint(endpointId)) return null;
        string targetId = endpointId![AirPlayIdPrefix.Length..];
        var devices = TonewiseAirPlayDiscoveryClient.ListDevices();
        return devices.FirstOrDefault(d =>
            string.Equals(d.Id, targetId, StringComparison.OrdinalIgnoreCase)
        );
    }

    private static readonly string[] BluetoothMarkers =
    [
        "BTHENUM", "Bluetooth", "A2DP", "Hands-Free", "AirPods",
        "WH-1000", "WF-1000", "TWS", "BT Stereo", "Beats Studio",
        "Bose QC", "Sennheiser MOMENTUM", "LE Audio"
    ];

    public static bool IsBluetoothEndpoint(string? id, string? friendlyName, string? deviceFriendlyName = null)
    {
        foreach (var marker in BluetoothMarkers)
        {
            if ((!string.IsNullOrEmpty(id) && id.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(friendlyName) && friendlyName.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(deviceFriendlyName) && deviceFriendlyName.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<AudioOutputEndpoint> EnumerateRenderEndpoints()
    {
        var list = new List<AudioOutputEndpoint>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def.ID;
            }
            catch
            {
                // No active default endpoint
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    try
                    {
                        string id = dev.ID;
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        string name = dev.FriendlyName;
                        string devFriendly = dev.DeviceFriendlyName;
                        bool isUsb =
                            name.Contains("USB", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("DAC", StringComparison.OrdinalIgnoreCase)
                            || devFriendly.Contains("USB", StringComparison.OrdinalIgnoreCase);
                        bool isBluetooth = IsBluetoothEndpoint(id, name, devFriendly);
                        list.Add(new AudioOutputEndpoint(id, name, isUsb, id == defaultId, IsAsio: false, IsBluetooth: isBluetooth));
                    }
                    catch
                    {
                        // Skip unreadable endpoint without dropping remaining devices
                    }
                }
            }
        }
        catch
        {
            // Headless/sandboxed environment without WASAPI audio service
        }

        try
        {
            foreach (string driver in AsioOut.GetDriverNames())
            {
                if (string.IsNullOrWhiteSpace(driver)) continue;
                list.Add(new AudioOutputEndpoint(
                    Id: AsioIdPrefix + driver,
                    FriendlyName: $"ASIO: {driver}",
                    IsUsbDevice: true,
                    IsDefault: false,
                    IsAsio: true
                ));
            }
        }
        catch
        {
            // No ASIO drivers registered on host
        }

        try
        {
            foreach (var ap in TonewiseAirPlayDiscoveryClient.ListDevices())
            {
                if (string.IsNullOrWhiteSpace(ap.Id) || string.IsNullOrWhiteSpace(ap.Host)) continue;
                list.Add(new AudioOutputEndpoint(
                    Id: AirPlayIdPrefix + ap.Id,
                    FriendlyName: $"AirPlay: {ap.Name}",
                    IsUsbDevice: false,
                    IsDefault: false,
                    IsAsio: false,
                    IsBluetooth: false,
                    IsAirPlay: true
                ));
            }
        }
        catch
        {
            // AirPlay native discovery unavailable in minimal/test environments
        }

        return list;
    }

    internal static MMDevice? ResolveDevice(string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                return enumerator.GetDevice(deviceId);
            }
            catch
            {
                // Fallback to default endpoint
            }
        }
        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }
}

public sealed class AudioDeviceChangeWatcher : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator? _enumerator;
    private int _disposed;

    public event Action? EndpointsChanged;

    public AudioDeviceChangeWatcher()
    {
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch
        {
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => EndpointsChanged?.Invoke();

    public void OnDeviceAdded(string pwstrDeviceId) => EndpointsChanged?.Invoke();

    public void OnDeviceRemoved(string deviceId) => EndpointsChanged?.Invoke();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render)
        {
            EndpointsChanged?.Invoke();
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Ignored to avoid notification storms on metadata/volume property updates
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_enumerator is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _enumerator.Dispose(); } catch { }
        }
    }
}

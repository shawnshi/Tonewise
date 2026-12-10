using Microsoft.Win32;

namespace Tonewise.Audio;

public enum AudioOutputMode
{
    WasapiShared,
    WasapiExclusive,
}

public sealed record ApoConflictStatus(bool HasConflict, string? WarningMessage);

/// <summary>
/// Detects whether system-level Equalizer APO is attached to the target WASAPI Shared endpoint
/// so Tonewise can guard against accidental double-EQ filtering.
/// </summary>
public static class SystemApoConflictDetector
{
    private const string EqualizerApoRegistryPath = @"SOFTWARE\EqualizerAPO\Child APOs";

    public static ApoConflictStatus CheckEndpointConflict(
        string? mmDeviceId,
        AudioOutputMode outputMode,
        IEnumerable<string>? injectedRegistrySubkeys = null)
    {
        if (outputMode != AudioOutputMode.WasapiShared || string.IsNullOrWhiteSpace(mmDeviceId))
        {
            return new ApoConflictStatus(false, null);
        }

        string normalizedGuid = ExtractDeviceGuidToken(mmDeviceId);
        if (string.IsNullOrEmpty(normalizedGuid))
        {
            return new ApoConflictStatus(false, null);
        }
        IEnumerable<string> subKeys = injectedRegistrySubkeys ?? EnumerateEqualizerApoEndpointsFromRegistry();

        foreach (string key in subKeys)
        {
            if (key.Contains(normalizedGuid, StringComparison.OrdinalIgnoreCase)
                || key.Contains(mmDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return new ApoConflictStatus(
                    true,
                    "检测到系统级 Equalizer APO 已挂载当前共享端点，建议切换至 WASAPI Exclusive 或暂停内置同类耳机 EQ 以防双重滤波"
                );
            }
        }

        if (injectedRegistrySubkeys is null)
        {
            string? oemApo = DetectOemFxApoForEndpoint(normalizedGuid);
            if (!string.IsNullOrEmpty(oemApo))
            {
                return new ApoConflictStatus(
                    true,
                    $"检测到系统级 OEM 音效处理组件（{oemApo}）已挂载当前共享端点，建议切换至 WASAPI Exclusive 或在系统声音设置中关闭音频增强"
                );
            }
        }

        return new ApoConflictStatus(false, null);
    }

    private static string? DetectOemFxApoForEndpoint(string normalizedGuid)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(normalizedGuid))
        {
            return null;
        }

        try
        {
            string fxPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{normalizedGuid}\FxProperties";
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var fxKey = baseKey.OpenSubKey(fxPath, writable: false);
            if (fxKey is null) return null;

            // PKEY_AudioEndpoint_Disable_SysFx ({1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5): non-zero means Windows Audio Enhancements are disabled.
            object? sysFxDisabled = fxKey.GetValue("{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5");
            if (sysFxDisabled is int disabledInt && disabledInt != 0)
            {
                return null;
            }
            if (sysFxDisabled is byte[] disabledBytes && disabledBytes.Length > 0 && disabledBytes[0] != 0)
            {
                return null;
            }

            foreach (string valueName in fxKey.GetValueNames())
            {
                if (fxKey.GetValue(valueName) is not string raw) continue;
                if (raw.Contains("DOLBYAPO", StringComparison.OrdinalIgnoreCase)) return "Dolby Audio APO";
                if (raw.Contains("ELEVOCAPO", StringComparison.OrdinalIgnoreCase)) return "Elevoc Audio APO";
                if (raw.Contains("NAHIMIC", StringComparison.OrdinalIgnoreCase)) return "Nahimic APO";
                if (raw.Contains("DTSAPO", StringComparison.OrdinalIgnoreCase)) return "DTS Audio APO";
            }
        }
        catch
        {
            // Ignore registry read failure
        }

        return null;
    }

    private static string ExtractDeviceGuidToken(string mmDeviceId)
    {
        int lastDot = mmDeviceId.LastIndexOf('.');
        return lastDot >= 0 && lastDot + 1 < mmDeviceId.Length
            ? mmDeviceId[(lastDot + 1)..].Trim()
            : mmDeviceId.Trim();
    }

    private static IReadOnlyList<string> EnumerateEqualizerApoEndpointsFromRegistry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var apoKey = baseKey.OpenSubKey(EqualizerApoRegistryPath, writable: false);
            return apoKey?.GetSubKeyNames() ?? [];
        }
        catch
        {
            return [];
        }
    }
}

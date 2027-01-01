using Tonewise.Audio;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class PerEndpointSettingsTests
{
    [Fact]
    public void SerializeAndDeserialize_RoundtripsAllPerEndpointFieldsAndClampsOutOfRange()
    {
        var input = new Dictionary<string, EndpointAudioSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["usb-dac-1"] = new(
                FriendlyName: "Headphones (KT USB Audio)",
                PreferWasapiExclusive: true,
                LockVolumeOnBitPerfect: true,
                UseHardwareEndpointVolume: false,
                IsIso226Enabled: true,
                IsTpdfDitherEnabled: true,
                NoiseShapingMode: "Ath5th",
                UpsamplingMode: "Integer4x",
                ResamplerPhaseMode: "MinimumPhase",
                DsdPlaybackMode: "DoP",
                DsdLowPassCutoffKhz: 50,
                SampleRateResyncDelayMs: 999,
                IncludeLfeInDownmix: false,
                ActiveEqFilePath: @"D:\eq\hd600.txt",
                FirImpulseFilePath: @"D:\fir\room.wav",
                FirDryWetMix: 1.5
            ),
            ["airplay:5E:02:14:2A:6A:02"] = new(
                FriendlyName: "AirPlay: Xiaomi Sound-2980",
                PreferWasapiExclusive: false,
                LockVolumeOnBitPerfect: false,
                UseHardwareEndpointVolume: true,
                IsIso226Enabled: false,
                IsTpdfDitherEnabled: true,
                NoiseShapingMode: "TpdfOnly",
                UpsamplingMode: "Off",
                ResamplerPhaseMode: "LinearPhase",
                DsdPlaybackMode: "PcmDxd",
                DsdLowPassCutoffKhz: 20,
                SampleRateResyncDelayMs: -10,
                IncludeLfeInDownmix: true,
                ActiveEqFilePath: null,
                FirImpulseFilePath: null,
                FirDryWetMix: double.NaN
            ),
        };

        string json = DesktopSettingsStore.SerializeDeviceOutputSettings(input);
        var loaded = DesktopSettingsStore.DeserializeDeviceOutputSettings(json);

        Assert.Equal(2, loaded.Count);

        var dac = loaded["usb-dac-1"];
        Assert.True(dac.PreferWasapiExclusive);
        Assert.Equal("Integer4x", dac.UpsamplingMode);
        Assert.Equal("MinimumPhase", dac.ResamplerPhaseMode);
        Assert.Equal("DoP", dac.DsdPlaybackMode);
        Assert.Equal(50, dac.DsdLowPassCutoffKhz);
        Assert.Equal(500, dac.SampleRateResyncDelayMs);
        Assert.Equal(1.0, dac.FirDryWetMix, 3);
        Assert.Equal(@"D:\eq\hd600.txt", dac.ActiveEqFilePath);
        Assert.Equal(@"D:\fir\room.wav", dac.FirImpulseFilePath);

        var ap = loaded["AIRPLAY:5E:02:14:2A:6A:02"];
        Assert.False(ap.PreferWasapiExclusive);
        Assert.True(ap.UseHardwareEndpointVolume);
        Assert.False(ap.IsIso226Enabled);
        Assert.Equal("Off", ap.UpsamplingMode);
        Assert.Equal(30, ap.DsdLowPassCutoffKhz);
        Assert.Equal(0, ap.SampleRateResyncDelayMs);
        Assert.Equal(1.0, ap.FirDryWetMix, 3);
        Assert.Null(ap.ActiveEqFilePath);
        Assert.Null(ap.FirImpulseFilePath);
    }

    [Fact]
    public void TryResolveDeviceOutputSettings_MatchesByExactIdThenFriendlyNameFallback()
    {
        var map = new Dictionary<string, EndpointAudioSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["{0.0.0.00000000}.{old-guid}"] = new(
                FriendlyName: "Speakers (Realtek(R) Audio)",
                UpsamplingMode: "Integer2x",
                IsIso226Enabled: true
            ),
            ["airplay:5E:02:14:2A:6A:02"] = new(
                FriendlyName: "AirPlay: Xiaomi Sound-2980",
                UpsamplingMode: "Off",
                IsIso226Enabled: false,
                UseHardwareEndpointVolume: true
            ),
        };

        Assert.True(DesktopSettingsStore.TryResolveDeviceOutputSettings(
            map,
            "airplay:5E:02:14:2A:6A:02",
            "AirPlay: Xiaomi Sound-2980",
            out var ap));
        Assert.Equal("Off", ap!.UpsamplingMode);
        Assert.True(ap.UseHardwareEndpointVolume);

        Assert.True(DesktopSettingsStore.TryResolveDeviceOutputSettings(
            map,
            "{0.0.0.00000000}.{new-guid-after-driver-update}",
            "speakers (realtek(r) audio)",
            out var realtek));
        Assert.Equal("Integer2x", realtek!.UpsamplingMode);
        Assert.True(realtek.IsIso226Enabled);

        Assert.False(DesktopSettingsStore.TryResolveDeviceOutputSettings(
            map,
            "unknown-id",
            "Unknown Device",
            out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void DeserializeDeviceOutputSettings_ReturnsEmptyOnCorruptJson()
    {
        var res = DesktopSettingsStore.DeserializeDeviceOutputSettings("{not-valid-json");
        Assert.Empty(res);
        Assert.Empty(DesktopSettingsStore.DeserializeDeviceOutputSettings(null));
    }

    [Fact]
    public void DesktopUserSettings_PersistsDeviceOutputSettingsJsonAcrossReload()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"tw_ep_settings_{Guid.NewGuid():N}.json");
        try
        {
            var map = new Dictionary<string, EndpointAudioSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["airplay:5E:02:14:2A:6A:02"] = new(
                    FriendlyName: "AirPlay: Xiaomi Sound-2980",
                    UpsamplingMode: "Off",
                    IsIso226Enabled: false,
                    UseHardwareEndpointVolume: true
                ),
            };
            var settings = new DesktopUserSettings(
                SelectedEndpointId: "airplay:5E:02:14:2A:6A:02",
                DeviceOutputSettingsJson: DesktopSettingsStore.SerializeDeviceOutputSettings(map)
            );
            DesktopSettingsStore.Save(settings, tmp);

            var reloaded = DesktopSettingsStore.Load(tmp);
            var reloadedMap = DesktopSettingsStore.DeserializeDeviceOutputSettings(reloaded.DeviceOutputSettingsJson);
            Assert.True(DesktopSettingsStore.TryResolveDeviceOutputSettings(
                reloadedMap,
                reloaded.SelectedEndpointId,
                "AirPlay: Xiaomi Sound-2980",
                out var cfg));
            Assert.False(cfg!.IsIso226Enabled);
            Assert.True(cfg.UseHardwareEndpointVolume);
            Assert.Equal("Off", cfg.UpsamplingMode);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void DeviceDspProfiles_KeepSeparateEqAndCrossfeedPerEndpoint()
    {
        var dacCfg = DesktopDspChainConfig.CreatePreset(DesktopDspPresetId.Flat) with
        {
            Enabled = true,
            CrossfeedEnabled = true,
        };
        var apCfg = DesktopDspChainConfig.CreatePreset(DesktopDspPresetId.Flat) with
        {
            Enabled = true,
            CrossfeedEnabled = false,
            PreampDb = -2.0,
        };
        var map = new Dictionary<string, DesktopDspChainConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["Headphones (KT USB Audio)"] = dacCfg,
            ["AirPlay: Xiaomi Sound-2980"] = apCfg,
        };

        string json = DesktopDspChainConfig.SerializeDeviceProfileMap(map);
        var loaded = DesktopDspChainConfig.DeserializeDeviceProfileMap(json, clearTransientAbBypass: true);

        Assert.True(loaded["Headphones (KT USB Audio)"].CrossfeedEnabled);
        Assert.False(loaded["AirPlay: Xiaomi Sound-2980"].CrossfeedEnabled);
        Assert.Equal(-2.0, loaded["AirPlay: Xiaomi Sound-2980"].PreampDb, 3);
    }
}

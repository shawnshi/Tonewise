using System.Collections.ObjectModel;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AirPlayEndpointTests
{
    [Fact]
    public void IsAirPlayEndpoint_MatchesPrefixCaseInsensitively()
    {
        Assert.True(AudioDeviceRouter.IsAirPlayEndpoint("airplay:5E:02:14:2A:6A:02"));
        Assert.True(AudioDeviceRouter.IsAirPlayEndpoint("AIRPLAY:manual:192.168.8.114:7000"));
        Assert.False(AudioDeviceRouter.IsAirPlayEndpoint("asio:Focusrite USB ASIO"));
        Assert.False(AudioDeviceRouter.IsAirPlayEndpoint("{0.0.0.00000000}.{1234}"));
        Assert.False(AudioDeviceRouter.IsAirPlayEndpoint(null));
        Assert.False(AudioDeviceRouter.IsAirPlayEndpoint(""));
    }

    [Fact]
    public void AudioOutputEndpoint_DefaultsIsAirPlayFalse()
    {
        var ep = new AudioOutputEndpoint("id-1", "Speakers", IsUsbDevice: false, IsDefault: true);
        Assert.False(ep.IsAirPlay);
        var ap = new AudioOutputEndpoint("airplay:abc", "AirPlay: Xiaomi Sound-2980", IsUsbDevice: false, IsDefault: false, IsAirPlay: true);
        Assert.True(ap.IsAirPlay);
    }

    [Fact]
    public void ProbeHardwareVolumeSupport_ReturnsTrueForAirPlay()
    {
        Assert.True(TonewiseAudioEngine.ProbeHardwareVolumeSupport("airplay:5E:02:14:2A:6A:02"));
        Assert.False(TonewiseAudioEngine.ProbeHardwareVolumeSupport("asio:SomeDriver"));
    }

    [Fact]
    public void MapAttenuationDbToAirPlayDb_ScalesAndMutesProperly()
    {
        Assert.Equal(0.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(0.0, muted: false), 3);
        Assert.Equal(-15.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(-40.0, muted: false), 3);
        Assert.Equal(-144.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(-80.0, muted: false), 3);
        Assert.Equal(-144.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(-79.6, muted: false), 3);
        Assert.Equal(-144.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(-6.0, muted: true), 3);
        Assert.Equal(-144.0f, TonewiseAirPlayOutput.MapAttenuationDbToAirPlayDb(double.NaN, muted: false), 3);
    }

    [Fact]
    public void EndpointReconciler_SelectsAirPlayOnceDiscovered()
    {
        var collection = new ObservableCollection<AudioOutputEndpoint>();
        var local = new AudioOutputEndpoint("wasapi:1", "Realtek", false, true);
        var ap = new AudioOutputEndpoint("airplay:5E:02:14:2A:6A:02", "AirPlay: Xiaomi Sound-2980", false, false, IsAirPlay: true);

        var r1 = AudioEndpointReconciler.ReconcileInPlace(collection, [local], "airplay:5E:02:14:2A:6A:02");
        Assert.True(r1.LostPreviousSelection);
        Assert.Equal("wasapi:1", r1.TargetSelection?.Id);

        var r2 = AudioEndpointReconciler.ReconcileInPlace(collection, [local, ap], "airplay:5E:02:14:2A:6A:02");
        Assert.False(r2.LostPreviousSelection);
        Assert.Equal("airplay:5E:02:14:2A:6A:02", r2.TargetSelection?.Id);
    }

    [Fact]
    public void AirPlayLowLatencyAndSeekFlushContracts_Hold()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Audio", "TonewiseAirPlayOutput.cs")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        string outputSrc = File.ReadAllText(Path.Combine(dir!.FullName, "desktop", "src", "Tonewise.Audio", "TonewiseAirPlayOutput.cs"));
        string engineSrc = File.ReadAllText(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Audio", "TonewiseAudioEngine.cs"));

        Assert.Contains("uint latencyMs = 250", outputSrc);
        Assert.Contains("SetPaused(true)", outputSrc);
        Assert.Contains("SetPaused(false)", outputSrc);
        Assert.Contains("_airPlayOutput?.Flush();", engineSrc);
    }
}

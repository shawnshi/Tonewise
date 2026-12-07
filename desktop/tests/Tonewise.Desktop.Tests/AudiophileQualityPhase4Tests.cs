using System.Text.Json;
using NAudio.Wave;
using Tonewise.Audio;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudiophileQualityPhase4Tests
{
    private sealed class ConstantSampleProvider(WaveFormat fmt, float value) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = fmt;
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = value;
            return count;
        }
    }

    [Fact]
    public void DspSampleProvider_PrimeLeadingSilenceFrames_EmitsExactSilentPreamble()
    {
        var dsp = new DspSampleProvider(new ConstantSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), 0.5f));
        dsp.Configure(null, 0.0);
        dsp.ConfigureDither(false, 24);
        dsp.PrimeLeadingSilenceFrames(256);

        float[] outBuf = new float[512 * 2];
        int read = dsp.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(outBuf.Length, read);

        // First 256 frames (512 samples) must be exact zero
        for (int i = 0; i < 256 * 2; i++)
        {
            Assert.Equal(0.0f, outBuf[i]);
        }
        // Frame 256+ resumes audio (~0.5f)
        Assert.InRange(outBuf[256 * 2], 0.45f, 0.55f);
    }

    [Fact]
    public void HardwareEndpointVolumeController_NullDeviceFailsSafelyWithoutThrowing()
    {
        var ctl = new HardwareEndpointVolumeController(null);
        Assert.False(ctl.IsSupported);
        Assert.False(ctl.TryGetVolumeRange(out _, out _, out _));
        Assert.False(ctl.TryGetMasterVolumeDb(out _));
        Assert.False(ctl.TrySetMasterVolumeDb(-6.0, false, out _));
    }

    [Fact]
    public void DesktopUserSettings_BackwardCompatibleDeserializationAppliesAudiophileDefaults()
    {
        // Legacy JSON missing all 14 new Phase 1-4 properties
        string legacyJson = """
            {
              "LastMusicRoot": "D:\\Music",
              "PreferWasapiExclusive": true,
              "ReplayGainMode": "dynamic"
            }
            """;

        var deserialized = JsonSerializer.Deserialize<DesktopUserSettings>(legacyJson);
        Assert.NotNull(deserialized);
        Assert.True(deserialized.ReplayGainPreventClipping);
        Assert.Equal(0.0, deserialized.HeadroomDb);
        Assert.Equal("LinearPhase", deserialized.ResamplerPhaseMode);
        Assert.Equal("Off", deserialized.UpsamplingMode);
        Assert.Equal("PcmDxd", deserialized.DsdPlaybackMode);
        Assert.Equal(30, deserialized.DsdLowPassCutoffKhz);
        Assert.Equal("Bauer", deserialized.CrossfeedModel);
        Assert.Equal(0.0, deserialized.LeftDelayUs);
        Assert.Equal(0.0, deserialized.RightDelayUs);
        Assert.Equal(0, deserialized.NightDrcStrength);
        Assert.Equal("Ath5th", deserialized.NoiseShapingMode);
        Assert.Equal(0, deserialized.SampleRateResyncDelayMs);
        Assert.False(deserialized.UseHardwareEndpointVolume);
        Assert.False(deserialized.IncludeLfeInDownmix);
    }
}

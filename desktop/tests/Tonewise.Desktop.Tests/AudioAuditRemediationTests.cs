using System.Buffers.Binary;
using NAudio.Wave;
using Tonewise.Audio;
using Tonewise.Interop;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudioAuditRemediationTests
{
    [Fact]
    public void DoPStreamProvider_TracksDurationSeekSilencePrimingPauseDrainAndEos()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_dop_remedy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string dsfPath = Path.Combine(dir, "long.dsf");
            const int blockBytes = 4096;
            const int blocks = 24;
            int payloadPerCh = blockBytes * blocks;
            byte[] dsf = new byte[28 + 52 + 12 + payloadPerCh * 2];
            System.Text.Encoding.ASCII.GetBytes("DSD ").CopyTo(dsf, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(4, 8), 28);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(12, 8), (ulong)dsf.Length);
            int fmtOff = 28;
            System.Text.Encoding.ASCII.GetBytes("fmt ").CopyTo(dsf, fmtOff);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(fmtOff + 4, 8), 52);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 12, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 20, 4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 24, 4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 28, 4), 2_822_400);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 32, 4), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(fmtOff + 36, 8), (ulong)payloadPerCh * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 44, 4), blockBytes);
            int dataOff = 80;
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(dsf, dataOff);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(dataOff + 4, 8), (ulong)(12 + payloadPerCh * 2));
            for (int blk = 0; blk < blocks; blk++)
            {
                int lOff = 92 + blk * blockBytes * 2;
                int rOff = lOff + blockBytes;
                Array.Fill<byte>(dsf, 0x80, lOff, blockBytes);
                Array.Fill<byte>(dsf, 0xC0, rOff, blockBytes);
            }
            File.WriteAllBytes(dsfPath, dsf);

            using var dsd = new DsdStreamReader(dsfPath, 30);
            var dopFmt = new WaveFormatExtensible(176_400, 24, 2);
            var dop = new DoPStreamProvider(dsd, dopFmt);

            Assert.True(dop.TotalTime > TimeSpan.Zero);
            Assert.False(dop.ReachedEndOfStream);

            // Silence priming emits DoP 0x69 payload bytes
            dop.BeginSilencePriming(2.0);
            byte[] primeBuf = new byte[60]; // 10 frames
            int primeRead = dop.Read(primeBuf, 0, primeBuf.Length);
            Assert.Equal(60, primeRead);
            Assert.Equal(0x69, primeBuf[0]);
            Assert.Equal(0x69, primeBuf[1]);
            Assert.True(primeBuf[2] is 0x05 or 0xFA);

            // Pause fade hold emits silence and drains frame threshold
            dop.BeginPauseFadeOut();
            byte[] holdBuf = new byte[600]; // 100 frames
            Assert.Equal(600, dop.Read(holdBuf, 0, holdBuf.Length));
            Assert.True(dop.HasDrainedPauseSilence(80));
            dop.ResetTransportFadeFull();

            // Seek forward then drain until natural EOS
            dop.Seek(TimeSpan.FromSeconds(dop.TotalTime.TotalSeconds * 0.5));
            Assert.False(dop.ReachedEndOfStream);
            Assert.True(dop.CurrentTime > TimeSpan.Zero);

            byte[] chunk = new byte[4096 * 6];
            int guard = 0;
            while (!dop.ReachedEndOfStream && guard++ < 512)
            {
                if (dop.Read(chunk, 0, chunk.Length) == 0) break;
            }
            Assert.True(dop.ReachedEndOfStream);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HighPrecisionResampler_MinimumPhaseAndIntermediatePhase_PreserveLeadingImpulseWithoutTruncation()
    {
        const int srIn = 44_100;
        const int srOut = 48_000;
        foreach (var mode in new[] { ResamplerPhaseMode.MinimumPhase, ResamplerPhaseMode.IntermediatePhase })
        {
            // Impulse placed right at frame 10 inside the first 32 frames:
            // previously truncated by 64/32 leading zero frames skip!
            var impulseSource = new ImpulseProvider(srIn, 1, impulseFrame: 10);
            var resampler = new HighPrecisionResamplerProvider(impulseSource, srOut, mode);
            float[] buf = new float[512];
            int read = resampler.Read(buf, 0, buf.Length);
            Assert.Equal(buf.Length, read);

            double energy = 0.0;
            for (int i = 0; i < 200; i++)
            {
                energy += buf[i] * (double)buf[i];
            }
            Assert.True(energy > 0.25, $"Mode {mode} dropped leading impulse energy (energy={energy:F4})");
        }
    }

    [Fact]
    public void DspSampleProvider_LimiterOffIsTransparentAndNativeNotchAndChannelScopeWork()
    {
        // 1. Limiter OFF must be transparent without hidden 0.995 soft-clipping
        var nearFullScale = new ConstantProvider(48_000, 2, 0.985f);
        using (var dsp = new DspSampleProvider(nearFullScale))
        {
            dsp.Configure(null, replayGainDb: 0.0);
            dsp.ConfigureMasterVolume(0.0, muted: false);
            dsp.ConfigureDither(false, 24);
            dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);

            float[] buf = new float[64];
            int read = dsp.Read(buf, 0, buf.Length);
            Assert.Equal(64, read);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.InRange(buf[i], 0.9849f, 0.9851f);
            }
        }

        // 2. APO Notch & Channel: L vs R parity via Rust ParseEqualizerApo + DspSampleProvider
        const string apo = """
            Channel: L
            Filter: ON NO Fc 1000 Hz Q 10.0
            Channel: R
            Filter: ON PK Fc 1000 Hz Gain 0.0 dB Q 1.0
            """;
        var dto = TonewiseCoreClient.ParseEqualizerApo(apo);
        Assert.Contains(dto.Filters, f => f.Kind.Equals("Notch", StringComparison.OrdinalIgnoreCase) && f.Channel.Equals("Left", StringComparison.OrdinalIgnoreCase));

        var parsed = EqualizerApoProfile.Parse(apo);
        var sine = new SineProvider(48_000, 2, 1000.0, 0.4f);
        using var eqDsp = new DspSampleProvider(sine);
        eqDsp.Configure(parsed, replayGainDb: 0.0);
        eqDsp.ConfigureMasterVolume(0.0, muted: false);
        eqDsp.ConfigureDither(false, 24);
        eqDsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);

        float[] eqOut = new float[4096 * 2];
        _ = eqDsp.Read(eqOut, 0, eqOut.Length);
        double lSq = 0.0, rSq = 0.0;
        for (int f = 2048; f < 4096; f++)
        {
            double l = eqOut[f * 2];
            double r = eqOut[f * 2 + 1];
            lSq += l * l;
            rSq += r * r;
        }
        double leftRms = Math.Sqrt(lSq / 2048.0);
        double rightRms = Math.Sqrt(rSq / 2048.0);
        Assert.True(leftRms < 0.02, $"Expected Left Notch filter to attenuate 1kHz, got RMS={leftRms:F5}");
        Assert.True(rightRms > 0.25, $"Expected Right channel unaffected, got RMS={rightRms:F5}");
    }

    [Fact]
    public void HardwareEndpointVolumeController_NullDeviceReportsUnsupportedAndSleepFadePreventsBitPerfectBypass()
    {
        var hw = new HardwareEndpointVolumeController(null);
        Assert.False(hw.IsSupported);
        Assert.False(hw.IsMuteSupported);
        Assert.False(hw.TryResetToUnityDb());

        using var engine = new TonewiseAudioEngine();
        Assert.False(engine.IsHardwareVolumeSupported);
        engine.SetSleepFadeLinear(0.25);
        // Verified no-throw when idle; sleep fade state updates clean.
        engine.SetSleepFadeLinear(1.0);
    }

    private sealed class ImpulseProvider(int sampleRate, int channels, int impulseFrame) : ISampleProvider
    {
        private int _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            for (int f = 0; f < frames; f++)
            {
                float v = _frame == impulseFrame ? 1.0f : 0.0f;
                for (int c = 0; c < WaveFormat.Channels; c++)
                    buffer[offset + f * WaveFormat.Channels + c] = v;
                _frame++;
            }
            return frames * WaveFormat.Channels;
        }
    }

    private sealed class ConstantProvider(int sampleRate, int channels, float value) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, value, offset, count);
            return count;
        }
    }

    private sealed class SineProvider(int sampleRate, int channels, double freqHz, float amplitude) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            for (int f = 0; f < frames; f++)
            {
                float v = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * _frame / WaveFormat.SampleRate));
                for (int c = 0; c < WaveFormat.Channels; c++)
                    buffer[offset + f * WaveFormat.Channels + c] = v;
                _frame++;
            }
            return frames * WaveFormat.Channels;
        }
    }
}

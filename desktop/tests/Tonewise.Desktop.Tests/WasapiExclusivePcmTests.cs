using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class WasapiExclusivePcmTests
{
    [Fact]
    public void ZeroAllocPcm24_Converts192kHzSamplesAccurately_AndZeroAllocatesInSteadyState()
    {
        const int sampleRate = 192_000;
        const int channels = 2;
        float[] input =
        [
            0.0f, 0.5f,
            -0.5f, 1.0f,
            -1.0f, float.NaN,
            float.PositiveInfinity, 1.5f,
            -1.5f, 0.25f,
        ];

        var source = new RepeatingSampleProvider(input, sampleRate, channels);
        var targetFmt = new WaveFormatExtensible(sampleRate, 24, channels);
        var adapter = new ZeroAllocPcmSampleToWaveProvider(source, targetFmt);

        int framesPerPull = 9_600; // 50 ms at 192 kHz
        int bytesPerPull = framesPerPull * channels * 3; // 57,600 B
        byte[] outBuf = new byte[bytesPerPull];

        // Warmup pull allocates reusable float buffer once
        int firstRead = adapter.Read(outBuf, 0, bytesPerPull);
        Assert.Equal(bytesPerPull, firstRead);

        // Verify exact 24-bit little-endian quantization on the first 5 frames
        Assert.Equal(0, ReadInt24(outBuf, 0));
        Assert.Equal(4_194_304, ReadInt24(outBuf, 3));      // +0.5
        Assert.Equal(-4_194_304, ReadInt24(outBuf, 6));     // -0.5
        Assert.Equal(8_388_607, ReadInt24(outBuf, 9));      // +1.0 clamped to MaxInt24
        Assert.Equal(-8_388_608, ReadInt24(outBuf, 12));    // -1.0
        Assert.Equal(0, ReadInt24(outBuf, 15));             // NaN -> 0
        Assert.Equal(0, ReadInt24(outBuf, 18));             // +Inf -> 0
        Assert.Equal(8_388_607, ReadInt24(outBuf, 21));     // +1.5 clamped
        Assert.Equal(-8_388_608, ReadInt24(outBuf, 24));    // -1.5 clamped
        Assert.Equal(2_097_152, ReadInt24(outBuf, 27));     // +0.25

        // Steady-state pulls must allocate 0 bytes on managed heap (no LOH churn)
        int totalRead = 0;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            totalRead += adapter.Read(outBuf, 0, bytesPerPull);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(bytesPerPull * 20, totalRead);
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void ZeroAllocPcm_AggregatesShortUpstreamReads_PreventingExclusiveZeroFillGlitches()
    {
        // Simulate upstream returning only 64 floats (32 frames) per call while caller asks for 1024 frames
        float[] pattern = new float[64];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = 0.25f;

        var choppySource = new ChunkedSampleProvider(pattern, 192_000, 2, maxSamplesPerRead: 64);
        var adapter = new ZeroAllocPcmSampleToWaveProvider(choppySource, new WaveFormatExtensible(192_000, 24, 2));

        byte[] outBuf = new byte[1024 * 6];
        int read = adapter.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(outBuf.Length, read);
        Assert.Equal(2_097_152, ReadInt24(outBuf, outBuf.Length - 3));
    }

    [Fact]
    public void SelectNativeExclusiveFormat_PrefersFloatThen24BitExtensible_AndSurvivesDriverThrow()
    {
        // Realtek-like endpoint: rejects 32-bit Float, accepts 24-bit Extensible at 192 kHz
        WaveFormat? realtekMatch = ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
            192_000,
            2,
            fmt =>
            {
                if (fmt.Encoding == WaveFormatEncoding.IeeeFloat) throw new InvalidOperationException("Float unsupported");
                return fmt is WaveFormatExtensible && fmt.BitsPerSample == 24;
            });

        Assert.NotNull(realtekMatch);
        Assert.Equal(192_000, realtekMatch!.SampleRate);
        Assert.Equal(24, realtekMatch.BitsPerSample);
        Assert.IsType<WaveFormatExtensible>(realtekMatch);

        // Legacy endpoint supporting only 16-bit PCM
        WaveFormat? pcm16Match = ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
            44_100,
            2,
            fmt => fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16);

        Assert.NotNull(pcm16Match);
        Assert.Equal(16, pcm16Match!.BitsPerSample);
    }

    [Theory]
    [InlineData(44_100, 120, 150)]
    [InlineData(48_000, 120, 150)]
    [InlineData(96_000, 80, 100)]
    [InlineData(192_000, 50, 60)]
    [InlineData(352_800, 50, 60)]
    public void ResolveExclusiveLatencyMs_ScalesDownForHighSampleRates(int sr, int expectedEventMs, int expectedPollMs)
    {
        var (evMs, pollMs) = TonewiseAudioEngine.ResolveExclusiveLatencyMs(sr);
        Assert.Equal(expectedEventMs, evMs);
        Assert.Equal(expectedPollMs, pollMs);
    }

    [Fact]
    public void DualChannelBiquadNode_HotUpdateRampsBothLeftAndRightChannelsSymmetricallyAt96kHz()
    {
        var node = new DualChannelBiquadNode();
        var flat = new EqualizerApoProfile(0.0, [new BiquadSpec(BiquadKind.Peaking, 2800.0, 0.0, 1.4, BiquadChannelScope.All)]);
        var boosted = new EqualizerApoProfile(0.0, [new BiquadSpec(BiquadKind.Peaking, 2800.0, 4.0, 1.4, BiquadChannelScope.All)]);

        node.Configure(flat, 96_000, 2);
        // Feed initial stereo sine burst
        for (int i = 0; i < 512; i++)
        {
            double x = 0.25 * Math.Sin(2.0 * Math.PI * 2800.0 * i / 96_000.0);
            _ = node.ProcessSample(x, 0);
            _ = node.ProcessSample(x, 1);
        }

        // Hot-update to +4 dB at 2.8 kHz and run through the 15ms ramp (1440 frames at 96kHz) + settle
        node.Configure(boosted, 96_000, 2);
        double maxChannelDiff = 0.0;
        double peakL = 0.0, peakR = 0.0;
        for (int i = 0; i < 4000; i++)
        {
            double x = 0.25 * Math.Sin(2.0 * Math.PI * 2800.0 * i / 96_000.0);
            double yL = node.ProcessSample(x, 0);
            double yR = node.ProcessSample(x, 1);
            maxChannelDiff = Math.Max(maxChannelDiff, Math.Abs(yL - yR));
            if (i >= 2500)
            {
                peakL = Math.Max(peakL, Math.Abs(yL));
                peakR = Math.Max(peakR, Math.Abs(yR));
            }
        }

        // Left and right channels must track identically during and after ramp (previously right stayed frozen at 0 dB)
        Assert.True(maxChannelDiff < 1e-9, $"Expected symmetric L/R ramp, got maxDiff={maxChannelDiff}");
        Assert.True(peakR > 0.35, $"Expected right channel to reach +4 dB boost (~0.396), got {peakR:F4}");
        Assert.Equal(peakL, peakR, precision: 6);
    }

    [Fact]
    public void DspSampleProvider_ReplayGainAndCrossfeedHotToggle_AreClicklessAt96kHz()
    {
        // Constant 0.5 DC-like slow sine (100Hz) at 96kHz stereo so any sudden step jump is immediately visible
        float[] wave = new float[960 * 2];
        for (int i = 0; i < 960; i++)
        {
            float v = 0.5f * MathF.Sin(2f * MathF.PI * 100f * i / 96_000f);
            wave[i * 2] = v;
            wave[i * 2 + 1] = -v;
        }

        var source = new RepeatingSampleProvider(wave, 96_000, 2);
        using var dsp = new DspSampleProvider(source);
        dsp.Configure(null, replayGainDb: 0.0);
        dsp.ConfigureDither(false, 24);
        dsp.ConfigureExtendedDsp(false, null, crossfeedEnabled: true, 700, 4.5, 0.28, 0.0, false, limiterEnabled: true, -0.2);

        float[] buf = new float[4096];
        _ = dsp.Read(buf, 0, buf.Length);
        float prevL = buf[^2];
        float prevR = buf[^1];

        // Trigger both a -6 dB ReplayGain step and Crossfeed disable mid-stream
        dsp.SetReplayGainDb(-6.0);
        dsp.ConfigureExtendedDsp(false, null, crossfeedEnabled: false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: true, -0.2);

        _ = dsp.Read(buf, 0, buf.Length);
        float firstJump = MathF.Max(MathF.Abs(buf[0] - prevL), MathF.Abs(buf[1] - prevR));
        Assert.True(firstJump < 0.05f, $"Expected clickless ramp on ReplayGain+Crossfeed transition, got step jump {firstJump:F4}");
    }

    [Fact]
    public void DecodeReadAheadSampleProvider_PrewarmInitialBuffer_PopulatesRingBeforeFirstPull()
    {
        float[] pattern = [0.2f, -0.2f, 0.4f, -0.4f];
        var source = new RepeatingSampleProvider(pattern, 96_000, 2);
        using var readAhead = new DecodeReadAheadSampleProvider(null, source, null);
        readAhead.PrewarmInitialBuffer(targetMs: 50, maxWaitMs: 250);

        float[] buf = new float[4096];
        int read = readAhead.Read(buf, 0, buf.Length);
        Assert.Equal(buf.Length, read);
        Assert.Equal(0.2f, buf[0], precision: 5);
        Assert.Equal(-0.2f, buf[1], precision: 5);
    }

    private static int ReadInt24(byte[] buf, int offset)
    {
        int raw = buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16);
        return (raw & 0x800000) != 0 ? raw | unchecked((int)0xFF000000) : raw;
    }

    private sealed class RepeatingSampleProvider(float[] data, int sampleRate, int channels) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                buffer[offset + i] = data[_pos];
                _pos = (_pos + 1) % data.Length;
            }
            return count;
        }
    }

    private sealed class ChunkedSampleProvider(float[] data, int sampleRate, int channels, int maxSamplesPerRead) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int toRead = Math.Min(count, maxSamplesPerRead);
            for (int i = 0; i < toRead; i++)
            {
                buffer[offset + i] = data[_pos];
                _pos = (_pos + 1) % data.Length;
            }
            return toRead;
        }
    }
}

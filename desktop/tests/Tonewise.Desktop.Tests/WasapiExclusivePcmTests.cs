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

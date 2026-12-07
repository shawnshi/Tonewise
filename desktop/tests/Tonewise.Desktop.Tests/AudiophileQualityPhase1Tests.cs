using System.Buffers.Binary;
using NAudio.Wave;
using Tonewise.Audio;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudiophileQualityPhase1Tests
{
    private sealed class ArraySampleProvider(WaveFormat fmt, float[] data) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = fmt;

        public int Read(float[] buffer, int offset, int count)
        {
            int rem = Math.Min(count, data.Length - _pos);
            if (rem <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, rem);
            _pos += rem;
            return rem;
        }
    }

    private static string WriteTempWav(string dir, int sampleRate, int channels, int frames, double freqHz)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "phase1_test.wav");
        int dataBytes = frames * channels * 2;
        byte[] bytes = new byte[44 + dataBytes];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), 36 + dataBytes);
        System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34, 2), 16);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40, 4), dataBytes);

        int idx = 44;
        for (int f = 0; f < frames; f++)
        {
            double s = Math.Sin(2.0 * Math.PI * freqHz * f / sampleRate) * 0.5;
            short q = (short)Math.Round(s * 32767.0);
            for (int c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(idx, 2), q);
                idx += 2;
            }
        }
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void SymphoniaStreamReader_DecodesAndSeeksWavCleanly()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_sym_cs_{Guid.NewGuid():N}");
        try
        {
            string wavPath = WriteTempWav(dir, 44100, 2, 44100 * 2, 1000.0);
            using var reader = new SymphoniaStreamReader(wavPath);
            Assert.Equal(44100, reader.WaveFormat.SampleRate);
            Assert.Equal(2, reader.WaveFormat.Channels);
            Assert.Equal(16, reader.SourceBitsPerSample);
            Assert.True(Math.Abs(reader.TotalTime.TotalSeconds - 2.0) < 0.05);

            float[] buf = new float[2048];
            int total = 0;
            float maxAbs = 0f;
            while (true)
            {
                int n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                for (int i = 0; i < n; i++) maxAbs = Math.Max(maxAbs, Math.Abs(buf[i]));
                total += n;
            }
            Assert.Equal(44100 * 2 * 2, total);
            Assert.InRange(maxAbs, 0.49f, 0.51f);

            reader.CurrentTime = TimeSpan.FromSeconds(1.0);
            Assert.InRange(reader.CurrentTime.TotalSeconds, 0.9, 1.1);
            int afterSeek = 0;
            while (true)
            {
                int n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                afterSeek += n;
            }
            Assert.InRange(afterSeek, 40000 * 2, 46000 * 2);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReplayGainResolver_PeakAwareClampsExcessivePositiveGain()
    {
        // Track has +6.0 dB RG tag, but peak_linear = 0.95 -> max safe gain = -20*log10(0.95) = +0.4455 dB
        double clamped = ReplayGainResolver.ResolveGainDb(
            "track",
            trackDb: 6.0,
            albumDb: null,
            isAlbumContext: false,
            preAmpWithTagDb: 0.0,
            preAmpWithoutTagDb: 0.0,
            peakLinear: 0.95,
            preventClipping: true);
        Assert.InRange(clamped, 0.44, 0.45);

        // With clipping guard disabled, full +6.0 dB applies
        double unclamped = ReplayGainResolver.ResolveGainDb(
            "track",
            trackDb: 6.0,
            albumDb: null,
            isAlbumContext: false,
            preAmpWithTagDb: 0.0,
            preAmpWithoutTagDb: 0.0,
            peakLinear: 0.95,
            preventClipping: false);
        Assert.Equal(6.0, unclamped, 4);
    }

    [Fact]
    public void ChannelCountSampleProvider_NormalizedBs775DownmixNeverClipsAndFiltersLfe()
    {
        // 5.1 all channels at +1.0 full scale
        const int frames = 512;
        float[] src = new float[frames * 6];
        for (int f = 0; f < frames; f++)
        {
            int b = f * 6;
            src[b + 0] = 1.0f; // FL
            src[b + 1] = 1.0f; // FR
            src[b + 2] = 1.0f; // C
            src[b + 3] = (float)Math.Sin(2.0 * Math.PI * 1000.0 * f / 48000.0); // High-freq test on LFE
            src[b + 4] = 1.0f; // Ls
            src[b + 5] = 1.0f; // Rs
        }

        var downmixNoLfe = new ChannelCountSampleProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6), src),
            2,
            includeLfeInDownmix: false);
        float[] outNoLfe = new float[frames * 2];
        int n = downmixNoLfe.Read(outNoLfe, 0, outNoLfe.Length);
        Assert.Equal(frames * 2, n);
        for (int i = 0; i < n; i++)
        {
            Assert.InRange(outNoLfe[i], -1.0f, 1.0001f);
        }

        // LFE-only signal: 50 Hz should pass; 1 kHz should be strongly attenuated (> 30 dB) by 120 Hz Butterworth LPF
        float[] lfe50 = new float[frames * 6];
        float[] lfe1k = new float[frames * 6];
        for (int f = 0; f < frames; f++)
        {
            lfe50[f * 6 + 3] = (float)Math.Sin(2.0 * Math.PI * 50.0 * f / 48000.0);
            lfe1k[f * 6 + 3] = (float)Math.Sin(2.0 * Math.PI * 1000.0 * f / 48000.0);
        }
        var dm50 = new ChannelCountSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6), lfe50), 2, includeLfeInDownmix: true);
        var dm1k = new ChannelCountSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6), lfe1k), 2, includeLfeInDownmix: true);
        float[] out50 = new float[frames * 2];
        float[] out1k = new float[frames * 2];
        dm50.Read(out50, 0, out50.Length);
        dm1k.Read(out1k, 0, out1k.Length);
        double rms50 = Math.Sqrt(out50.Skip(256).Select(x => (double)x * x).Average());
        double rms1k = Math.Sqrt(out1k.Skip(256).Select(x => (double)x * x).Average());
        Assert.True(rms50 > rms1k * 20.0, $"Expected 120 Hz LPF to attenuate 1 kHz vs 50 Hz: rms50={rms50}, rms1k={rms1k}");
    }
}

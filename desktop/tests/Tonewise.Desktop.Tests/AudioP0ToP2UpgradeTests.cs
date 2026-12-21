using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.Asio;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudioP0ToP2UpgradeTests
{
    [Fact]
    public void BluetoothDetection_AndAdaptiveLimiterCeiling_EnforceMinus1dBtp()
    {
        Assert.True(AudioDeviceRouter.IsBluetoothEndpoint(@"\\?\BTHENUM#DEV_123", "Headphones"));
        Assert.True(AudioDeviceRouter.IsBluetoothEndpoint("id", "Sony WH-1000XM5"));
        Assert.True(AudioDeviceRouter.IsBluetoothEndpoint("id", "AirPods Pro Stereo"));
        Assert.False(AudioDeviceRouter.IsBluetoothEndpoint(@"\\?\USB#VID_20B1", "Topping D90SE USB DAC"));

        using var engine = new TonewiseAudioEngine();
        Assert.Equal(-1.0, engine.ComputeEffectiveLimiterCeilingDb(-0.2, isBluetoothRoute: true), 6);
        Assert.Equal(-2.0, engine.ComputeEffectiveLimiterCeilingDb(-2.0, isBluetoothRoute: true), 6);
        Assert.Equal(-0.2, engine.ComputeEffectiveLimiterCeilingDb(-0.2, isBluetoothRoute: false), 6);
    }

    [Fact]
    public void ReplayGainTargetLufs_SwitchesBetweenMinus18AndMinus14Presets()
    {
        using var engine = new TonewiseAudioEngine();
        Assert.Equal(-18.0, engine.ReplayGainTargetLufs, 6);
        Assert.Equal(-3.0, engine.ResolveEffectiveReplayGainDb(-3.0), 6);

        engine.ReplayGainTargetLufs = -14.0;
        Assert.Equal(1.0, engine.ResolveEffectiveReplayGainDb(-3.0), 6);

        engine.ReplayGainTargetLufs = -5.0; // clamped to -10.0
        Assert.Equal(-10.0, engine.ReplayGainTargetLufs, 6);
    }

    [Fact]
    public void Iso226_2023_Computes3BandContourWithZeroAtUnityAndSmoothScaling()
    {
        var (l0, w0, h0) = Iso226LoudnessNode.ComputeIso226GainsDb(80.0, 0.0);
        Assert.Equal(0.0, l0, 9);
        Assert.Equal(0.0, w0, 9);
        Assert.Equal(0.0, h0, 9);

        var node = new Iso226LoudnessNode(48000, 2);
        node.Configure(true, 80.0, -25.0);
        Assert.True(node.ActiveLowBoostDb >= 6.0 && node.ActiveLowBoostDb <= 12.0, $"low={node.ActiveLowBoostDb}");
        Assert.True(node.ActiveWarmthBoostDb >= 0.8 && node.ActiveWarmthBoostDb <= 3.0, $"warm={node.ActiveWarmthBoostDb}");
        Assert.True(node.ActiveHighBoostDb >= 2.5 && node.ActiveHighBoostDb <= 4.0, $"high={node.ActiveHighBoostDb}");

        // Verify audio remains finite and bounded during ramp
        for (int i = 0; i < 1024; i++)
        {
            double x = Math.Sin(2.0 * Math.PI * 100.0 * i / 48000.0) * 0.1;
            double y = node.ProcessSample(x, 0);
            Assert.True(double.IsFinite(y) && Math.Abs(y) < 1.0);
        }
    }

    private sealed class SyntheticRampProvider : ISampleProvider
    {
        private readonly long _totalFrames;
        private long _cursor;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public SyntheticRampProvider(long totalFrames) => _totalFrames = totalFrames;
        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / 2, (int)Math.Max(0, _totalFrames - _cursor));
            for (int f = 0; f < frames; f++)
            {
                float v = (float)(Math.Sin(2.0 * Math.PI * 440.0 * (_cursor + f) / 48000.0) * 0.25);
                buffer[offset + f * 2] = v;
                buffer[offset + f * 2 + 1] = -v;
            }
            _cursor += frames;
            return frames * 2;
        }
    }

    [Fact]
    public void DecodeReadAhead_LockFreeSpsc_StreamsCleanlyUnderConcurrentReads()
    {
        var src = new SyntheticRampProvider(48000);
        using var ra = new DecodeReadAheadSampleProvider(null, src, null, bufferDurationMs: 400);
        ra.PrewarmInitialBuffer(targetMs: 40, maxWaitMs: 200);

        float[] buf = new float[512];
        int totalSamples = 0;
        for (int i = 0; i < 200; i++)
        {
            int n = ra.Read(buf, 0, buf.Length);
            if (n == 0) break;
            for (int k = 0; k < n; k++) Assert.True(float.IsFinite(buf[k]));
            totalSamples += n;
        }
        Assert.True(totalSamples >= 512 * 100, $"totalSamples={totalSamples}");
    }

    [Fact]
    public void CueSheetSupport_RoundTripsVirtualPathsAndSlicesBoundedRange()
    {
        string vp = CueSheetParser.FormatVirtualPath(@"C:\music\disc.flac", 3, 120_000, 240_500);
        Assert.True(CueSheetParser.TryParseVirtualPath(vp, out var parsed));
        Assert.Equal(@"C:\music\disc.flac", parsed.AudioFilePath);
        Assert.Equal(3, parsed.TrackNumber);
        Assert.Equal(120_000, parsed.StartMs);
        Assert.Equal(240_500, parsed.EndMs);

        var src = new SyntheticRampProvider(48000);
        var sliced = new BoundedRangeSampleProvider(src, 0, 100); // 100 ms = 4800 frames = 9600 samples
        float[] buf = new float[1024];
        int total = 0;
        while (true)
        {
            int n = sliced.Read(buf, 0, buf.Length);
            if (n == 0) break;
            total += n;
        }
        Assert.Equal(4800 * 2, total);
    }

    [Fact]
    public void AsioNativeDsd_PackDsdChannelBuffer_ReversesLsbAndPadsSilence()
    {
        byte[] msb = [0b10110010, 0x0F];
        byte[] dstLsb = new byte[4];
        AsioNativeDsdOutput.PackDsdChannelBuffer(msb, dstLsb, AsioSampleType.DSDInt8LSB1);
        Assert.Equal(0b01001101, dstLsb[0]); // reversed 10110010
        Assert.Equal(0xF0, dstLsb[1]);       // reversed 0x0F
        Assert.Equal(0x96, dstLsb[2]);       // reversed 0x69 DSD silence
        Assert.Equal(0x96, dstLsb[3]);

        byte[] dstMsb = new byte[4];
        AsioNativeDsdOutput.PackDsdChannelBuffer(msb, dstMsb, AsioSampleType.DSDInt8MSB1);
        Assert.Equal(msb[0], dstMsb[0]);
        Assert.Equal(msb[1], dstMsb[1]);
        Assert.Equal(0x69, dstMsb[2]);
        Assert.Equal(0x69, dstMsb[3]);
    }

    [Fact]
    public void DsdStreamReader_ParsesUncompressedSacdIsoAndRejectsDst()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_sacd_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string buildIso(string name, byte frameFormat)
            {
                string path = Path.Combine(dir, name);
                byte[] buf = new byte[540 * 2048];
                int mtoc = 510 * 2048;
                Encoding.ASCII.GetBytes("SACDMTOC").CopyTo(buf, mtoc);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(mtoc + 64, 4), 512);
                int atoc = 512 * 2048;
                Encoding.ASCII.GetBytes("TWOCHTOC").CopyTo(buf, atoc);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(atoc + 0x0C, 4), 2_822_400);
                buf[atoc + 0x40] = frameFormat;
                buf[atoc + 0x42] = 2;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(atoc + 0x48, 4), 520);
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(atoc + 0x4C, 4), 530);
                Array.Fill<byte>(buf, 0x69, 520 * 2048, 10 * 2048);
                File.WriteAllBytes(path, buf);
                return path;
            }

            string rawIso = buildIso("raw.iso", 2);
            using (var reader = new DsdStreamReader(rawIso))
            {
                Assert.Equal(2_822_400, reader.DsdSampleRateHz);
                Assert.Equal(2, reader.Channels);
                byte[] raw = new byte[64];
                int read = reader.ReadRawDsdBytes(raw, 0, raw.Length);
                Assert.Equal(64, read);
                Assert.All(raw, b => Assert.Equal(0x69, b));
            }

            string dstIso = buildIso("dst.iso", 0);
            Assert.Throws<NotSupportedException>(() => new DsdStreamReader(dstIso));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

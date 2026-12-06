using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class Wave2AudioInvariantTests
{
    [Fact]
    public void Resampler_768kTo8k_HandlesMultiChunkWithoutUnboundedGrowth()
    {
        var source = new SineSampleProvider(768_000, 2, 1000.0);
        var resampler = new HighPrecisionResamplerProvider(source, 8_000);

        float[] outBuf = new float[512];
        int totalRead = 0;
        for (int iter = 0; iter < 8; iter++)
        {
            int n = resampler.Read(outBuf, 0, outBuf.Length);
            Assert.Equal(outBuf.Length, n);
            Assert.All(outBuf, s => Assert.True(float.IsFinite(s)));
            totalRead += n;
        }
        Assert.Equal(512 * 8, totalRead);
    }

    [Fact]
    public void DualChannelBiquadNode_MultichannelHotUpdate_CompletesRampOnChannel3Plus()
    {
        var initial = EqualizerApoProfile.Parse("Filter: ON PK Fc 1000 Hz Gain 6.0 dB Q 1.0");
        var updated = EqualizerApoProfile.Parse("Filter: ON PK Fc 1000 Hz Gain -6.0 dB Q 1.0");

        var node = new DualChannelBiquadNode();
        node.Configure(initial, 48_000, 6);
        for (int i = 0; i < 64; i++)
        {
            for (int ch = 0; ch < 6; ch++) _ = node.ProcessSample(0.2, ch);
        }

        node.Configure(updated, 48_000, 6);
        double ch0Tail = 0.0, ch4Tail = 0.0;
        for (int i = 0; i < 4096; i++)
        {
            double x = 0.4 * Math.Sin(2.0 * Math.PI * 1000.0 * i / 48_000.0);
            ch0Tail = node.ProcessSample(x, 0);
            ch4Tail = node.ProcessSample(x, 4);
        }

        Assert.InRange(Math.Abs(ch0Tail - ch4Tail), 0.0, 1e-6);
    }

    [Fact]
    public void DsdStreamReader_ParsesDffPropFsBeforeChnlWithoutSkippingChnl()
    {
        byte[] dff = BuildMinimalDff(sampleRate: 5_644_800, channels: 4, dsdDataBytes: 64);
        string tmp = Path.Combine(Path.GetTempPath(), $"tw_dff_{Guid.NewGuid():N}.dff");
        File.WriteAllBytes(tmp, dff);
        try
        {
            using var reader = new DsdStreamReader(tmp);
            Assert.Equal(4, reader.Channels);
            Assert.Equal(5_644_800, reader.DsdSampleRateHz);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void DsdStreamReader_TruncatedDsfPlanarBlock_ReadsFiniteWithoutOutOfBounds()
    {
        // Claim 1 block (4096 * 2 = 8192 bytes) in DSF header, but truncate file midway into ch 1
        byte[] dsf = BuildTruncatedDsf(blockSize: 4096, channels: 2, actualDataBytes: 4200);
        string tmp = Path.Combine(Path.GetTempPath(), $"tw_dsf_{Guid.NewGuid():N}.dsf");
        File.WriteAllBytes(tmp, dsf);
        try
        {
            using var reader = new DsdStreamReader(tmp);
            float[] pcm = new float[256];
            int read = reader.Read(pcm, 0, pcm.Length);
            Assert.True(read >= 0);
            for (int i = 0; i < read; i++)
            {
                Assert.True(float.IsFinite(pcm[i]));
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public void DspGuards_RejectNaNAndHandleUncExtendedPathsAndTpdfSeeds()
    {
        var badApo = EqualizerApoProfile.Parse(
            "Preamp: NaN dB\nFilter: ON PK Fc NaN Hz Gain 3.0 dB Q 1.0\nFilter: ON PK Fc 1000 Hz Gain 2.0 dB Q 1.0");
        Assert.Equal(0.0, badApo.PreampDb);
        Assert.Single(badApo.Filters);

        Assert.Equal(0.0, DspSampleProvider.SoftLimitSample(double.NaN, 0.98));
        Assert.Equal(0.9, DspSampleProvider.SoftLimitSample(double.PositiveInfinity, 0.9), 6);
        Assert.Equal(-0.9, DspSampleProvider.SoftLimitSample(double.NegativeInfinity, 0.9), 6);

        // Two distinct seeds whose differing bits overlap 0x9E3779B97F4A7C15UL must produce different sequences
        var d0 = new TpdfDitherProcessor(0) { TargetBitDepth = 16 };
        var d1 = new TpdfDitherProcessor(1) { TargetBitDepth = 16 };
        bool anyDifferent = false;
        for (int i = 0; i < 16; i++)
        {
            if (Math.Abs(d0.ProcessSample(0.0) - d1.ProcessSample(0.0)) > 1e-12)
            {
                anyDifferent = true;
                break;
            }
        }
        Assert.True(anyDifferent);

        // Left-only +6 dB shift vs All +6 dB shift, and LowPass with GainDb == 0
        var leftOnly = EqualizerApoProfile.Parse("Channel: L\nFilter: ON PK Fc 1000 Hz Gain 6.0 dB Q 0.7");
        var allCh = EqualizerApoProfile.Parse("Channel: ALL\nFilter: ON PK Fc 1000 Hz Gain 6.0 dB Q 0.7");
        double shiftL = DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(leftOnly, 48_000);
        double shiftAll = DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(allCh, 48_000);
        Assert.True(shiftAll > shiftL + 0.2);

        var lpProfile = EqualizerApoProfile.Parse("Filter: ON LP Fc 400 Hz Q 0.707");
        Assert.True(DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(lpProfile, 48_000) < -0.5);

        string longUnc = @"\\fileserver\music\" + new string('a', 240) + @"\track.flac";
        string extended = TonewiseAudioEngine.ToExtendedPathIfLong(longUnc);
        Assert.StartsWith(@"\\?\UNC\fileserver\music\", extended, StringComparison.Ordinal);
    }

    [Fact]
    public void EndpointReconcilerAndVst3Bridge_HandleDuplicatesAndNonFiniteOutputs()
    {
        var ep = new AudioOutputEndpoint("dev-1", "USB DAC", true, true);
        var current = new List<AudioOutputEndpoint> { ep, ep };
        var result = AudioEndpointReconciler.ReconcileInPlace(current, [ep], "dev-1");
        Assert.True(result.CollectionMutated);
        Assert.Single(current);

        using var vst3 = new SandboxedVst3HostBridge();
        vst3.ConfigureSlots([new Vst3SlotConfig("bad.vst3", double.NaN)], (_, _, _) => 0.5);
        double yNaNMix = vst3.ProcessSample(0.25, 0);
        Assert.Equal(0.25, yNaNMix, 6);

        vst3.ConfigureSlots([new Vst3SlotConfig("inf.vst3", 1.0)], (_, _, _) => double.NaN);
        double yFault = vst3.ProcessSample(0.25, 0);
        Assert.Equal(0.25, yFault, 6);
        Assert.True(vst3.IsFaultedBypass);
    }

    private static byte[] BuildMinimalDff(int sampleRate, int channels, int dsdDataBytes)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        static void WriteBe64(BinaryWriter w, ulong v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            w.Write(b);
        }

        // PROP payload: "SND " (4) + "FS  " (12 + 4) + "CHNL" (12 + 2 + 4*channels)
        ulong fsChunkSize = 4;
        ulong chnlChunkSize = (ulong)(2 + 4 * channels);
        ulong propPayloadSize = 4 + (12 + fsChunkSize) + (12 + chnlChunkSize);
        ulong dsdChunkSize = (ulong)dsdDataBytes;
        ulong frm8Size = 4 + (12 + propPayloadSize) + (12 + dsdChunkSize);

        bw.Write("FRM8"u8);
        WriteBe64(bw, frm8Size);
        bw.Write("DSD "u8);

        bw.Write("PROP"u8);
        WriteBe64(bw, propPayloadSize);
        bw.Write("SND "u8);

        // FS  chunk (4 bytes payload, even) -> previously broke out before CHNL!
        bw.Write("FS  "u8);
        WriteBe64(bw, fsChunkSize);
        Span<byte> fsB = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(fsB, (uint)sampleRate);
        bw.Write(fsB);

        // CHNL chunk
        bw.Write("CHNL"u8);
        WriteBe64(bw, chnlChunkSize);
        Span<byte> chB = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(chB, (ushort)channels);
        bw.Write(chB);
        for (int c = 0; c < channels; c++) bw.Write("SLFT"u8);

        // DSD audio chunk
        bw.Write("DSD "u8);
        WriteBe64(bw, dsdChunkSize);
        bw.Write(new byte[dsdDataBytes]);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildTruncatedDsf(int blockSize, int channels, int actualDataBytes)
    {
        byte[] buf = new byte[28 + 52 + 12 + actualDataBytes];
        Encoding.ASCII.GetBytes("DSD ").CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(4, 8), 28);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(buf, 28);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 52);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28 + 24, 4), (uint)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28 + 28, 4), 2_822_400);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28 + 32, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(28 + 36, 8), 1000);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28 + 44, 4), (uint)blockSize);
        Encoding.ASCII.GetBytes("data").CopyTo(buf, 80);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(84, 8), (ulong)(12 + blockSize * channels));
        return buf;
    }

    private sealed class SineSampleProvider(int sampleRate, int channels, double freqHz) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            int ch = WaveFormat.Channels;
            for (int i = 0; i < frames; i++)
            {
                float v = 0.25f * MathF.Sin((float)(2.0 * Math.PI * freqHz * _frame / WaveFormat.SampleRate));
                _frame++;
                for (int c = 0; c < ch; c++)
                {
                    buffer[offset + i * ch + c] = v;
                }
            }
            return frames * ch;
        }
    }
}

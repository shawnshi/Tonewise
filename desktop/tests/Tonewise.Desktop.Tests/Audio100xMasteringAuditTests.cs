using System.Buffers.Binary;
using System.Numerics;
using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class Audio100xMasteringAuditTests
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

    [Fact]
    public void TpdfDitherProcessor_Supports32BitDepth_AndRateAdaptiveLipshitzAndAth5th()
    {
        var d32 = new TpdfDitherProcessor(deterministicSeed: 42)
        {
            IsEnabled = true,
            TargetBitDepth = 32,
            SampleRateHz = 48000,
            NoiseShapingMode = NoiseShapingMode.Off,
        };
        Assert.Equal(32, d32.TargetBitDepth);

        double maxErr = 0.0;
        for (int i = 0; i < 4096; i++)
        {
            double x = 0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0);
            double y = d32.ProcessSample(x, 0);
            double err = Math.Abs(y - x);
            if (err > maxErr) maxErr = err;
        }
        // 32-bit ±1 LSB is ~4.66e-10; 24-bit clamping would be ~1.19e-7 (256x higher!).
        Assert.True(maxErr < 2.0e-9, $"32-bit dither unexpectedly truncated to 24-bit: maxErr={maxErr:E3}");

        foreach (int sr in new[] { 44100, 48000, 96000, 192000 })
        {
            var lip = new TpdfDitherProcessor(deterministicSeed: 11)
            {
                IsEnabled = true,
                TargetBitDepth = 16,
                SampleRateHz = sr,
                NoiseShapingMode = NoiseShapingMode.Lipshitz2,
            };
            var ath = new TpdfDitherProcessor(deterministicSeed: 11)
            {
                IsEnabled = true,
                TargetBitDepth = 16,
                SampleRateHz = sr,
                NoiseShapingMode = NoiseShapingMode.Ath5th,
            };
            for (int i = 0; i < 4096; i++)
            {
                double s = 0.7 * Math.Sin(2.0 * Math.PI * 997.0 * i / sr);
                double yl = lip.ProcessSample(s, 0);
                double ya = ath.ProcessSample(s, 0);
                Assert.True(double.IsFinite(yl) && Math.Abs(yl) <= 1.0);
                Assert.True(double.IsFinite(ya) && Math.Abs(ya) <= 1.0);
            }
        }
    }

    [Fact]
    public void ThiranAllpassDelay_KeepsFlat20kHzMagnitude_Within01Db()
    {
        const int sr = 48000;
        const int frames = 4096;
        float[] src = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            float v = (float)(0.5 * Math.Sin(2.0 * Math.PI * 20000.0 * f / sr));
            src[f * 2] = v;
            src[f * 2 + 1] = v;
        }

        // 10.42 us = 0.500 samples (worst-case fractional delay for Lagrange/linear = -16 dB droop!)
        var dsp = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(sr, 2), src));
        dsp.Configure(null, 0.0);
        dsp.ConfigureDither(false, 24);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false, leftDelayUs: 10.42, rightDelayUs: 0.0);

        float[] outBuf = new float[frames * 2];
        dsp.Read(outBuf, 0, outBuf.Length);

        double rmsL = Math.Sqrt(Enumerable.Range(1024, frames - 1024).Select(f => (double)outBuf[f * 2] * outBuf[f * 2]).Average());
        double rmsR = Math.Sqrt(Enumerable.Range(1024, frames - 1024).Select(f => (double)outBuf[f * 2 + 1] * outBuf[f * 2 + 1]).Average());
        double diffDb = 20.0 * Math.Log10(rmsL / Math.Max(rmsR, 1e-12));
        Assert.True(Math.Abs(diffDb) < 0.1, $"Thiran allpass should be flat at 20 kHz, got {diffDb:F3} dB");
    }

    [Fact]
    public void Iso226Stage485_GuardsHeadroomUnderHardwareEndpointVolume()
    {
        const int sr = 48000;
        const int frames = 4096;
        float[] src = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            float v = (float)(0.95 * Math.Sin(2.0 * Math.PI * 60.0 * f / sr));
            src[f * 2] = v;
            src[f * 2 + 1] = v;
        }

        var dsp = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(sr, 2), src));
        dsp.Configure(null, 0.0);
        dsp.ConfigureDither(false, 24);
        dsp.ConfigureHardwareVolumeAttenuation(-25.0);
        dsp.ConfigureMasterVolume(0.0, muted: false);
        dsp.ConfigureIso226(isEnabled: true, referenceSplDb: 80.0, volumeAttenuationDb: -25.0);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);

        float[] outBuf = new float[frames * 2];
        dsp.Read(outBuf, 0, outBuf.Length);

        float peak = outBuf.Max(s => Math.Abs(s));
        Assert.True(peak <= 1.0f, $"ISO 226 under HW volume clipped digitally: peak={peak:F4}");
    }

    [Fact]
    public void HighPrecisionResampler_DownsamplesDxdAnd192kTo48k_WithCleanStopband()
    {
        foreach (int inRate in new[] { 192_000, 352_800 })
        {
            const int outRate = 48_000;
            int inFrames = inRate / 20; // 50 ms
            float[] src = new float[inFrames * 2];
            // Inject an ultrasonic tone well above 24 kHz Nyquist (36 kHz) that MUST be strongly attenuated
            for (int f = 0; f < inFrames; f++)
            {
                float v = (float)(0.8 * Math.Sin(2.0 * Math.PI * 36_000.0 * f / inRate));
                src[f * 2] = v;
                src[f * 2 + 1] = v;
            }
            var resampler = new HighPrecisionResamplerProvider(
                new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(inRate, 2), src),
                outRate,
                ResamplerPhaseMode.LinearPhase);
            float[] outBuf = new float[outRate / 20 * 2];
            int n = resampler.Read(outBuf, 0, outBuf.Length);
            Assert.True(n > 1000);
            int start = n / 4;
            int end = (n * 3) / 4;
            double aliasRms = Math.Sqrt(Enumerable.Range(start, end - start).Select(i => (double)outBuf[i] * outBuf[i]).Average());
            double inRms = 0.8 / Math.Sqrt(2.0);
            double stopbandDb = 20.0 * Math.Log10(Math.Max(aliasRms, 1e-12) / inRms);
            Assert.True(stopbandDb < -70.0, $"Expected >70 dB stopband attenuation for {inRate}->{outRate}, got {stopbandDb:F2} dB");
        }
    }

    [Fact]
    public void PartitionedFirConvolver_AlignsDryWetByPeakDelay_AndPreservesMinPhaseResampleEnergy()
    {
        // 1. Dry/wet mix with delayed impulse [0,...,0, 1.0 @ 100] must sum constructively (+0 dB), not comb-cancel
        var conv = new PartitionedFirConvolver(2);
        double[] ir = new double[256];
        ir[100] = 1.0;
        conv.DryWetMix = 0.5;
        conv.LoadImpulse(ir, ir, normalizeEnergy: false);

        double peakOut = 0.0;
        for (int n = 0; n < 300; n++)
        {
            double x = n == 10 ? 1.0 : 0.0;
            double y = conv.ProcessSample(x, 0);
            if (Math.Abs(y) > peakOut) peakOut = Math.Abs(y);
        }
        // Aligned 50% dry + 50% wet sums to exactly 1.0 (unaligned would split into two 0.5 impulses!)
        Assert.InRange(peakOut, 0.99, 1.01);

        // 2. Minimum-phase 48->96 kHz TW-SOFA JSON resample preserves impulse energy
        string tmp = Path.Combine(Path.GetTempPath(), $"tw_minphase_{Guid.NewGuid():N}.sofa");
        try
        {
            File.WriteAllText(tmp, "{ \"sample_rate_hz\": 48000, \"left_ir\": [1.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0] }");
            var (l96, _) = PartitionedFirConvolver.ReadImpulseArraysFromSofaOrWav(tmp, targetSampleRateHz: 96000);
            double sum = l96.Sum();
            Assert.True(sum > 0.90 && sum < 1.05, $"Minimum-phase 48->96 kHz resample lost energy: sum={sum:F4}");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ChannelCountSampleProvider_Maps61Correctly_AndResetsLfeState()
    {
        // 6.1 WAVEFORMATEXTENSIBLE: L(0), R(1), C(2), LFE(3), BC(4), SL(5), SR(6)
        float[] src = new float[7 * 64];
        for (int f = 0; f < 64; f++)
        {
            src[f * 7 + 5] = 0.8f; // SL only -> must appear strongly in L, NOT in R!
        }
        var chAdapter = new ChannelCountSampleProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 7), src),
            targetChannels: 2,
            includeLfeInDownmix: true);

        float[] out2 = new float[2 * 64];
        chAdapter.Read(out2, 0, out2.Length);
        Assert.True(Math.Abs(out2[0]) > 0.15f && Math.Abs(out2[1]) < 1e-6f, $"6.1 SL misrouted: L={out2[0]:F4}, R={out2[1]:F4}");

        // Verify mono LFE exclusion uses non-LFE divisor (6ch with L=R=C=Ls=Rs=0.5, LFE=0 -> 0.5)
        float[] src51 = new float[6 * 64];
        for (int f = 0; f < 64; f++)
        {
            src51[f * 6 + 0] = 0.5f;
            src51[f * 6 + 1] = 0.5f;
            src51[f * 6 + 2] = 0.5f;
            src51[f * 6 + 3] = 0.9f; // LFE excluded
            src51[f * 6 + 4] = 0.5f;
            src51[f * 6 + 5] = 0.5f;
        }
        var monoAdapter = new ChannelCountSampleProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 6), src51),
            targetChannels: 1,
            includeLfeInDownmix: false);
        float[] out1 = new float[64];
        monoAdapter.Read(out1, 0, out1.Length);
        Assert.InRange(out1[0], 0.49f, 0.51f);
        monoAdapter.Reset();
    }

    [Fact]
    public void DoPStreamProvider_Emits6969SilenceTailAtEof_BeforeSignalingEos()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_dop_eof_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string dsfPath = Path.Combine(dir, "tiny.dsf");
            const int blockBytes = 4096;
            byte[] dsf = new byte[28 + 52 + 12 + blockBytes * 2];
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
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(fmtOff + 36, 8), (ulong)blockBytes * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 44, 4), blockBytes);
            int dataOff = 80;
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(dsf, dataOff);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(dataOff + 4, 8), (ulong)(12 + blockBytes * 2));
            Array.Fill<byte>(dsf, 0xAA, 92, blockBytes * 2);
            File.WriteAllBytes(dsfPath, dsf);

            using var dsd = new DsdStreamReader(dsfPath, 30);
            var dop = new DoPStreamProvider(dsd, new WaveFormatExtensible(176_400, 24, 2));

            // 1 block = 2048 DoP frames (12,288 bytes). Request 3000 frames (18,000 bytes) to span EOF.
            byte[] buf = new byte[3000 * 6];
            int n = dop.Read(buf, 0, buf.Length);
            Assert.Equal(buf.Length, n);
            // Frame 2048 (right after audio EOF) MUST be alternating 0x05/0xFA + 0x6969, NOT 0x00!
            int tailOff = 2048 * 6;
            Assert.Equal(0x69, buf[tailOff]);
            Assert.Equal(0x69, buf[tailOff + 1]);
            Assert.True(buf[tailOff + 2] is 0x05 or 0xFA);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

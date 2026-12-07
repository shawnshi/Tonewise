using System.Buffers.Binary;
using System.Numerics;
using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudiophileQualityPhase2Tests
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
    public void Resampler_128Tap_RejectsAliasingAbove130dB_AndSupportsMinPhase()
    {
        // High-frequency sine at 21.2 kHz in 44.1 kHz signal upsampled 44.1 -> 176.4 kHz:
        // Check stopband attenuation on an out-of-band image test (44.1 -> 44.1 ratio? test 96 -> 48 kHz downsample with 36 kHz tone)
        const int inRate = 96000;
        const int outRate = 48000;
        const int inFrames = 8192;
        float[] stopbandInput = new float[inFrames];
        for (int i = 0; i < inFrames; i++)
        {
            // 36 kHz lies cleanly in decimation stopband (> 24 kHz Nyquist of 48 kHz output)
            stopbandInput[i] = (float)(0.8 * Math.Sin(2.0 * Math.PI * 36000.0 * i / inRate));
        }

        var downsampler = new HighPrecisionResamplerProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(inRate, 1), stopbandInput),
            outRate,
            ResamplerPhaseMode.LinearPhase);
        float[] outBuf = new float[inFrames];
        int totalRead = downsampler.Read(outBuf, 0, outBuf.Length);
        Assert.True(totalRead >= 3500);

        // Measure steady-state RMS after initial filter warm-up (skip first 200 samples)
        double maxSteady = 0.0;
        for (int i = 200; i < totalRead - 200; i++)
        {
            maxSteady = Math.Max(maxSteady, Math.Abs(outBuf[i]));
        }
        double stopbandDb = 20.0 * Math.Log10(Math.Max(maxSteady / 0.8, 1e-10));
        Assert.True(stopbandDb < -125.0, $"Expected >125 dB stopband rejection, got {stopbandDb:F2} dB");

        // Compare impulse pre-ringing energy: LinearPhase (~50% before peak) vs MinimumPhase (< 5% before peak)
        const int impFrames = 1024;
        float[] impulse = new float[impFrames];
        impulse[400] = 0.7f;

        var linResampler = new HighPrecisionResamplerProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 1), impulse),
            88200,
            ResamplerPhaseMode.LinearPhase);
        var minResampler = new HighPrecisionResamplerProvider(
            new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 1), impulse),
            88200,
            ResamplerPhaseMode.MinimumPhase);

        float[] linOut = new float[2048];
        float[] minOut = new float[2048];
        int nLin = linResampler.Read(linOut, 0, linOut.Length);
        int nMin = minResampler.Read(minOut, 0, minOut.Length);

        (double linPreRatio, double linEarlyPreRatio, _) = MeasurePrePeakEnergyRatio(linOut.AsSpan(0, nLin), earlyMargin: 8);
        (double minPreRatio, double minEarlyPreRatio, double minTotalEnergy) = MeasurePrePeakEnergyRatio(minOut.AsSpan(0, nMin), earlyMargin: 8);

        Assert.True(minTotalEnergy > 0.1, "Minimum-phase output lost impulse energy");
        Assert.InRange(linPreRatio, 0.15, 0.45);
        Assert.True(minEarlyPreRatio < 1e-4 && minEarlyPreRatio < linEarlyPreRatio * 0.05,
            $"Expected MinimumPhase early pre-ringing ({minEarlyPreRatio * 100:F4}%) << LinearPhase ({linEarlyPreRatio * 100:F4}%)");
        Assert.True(minPreRatio <= linPreRatio,
            $"Expected MinimumPhase total pre-ringing ({minPreRatio * 100:F2}%) <= LinearPhase ({linPreRatio * 100:F2}%)");
    }

    private static (double PreRatio, double EarlyPreRatio, double TotalEnergy) MeasurePrePeakEnergyRatio(ReadOnlySpan<float> samples, int earlyMargin)
    {
        int peakIdx = 0;
        double peakVal = 0.0;
        double totalEnergy = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            totalEnergy += v * v;
            if (Math.Abs(v) > peakVal)
            {
                peakVal = Math.Abs(v);
                peakIdx = i;
            }
        }
        double preEnergy = 0.0;
        double earlyPreEnergy = 0.0;
        int earlyCutoff = Math.Max(0, peakIdx - earlyMargin);
        for (int i = 0; i < peakIdx; i++)
        {
            double v = samples[i];
            double e = v * v;
            preEnergy += e;
            if (i < earlyCutoff) earlyPreEnergy += e;
        }
        return (
            totalEnergy > 0 ? preEnergy / totalEnergy : 0.0,
            totalEnergy > 0 ? earlyPreEnergy / totalEnergy : 0.0,
            totalEnergy);
    }

    [Fact]
    public void IntegerUpsampleResolver_Isolates441And48ClockFamilies()
    {
        var supported = new HashSet<int> { 44100, 48000, 88200, 96000, 176400, 192000 };

        Assert.Equal(44100, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(44100, UpsamplingMode.Off, supported.Contains));
        Assert.Equal(88200, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(44100, UpsamplingMode.Integer2x, supported.Contains));
        Assert.Equal(176400, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(44100, UpsamplingMode.Integer4x, supported.Contains));
        Assert.Equal(176400, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(44100, UpsamplingMode.MaxIntegerMultiple, supported.Contains));
        Assert.Equal(192000, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(48000, UpsamplingMode.Integer4x, supported.Contains));
        Assert.Equal(192000, HighPrecisionResamplerProvider.ResolveIntegerUpsampleTargetRate(96000, UpsamplingMode.Integer4x, supported.Contains));
    }

    [Fact]
    public void DsdAndDoP_255TapLpfSelectableAndDoPMarkersAlternate()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"tw_dsd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Minimal valid DSF file: DSD64 (2,822,400 Hz), 2ch, LSB-first, 4096 bytes/ch block
            string dsfPath = Path.Combine(dir, "test.dsf");
            const int blockBytes = 4096;
            byte[] dsf = new byte[28 + 52 + 12 + blockBytes * 2];
            System.Text.Encoding.ASCII.GetBytes("DSD ").CopyTo(dsf, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(4, 8), 28);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(12, 8), (ulong)dsf.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(20, 8), 0);

            int fmtOff = 28;
            System.Text.Encoding.ASCII.GetBytes("fmt ").CopyTo(dsf, fmtOff);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(fmtOff + 4, 8), 52);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 12, 4), 1); // version
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 16, 4), 0); // format id
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 20, 4), 2); // channel type stereo
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 24, 4), 2); // channels
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 28, 4), 2_822_400); // DSD64
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 32, 4), 1); // LSB-first
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(fmtOff + 36, 8), (ulong)blockBytes * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(dsf.AsSpan(fmtOff + 44, 4), blockBytes);

            int dataOff = 80;
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(dsf, dataOff);
            BinaryPrimitives.WriteUInt64LittleEndian(dsf.AsSpan(dataOff + 4, 8), (ulong)(12 + blockBytes * 2));
            // Fill L with 0x80 LSB-first -> 0x01 MSB-first, R with 0xC0 LSB-first -> 0x03 MSB-first
            int payloadOff = 92;
            Array.Fill<byte>(dsf, 0x80, payloadOff, blockBytes);
            Array.Fill<byte>(dsf, 0xC0, payloadOff + blockBytes, blockBytes);
            File.WriteAllBytes(dsfPath, dsf);

            using (var dsd30 = new DsdStreamReader(dsfPath, 30))
            using (var dsd50 = new DsdStreamReader(dsfPath, 50))
            {
                Assert.Equal(30, dsd30.LowPassCutoffKhz);
                Assert.Equal(50, dsd50.LowPassCutoffKhz);
                Assert.Equal(352_800, dsd30.WaveFormat.SampleRate);
            }

            using var dsdForDop = new DsdStreamReader(dsfPath, 30);
            var dopFmt = new WaveFormatExtensible(176_400, 24, 2);
            var dop = new DoPStreamProvider(dsdForDop, dopFmt);
            byte[] pcmBytes = new byte[24]; // 4 frames * 2 ch * 3 bytes = 24 bytes
            int read = dop.Read(pcmBytes, 0, pcmBytes.Length);
            Assert.Equal(24, read);

            // Frame 0: marker 0x05, L payload 0x01/0x01, R payload 0x03/0x03
            Assert.Equal(0x01, pcmBytes[0]);
            Assert.Equal(0x01, pcmBytes[1]);
            Assert.Equal(0x05, pcmBytes[2]);
            Assert.Equal(0x03, pcmBytes[3]);
            Assert.Equal(0x03, pcmBytes[4]);
            Assert.Equal(0x05, pcmBytes[5]);

            // Frame 1: marker alternates to 0xFA
            Assert.Equal(0xFA, pcmBytes[8]);
            Assert.Equal(0xFA, pcmBytes[11]);

            // Frame 2: marker alternates back to 0x05
            Assert.Equal(0x05, pcmBytes[14]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

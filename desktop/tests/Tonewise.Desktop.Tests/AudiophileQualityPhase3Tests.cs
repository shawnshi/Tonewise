using System.Numerics;
using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudiophileQualityPhase3Tests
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
    public void Headroom_PreventsInterSamplePeakClipping_AndCountsTelemetry()
    {
        // fs/4 alternating pattern [0.95, 0.95, -0.95, -0.95] has continuous-time peak = 0.95 * sqrt(2) = 1.343 (+2.56 dBTP)
        const int frames = 1024;
        float[] src = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            float v = (f & 2) == 0 ? 0.95f : -0.95f;
            src[f * 2] = v;
            src[f * 2 + 1] = v;
        }

        // 1. With +0.1 dB digital gain (discrete peaks remain < 0.97 <= 1.0, yet 4x True Peak = ~1.36 > 1.0):
        // ISP detector must count clips when headroom is 0 dB.
        var dspZero = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2), src));
        dspZero.Configure(null, 0.1);
        dspZero.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false, headroomDb: 0.0);
        float[] out0 = new float[frames * 2];
        dspZero.Read(out0, 0, out0.Length);
        Assert.True(dspZero.TruePeakClipCount > 0, "Expected 4x ISP detector to flag fs/4 0.95 pattern");

        // 2. -3.5 dB headroom drops continuous true peak below 1.0 -> zero ISP clips!
        var dspHeadroom = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2), src));
        dspHeadroom.Configure(null, 0.1);
        dspHeadroom.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false, headroomDb: -3.5);
        float[] out3 = new float[frames * 2];
        dspHeadroom.Read(out3, 0, out3.Length);
        Assert.Equal(0, dspHeadroom.TruePeakClipCount);
    }

    [Fact]
    public void SubSampleDelay_LagrangeCubicAccuracyWithin005Samples()
    {
        const int sr = 48000;
        const int frames = 1024;
        float[] src = new float[frames * 2];
        // Gaussian-windowed tone burst centered at frame 400 in both L and R so peak interpolation is smooth
        for (int f = 0; f < frames; f++)
        {
            double x = f - 400.0;
            float env = (float)(0.6 * Math.Exp(-(x * x) / 32.0));
            src[f * 2] = env;
            src[f * 2 + 1] = env;
        }

        // Delay L by 125.5 us = 6.024 samples at 48 kHz; keep R at 0 us
        var dsp = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(sr, 2), src));
        dsp.Configure(null, 0.0);
        dsp.ConfigureDither(false, 24);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false, leftDelayUs: 125.5, rightDelayUs: 0.0);

        float[] outBuf = new float[frames * 2];
        int n = dsp.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(frames * 2, n);

        // Estimate parabolic interpolated peak position of L vs R
        double peakL = FindParabolicPeakIndex(outBuf, stride: 2, offset: 0, frames);
        double peakR = FindParabolicPeakIndex(outBuf, stride: 2, offset: 1, frames);
        double actualLag = peakL - peakR;
        double expectedLag = 125.5e-6 * sr; // 6.024
        Assert.True(Math.Abs(actualLag - expectedLag) < 0.05, $"Expected lag {expectedLag:F3}, measured {actualLag:F3}");
    }

    private static double FindParabolicPeakIndex(float[] buf, int stride, int offset, int frames)
    {
        int best = 0;
        double bestVal = double.MinValue;
        for (int f = 1; f < frames - 1; f++)
        {
            double v = buf[f * stride + offset];
            if (v > bestVal) { bestVal = v; best = f; }
        }
        double ym1 = buf[(best - 1) * stride + offset];
        double y0 = buf[best * stride + offset];
        double yp1 = buf[(best + 1) * stride + offset];
        double denom = 2.0 * (ym1 - 2.0 * y0 + yp1);
        double delta = Math.Abs(denom) > 1e-12 ? (ym1 - yp1) / denom : 0.0;
        return best + delta;
    }

    [Fact]
    public void EqualizerApoProfile_ParsesRewAndAutoEqNotchAndShelvesCleanly()
    {
        string rewAndAutoEq = """
            * Filter Settings file (Room EQ Wizard V5.30)
            Preamp: -4.2 dB
            Channel: L
            Filter 1: ON PK Fc 63.0 Hz Gain -5.0 dB Q 4.50
            Filter 2: ON NO Fc 250.0Hz Q 8.0
            Filter 3: OFF PK Fc 500 Hz Gain 6.0 dB Q 1.0
            Channel: R
            Filter 4: ON LSC 6 dB Fc 105 Hz Gain 3.5 dB
            Channel: ALL
            Filter 5: ON HSC Fc 10000 Hz Gain -2.0dB Q 0.71
            """;

        var profile = EqualizerApoProfile.Parse(rewAndAutoEq);
        Assert.Equal(-4.2, profile.PreampDb, 3);
        Assert.Equal(4, profile.Filters.Count);
        Assert.Equal(BiquadKind.Peaking, profile.Filters[0].Kind);
        Assert.Equal(BiquadChannelScope.Left, profile.Filters[0].Channel);
        Assert.Equal(BiquadKind.Notch, profile.Filters[1].Kind);
        Assert.Equal(250.0, profile.Filters[1].FrequencyHz, 3);
        Assert.Equal(BiquadKind.LowShelf, profile.Filters[2].Kind);
        Assert.Equal(BiquadChannelScope.Right, profile.Filters[2].Channel);
        Assert.Equal(BiquadKind.HighShelf, profile.Filters[3].Kind);
        Assert.Equal(BiquadChannelScope.All, profile.Filters[3].Channel);

        // Verify Notch magnitude at Fc is deeply attenuated (< -40 dB)
        var notch = new BiquadFilter64(new BiquadSpec(BiquadKind.Notch, 1000.0, 0.0, 5.0), 48000, 1);
        Assert.True(20.0 * Math.Log10(Math.Max(notch.MagnitudeAtHz(1000.0, 48000), 1e-9)) < -40.0);
        Assert.InRange(notch.MagnitudeAtHz(100.0, 48000), 0.99, 1.01);
    }

    [Fact]
    public void CrossfeedModelsAndNightDrc_ProduceValidAcousticBehavior()
    {
        const int frames = 4096;
        float[] leftOnly = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            leftOnly[f * 2] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 200.0 * f / 48000.0));
            leftOnly[f * 2 + 1] = 0.0f;
        }

        foreach (CrossfeedModel model in new[] { CrossfeedModel.Bs2bCmoy, CrossfeedModel.Bs2bJmeier, CrossfeedModel.Linkwitz })
        {
            var dsp = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), leftOnly));
            dsp.Configure(null, 0.0);
            dsp.ConfigureExtendedDsp(false, null, true, 700, 4.5, 0.28, 0.0, false, false, crossfeedModel: model);
            float[] outBuf = new float[frames * 2];
            dsp.Read(outBuf, 0, outBuf.Length);

            double rightRms = Math.Sqrt(Enumerable.Range(512, frames - 512).Select(f => (double)outBuf[f * 2 + 1] * outBuf[f * 2 + 1]).Average());
            Assert.InRange(rightRms, 0.02, 0.45);
        }

        // Night DRC test: loud signal (-6 dBFS) stays controlled with makeup while quiet (-35 dBFS) gets lifted by +5 dB makeup
        float[] quiet = Enumerable.Range(0, frames * 2).Select(i => (float)(0.0177 * Math.Sin(2.0 * Math.PI * 440.0 * (i / 2) / 48000.0))).ToArray();
        float[] loud = Enumerable.Range(0, frames * 2).Select(i => (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * (i / 2) / 48000.0))).ToArray();

        double MeasureRmsGain(float[] data)
        {
            var dsp = new DspSampleProvider(new ArraySampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), data));
            dsp.Configure(null, 0.0);
            dsp.ConfigureDither(false, 24);
            dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, false, nightDrcStrength: 3);
            float[] outB = new float[data.Length];
            dsp.Read(outB, 0, outB.Length);
            double inRms = Math.Sqrt(data.Skip(2048).Select(x => (double)x * x).Average());
            double outRms = Math.Sqrt(outB.Skip(2048).Select(x => (double)x * x).Average());
            return 20.0 * Math.Log10(outRms / inRms);
        }

        double quietBoostDb = MeasureRmsGain(quiet);
        double loudGainDb = MeasureRmsGain(loud);
        Assert.InRange(quietBoostDb, 4.0, 5.5); // +5 dB makeup below -24 dBFS threshold
        Assert.True(loudGainDb < quietBoostDb - 5.0, $"Expected dynamic compression at -6 dBFS: quiet={quietBoostDb:F2} dB, loud={loudGainDb:F2} dB");
    }

    [Theory]
    [InlineData(44100, true)]
    [InlineData(48000, true)]
    [InlineData(96000, false)]
    [InlineData(192000, false)]
    public void Ath5thNoiseShaping_StaysStableAcrossRates_AndDrops2To5kHzFloor(int sampleRate, bool checkStrongAudibleNotch)
    {
        const int n = 65536;
        double[] src = new double[n];
        for (int i = 0; i < n; i++)
        {
            src[i] = 0.75 * Math.Sin(2.0 * Math.PI * 1000.0 * i / sampleRate);
        }

        var flatDither = new TpdfDitherProcessor(deterministicSeed: 7)
        {
            IsEnabled = true,
            TargetBitDepth = 16,
            SampleRateHz = sampleRate,
            NoiseShapingMode = NoiseShapingMode.Off,
        };
        var athDither = new TpdfDitherProcessor(deterministicSeed: 7)
        {
            IsEnabled = true,
            TargetBitDepth = 16,
            SampleRateHz = sampleRate,
            NoiseShapingMode = NoiseShapingMode.Ath5th,
        };

        double[] flatErr = new double[n];
        double[] athErr = new double[n];
        for (int i = 0; i < n; i++)
        {
            double yf = flatDither.ProcessSample(src[i], 0);
            double ya = athDither.ProcessSample(src[i], 0);
            Assert.True(double.IsFinite(ya) && Math.Abs(ya) <= 1.0);
            flatErr[i] = yf - src[i];
            athErr[i] = ya - src[i];
        }

        if (checkStrongAudibleNotch)
        {
            double bandFlat = MeasureBandRms(flatErr, sampleRate, 2000.0, 5000.0);
            double bandAth = MeasureBandRms(athErr, sampleRate, 2000.0, 5000.0);
            double dropDb = 20.0 * Math.Log10(Math.Max(bandFlat, 1e-12) / Math.Max(bandAth, 1e-12));
            Assert.True(dropDb >= 11.5, $"Expected >=11.5 dB 2-5 kHz noise floor reduction at {sampleRate} Hz, got {dropDb:F2} dB");
        }
    }

    private static double MeasureBandRms(double[] signal, int sr, double fLow, double fHigh)
    {
        int n = signal.Length;
        var fft = new Complex[n];
        for (int i = 0; i < n; i++)
        {
            double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
            fft[i] = new Complex(signal[i] * w, 0.0);
        }
        // Cooley-Tukey radix-2 FFT
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (fft[i], fft[j]) = (fft[j], fft[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            var wLen = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    Complex u = fft[i + j];
                    Complex v = fft[i + j + half] * w;
                    fft[i + j] = u + v;
                    fft[i + j + half] = u - v;
                    w *= wLen;
                }
            }
        }

        int binLow = (int)Math.Ceiling(fLow * n / sr);
        int binHigh = (int)Math.Floor(fHigh * n / sr);
        double power = 0.0;
        for (int k = binLow; k <= binHigh; k++)
        {
            double mag = fft[k].Magnitude;
            power += mag * mag;
        }
        return Math.Sqrt(power / Math.Max(1, binHigh - binLow + 1));
    }
}

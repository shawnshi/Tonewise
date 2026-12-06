using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class AudioQualityAndStabilityBenchmarkTests
{
    private sealed class SyntheticSampleProvider : ISampleProvider
    {
        private readonly Func<long, int, float> _generator;
        private readonly long _totalFrames;
        private long _framePos;

        public SyntheticSampleProvider(int sampleRate, int channels, long totalFrames, Func<long, int, float> generator)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _totalFrames = totalFrames;
            _generator = generator;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int channels = WaveFormat.Channels;
            int maxFrames = (int)Math.Min(count / channels, _totalFrames - _framePos);
            if (maxFrames <= 0) return 0;

            for (int f = 0; f < maxFrames; f++)
            {
                long frame = _framePos + f;
                int baseIdx = offset + f * channels;
                for (int c = 0; c < channels; c++)
                {
                    buffer[baseIdx + c] = _generator(frame, c);
                }
            }

            _framePos += maxFrames;
            return maxFrames * channels;
        }
    }

    private sealed class StallingWaveProvider : ISampleProvider
    {
        private readonly int _stallAtFrame;
        private readonly int _stallMs;
        private readonly int _totalFrames;
        private int _framePos;
        private bool _stalledOnce;

        public StallingWaveProvider(int sampleRate, int channels, int stallAtFrame, int stallMs, int totalFrames)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _stallAtFrame = stallAtFrame;
            _stallMs = stallMs;
            _totalFrames = totalFrames;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int channels = WaveFormat.Channels;
            if (!_stalledOnce && _framePos >= _stallAtFrame)
            {
                _stalledOnce = true;
                Thread.Sleep(_stallMs);
            }

            int remaining = _totalFrames - _framePos;
            int frames = Math.Min(count / channels, remaining);
            if (frames <= 0) return 0;

            // Cap chunk size before stall so ring drains right at _stallAtFrame
            if (!_stalledOnce && _framePos + frames > _stallAtFrame)
            {
                frames = Math.Max(1, _stallAtFrame - _framePos);
            }

            for (int f = 0; f < frames; f++)
            {
                float val = 0.8f;
                int baseIdx = offset + f * channels;
                for (int c = 0; c < channels; c++)
                {
                    buffer[baseIdx + c] = val;
                }
            }
            _framePos += frames;
            return frames * channels;
        }
    }

    [Fact]
    public void HighPrecisionResampler_Upsample44100To48000_PreservesPassbandAndChannelIsolation()
    {
        const int srcRate = 44100;
        const int dstRate = 48000;
        const int srcFrames = 4410; // 100 ms
        const double freqHz = 1000.0;

        var source = new SyntheticSampleProvider(srcRate, 2, srcFrames, (frame, ch) =>
            ch == 0 ? (float)(0.5 * Math.Sin(2.0 * Math.PI * freqHz * frame / srcRate)) : 0f);

        var resampler = new HighPrecisionResamplerProvider(source, dstRate);
        var output = new List<float>();
        var chunk = new float[512];
        int read;
        while ((read = resampler.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i < read; i++) output.Add(chunk[i]);
        }

        int outFrames = output.Count / 2;
        double expectedFrames = srcFrames * (double)dstRate / srcRate;
        Assert.InRange(outFrames, expectedFrames * 0.97, expectedFrames * 1.03);

        // Inspect steady-state middle segment (skip filter transient at edges)
        int start = 200;
        int end = outFrames - 200;
        double sumSqL = 0.0;
        double maxAbsR = 0.0;
        for (int f = start; f < end; f++)
        {
            float l = output[f * 2];
            float r = output[f * 2 + 1];
            Assert.True(float.IsFinite(l) && float.IsFinite(r));
            sumSqL += l * l;
            if (Math.Abs(r) > maxAbsR) maxAbsR = Math.Abs(r);
        }

        double rmsL = Math.Sqrt(sumSqL / (end - start));
        double expectedRms = 0.5 / Math.Sqrt(2.0);
        double gainDb = 20.0 * Math.Log10(rmsL / expectedRms);
        Assert.InRange(gainDb, -0.15, 0.15);
        Assert.True(maxAbsR < 1e-6, $"Expected zero crosstalk on silent right channel, got {maxAbsR}");
    }

    [Fact]
    public void HighPrecisionResampler_Downsample96000To48000_RejectsUltrasonicAliasing()
    {
        const int srcRate = 96000;
        const int dstRate = 48000;
        const int srcFrames = 9600; // 100 ms
        const double ultrasonicHz = 36000.0; // Above 24 kHz Nyquist of 48 kHz output

        var source = new SyntheticSampleProvider(srcRate, 1, srcFrames, (frame, _) =>
            (float)Math.Sin(2.0 * Math.PI * ultrasonicHz * frame / srcRate));

        var resampler = new HighPrecisionResamplerProvider(source, dstRate);
        var output = new List<float>();
        var chunk = new float[512];
        int read;
        while ((read = resampler.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i < read; i++) output.Add(chunk[i]);
        }

        // Steady-state region after initial 64-frame filter fill
        double maxAlias = 0.0;
        for (int i = 100; i < output.Count - 100; i++)
        {
            double a = Math.Abs(output[i]);
            if (a > maxAlias) maxAlias = a;
        }

        double attenuationDb = maxAlias > 1e-12 ? -20.0 * Math.Log10(maxAlias) : 140.0;
        Assert.True(attenuationDb >= 75.0, $"Expected >= 75 dB stopband aliasing rejection, got {attenuationDb:F1} dB");
    }

    [Fact]
    public void DspTruePeakLimiter_CatchesInterSamplePeaksAndKeepsBelowKneeTransparent()
    {
        // 1. Transparent 0.97 soft knee check
        double ceiling = Math.Pow(10.0, -0.2 / 20.0); // ~0.9772
        double cleanSample = 0.90; // ~ -0.9 dBFS, well below 0.97 * 0.9772 = 0.9479
        Assert.Equal(cleanSample, DspSampleProvider.SoftLimitSample(cleanSample, ceiling));
        Assert.True(DspSampleProvider.SoftLimitSample(1.8, ceiling) <= ceiling);

        // 2. 4x True Peak ISP test: Fs/4 sine at 45° phase has sample values ±0.7071 (+2 dB boost => ±0.8902),
        // which is BELOW sample ceiling 0.9772, yet its inter-sample analog True Peak is 1.2589 (+2.0 dBTP)!
        const int sampleRate = 48000;
        var ispSource = new SyntheticSampleProvider(sampleRate, 2, 2048, (frame, _) =>
            (float)Math.Sin(Math.PI * 0.5 * frame + Math.PI * 0.25));

        using var dsp = new DspSampleProvider(ispSource);
        dsp.Configure(profile: null, replayGainDb: 2.0);
        dsp.ConfigureDither(isEnabled: false, targetBitDepth: 24);
        dsp.ConfigureExtendedDsp(
            gainMatchedBypass: false,
            rmsShiftDbOverride: null,
            crossfeedEnabled: false,
            crossfeedCutoffHz: 700,
            crossfeedFeedDb: 4.5,
            crossfeedDelayMs: 0.28,
            balanceDb: 0.0,
            monoFold: false,
            limiterEnabled: true,
            limiterCeilingDb: -0.2);

        var buf = new float[2048 * 2];
        int read = dsp.Read(buf, 0, buf.Length);
        Assert.Equal(buf.Length, read);

        // After 3 ms lookahead settles (frames 600..1800), a sample-peak-only limiter would leave
        // samples at ~0.8902, whereas our 4x True Peak limiter must attenuate them to <= 0.7071 * ceiling (~0.691).
        double steadyMaxSample = 0.0;
        for (int f = 600; f < 1800; f++)
        {
            double a = Math.Abs(buf[f * 2]);
            if (a > steadyMaxSample) steadyMaxSample = a;
        }

        Assert.True(steadyMaxSample < 0.75,
            $"Expected 4x True Peak limiter to attenuate +2 dBTP inter-sample peak below 0.75 sample amplitude, got {steadyMaxSample:F4}");
        double peakTpDb = dsp.ReadAndResetPeakTruePeakDb();
        Assert.InRange(peakTpDb, -3.0, 0.0);
    }

    [Fact]
    public void TpdfDither_16BitNoiseShaping_ReducesInBandAudibleNoiseVsFlatTpdf()
    {
        const int n = 4096;
        const double signalAmp = 0.001; // -60 dBFS
        const double signalBin = 93.0; // ~1001 Hz exact bin

        var flatDither = new TpdfDitherProcessor(deterministicSeed: 42)
        {
            IsEnabled = true,
            TargetBitDepth = 16,
            NoiseShapingEnabled = false,
        };
        var shapedDither = new TpdfDitherProcessor(deterministicSeed: 42)
        {
            IsEnabled = true,
            TargetBitDepth = 16,
            NoiseShapingEnabled = true,
        };

        Assert.False(flatDither.IsNoiseShapingActive);
        Assert.True(shapedDither.IsNoiseShapingActive);

        var flatOut = new double[n];
        var shapedOut = new double[n];
        const double scale16 = 32768.0;
        for (int i = 0; i < n; i++)
        {
            double x = signalAmp * Math.Sin(2.0 * Math.PI * signalBin * i / n);
            flatOut[i] = Math.Round(flatDither.ProcessSample(x, 0) * scale16) / scale16;
            shapedOut[i] = Math.Round(shapedDither.ProcessSample(x, 0) * scale16) / scale16;
        }

        // Measure in-band quantization error power across 1-4 kHz (bins 95..370, excluding fundamental bin 93)
        double flatInBandPower = MeasureBandNoisePower(flatOut, 100, 360);
        double shapedInBandPower = MeasureBandNoisePower(shapedOut, 100, 360);
        double reductionDb = 10.0 * Math.Log10(flatInBandPower / Math.Max(shapedInBandPower, 1e-20));
        Assert.True(reductionDb >= 6.0, $"Expected >= 6 dB in-band noise reduction with 16-bit noise shaping, got {reductionDb:F2} dB");

        // 24-bit output stays flat TPDF
        shapedDither.TargetBitDepth = 24;
        Assert.False(shapedDither.IsNoiseShapingActive);
    }

    private static double MeasureBandNoisePower(double[] samples, int startBin, int endBin)
    {
        int n = samples.Length;
        double totalPower = 0.0;
        for (int k = startBin; k <= endBin; k += 4)
        {
            double re = 0.0;
            double im = 0.0;
            double w = 2.0 * Math.PI * k / n;
            for (int i = 0; i < n; i++)
            {
                re += samples[i] * Math.Cos(w * i);
                im -= samples[i] * Math.Sin(w * i);
            }
            totalPower += (re * re + im * im) / ((double)n * n);
        }
        return totalPower;
    }

    [Fact]
    public void BiquadFilter64_DenormalGuard_FlushesLongSilenceTailToExactZero()
    {
        var spec = new BiquadSpec(BiquadKind.Peaking, 1000.0, 6.0, 4.0);
        var filter = new BiquadFilter64(spec, sampleRateHz: 48000, channels: 2);

        _ = filter.ProcessSample(1.0, 0);
        double last = 1.0;
        for (int i = 0; i < 120_000; i++)
        {
            last = filter.ProcessSample(0.0, 0);
        }

        Assert.Equal(0.0, last);
    }

    [Fact]
    public void DecodeReadAhead_ClicklessUnderrunConcealment_FadesSmoothlyWithoutHardJump()
    {
        // Small 200ms ring at 8kHz mono => capacity is clamped to 8192 frames; stall at 1024 frames for 160ms
        var source = new StallingWaveProvider(
            sampleRate: 8000,
            channels: 1,
            stallAtFrame: 1024,
            stallMs: 180,
            totalFrames: 4096);

        using var readAhead = new DecodeReadAheadSampleProvider(null, source, null, bufferDurationMs: 200);
        var collected = new List<float>();
        var buf = new float[512];

        for (int iter = 0; iter < 30; iter++)
        {
            int n = readAhead.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            for (int i = 0; i < n; i++) collected.Add(buf[i]);
        }

        Assert.True(readAhead.UnderrunCount >= 1, "Expected at least one simulated underrun event.");
        Assert.True(collected.Count >= 2048);

        // Verify no abrupt click jump (> 0.15) anywhere after the initial steady-state signal starts
        double maxStep = 0.0;
        for (int i = 10; i < collected.Count; i++)
        {
            double step = Math.Abs(collected[i] - collected[i - 1]);
            if (step > maxStep) maxStep = step;
        }
        Assert.True(maxStep < 0.15, $"Expected clickless underrun fade (< 0.15 step), got {maxStep:F4}");
    }

    [Fact]
    public void MmcssThreadGuard_AndRecoveryPolicy_WorkDeterministically()
    {
        using (var guard = MmcssThreadGuard.RegisterProAudio())
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.True(guard.IsRegistered);
            }
        }

        var invalidated = new AudioPlaybackInterruption(
            "test.flac", TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(240),
            WasExclusive: true, HResult: AudioInterruptionRecoveryPolicy.AudclntEDeviceInvalidated, Reason: "USB unplug");
        var d1 = AudioInterruptionRecoveryPolicy.Classify(invalidated, consecutiveAttempts: 0);
        Assert.Equal(AudioRecoveryAction.WaitAndRetryDevice, d1.Action);
        Assert.True(d1.DelayMs > 0);

        var inUse = invalidated with { HResult = AudioInterruptionRecoveryPolicy.AudclntEDeviceInUse };
        var d2 = AudioInterruptionRecoveryPolicy.Classify(inUse, consecutiveAttempts: 0);
        Assert.Equal(AudioRecoveryAction.FallbackToShared, d2.Action);

        var exhausted = AudioInterruptionRecoveryPolicy.Classify(invalidated, consecutiveAttempts: 3);
        Assert.Equal(AudioRecoveryAction.None, exhausted.Action);
    }

    [Fact]
    public async Task RedTeamRegression_ConcurrentResamplerReset_DitherNaN_AndFastPathTelemetry()
    {
        // 1. Concurrent Reset() vs Read() stress test (P0 fix verification)
        var source = new SyntheticSampleProvider(44100, 2, 44100 * 5, (frame, _) =>
            (float)(0.5 * Math.Sin(2.0 * Math.PI * 440.0 * frame / 44100.0)));
        var resampler = new HighPrecisionResamplerProvider(source, 48000);
        using var cts = new CancellationTokenSource();
        var resetTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                resampler.Reset();
                Thread.SpinWait(50);
            }
        });

        var buf = new float[256];
        for (int i = 0; i < 400; i++)
        {
            int n = resampler.Read(buf, 0, buf.Length);
            for (int k = 0; k < n; k++)
            {
                Assert.True(float.IsFinite(buf[k]));
            }
        }
        cts.Cancel();
        await resetTask;

        // 2. 16-bit noise shaping NaN resilience (P2 fix verification)
        var dither = new TpdfDitherProcessor(deterministicSeed: 7)
        {
            IsEnabled = true,
            TargetBitDepth = 16,
            NoiseShapingEnabled = true,
        };
        double afterNan = dither.ProcessSample(double.NaN, 0);
        Assert.True(double.IsFinite(afterNan));
        double nextClean = dither.ProcessSample(0.25, 0);
        Assert.True(double.IsFinite(nextClean));
        Assert.InRange(nextClean, 0.24, 0.26);

        // 3. DspSampleProvider fast-path PeakTruePeakDb telemetry (P2 fix verification)
        var tone = new SyntheticSampleProvider(48000, 2, 1024, (frame, _) =>
            (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * frame / 48000.0)));
        using var dsp = new DspSampleProvider(tone);
        dsp.ConfigureMasterVolume(-6.0, muted: false);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);
        var dspBuf = new float[1024 * 2];
        _ = dsp.Read(dspBuf, 0, dspBuf.Length);
        double fastPathPeakDb = dsp.ReadAndResetPeakTruePeakDb();
        Assert.InRange(fastPathPeakDb, -14.0, -10.0); // 0.5 (-6 dB) * -6 dB master = -12 dBFS
    }
}

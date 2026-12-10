using System.Buffers.Binary;
using NAudio.Wave;
using Tonewise.Audio;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class PoppingEliminationTests
{
    [Fact]
    public void DualChannelBiquadNode_BandCountChangeAndClearMidStream_IsClickless()
    {
        const int sr = 48_000;
        var profile2 = EqualizerApoProfile.Parse(
            "Filter: ON PK Fc 100 Hz Gain 6.0 dB Q 1.0\nFilter: ON PK Fc 1000 Hz Gain -4.0 dB Q 1.2");
        var profile4 = EqualizerApoProfile.Parse(
            "Filter: ON PK Fc 100 Hz Gain 6.0 dB Q 1.0\nFilter: ON PK Fc 1000 Hz Gain -4.0 dB Q 1.2\nFilter: ON PK Fc 4000 Hz Gain 5.0 dB Q 1.4\nFilter: ON HSC Fc 8000 Hz Gain 3.0 dB Q 0.71");

        var source = new SineStream(sr, 2, 1000.0, 0.35f);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);
        dsp.Configure(profile2, 0.0);

        float[] buf = new float[2048];
        _ = dsp.Read(buf, 0, buf.Length);
        float prevL = buf[^2];

        // Adding 2 bands mid-stream must ramp smoothly without a step click
        dsp.Configure(profile4, 0.0);
        _ = dsp.Read(buf, 0, buf.Length);
        float addJump = MathF.Abs(buf[0] - prevL);
        Assert.True(addJump < 0.04f, $"Expected clickless band addition, got jump {addJump:F5}");
        prevL = buf[^2];

        // Clearing profile (4 -> 0 bands) must smoothly ramp down rather than hard-clearing filter state
        dsp.Configure(null, 0.0);
        _ = dsp.Read(buf, 0, buf.Length);
        float clearJump = MathF.Abs(buf[0] - prevL);
        Assert.True(clearJump < 0.04f, $"Expected clickless EQ clear, got jump {clearJump:F5}");

        // After settling (> 160ms), surplus filters and gain ramp are settled back to identity
        float[] settle = new float[8192 * 2];
        _ = dsp.Read(settle, 0, settle.Length);
        Assert.True(dsp.IsIdentityPassthrough);
    }

    [Fact]
    public void DspSampleProvider_LimiterToggleAndVolumeAcrossZeroDb_HasNo3msDelayJumpPop()
    {
        const int sr = 48_000;
        var source = new SineStream(sr, 2, 120.0, 0.5f);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(null, 0.0);
        dsp.ConfigureMasterVolume(0.0, muted: false);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: true, -0.2);

        // Steady-state at 0 dB volume (limiter bypassed)
        float[] buf1 = new float[2048];
        _ = dsp.Read(buf1, 0, buf1.Length);
        float prevL = buf1[^2];

        // Turning volume down to -1.0 dB activates anyGain + runLimiter (3ms delay line) mid-stream:
        // must NOT output 3ms of zero silence or step-jump!
        dsp.ConfigureMasterVolume(-1.0, muted: false);
        float[] buf2 = new float[2048];
        _ = dsp.Read(buf2, 0, buf2.Length);

        float maxStep = MathF.Abs(buf2[0] - prevL);
        for (int i = 2; i < buf2.Length; i += 2)
        {
            float step = MathF.Abs(buf2[i] - buf2[i - 2]);
            if (step > maxStep) maxStep = step;
        }
        Assert.True(maxStep < 0.04f, $"Expected zero 3ms delay jump pop when limiter activates, got maxStep={maxStep:F5}");

        // Returning to 0 dB volume disables limiter mid-stream: must ramp out cleanly too
        prevL = buf2[^2];
        dsp.ConfigureMasterVolume(0.0, muted: false);
        float[] buf3 = new float[4096];
        _ = dsp.Read(buf3, 0, buf3.Length);
        float maxStepBack = MathF.Abs(buf3[0] - prevL);
        for (int i = 2; i < buf3.Length; i += 2)
        {
            float step = MathF.Abs(buf3[i] - buf3[i - 2]);
            if (step > maxStepBack) maxStepBack = step;
        }
        Assert.True(maxStepBack < 0.04f, $"Expected zero pop when limiter deactivates, got maxStep={maxStepBack:F5}");
    }

    [Fact]
    public void DspSampleProvider_LookaheadLimiter_TransientPeakHasNoEnvelopeCliff()
    {
        const int sr = 48_000;
        // 100 Hz steady sine at 0.5, followed by a sudden +6 dB transient burst
        var source = new TransientBurstStream(sr, 2, burstStartFrame: 500, burstFrames: 200);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(null, replayGainDb: 3.0); // triggers limiter
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: true, -0.2);

        float[] outBuf = new float[1600 * 2];
        _ = dsp.Read(outBuf, 0, outBuf.Length);

        double ceiling = Math.Pow(10.0, -0.2 / 20.0);
        for (int f = 300; f < 1600; f++)
        {
            Assert.True(Math.Abs(outBuf[f * 2]) <= ceiling + 1e-4, $"Limiter exceeded ceiling at frame {f}: {outBuf[f * 2]}");
        }
        // Check second-difference smoothness around burst onset (frames 490..540) to ensure no hard envelope cliff
        double maxSecondDiff = 0.0;
        for (int f = 492; f < 550; f++)
        {
            double d1 = outBuf[f * 2] - outBuf[(f - 1) * 2];
            double d0 = outBuf[(f - 1) * 2] - outBuf[(f - 2) * 2];
            double d2 = Math.Abs(d1 - d0);
            if (d2 > maxSecondDiff) maxSecondDiff = d2;
        }
        Assert.True(maxSecondDiff < 0.12, $"Expected smooth lookahead limiter gain trajectory, got maxSecondDiff={maxSecondDiff:F4}");
    }

    [Fact]
    public void DspSampleProvider_GainMatchedBypassIso226MonoAndBypassToggle_IsClickless()
    {
        const int sr = 48_000;
        var profile = EqualizerApoProfile.Parse("Filter: ON PK Fc 250 Hz Gain 6.0 dB Q 1.0");
        var source = new SineStream(sr, 2, 250.0, 0.4f);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(profile, 0.0);
        dsp.ConfigureIso226(true, 80.0, -24.0);
        dsp.ConfigureMasterVolume(-24.0, muted: false);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, monoFold: false, limiterEnabled: false);

        float[] buf = new float[2048];
        _ = dsp.Read(buf, 0, buf.Length);
        float prevL = buf[^2];

        // Toggle MonoFold + GainMatchedBypass + Iso226 off + IsBypassed true sequentially mid-stream
        dsp.ConfigureExtendedDsp(true, null, false, 700, 4.5, 0.28, 0.0, monoFold: true, limiterEnabled: false);
        _ = dsp.Read(buf, 0, buf.Length);
        Assert.True(MathF.Abs(buf[0] - prevL) < 0.04f, "GainMatchedBypass+Mono toggle jumped");
        prevL = buf[^2];

        dsp.ConfigureIso226(false, 80.0, -24.0);
        _ = dsp.Read(buf, 0, buf.Length);
        Assert.True(MathF.Abs(buf[0] - prevL) < 0.04f, "ISO226 disable jumped");
        prevL = buf[^2];

        dsp.IsBypassed = true;
        _ = dsp.Read(buf, 0, buf.Length);
        Assert.True(MathF.Abs(buf[0] - prevL) < 0.04f, "IsBypassed=true mid-stream jumped");
        prevL = buf[^2];

        float[] settleBypass = new float[8192 * 2];
        _ = dsp.Read(settleBypass, 0, settleBypass.Length);
        Assert.True(dsp.IsIdentityPassthrough);

        dsp.IsBypassed = false;
        _ = dsp.Read(buf, 0, buf.Length);
        Assert.True(MathF.Abs(buf[0] - settleBypass[^2]) < 0.04f, "IsBypassed=false mid-stream jumped");
    }

    [Fact]
    public void DualChannelBiquadNode_ReconcileChainSmooth_AddingBandsPreservesNewBandGain()
    {
        const int sr = 48_000;
        var node = new DualChannelBiquadNode();
        var oneBand = new EqualizerApoProfile(0.0, [new BiquadSpec(BiquadKind.Peaking, 250.0, 0.0, 1.0)]);
        var twoBands = new EqualizerApoProfile(0.0,
        [
            new BiquadSpec(BiquadKind.Peaking, 250.0, 0.0, 1.0),
            new BiquadSpec(BiquadKind.Peaking, 1000.0, 6.0, 1.0),
        ]);

        node.Configure(oneBand, sr, 2, smoothTransition: false);
        for (int i = 0; i < 256; i++)
        {
            double x = 0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * i / sr);
            _ = node.ProcessSample(x, 0);
            _ = node.ProcessSample(x, 1);
        }

        // Adding band #2 mid-stream must keep band #2 at +6 dB instead of ramping it back to identity
        node.Configure(twoBands, sr, 2, smoothTransition: true);
        double peakL = 0.0;
        double peakR = 0.0;
        for (int i = 0; i < 4000; i++)
        {
            double x = 0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * i / sr);
            double yL = node.ProcessSample(x, 0);
            double yR = node.ProcessSample(x, 1);
            if (i >= 2500)
            {
                peakL = Math.Max(peakL, Math.Abs(yL));
                peakR = Math.Max(peakR, Math.Abs(yR));
            }
        }

        // +6 dB on 0.25 amplitude => ~0.4988; if wiped to identity it would stay ~0.25
        Assert.True(peakL > 0.45, $"Expected newly added +6 dB band to persist on L, got peak={peakL:F4}");
        Assert.True(peakR > 0.45, $"Expected newly added +6 dB band to persist on R, got peak={peakR:F4}");
    }

    [Fact]
    public void DspSampleProvider_EofFlushesLimiterTailSmoothlyToZero()
    {
        const int sr = 48_000;
        const int totalFrames = 1000;
        var finiteSource = new FiniteSineStream(sr, 2, 200.0, 0.6f, totalFrames);
        using var dsp = new DspSampleProvider(finiteSource);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(null, replayGainDb: 2.0);
        dsp.ConfigureExtendedDsp(false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: true, -0.2);

        var allOut = new List<float>();
        float[] chunk = new float[512 * 2];
        while (true)
        {
            int n = dsp.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            for (int i = 0; i < n; i++) allOut.Add(chunk[i]);
        }

        Assert.True(dsp.ReachedEndOfStream);
        // Should emit source frames + 3ms limiter lookahead tail (~144 frames = 288 samples)
        Assert.True(allOut.Count > totalFrames * 2, $"Expected flushed tail beyond {totalFrames * 2} samples, got {allOut.Count}");
        float finalSampleL = MathF.Abs(allOut[^2]);
        float finalSampleR = MathF.Abs(allOut[^1]);
        Assert.True(finalSampleL < 1e-4f && finalSampleR < 1e-4f, $"Expected EOF tail to fade smoothly to 0, got ({finalSampleL:F5}, {finalSampleR:F5})");
    }

    [Fact]
    public void DspSampleProvider_GainMatchedBypassMidStreamToggle_RampsSmoothly()
    {
        const int sr = 48_000;
        var profile = EqualizerApoProfile.Parse("Preamp: -4.0 dB\nFilter: ON PK Fc 250 Hz Gain 4.0 dB Q 1.0");
        var source = new SineStream(sr, 2, 120.0, 0.5f);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(profile, replayGainDb: -6.0);
        dsp.ConfigureExtendedDsp(gainMatchedBypass: false, null, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);

        float[] buf = new float[2048];
        _ = dsp.Read(buf, 0, buf.Length);
        float prevL = buf[^2];

        // Toggle GainMatchedBypass ON then OFF mid-stream: _currentAbBypassMix must ramp without a step pop
        dsp.ConfigureExtendedDsp(gainMatchedBypass: true, rmsShiftDbOverride: 3.0, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);
        _ = dsp.Read(buf, 0, buf.Length);
        float jumpOn = MathF.Abs(buf[0] - prevL);
        Assert.True(jumpOn < 0.04f, $"Expected smooth GainMatchedBypass ON ramp, got step {jumpOn:F4}");
        prevL = buf[^2];

        dsp.ConfigureExtendedDsp(gainMatchedBypass: false, rmsShiftDbOverride: 3.0, false, 700, 4.5, 0.28, 0.0, false, limiterEnabled: false);
        _ = dsp.Read(buf, 0, buf.Length);
        float jumpOff = MathF.Abs(buf[0] - prevL);
        Assert.True(jumpOff < 0.04f, $"Expected smooth GainMatchedBypass OFF ramp, got step {jumpOff:F4}");
    }

    [Fact]
    public void DspSampleProvider_CrossfeedReEnableAfterDisable_ClearsStaleDelayHistory()
    {
        const int sr = 48_000;
        // Left-only impulse/DC signal to populate L->R crossfeed delay buffer, then silence
        var source = new SwitchedLeftSignalStream(sr, highFrames: 1024);
        using var dsp = new DspSampleProvider(source);
        dsp.ConfigureDither(false, 24);
        dsp.Configure(null, 0.0);
        dsp.ConfigureExtendedDsp(false, null, crossfeedEnabled: true, 700, 1.5, 0.45, 0.0, false, limiterEnabled: false);

        float[] warm = new float[1024 * 2];
        _ = dsp.Read(warm, 0, warm.Length);

        // Disable crossfeed and run long enough (>150ms) for mix to settle to 0 while source emits silence
        dsp.ConfigureExtendedDsp(false, null, crossfeedEnabled: false, 700, 1.5, 0.45, 0.0, false, limiterEnabled: false);
        float[] silence = new float[8192 * 2];
        _ = dsp.Read(silence, 0, silence.Length);

        // Re-enable crossfeed while input is pure silence: right channel must NOT leak stale delay history
        dsp.ConfigureExtendedDsp(false, null, crossfeedEnabled: true, 700, 1.5, 0.45, 0.0, false, limiterEnabled: false);
        float[] reEnabled = new float[256 * 2];
        _ = dsp.Read(reEnabled, 0, reEnabled.Length);
        float maxLeak = 0f;
        for (int i = 0; i < reEnabled.Length; i++)
        {
            float a = MathF.Abs(reEnabled[i]);
            if (a > maxLeak) maxLeak = a;
        }
        Assert.True(maxLeak < 1e-5f, $"Expected cleared crossfeed delay buffer on re-enable, got leak={maxLeak:E2}");
    }

    [Fact]
    public void DspSampleProvider_PrecomputedPreampAndRmsShift_MatchesDynamicComputation()
    {
        const int sr = 96_000;
        var profile = EqualizerApoProfile.Parse(
            "Preamp: -1.5 dB\nFilter: ON PK Fc 120 Hz Gain 4.5 dB Q 1.1\nFilter: ON HSC Fc 8000 Hz Gain 2.0 dB Q 0.71");
        double rgDb = -3.2;

        double expectedPreamp = profile.ComputeEffectivePreampDb(rgDb, sr);
        double expectedRms = DesktopDspChainConfig.EstimateRmsLoudnessShiftDb(profile, sr);

        using var dspDynamic = new DspSampleProvider(new SineStream(sr, 2, 1000.0, 0.3f));
        dspDynamic.ConfigureDither(false, 24);
        dspDynamic.Configure(profile, rgDb);

        using var dspPrecomputed = new DspSampleProvider(new SineStream(sr, 2, 1000.0, 0.3f));
        dspPrecomputed.ConfigureDither(false, 24);
        dspPrecomputed.Configure(profile, rgDb, expectedPreamp, expectedRms);

        Assert.Equal(dspDynamic.EffectivePreampDb, dspPrecomputed.EffectivePreampDb, precision: 9);
        float[] a = new float[512];
        float[] b = new float[512];
        _ = dspDynamic.Read(a, 0, a.Length);
        _ = dspPrecomputed.Read(b, 0, b.Length);
        for (int i = 0; i < a.Length; i++)
        {
            Assert.Equal(a[i], b[i], precision: 5);
        }
    }

    [Fact]
    public void DecodeReadAhead_ConcealFadeScalesWithSampleRateAt192kHz()
    {
        var source192 = new SineStream(192_000, 2, 440.0, 0.3f);
        using var ra192 = new DecodeReadAheadSampleProvider(null, source192, null);
        Assert.Equal(960, ra192.ConcealFadeFrameCount); // 5 ms at 192 kHz

        var source44 = new SineStream(44_100, 2, 440.0, 0.3f);
        using var ra44 = new DecodeReadAheadSampleProvider(null, source44, null);
        Assert.Equal(220, ra44.ConcealFadeFrameCount); // ~5 ms at 44.1 kHz (Math.Round(220.5) == 220)
    }

    [Fact]
    public void TonewiseWasapiOut_AndEngineDrainContracts_PreventExclusivePauseAndDrainPops()
    {
        string audioDir = Path.Combine(FindRepoRoot(), "desktop", "src", "Tonewise.Audio");
        string wasapiSrc = File.ReadAllText(Path.Combine(audioDir, "TonewiseWasapiOut.cs"));
        string engineSrc = File.ReadAllText(Path.Combine(audioDir, "TonewiseAudioEngine.cs"));

        // TonewiseWasapiOut must stop + reset AudioClient on Pause(), re-apply AudioCategory_Media on 0x88890019, and drain EOF ring
        Assert.Contains("AudclntEBufferSizeNotAligned", wasapiSrc);
        Assert.Contains("WasapiMediaCategoryHelper.TryConfigureAudioClientMediaCategory(_audioClient);", wasapiSrc);
        Assert.Contains("_audioClient.Stop();", wasapiSrc);
        Assert.Contains("_audioClient.Reset();", wasapiSrc);
        Assert.Contains("DrainHardwareRingBeforeStop();", wasapiSrc);

        // TonewiseAudioEngine must track real drain/period windows and wire TonewiseWasapiOut
        Assert.Contains("new TonewiseWasapiOut(", engineSrc);
        Assert.Contains("_outputDrainLatencyMs", engineSrc);
        Assert.Contains("_outputPeriodMs", engineSrc);
        Assert.Contains("PrecomputedEffectivePreampDb", engineSrc);
        Assert.Contains("PrecomputedRmsShiftDb", engineSrc);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Tonewise.sln")) || Directory.Exists(Path.Combine(dir, ".git")))
            {
                return Directory.Exists(Path.Combine(dir, "desktop")) ? dir : Directory.GetParent(dir)!.FullName;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate Tonewise repository root.");
    }

    [Fact]
    public void DecodeReadAhead_MidPullUnderrun_FadesSmoothlyWithoutShortReadOrLongStall()
    {
        // Producer pauses after 600 frames (< buffer pull size of 1024 frames) for 120 ms
        var source = new MidPullStallProvider(48_000, 2, stallAtFrame: 600, stallMs: 120, totalFrames: 4000);
        using var readAhead = new DecodeReadAheadSampleProvider(null, source, null, bufferDurationMs: 200);
        Thread.Sleep(30); // allow first 600 frames into ring

        float[] buf = new float[1024 * 2];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int read = readAhead.Read(buf, 0, buf.Length);
        sw.Stop();

        Assert.Equal(buf.Length, read); // Never returns a non-EOF short read
        Assert.True(readAhead.UnderrunCount >= 1);
        Assert.True(sw.ElapsedMilliseconds < 80, $"Audio pull stalled too long: {sw.ElapsedMilliseconds} ms (producer stall was 120 ms)");

        // Verify smooth 64-frame fade-out around frame 600 (no hard jump from 0.6 to 0.0)
        float maxStep = 0.0f;
        for (int f = 590; f < 700; f++)
        {
            float step = MathF.Abs(buf[f * 2] - buf[(f - 1) * 2]);
            if (step > maxStep) maxStep = step;
        }
        Assert.True(maxStep < 0.05f, $"Expected smooth mid-pull underrun fade-out, got step={maxStep:F4}");
    }

    [Fact]
    public void ZeroAllocPcm_Selects32BitIntPcmAnd24In32_AndSharedFloatIsZeroAlloc()
    {
        // Hardware that only accepts 24-in-32 PCM Extensible (rejects float and 24-bit packed)
        WaveFormat? fmt24In32 = ZeroAllocPcmSampleToWaveProvider.SelectNativeExclusiveFormat(
            96_000,
            2,
            fmt => fmt is WaveFormatExtensible ext
                && ext.BitsPerSample == 32
                && !ZeroAllocPcmSampleToWaveProvider.IsIeeeFloatFormat(ext)
                && ZeroAllocPcmSampleToWaveProvider.ResolveValidBitsPerSample(ext) == 24);

        Assert.NotNull(fmt24In32);
        Assert.Equal(32, fmt24In32!.BitsPerSample);
        Assert.Equal(24, ZeroAllocPcmSampleToWaveProvider.ResolveValidBitsPerSample(fmt24In32));
        Assert.False(ZeroAllocPcmSampleToWaveProvider.IsIeeeFloatFormat(fmt24In32));

        // Verify 24-in-32 shifts 24-bit quantized sample into top 24 bits (LSB byte = 0)
        var src = new SineStream(96_000, 2, 1000.0, 0.5f);
        var provider24In32 = new ZeroAllocPcmSampleToWaveProvider(src, fmt24In32);
        byte[] outBytes = new byte[256 * 2 * 4];
        int readBytes = provider24In32.Read(outBytes, 0, outBytes.Length);
        Assert.Equal(outBytes.Length, readBytes);
        for (int i = 0; i < outBytes.Length; i += 4)
        {
            Assert.Equal(0, outBytes[i]); // bottom 8 bits zero in 24-in-32
        }

        // Verify Shared Float provider + ChannelCountSampleProvider zero-alloc steady state
        var monoSrc = new SineStream(48_000, 1, 1000.0, 0.25f);
        var chAdapter = new ChannelCountSampleProvider(monoSrc, 2);
        var sharedProvider = ZeroAllocPcmSampleToWaveProvider.CreateSharedFloatProvider(chAdapter, registerRenderThreadMmcss: false);
        byte[] sharedOut = new byte[1024 * 2 * 4];
        _ = sharedProvider.Read(sharedOut, 0, sharedOut.Length); // warmup
        int sharedReadTotal = 0;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            sharedReadTotal += sharedProvider.Read(sharedOut, 0, sharedOut.Length);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(sharedOut.Length * 10, sharedReadTotal);
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void HighPrecisionResampler_0dBfsTransient_RemainsLinearAndDownstreamLimiterProtectsGibbsOvershoot()
    {
        // Alternating +/- 1.0 step at 44.1 kHz creates Gibbs overshoot when sinc-interpolated to 48 kHz.
        // The resampler itself stays strictly linear without hidden tanh clipping, while downstream
        // DspSampleProvider's 3 ms 4x True Peak lookahead limiter bounds steady-state peaks safely.
        var source = new AlternatingSquareStream(44_100, 2, 1.0f);
        var resampler = new HighPrecisionResamplerProvider(source, 48_000);
        using var dsp = new DspSampleProvider(resampler);
        dsp.Configure(null, replayGainDb: 0.0);
        dsp.ConfigureMasterVolume(0.0, muted: false);
        dsp.ConfigureDither(false, 24);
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

        float[] rawResampled = new float[512];
        var rawSource = new AlternatingSquareStream(44_100, 2, 1.0f);
        var rawOnly = new HighPrecisionResamplerProvider(rawSource, 48_000);
        int rawRead = rawOnly.Read(rawResampled, 0, rawResampled.Length);
        Assert.Equal(rawResampled.Length, rawRead);
        Assert.Contains(rawResampled, s => MathF.Abs(s) > 0.996f);

        float[] protectedOut = new float[4096];
        int protectedRead = dsp.Read(protectedOut, 0, protectedOut.Length);
        Assert.Equal(protectedOut.Length, protectedRead);
        for (int i = 512; i < protectedOut.Length; i++)
        {
            Assert.InRange(protectedOut[i], -0.996f, 0.996f);
        }
    }

    private sealed class SineStream(int sampleRate, int channels, double freqHz, float amplitude) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            int ch = WaveFormat.Channels;
            for (int f = 0; f < frames; f++)
            {
                float v = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * _frame / WaveFormat.SampleRate));
                _frame++;
                for (int c = 0; c < ch; c++) buffer[offset + f * ch + c] = v;
            }
            return frames * ch;
        }
    }

    private sealed class AlternatingSquareStream(int sampleRate, int channels, float amplitude) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            int ch = WaveFormat.Channels;
            for (int f = 0; f < frames; f++)
            {
                float v = ((_frame / 4) % 2 == 0) ? amplitude : -amplitude;
                _frame++;
                for (int c = 0; c < ch; c++) buffer[offset + f * ch + c] = v;
            }
            return frames * ch;
        }
    }

    private sealed class TransientBurstStream(int sampleRate, int channels, int burstStartFrame, int burstFrames) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / WaveFormat.Channels;
            int ch = WaveFormat.Channels;
            for (int f = 0; f < frames; f++)
            {
                float amp = (_frame >= burstStartFrame && _frame < burstStartFrame + burstFrames) ? 1.0f : 0.4f;
                float v = amp * MathF.Sin((float)(2.0 * Math.PI * 100.0 * _frame / WaveFormat.SampleRate));
                _frame++;
                for (int c = 0; c < ch; c++) buffer[offset + f * ch + c] = v;
            }
            return frames * ch;
        }
    }

    private sealed class MidPullStallProvider(int sampleRate, int channels, int stallAtFrame, int stallMs, int totalFrames) : ISampleProvider
    {
        private int _framePos;
        private bool _stalled;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            if (!_stalled && _framePos >= stallAtFrame)
            {
                _stalled = true;
                Thread.Sleep(stallMs);
            }
            int frames = Math.Min(count / channels, totalFrames - _framePos);
            if (frames <= 0) return 0;
            if (!_stalled && _framePos + frames > stallAtFrame)
            {
                frames = Math.Max(1, stallAtFrame - _framePos);
            }
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < channels; c++) buffer[offset + f * channels + c] = 0.6f;
            }
            _framePos += frames;
            return frames * channels;
        }
    }

    private sealed class FiniteSineStream(int sampleRate, int channels, double freqHz, float amplitude, int totalFrames) : ISampleProvider
    {
        private int _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / channels, totalFrames - _frame);
            if (frames <= 0) return 0;
            for (int f = 0; f < frames; f++)
            {
                float v = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * _frame / sampleRate));
                _frame++;
                for (int c = 0; c < channels; c++) buffer[offset + f * channels + c] = v;
            }
            return frames * channels;
        }
    }

    private sealed class SwitchedLeftSignalStream(int sampleRate, int highFrames) : ISampleProvider
    {
        private int _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            for (int f = 0; f < frames; f++)
            {
                float v = _frame < highFrames ? 0.5f : 0.0f;
                _frame++;
                buffer[offset + f * 2] = v;
                buffer[offset + f * 2 + 1] = 0.0f;
            }
            return frames * 2;
        }
    }
}

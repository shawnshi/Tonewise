using System.Runtime.InteropServices;

namespace Tonewise.Interop;

public readonly record struct NativeDspTelemetry(
    double PeakTruePeakDb,
    double LimiterGrDb,
    ulong TruePeakClipCount
);

public readonly record struct NativeBiquadBand(
    byte Kind,
    byte Channel,
    bool Enabled,
    double FreqHz,
    double GainDb,
    double Q
);

public readonly record struct NativeDspConfig(
    bool Enabled,
    bool ExternalBridgeMode,
    bool GainMatchedBypass,
    bool CrossfeedEnabled,
    byte CrossfeedModel,
    bool InvertLeftPhase,
    bool InvertRightPhase,
    bool MonoFold,
    byte NightDrcStrength,
    bool LimiterEnabled,
    double PreampDb,
    double HeadroomDb,
    double CrossfeedCutoffHz,
    double CrossfeedFeedDb,
    double CrossfeedDelayMs,
    double BalanceDb,
    double LimiterCeilingDb,
    double PrecomputedMaxBoostDb = -1.0,
    double PrecomputedRmsShiftDb = double.NaN
);

/// <summary>
/// Safe zero-allocation P/Invoke wrapper over Rust <c>TonewiseRtDspEngine</c>.
/// </summary>
public sealed class TonewiseNativeDsp : IDisposable
{
    private IntPtr _handle;
    private int _disposed;
    private TonewiseCoreNative.TonewiseBiquadBandC[] _bandScratch = new TonewiseCoreNative.TonewiseBiquadBandC[64];

    public TonewiseNativeDsp(int sampleRateHz, int channels)
    {
        SampleRateHz = Math.Max(sampleRateHz, 8000);
        Channels = Math.Clamp(channels, 1, 8);
        _handle = TonewiseCoreNative.tonewise_dsp_create((uint)SampleRateHz, (uint)Channels);
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create native Rust DSP engine.");
        }
    }

    ~TonewiseNativeDsp()
    {
        Dispose(disposing: false);
    }

    public int SampleRateHz { get; }
    public int Channels { get; }

    public void Reset()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return;
        TonewiseCoreNative.tonewise_dsp_reset(_handle);
    }

    public void MarkProcessed()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return;
        TonewiseCoreNative.tonewise_dsp_mark_processed(_handle);
    }

    public bool IsSettling()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return false;
        return TonewiseCoreNative.tonewise_dsp_is_settling(_handle) != 0;
    }

    public void ResetClipCount()
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return;
        TonewiseCoreNative.tonewise_dsp_reset_clip_count(_handle);
    }

    public void Configure(in NativeDspConfig cfg, ReadOnlySpan<NativeBiquadBand> bands)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero) return;
        int count = Math.Min(bands.Length, _bandScratch.Length);
        for (int i = 0; i < count; i++)
        {
            ref readonly var b = ref bands[i];
            _bandScratch[i] = new TonewiseCoreNative.TonewiseBiquadBandC
            {
                Kind = b.Kind,
                Channel = b.Channel,
                Enabled = b.Enabled ? (byte)1 : (byte)0,
                Pad = 0,
                FreqHz = b.FreqHz,
                GainDb = b.GainDb,
                Q = b.Q,
            };
        }

        var nativeCfg = new TonewiseCoreNative.TonewiseDspConfigC
        {
            Enabled = cfg.Enabled ? (byte)1 : (byte)0,
            ExternalBridgeMode = cfg.ExternalBridgeMode ? (byte)1 : (byte)0,
            GainMatchedBypass = cfg.GainMatchedBypass ? (byte)1 : (byte)0,
            CrossfeedEnabled = cfg.CrossfeedEnabled ? (byte)1 : (byte)0,
            CrossfeedModel = cfg.CrossfeedModel,
            InvertLeftPhase = cfg.InvertLeftPhase ? (byte)1 : (byte)0,
            InvertRightPhase = cfg.InvertRightPhase ? (byte)1 : (byte)0,
            MonoFold = cfg.MonoFold ? (byte)1 : (byte)0,
            NightDrcStrength = cfg.NightDrcStrength,
            LimiterEnabled = cfg.LimiterEnabled ? (byte)1 : (byte)0,
            PreampDb = cfg.PreampDb,
            HeadroomDb = cfg.HeadroomDb,
            CrossfeedCutoffHz = cfg.CrossfeedCutoffHz,
            CrossfeedFeedDb = cfg.CrossfeedFeedDb,
            CrossfeedDelayMs = cfg.CrossfeedDelayMs,
            BalanceDb = cfg.BalanceDb,
            LimiterCeilingDb = cfg.LimiterCeilingDb,
            PrecomputedMaxBoostDb = cfg.PrecomputedMaxBoostDb,
            PrecomputedRmsShiftDb = cfg.PrecomputedRmsShiftDb,
        };

        unsafe
        {
            fixed (TonewiseCoreNative.TonewiseBiquadBandC* pBands = _bandScratch)
            {
                TonewiseCoreNative.tonewise_dsp_configure(_handle, &nativeCfg, pBands, (nuint)count);
            }
        }
    }

    public void ProcessFullF64(double[] interleaved, int frames, double replayGainDb)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || frames <= 0) return;
        unsafe
        {
            fixed (double* p = interleaved)
            {
                TonewiseCoreNative.tonewise_dsp_process_full_f64(_handle, p, (nuint)frames, replayGainDb);
            }
        }
    }

    public void ProcessBiquadF64(double[] interleaved, int frames)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || frames <= 0) return;
        unsafe
        {
            fixed (double* p = interleaved)
            {
                TonewiseCoreNative.tonewise_dsp_process_biquad_f64(_handle, p, (nuint)frames);
            }
        }
    }

    public void ProcessCrossfeedF64(double[] interleaved, int frames, bool active)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || frames <= 0) return;
        unsafe
        {
            fixed (double* p = interleaved)
            {
                TonewiseCoreNative.tonewise_dsp_process_crossfeed_f64(_handle, p, (nuint)frames, active ? (byte)1 : (byte)0);
            }
        }
    }

    public void ProcessNightDrcF64(double[] interleaved, int frames, bool active)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || frames <= 0) return;
        unsafe
        {
            fixed (double* p = interleaved)
            {
                TonewiseCoreNative.tonewise_dsp_process_night_drc_f64(_handle, p, (nuint)frames, active ? (byte)1 : (byte)0);
            }
        }
    }

    public void ProcessLimiterF64(double[] interleaved, int frames, bool runLimiter)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || frames <= 0) return;
        unsafe
        {
            fixed (double* p = interleaved)
            {
                TonewiseCoreNative.tonewise_dsp_process_limiter_f64(_handle, p, (nuint)frames, runLimiter ? (byte)1 : (byte)0);
            }
        }
    }

    public int DrainLimiterF64(double[] outBuf, int maxFrames)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero || maxFrames <= 0) return 0;
        unsafe
        {
            fixed (double* p = outBuf)
            {
                nint n = TonewiseCoreNative.tonewise_dsp_drain_limiter_f64(_handle, p, (nuint)maxFrames);
                return n > 0 ? (int)n : 0;
            }
        }
    }

    public NativeDspTelemetry GetTelemetry(bool resetPeak)
    {
        if (Volatile.Read(ref _disposed) != 0 || _handle == IntPtr.Zero)
        {
            return new NativeDspTelemetry(-120.0, 0.0, 0UL);
        }
        unsafe
        {
            double peak = -120.0;
            double gr = 0.0;
            ulong clips = 0;
            TonewiseCoreNative.tonewise_dsp_get_telemetry(_handle, &peak, &gr, &clips, resetPeak ? (byte)1 : (byte)0);
            return new NativeDspTelemetry(peak, gr, clips);
        }
    }

    public static (double MaxBoostDb, double RmsShiftDb) ComputePreampAndRmsShift(
        ReadOnlySpan<NativeBiquadBand> bands,
        double preampDb,
        double sampleRateHz)
    {
        int count = Math.Min(bands.Length, 64);
        var nativeBands = count == 0 ? [] : new TonewiseCoreNative.TonewiseBiquadBandC[count];
        for (int i = 0; i < count; i++)
        {
            ref readonly var b = ref bands[i];
            nativeBands[i] = new TonewiseCoreNative.TonewiseBiquadBandC
            {
                Kind = b.Kind,
                Channel = b.Channel,
                Enabled = b.Enabled ? (byte)1 : (byte)0,
                Pad = 0,
                FreqHz = b.FreqHz,
                GainDb = b.GainDb,
                Q = b.Q,
            };
        }

        unsafe
        {
            double maxBoost = 0.0;
            double rmsShift = 0.0;
            fixed (TonewiseCoreNative.TonewiseBiquadBandC* pBands = nativeBands)
            {
                TonewiseCoreNative.tonewise_dsp_compute_preamp_and_rms(
                    pBands,
                    (nuint)count,
                    preampDb,
                    sampleRateHz,
                    &maxBoost,
                    &rmsShift);
            }
            return (maxBoost, rmsShift);
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            TonewiseCoreNative.tonewise_dsp_destroy(h);
        }
    }
}

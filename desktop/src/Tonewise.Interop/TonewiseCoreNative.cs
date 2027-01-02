using System.Runtime.InteropServices;
using System.Text;

namespace Tonewise.Interop;

internal static class TonewiseCoreNative
{
    private const string DllName = "tonewise_core.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint tonewise_core_abi_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_split_artists_json(IntPtr rawUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_classical_dispatch_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_evaluate_scene_json(
        IntPtr sceneJson,
        IntPtr tracksJson
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_evaluate_scenes_batch_json(
        IntPtr scenesJson,
        IntPtr tracksJson
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_merge_m3u8_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_audio_fingerprint_path(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_lookup_waveform_json(
        IntPtr archivePathUtf8,
        IntPtr blake3HexUtf8
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_lookup_waveform_bin(
        IntPtr archivePathUtf8,
        IntPtr blake3HexUtf8,
        byte* out150
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_apply_lww_mutations_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_apply_lww_mutations_batch_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_merge_sessions_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_apply_header_patch_path(
        IntPtr pathUtf8,
        IntPtr expectedOldHexUtf8,
        byte[] newHeaderPtr,
        nuint newHeaderLen
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_analyze_audio_path(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_probe_track_path(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_probe_tracks_batch_json(IntPtr pathsJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_read_header_tags_batch_json(IntPtr pathsJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_analyze_audio_5d_fast_path(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_analyze_audio_5d_batch_json(IntPtr pathsJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_extract_embedded_cover_json(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_write_audio_tags_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_resolve_auto_eq_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_compose_dsp_json(IntPtr requestJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_default_auto_eq_catalog_json();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe IntPtr tonewise_decoder_open(
        IntPtr pathUtf8,
        uint* outSampleRate,
        uint* outChannels,
        uint* outBitsPerSample,
        ulong* outDurationMs
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe IntPtr tonewise_stream_open_range(
        IntPtr pathUtf8,
        ulong startMs,
        ulong endMs,
        int hasEnd,
        uint* outSampleRate,
        uint* outChannels,
        uint* outBitsPerSample,
        ulong* outDurationMs
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_parse_cue_json(IntPtr cueUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_probe_sacd_iso_json(IntPtr pathUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe nint tonewise_decoder_read_f32(
        IntPtr handle,
        float* outBuf,
        nuint maxSamples
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe nint tonewise_decoder_read_f64(
        IntPtr handle,
        double* outBuf,
        nuint maxSamples
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_decoder_seek_ms(
        IntPtr handle,
        ulong targetMs,
        ulong* outActualMs
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_decoder_close(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    internal struct TonewiseBiquadBandC
    {
        public byte Kind;
        public byte Channel;
        public byte Enabled;
        public byte Pad;
        public double FreqHz;
        public double GainDb;
        public double Q;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TonewiseDspConfigC
    {
        public byte Enabled;
        public byte ExternalBridgeMode;
        public byte GainMatchedBypass;
        public byte CrossfeedEnabled;
        public byte CrossfeedModel;
        public byte InvertLeftPhase;
        public byte InvertRightPhase;
        public byte MonoFold;
        public byte NightDrcStrength;
        public byte LimiterEnabled;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
        public byte Pad3;
        public byte Pad4;
        public byte Pad5;
        public double PreampDb;
        public double HeadroomDb;
        public double CrossfeedCutoffHz;
        public double CrossfeedFeedDb;
        public double CrossfeedDelayMs;
        public double BalanceDb;
        public double LimiterCeilingDb;
        public double PrecomputedMaxBoostDb;
        public double PrecomputedRmsShiftDb;
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_parse_apo_json(IntPtr apoUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_dsp_create(uint sampleRateHz, uint channels);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_dsp_set_iso226(
        IntPtr handle,
        int enabled,
        double refSplDb,
        double volumeAttenDb
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_load_fir_ir(
        IntPtr handle,
        double* leftIr,
        nuint leftLen,
        double* rightIr,
        nuint rightLen,
        uint irSampleRateHz,
        double dryWetMix
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_dsp_clear_fir_ir(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_dsp_set_fir_mix(IntPtr handle, double dryWetMix);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_dsp_destroy(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_dsp_reset(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_configure(
        IntPtr handle,
        TonewiseDspConfigC* cfg,
        TonewiseBiquadBandC* bands,
        nuint bandCount
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_process_full_f64(
        IntPtr handle,
        double* interleaved,
        nuint frames,
        double replayGainDb
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_process_biquad_f64(
        IntPtr handle,
        double* interleaved,
        nuint frames
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_process_crossfeed_f64(
        IntPtr handle,
        double* interleaved,
        nuint frames,
        byte active
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_process_night_drc_f64(
        IntPtr handle,
        double* interleaved,
        nuint frames,
        byte active
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_process_limiter_f64(
        IntPtr handle,
        double* interleaved,
        nuint frames,
        byte runLimiter
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe nint tonewise_dsp_drain_limiter_f64(
        IntPtr handle,
        double* outBuf,
        nuint maxFrames
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_get_telemetry(
        IntPtr handle,
        double* outPeakTpDb,
        double* outGrDb,
        ulong* outClipCount,
        byte resetPeak
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_dsp_reset_clip_count(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_dsp_is_settling(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_dsp_mark_processed(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_dsp_compute_preamp_and_rms(
        TonewiseBiquadBandC* bands,
        nuint bandCount,
        double preampDb,
        double sampleRateHz,
        double* outMaxBoostDb,
        double* outRmsShiftDb
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_airplay_start_discovery();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_airplay_stop_discovery();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong tonewise_airplay_discovery_generation();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_airplay_list_devices_json();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_airplay_add_manual_device_json(
        IntPtr nameUtf8,
        IntPtr hostUtf8,
        ushort port
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe IntPtr tonewise_airplay_open(
        IntPtr hostUtf8,
        ushort port,
        IntPtr nameUtf8,
        uint latencyMs,
        byte* errBuf,
        nuint errBufLen
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int tonewise_airplay_write_pcm16(
        IntPtr handle,
        short* pcmPtr,
        nuint frames
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_airplay_set_volume_db(IntPtr handle, float db);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_airplay_set_paused(IntPtr handle, int paused);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int tonewise_airplay_flush(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr tonewise_airplay_get_status_json(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void tonewise_airplay_close(IntPtr handle);

    internal static IntPtr AllocUtf8(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    internal static string ConsumeOwnedUtf8(IntPtr nativePtr)
    {
        if (nativePtr == IntPtr.Zero)
        {
            return "{\"error\":\"null native string returned\"}";
        }
        try
        {
            return Marshal.PtrToStringUTF8(nativePtr) ?? string.Empty;
        }
        finally
        {
            tonewise_free_string(nativePtr);
        }
    }
}

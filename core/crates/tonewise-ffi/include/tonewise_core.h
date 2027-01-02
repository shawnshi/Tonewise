#ifndef TONEWISE_CORE_H
#define TONEWISE_CORE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct TonewiseBiquadBandC {
    uint8_t kind;     /* 0=Peaking, 1=LowShelf, 2=HighShelf, 3=LowPass, 4=HighPass, 5=Notch */
    uint8_t channel;  /* 0=All, 1=Left, 2=Right */
    uint8_t enabled;  /* 0/1 */
    uint8_t _pad;
    double freq_hz;
    double gain_db;
    double q;
} TonewiseBiquadBandC;

typedef struct TonewiseDspConfigC {
    uint8_t enabled;
    uint8_t external_bridge_mode;
    uint8_t gain_matched_bypass;
    uint8_t crossfeed_enabled;
    uint8_t crossfeed_model;    /* 0=Bauer, 1=Bs2bCmoy, 2=Bs2bJmeier, 3=Linkwitz */
    uint8_t invert_left_phase;
    uint8_t invert_right_phase;
    uint8_t mono_fold;
    uint8_t night_drc_strength; /* 0..3 */
    uint8_t limiter_enabled;
    uint8_t _pad[6];
    double preamp_db;
    double headroom_db;
    double crossfeed_cutoff_hz;
    double crossfeed_feed_db;
    double crossfeed_delay_ms;
    double balance_db;
    double limiter_ceiling_db;
    double precomputed_max_boost_db;
    double precomputed_rms_shift_db;
} TonewiseDspConfigC;

uint32_t tonewise_core_abi_version(void);

void tonewise_free_string(char* ptr);

char* tonewise_split_artists_json(const char* raw_utf8);

char* tonewise_classical_dispatch_json(const char* request_json);

char* tonewise_evaluate_scene_json(const char* scene_json, const char* tracks_json);

char* tonewise_evaluate_scenes_batch_json(const char* scenes_json, const char* tracks_json);

char* tonewise_merge_m3u8_json(const char* request_json);

char* tonewise_audio_fingerprint_path(const char* path_utf8);

char* tonewise_lookup_waveform_json(const char* archive_path_utf8, const char* blake3_hex_utf8);

int32_t tonewise_lookup_waveform_bin(
    const char* archive_path_utf8,
    const char* blake3_hex_utf8,
    uint8_t* out_150);

char* tonewise_apply_lww_mutations_json(const char* request_json);

char* tonewise_apply_lww_mutations_batch_json(const char* request_json);

char* tonewise_merge_sessions_json(const char* request_json);

char* tonewise_apply_header_patch_path(
    const char* path_utf8,
    const char* expected_old_hex_utf8,
    const uint8_t* new_header_ptr,
    size_t new_header_len);

char* tonewise_analyze_audio_path(const char* path_utf8);

char* tonewise_analyze_audio_5d_fast_path(const char* path_utf8);

char* tonewise_analyze_audio_5d_batch_json(const char* paths_json);

char* tonewise_extract_embedded_cover_json(const char* path_utf8);

char* tonewise_read_header_tags_batch_json(const char* paths_json);

char* tonewise_probe_track_path(const char* path_utf8);

char* tonewise_probe_tracks_batch_json(const char* paths_json);

char* tonewise_write_audio_tags_json(const char* request_json);

char* tonewise_resolve_auto_eq_json(const char* request_json);

char* tonewise_compose_dsp_json(const char* request_json);

char* tonewise_default_auto_eq_catalog_json(void);

char* tonewise_parse_apo_json(const char* apo_utf8);

void* tonewise_decoder_open(
    const char* path_utf8,
    uint32_t* out_sample_rate,
    uint32_t* out_channels,
    uint32_t* out_bits_per_sample,
    uint64_t* out_duration_ms);

intptr_t tonewise_decoder_read_f32(void* handle, float* out_buf, size_t max_samples);

intptr_t tonewise_decoder_read_f64(void* handle, double* out_buf, size_t max_samples);

int32_t tonewise_decoder_seek_ms(void* handle, uint64_t target_ms, uint64_t* out_actual_ms);

void tonewise_decoder_close(void* handle);

void* tonewise_stream_open_range(
    const char* path_utf8,
    uint64_t start_ms,
    uint64_t end_ms,
    int32_t has_end,
    uint32_t* out_sample_rate,
    uint32_t* out_channels,
    uint32_t* out_bits_per_sample,
    uint64_t* out_duration_ms);

char* tonewise_parse_cue_json(const char* cue_utf8);

char* tonewise_probe_sacd_iso_json(const char* path_utf8);

void* tonewise_dsp_create(uint32_t sample_rate_hz, uint32_t channels);

void tonewise_dsp_destroy(void* handle);

void tonewise_dsp_reset(void* handle);

int32_t tonewise_dsp_configure(
    void* handle,
    const TonewiseDspConfigC* cfg,
    const TonewiseBiquadBandC* bands,
    size_t band_count);

int32_t tonewise_dsp_process_full_f64(
    void* handle,
    double* interleaved,
    size_t frames,
    double replay_gain_db);

int32_t tonewise_dsp_process_biquad_f64(void* handle, double* interleaved, size_t frames);

int32_t tonewise_dsp_process_crossfeed_f64(
    void* handle,
    double* interleaved,
    size_t frames,
    uint8_t active);

int32_t tonewise_dsp_process_night_drc_f64(
    void* handle,
    double* interleaved,
    size_t frames,
    uint8_t active);

int32_t tonewise_dsp_process_limiter_f64(
    void* handle,
    double* interleaved,
    size_t frames,
    uint8_t run_limiter);

intptr_t tonewise_dsp_drain_limiter_f64(void* handle, double* out_buf, size_t max_frames);

int32_t tonewise_dsp_get_telemetry(
    void* handle,
    double* out_peak_tp_db,
    double* out_gr_db,
    uint64_t* out_clip_count,
    uint8_t reset_peak);

void tonewise_dsp_reset_clip_count(void* handle);

int32_t tonewise_dsp_is_settling(void* handle);

void tonewise_dsp_mark_processed(void* handle);

int32_t tonewise_dsp_set_iso226(
    void* handle,
    int32_t enabled,
    double ref_spl_db,
    double volume_atten_db);

int32_t tonewise_dsp_load_fir_ir(
    void* handle,
    const double* left_ir,
    size_t left_len,
    const double* right_ir,
    size_t right_len,
    uint32_t ir_sample_rate_hz,
    double dry_wet_mix);

void tonewise_dsp_clear_fir_ir(void* handle);

int32_t tonewise_dsp_set_fir_mix(void* handle, double dry_wet_mix);

void* tonewise_resampler_create(
    uint32_t in_rate_hz,
    uint32_t out_rate_hz,
    uint32_t channels,
    uint8_t phase_mode);

void tonewise_resampler_destroy(void* handle);

void tonewise_resampler_reset(void* handle);

size_t tonewise_resampler_process_f64(
    void* handle,
    const double* in_buf,
    size_t in_frames,
    double* out_buf,
    size_t out_max_frames);

size_t tonewise_resampler_flush_f64(
    void* handle,
    double* out_buf,
    size_t out_max_frames);

int32_t tonewise_dsp_compute_preamp_and_rms(
    const TonewiseBiquadBandC* bands,
    size_t band_count,
    double preamp_db,
    double sample_rate_hz,
    double* out_max_boost_db,
    double* out_rms_shift_db);

/* AirPlay 2 native streaming (non-Android targets) */
int32_t tonewise_airplay_start_discovery(void);
void tonewise_airplay_stop_discovery(void);
uint64_t tonewise_airplay_discovery_generation(void);
char* tonewise_airplay_list_devices_json(void);
char* tonewise_airplay_add_manual_device_json(
    const char* name_utf8,
    const char* host_utf8,
    uint16_t port);
void* tonewise_airplay_open(
    const char* host_utf8,
    uint16_t port,
    const char* name_utf8,
    uint32_t latency_ms,
    uint8_t* err_buf,
    size_t err_buf_len);
int32_t tonewise_airplay_write_pcm16(
    void* handle,
    const int16_t* pcm_ptr,
    size_t frames);
int32_t tonewise_airplay_set_volume_db(void* handle, float db);
int32_t tonewise_airplay_set_paused(void* handle, int32_t paused);
int32_t tonewise_airplay_flush(void* handle);
char* tonewise_airplay_get_status_json(void* handle);
void tonewise_airplay_close(void* handle);

#ifdef __cplusplus
}
#endif

#endif /* TONEWISE_CORE_H */

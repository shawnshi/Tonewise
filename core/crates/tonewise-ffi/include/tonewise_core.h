#ifndef TONEWISE_CORE_H
#define TONEWISE_CORE_H

#include <stdint.h>

uint32_t tonewise_core_abi_version(void);

void tonewise_free_string(char* ptr);

char* tonewise_split_artists_json(const char* raw_utf8);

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
    uintptr_t new_header_len);

char* tonewise_analyze_audio_path(const char* path_utf8);

char* tonewise_probe_track_path(const char* path_utf8);

char* tonewise_probe_tracks_batch_json(const char* paths_json);

char* tonewise_write_audio_tags_json(const char* request_json);

char* tonewise_resolve_auto_eq_json(const char* request_json);

char* tonewise_compose_dsp_json(const char* request_json);

char* tonewise_default_auto_eq_catalog_json(void);

#endif /* TONEWISE_CORE_H */

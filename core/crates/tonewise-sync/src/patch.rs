use crate::fingerprint::detect_audio_span;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{self, Read, Seek, SeekFrom, Write};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TagMutationEvent {
    pub track_uid: String,
    pub field: String,
    pub value: serde_json::Value,
    pub lww_ts_ms: u64,
    pub device_id: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct LwwTrackState {
    pub track_uid: String,
    #[serde(default)]
    pub dj_scene: Vec<String>,
    #[serde(default)]
    pub dj_scene_ts: u64,
    #[serde(default)]
    pub dj_scene_device: String,
    pub dj_vocals: Option<String>,
    #[serde(default)]
    pub dj_vocals_ts: u64,
    #[serde(default)]
    pub dj_vocals_device: String,
    pub dj_energy: Option<String>,
    #[serde(default)]
    pub dj_energy_ts: u64,
    #[serde(default)]
    pub dj_energy_device: String,
    pub tempo_bucket: Option<String>,
    #[serde(default)]
    pub tempo_ts: u64,
    #[serde(default)]
    pub tempo_device: String,
    #[serde(default)]
    pub tempo_bpm: Option<f64>,
    #[serde(default)]
    pub tempo_bpm_ts: u64,
    #[serde(default)]
    pub tempo_bpm_device: String,
    #[serde(default)]
    pub mood: Vec<String>,
    #[serde(default)]
    pub mood_ts: u64,
    #[serde(default)]
    pub mood_device: String,
    #[serde(default)]
    pub rating: u8,
    #[serde(default)]
    pub rating_ts: u64,
    #[serde(default)]
    pub rating_device: String,
}

fn should_apply_lww_value<F: FnOnce() -> String>(
    ev_ts: u64,
    ev_dev: &str,
    ev_val: &str,
    cur_ts: u64,
    cur_dev: &str,
    cur_val_fn: F,
) -> bool {
    if ev_ts != cur_ts {
        return ev_ts > cur_ts;
    }
    if ev_dev != cur_dev {
        return ev_dev > cur_dev;
    }
    ev_val > cur_val_fn().as_str()
}

fn canonical_str_list_key(items: &[String]) -> String {
    serde_json::to_string(items).unwrap_or_default()
}

fn apply_event_to_state(state: &mut LwwTrackState, ev: &TagMutationEvent) -> usize {
    match ev.field.as_str() {
        "dj_scene" => {
            let parsed_vec: Option<Vec<String>> = if ev.value.is_null() {
                Some(Vec::new())
            } else {
                ev.value.as_array().map(|arr| {
                    arr.iter()
                        .filter_map(|v| v.as_str().map(str::to_string))
                        .collect()
                })
            };
            if let Some(new_vec) = parsed_vec {
                let ev_key = canonical_str_list_key(&new_vec);
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    &ev_key,
                    state.dj_scene_ts,
                    &state.dj_scene_device,
                    || canonical_str_list_key(&state.dj_scene),
                ) {
                    state.dj_scene = new_vec;
                    state.dj_scene_ts = ev.lww_ts_ms;
                    state.dj_scene_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "dj_vocals" => {
            let parsed_opt: Option<Option<String>> = if ev.value.is_null() {
                Some(None)
            } else {
                ev.value.as_str().map(|s| Some(s.to_string()))
            };
            if let Some(new_val) = parsed_opt {
                let ev_key = new_val.as_deref().unwrap_or("");
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    ev_key,
                    state.dj_vocals_ts,
                    &state.dj_vocals_device,
                    || state.dj_vocals.clone().unwrap_or_default(),
                ) {
                    state.dj_vocals = new_val;
                    state.dj_vocals_ts = ev.lww_ts_ms;
                    state.dj_vocals_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "dj_energy" => {
            let parsed_opt: Option<Option<String>> = if ev.value.is_null() {
                Some(None)
            } else {
                ev.value.as_str().map(|s| Some(s.to_string()))
            };
            if let Some(new_val) = parsed_opt {
                let ev_key = new_val.as_deref().unwrap_or("");
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    ev_key,
                    state.dj_energy_ts,
                    &state.dj_energy_device,
                    || state.dj_energy.clone().unwrap_or_default(),
                ) {
                    state.dj_energy = new_val;
                    state.dj_energy_ts = ev.lww_ts_ms;
                    state.dj_energy_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "tempo_bucket" => {
            let parsed_opt: Option<Option<String>> = if ev.value.is_null() {
                Some(None)
            } else {
                ev.value.as_str().map(|s| Some(s.to_string()))
            };
            if let Some(new_val) = parsed_opt {
                let ev_key = new_val.as_deref().unwrap_or("");
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    ev_key,
                    state.tempo_ts,
                    &state.tempo_device,
                    || state.tempo_bucket.clone().unwrap_or_default(),
                ) {
                    state.tempo_bucket = new_val;
                    state.tempo_ts = ev.lww_ts_ms;
                    state.tempo_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "tempo_bpm" => {
            let parsed_opt: Option<Option<f64>> = if ev.value.is_null() {
                Some(None)
            } else {
                ev.value
                    .as_f64()
                    .filter(|v| v.is_finite() && *v > 0.0)
                    .map(Some)
            };
            if let Some(new_val) = parsed_opt {
                let ev_key = new_val.map(|v| format!("{v:.4}")).unwrap_or_default();
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    &ev_key,
                    state.tempo_bpm_ts,
                    &state.tempo_bpm_device,
                    || state.tempo_bpm.map(|v| format!("{v:.4}")).unwrap_or_default(),
                ) {
                    state.tempo_bpm = new_val;
                    state.tempo_bpm_ts = ev.lww_ts_ms;
                    state.tempo_bpm_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "mood" | "mood_json" => {
            let parsed_vec: Option<Vec<String>> = if ev.value.is_null() {
                Some(Vec::new())
            } else {
                ev.value.as_array().map(|arr| {
                    arr.iter()
                        .filter_map(|v| v.as_str().map(str::to_string))
                        .collect()
                })
            };
            if let Some(new_vec) = parsed_vec {
                let ev_key = canonical_str_list_key(&new_vec);
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    &ev_key,
                    state.mood_ts,
                    &state.mood_device,
                    || canonical_str_list_key(&state.mood),
                ) {
                    state.mood = new_vec;
                    state.mood_ts = ev.lww_ts_ms;
                    state.mood_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        "rating" => {
            let parsed_rating: Option<u8> = if ev.value.is_null() {
                Some(0)
            } else {
                ev.value.as_u64().map(|r| r.min(5) as u8)
            };
            if let Some(new_rating) = parsed_rating {
                let ev_key = new_rating.to_string();
                if should_apply_lww_value(
                    ev.lww_ts_ms,
                    &ev.device_id,
                    &ev_key,
                    state.rating_ts,
                    &state.rating_device,
                    || state.rating.to_string(),
                ) {
                    state.rating = new_rating;
                    state.rating_ts = ev.lww_ts_ms;
                    state.rating_device = ev.device_id.clone();
                    return 1;
                }
            }
        }
        _ => {}
    }
    0
}

/// Applies per-tag LWW vector clock mutations onto `state`, ensuring concurrent edits across
/// distinct 5D dimensions never clobber one another, and breaking same-millisecond ties
/// deterministically by `(lww_ts_ms, device_id)`.
pub fn apply_lww_mutations(state: &mut LwwTrackState, mutations: &[TagMutationEvent]) -> usize {
    let mut applied = 0usize;
    for ev in mutations {
        if ev.track_uid == state.track_uid {
            applied += apply_event_to_state(state, ev);
        }
    }
    applied
}

/// Applies a batch of LWW mutations across multiple tracks in `O(T + M)` time.
pub fn apply_lww_mutations_batch(
    states: &mut HashMap<String, LwwTrackState>,
    mutations: &[TagMutationEvent],
) -> usize {
    let mut applied = 0usize;
    for ev in mutations {
        if let Some(state) = states.get_mut(&ev.track_uid) {
            applied += apply_event_to_state(state, ev);
        }
    }
    applied
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "status", rename_all = "snake_case")]
pub enum HeaderPatchOutcome {
    Applied {
        bytes_written: usize,
        padding_slack: usize,
    },
    HeaderHashMismatch {
        expected: String,
        actual: String,
    },
    PaddingInsufficient {
        required: usize,
        available: u64,
    },
}

/// Applies an in-place header-only micro-patch `[0, header_size)` when `new_header_bytes` fits
/// inside the existing metadata/padding region before pure audio frames.
/// Single-pass: detects span once, checks footer & size before reading/hashing `[0, header_size)`,
/// and avoids redundant audio-frame hashing.
pub fn apply_header_delta_patch<RW: Read + Write + Seek>(
    stream: &mut RW,
    expected_old_header_blake3_hex: &str,
    new_header_bytes: &[u8],
) -> io::Result<HeaderPatchOutcome> {
    apply_header_delta_patch_with_backup(stream, expected_old_header_blake3_hex, new_header_bytes, None)
}

/// Same as `apply_header_delta_patch`, optionally capturing the original header bytes for rollback.
pub fn apply_header_delta_patch_with_backup<RW: Read + Write + Seek>(
    stream: &mut RW,
    expected_old_header_blake3_hex: &str,
    new_header_bytes: &[u8],
    backup_out: Option<&mut Option<Vec<u8>>>,
) -> io::Result<HeaderPatchOutcome> {
    let file_size = stream.seek(SeekFrom::End(0))?;
    let span = detect_audio_span(stream, file_size)?;
    let header_size = span.start;
    let footer_size = file_size.saturating_sub(span.end);

    if header_size <= 64 * 1024 * 1024 {
        let mut header_buf = vec![0u8; header_size as usize];
        if header_size > 0 {
            stream.seek(SeekFrom::Start(0))?;
            stream.read_exact(&mut header_buf)?;
        }
        let mut hasher = blake3::Hasher::new();
        if header_size > 0 {
            hasher.update(&header_buf);
        }
        if footer_size > 0 {
            hasher.update(&header_size.to_le_bytes());
            stream.seek(SeekFrom::Start(span.end))?;
            let mut rem = footer_size;
            let mut tmp = [0u8; 64 * 1024];
            while rem > 0 {
                let to_read = rem.min(tmp.len() as u64) as usize;
                let n = stream.read(&mut tmp[..to_read])?;
                if n == 0 {
                    break;
                }
                hasher.update(&tmp[..n]);
                rem -= n as u64;
            }
        }
        let actual_hex = hasher.finalize().to_hex().to_string();
        if !actual_hex.eq_ignore_ascii_case(expected_old_header_blake3_hex.trim()) {
            return Ok(HeaderPatchOutcome::HeaderHashMismatch {
                expected: expected_old_header_blake3_hex.to_string(),
                actual: actual_hex,
            });
        }
        if footer_size > 0 {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: 0,
            });
        }
        if (new_header_bytes.len() as u64) != header_size {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: header_size,
            });
        }
        if !verify_patched_header_preserves_span(stream, span.start, span.end, new_header_bytes)? {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: header_size,
            });
        }
        if let Some(slot) = backup_out {
            *slot = Some(header_buf);
        }
    } else {
        if backup_out.is_some() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "header exceeds 64 MiB rollback backup limit",
            ));
        }
        // Fallback streaming hash for unusually huge (>64 MB) headers
        let mut hasher = blake3::Hasher::new();
        let mut tmp = [0u8; 64 * 1024];
        for (start, end) in [(0u64, header_size), (span.end, file_size)] {
            if start == span.end && footer_size > 0 {
                hasher.update(&header_size.to_le_bytes());
            }
            let mut rem = end.saturating_sub(start);
            if rem == 0 {
                continue;
            }
            stream.seek(SeekFrom::Start(start))?;
            while rem > 0 {
                let to_read = rem.min(tmp.len() as u64) as usize;
                let n = stream.read(&mut tmp[..to_read])?;
                if n == 0 {
                    break;
                }
                hasher.update(&tmp[..n]);
                rem -= n as u64;
            }
        }
        let actual_hex = hasher.finalize().to_hex().to_string();
        if !actual_hex.eq_ignore_ascii_case(expected_old_header_blake3_hex.trim()) {
            return Ok(HeaderPatchOutcome::HeaderHashMismatch {
                expected: expected_old_header_blake3_hex.to_string(),
                actual: actual_hex,
            });
        }
        if footer_size > 0 {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: 0,
            });
        }
        if (new_header_bytes.len() as u64) != header_size {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: header_size,
            });
        }
        if !verify_patched_header_preserves_span(stream, span.start, span.end, new_header_bytes)? {
            return Ok(HeaderPatchOutcome::PaddingInsufficient {
                required: new_header_bytes.len(),
                available: header_size,
            });
        }
    }

    stream.seek(SeekFrom::Start(0))?;
    stream.write_all(new_header_bytes)?;
    stream.flush()?;

    Ok(HeaderPatchOutcome::Applied {
        bytes_written: new_header_bytes.len(),
        padding_slack: 0,
    })
}

fn verify_patched_header_preserves_span<R: Read + Seek>(
    stream: &mut R,
    header_size: u64,
    audio_end: u64,
    new_header_bytes: &[u8],
) -> io::Result<bool> {
    let sample_len = audio_end.saturating_sub(header_size).min(16) as usize;
    let mut probe = Vec::with_capacity(new_header_bytes.len() + sample_len);
    probe.extend_from_slice(new_header_bytes);
    if sample_len > 0 {
        let mut tail = vec![0u8; sample_len];
        stream.seek(SeekFrom::Start(header_size))?;
        stream.read_exact(&mut tail)?;
        probe.extend_from_slice(&tail);
    }
    let total_len = probe.len() as u64;
    let new_span = detect_audio_span(&mut io::Cursor::new(&probe), total_len)?;
    Ok(new_span.start == header_size && new_span.end == total_len)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fingerprint::compute_audio_frame_fingerprint;
    use std::io::Cursor;

    #[test]
    fn per_tag_lww_merges_concurrent_5d_edits_without_clobbering() {
        let mut state = LwwTrackState {
            track_uid: "trk_1".into(),
            dj_scene: vec!["relax".into()],
            dj_scene_ts: 100,
            tempo_bucket: None,
            tempo_ts: 50,
            ..Default::default()
        };

        let mutations = vec![
            TagMutationEvent {
                track_uid: "trk_1".into(),
                field: "dj_scene".into(),
                value: serde_json::json!(["relax", "focus"]),
                lww_ts_ms: 200,
                device_id: "android_1".into(),
            },
            TagMutationEvent {
                track_uid: "trk_1".into(),
                field: "tempo_bucket".into(),
                value: serde_json::json!("Moderate"),
                lww_ts_ms: 150,
                device_id: "pc_1".into(),
            },
            TagMutationEvent {
                track_uid: "trk_1".into(),
                field: "dj_scene".into(),
                value: serde_json::json!(["stale"]),
                lww_ts_ms: 90,
                device_id: "pc_stale".into(),
            },
        ];

        let applied = apply_lww_mutations(&mut state, &mutations);
        assert_eq!(applied, 2);
        assert_eq!(state.dj_scene, vec!["relax", "focus"]);
        assert_eq!(state.tempo_bucket.as_deref(), Some("Moderate"));
    }

    #[test]
    fn in_place_header_patch_preserves_audio_frame_blake3() {
        let audio = b"LOSSLESS_AUDIO_STREAM_BYTES_9988776655";
        let mut initial = Vec::new();
        initial.extend_from_slice(b"fLaC");
        // STREAMINFO (34B)
        initial.push(0x00);
        initial.extend_from_slice(&[0, 0, 34]);
        initial.extend_from_slice(&[1u8; 34]);
        // PADDING (200B), last
        initial.push(0x81);
        initial.extend_from_slice(&[0, 0, 200]);
        initial.extend_from_slice(&[0u8; 200]);
        initial.extend_from_slice(audio);

        let mut cursor = Cursor::new(initial);
        let before = compute_audio_frame_fingerprint(&mut cursor).unwrap();

        // Build new header with a 12-byte Vorbis comment + smaller 184-byte padding (exact same total header span)
        let mut new_hdr = Vec::new();
        new_hdr.extend_from_slice(b"fLaC");
        new_hdr.push(0x00);
        new_hdr.extend_from_slice(&[0, 0, 34]);
        new_hdr.extend_from_slice(&[1u8; 34]);
        new_hdr.push(0x04);
        new_hdr.extend_from_slice(&[0, 0, 12]);
        new_hdr.extend_from_slice(b"DJ_ENERGY=lo");
        new_hdr.push(0x81);
        new_hdr.extend_from_slice(&[0, 0, 184]);
        new_hdr.extend_from_slice(&[0u8; 184]);

        let outcome =
            apply_header_delta_patch(&mut cursor, &before.header_blake3_hex, &new_hdr).unwrap();
        assert!(matches!(
            outcome,
            HeaderPatchOutcome::Applied {
                padding_slack: 0,
                ..
            }
        ));

        let after = compute_audio_frame_fingerprint(&mut cursor).unwrap();
        assert_eq!(before.audio_frame_blake3_hex, after.audio_frame_blake3_hex);
        assert_ne!(before.header_blake3_hex, after.header_blake3_hex);
    }

    #[test]
    fn header_patch_rejects_mismatched_size_or_hash_without_corrupting_stream() {
        let audio = b"LOSSLESS_AUDIO_STREAM_BYTES_9988776655";
        let mut initial = Vec::new();
        initial.extend_from_slice(b"fLaC");
        initial.push(0x00);
        initial.extend_from_slice(&[0, 0, 34]);
        initial.extend_from_slice(&[1u8; 34]);
        initial.push(0x81);
        initial.extend_from_slice(&[0, 0, 64]);
        initial.extend_from_slice(&[0u8; 64]);
        initial.extend_from_slice(audio);

        let before = compute_audio_frame_fingerprint(&mut Cursor::new(&initial)).unwrap();

        // Shorter header (< header_size) must NOT zero-fill trailing bytes; must reject with PaddingInsufficient
        let mut short_hdr = initial[..(before.header_size as usize - 16)].to_vec();
        short_hdr[38] = 0x81; // pretend earlier last block
        let mut cursor_short = Cursor::new(initial.clone());
        let res_short =
            apply_header_delta_patch(&mut cursor_short, &before.header_blake3_hex, &short_hdr)
                .unwrap();
        assert!(matches!(res_short, HeaderPatchOutcome::PaddingInsufficient { .. }));
        assert_eq!(cursor_short.get_ref(), &initial);

        // Hash mismatch must leave stream untouched
        let mut cursor_mismatch = Cursor::new(initial.clone());
        let res_mismatch = apply_header_delta_patch(
            &mut cursor_mismatch,
            &"0".repeat(64),
            &initial[..before.header_size as usize],
        )
        .unwrap();
        assert!(matches!(res_mismatch, HeaderPatchOutcome::HeaderHashMismatch { .. }));
        assert_eq!(cursor_mismatch.get_ref(), &initial);
    }

    #[test]
    fn lww_equal_timestamp_tiebreaks_commutatively_supports_null_clear_and_rejects_footer_patch() {
        let m_a = TagMutationEvent {
            track_uid: "trk_tie".into(),
            field: "dj_scene".into(),
            value: serde_json::json!(["focus"]),
            lww_ts_ms: 500,
            device_id: "device_a".into(),
        };
        let m_z = TagMutationEvent {
            track_uid: "trk_tie".into(),
            field: "dj_scene".into(),
            value: serde_json::json!(["relax"]),
            lww_ts_ms: 500,
            device_id: "device_z".into(),
        };

        let mut s1 = LwwTrackState {
            track_uid: "trk_tie".into(),
            ..Default::default()
        };
        apply_lww_mutations(&mut s1, &[m_a.clone(), m_z.clone()]);

        let mut s2 = LwwTrackState {
            track_uid: "trk_tie".into(),
            ..Default::default()
        };
        apply_lww_mutations(&mut s2, &[m_z, m_a]);
        assert_eq!(s1.dj_scene, vec!["relax"]);
        assert_eq!(s1.dj_scene, s2.dj_scene);
        assert_eq!(s1.dj_scene_device, "device_z");

        // Null explicitly clears array tags
        let clear_mood = TagMutationEvent {
            track_uid: "trk_tie".into(),
            field: "mood".into(),
            value: serde_json::Value::Null,
            lww_ts_ms: 600,
            device_id: "device_a".into(),
        };
        s1.mood = vec!["calm".into()];
        s1.mood_ts = 100;
        let applied = apply_lww_mutations(&mut s1, &[clear_mood]);
        assert_eq!(applied, 1);
        assert!(s1.mood.is_empty());
        assert_eq!(s1.mood_ts, 600);

        // File with trailing ID3v1 footer rejects prefix-only delta patch
        let mut mp3_tail = b"RAW_MP3_FRAMES".to_vec();
        let mut id3v1 = [0u8; 128];
        id3v1[0..3].copy_from_slice(b"TAG");
        mp3_tail.extend_from_slice(&id3v1);
        let fp_tail = compute_audio_frame_fingerprint(&mut Cursor::new(&mp3_tail)).unwrap();
        let mut cur = Cursor::new(mp3_tail);
        let res = apply_header_delta_patch(&mut cur, &fp_tail.header_blake3_hex, &[]).unwrap();
        assert!(matches!(res, HeaderPatchOutcome::PaddingInsufficient { .. }));
    }

    #[test]
    fn lww_same_device_same_ts_is_commutative_rejects_bad_types_and_splits_tempo_bpm() {
        let m1 = TagMutationEvent {
            track_uid: "u1".into(),
            field: "dj_energy".into(),
            value: serde_json::json!("low"),
            lww_ts_ms: 500,
            device_id: "dev_1".into(),
        };
        let m2 = TagMutationEvent {
            track_uid: "u1".into(),
            field: "dj_energy".into(),
            value: serde_json::json!("high"),
            lww_ts_ms: 500,
            device_id: "dev_1".into(),
        };
        let mut s_ab = LwwTrackState { track_uid: "u1".into(), ..Default::default() };
        let mut s_ba = LwwTrackState { track_uid: "u1".into(), ..Default::default() };
        apply_lww_mutations(&mut s_ab, &[m1.clone(), m2.clone()]);
        apply_lww_mutations(&mut s_ba, &[m2, m1]);
        assert_eq!(s_ab.dj_energy, s_ba.dj_energy);
        assert_eq!(s_ab.dj_energy.as_deref(), Some("low"));

        // Non-string JSON value on dj_vocals must not advance ts or wipe existing value
        s_ab.dj_vocals = Some("vocal".into());
        s_ab.dj_vocals_ts = 100;
        let bad = TagMutationEvent {
            track_uid: "u1".into(),
            field: "dj_vocals".into(),
            value: serde_json::json!(42),
            lww_ts_ms: 999,
            device_id: "dev_1".into(),
        };
        assert_eq!(apply_lww_mutations(&mut s_ab, &[bad]), 0);
        assert_eq!(s_ab.dj_vocals.as_deref(), Some("vocal"));
        assert_eq!(s_ab.dj_vocals_ts, 100);

        // Co-emitted tempo_bpm and tempo_bucket at same timestamp both apply
        let tbpm = TagMutationEvent {
            track_uid: "u1".into(),
            field: "tempo_bpm".into(),
            value: serde_json::json!(128.0),
            lww_ts_ms: 2000,
            device_id: "dev_1".into(),
        };
        let tbkt = TagMutationEvent {
            track_uid: "u1".into(),
            field: "tempo_bucket".into(),
            value: serde_json::json!("Fast"),
            lww_ts_ms: 2000,
            device_id: "dev_1".into(),
        };
        assert_eq!(apply_lww_mutations(&mut s_ab, &[tbpm, tbkt]), 2);
        assert_eq!(s_ab.tempo_bpm, Some(128.0));
        assert_eq!(s_ab.tempo_bucket.as_deref(), Some("Fast"));
    }
}

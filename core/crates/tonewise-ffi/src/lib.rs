use jni::JNIEnv;
use jni::objects::{
    JBooleanArray, JByteArray, JByteBuffer, JClass, JDoubleArray, JIntArray, JLongArray, JString,
};
use jni::sys::{jboolean, jbyteArray, jdouble, jint, jlong, jstring};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_void};
use std::fs::{File, OpenOptions};
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock, RwLock};
use std::time::SystemTime;
use tonewise_dsp_core::{
    AutoEqPolicy, ChannelScope, CrossfeedModel, DspProfile, FilterKind, ResolvedAutoEq,
    ResamplerPhaseMode, RtBiquadBand, RtDspConfig, RustHighPrecisionResampler,
    TonewiseRtDspEngine, TrackAutoEqInput, compose_dsp_profiles_at_rate,
    compute_effective_preamp_and_rms_shift, default_auto_eq_catalog, parse_equalizer_apo,
    resolve_auto_eq,
};
pub mod airplay;
pub mod uac2_usb;
use tonewise_rules::{RuleTrack, SceneCard, evaluate_scene, evaluate_scenes_batch};
use tonewise_sync::{
    LwwTrackState, SessionSlot, TagMutationEvent, WAVEFORM_POINTS,
    WaveformArchiveIndex, apply_header_delta_patch_with_backup, apply_lww_mutations,
    compute_audio_frame_fingerprint, decode_hex_prefix16,
    merge_m3u8_three_way, merge_session_slots,
};

pub const TONEWISE_CORE_ABI_VERSION: u32 = 1;

#[derive(Deserialize)]
struct M3u8MergeRequest {
    base: Vec<String>,
    ours: Vec<String>,
    theirs: Vec<String>,
}

#[derive(Deserialize)]
struct LwwApplyRequest {
    state: LwwTrackState,
    mutations: Vec<TagMutationEvent>,
}

#[derive(Deserialize)]
struct LwwBatchApplyRequest {
    states: Vec<LwwTrackState>,
    mutations: Vec<TagMutationEvent>,
}

#[derive(Serialize)]
struct SceneBatchResult {
    id: String,
    track_uids: Vec<String>,
}

#[derive(Deserialize)]
struct SessionMergeRequest {
    local: Vec<SessionSlot>,
    remote: Vec<SessionSlot>,
}

#[derive(Deserialize)]
struct TagWriteRequest {
    path: String,
    updates: HashMap<String, Option<String>>,
}

#[derive(Deserialize)]
struct AutoEqResolveRequest {
    #[serde(default)]
    policy: AutoEqPolicy,
    track: TrackAutoEqInput,
    #[serde(default)]
    previous_work_key: Option<String>,
    #[serde(default)]
    previous_resolved: Option<ResolvedAutoEq>,
}

#[derive(Deserialize)]
struct ComposeDspRequest {
    #[serde(default)]
    device_profile: DspProfile,
    #[serde(default)]
    content_profile: DspProfile,
    #[serde(default)]
    sample_rate_hz: Option<f64>,
}

fn resolve_auto_eq_json_impl(request_json: &str) -> String {
    let req: AutoEqResolveRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid auto eq request json: {e}")),
    };
    let resolved = resolve_auto_eq(
        &req.policy,
        &req.track,
        req.previous_work_key.as_deref(),
        req.previous_resolved.as_ref(),
    );
    serde_json::to_string(&resolved).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn compose_dsp_json_impl(request_json: &str) -> String {
    let req: ComposeDspRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid compose dsp request json: {e}")),
    };
    let sr = req.sample_rate_hz.unwrap_or(48000.0);
    let composed = compose_dsp_profiles_at_rate(&req.device_profile, &req.content_profile, sr);
    serde_json::to_string(&composed).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn parse_apo_json_impl(raw_apo: &str) -> String {
    match parse_equalizer_apo(raw_apo) {
        Ok(profile) => serde_json::to_string(&profile).unwrap_or_else(|e| json_error(&e.to_string())),
        Err(e) => json_error(&e.to_string()),
    }
}

fn default_auto_eq_catalog_json_impl() -> String {
    static DEFAULT_CATALOG_JSON: OnceLock<String> = OnceLock::new();
    DEFAULT_CATALOG_JSON
        .get_or_init(|| {
            let catalog = default_auto_eq_catalog();
            serde_json::to_string(&catalog).unwrap_or_else(|e| json_error(&e.to_string()))
        })
        .clone()
}

fn split_artists_json_impl(raw: &str) -> String {
    let out = tonewise_metadata::split_artists_preserving_whitelist(raw);
    serde_json::to_string(&out).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn classical_dispatch_json_impl(request_json: &str) -> String {
    use serde_json::{Value, json};
    use tonewise_metadata::classical as cm;

    let req: Value = match serde_json::from_str(request_json) {
        Ok(v) => v,
        Err(e) => return json_error(&format!("invalid classical request json: {e}")),
    };
    let op = match req.get("op").and_then(Value::as_str) {
        Some(s) => s,
        None => return json_error("missing 'op' field"),
    };

    let s = |v: &Value, k: &str| -> String {
        v.get(k)
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string()
    };
    let s_opt = |v: &Value, k: &str| -> Option<String> {
        v.get(k).and_then(Value::as_str).map(str::to_string)
    };
    let u32_opt = |v: &Value, k: &str| -> Option<u32> {
        v.get(k).and_then(Value::as_u64).and_then(|n| u32::try_from(n).ok())
    };
    let i32_opt = |v: &Value, k: &str| -> Option<i32> {
        v.get(k).and_then(Value::as_i64).and_then(|n| i32::try_from(n).ok())
    };
    let str_vec = |v: &Value, k: &str| -> Vec<String> {
        v.get(k)
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .map(str::to_string)
                    .collect()
            })
            .unwrap_or_default()
    };

    let result = match op {
        "is_classical_genre" => json!(cm::is_classical_genre(&s(&req, "genre"))),
        "is_explicit_non_classical_genre" => {
            json!(cm::is_explicit_non_classical_genre(&s(&req, "genre")))
        }
        "has_classical_work_signal" => json!(cm::has_classical_work_signal(&s(&req, "text"))),
        "is_classical_track" => {
            let genre = s(&req, "genre");
            let work = s_opt(&req, "work");
            let composer = s_opt(&req, "composer");
            let conductor = s_opt(&req, "conductor");
            let title = s(&req, "title");
            json!(cm::is_classical_track(
                &genre,
                work.as_deref(),
                composer.as_deref(),
                conductor.as_deref(),
                &title,
            ))
        }
        "parse_roman_numeral" => json!(cm::parse_roman_numeral(&s(&req, "raw"))),
        "format_roman_numeral" => {
            let n = u32_opt(&req, "n").unwrap_or(0);
            json!(cm::format_roman_numeral(n))
        }
        "normalize_classical_punctuation" => {
            json!(cm::normalize_classical_punctuation(&s(&req, "text")))
        }
        "build_canonical_work_match_key" => {
            json!(cm::build_canonical_work_match_key(&s(&req, "work")))
        }
        "parse_movement_prefix" => {
            let (num, rest) = cm::parse_movement_prefix(&s(&req, "raw"));
            json!({ "number": num, "remaining_title": rest })
        }
        "split_work_and_movement" => {
            let raw_title = s(&req, "raw_title");
            let exp_work = s_opt(&req, "explicit_work");
            let exp_mvt = s_opt(&req, "explicit_movement");
            let exp_num = u32_opt(&req, "explicit_mvt_num");
            let parsed = cm::split_work_and_movement(
                &raw_title,
                exp_work.as_deref(),
                exp_mvt.as_deref(),
                exp_num,
            );
            json!(parsed)
        }
        "normalize_composer_name" => {
            json!(tonewise_metadata::normalize_composer_name(&s(&req, "raw")))
        }
        "classify_composer_era" => {
            json!(cm::classify_composer_era(&s(&req, "composer"), &s(&req, "genre")))
        }
        "classify_work_form" => {
            json!(cm::classify_work_form(&s(&req, "work"), &s(&req, "genre")))
        }
        "is_ensemble_name" => json!(cm::is_ensemble_name(&s(&req, "name"))),
        "repair_ensemble_name" => json!(cm::repair_ensemble_name(&s(&req, "name"))),
        "resolve_known_conductor" => json!(cm::is_known_conductor(&s(&req, "name"))),
        "extract_known_conductors" => {
            json!(cm::extract_known_conductors(&str_vec(&req, "candidates")))
        }
        "strip_composer_leak" => {
            json!(cm::strip_composer_leak_from_performers(
                &str_vec(&req, "performers"),
                &str_vec(&req, "composers"),
            ))
        }
        "separate_performers" => {
            let artists = str_vec(&req, "artists");
            let album_artist = s_opt(&req, "album_artist");
            let conductors = str_vec(&req, "conductors");
            let exp_orch = s_opt(&req, "explicit_orchestra");
            let exp_solo = str_vec(&req, "explicit_soloists");
            json!(cm::separate_performers(
                &artists,
                album_artist.as_deref(),
                &conductors,
                exp_orch.as_deref(),
                &exp_solo,
            ))
        }
        "abbreviate_ensemble" => json!(cm::abbreviate_ensemble(&s(&req, "name"))),
        "short_surname" => json!(cm::short_surname(&s(&req, "name"))),
        "build_credit_tiers" => {
            let composer = s(&req, "composer");
            let conductors = str_vec(&req, "conductors");
            let soloists = str_vec(&req, "soloists");
            let ensemble = s_opt(&req, "ensemble");
            let year = i32_opt(&req, "year");
            json!(cm::build_classical_credit_tiers(
                &composer,
                &conductors,
                &soloists,
                ensemble.as_deref(),
                year,
            ))
        }
        "format_composer_work_line" => {
            let composer = s(&req, "composer");
            let work_title = s(&req, "work_title");
            let fallback = s_opt(&req, "fallback_title");
            json!(cm::format_classical_composer_work_line(
                &composer,
                &work_title,
                fallback.as_deref(),
            ))
        }
        "strip_leading_composer_prefix" => {
            json!(cm::strip_leading_composer_prefix(
                &s(&req, "work_title"),
                &str_vec(&req, "composers"),
            ))
        }
        "build_performer_credit_tiers" => {
            json!(cm::build_classical_performer_credit_tiers(
                &str_vec(&req, "artists"),
                &str_vec(&req, "conductors"),
                i32_opt(&req, "year"),
            ))
        }
        "format_now_playing" => {
            let raw_title = s(&req, "raw_title");
            let exp_work = s_opt(&req, "explicit_work");
            let exp_mvt = s_opt(&req, "explicit_movement");
            let exp_num = u32_opt(&req, "explicit_mvt_num");
            let album = s_opt(&req, "album");
            let composers = str_vec(&req, "composers");
            let artists = str_vec(&req, "artists");
            let conductors = str_vec(&req, "conductors");
            let year = i32_opt(&req, "year");
            json!(cm::format_classical_now_playing(
                &raw_title,
                exp_work.as_deref(),
                exp_mvt.as_deref(),
                exp_num,
                album.as_deref(),
                &composers,
                &artists,
                &conductors,
                year,
            ))
        }
        "batch_analyze_tracks" => {
            let items = req
                .get("tracks")
                .and_then(Value::as_array)
                .map(|arr| {
                    arr.iter()
                        .map(|t| {
                            let genre = s(t, "genre");
                            let work = s_opt(t, "work");
                            let movement = s_opt(t, "movement");
                            let mvt_num = u32_opt(t, "movement_number");
                            let composer = s_opt(t, "composer");
                            let conductor = s_opt(t, "conductor");
                            let title = s(t, "title");
                            let is_classical = cm::is_classical_track(
                                &genre,
                                work.as_deref(),
                                composer.as_deref(),
                                conductor.as_deref(),
                                &title,
                            );
                            let parsed = if is_classical {
                                cm::split_work_and_movement(
                                    &title,
                                    work.as_deref(),
                                    movement.as_deref(),
                                    mvt_num,
                                )
                            } else {
                                cm::ParsedWorkMovement {
                                    work: work.unwrap_or_default(),
                                    movement: movement.unwrap_or_default(),
                                    movement_number: mvt_num,
                                }
                            };
                            let era = if is_classical {
                                cm::classify_composer_era(composer.as_deref().unwrap_or(""), &genre)
                            } else {
                                None
                            };
                            let form = if is_classical {
                                cm::classify_work_form(&parsed.work, &genre)
                            } else {
                                "other"
                            };
                            json!({
                                "is_classical": is_classical,
                                "era": era,
                                "form": form,
                                "work": parsed.work,
                                "movement": parsed.movement,
                                "movement_number": parsed.movement_number,
                            })
                        })
                        .collect::<Vec<_>>()
                })
                .unwrap_or_default();
            json!(items)
        }
        other => return json_error(&format!("unknown classical op: {other}")),
    };
    serde_json::to_string(&result).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn evaluate_scene_json_impl(scene_json: &str, tracks_json: &str) -> String {
    let scene: SceneCard = match serde_json::from_str(scene_json) {
        Ok(s) => s,
        Err(e) => return json_error(&format!("invalid scene json: {e}")),
    };
    let tracks: Vec<RuleTrack> = match serde_json::from_str(tracks_json) {
        Ok(t) => t,
        Err(e) => return json_error(&format!("invalid tracks json: {e}")),
    };
    let matched = evaluate_scene(&scene, &tracks);
    serde_json::to_string(&matched).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn evaluate_scenes_batch_json_impl(scenes_json: &str, tracks_json: &str) -> String {
    let scenes: Vec<SceneCard> = match serde_json::from_str(scenes_json) {
        Ok(s) => s,
        Err(e) => return json_error(&format!("invalid scenes json: {e}")),
    };
    let tracks: Vec<RuleTrack> = match serde_json::from_str(tracks_json) {
        Ok(t) => t,
        Err(e) => return json_error(&format!("invalid tracks json: {e}")),
    };
    let results: Vec<SceneBatchResult> = evaluate_scenes_batch(&scenes, &tracks)
        .into_iter()
        .map(|(id, track_uids)| SceneBatchResult { id, track_uids })
        .collect();
    serde_json::to_string(&results).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn merge_m3u8_json_impl(request_json: &str) -> String {
    let req: M3u8MergeRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid merge request json: {e}")),
    };
    let result = merge_m3u8_three_way(&req.base, &req.ours, &req.theirs);
    serde_json::to_string(&result).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn fingerprint_path_impl(path: &str) -> String {
    let mut file = match File::open(path) {
        Ok(f) => f,
        Err(e) => return json_error(&format!("open failed: {e}")),
    };
    match compute_audio_frame_fingerprint(&mut file) {
        Ok(fp) => serde_json::to_string(&fp).unwrap_or_else(|e| json_error(&e.to_string())),
        Err(e) => json_error(&format!("fingerprint failed: {e}")),
    }
}

#[cfg(unix)]
struct FdSeekGuard {
    file: File,
    saved_offset: Option<u64>,
}

#[cfg(unix)]
impl FdSeekGuard {
    fn borrow_cloned(fd: i32) -> Result<Self, String> {
        use std::io::{Seek, SeekFrom};
        use std::mem::ManuallyDrop;
        use std::os::fd::FromRawFd;

        if fd < 0 {
            return Err("invalid file descriptor".to_string());
        }
        // Safety: caller owns `fd` (e.g. Android ParcelFileDescriptor); ManuallyDrop ensures
        // we never close the original fd while `try_clone()` duplicates it and we restore
        // the shared kernel file description offset on Drop.
        let borrowed = ManuallyDrop::new(unsafe { File::from_raw_fd(fd) });
        let mut cloned = borrowed
            .try_clone()
            .map_err(|e| format!("dup fd failed: {e}"))?;
        let saved_offset = cloned.stream_position().ok();
        let _ = cloned.seek(SeekFrom::Start(0));
        Ok(Self {
            file: cloned,
            saved_offset,
        })
    }
}

#[cfg(unix)]
impl Drop for FdSeekGuard {
    fn drop(&mut self) {
        use std::io::{Seek, SeekFrom};
        if let Some(pos) = self.saved_offset {
            let _ = self.file.seek(SeekFrom::Start(pos));
        }
    }
}

#[cfg(unix)]
fn fingerprint_fd_impl(fd: i32) -> String {
    let mut guard = match FdSeekGuard::borrow_cloned(fd) {
        Ok(g) => g,
        Err(e) => return json_error(&e),
    };
    match compute_audio_frame_fingerprint(&mut guard.file) {
        Ok(fp) => serde_json::to_string(&fp).unwrap_or_else(|e| json_error(&e.to_string())),
        Err(e) => json_error(&format!("fingerprint failed: {e}")),
    }
}

#[cfg(not(unix))]
fn fingerprint_fd_impl(_fd: i32) -> String {
    json_error("raw fd fingerprinting is only supported on Unix/Android targets")
}

struct CachedWfIndexEntry {
    mtime: Option<SystemTime>,
    len: u64,
    last_access: u64,
    file: Arc<File>,
    index: Arc<WaveformArchiveIndex>,
}
static WAVEFORM_CACHE_CLOCK: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);
static WAVEFORM_INDEX_CACHE: OnceLock<RwLock<HashMap<PathBuf, CachedWfIndexEntry>>> =
    OnceLock::new();

#[cfg(unix)]
static WAVEFORM_FD_INDEX_CACHE: OnceLock<RwLock<HashMap<(u64, u64), (u64, i64, u64, Arc<WaveformArchiveIndex>)>>> =
    OnceLock::new();

fn read_waveform_at_offset(file: &File, offset: u64) -> Result<Option<[u8; WAVEFORM_POINTS]>, String> {
    let mut out = [0u8; WAVEFORM_POINTS];
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileExt;
        let mut read = 0usize;
        while read < WAVEFORM_POINTS {
            match file.seek_read(&mut out[read..], offset + read as u64) {
                Ok(0) => return Ok(None),
                Ok(n) => read += n,
                Err(e) => return Err(format!("read failed: {e}")),
            }
        }
        Ok(Some(out))
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::FileExt;
        let mut read = 0usize;
        while read < WAVEFORM_POINTS {
            match file.read_at(&mut out[read..], offset + read as u64) {
                Ok(0) => return Ok(None),
                Ok(n) => read += n,
                Err(e) => return Err(format!("read failed: {e}")),
            }
        }
        Ok(Some(out))
    }
    #[cfg(not(any(windows, unix)))]
    {
        let _ = (file, offset);
        Err("platform does not support positional read".to_string())
    }
}

fn lookup_waveform_bytes_path_impl(
    archive_path: &str,
    blake3_hex: &str,
) -> Result<Option<[u8; WAVEFORM_POINTS]>, String> {
    let Some(prefix16) = decode_hex_prefix16(blake3_hex) else {
        return Err("invalid blake3 hex".to_string());
    };
    let path_ref = Path::new(archive_path);
    let meta = std::fs::metadata(path_ref).map_err(|e| format!("stat failed: {e}"))?;
    let mtime = meta.modified().ok();
    let len = meta.len();

    let cache = WAVEFORM_INDEX_CACHE.get_or_init(|| RwLock::new(HashMap::new()));
    let hit = {
        let guard = cache.read().unwrap_or_else(|e| e.into_inner());
        guard.get(path_ref).and_then(|entry| {
            if entry.len == len && entry.mtime == mtime {
                Some((Arc::clone(&entry.file), Arc::clone(&entry.index)))
            } else {
                None
            }
        })
    };
    if let Some((file, index)) = hit {
        let Some(offset) = index.find_offset(&prefix16) else {
            return Ok(None);
        };
        return read_waveform_at_offset(&file, offset);
    }

    let mut file = File::open(path_ref).map_err(|e| format!("open failed: {e}"))?;
    let loaded = WaveformArchiveIndex::from_reader(&mut file)
        .map_err(|e| format!("index read failed: {e}"))?;
    let Some(idx) = loaded else {
        return Ok(None);
    };
    let arc_idx = Arc::new(idx);
    let arc_file = Arc::new(file);
    let tick = WAVEFORM_CACHE_CLOCK.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    {
        let mut guard = cache.write().unwrap_or_else(|e| e.into_inner());
        if guard.len() >= 8
            && let Some(oldest_key) = guard
                .iter()
                .min_by_key(|(_, e)| e.last_access)
                .map(|(k, _)| k.clone())
        {
            guard.remove(&oldest_key);
        }
        guard.insert(
            path_ref.to_path_buf(),
            CachedWfIndexEntry {
                mtime,
                len,
                last_access: tick,
                file: Arc::clone(&arc_file),
                index: Arc::clone(&arc_idx),
            },
        );
    }
    let Some(offset) = arc_idx.find_offset(&prefix16) else {
        return Ok(None);
    };
    read_waveform_at_offset(&arc_file, offset)
}

fn lookup_waveform_path_impl(archive_path: &str, blake3_hex: &str) -> String {
    match lookup_waveform_bytes_path_impl(archive_path, blake3_hex) {
        Ok(Some(points)) => serde_json::to_string(&points.to_vec())
            .unwrap_or_else(|e| json_error(&e.to_string())),
        Ok(None) => "null".to_string(),
        Err(e) => json_error(&e),
    }
}

#[cfg(unix)]
fn lookup_waveform_bytes_fd_impl(
    fd: i32,
    blake3_hex: &str,
) -> Result<Option<[u8; WAVEFORM_POINTS]>, String> {
    use std::os::unix::fs::MetadataExt;
    let Some(prefix16) = decode_hex_prefix16(blake3_hex) else {
        return Err("invalid blake3 hex".to_string());
    };
    let mut guard = FdSeekGuard::borrow_cloned(fd)?;
    let meta = guard.file.metadata().map_err(|e| format!("fstat failed: {e}"))?;
    let key = (meta.dev(), meta.ino());
    let len = meta.len();
    let mtime_sec = meta.mtime();

    let cache = WAVEFORM_FD_INDEX_CACHE.get_or_init(|| RwLock::new(HashMap::new()));
    let cached_idx = {
        let r = cache.read().unwrap_or_else(|e| e.into_inner());
        r.get(&key).and_then(|(c_len, c_mtime, _, idx)| {
            if *c_len == len && *c_mtime == mtime_sec {
                Some(Arc::clone(idx))
            } else {
                None
            }
        })
    };
    if let Some(index) = cached_idx {
        let Some(offset) = index.find_offset(&prefix16) else {
            return Ok(None);
        };
        return read_waveform_at_offset(&guard.file, offset);
    }

    let loaded = WaveformArchiveIndex::from_reader(&mut guard.file)
        .map_err(|e| format!("index read failed: {e}"))?;
    let Some(idx) = loaded else {
        return Ok(None);
    };
    let arc_idx = Arc::new(idx);
    let tick = WAVEFORM_CACHE_CLOCK.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    {
        let mut w = cache.write().unwrap_or_else(|e| e.into_inner());
        if w.len() >= 8
            && let Some(oldest_key) = w.iter().min_by_key(|(_, v)| v.2).map(|(k, _)| *k)
        {
            w.remove(&oldest_key);
        }
        w.insert(key, (len, mtime_sec, tick, Arc::clone(&arc_idx)));
    }
    let Some(offset) = arc_idx.find_offset(&prefix16) else {
        return Ok(None);
    };
    read_waveform_at_offset(&guard.file, offset)
}

#[cfg(not(unix))]
fn lookup_waveform_bytes_fd_impl(
    _fd: i32,
    _blake3_hex: &str,
) -> Result<Option<[u8; WAVEFORM_POINTS]>, String> {
    Err("raw fd waveform lookup is only supported on Unix/Android targets".to_string())
}

fn lookup_waveform_fd_impl(fd: i32, blake3_hex: &str) -> String {
    match lookup_waveform_bytes_fd_impl(fd, blake3_hex) {
        Ok(Some(points)) => serde_json::to_string(&points.to_vec())
            .unwrap_or_else(|e| json_error(&e.to_string())),
        Ok(None) => "null".to_string(),
        Err(e) => json_error(&e),
    }
}

#[derive(Serialize)]
struct LwwApplyResponse {
    applied: usize,
    state: LwwTrackState,
}

#[derive(Serialize)]
struct LwwBatchApplyResponse {
    applied: usize,
    states: Vec<LwwTrackState>,
}

fn apply_lww_mutations_json_impl(request_json: &str) -> String {
    let mut req: LwwApplyRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid lww request json: {e}")),
    };
    let applied = apply_lww_mutations(&mut req.state, &req.mutations);
    serde_json::to_string(&LwwApplyResponse {
        applied,
        state: req.state,
    })
    .unwrap_or_else(|e| json_error(&e.to_string()))
}

fn apply_lww_mutations_batch_json_impl(request_json: &str) -> String {
    let req: LwwBatchApplyRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid lww batch request json: {e}")),
    };
    let mut states = req.states;
    let mut by_uid: HashMap<String, Vec<usize>> = HashMap::with_capacity(states.len());
    for (idx, st) in states.iter().enumerate() {
        by_uid.entry(st.track_uid.clone()).or_default().push(idx);
    }
    let mut applied = 0usize;
    for ev in &req.mutations {
        if let Some(indices) = by_uid.get(&ev.track_uid) {
            for &idx in indices {
                applied += apply_lww_mutations(&mut states[idx], std::slice::from_ref(ev));
            }
        }
    }
    serde_json::to_string(&LwwBatchApplyResponse { applied, states })
        .unwrap_or_else(|e| json_error(&e.to_string()))
}

fn merge_sessions_json_impl(request_json: &str) -> String {
    let req: SessionMergeRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid session merge json: {e}")),
    };
    let merged = merge_session_slots(&req.local, &req.remote);
    serde_json::to_string(&merged).unwrap_or_else(|e| json_error(&e.to_string()))
}

fn sync_file_best_effort(file: &File) -> std::io::Result<()> {
    match file.sync_data() {
        Ok(()) => Ok(()),
        #[cfg(unix)]
        Err(e) if e.raw_os_error() == Some(22) => Ok(()), // EINVAL on non-syncable pipes/fds
        Err(e) => Err(e),
    }
}

fn apply_header_patch_file_impl(file: &mut File, expected_old_hex: &str, new_header: &[u8]) -> String {
    use std::io::{Seek, SeekFrom, Write};

    let mut backup_hdr: Option<Vec<u8>> = None;
    match apply_header_delta_patch_with_backup(file, expected_old_hex, new_header, Some(&mut backup_hdr)) {
        Ok(outcome) => {
            if matches!(outcome, tonewise_sync::HeaderPatchOutcome::Applied { .. })
                && let Err(e) = sync_file_best_effort(file)
            {
                if let Some(orig) = backup_hdr {
                    let _ = file.seek(SeekFrom::Start(0));
                    let _ = file.write_all(&orig);
                    let _ = sync_file_best_effort(file);
                }
                return json_error(&format!("sync failed: {e}"));
            }
            serde_json::to_string(&outcome).unwrap_or_else(|e| json_error(&e.to_string()))
        }
        Err(e) => {
            if let Some(orig) = backup_hdr {
                let _ = file.seek(SeekFrom::Start(0));
                let _ = file.write_all(&orig);
                let _ = sync_file_best_effort(file);
            }
            json_error(&format!("patch failed: {e}"))
        }
    }
}

fn apply_header_patch_path_impl(path: &str, expected_old_hex: &str, new_header: &[u8]) -> String {
    let mut file = match OpenOptions::new().read(true).write(true).open(path) {
        Ok(f) => f,
        Err(e) => return json_error(&format!("open rw failed: {e}")),
    };
    apply_header_patch_file_impl(&mut file, expected_old_hex, new_header)
}

#[cfg(unix)]
fn apply_header_patch_fd_impl(fd: i32, expected_old_hex: &str, new_header: &[u8]) -> String {
    let mut guard = match FdSeekGuard::borrow_cloned(fd) {
        Ok(g) => g,
        Err(e) => return json_error(&e),
    };
    apply_header_patch_file_impl(&mut guard.file, expected_old_hex, new_header)
}

#[cfg(not(unix))]
fn apply_header_patch_fd_impl(_fd: i32, _expected_old_hex: &str, _new_header: &[u8]) -> String {
    json_error("raw fd patching is only supported on Unix/Android targets")
}

fn json_error(msg: &str) -> String {
    serde_json::json!({ "error": msg }).to_string()
}

#[cfg(not(target_os = "android"))]
fn analyze_audio_path_impl(path: &str) -> String {
    match tonewise_dsp_core::analyze_audio_file(std::path::Path::new(path)) {
        Ok(res) => serde_json::to_string(&res).unwrap_or_else(|e| json_error(&e.to_string())),
        Err(e) => json_error(&format!("analyze failed: {e}")),
    }
}

#[cfg(target_os = "android")]
fn analyze_audio_path_impl(_path: &str) -> String {
    json_error("analyze_audio_path is not enabled in Android slim build")
}

#[cfg(not(target_os = "android"))]
fn extract_lyrics_hint_lightweight(path: &std::path::Path) -> Option<String> {
    use lofty::config::{ParseOptions, ParsingMode};
    use lofty::file::TaggedFileExt;
    use lofty::probe::Probe;

    let tagged = Probe::open(path)
        .ok()?
        .options(
            ParseOptions::new()
                .read_properties(false)
                .read_cover_art(false)
                .parsing_mode(ParsingMode::Relaxed),
        )
        .read()
        .ok()?;
    let tag = tagged.primary_tag().or_else(|| tagged.first_tag())?;
    tonewise_metadata::probe::extract_lyrics_hint_from_tag(tag)
}

#[cfg(not(target_os = "android"))]
fn encode_base64(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(((input.len() + 2) / 3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let triple = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((triple >> 18) & 0x3F) as usize] as char);
        out.push(TABLE[((triple >> 12) & 0x3F) as usize] as char);
        out.push(if chunk.len() > 1 {
            TABLE[((triple >> 6) & 0x3F) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            TABLE[(triple & 0x3F) as usize] as char
        } else {
            '='
        });
    }
    out
}

#[cfg(not(target_os = "android"))]
fn analyze_audio_5d_fast_path_impl(path_str: &str) -> String {
    #[derive(Serialize)]
    struct Fast5DResponse {
        analysis: tonewise_dsp_core::AudioAnalysisResult,
        lyrics_hint: Option<String>,
    }

    let p = std::path::Path::new(path_str);
    match tonewise_dsp_core::analyze_audio_5d_fast(p) {
        Ok(analysis) => {
            let lyrics_hint = extract_lyrics_hint_lightweight(p);
            serde_json::to_string(&Fast5DResponse {
                analysis,
                lyrics_hint,
            })
            .unwrap_or_else(|e| json_error(&e.to_string()))
        }
        Err(e) => json_error(&format!("analyze 5d fast failed: {e}")),
    }
}

#[cfg(target_os = "android")]
fn analyze_audio_5d_fast_path_impl(_path_str: &str) -> String {
    json_error("analyze_audio_5d_fast is not enabled in Android slim build")
}

#[cfg(not(target_os = "android"))]
fn analyze_audio_5d_batch_json_impl(paths_json: &str) -> String {
    use rayon::prelude::*;

    #[derive(Serialize)]
    struct Batch5DItem {
        path: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        analysis: Option<tonewise_dsp_core::AudioAnalysisResult>,
        #[serde(skip_serializing_if = "Option::is_none")]
        lyrics_hint: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    }

    let paths: Vec<String> = match serde_json::from_str(paths_json) {
        Ok(p) => p,
        Err(e) => return json_error(&format!("invalid 5d batch paths json: {e}")),
    };

    static AUDIO_5D_POOL: OnceLock<Option<rayon::ThreadPool>> = OnceLock::new();
    let pool_opt = AUDIO_5D_POOL.get_or_init(|| {
        let cores = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(4);
        let max_threads = (cores / 2).clamp(1, 6);
        rayon::ThreadPoolBuilder::new().num_threads(max_threads).build().ok()
    });
    let run_item = |path: String| -> Batch5DItem {
        let p = std::path::Path::new(&path);
        match tonewise_dsp_core::analyze_audio_5d_fast(p) {
            Ok(analysis) => {
                let lyrics_hint = extract_lyrics_hint_lightweight(p);
                Batch5DItem {
                    path,
                    analysis: Some(analysis),
                    lyrics_hint,
                    error: None,
                }
            }
            Err(e) => Batch5DItem {
                path,
                analysis: None,
                lyrics_hint: None,
                error: Some(format!("{e}")),
            },
        }
    };

    let results: Vec<Batch5DItem> = match pool_opt {
        Some(pool) => pool.install(|| paths.into_par_iter().map(run_item).collect()),
        None => paths.into_iter().map(run_item).collect(),
    };

    serde_json::to_string(&results).unwrap_or_else(|e| json_error(&e.to_string()))
}

#[cfg(target_os = "android")]
fn analyze_audio_5d_batch_json_impl(_paths_json: &str) -> String {
    json_error("analyze_audio_5d_batch is not enabled in Android slim build")
}

#[cfg(not(target_os = "android"))]
fn extract_embedded_cover_json_impl(path_str: &str) -> String {
    use lofty::config::{ParseOptions, ParsingMode};
    use lofty::file::TaggedFileExt;
    use lofty::picture::PictureType;
    use lofty::probe::Probe;

    #[derive(Serialize)]
    struct EmbeddedCoverResponse {
        found: bool,
        #[serde(skip_serializing_if = "Option::is_none")]
        mime_type: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        bytes_base64: Option<String>,
    }

    let Ok(probe) = Probe::open(std::path::Path::new(path_str)) else {
        return serde_json::json!({ "found": false }).to_string();
    };
    let Ok(tagged) = probe
        .options(
            ParseOptions::new()
                .read_properties(false)
                .read_cover_art(true)
                .parsing_mode(ParsingMode::Relaxed),
        )
        .read()
    else {
        return serde_json::json!({ "found": false }).to_string();
    };

    let mut best_pic: Option<&lofty::picture::Picture> = None;
    for tag in tagged.tags() {
        for pic in tag.pictures() {
            if pic.data().len() < 1024 {
                continue;
            }
            let replace = match best_pic {
                None => true,
                Some(cur) => {
                    let cur_front = cur.pic_type() == PictureType::CoverFront;
                    let new_front = pic.pic_type() == PictureType::CoverFront;
                    (new_front && !cur_front)
                        || (new_front == cur_front && pic.data().len() > cur.data().len())
                }
            };
            if replace {
                best_pic = Some(pic);
            }
        }
    }

    match best_pic {
        Some(pic) => {
            let mime = pic.mime_type().map(|m| m.as_str().to_string());
            let b64 = encode_base64(pic.data());
            serde_json::to_string(&EmbeddedCoverResponse {
                found: true,
                mime_type: mime,
                bytes_base64: Some(b64),
            })
            .unwrap_or_else(|e| json_error(&e.to_string()))
        }
        None => serde_json::json!({ "found": false }).to_string(),
    }
}

#[cfg(target_os = "android")]
fn extract_embedded_cover_json_impl(_path_str: &str) -> String {
    json_error("extract_embedded_cover is not enabled in Android slim build")
}

#[cfg(not(target_os = "android"))]
fn parse_tag_list_value(v: &str) -> Vec<String> {
    if v.starts_with('[')
        && let Ok(arr) = serde_json::from_str::<Vec<String>>(v)
    {
        return arr
            .into_iter()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
    }
    v.split([';', ','])
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .collect()
}

#[cfg(not(target_os = "android"))]
fn save_primary_tag_or_file(
    target: &std::path::Path,
    tagged: &lofty::file::TaggedFile,
) -> lofty::error::Result<()> {
    use lofty::config::WriteOptions;
    use lofty::file::{AudioFile, TaggedFileExt};
    use lofty::tag::TagExt;

    if let Some(primary) = tagged.primary_tag() {
        primary.save_to_path(target, WriteOptions::default())
    } else {
        tagged.save_to_path(target, WriteOptions::default())
    }
}

#[cfg(not(target_os = "android"))]
fn strip_id3v2_txxx_work_on_mpeg(path: &std::path::Path) -> Result<(), String> {
    use lofty::config::{ParseOptions, ParsingMode, WriteOptions};
    use lofty::file::AudioFile;
    use lofty::mpeg::MpegFile;
    use lofty::tag::TagExt;

    let mut file = std::fs::File::open(path).map_err(|e| format!("open mpeg failed: {e}"))?;
    let mut mpeg = MpegFile::read_from(
        &mut file,
        ParseOptions::new()
            .read_properties(false)
            .parsing_mode(ParsingMode::Relaxed),
    )
    .map_err(|e| format!("read mpeg failed: {e}"))?;
    drop(file);

    if let Some(id3v2) = mpeg.id3v2_mut() {
        let mut removed = false;
        for desc in ["WORK", "work", "Work"] {
            while id3v2.remove_user_text(desc).is_some() {
                removed = true;
            }
        }
        if removed {
            id3v2
                .save_to_path(path, WriteOptions::default())
                .map_err(|e| format!("id3v2 save failed: {e}"))?;
        }
    }
    Ok(())
}

#[cfg(all(test, not(target_os = "android")))]
fn save_tagged_file_atomically(
    path: &std::path::Path,
    tagged: &lofty::file::TaggedFile,
) -> Result<(), String> {
    save_tagged_file_atomically_ex(path, tagged, false)
}

#[cfg(not(target_os = "android"))]
fn find_flac_marker_after_id3v2(file: &mut std::fs::File) -> Option<u64> {
    use std::io::{Read, Seek, SeekFrom};

    let mut offset = 0u64;
    for _ in 0..8 {
        file.seek(SeekFrom::Start(offset)).ok()?;
        let mut hdr = [0u8; 10];
        let n = file.read(&mut hdr).ok()?;
        if n < 4 {
            return None;
        }
        if &hdr[..4] == b"fLaC" {
            return Some(offset);
        }
        if n < 10 || &hdr[..3] != b"ID3" {
            break;
        }
        if (hdr[6] & 0x80) != 0 || (hdr[7] & 0x80) != 0 || (hdr[8] & 0x80) != 0 || (hdr[9] & 0x80) != 0 {
            return None;
        }
        let size = ((hdr[6] as u64) << 21)
            | ((hdr[7] as u64) << 14)
            | ((hdr[8] as u64) << 7)
            | (hdr[9] as u64);
        let has_footer = (hdr[5] & 0x10) != 0;
        let step = 10u64
            .checked_add(size)?
            .checked_add(if has_footer { 10 } else { 0 })?;
        offset = offset.checked_add(step)?;
    }

    file.seek(SeekFrom::Start(offset)).ok()?;
    let mut probe_buf = vec![0u8; 4096];
    let n = file.read(&mut probe_buf).ok()?;
    if n < 4 {
        return None;
    }
    let nul_skip = probe_buf[..n].iter().position(|&b| b != 0)?;
    if n - nul_skip >= 4 && &probe_buf[nul_skip..nul_skip + 4] == b"fLaC" {
        return offset.checked_add(nul_skip as u64);
    }
    None
}

#[cfg(not(target_os = "android"))]
fn strip_leading_id3v2_from_flac(tmp_path: &std::path::Path) -> Result<bool, String> {
    use std::io::{BufReader, BufWriter, Seek, SeekFrom, Write};

    let mut src = std::fs::File::open(tmp_path).map_err(|e| format!("open flac temp failed: {e}"))?;
    let Some(marker_offset) = find_flac_marker_after_id3v2(&mut src) else {
        return Ok(false);
    };
    if marker_offset == 0 {
        return Ok(false);
    }

    src.seek(SeekFrom::Start(marker_offset))
        .map_err(|e| format!("seek flac marker failed: {e}"))?;

    let stripped_path = tmp_path.with_extension("twstrip");
    {
        let mut reader = BufReader::with_capacity(64 * 1024, src);
        let dst = std::fs::File::create(&stripped_path)
            .map_err(|e| format!("create stripped flac temp failed: {e}"))?;
        let mut writer = BufWriter::with_capacity(64 * 1024, dst);
        if let Err(e) = std::io::copy(&mut reader, &mut writer) {
            let _ = std::fs::remove_file(&stripped_path);
            return Err(format!("copy stripped flac failed: {e}"));
        }
        if let Err(e) = writer.flush() {
            let _ = std::fs::remove_file(&stripped_path);
            return Err(format!("flush stripped flac failed: {e}"));
        }
    }

    if let Err(e) = std::fs::remove_file(tmp_path) {
        let _ = std::fs::remove_file(&stripped_path);
        return Err(format!("remove prefixed flac temp failed: {e}"));
    }
    if let Err(e) = std::fs::rename(&stripped_path, tmp_path) {
        let _ = std::fs::remove_file(&stripped_path);
        return Err(format!("rename stripped flac temp failed: {e}"));
    }
    Ok(true)
}

#[cfg(not(target_os = "android"))]
fn backfill_flac_vorbis_from_id3v2(primary: &mut lofty::tag::Tag, id3: &lofty::tag::Tag) {
    use lofty::tag::{Accessor, ItemKey, ItemValue, TagItem};

    if primary.title().as_deref().map(str::trim).filter(|s| !s.is_empty()).is_none()
        && let Some(v) = id3.title().map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
    {
        primary.set_title(v);
    }
    if primary.artist().as_deref().map(str::trim).filter(|s| !s.is_empty()).is_none()
        && let Some(v) = id3.artist().map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
    {
        primary.set_artist(v);
    }
    if primary.album().as_deref().map(str::trim).filter(|s| !s.is_empty()).is_none()
        && let Some(v) = id3.album().map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
    {
        primary.set_album(v);
    }
    if primary.genre().as_deref().map(str::trim).filter(|s| !s.is_empty()).is_none()
        && let Some(v) = id3.genre().map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
    {
        primary.set_genre(v);
    }
    if primary.track().is_none()
        && let Some(t) = id3.track()
    {
        primary.set_track(t);
    }
    if primary.disk().is_none()
        && let Some(d) = id3.disk()
    {
        primary.set_disk(d);
    }
    if primary.year().is_none()
        && let Some(y) = id3.year()
    {
        primary.set_year(y);
    }
    if primary.comment().as_deref().map(str::trim).filter(|s| !s.is_empty()).is_none()
        && let Some(v) = id3.comment().map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
    {
        primary.set_comment(v);
    }

    for key in [
        ItemKey::TrackArtists,
        ItemKey::AlbumArtist,
        ItemKey::Composer,
        ItemKey::Conductor,
        ItemKey::Work,
        ItemKey::ContentGroup,
        ItemKey::Movement,
        ItemKey::MovementNumber,
        ItemKey::RecordingDate,
        ItemKey::OriginalReleaseDate,
        ItemKey::Publisher,
        ItemKey::Label,
        ItemKey::Mood,
        ItemKey::Bpm,
        ItemKey::IntegerBpm,
        ItemKey::FlagCompilation,
        ItemKey::ReplayGainTrackGain,
        ItemKey::ReplayGainAlbumGain,
        ItemKey::ReplayGainTrackPeak,
        ItemKey::Lyrics,
        ItemKey::Lyricist,
        ItemKey::Isrc,
        ItemKey::CatalogNumber,
        ItemKey::Barcode,
        ItemKey::MusicBrainzRecordingId,
        ItemKey::MusicBrainzReleaseId,
    ] {
        if primary.get_strings(&key).next().is_none() {
            for val in id3.get_strings(&key) {
                let trimmed = val.trim();
                if !trimmed.is_empty() {
                    primary.push(TagItem::new(
                        key.clone(),
                        ItemValue::Text(trimmed.to_string()),
                    ));
                }
            }
        }
    }
    if primary.get_strings(&ItemKey::Work).next().is_none()
        && let Some(cg) = id3.get_string(&ItemKey::ContentGroup)
    {
        let trimmed = cg.trim();
        if !trimmed.is_empty() {
            primary.insert_text(ItemKey::Work, trimmed.to_string());
        }
    }
}

#[cfg(not(target_os = "android"))]
fn save_tagged_file_atomically_ex(
    path: &std::path::Path,
    tagged: &lofty::file::TaggedFile,
    strip_id3v2_txxx_work: bool,
) -> Result<(), String> {
    use lofty::file::TaggedFileExt;
    use std::sync::atomic::{AtomicU64, Ordering};

    static TEMP_SEQ: AtomicU64 = AtomicU64::new(0);
    let seq = TEMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| std::path::Path::new("."));
    let stem = path
        .file_stem()
        .map(|n| n.to_string_lossy().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "audio".to_string());
    let tmp_name = match path.extension().and_then(|e| e.to_str()).filter(|s| !s.is_empty()) {
        Some(ext) => format!("{stem}.twtmp.{pid}.{seq}.{ext}"),
        None => format!("{stem}.twtmp.{pid}.{seq}"),
    };
    let tmp_path = parent.join(tmp_name);

    std::fs::copy(path, &tmp_path).map_err(|e| format!("temp copy failed: {e}"))?;
    if tagged.file_type() == lofty::file::FileType::Flac
        && let Err(e) = strip_leading_id3v2_from_flac(&tmp_path)
    {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(e);
    }
    if let Err(e) = save_primary_tag_or_file(&tmp_path, tagged) {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(format!("lofty save failed: {e}"));
    }
    if strip_id3v2_txxx_work && let Err(e) = strip_id3v2_txxx_work_on_mpeg(&tmp_path) {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(e);
    }
    let f = std::fs::OpenOptions::new()
        .write(true)
        .open(&tmp_path)
        .map_err(|e| {
            let _ = std::fs::remove_file(&tmp_path);
            format!("open temp for sync failed: {e}")
        })?;
    f.sync_all().map_err(|e| {
        let _ = std::fs::remove_file(&tmp_path);
        format!("sync temp failed: {e}")
    })?;
    drop(f);

    #[cfg(windows)]
    {
        use std::ffi::OsStr;
        use std::os::windows::ffi::OsStrExt;
        unsafe extern "system" {
            fn MoveFileExW(
                lp_existing_file_name: *const u16,
                lp_new_file_name: *const u16,
                dw_flags: u32,
            ) -> i32;
        }
        const MOVEFILE_REPLACE_EXISTING: u32 = 0x0000_0001;
        const MOVEFILE_WRITE_THROUGH: u32 = 0x0000_0008;

        let src_w: Vec<u16> = OsStr::new(&tmp_path).encode_wide().chain(std::iter::once(0)).collect();
        let dst_w: Vec<u16> = OsStr::new(path).encode_wide().chain(std::iter::once(0)).collect();
        let moved = unsafe {
            MoveFileExW(
                src_w.as_ptr(),
                dst_w.as_ptr(),
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
            )
        };
        if moved != 0 {
            return Ok(());
        }

        // Fall back to explicit backup swap if MoveFileExW rejects replacement under external lock/ACL
        let bak_path = parent.join(format!("{stem}.twbak.{pid}.{seq}"));
        let _ = std::fs::remove_file(&bak_path);
        if let Err(e) = std::fs::rename(path, &bak_path) {
            let _ = std::fs::remove_file(&tmp_path);
            return Err(format!("backup rename failed: {e}"));
        }
        if let Err(e) = std::fs::rename(&tmp_path, path) {
            let _ = std::fs::rename(&bak_path, path);
            let _ = std::fs::remove_file(&tmp_path);
            return Err(format!("atomic replace failed: {e}"));
        }
        let _ = std::fs::remove_file(&bak_path);
        Ok(())
    }

    #[cfg(not(windows))]
    {
        if let Err(e) = std::fs::rename(&tmp_path, path) {
            let _ = std::fs::remove_file(&tmp_path);
            return Err(format!("atomic rename failed: {e}"));
        }
        Ok(())
    }
}

#[cfg(not(target_os = "android"))]
#[derive(Debug, serde::Serialize)]
struct ProbeTrackResult {
    audio_frame_blake3_hex: String,
    header_blake3_hex: String,
    header_size: u64,
    footer_size: u64,
    file_size: u64,
    padding_bytes: u64,
    codec: String,
    sample_rate_hz: u32,
    bit_depth: Option<u32>,
    bitrate_kbps: Option<u32>,
    duration_ms: u64,
    title: Option<String>,
    album: Option<String>,
    album_artist: Option<String>,
    artists: Vec<String>,
    composers: Vec<String>,
    conductors: Vec<String>,
    work_name: Option<String>,
    movement_name: Option<String>,
    movement_number: Option<u32>,
    disc_number: u32,
    track_number: u32,
    publisher: Option<String>,
    genre: Option<String>,
    year: Option<u16>,
    original_date: Option<String>,
    release_type: Option<String>,
    replaygain_track_db: Option<f32>,
    replaygain_album_db: Option<f32>,
    replaygain_peak: Option<f32>,
    dj_scene: Vec<String>,
    dj_vocals: Option<String>,
    dj_energy: Option<String>,
    tempo_bpm: Option<f32>,
    tempo_bucket: Option<String>,
    moods: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    lyrics_hint: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    isrc: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    musicbrainz_recording_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    musicbrainz_release_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    catalog_number: Option<String>,
}

#[cfg(not(target_os = "android"))]
fn probe_track_result_for_path(path_str: &str) -> Result<ProbeTrackResult, String> {
    use lofty::config::{ParseOptions, ParsingMode};
    use lofty::file::{AudioFile, TaggedFileExt};
    use lofty::probe::Probe;
    use tonewise_metadata::bpm_to_tempo_bucket;
    use tonewise_metadata::probe::{
        ExtractedTagMetadata, apply_classical_work_movement_fallback, canonical_codec_name,
        dedup_metadata_lists, extract_tags_from_tag,
    };

    let path = std::path::Path::new(path_str);
    let fp = File::open(path)
        .map_err(|e| format!("open failed: {e}"))
        .and_then(|f| {
            let mut reader = std::io::BufReader::with_capacity(64 * 1024, f);
            compute_audio_frame_fingerprint(&mut reader)
                .map_err(|e| format!("fingerprint failed: {e}"))
        })?;
    if fp.file_size == 0 {
        return Err("empty audio file".to_string());
    }

    let ext_lower = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    let is_dsd = matches!(ext_lower.as_str(), "dsf" | "dff");

    let read_opts = |read_props: bool| {
        ParseOptions::new()
            .read_properties(read_props)
            .read_cover_art(false)
            .parsing_mode(ParsingMode::Relaxed)
    };
    let tagged = match Probe::open(path).and_then(|p| p.options(read_opts(true)).read()) {
        Ok(t) => Some(t),
        Err(_) => Probe::open(path)
            .and_then(|p| p.options(read_opts(false)).read())
            .ok(),
    };

    let (codec, sample_rate_hz, bit_depth, bitrate_kbps, duration_ms) = if let Some(ref t) = tagged
    {
        let props = t.properties();
        (
            canonical_codec_name(Some(t.file_type()), &ext_lower),
            props.sample_rate().unwrap_or(if is_dsd { 2_822_400 } else { 0 }),
            props
                .bit_depth()
                .map(|b| b as u32)
                .or_else(|| if is_dsd { Some(1) } else { None }),
            props.audio_bitrate().or_else(|| props.overall_bitrate()),
            props.duration().as_millis() as u64,
        )
    } else {
        (
            canonical_codec_name(None, &ext_lower),
            if is_dsd { 2_822_400 } else { 0 },
            if is_dsd { Some(1) } else { None },
            None,
            0,
        )
    };

    let primary_tag = tagged
        .as_ref()
        .and_then(|t| t.primary_tag().or_else(|| t.first_tag()));
    let mut meta = primary_tag
        .map(extract_tags_from_tag)
        .unwrap_or_else(ExtractedTagMetadata::default);

    let tempo_bucket = meta
        .tempo_bpm
        .and_then(bpm_to_tempo_bucket)
        .map(|b| b.as_str().to_string());

    let title_for_classical = meta.title.as_deref().unwrap_or("");
    apply_classical_work_movement_fallback(
        title_for_classical,
        meta.genre.as_deref(),
        &meta.composers,
        &meta.conductors,
        &mut meta.work_name,
        &mut meta.movement_name,
        &mut meta.movement_number,
    );
    dedup_metadata_lists(&mut meta);

    let padding_bytes = fp.padding_bytes;
    Ok(ProbeTrackResult {
        audio_frame_blake3_hex: fp.audio_frame_blake3_hex,
        header_blake3_hex: fp.header_blake3_hex,
        header_size: fp.header_size,
        footer_size: fp.footer_size,
        file_size: fp.file_size,
        padding_bytes,
        codec,
        sample_rate_hz,
        bit_depth,
        bitrate_kbps,
        duration_ms,
        title: meta.title,
        album: meta.album,
        album_artist: meta.album_artist,
        artists: meta.artists,
        composers: meta.composers,
        conductors: meta.conductors,
        work_name: meta.work_name,
        movement_name: meta.movement_name,
        movement_number: meta.movement_number,
        disc_number: meta.disc_number,
        track_number: meta.track_number,
        publisher: meta.publisher,
        genre: meta.genre,
        year: meta.year,
        original_date: meta.original_date,
        release_type: meta.release_type,
        replaygain_track_db: meta.replaygain_track_db,
        replaygain_album_db: meta.replaygain_album_db,
        replaygain_peak: meta.replaygain_peak,
        dj_scene: meta.dj_scene,
        dj_vocals: meta.dj_vocals.map(|v| v.as_str().to_string()),
        dj_energy: meta.dj_energy.map(|v| v.as_str().to_string()),
        tempo_bpm: meta.tempo_bpm,
        tempo_bucket,
        moods: meta.moods,
        lyrics_hint: meta.lyrics_hint,
        isrc: meta.isrc,
        musicbrainz_recording_id: meta.musicbrainz_recording_id,
        musicbrainz_release_id: meta.musicbrainz_release_id,
        catalog_number: meta.catalog_number,
    })
}

#[cfg(not(target_os = "android"))]
fn probe_track_path_impl(path_str: &str) -> String {
    match probe_track_result_for_path(path_str) {
        Ok(result) => serde_json::to_string(&result).unwrap_or_else(|e| json_error(&e.to_string())),
        Err(e) => json_error(&e),
    }
}

#[cfg(not(target_os = "android"))]
fn probe_tracks_batch_json_impl(paths_json: &str) -> String {
    use rayon::prelude::*;

    #[derive(Serialize)]
    struct BatchProbeItem {
        path: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        probe: Option<ProbeTrackResult>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    }

    let paths: Vec<String> = match serde_json::from_str(paths_json) {
        Ok(p) => p,
        Err(e) => return json_error(&format!("invalid probe batch paths json: {e}")),
    };
    // Cap scan parallelism to avoid saturating CPUs during real-time WASAPI/ASIO audio playback.
    static PROBE_TRACK_POOL: OnceLock<Option<rayon::ThreadPool>> = OnceLock::new();
    let pool_opt = PROBE_TRACK_POOL.get_or_init(|| {
        let cores = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(2);
        let max_threads = (cores / 2).clamp(1, 4);
        rayon::ThreadPoolBuilder::new().num_threads(max_threads).build().ok()
    });
    let map_item = |path: String| match probe_track_result_for_path(&path) {
        Ok(probe) => BatchProbeItem {
            path,
            probe: Some(probe),
            error: None,
        },
        Err(err) => BatchProbeItem {
            path,
            probe: None,
            error: Some(err),
        },
    };
    let results: Vec<BatchProbeItem> = match pool_opt {
        Some(pool) => pool.install(|| paths.into_par_iter().map(map_item).collect()),
        None => paths.into_iter().map(map_item).collect(),
    };
    serde_json::to_string(&results).unwrap_or_else(|e| json_error(&e.to_string()))
}

#[cfg(not(target_os = "android"))]
#[derive(Serialize)]
struct FastHeaderTags {
    album_artist: Option<String>,
    artist: Option<String>,
    album: Option<String>,
    title: Option<String>,
    disc_number: Option<u32>,
    track_number: Option<u32>,
}

#[cfg(not(target_os = "android"))]
fn read_header_tags_fast_for_path(path_str: &str) -> Result<FastHeaderTags, String> {
    use lofty::config::{ParseOptions, ParsingMode};
    use lofty::file::TaggedFileExt;
    use lofty::probe::Probe;
    use lofty::tag::{Accessor, ItemKey};
    use tonewise_metadata::{normalize_album_artist, split_artists_preserving_whitelist};

    let path = std::path::Path::new(path_str);
    let opts = ParseOptions::new()
        .read_properties(false)
        .read_cover_art(false)
        .parsing_mode(ParsingMode::Relaxed);
    let tagged = Probe::open(path)
        .map_err(|e| format!("open failed: {e}"))?
        .options(opts)
        .read()
        .map_err(|e| format!("tag read failed: {e}"))?;

    let primary_tag = tagged.primary_tag().or_else(|| tagged.first_tag());
    let Some(tag) = primary_tag else {
        return Ok(FastHeaderTags {
            album_artist: None,
            artist: None,
            album: None,
            title: None,
            disc_number: None,
            track_number: None,
        });
    };

    let title = tag
        .title()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    let album = tag
        .album()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    let album_artist = tag
        .get_string(&ItemKey::AlbumArtist)
        .or_else(|| {
            tag.items().find_map(|it| match it.key() {
                ItemKey::Unknown(k) if k.eq_ignore_ascii_case("ALBUM ARTIST") => {
                    it.value().text()
                }
                _ => None,
            })
        })
        .map(normalize_album_artist)
        .filter(|s| !s.is_empty());

    let mut artists = Vec::new();
    for item in tag.get_strings(&ItemKey::TrackArtists) {
        artists.extend(split_artists_preserving_whitelist(item));
    }
    if artists.is_empty()
        && let Some(a) = tag.artist()
    {
        artists = split_artists_preserving_whitelist(&a);
    }
    let artist = if artists.is_empty() {
        None
    } else {
        Some(artists.join(" / "))
    };

    let disc_number = tag.disk().filter(|&d| d > 0);
    let track_number = tag.track().filter(|&t| t > 0);

    Ok(FastHeaderTags {
        album_artist,
        artist,
        album,
        title,
        disc_number,
        track_number,
    })
}

#[cfg(not(target_os = "android"))]
fn read_header_tags_batch_json_impl(paths_json: &str) -> String {
    use rayon::prelude::*;
    use std::sync::OnceLock;

    #[derive(Serialize)]
    struct BatchHeaderTagsItem {
        path: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        tags: Option<FastHeaderTags>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    }

    static HEADER_TAG_POOL: OnceLock<Option<rayon::ThreadPool>> = OnceLock::new();

    let paths: Vec<String> = match serde_json::from_str(paths_json) {
        Ok(p) => p,
        Err(e) => return json_error(&format!("invalid header tags batch paths json: {e}")),
    };

    let map_item = |path: String| match read_header_tags_fast_for_path(&path) {
        Ok(tags) => BatchHeaderTagsItem {
            path,
            tags: Some(tags),
            error: None,
        },
        Err(err) => BatchHeaderTagsItem {
            path,
            tags: None,
            error: Some(err),
        },
    };

    if paths.len() <= 2 {
        let results: Vec<BatchHeaderTagsItem> = paths.into_iter().map(map_item).collect();
        return serde_json::to_string(&results).unwrap_or_else(|e| json_error(&e.to_string()));
    }

    let pool_opt = HEADER_TAG_POOL.get_or_init(|| {
        let cores = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(2);
        let max_threads = cores.clamp(2, 8);
        rayon::ThreadPoolBuilder::new().num_threads(max_threads).build().ok()
    });

    let results: Vec<BatchHeaderTagsItem> = if let Some(pool) = pool_opt {
        pool.install(|| paths.into_par_iter().map(map_item).collect())
    } else {
        paths.into_iter().map(map_item).collect()
    };
    serde_json::to_string(&results).unwrap_or_else(|e| json_error(&e.to_string()))
}

#[cfg(target_os = "android")]
fn probe_track_path_impl(_path_str: &str) -> String {
    json_error("probe_track_path is not enabled in Android slim build")
}

#[cfg(target_os = "android")]
fn probe_tracks_batch_json_impl(_paths_json: &str) -> String {
    json_error("probe_tracks_batch is not enabled in Android slim build")
}

#[cfg(target_os = "android")]
fn read_header_tags_batch_json_impl(_paths_json: &str) -> String {
    json_error("read_header_tags_batch_json is only supported on desktop")
}

#[cfg(not(target_os = "android"))]
fn write_audio_tags_json_impl(request_json: &str) -> String {
    use lofty::config::{ParseOptions, ParsingMode};
    use lofty::file::TaggedFileExt;
    use lofty::probe::Probe;
    use lofty::tag::{Accessor, ItemKey, ItemValue, Tag, TagItem};

    let req: TagWriteRequest = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json_error(&format!("invalid tag write request json: {e}")),
    };

    let path = std::path::Path::new(&req.path);
    let mut tagged = match Probe::open(path).and_then(|p| {
        p.options(
            ParseOptions::new()
                .read_properties(false)
                .parsing_mode(ParsingMode::Relaxed),
        )
        .read()
    }) {
        Ok(t) => t,
        Err(e) => return json_error(&format!("lofty read failed: {e}")),
    };

    let touched_work = req.updates.keys().any(|k| {
        let f = k.trim().to_ascii_lowercase();
        f == "work" || f == "work_name"
    });
    let strip_id3v2_txxx_work =
        touched_work && tagged.file_type() == lofty::file::FileType::Mpeg;

    let tag_type = tagged.primary_tag_type();
    let flac_id3v2_backup = if tagged.file_type() == lofty::file::FileType::Flac {
        tagged.tag(lofty::tag::TagType::Id3v2).cloned()
    } else {
        None
    };
    if tagged.primary_tag_mut().is_none() {
        tagged.insert_tag(Tag::new(tag_type));
    }
    if let (Some(id3), Some(primary)) = (flac_id3v2_backup.as_ref(), tagged.primary_tag_mut()) {
        backfill_flac_vorbis_from_id3v2(primary, id3);
    }

    if let Some(tag) = tagged.primary_tag_mut() {
        for (raw_field, raw_opt) in &req.updates {
            let field = raw_field.trim().to_ascii_lowercase();
            let clean_val = raw_opt
                .as_deref()
                .map(str::trim)
                .filter(|v| !v.is_empty() && *v != "[]");

            match field.as_str() {
                "title" => match clean_val {
                    Some(v) => tag.set_title(v.to_string()),
                    None => tag.remove_title(),
                },
                "artist" | "artists" | "artists_json" => {
                    tag.remove_key(&ItemKey::TrackArtists);
                    let display = clean_val.map(|v| {
                        if v.starts_with('[')
                            && let Ok(arr) = serde_json::from_str::<Vec<String>>(v)
                        {
                            arr.into_iter()
                                .filter(|s| !s.trim().is_empty())
                                .collect::<Vec<_>>()
                                .join(" / ")
                        } else {
                            v.to_string()
                        }
                    });
                    match display.as_deref().filter(|s| !s.trim().is_empty()) {
                        Some(v) => tag.set_artist(v.to_string()),
                        None => tag.remove_artist(),
                    }
                }
                "album_artist" | "albumartist" => {
                    tag.remove_key(&ItemKey::AlbumArtist);
                    tag.retain(|it| {
                        !matches!(it.key(), ItemKey::Unknown(k) if k.eq_ignore_ascii_case("ALBUM ARTIST"))
                    });
                    if let Some(v) = clean_val {
                        tag.insert_text(ItemKey::AlbumArtist, v.to_string());
                    }
                }
                "composer" | "composers" | "composers_json" => {
                    tag.remove_key(&ItemKey::Composer);
                    if let Some(v) = clean_val {
                        for c in parse_tag_list_value(v) {
                            tag.push(TagItem::new(ItemKey::Composer, ItemValue::Text(c)));
                        }
                    }
                }
                "conductor" | "conductors" | "conductors_json" => {
                    tag.remove_key(&ItemKey::Conductor);
                    if let Some(v) = clean_val {
                        for c in parse_tag_list_value(v) {
                            tag.push(TagItem::new(ItemKey::Conductor, ItemValue::Text(c)));
                        }
                    }
                }
                "album" => match clean_val {
                    Some(v) => tag.set_album(v.to_string()),
                    None => tag.remove_album(),
                },
                "genre" => match clean_val {
                    Some(v) => tag.set_genre(v.to_string()),
                    None => tag.remove_genre(),
                },
                "year" => match clean_val.and_then(|v| v.parse::<u32>().ok()) {
                    Some(y) => {
                        tag.set_year(y);
                        tag.insert_text(ItemKey::RecordingDate, y.to_string());
                    }
                    None => {
                        tag.remove_year();
                        tag.remove_key(&ItemKey::RecordingDate);
                    }
                },
                "publisher" => match clean_val {
                    Some(v) => {
                        tag.insert_text(ItemKey::Publisher, v.to_string());
                    }
                    None => {
                        tag.remove_key(&ItemKey::Publisher);
                        tag.remove_key(&ItemKey::Label);
                    }
                },
                "work" | "work_name" => {
                    if matches!(tag_type, lofty::tag::TagType::Id3v2) {
                        // Clear any stale TXXX:WORK (ItemKey::Work / Unknown("WORK")) so rescans never read outdated work values over TIT1.
                        tag.remove_key(&ItemKey::Work);
                        tag.retain(|it| {
                            !matches!(it.key(), ItemKey::Unknown(k) if k.eq_ignore_ascii_case("WORK"))
                        });
                        match clean_val {
                            Some(v) => {
                                tag.insert_text(ItemKey::ContentGroup, v.to_string());
                            }
                            None => {
                                tag.remove_key(&ItemKey::ContentGroup);
                            }
                        }
                    } else {
                        match clean_val {
                            Some(v) => {
                                tag.insert_text(ItemKey::Work, v.to_string());
                            }
                            None => {
                                tag.remove_key(&ItemKey::Work);
                                tag.remove_key(&ItemKey::ContentGroup);
                            }
                        }
                    }
                }
                "movement" | "movement_name" => match clean_val {
                    Some(v) => {
                        tag.insert_text(ItemKey::Movement, v.to_string());
                    }
                    None => {
                        tag.remove_key(&ItemKey::Movement);
                    }
                },
                "movement_number" => match clean_val.and_then(|v| v.parse::<u32>().ok()).filter(|&n| n > 0) {
                    Some(n) => {
                        tag.insert_text(ItemKey::MovementNumber, n.to_string());
                    }
                    None => {
                        tag.remove_key(&ItemKey::MovementNumber);
                    }
                },
                "disc_number" => match clean_val.and_then(|v| v.parse::<u32>().ok()).filter(|&n| n > 0) {
                    Some(d) => tag.set_disk(d),
                    None => tag.remove_disk(),
                },
                "track_number" => match clean_val.and_then(|v| v.parse::<u32>().ok()).filter(|&n| n > 0) {
                    Some(t) => tag.set_track(t),
                    None => tag.remove_track(),
                },
                "tempo_bpm" => match clean_val.and_then(|v| v.parse::<f32>().ok()) {
                    Some(bpm) if bpm.is_finite() && bpm > 0.0 => {
                        tag.insert_text(ItemKey::Bpm, format!("{bpm:.1}"));
                        tag.insert_text(ItemKey::IntegerBpm, format!("{}", bpm.round() as u32));
                    }
                    _ => {
                        tag.remove_key(&ItemKey::Bpm);
                        tag.remove_key(&ItemKey::IntegerBpm);
                    }
                },
                "mood" | "mood_json" => {
                    tag.remove_key(&ItemKey::Mood);
                    if let Some(v) = clean_val {
                        for m in parse_tag_list_value(v) {
                            tag.push(TagItem::new(ItemKey::Mood, ItemValue::Text(m)));
                        }
                    }
                }
                "dj_scene" | "dj_scene_json" => {
                    tag.retain(|it| !matches!(it.key(), ItemKey::Unknown(k) if k.eq_ignore_ascii_case("DJ_SCENE")));
                    if let Some(v) = clean_val {
                        let items = parse_tag_list_value(v);
                        if !items.is_empty() {
                            tag.push_unchecked(TagItem::new(
                                ItemKey::Unknown("DJ_SCENE".to_string()),
                                ItemValue::Text(items.join("; ")),
                            ));
                        }
                    }
                }
                "dj_vocals" => {
                    tag.retain(|it| !matches!(it.key(), ItemKey::Unknown(k) if k.eq_ignore_ascii_case("DJ_VOCALS")));
                    if let Some(v) = clean_val {
                        tag.push_unchecked(TagItem::new(
                            ItemKey::Unknown("DJ_VOCALS".to_string()),
                            ItemValue::Text(v.to_string()),
                        ));
                    }
                }
                "dj_energy" => {
                    tag.retain(|it| !matches!(it.key(), ItemKey::Unknown(k) if k.eq_ignore_ascii_case("DJ_ENERGY")));
                    if let Some(v) = clean_val {
                        tag.push_unchecked(TagItem::new(
                            ItemKey::Unknown("DJ_ENERGY".to_string()),
                            ItemValue::Text(v.to_string()),
                        ));
                    }
                }
                _ => {}
            }
        }
    }

    if let Err(e) = save_tagged_file_atomically_ex(path, &tagged, strip_id3v2_txxx_work) {
        return json_error(&e);
    }

    fingerprint_path_impl(&req.path)
}

#[cfg(target_os = "android")]
fn write_audio_tags_json_impl(_request_json: &str) -> String {
    json_error("write_audio_tags is not enabled in Android slim build")
}

// -----------------------------------------------------------------------------
// C-FFI exports for Windows Desktop (.NET P/Invoke via tonewise_core.dll)
// -----------------------------------------------------------------------------

fn into_c_string(s: String) -> *mut c_char {
    CString::new(s)
        .unwrap_or_else(|_| CString::new("{\"error\":\"interior nul byte\"}").expect("valid json"))
        .into_raw()
}

fn ffi_catch<F: FnOnce() -> String>(f: F) -> *mut c_char {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)) {
        Ok(out) => into_c_string(out),
        Err(payload) => {
            let msg = if let Some(s) = payload.downcast_ref::<&str>() {
                (*s).to_string()
            } else if let Some(s) = payload.downcast_ref::<String>() {
                s.clone()
            } else {
                "unknown panic in tonewise_core".to_string()
            };
            into_c_string(json_error(&format!("native panic caught: {msg}")))
        }
    }
}

unsafe fn read_c_str<'a>(ptr: *const c_char) -> Option<&'a str> {
    if ptr.is_null() {
        return None;
    }
    unsafe { CStr::from_ptr(ptr) }.to_str().ok()
}

#[unsafe(no_mangle)]
pub extern "C" fn tonewise_core_abi_version() -> u32 {
    TONEWISE_CORE_ABI_VERSION
}

/// Frees a UTF-8 string previously returned by `tonewise_*` C-FFI functions.
///
/// # Safety
/// `ptr` must be null or a pointer previously allocated by this library and not yet freed.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        drop(unsafe { CString::from_raw(ptr) });
    }
}

/// # Safety
/// `raw_utf8` must be a valid NUL-terminated UTF-8 string or null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_split_artists_json(raw_utf8: *const c_char) -> *mut c_char {
    let Some(raw) = (unsafe { read_c_str(raw_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| split_artists_json_impl(raw))
}

/// # Safety
/// `scene_json` and `tracks_json` must be valid NUL-terminated UTF-8 strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_evaluate_scene_json(
    scene_json: *const c_char,
    tracks_json: *const c_char,
) -> *mut c_char {
    let (Some(scene), Some(tracks)) =
        (unsafe { read_c_str(scene_json) }, unsafe { read_c_str(tracks_json) })
    else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| evaluate_scene_json_impl(scene, tracks))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_merge_m3u8_json(request_json: *const c_char) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| merge_m3u8_json_impl(req))
}

/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_audio_fingerprint_path(path_utf8: *const c_char) -> *mut c_char {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| fingerprint_path_impl(path))
}

/// # Safety
/// `archive_path_utf8` and `blake3_hex_utf8` must be valid NUL-terminated UTF-8 strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_lookup_waveform_json(
    archive_path_utf8: *const c_char,
    blake3_hex_utf8: *const c_char,
) -> *mut c_char {
    let (Some(archive_path), Some(hex)) = (
        unsafe { read_c_str(archive_path_utf8) },
        unsafe { read_c_str(blake3_hex_utf8) },
    ) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| lookup_waveform_path_impl(archive_path, hex))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_apply_lww_mutations_json(
    request_json: *const c_char,
) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| apply_lww_mutations_json_impl(req))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_merge_sessions_json(request_json: *const c_char) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| merge_sessions_json_impl(req))
}

/// # Safety
/// `path_utf8`, `expected_old_hex_utf8`, and `new_header_ptr` (length `new_header_len`) must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_apply_header_patch_path(
    path_utf8: *const c_char,
    expected_old_hex_utf8: *const c_char,
    new_header_ptr: *const u8,
    new_header_len: usize,
) -> *mut c_char {
    let (Some(path), Some(old_hex)) = (
        unsafe { read_c_str(path_utf8) },
        unsafe { read_c_str(expected_old_hex_utf8) },
    ) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    if new_header_ptr.is_null() && new_header_len > 0 {
        return into_c_string(json_error("null header buffer"));
    }
    if new_header_len > isize::MAX as usize {
        return into_c_string(json_error("header length exceeds isize::MAX"));
    }
    let bytes = if new_header_len == 0 {
        &[][..]
    } else {
        unsafe { std::slice::from_raw_parts(new_header_ptr, new_header_len) }
    };
    ffi_catch(|| apply_header_patch_path_impl(path, old_hex, bytes))
}

/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_analyze_audio_path(path_utf8: *const c_char) -> *mut c_char {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| analyze_audio_path_impl(path))
}

/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_probe_track_path(path_utf8: *const c_char) -> *mut c_char {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| probe_track_path_impl(path))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_write_audio_tags_json(request_json: *const c_char) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| write_audio_tags_json_impl(req))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_resolve_auto_eq_json(
    request_json: *const c_char,
) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| resolve_auto_eq_json_impl(req))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_compose_dsp_json(request_json: *const c_char) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| compose_dsp_json_impl(req))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_classical_dispatch_json(
    request_json: *const c_char,
) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| classical_dispatch_json_impl(req))
}

#[unsafe(no_mangle)]
pub extern "C" fn tonewise_default_auto_eq_catalog_json() -> *mut c_char {
    ffi_catch(default_auto_eq_catalog_json_impl)
}

/// # Safety
/// `scenes_json` and `tracks_json` must be valid NUL-terminated UTF-8 strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_evaluate_scenes_batch_json(
    scenes_json: *const c_char,
    tracks_json: *const c_char,
) -> *mut c_char {
    let (Some(scenes), Some(tracks)) =
        (unsafe { read_c_str(scenes_json) }, unsafe { read_c_str(tracks_json) })
    else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| evaluate_scenes_batch_json_impl(scenes, tracks))
}

/// # Safety
/// `paths_json` must be a valid NUL-terminated UTF-8 JSON array of path strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_probe_tracks_batch_json(paths_json: *const c_char) -> *mut c_char {
    let Some(paths) = (unsafe { read_c_str(paths_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| probe_tracks_batch_json_impl(paths))
}

/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_analyze_audio_5d_fast_path(
    path_utf8: *const c_char,
) -> *mut c_char {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| analyze_audio_5d_fast_path_impl(path))
}

/// # Safety
/// `paths_json` must be a valid NUL-terminated UTF-8 JSON array of path strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_analyze_audio_5d_batch_json(
    paths_json: *const c_char,
) -> *mut c_char {
    let Some(paths) = (unsafe { read_c_str(paths_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| analyze_audio_5d_batch_json_impl(paths))
}

/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_extract_embedded_cover_json(
    path_utf8: *const c_char,
) -> *mut c_char {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| extract_embedded_cover_json_impl(path))
}

/// # Safety
/// `paths_json` must be a valid NUL-terminated UTF-8 JSON array of path strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_read_header_tags_batch_json(
    paths_json: *const c_char,
) -> *mut c_char {
    let Some(paths) = (unsafe { read_c_str(paths_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| read_header_tags_batch_json_impl(paths))
}

/// # Safety
/// `request_json` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_apply_lww_mutations_batch_json(
    request_json: *const c_char,
) -> *mut c_char {
    let Some(req) = (unsafe { read_c_str(request_json) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| apply_lww_mutations_batch_json_impl(req))
}

/// Binary 150-byte waveform lookup avoiding JSON encode/decode overhead.
/// Returns `1` if found (writes 150 bytes into `out_150`), `0` if not found, `-1` on error.
///
/// # Safety
/// `archive_path_utf8` and `blake3_hex_utf8` must be valid NUL-terminated UTF-8 strings.
/// `out_150` must be non-null and point to at least 150 writable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_lookup_waveform_bin(
    archive_path_utf8: *const c_char,
    blake3_hex_utf8: *const c_char,
    out_150: *mut u8,
) -> i32 {
    if out_150.is_null() {
        return -1;
    }
    let (Some(archive_path), Some(hex)) = (
        unsafe { read_c_str(archive_path_utf8) },
        unsafe { read_c_str(blake3_hex_utf8) },
    ) else {
        return -1;
    };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        lookup_waveform_bytes_path_impl(archive_path, hex)
    }));
    match res {
        Ok(Ok(Some(points))) => {
            unsafe {
                std::ptr::copy_nonoverlapping(points.as_ptr(), out_150, WAVEFORM_POINTS);
            }
            1
        }
        Ok(Ok(None)) => 0,
        Ok(Err(_)) | Err(_) => -1,
    }
}

/// Opens an audio file via the streaming Symphonia decoder (desktop only).
/// Returns an opaque decoder pointer, or null on failure.
///
/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 file path.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_decoder_open(
    path_utf8: *const c_char,
    out_sample_rate: *mut u32,
    out_channels: *mut u32,
    out_bits_per_sample: *mut u32,
    out_duration_ms: *mut u64,
) -> *mut std::ffi::c_void {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return std::ptr::null_mut();
    };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        tonewise_dsp_core::SymphoniaStreamDecoder::open(path)
    }));
    match res {
        Ok(Ok(dec)) => {
            unsafe {
                if !out_sample_rate.is_null() {
                    *out_sample_rate = dec.sample_rate();
                }
                if !out_channels.is_null() {
                    *out_channels = dec.channels();
                }
                if !out_bits_per_sample.is_null() {
                    *out_bits_per_sample = dec.bits_per_sample();
                }
                if !out_duration_ms.is_null() {
                    *out_duration_ms = dec.duration_ms();
                }
            }
            Box::into_raw(Box::new(dec)) as *mut std::ffi::c_void
        }
        _ => std::ptr::null_mut(),
    }
}

/// Reads interleaved f32 samples from an open `SymphoniaStreamDecoder`.
/// Returns `> 0` sample count read, `0` on EOF, or `-1` on error.
///
/// # Safety
/// `handle` must come from `tonewise_decoder_open` and not be concurrently mutated or freed.
/// `out_buf` must point to at least `max_samples` writable floats.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_decoder_read_f32(
    handle: *mut std::ffi::c_void,
    out_buf: *mut f32,
    max_samples: usize,
) -> isize {
    if handle.is_null() || out_buf.is_null() || max_samples == 0 {
        return if max_samples == 0 && !handle.is_null() { 0 } else { -1 };
    }
    if !out_buf.is_aligned() || max_samples > (isize::MAX as usize) / std::mem::size_of::<f32>() {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let dec = unsafe { &mut *(handle as *mut tonewise_dsp_core::SymphoniaStreamDecoder) };
        let slice = unsafe { std::slice::from_raw_parts_mut(out_buf, max_samples) };
        dec.read_interleaved_f32(slice)
    }));
    match res {
        Ok(Ok(n)) => n as isize,
        _ => -1,
    }
}

/// Reads interleaved f64 samples from an open `SymphoniaStreamDecoder` (preserves 32-bit PCM precision).
/// Returns `> 0` sample count read, `0` on EOF, or `-1` on error.
///
/// # Safety
/// `handle` must come from `tonewise_decoder_open` and not be concurrently mutated or freed.
/// `out_buf` must be aligned and point to at least `max_samples` writable doubles.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_decoder_read_f64(
    handle: *mut std::ffi::c_void,
    out_buf: *mut f64,
    max_samples: usize,
) -> isize {
    if handle.is_null() || out_buf.is_null() || max_samples == 0 {
        return if max_samples == 0 && !handle.is_null() { 0 } else { -1 };
    }
    if !out_buf.is_aligned() || max_samples > (isize::MAX as usize) / std::mem::size_of::<f64>() {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let dec = unsafe { &mut *(handle as *mut tonewise_dsp_core::SymphoniaStreamDecoder) };
        let slice = unsafe { std::slice::from_raw_parts_mut(out_buf, max_samples) };
        dec.read_interleaved_f64(slice)
    }));
    match res {
        Ok(Ok(n)) => n as isize,
        _ => -1,
    }
}

/// Seeks an open `SymphoniaStreamDecoder` to `target_ms`.
/// Returns `0` on success, `-1` on error.
///
/// # Safety
/// `handle` must come from `tonewise_decoder_open` and not be concurrently mutated or freed.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_decoder_seek_ms(
    handle: *mut std::ffi::c_void,
    target_ms: u64,
    out_actual_ms: *mut u64,
) -> i32 {
    if handle.is_null() {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let dec = unsafe { &mut *(handle as *mut tonewise_dsp_core::SymphoniaStreamDecoder) };
        dec.seek_ms(target_ms)
    }));
    match res {
        Ok(Ok(actual_ms)) => {
            if !out_actual_ms.is_null() {
                unsafe {
                    *out_actual_ms = actual_ms;
                }
            }
            0
        }
        _ => -1,
    }
}

/// Opens a virtual track range (e.g. from a CUE sheet) starting at `start_ms` and stopping at `end_ms`.
/// Pass `has_end == 0` to decode until file EOF.
///
/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_stream_open_range(
    path_utf8: *const c_char,
    start_ms: u64,
    end_ms: u64,
    has_end: i32,
    out_sample_rate: *mut u32,
    out_channels: *mut u32,
    out_bits_per_sample: *mut u32,
    out_duration_ms: *mut u64,
) -> *mut std::ffi::c_void {
    let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
        return std::ptr::null_mut();
    };
    let end_opt = if has_end != 0 { Some(end_ms) } else { None };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        tonewise_dsp_core::SymphoniaStreamDecoder::open_range(path, start_ms, end_opt)
    }));
    match res {
        Ok(Ok(dec)) => {
            unsafe {
                if !out_sample_rate.is_null() {
                    *out_sample_rate = dec.sample_rate();
                }
                if !out_channels.is_null() {
                    *out_channels = dec.channels();
                }
                if !out_bits_per_sample.is_null() {
                    *out_bits_per_sample = dec.bits_per_sample();
                }
                if !out_duration_ms.is_null() {
                    *out_duration_ms = dec.duration_ms();
                }
            }
            Box::into_raw(Box::new(dec)) as *mut std::ffi::c_void
        }
        _ => std::ptr::null_mut(),
    }
}

/// Parses a CUE sheet UTF-8 text into JSON. Caller must free with `tonewise_free_string`.
///
/// # Safety
/// `cue_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_parse_cue_json(cue_utf8: *const c_char) -> *mut c_char {
    let out = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let Some(text) = (unsafe { read_c_str(cue_utf8) }) else {
            return json_error("null cue text");
        };
        let sheet = tonewise_metadata::parse_cue_sheet(&text);
        serde_json::to_string(&sheet).unwrap_or_else(|e| json_error(&e.to_string()))
    }))
    .unwrap_or_else(|_| json_error("panic in tonewise_parse_cue_json"));
    into_c_string(out)
}

/// Probes a Scarlet Book SACD ISO file and returns metadata JSON. Caller must free with `tonewise_free_string`.
///
/// # Safety
/// `path_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_probe_sacd_iso_json(path_utf8: *const c_char) -> *mut c_char {
    let out = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let Some(path) = (unsafe { read_c_str(path_utf8) }) else {
            return json_error("null path");
        };
        match File::open(&path) {
            Ok(mut f) => match tonewise_metadata::parse_sacd_iso(&mut f) {
                Ok(info) => serde_json::to_string(&info).unwrap_or_else(|e| json_error(&e.to_string())),
                Err(e) => json_error(&e),
            },
            Err(e) => json_error(&format!("open failed: {e}")),
        }
    }))
    .unwrap_or_else(|_| json_error("panic in tonewise_probe_sacd_iso_json"));
    into_c_string(out)
}

/// Closes and frees a `SymphoniaStreamDecoder` opened by `tonewise_decoder_open`.
///
/// # Safety
/// `handle` must be either null or a valid pointer returned by `tonewise_decoder_open` not freed yet.
#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_decoder_close(handle: *mut std::ffi::c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(
                handle as *mut tonewise_dsp_core::SymphoniaStreamDecoder,
            ));
        }));
    }
}

// -----------------------------------------------------------------------------
// Unified Real-Time 64-bit DSP C-FFI (Zero-Allocation f64 Hot Path)
// -----------------------------------------------------------------------------

#[repr(C)]
#[derive(Clone, Copy)]
pub struct TonewiseBiquadBandC {
    pub kind: u8,
    pub channel: u8,
    pub enabled: u8,
    pub _pad: u8,
    pub freq_hz: f64,
    pub gain_db: f64,
    pub q: f64,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct TonewiseDspConfigC {
    pub enabled: u8,
    pub external_bridge_mode: u8,
    pub gain_matched_bypass: u8,
    pub crossfeed_enabled: u8,
    pub crossfeed_model: u8,
    pub invert_left_phase: u8,
    pub invert_right_phase: u8,
    pub mono_fold: u8,
    pub night_drc_strength: u8,
    pub limiter_enabled: u8,
    pub _pad: [u8; 6],
    pub preamp_db: f64,
    pub headroom_db: f64,
    pub crossfeed_cutoff_hz: f64,
    pub crossfeed_feed_db: f64,
    pub crossfeed_delay_ms: f64,
    pub balance_db: f64,
    pub limiter_ceiling_db: f64,
    pub precomputed_max_boost_db: f64,
    pub precomputed_rms_shift_db: f64,
}

fn filter_kind_from_u8(v: u8) -> FilterKind {
    match v {
        1 => FilterKind::LowShelf,
        2 => FilterKind::HighShelf,
        3 => FilterKind::LowPass,
        4 => FilterKind::HighPass,
        5 => FilterKind::Notch,
        _ => FilterKind::Peaking,
    }
}

fn channel_scope_from_u8(v: u8) -> ChannelScope {
    match v {
        1 => ChannelScope::Left,
        2 => ChannelScope::Right,
        _ => ChannelScope::All,
    }
}

/// Parses an EqualizerAPO text profile into canonical JSON `DspProfile`.
///
/// # Safety
/// `apo_utf8` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_parse_apo_json(apo_utf8: *const c_char) -> *mut c_char {
    let Some(raw) = (unsafe { read_c_str(apo_utf8) }) else {
        return into_c_string(json_error("null or invalid utf-8 input"));
    };
    ffi_catch(|| parse_apo_json_impl(raw))
}

#[unsafe(no_mangle)]
pub extern "C" fn tonewise_dsp_create(sample_rate_hz: u32, channels: u32) -> *mut c_void {
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        Box::into_raw(Box::new(TonewiseRtDspEngine::new(sample_rate_hz, channels))) as *mut c_void
    }));
    res.unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `handle` must be null or a pointer returned by `tonewise_dsp_create`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_destroy(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(handle as *mut TonewiseRtDspEngine));
        }));
    }
}

/// # Safety
/// `handle` must be a valid non-null pointer from `tonewise_dsp_create`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_reset(handle: *mut c_void) {
    if handle.is_null() {
        return;
    }
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        engine.reset_state();
    }));
}

/// # Safety
/// `handle` and `cfg` must be valid pointers; `bands` must point to `band_count` items when `band_count > 0`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_configure(
    handle: *mut c_void,
    cfg: *const TonewiseDspConfigC,
    bands: *const TonewiseBiquadBandC,
    band_count: usize,
) -> i32 {
    if handle.is_null() || cfg.is_null() || (band_count > 0 && bands.is_null()) {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let c = unsafe { &*cfg };
        let count = band_count.min(tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS);
        let band_slice = if count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(bands, count) }
        };
        let mut rt_cfg = RtDspConfig {
            enabled: c.enabled != 0,
            external_bridge_mode: c.external_bridge_mode != 0,
            gain_matched_bypass: c.gain_matched_bypass != 0,
            preamp_db: c.preamp_db,
            headroom_db: c.headroom_db,
            crossfeed_enabled: c.crossfeed_enabled != 0,
            crossfeed_model: CrossfeedModel::from_u8(c.crossfeed_model),
            crossfeed_cutoff_hz: c.crossfeed_cutoff_hz,
            crossfeed_feed_db: c.crossfeed_feed_db,
            crossfeed_delay_ms: c.crossfeed_delay_ms,
            balance_db: c.balance_db,
            invert_left_phase: c.invert_left_phase != 0,
            invert_right_phase: c.invert_right_phase != 0,
            mono_fold: c.mono_fold != 0,
            night_drc_strength: c.night_drc_strength,
            limiter_enabled: c.limiter_enabled != 0,
            limiter_ceiling_db: c.limiter_ceiling_db,
            precomputed_max_boost_db: c.precomputed_max_boost_db,
            precomputed_rms_shift_db: c.precomputed_rms_shift_db,
            ..RtDspConfig::default()
        };
        for (i, b) in band_slice.iter().enumerate() {
            rt_cfg.bands[i] = RtBiquadBand {
                kind: filter_kind_from_u8(b.kind),
                channel: channel_scope_from_u8(b.channel),
                enabled: b.enabled != 0,
                freq_hz: b.freq_hz,
                gain_db: b.gain_db,
                q: b.q,
            };
        }
        rt_cfg.band_count = count;
        engine.configure(rt_cfg);
        0
    }));
    res.unwrap_or(-1)
}

/// # Safety
/// `interleaved` must be aligned and contain at least `frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_process_full_f64(
    handle: *mut c_void,
    interleaved: *mut f64,
    frames: usize,
    replay_gain_db: f64,
) -> i32 {
    if handle.is_null() || (frames > 0 && (interleaved.is_null() || !interleaved.is_aligned())) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(interleaved, total) };
        engine.process_full_f64(slice, frames, replay_gain_db);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `interleaved` must be aligned and contain at least `frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_process_biquad_f64(
    handle: *mut c_void,
    interleaved: *mut f64,
    frames: usize,
) -> i32 {
    if handle.is_null() || (frames > 0 && (interleaved.is_null() || !interleaved.is_aligned())) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(interleaved, total) };
        engine.process_biquad_f64(slice, frames);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `interleaved` must be aligned and contain at least `frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_process_crossfeed_f64(
    handle: *mut c_void,
    interleaved: *mut f64,
    frames: usize,
    active: u8,
) -> i32 {
    if handle.is_null() || (frames > 0 && (interleaved.is_null() || !interleaved.is_aligned())) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(interleaved, total) };
        engine.process_crossfeed_f64(slice, frames, active != 0);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `interleaved` must be aligned and contain at least `frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_process_night_drc_f64(
    handle: *mut c_void,
    interleaved: *mut f64,
    frames: usize,
    active: u8,
) -> i32 {
    if handle.is_null() || (frames > 0 && (interleaved.is_null() || !interleaved.is_aligned())) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(interleaved, total) };
        engine.process_night_drc_f64(slice, frames, active != 0);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `interleaved` must be aligned and contain at least `frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_process_limiter_f64(
    handle: *mut c_void,
    interleaved: *mut f64,
    frames: usize,
    run_limiter: u8,
) -> i32 {
    if handle.is_null() || (frames > 0 && (interleaved.is_null() || !interleaved.is_aligned())) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(interleaved, total) };
        engine.process_limiter_f64(slice, frames, run_limiter != 0);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `out_buf` must be aligned and contain at least `max_frames * engine.channels()` writable `f64` values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_drain_limiter_f64(
    handle: *mut c_void,
    out_buf: *mut f64,
    max_frames: usize,
) -> isize {
    if handle.is_null() || (max_frames > 0 && (out_buf.is_null() || !out_buf.is_aligned())) {
        return -1;
    }
    if max_frames == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        let total = max_frames.saturating_mul(engine.channels());
        if total > (isize::MAX as usize) / std::mem::size_of::<f64>() {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(out_buf, total) };
        engine.drain_limiter_f64(slice, max_frames) as isize
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `handle` must be valid. Output pointers may be null if not needed.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_get_telemetry(
    handle: *mut c_void,
    out_peak_tp_db: *mut f64,
    out_gr_db: *mut f64,
    out_clip_count: *mut u64,
    reset_peak: u8,
) -> i32 {
    if handle.is_null() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &*(handle as *const TonewiseRtDspEngine) };
        let snap = engine.read_telemetry(reset_peak != 0);
        unsafe {
            if !out_peak_tp_db.is_null() {
                *out_peak_tp_db = snap.peak_true_peak_db;
            }
            if !out_gr_db.is_null() {
                *out_gr_db = snap.limiter_gr_db;
            }
            if !out_clip_count.is_null() {
                *out_clip_count = snap.true_peak_clip_count;
            }
        }
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_reset_clip_count(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let engine = unsafe { &*(handle as *const TonewiseRtDspEngine) };
            engine.reset_clip_count();
        }));
    }
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_is_settling(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &*(handle as *const TonewiseRtDspEngine) };
        if engine.is_settling() { 1 } else { 0 }
    }))
    .unwrap_or(0)
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_mark_processed(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let engine = unsafe { &*(handle as *const TonewiseRtDspEngine) };
            engine.mark_processed();
        }));
    }
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_set_iso226(
    handle: *mut c_void,
    enabled: i32,
    ref_spl_db: f64,
    volume_atten_db: f64,
) -> i32 {
    if handle.is_null() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        engine.set_iso226(enabled != 0, ref_spl_db, volume_atten_db);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `handle`, `left_ir` (if `left_len > 0`), and `right_ir` (if `right_len > 0`) must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_load_fir_ir(
    handle: *mut c_void,
    left_ir: *const f64,
    left_len: usize,
    right_ir: *const f64,
    right_len: usize,
    ir_sample_rate_hz: u32,
    dry_wet_mix: f64,
) -> i32 {
    if handle.is_null() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let max_taps = tonewise_dsp_core::MAX_FIR_TAPS;
        let max_f64_len = (isize::MAX as usize) / std::mem::size_of::<f64>();
        let l = if !left_ir.is_null() && left_len > 0 {
            if left_len > max_taps || left_len > max_f64_len || !left_ir.is_aligned() {
                return -1;
            }
            unsafe { std::slice::from_raw_parts(left_ir, left_len) }
        } else {
            &[]
        };
        let r = if !right_ir.is_null() && right_len > 0 {
            if right_len > max_taps || right_len > max_f64_len || !right_ir.is_aligned() {
                return -1;
            }
            unsafe { std::slice::from_raw_parts(right_ir, right_len) }
        } else {
            &[]
        };
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        engine.load_fir_ir(l, r, ir_sample_rate_hz, dry_wet_mix);
        0
    }))
    .unwrap_or(-1)
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_clear_fir_ir(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
            engine.clear_fir_ir();
        }));
    }
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_set_fir_mix(handle: *mut c_void, dry_wet_mix: f64) -> i32 {
    if handle.is_null() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as *mut TonewiseRtDspEngine) };
        engine.set_fir_mix(dry_wet_mix);
        0
    }))
    .unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "C" fn tonewise_resampler_create(
    in_rate_hz: u32,
    out_rate_hz: u32,
    channels: u32,
    phase_mode: u8,
) -> *mut c_void {
    if in_rate_hz == 0 || out_rate_hz == 0 || channels == 0 {
        return std::ptr::null_mut();
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let resampler = RustHighPrecisionResampler::new(
            in_rate_hz,
            out_rate_hz,
            channels as usize,
            ResamplerPhaseMode::from_u8(phase_mode),
        );
        Box::into_raw(Box::new(resampler)) as *mut c_void
    }))
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `handle` must be null or returned by `tonewise_resampler_create`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_resampler_destroy(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(handle as *mut RustHighPrecisionResampler));
        }));
    }
}

/// # Safety
/// `handle` must be valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_resampler_reset(handle: *mut c_void) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let r = unsafe { &mut *(handle as *mut RustHighPrecisionResampler) };
            r.reset();
        }));
    }
}

/// # Safety
/// `handle`, `in_buf`, and `out_buf` must be valid and properly sized.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_resampler_process_f64(
    handle: *mut c_void,
    in_buf: *const f64,
    in_frames: usize,
    out_buf: *mut f64,
    out_max_frames: usize,
) -> usize {
    if handle.is_null()
        || in_buf.is_null()
        || out_buf.is_null()
        || in_frames == 0
        || out_max_frames == 0
        || !in_buf.is_aligned()
        || !out_buf.is_aligned()
    {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let r = unsafe { &mut *(handle as *mut RustHighPrecisionResampler) };
        let ch = r.channels();
        let max_f64_len = (isize::MAX as usize) / std::mem::size_of::<f64>();
        let Some(in_samples) = in_frames.checked_mul(ch) else {
            return 0;
        };
        let Some(out_samples) = out_max_frames.checked_mul(ch) else {
            return 0;
        };
        if in_samples > max_f64_len || out_samples > max_f64_len {
            return 0;
        }
        let inp = unsafe { std::slice::from_raw_parts(in_buf, in_samples) };
        let out = unsafe { std::slice::from_raw_parts_mut(out_buf, out_samples) };
        r.process_interleaved(inp, in_frames, out)
    }))
    .unwrap_or(0)
}

/// # Safety
/// `handle` and `out_buf` must be valid and properly sized.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_resampler_flush_f64(
    handle: *mut c_void,
    out_buf: *mut f64,
    out_max_frames: usize,
) -> usize {
    if handle.is_null() || out_buf.is_null() || out_max_frames == 0 || !out_buf.is_aligned() {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let r = unsafe { &mut *(handle as *mut RustHighPrecisionResampler) };
        let ch = r.channels();
        let max_f64_len = (isize::MAX as usize) / std::mem::size_of::<f64>();
        let Some(out_samples) = out_max_frames.checked_mul(ch) else {
            return 0;
        };
        if out_samples > max_f64_len {
            return 0;
        }
        let out = unsafe { std::slice::from_raw_parts_mut(out_buf, out_samples) };
        r.flush(out)
    }))
    .unwrap_or(0)
}

/// # Safety
/// `bands` must point to `band_count` items when `band_count > 0`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_dsp_compute_preamp_and_rms(
    bands: *const TonewiseBiquadBandC,
    band_count: usize,
    preamp_db: f64,
    sample_rate_hz: f64,
    out_max_boost_db: *mut f64,
    out_rms_shift_db: *mut f64,
) -> i32 {
    if band_count > 0 && bands.is_null() {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let count = band_count.min(tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS);
        let slice = if count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(bands, count) }
        };
        let rt_bands: Vec<RtBiquadBand> = slice
            .iter()
            .map(|b| RtBiquadBand {
                kind: filter_kind_from_u8(b.kind),
                channel: channel_scope_from_u8(b.channel),
                enabled: b.enabled != 0,
                freq_hz: b.freq_hz,
                gain_db: b.gain_db,
                q: b.q,
            })
            .collect();
        let (boost, shift) =
            compute_effective_preamp_and_rms_shift(&rt_bands, preamp_db, sample_rate_hz);
        unsafe {
            if !out_max_boost_db.is_null() {
                *out_max_boost_db = boost;
            }
            if !out_rms_shift_db.is_null() {
                *out_rms_shift_db = shift;
            }
        }
        0
    }));
    res.unwrap_or(-1)
}

// -----------------------------------------------------------------------------
// JNI exports for Android (:musikr -> org.oxycblt.musikr.core.TonewiseCoreJNI)
// -----------------------------------------------------------------------------

fn format_panic_payload(payload: Box<dyn std::any::Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_string()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "unknown panic in tonewise_core".to_string()
    }
}

fn jni_catch<F: FnOnce() -> String>(f: F) -> String {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)) {
        Ok(out) => out,
        Err(payload) => json_error(&format!("native panic caught: {}", format_panic_payload(payload))),
    }
}

fn clear_pending_jni_exception(env: &mut JNIEnv) -> bool {
    if env.exception_check().unwrap_or(false) {
        let _ = env.exception_clear();
        true
    } else {
        false
    }
}

pub(crate) fn jstring_to_rust(env: &mut JNIEnv, input: &JString) -> Result<String, String> {
    if clear_pending_jni_exception(env) {
        return Err("jni pending exception cleared".to_string());
    }
    if input.is_null() {
        return Err("null jstring".to_string());
    }
    match env.get_string(input) {
        Ok(s) => Ok(s.into()),
        Err(e) => {
            clear_pending_jni_exception(env);
            Err(format!("jni get_string failed: {e}"))
        }
    }
}

fn jbytes_to_rust(env: &mut JNIEnv, input: &JByteArray) -> Result<Vec<u8>, String> {
    if clear_pending_jni_exception(env) {
        return Err("jni pending exception cleared".to_string());
    }
    if input.is_null() {
        return Err("null jbyteArray".to_string());
    }
    match env.convert_byte_array(input) {
        Ok(b) => Ok(b),
        Err(e) => {
            clear_pending_jni_exception(env);
            Err(format!("convert byte array failed: {e}"))
        }
    }
}

pub(crate) fn rust_to_jstring(env: &mut JNIEnv, value: &str) -> jstring {
    clear_pending_jni_exception(env);
    match env.new_string(value) {
        Ok(s) => s.into_raw(),
        Err(_) => {
            clear_pending_jni_exception(env);
            env.new_string("{\"error\":\"jni new_string failed\"}")
                .map(|s| s.into_raw())
                .unwrap_or(std::ptr::null_mut())
        }
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAbiVersion(
    _env: JNIEnv,
    _cls: JClass,
) -> jint {
    TONEWISE_CORE_ABI_VERSION as jint
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeClassicalDispatchJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| classical_dispatch_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeSplitArtistsJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    raw: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &raw) {
        Ok(s) => jni_catch(|| split_artists_json_impl(&s)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeEvaluateSceneJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    scene_json: JString<'local>,
    tracks_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &scene_json) {
        Ok(s) => match jstring_to_rust(&mut env, &tracks_json) {
            Ok(t) => jni_catch(|| evaluate_scene_json_impl(&s, &t)),
            Err(e) => json_error(&e),
        },
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeMergeM3u8Json<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| merge_m3u8_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAudioFingerprintFd(
    mut env: JNIEnv,
    _cls: JClass,
    fd: jint,
) -> jstring {
    let out = jni_catch(|| fingerprint_fd_impl(fd));
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAudioFingerprintPath<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    path: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &path) {
        Ok(p) => jni_catch(|| fingerprint_path_impl(&p)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeLookupWaveformPath<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    archive_path: JString<'local>,
    blake3_hex: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &archive_path) {
        Ok(p) => match jstring_to_rust(&mut env, &blake3_hex) {
            Ok(h) => jni_catch(|| lookup_waveform_path_impl(&p, &h)),
            Err(e) => json_error(&e),
        },
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeLookupWaveformFd<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    fd: jint,
    blake3_hex: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &blake3_hex) {
        Ok(h) => jni_catch(|| lookup_waveform_fd_impl(fd, &h)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeApplyLwwMutationsJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| apply_lww_mutations_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeMergeSessionsJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| merge_sessions_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeApplyHeaderPatchFd<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    fd: jint,
    expected_old_hex: JString<'local>,
    new_header: JByteArray<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &expected_old_hex) {
        Ok(hex) => match jbytes_to_rust(&mut env, &new_header) {
            Ok(bytes) => jni_catch(|| apply_header_patch_fd_impl(fd, &hex, &bytes)),
            Err(e) => json_error(&e),
        },
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeApplyHeaderPatchPath<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    path: JString<'local>,
    expected_old_hex: JString<'local>,
    new_header: JByteArray<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &path) {
        Ok(p) => match jstring_to_rust(&mut env, &expected_old_hex) {
            Ok(hex) => match jbytes_to_rust(&mut env, &new_header) {
                Ok(bytes) => jni_catch(|| apply_header_patch_path_impl(&p, &hex, &bytes)),
                Err(e) => json_error(&e),
            },
            Err(e) => json_error(&e),
        },
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResolveAutoEqJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| resolve_auto_eq_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeComposeDspJson<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| compose_dsp_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDefaultAutoEqCatalogJson(
    mut env: JNIEnv,
    _cls: JClass,
) -> jstring {
    let out = jni_catch(default_auto_eq_catalog_json_impl);
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeEvaluateScenesBatchJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    scenes_json: JString<'local>,
    tracks_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &scenes_json) {
        Ok(s) => match jstring_to_rust(&mut env, &tracks_json) {
            Ok(t) => jni_catch(|| evaluate_scenes_batch_json_impl(&s, &t)),
            Err(e) => json_error(&e),
        },
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeApplyLwwMutationsBatchJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    request_json: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &request_json) {
        Ok(r) => jni_catch(|| apply_lww_mutations_batch_json_impl(&r)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeLookupWaveformBytes<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    archive_path: JString<'local>,
    blake3_hex: JString<'local>,
) -> jbyteArray {
    let Ok(p) = jstring_to_rust(&mut env, &archive_path) else {
        return std::ptr::null_mut();
    };
    let Ok(h) = jstring_to_rust(&mut env, &blake3_hex) else {
        return std::ptr::null_mut();
    };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        lookup_waveform_bytes_path_impl(&p, &h)
    }));
    match res {
        Ok(Ok(Some(points))) => {
            let signed: &[i8] = unsafe {
                std::slice::from_raw_parts(points.as_ptr() as *const i8, WAVEFORM_POINTS)
            };
            if let Ok(arr) = env.new_byte_array(WAVEFORM_POINTS as i32)
                && env.set_byte_array_region(&arr, 0, signed).is_ok()
            {
                return arr.into_raw();
            }
            clear_pending_jni_exception(&mut env);
        }
        Ok(Ok(None)) => {
            // Distinct empty array signals "cleanly not found" so Kotlin avoids redundant JSON fallback.
            if let Ok(arr) = env.new_byte_array(0) {
                return arr.into_raw();
            }
            clear_pending_jni_exception(&mut env);
        }
        _ => {}
    }
    std::ptr::null_mut()
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeLookupWaveformFdBytes<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    fd: jint,
    blake3_hex: JString<'local>,
) -> jbyteArray {
    let Ok(h) = jstring_to_rust(&mut env, &blake3_hex) else {
        return std::ptr::null_mut();
    };
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        lookup_waveform_bytes_fd_impl(fd, &h)
    }));
    match res {
        Ok(Ok(Some(points))) => {
            let signed: &[i8] = unsafe {
                std::slice::from_raw_parts(points.as_ptr() as *const i8, WAVEFORM_POINTS)
            };
            if let Ok(arr) = env.new_byte_array(WAVEFORM_POINTS as i32)
                && env.set_byte_array_region(&arr, 0, signed).is_ok()
            {
                return arr.into_raw();
            }
            clear_pending_jni_exception(&mut env);
        }
        Ok(Ok(None)) => {
            if let Ok(arr) = env.new_byte_array(0) {
                return arr.into_raw();
            }
            clear_pending_jni_exception(&mut env);
        }
        _ => {}
    }
    std::ptr::null_mut()
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeParseApoJson<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    raw_apo: JString<'local>,
) -> jstring {
    let out = match jstring_to_rust(&mut env, &raw_apo) {
        Ok(s) => jni_catch(|| parse_apo_json_impl(&s)),
        Err(e) => json_error(&e),
    };
    rust_to_jstring(&mut env, &out)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspCreate(
    _env: JNIEnv,
    _cls: JClass,
    sample_rate: jint,
    channels: jint,
) -> jlong {
    if sample_rate <= 0 || channels <= 0 {
        return 0;
    }
    let ptr = tonewise_dsp_create(sample_rate as u32, channels as u32);
    ptr as usize as jlong
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspDestroy(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        unsafe { tonewise_dsp_destroy(handle as usize as *mut c_void) };
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspReset(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        unsafe { tonewise_dsp_reset(handle as usize as *mut c_void) };
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspConfigure<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    flags: jint,
    crossfeed_model: jint,
    night_drc_strength: jint,
    scalars: JDoubleArray<'local>,
    band_types: JIntArray<'local>,
    band_channels: JIntArray<'local>,
    band_enabled: JBooleanArray<'local>,
    band_freqs: JDoubleArray<'local>,
    band_gains: JDoubleArray<'local>,
    band_qs: JDoubleArray<'local>,
) -> jint {
    if handle == 0 {
        return -1;
    }
    let mut scalar_buf = [0.0f64; 9];
    if env.get_double_array_region(&scalars, 0, &mut scalar_buf).is_err() {
        clear_pending_jni_exception(&mut env);
        return -1;
    }
    let raw_len = match env.get_array_length(&band_types) {
        Ok(n) => n.max(0) as usize,
        Err(_) => {
            clear_pending_jni_exception(&mut env);
            return -1;
        }
    };
    let len_ch = env.get_array_length(&band_channels).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let len_en = env.get_array_length(&band_enabled).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let len_fr = env.get_array_length(&band_freqs).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let len_ga = env.get_array_length(&band_gains).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let len_qs = env.get_array_length(&band_qs).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let count = raw_len
        .min(len_ch)
        .min(len_en)
        .min(len_fr)
        .min(len_ga)
        .min(len_qs)
        .min(tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS);

    let mut types_buf = [0i32; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];
    let mut chans_buf = [0i32; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];
    let mut en_buf = [0u8; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];
    let mut freq_buf = [0.0f64; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];
    let mut gain_buf = [0.0f64; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];
    let mut q_buf = [0.0f64; tonewise_dsp_core::rt_engine::RT_MAX_BIQUADS];

    if count > 0 {
        if env.get_int_array_region(&band_types, 0, &mut types_buf[..count]).is_err()
            || env.get_int_array_region(&band_channels, 0, &mut chans_buf[..count]).is_err()
            || env.get_boolean_array_region(&band_enabled, 0, &mut en_buf[..count]).is_err()
            || env.get_double_array_region(&band_freqs, 0, &mut freq_buf[..count]).is_err()
            || env.get_double_array_region(&band_gains, 0, &mut gain_buf[..count]).is_err()
            || env.get_double_array_region(&band_qs, 0, &mut q_buf[..count]).is_err()
        {
            clear_pending_jni_exception(&mut env);
            return -1;
        }
    }

    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as usize as *mut TonewiseRtDspEngine) };
        let mut rt_cfg = RtDspConfig {
            enabled: (flags & (1 << 0)) != 0,
            external_bridge_mode: (flags & (1 << 1)) != 0,
            gain_matched_bypass: (flags & (1 << 2)) != 0,
            crossfeed_enabled: (flags & (1 << 3)) != 0,
            invert_left_phase: (flags & (1 << 4)) != 0,
            invert_right_phase: (flags & (1 << 5)) != 0,
            mono_fold: (flags & (1 << 6)) != 0,
            limiter_enabled: (flags & (1 << 7)) != 0,
            crossfeed_model: CrossfeedModel::from_u8(crossfeed_model.clamp(0, 3) as u8),
            night_drc_strength: night_drc_strength.clamp(0, 3) as u8,
            preamp_db: scalar_buf[0],
            headroom_db: scalar_buf[1],
            crossfeed_cutoff_hz: scalar_buf[2],
            crossfeed_feed_db: scalar_buf[3],
            crossfeed_delay_ms: scalar_buf[4],
            balance_db: scalar_buf[5],
            limiter_ceiling_db: scalar_buf[6],
            precomputed_max_boost_db: scalar_buf[7],
            precomputed_rms_shift_db: scalar_buf[8],
            ..RtDspConfig::default()
        };
        for i in 0..count {
            rt_cfg.bands[i] = RtBiquadBand {
                kind: filter_kind_from_u8(types_buf[i].clamp(0, 5) as u8),
                channel: channel_scope_from_u8(chans_buf[i].clamp(0, 2) as u8),
                enabled: en_buf[i] != 0,
                freq_hz: freq_buf[i],
                gain_db: gain_buf[i],
                q: q_buf[i],
            };
        }
        rt_cfg.band_count = count;
        engine.configure(rt_cfg);
        0
    }));
    res.unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspProcessFullDirect<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    direct_buf: JByteBuffer<'local>,
    frames: jint,
    replay_gain_db: jdouble,
) -> jint {
    if handle == 0 || frames <= 0 {
        return if handle != 0 && frames == 0 { 0 } else { -1 };
    }
    let Ok(ptr) = env.get_direct_buffer_address(&direct_buf) else {
        return -1;
    };
    let Ok(cap_bytes) = env.get_direct_buffer_capacity(&direct_buf) else {
        return -1;
    };
    if ptr.is_null() || !(ptr as *const f64).is_aligned() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as usize as *mut TonewiseRtDspEngine) };
        let samples = (frames as usize).saturating_mul(engine.channels());
        let needed_bytes = samples.saturating_mul(std::mem::size_of::<f64>());
        if needed_bytes > cap_bytes {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(ptr as *mut f64, samples) };
        engine.process_full_f64(slice, frames as usize, replay_gain_db);
        0
    }))
    .unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspDrainLimiterDirect<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    direct_buf: JByteBuffer<'local>,
    max_frames: jint,
) -> jint {
    if handle == 0 || max_frames <= 0 {
        return 0;
    }
    let Ok(ptr) = env.get_direct_buffer_address(&direct_buf) else {
        return -1;
    };
    let Ok(cap_bytes) = env.get_direct_buffer_capacity(&direct_buf) else {
        return -1;
    };
    if ptr.is_null() || !(ptr as *const f64).is_aligned() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &mut *(handle as usize as *mut TonewiseRtDspEngine) };
        let samples = (max_frames as usize).saturating_mul(engine.channels());
        let needed_bytes = samples.saturating_mul(std::mem::size_of::<f64>());
        if needed_bytes > cap_bytes {
            return -1;
        }
        let slice = unsafe { std::slice::from_raw_parts_mut(ptr as *mut f64, samples) };
        engine.drain_limiter_f64(slice, max_frames as usize) as jint
    }))
    .unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspGetTelemetry<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    out_doubles: JDoubleArray<'local>,
    out_longs: JLongArray<'local>,
    reset_peak: jboolean,
) -> jint {
    if handle == 0 {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &*(handle as usize as *const TonewiseRtDspEngine) };
        let snap = engine.read_telemetry(reset_peak != 0);
        let doubles = [snap.peak_true_peak_db, snap.limiter_gr_db];
        let longs = [snap.true_peak_clip_count as jlong];
        if env.set_double_array_region(&out_doubles, 0, &doubles).is_err() {
            clear_pending_jni_exception(&mut env);
            return -1;
        }
        if env.set_long_array_region(&out_longs, 0, &longs).is_err() {
            clear_pending_jni_exception(&mut env);
            return -1;
        }
        0
    }));
    res.unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspResetClipCount(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let engine = unsafe { &*(handle as usize as *const TonewiseRtDspEngine) };
            engine.reset_clip_count();
        }));
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspIsSettling(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) -> jboolean {
    if handle == 0 {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let engine = unsafe { &*(handle as usize as *const TonewiseRtDspEngine) };
        if engine.is_settling() { 1 } else { 0 }
    }))
    .unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspSetIso226(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    enabled: jboolean,
    ref_spl_db: jdouble,
    volume_atten_db: jdouble,
) -> jint {
    if handle == 0 {
        return -1;
    }
    unsafe {
        tonewise_dsp_set_iso226(
            handle as usize as *mut c_void,
            if enabled != 0 { 1 } else { 0 },
            ref_spl_db,
            volume_atten_db,
        )
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspLoadFirIr<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    left_ir: JDoubleArray<'local>,
    right_ir: JDoubleArray<'local>,
    ir_sample_rate_hz: jint,
    dry_wet_mix: jdouble,
) -> jint {
    if handle == 0 {
        return -1;
    }
    let l_len = env.get_array_length(&left_ir).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let r_len = env.get_array_length(&right_ir).unwrap_or_else(|_| { clear_pending_jni_exception(&mut env); 0 }).max(0) as usize;
    let max_taps = tonewise_dsp_core::MAX_FIR_TAPS;
    let l_take = l_len.min(max_taps);
    let r_take = r_len.min(max_taps);
    let mut l_vec = vec![0.0f64; l_take];
    let mut r_vec = vec![0.0f64; r_take];
    if l_take > 0 && env.get_double_array_region(&left_ir, 0, &mut l_vec).is_err() {
        clear_pending_jni_exception(&mut env);
        return -1;
    }
    if r_take > 0 && env.get_double_array_region(&right_ir, 0, &mut r_vec).is_err() {
        clear_pending_jni_exception(&mut env);
        return -1;
    }
    unsafe {
        tonewise_dsp_load_fir_ir(
            handle as usize as *mut c_void,
            l_vec.as_ptr(),
            l_vec.len(),
            r_vec.as_ptr(),
            r_vec.len(),
            ir_sample_rate_hz.max(0) as u32,
            dry_wet_mix,
        )
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspClearFirIr(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        unsafe { tonewise_dsp_clear_fir_ir(handle as usize as *mut c_void) };
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeDspSetFirMix(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    dry_wet_mix: jdouble,
) -> jint {
    if handle == 0 {
        return -1;
    }
    unsafe { tonewise_dsp_set_fir_mix(handle as usize as *mut c_void, dry_wet_mix) }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResamplerCreate(
    _env: JNIEnv,
    _cls: JClass,
    in_rate: jint,
    out_rate: jint,
    channels: jint,
    phase_mode: jint,
) -> jlong {
    if in_rate <= 0 || out_rate <= 0 || channels <= 0 {
        return 0;
    }
    tonewise_resampler_create(
        in_rate as u32,
        out_rate as u32,
        channels as u32,
        phase_mode.clamp(0, 2) as u8,
    ) as usize as jlong
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResamplerDestroy(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        unsafe { tonewise_resampler_destroy(handle as usize as *mut c_void) };
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResamplerReset(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        unsafe { tonewise_resampler_reset(handle as usize as *mut c_void) };
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResamplerProcessDirect<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    in_direct: JByteBuffer<'local>,
    in_frames: jint,
    out_direct: JByteBuffer<'local>,
    out_max_frames: jint,
) -> jint {
    if handle == 0 || in_frames <= 0 || out_max_frames <= 0 {
        return 0;
    }
    let (Ok(in_ptr), Ok(in_cap), Ok(out_ptr), Ok(out_cap)) = (
        env.get_direct_buffer_address(&in_direct),
        env.get_direct_buffer_capacity(&in_direct),
        env.get_direct_buffer_address(&out_direct),
        env.get_direct_buffer_capacity(&out_direct),
    ) else {
        return -1;
    };
    if in_ptr.is_null()
        || out_ptr.is_null()
        || !(in_ptr as *const f64).is_aligned()
        || !(out_ptr as *mut f64).is_aligned()
    {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let r = unsafe { &mut *(handle as usize as *mut RustHighPrecisionResampler) };
        let ch = r.channels();
        let in_samples = (in_frames as usize).saturating_mul(ch);
        let out_samples = (out_max_frames as usize).saturating_mul(ch);
        if in_samples.saturating_mul(8) > in_cap || out_samples.saturating_mul(8) > out_cap {
            return -1;
        }
        let inp = unsafe { std::slice::from_raw_parts(in_ptr as *const f64, in_samples) };
        let out = unsafe { std::slice::from_raw_parts_mut(out_ptr as *mut f64, out_samples) };
        r.process_interleaved(inp, in_frames as usize, out) as jint
    }))
    .unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeResamplerFlushDirect<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    out_direct: JByteBuffer<'local>,
    out_max_frames: jint,
) -> jint {
    if handle == 0 || out_max_frames <= 0 {
        return 0;
    }
    let (Ok(out_ptr), Ok(out_cap)) = (
        env.get_direct_buffer_address(&out_direct),
        env.get_direct_buffer_capacity(&out_direct),
    ) else {
        return -1;
    };
    if out_ptr.is_null() || !(out_ptr as *mut f64).is_aligned() {
        return -1;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let r = unsafe { &mut *(handle as usize as *mut RustHighPrecisionResampler) };
        let ch = r.channels();
        let out_samples = (out_max_frames as usize).saturating_mul(ch);
        if out_samples.saturating_mul(8) > out_cap {
            return -1;
        }
        let out = unsafe { std::slice::from_raw_parts_mut(out_ptr as *mut f64, out_samples) };
        r.flush(out) as jint
    }))
    .unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeUac2Open(
    _env: JNIEnv,
    _cls: JClass,
    fd: jint,
    endpoint_out: jint,
    sample_rate_hz: jint,
    channels: jint,
    subslot_bytes: jint,
    max_packet_bytes: jint,
    is_high_speed: jboolean,
) -> jlong {
    if fd < 0 || sample_rate_hz <= 0 || channels <= 0 || subslot_bytes <= 0 {
        return 0;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        uac2_usb::Uac2UsbStream::open(
            fd,
            endpoint_out as u8,
            sample_rate_hz as u32,
            channels as u32,
            subslot_bytes as u32,
            max_packet_bytes.max(0) as u32,
            is_high_speed != 0,
        )
    }));
    match res {
        Ok(Ok(stream)) => Box::into_raw(Box::new(stream)) as usize as jlong,
        _ => 0,
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeUac2WritePcmDirect<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    direct_buf: JByteBuffer<'local>,
    byte_count: jint,
) -> jint {
    if handle == 0 || byte_count <= 0 {
        return 0;
    }
    let (Ok(ptr), Ok(cap)) = (
        env.get_direct_buffer_address(&direct_buf),
        env.get_direct_buffer_capacity(&direct_buf),
    ) else {
        return -1;
    };
    if ptr.is_null() {
        return -1;
    }
    let take = (byte_count as usize).min(cap);
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let stream = unsafe { &*(handle as usize as *const uac2_usb::Uac2UsbStream) };
        let bytes = unsafe { std::slice::from_raw_parts(ptr, take) };
        match stream.write_pcm(bytes) {
            Ok(n) => n.min(i32::MAX as usize) as jint,
            Err(code) => code,
        }
    }))
    .unwrap_or(-2)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeUac2Close(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle != 0 {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            let mut boxed = Box::from_raw(handle as usize as *mut uac2_usb::Uac2UsbStream);
            boxed.close();
        }));
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeUac2GetStats<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    out_longs: JLongArray<'local>,
) -> jint {
    if handle == 0 {
        return -1;
    }
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let stream = unsafe { &*(handle as usize as *const uac2_usb::Uac2UsbStream) };
        let st = stream.stats();
        let vals = [
            st.frames_written as jlong,
            st.underruns as jlong,
            st.urb_errors as jlong,
            if st.active { 1 } else { 0 },
        ];
        if env.set_long_array_region(&out_longs, 0, &vals).is_err() {
            clear_pending_jni_exception(&mut env);
            return -1;
        }
        0
    }));
    res.unwrap_or(-1)
}

pub fn workspace_banner() -> String {
    format!(
        "tonewise-core abi=v{} mood_clusters={} protected_artists={}",
        TONEWISE_CORE_ABI_VERSION,
        tonewise_rules::MoodDictionary::global().cluster_count(),
        tonewise_metadata::artist_whitelist().len(),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_abi_and_c_exports_roundtrip() {
        assert_eq!(tonewise_core_abi_version(), 1);
        assert!(workspace_banner().contains("mood_clusters=5"));

        let input = CString::new("Above & Beyond / Andrew Bayer").unwrap();
        let out_ptr = unsafe { tonewise_split_artists_json(input.as_ptr()) };
        let out_str = unsafe { CStr::from_ptr(out_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(out_ptr) };

        let parsed: Vec<String> = serde_json::from_str(&out_str).unwrap();
        assert_eq!(parsed, vec!["Above & Beyond", "Andrew Bayer"]);
    }

    #[test]
    fn ffi_auto_eq_and_compose_dsp_roundtrip() {
        let req = serde_json::json!({
            "policy": { "enabled": true, "classical_auto_crossfeed": true, "lock_within_classical_work": true },
            "track": { "genres": ["Classical"], "dj_vocals": "instrumental", "work_name": "Symphony No. 5" }
        })
        .to_string();
        let req_c = CString::new(req).unwrap();
        let out_ptr = unsafe { tonewise_resolve_auto_eq_json(req_c.as_ptr()) };
        let out_str = unsafe { CStr::from_ptr(out_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(out_ptr) };
        let resolved: ResolvedAutoEq = serde_json::from_str(&out_str).unwrap();
        assert!(resolved.applied);
        assert!(resolved.enable_crossfeed);
        assert!(!resolved.has_non_zero_eq);

        let cat_ptr = tonewise_default_auto_eq_catalog_json();
        let cat_str = unsafe { CStr::from_ptr(cat_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(cat_ptr) };
        let catalog: serde_json::Value = serde_json::from_str(&cat_str).unwrap();
        assert_eq!(catalog.as_array().unwrap().len(), 24);
    }

    #[test]
    fn ffi_catch_contains_panics_as_json_error() {
        let out_ptr = ffi_catch(|| panic!("synthetic boom"));
        let out_str = unsafe { CStr::from_ptr(out_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(out_ptr) };
        let val: serde_json::Value = serde_json::from_str(&out_str).unwrap();
        assert!(val["error"].as_str().unwrap().contains("synthetic boom"));
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_preserves_bracket_artist_and_removes_track_artists_atomically() {
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::{Accessor, ItemKey};

        let dir = std::env::temp_dir().join(format!("tw_ffi_tags_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wav_path = dir.join("test_bracket.wav");

        // Minimal 1-second 8kHz mono 8-bit PCM WAV
        let sample_count = 8000u32;
        let data_len = sample_count;
        let mut wav = Vec::with_capacity(44 + data_len as usize);
        wav.extend_from_slice(b"RIFF");
        wav.extend_from_slice(&(36 + data_len).to_le_bytes());
        wav.extend_from_slice(b"WAVEfmt ");
        wav.extend_from_slice(&16u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&8000u32.to_le_bytes());
        wav.extend_from_slice(&8000u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&8u16.to_le_bytes());
        wav.extend_from_slice(b"data");
        wav.extend_from_slice(&data_len.to_le_bytes());
        wav.resize(44 + data_len as usize, 128u8);
        std::fs::write(&wav_path, &wav).unwrap();

        let req = serde_json::json!({
            "path": wav_path.to_string_lossy(),
            "updates": {
                "artist": "[Live] AC/DC",
                "title": "Test Track"
            }
        })
        .to_string();
        let res_json = write_audio_tags_json_impl(&req);
        let parsed: serde_json::Value = serde_json::from_str(&res_json).unwrap();
        assert!(parsed.get("error").is_none(), "unexpected error: {res_json}");

        let reloaded = Probe::open(&wav_path).unwrap().read().unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(tag.artist().as_deref(), Some("[Live] AC/DC"));
        assert!(tag.get_strings(&ItemKey::TrackArtists).next().is_none());
        let leftovers: Vec<_> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .filter(|e| e.file_name().to_string_lossy().contains(".twtmp."))
            .collect();
        assert!(leftovers.is_empty());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn apply_header_patch_file_impl_preserves_original_on_mismatch_and_updates_on_match() {
        let dir = std::env::temp_dir().join(format!("tw_ffi_patch_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let flac_path = dir.join("patch_test.flac");

        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        // STREAMINFO (34 bytes), last=false
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        flac.extend_from_slice(&[0u8; 34]);
        // PADDING (16 bytes), last=true
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 16]);
        flac.extend_from_slice(&[0u8; 16]);
        let audio = b"AUDIO_FRAMES_12345";
        flac.extend_from_slice(audio);
        std::fs::write(&flac_path, &flac).unwrap();

        let fp_json = fingerprint_path_impl(&flac_path.to_string_lossy());
        let fp_val: serde_json::Value = serde_json::from_str(&fp_json).unwrap();
        let old_hdr_hex = fp_val["header_blake3_hex"].as_str().unwrap().to_string();
        let hdr_size = fp_val["header_size"].as_u64().unwrap() as usize;

        let mut new_hdr = flac[..hdr_size].to_vec();
        new_hdr[hdr_size - 1] = 0xAA;

        // Wrong expected header hash must leave file untouched
        let mismatch_json = apply_header_patch_path_impl(
            &flac_path.to_string_lossy(),
            &"00".repeat(32),
            &new_hdr,
        );
        let mismatch_val: serde_json::Value = serde_json::from_str(&mismatch_json).unwrap();
        assert_eq!(mismatch_val["status"].as_str(), Some("header_hash_mismatch"));
        assert_eq!(std::fs::read(&flac_path).unwrap(), flac);

        // Matching header hash must update header cleanly and preserve audio frames
        let ok_json = apply_header_patch_path_impl(
            &flac_path.to_string_lossy(),
            &old_hdr_hex,
            &new_hdr,
        );
        let ok_val: serde_json::Value = serde_json::from_str(&ok_json).unwrap();
        assert_eq!(ok_val["status"].as_str(), Some("applied"));
        let updated = std::fs::read(&flac_path).unwrap();
        assert_eq!(&updated[..hdr_size], &new_hdr[..]);
        assert_eq!(&updated[hdr_size..], audio);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_writes_classical_work_and_movement_preserving_audio_blake3() {
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::ItemKey;

        let dir = std::env::temp_dir().join(format!("tw_ffi_classical_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wav_path = dir.join("classical.wav");

        let data_len = 8000u32;
        let mut wav = Vec::with_capacity(44 + data_len as usize);
        wav.extend_from_slice(b"RIFF");
        wav.extend_from_slice(&(36 + data_len).to_le_bytes());
        wav.extend_from_slice(b"WAVEfmt ");
        wav.extend_from_slice(&16u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&8000u32.to_le_bytes());
        wav.extend_from_slice(&8000u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&8u16.to_le_bytes());
        wav.extend_from_slice(b"data");
        wav.extend_from_slice(&data_len.to_le_bytes());
        wav.resize(44 + data_len as usize, 128u8);
        std::fs::write(&wav_path, &wav).unwrap();

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&wav_path.to_string_lossy())).unwrap();

        let req = serde_json::json!({
            "path": wav_path.to_string_lossy(),
            "updates": {
                "work_name": "Symphony No. 5 in C minor, Op. 67",
                "movement_name": "I. Allegro con brio"
            }
        })
        .to_string();
        let after: serde_json::Value = serde_json::from_str(&write_audio_tags_json_impl(&req)).unwrap();
        assert!(after.get("error").is_none(), "unexpected error: {after}");
        assert_eq!(after["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&wav_path).unwrap().read().unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(
            tag.get_string(&ItemKey::ContentGroup)
                .or_else(|| tag.get_string(&ItemKey::Work)),
            Some("Symphony No. 5 in C minor, Op. 67")
        );
        assert_eq!(tag.get_string(&ItemKey::Movement), Some("I. Allegro con brio"));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_updates_padded_flac_without_corrupting_audio_frames() {
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::Accessor;

        let dir = std::env::temp_dir().join(format!("tw_ffi_flac_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let flac_path = dir.join("padded.flac");

        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        // STREAMINFO (34 bytes), last=false
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        let mut streaminfo = [0u8; 34];
        // Sample rate 44100 Hz (0xAC44), 2 ch, 16 bps
        streaminfo[10] = 0x0A;
        streaminfo[11] = 0xC4;
        streaminfo[12] = 0x42;
        streaminfo[13] = 0xF0;
        flac.extend_from_slice(&streaminfo);
        // PADDING (128 bytes), last=true
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 128]);
        flac.extend_from_slice(&[0u8; 128]);
        let audio_payload = vec![0xAAu8; 4096];
        flac.extend_from_slice(&audio_payload);
        std::fs::write(&flac_path, &flac).unwrap();

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&flac_path.to_string_lossy())).unwrap();

        let req = serde_json::json!({
            "path": flac_path.to_string_lossy(),
            "updates": {
                "title": "晴天",
                "artist": "周杰伦"
            }
        })
        .to_string();
        let after: serde_json::Value = serde_json::from_str(&write_audio_tags_json_impl(&req)).unwrap();
        assert!(after.get("error").is_none(), "unexpected error: {after}");
        assert_eq!(after["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&flac_path).unwrap().read().unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(tag.title().as_deref(), Some("晴天"));
        assert_eq!(tag.artist().as_deref(), Some("周杰伦"));

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_updates_and_clears_album_artist_on_flac() {
        use lofty::config::WriteOptions;
        use lofty::file::{AudioFile, TaggedFileExt};
        use lofty::probe::Probe;
        use lofty::tag::{ItemKey, ItemValue, Tag, TagItem};

        let dir = std::env::temp_dir().join(format!("tw_ffi_aa_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let flac_path = dir.join("album_artist.flac");

        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        let mut streaminfo = [0u8; 34];
        streaminfo[10] = 0x0A;
        streaminfo[11] = 0xC4;
        streaminfo[12] = 0x42;
        streaminfo[13] = 0xF0;
        flac.extend_from_slice(&streaminfo);
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 128]);
        flac.extend_from_slice(&[0u8; 128]);
        flac.extend_from_slice(&vec![0xAAu8; 4096]);
        std::fs::write(&flac_path, &flac).unwrap();

        let mut initial = Probe::open(&flac_path).unwrap().read().unwrap();
        let tag_type = initial.primary_tag_type();
        let mut tag = Tag::new(tag_type);
        tag.insert_text(ItemKey::AlbumArtist, "周杰倫".to_string());
        tag.push_unchecked(TagItem::new(
            ItemKey::Unknown("ALBUM ARTIST".to_string()),
            ItemValue::Text("周杰倫".to_string()),
        ));
        initial.insert_tag(tag);
        initial.save_to_path(&flac_path, WriteOptions::default()).unwrap();

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&flac_path.to_string_lossy())).unwrap();

        let req_update = serde_json::json!({
            "path": flac_path.to_string_lossy(),
            "updates": {
                "album_artist": "周杰伦"
            }
        })
        .to_string();
        let after_update: serde_json::Value =
            serde_json::from_str(&write_audio_tags_json_impl(&req_update)).unwrap();
        assert!(after_update.get("error").is_none(), "unexpected error: {after_update}");
        assert_eq!(after_update["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&flac_path).unwrap().read().unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(tag.get_string(&ItemKey::AlbumArtist), Some("周杰伦"));
        assert!(!tag.items().any(|it| matches!(
            it.key(),
            ItemKey::Unknown(k) if k.eq_ignore_ascii_case("ALBUM ARTIST")
        )));

        let req_clear = serde_json::json!({
            "path": flac_path.to_string_lossy(),
            "updates": {
                "album_artist": null
            }
        })
        .to_string();
        let after_clear: serde_json::Value =
            serde_json::from_str(&write_audio_tags_json_impl(&req_clear)).unwrap();
        assert!(after_clear.get("error").is_none(), "unexpected error: {after_clear}");
        assert_eq!(after_clear["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded_clear = Probe::open(&flac_path).unwrap().read().unwrap();
        let tag_clear = reloaded_clear.primary_tag().unwrap();
        assert_eq!(tag_clear.get_string(&ItemKey::AlbumArtist), None);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_updates_mp3_with_latin1_id3v1_byte30_boundary_without_panic() {
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::{Accessor, ItemKey, TagType};

        let dir = std::env::temp_dir().join(format!("tw_ffi_mp3_v1_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let mp3_path = dir.join("traeumerei.mp3");

        let mut mp3 = Vec::new();
        // Minimal empty ID3v2.3 header (10 bytes, zero payload)
        mp3.extend_from_slice(b"ID3\x03\x00\x00\x00\x00\x00\x00");
        // 8 MPEG-1 Layer III frames (128kbps, 44100Hz, stereo => 417 bytes/frame)
        let mut frame = vec![0u8; 417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x00;
        for _ in 0..8 {
            mp3.extend_from_slice(&frame);
        }
        // 128-byte ID3v1 footer whose 30-byte Latin-1 title ends in 0xE4 ('ä'), expanding
        // to 31 UTF-8 bytes so byte index 30 falls inside 'ä' (bytes 29..31).
        let mut id3v1 = Vec::with_capacity(128);
        id3v1.extend_from_slice(b"TAG");
        let title_v1 = b"Kinderszenen, Op. 15: VII. Tr\xe4";
        assert_eq!(title_v1.len(), 30);
        id3v1.extend_from_slice(title_v1);
        let mut artist_v1 = [0u8; 30];
        artist_v1[..15].copy_from_slice(b"Robert Schumann");
        id3v1.extend_from_slice(&artist_v1);
        let album_v1 = b"Kinderszenen / Fantasie op. 17";
        assert_eq!(album_v1.len(), 30);
        id3v1.extend_from_slice(album_v1);
        id3v1.extend_from_slice(b"1990");
        id3v1.extend_from_slice(&[0u8; 28]);
        id3v1.push(0); // comment terminator (ID3v1.1)
        id3v1.push(7); // track
        id3v1.push(32); // Classical
        assert_eq!(id3v1.len(), 128);
        mp3.extend_from_slice(&id3v1);
        std::fs::write(&mp3_path, &mp3).unwrap();

        let initial_probe = Probe::open(&mp3_path).unwrap().read().unwrap();
        assert!(
            initial_probe.tag(TagType::Id3v1).is_some(),
            "test fixture must expose legacy ID3v1 tag to lofty"
        );

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&mp3_path.to_string_lossy())).unwrap();

        let req = serde_json::json!({
            "path": mp3_path.to_string_lossy(),
            "updates": {
                "title": "Kinderszenen, Op. 15: VII. Träumerei",
                "artist": "Vladimir Horowitz",
                "album_artist": "Robert Schumann; Vladimir Horowitz",
                "genre": "Classical"
            }
        })
        .to_string();

        // Execute through write_audio_tags_json_impl (and catch_unwind via std::panic) to verify zero panic
        let raw_resp = std::panic::catch_unwind(|| write_audio_tags_json_impl(&req))
            .expect("must not trigger lofty ID3v1 byte-30 UTF-8 slice panic");
        let after: serde_json::Value = serde_json::from_str(&raw_resp).unwrap();
        assert!(after.get("error").is_none(), "unexpected error: {after}");
        assert_eq!(after["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&mp3_path).unwrap().read().unwrap();
        let primary = reloaded.primary_tag().unwrap();
        assert_eq!(primary.title().as_deref(), Some("Kinderszenen, Op. 15: VII. Träumerei"));
        assert_eq!(primary.artist().as_deref(), Some("Vladimir Horowitz"));
        assert_eq!(
            primary.get_string(&ItemKey::AlbumArtist),
            Some("Robert Schumann; Vladimir Horowitz")
        );
        assert_eq!(primary.genre().as_deref(), Some("Classical"));

        let final_bytes = std::fs::read(&mp3_path).unwrap();
        assert_eq!(&final_bytes[final_bytes.len() - 128..], id3v1.as_slice());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn save_tagged_file_atomically_preserves_original_when_writeback_fails() {
        use lofty::tag::{Accessor, Tag, TagType};
        let dir = std::env::temp_dir().join(format!("tonewise_atomic_guard_{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let corrupt_flac = dir.join("corrupt.flac");
        let original = b"NOT_A_VALID_FLAC_STREAM_SENTINEL_BYTES_123456";
        std::fs::write(&corrupt_flac, original).unwrap();

        let mut bad_tag = Tag::new(TagType::VorbisComments);
        bad_tag.set_title("Atomic Guard Test".to_string());
        let tagged = lofty::file::TaggedFile::new(
            lofty::file::FileType::Flac,
            lofty::properties::FileProperties::default(),
            vec![bad_tag],
        );
        let res = save_tagged_file_atomically(&corrupt_flac, &tagged);
        assert!(res.is_err(), "expected lofty FLAC writeback error on invalid container");
        assert_eq!(std::fs::read(&corrupt_flac).unwrap(), original);

        let leftover_temps: Vec<_> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .filter(|e| e.file_name().to_string_lossy().contains(".twtmp."))
            .collect();
        assert!(leftover_temps.is_empty(), "temp file should be cleaned on failure");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_clears_stale_txxx_work_on_id3v2_update() {
        use lofty::config::ParseOptions;
        use lofty::file::{AudioFile, TaggedFileExt};
        use lofty::mpeg::MpegFile;
        use lofty::probe::Probe;
        use lofty::tag::ItemKey;

        let dir = std::env::temp_dir().join(format!("tw_ffi_txxx_work_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let mp3_path = dir.join("stale_work.mp3");

        let txxx_payload = b"\x03WORK\x00Old Work: I. Allegro";
        let frame_len = txxx_payload.len() as u32;
        let tag_len = 10 + frame_len;
        let to_synchsafe = |v: u32| -> [u8; 4] {
            [
                ((v >> 21) & 0x7F) as u8,
                ((v >> 14) & 0x7F) as u8,
                ((v >> 7) & 0x7F) as u8,
                (v & 0x7F) as u8,
            ]
        };

        let mut mp3 = Vec::new();
        mp3.extend_from_slice(b"ID3\x04\x00\x00");
        mp3.extend_from_slice(&to_synchsafe(tag_len));
        mp3.extend_from_slice(b"TXXX");
        mp3.extend_from_slice(&to_synchsafe(frame_len));
        mp3.extend_from_slice(b"\x00\x00");
        mp3.extend_from_slice(txxx_payload);
        let mut frame = vec![0u8; 417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x00;
        for _ in 0..8 {
            mp3.extend_from_slice(&frame);
        }
        std::fs::write(&mp3_path, &mp3).unwrap();

        {
            let mut f = std::fs::File::open(&mp3_path).unwrap();
            let mpeg_before =
                MpegFile::read_from(&mut f, ParseOptions::new().read_properties(false)).unwrap();
            assert_eq!(
                mpeg_before.id3v2().unwrap().get_user_text("WORK"),
                Some("Old Work: I. Allegro")
            );
        }

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&mp3_path.to_string_lossy())).unwrap();

        let req = serde_json::json!({
            "path": mp3_path.to_string_lossy(),
            "updates": {
                "work_name": "Canonical Work",
                "movement_name": "I. Allegro"
            }
        })
        .to_string();

        let raw_resp = write_audio_tags_json_impl(&req);
        let after: serde_json::Value = serde_json::from_str(&raw_resp).unwrap();
        assert!(after.get("error").is_none(), "unexpected error: {after}");
        assert_eq!(after["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&mp3_path).unwrap().read().unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(tag.get_string(&ItemKey::ContentGroup), Some("Canonical Work"));
        assert_eq!(tag.get_string(&ItemKey::Work), None);
        assert_eq!(tag.get_string(&ItemKey::Movement), Some("I. Allegro"));

        let mut f_after = std::fs::File::open(&mp3_path).unwrap();
        let mpeg_after =
            MpegFile::read_from(&mut f_after, ParseOptions::new().read_properties(false)).unwrap();
        assert_eq!(mpeg_after.id3v2().unwrap().get_user_text("WORK"), None);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_tolerates_malformed_id3v2_timestamp_frame() {
        use lofty::config::{ParseOptions, ParsingMode};
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::ItemKey;

        let dir = std::env::temp_dir().join(format!("tw_ffi_bad_tdrc_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let mp3_path = dir.join("bad_tdrc.mp3");

        let to_synchsafe = |v: u32| -> [u8; 4] {
            [
                ((v >> 21) & 0x7F) as u8,
                ((v >> 14) & 0x7F) as u8,
                ((v >> 7) & 0x7F) as u8,
                (v & 0x7F) as u8,
            ]
        };

        let tdrc_payload = b"\x002016/1/1";
        let tyer_payload = b"\x032016";
        let tag_len = (10 + tdrc_payload.len() + 10 + tyer_payload.len()) as u32;

        let mut mp3 = Vec::new();
        mp3.extend_from_slice(b"ID3\x04\x00\x00");
        mp3.extend_from_slice(&to_synchsafe(tag_len));
        mp3.extend_from_slice(b"TDRC");
        mp3.extend_from_slice(&to_synchsafe(tdrc_payload.len() as u32));
        mp3.extend_from_slice(b"\x00\x00");
        mp3.extend_from_slice(tdrc_payload);
        mp3.extend_from_slice(b"TYER");
        mp3.extend_from_slice(&to_synchsafe(tyer_payload.len() as u32));
        mp3.extend_from_slice(b"\x00\x00");
        mp3.extend_from_slice(tyer_payload);

        let mut frame = vec![0u8; 417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x00;
        for _ in 0..8 {
            mp3.extend_from_slice(&frame);
        }
        std::fs::write(&mp3_path, &mp3).unwrap();

        let before: serde_json::Value =
            serde_json::from_str(&fingerprint_path_impl(&mp3_path.to_string_lossy())).unwrap();

        let req = serde_json::json!({
            "path": mp3_path.to_string_lossy(),
            "updates": {
                "work_name": "Piano Quartet No. 3 in C minor, Op. 60",
                "movement_name": "IV. Finale. Allegro comodo"
            }
        })
        .to_string();

        let raw_resp = write_audio_tags_json_impl(&req);
        let after: serde_json::Value = serde_json::from_str(&raw_resp).unwrap();
        assert!(after.get("error").is_none(), "unexpected error: {after}");
        assert_eq!(after["audio_frame_blake3_hex"], before["audio_frame_blake3_hex"]);

        let reloaded = Probe::open(&mp3_path)
            .unwrap()
            .options(ParseOptions::new().parsing_mode(ParsingMode::Relaxed))
            .read()
            .unwrap();
        let tag = reloaded.primary_tag().unwrap();
        assert_eq!(
            tag.get_string(&ItemKey::ContentGroup),
            Some("Piano Quartet No. 3 in C minor, Op. 60")
        );
        assert_eq!(
            tag.get_string(&ItemKey::Movement),
            Some("IV. Finale. Allegro comodo")
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn probe_track_path_extracts_multivalue_flac_tags_padding_and_wav_props() {
        use lofty::config::WriteOptions;
        use lofty::file::TaggedFileExt;
        use lofty::probe::Probe;
        use lofty::tag::{Accessor, ItemKey, ItemValue, Tag, TagExt, TagItem};

        let dir = std::env::temp_dir().join(format!("tw_ffi_probe_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        // 1. Multi-tag FLAC with padding, publisher, DJ_SCENE, multiple ARTIST/GENRE/COMPOSER, and classical work splitting
        let flac_path = dir.join("symphony.flac");
        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        let mut streaminfo = [0u8; 34];
        streaminfo[10] = 0x0A;
        streaminfo[11] = 0xC4;
        streaminfo[12] = 0x42;
        streaminfo[13] = 0xF0;
        // total_samples = 44100 * 3 = 132300 (0x204CC)
        streaminfo[14] = 0x00;
        streaminfo[15] = 0x02;
        streaminfo[16] = 0x04;
        streaminfo[17] = 0xCC;
        flac.extend_from_slice(&streaminfo);
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 128]);
        flac.extend_from_slice(&[0u8; 128]);
        flac.extend_from_slice(&vec![0xABu8; 4096]);
        std::fs::write(&flac_path, &flac).unwrap();

        let initial = Probe::open(&flac_path).unwrap().read().unwrap();
        let mut tag = Tag::new(initial.primary_tag_type());
        tag.set_title("Symphony No. 5: I. Allegro".to_string());
        tag.set_album("Beethoven Symphonies".to_string());
        tag.set_track(1);
        tag.set_disk(2);
        tag.set_year(1963);
        tag.push_unchecked(TagItem::new(
            ItemKey::Unknown("ALBUM ARTIST".to_string()),
            ItemValue::Text("Berliner Philharmoniker".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::TrackArtists,
            ItemValue::Text("Herbert von Karajan".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::TrackArtists,
            ItemValue::Text("Berliner Philharmoniker".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::Composer,
            ItemValue::Text("Ludwig van Beethoven".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::Conductor,
            ItemValue::Text("Herbert von Karajan".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::Genre,
            ItemValue::Text("クラシック".to_string()),
        ));
        tag.push(TagItem::new(
            ItemKey::Genre,
            ItemValue::Text("オペラ".to_string()),
        ));
        tag.insert_text(ItemKey::Publisher, "Deutsche Grammophon".to_string());
        tag.push_unchecked(TagItem::new(
            ItemKey::Unknown("DJ_SCENE".to_string()),
            ItemValue::Text("focus; relax".to_string()),
        ));
        tag.push_unchecked(TagItem::new(
            ItemKey::Unknown("DJ_VOCALS".to_string()),
            ItemValue::Text("instrumental".to_string()),
        ));
        tag.push_unchecked(TagItem::new(
            ItemKey::Unknown("TEMPO".to_string()),
            ItemValue::Text("112.5".to_string()),
        ));
        tag.save_to_path(&flac_path, WriteOptions::default()).unwrap();

        let raw_flac_probe = probe_track_path_impl(&flac_path.to_string_lossy());
        let flac_json: serde_json::Value = serde_json::from_str(&raw_flac_probe).unwrap();
        assert!(flac_json.get("error").is_none(), "probe error: {flac_json}");
        assert_eq!(flac_json["codec"], "flac");
        assert_eq!(flac_json["sample_rate_hz"], 44100);
        assert_eq!(flac_json["bit_depth"], 16);
        assert_eq!(flac_json["duration_ms"], 3000);
        assert_eq!(flac_json["album_artist"], "Berlin Philharmonic");
        assert_eq!(
            flac_json["artists"],
            serde_json::json!(["Herbert von Karajan", "Berlin Philharmonic"])
        );
        assert_eq!(flac_json["composers"], serde_json::json!(["Ludwig van Beethoven"]));
        assert_eq!(flac_json["conductors"], serde_json::json!(["Herbert von Karajan"]));
        assert_eq!(flac_json["genre"], "Classical; Opera");
        assert_eq!(flac_json["publisher"], "Deutsche Grammophon");
        assert_eq!(flac_json["work_name"], "Symphony No. 5");
        assert_eq!(flac_json["movement_name"], "Allegro");
        assert_eq!(flac_json["movement_number"], 1);
        assert_eq!(flac_json["disc_number"], 2);
        assert_eq!(flac_json["track_number"], 1);
        assert_eq!(flac_json["year"], 1963);
        assert_eq!(flac_json["dj_scene"], serde_json::json!(["focus", "relax"]));
        assert_eq!(flac_json["dj_vocals"], "instrumental");
        assert_eq!(flac_json["tempo_bpm"], 112.5);
        assert_eq!(flac_json["tempo_bucket"], "Moderate");

        // 2. Minimal WAV verification
        let wav_path = dir.join("tone.wav");
        let mut wav = Vec::new();
        let data_bytes = (44100u32 * 2) as u32;
        wav.extend_from_slice(b"RIFF");
        wav.extend_from_slice(&(36 + data_bytes).to_le_bytes());
        wav.extend_from_slice(b"WAVEfmt ");
        wav.extend_from_slice(&16u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&44100u32.to_le_bytes());
        wav.extend_from_slice(&(44100u32 * 2).to_le_bytes());
        wav.extend_from_slice(&2u16.to_le_bytes());
        wav.extend_from_slice(&16u16.to_le_bytes());
        wav.extend_from_slice(b"data");
        wav.extend_from_slice(&data_bytes.to_le_bytes());
        wav.extend_from_slice(&vec![0u8; data_bytes as usize]);
        std::fs::write(&wav_path, &wav).unwrap();

        let raw_wav_probe = probe_track_path_impl(&wav_path.to_string_lossy());
        let wav_json: serde_json::Value = serde_json::from_str(&raw_wav_probe).unwrap();
        assert!(wav_json.get("error").is_none(), "wav probe error: {wav_json}");
        assert_eq!(wav_json["codec"], "wav");
        assert_eq!(wav_json["sample_rate_hz"], 44100);
        assert_eq!(wav_json["bit_depth"], 16);
        assert_eq!(wav_json["duration_ms"], 1000);
        assert!(wav_json["title"].is_null());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn write_audio_tags_strips_leading_id3v2_on_flac_preserving_audio_hash_and_tags() {
        let dir = std::env::temp_dir().join(format!("tw_ffi_id3_flac_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let flac_path = dir.join("prefixed.flac");

        let title_payload = [b"\x03".as_slice(), b"Legacy ID3 Title"].concat();
        let frame_len = title_payload.len() as u32;
        let tag_len = 10 + frame_len;
        let to_synchsafe = |v: u32| -> [u8; 4] {
            [
                ((v >> 21) & 0x7F) as u8,
                ((v >> 14) & 0x7F) as u8,
                ((v >> 7) & 0x7F) as u8,
                (v & 0x7F) as u8,
            ]
        };

        let mut bytes = Vec::new();
        bytes.extend_from_slice(b"ID3\x03\x00\x00");
        bytes.extend_from_slice(&to_synchsafe(tag_len));
        bytes.extend_from_slice(b"TIT2");
        bytes.extend_from_slice(&(frame_len.to_be_bytes()));
        bytes.extend_from_slice(&[0u8; 2]);
        bytes.extend_from_slice(&title_payload);

        let mut stream_info = [0u8; 34];
        stream_info[10] = 0x0A;
        stream_info[11] = 0xC4;
        stream_info[12] = 0x42;
        stream_info[13] = 0xF0;
        stream_info[14] = 0x00;
        stream_info[15] = 0x02;
        stream_info[16] = 0x04;
        stream_info[17] = 0xCC;
        bytes.extend_from_slice(b"fLaC");
        bytes.push(0x00);
        bytes.extend_from_slice(&[0, 0, 34]);
        bytes.extend_from_slice(&stream_info);
        bytes.push(0x81);
        bytes.extend_from_slice(&[0, 0, 128]);
        bytes.extend_from_slice(&[0u8; 128]);
        bytes.extend_from_slice(&vec![0xABu8; 4096]);
        std::fs::write(&flac_path, &bytes).unwrap();

        let before_fp_raw = fingerprint_path_impl(&flac_path.to_string_lossy());
        let before_fp: serde_json::Value = serde_json::from_str(&before_fp_raw).unwrap();
        let expected_hash = before_fp["audio_frame_blake3_hex"].as_str().unwrap().to_string();

        let req = serde_json::json!({
            "path": flac_path.to_string_lossy(),
            "updates": {
                "composer": "Sergei Prokofiev",
                "album": "Prokofiev Classics"
            }
        });
        let write_raw = write_audio_tags_json_impl(&req.to_string());
        let write_val: serde_json::Value = serde_json::from_str(&write_raw).unwrap();
        assert!(write_val.get("error").is_none(), "write failed: {write_val}");
        assert_eq!(write_val["audio_frame_blake3_hex"], expected_hash);

        let updated_bytes = std::fs::read(&flac_path).unwrap();
        assert!(updated_bytes.starts_with(b"fLaC"), "ID3v2 prefix should be stripped");

        let probe_raw = probe_track_path_impl(&flac_path.to_string_lossy());
        let probe_val: serde_json::Value = serde_json::from_str(&probe_raw).unwrap();
        assert_eq!(probe_val["audio_frame_blake3_hex"], expected_hash);
        assert_eq!(probe_val["title"], "Legacy ID3 Title");
        assert_eq!(probe_val["composers"], serde_json::json!(["Sergei Prokofiev"]));
        assert_eq!(probe_val["album"], "Prokofiev Classics");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn ffi_batch_and_binary_exports_roundtrip() {
        // 1. Batch scene evaluation
        let scenes = serde_json::json!([
            {
                "id": "s1",
                "title": "Focus",
                "updated_at_ms": 1,
                "sort_arc": "flat",
                "rule": { "predicate": { "field": "dj_scene", "op": "in", "values": ["focus"] } }
            },
            {
                "id": "s2",
                "title": "High",
                "updated_at_ms": 2,
                "sort_arc": "flat",
                "rule": { "predicate": { "field": "dj_energy", "op": "eq", "values": ["high"] } }
            }
        ])
        .to_string();
        let tracks = serde_json::json!([
            { "track_uid": "u1", "title": "A", "dj_scene": ["focus"], "dj_energy": "low" },
            { "track_uid": "u2", "title": "B", "dj_scene": ["energy"], "dj_energy": "high" }
        ])
        .to_string();
        let sc_c = CString::new(scenes).unwrap();
        let tr_c = CString::new(tracks).unwrap();
        let batch_ptr = unsafe { tonewise_evaluate_scenes_batch_json(sc_c.as_ptr(), tr_c.as_ptr()) };
        let batch_str = unsafe { CStr::from_ptr(batch_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(batch_ptr) };
        let batch_val: serde_json::Value = serde_json::from_str(&batch_str).unwrap();
        assert_eq!(batch_val[0]["track_uids"], serde_json::json!(["u1"]));
        assert_eq!(batch_val[1]["track_uids"], serde_json::json!(["u2"]));

        // 2. Batch LWW mutations
        let lww_req = serde_json::json!({
            "states": [
                { "track_uid": "u1", "rating": 1, "rating_ts": 10, "rating_device": "pc" },
                { "track_uid": "u2", "rating": 5, "rating_ts": 100, "rating_device": "pc" }
            ],
            "mutations": [
                { "track_uid": "u1", "field": "rating", "value": 4, "lww_ts_ms": 50, "device_id": "phone" },
                { "track_uid": "u2", "field": "rating", "value": 2, "lww_ts_ms": 50, "device_id": "phone" }
            ]
        })
        .to_string();
        let lww_c = CString::new(lww_req).unwrap();
        let lww_ptr = unsafe { tonewise_apply_lww_mutations_batch_json(lww_c.as_ptr()) };
        let lww_str = unsafe { CStr::from_ptr(lww_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(lww_ptr) };
        let lww_val: serde_json::Value = serde_json::from_str(&lww_str).unwrap();
        assert_eq!(lww_val["applied"], 1);
        assert_eq!(lww_val["states"][0]["rating"], 4);
        assert_eq!(lww_val["states"][1]["rating"], 5);

        // 3. Binary waveform lookup
        let dir = std::env::temp_dir().join(format!("tw_ffi_wfbin_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wf_path = dir.join("waveforms.bin");
        let mut h1 = [0u8; 32];
        h1[0] = 0x5A;
        let mut p1 = [0u8; 150];
        p1[0] = 77;
        p1[149] = 222;
        std::fs::write(&wf_path, tonewise_sync::WaveformArchive::encode(&[(h1, p1)])).unwrap();

        let wf_c = CString::new(wf_path.to_string_lossy().as_ref()).unwrap();
        let hex_ok = CString::new("5a".to_string() + &"00".repeat(31)).unwrap();
        let hex_miss = CString::new("ff".repeat(32)).unwrap();
        let mut out_buf = [0u8; 150];
        let hit = unsafe { tonewise_lookup_waveform_bin(wf_c.as_ptr(), hex_ok.as_ptr(), out_buf.as_mut_ptr()) };
        assert_eq!(hit, 1);
        assert_eq!(out_buf, p1);
        let miss = unsafe { tonewise_lookup_waveform_bin(wf_c.as_ptr(), hex_miss.as_ptr(), out_buf.as_mut_ptr()) };
        assert_eq!(miss, 0);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn classifies_embedded_lyrics_and_writes_disc_track_numbers() {
        assert_eq!(
            tonewise_metadata::classify_lyrics_text("[00:00.00]纯音乐，请欣赏\n[00:05.00]Instrumental"),
            Some("instrumental")
        );
        assert_eq!(
            tonewise_metadata::classify_lyrics_text(
                "[ti:Test]\n[00:12.30]Walking down the boulevard tonight\n[00:18.50]Underneath the silver city lights"
            ),
            Some("vocal")
        );
        assert_eq!(tonewise_metadata::classify_lyrics_text("[ti:OnlyHeader]"), None);
    }

    #[cfg(not(target_os = "android"))]
    #[test]
    fn ffi_streaming_decoder_open_read_seek_close_roundtrip() {
        let dir = std::env::temp_dir().join(format!("tw_ffi_dec_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wav_path = dir.join("stream.wav");

        let frames = 44100usize;
        let data_bytes = (frames * 2 * 2) as u32;
        let mut wav = Vec::with_capacity(44 + data_bytes as usize);
        wav.extend_from_slice(b"RIFF");
        wav.extend_from_slice(&(36 + data_bytes).to_le_bytes());
        wav.extend_from_slice(b"WAVEfmt ");
        wav.extend_from_slice(&16u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&2u16.to_le_bytes());
        wav.extend_from_slice(&44100u32.to_le_bytes());
        wav.extend_from_slice(&(44100u32 * 4).to_le_bytes());
        wav.extend_from_slice(&4u16.to_le_bytes());
        wav.extend_from_slice(&16u16.to_le_bytes());
        wav.extend_from_slice(b"data");
        wav.extend_from_slice(&data_bytes.to_le_bytes());
        for f in 0..frames {
            let s = (2.0 * std::f32::consts::PI * 440.0 * (f as f32) / 44100.0).sin() * 0.25;
            let q = (s * 32767.0).round() as i16;
            wav.extend_from_slice(&q.to_le_bytes());
            wav.extend_from_slice(&q.to_le_bytes());
        }
        std::fs::write(&wav_path, &wav).unwrap();

        let path_c = CString::new(wav_path.to_string_lossy().as_ref()).unwrap();
        let mut sr = 0u32;
        let mut ch = 0u32;
        let mut bps = 0u32;
        let mut dur = 0u64;
        let handle = unsafe {
            tonewise_decoder_open(path_c.as_ptr(), &mut sr, &mut ch, &mut bps, &mut dur)
        };
        assert!(!handle.is_null());
        assert_eq!(sr, 44100);
        assert_eq!(ch, 2);
        assert_eq!(bps, 16);
        assert_eq!(dur, 1000);

        let mut buf = [0.0f32; 1024];
        let n = unsafe { tonewise_decoder_read_f32(handle, buf.as_mut_ptr(), buf.len()) };
        assert_eq!(n, 1024);

        let mut actual_ms = 0u64;
        let seek_rc = unsafe { tonewise_decoder_seek_ms(handle, 500, &mut actual_ms) };
        assert_eq!(seek_rc, 0);
        assert!(actual_ms.abs_diff(500) <= 50);

        unsafe { tonewise_decoder_close(handle) };
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn ffi_rt_dsp_engine_roundtrip_and_notch_compose() {
        let dsp = tonewise_dsp_create(48000, 2);
        assert!(!dsp.is_null());

        let band = TonewiseBiquadBandC {
            kind: 5, // Notch
            channel: 1, // Left only
            enabled: 1,
            _pad: 0,
            freq_hz: 1000.0,
            gain_db: 0.0,
            q: 4.0,
        };
        let cfg = TonewiseDspConfigC {
            enabled: 1,
            external_bridge_mode: 0,
            gain_matched_bypass: 0,
            crossfeed_enabled: 0,
            crossfeed_model: 0,
            invert_left_phase: 0,
            invert_right_phase: 0,
            mono_fold: 0,
            night_drc_strength: 0,
            limiter_enabled: 0,
            _pad: [0; 6],
            preamp_db: 0.0,
            headroom_db: 0.0,
            crossfeed_cutoff_hz: 700.0,
            crossfeed_feed_db: 4.5,
            crossfeed_delay_ms: 0.28,
            balance_db: 0.0,
            limiter_ceiling_db: -0.2,
            precomputed_max_boost_db: -1.0,
            precomputed_rms_shift_db: f64::NAN,
        };
        assert_eq!(unsafe { tonewise_dsp_configure(dsp, &cfg, &band, 1) }, 0);

        let frames = 2048usize;
        let mut buf = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let s = 0.5 * (2.0 * std::f64::consts::PI * 1000.0 * (f as f64) / 48000.0).sin();
            buf[f * 2] = s;
            buf[f * 2 + 1] = s;
        }
        assert_eq!(unsafe { tonewise_dsp_process_full_f64(dsp, buf.as_mut_ptr(), frames, 0.0) }, 0);
        // Left channel notched at 1kHz; right channel untouched
        let left_tail_peak = buf[(frames - 256) * 2..].iter().step_by(2).fold(0.0f64, |m, &x| m.max(x.abs()));
        let right_tail_peak = buf[(frames - 256) * 2 + 1..].iter().step_by(2).fold(0.0f64, |m, &x| m.max(x.abs()));
        assert!(left_tail_peak < 0.05, "left notch failed: {left_tail_peak}");
        assert!(right_tail_peak > 0.48, "right channel was wrongly notched: {right_tail_peak}");

        let mut peak_tp = 0.0f64;
        let mut gr = 0.0f64;
        let mut clips = 0u64;
        assert_eq!(
            unsafe { tonewise_dsp_get_telemetry(dsp, &mut peak_tp, &mut gr, &mut clips, 1) },
            0
        );
        assert!(peak_tp > -8.0);
        unsafe { tonewise_dsp_destroy(dsp) };

        let compose_req = CString::new(serde_json::json!({
            "sample_rate_hz": 96000.0,
            "device_profile": {
                "preamp_db": 0.0,
                "filters": [
                    { "kind": "Notch", "freq_hz": 3000.0, "gain_db": 0.0, "q": 6.0, "channel": "Left" }
                ]
            },
            "content_profile": {
                "preamp_db": 0.0,
                "filters": [
                    { "kind": "Peaking", "freq_hz": 62.0, "gain_db": 3.0, "q": 1.41, "channel": "Right" }
                ]
            }
        }).to_string()).unwrap();
        let out_ptr = unsafe { tonewise_compose_dsp_json(compose_req.as_ptr()) };
        let out_str = unsafe { CStr::from_ptr(out_ptr) }.to_str().unwrap().to_string();
        unsafe { tonewise_free_string(out_ptr) };
        let composed: DspProfile = serde_json::from_str(&out_str).unwrap();
        assert_eq!(composed.filters.len(), 2);
        assert_eq!(composed.filters[0].kind, FilterKind::Notch);
        assert_eq!(composed.filters[0].channel, ChannelScope::Left);
        assert_eq!(composed.filters[1].channel, ChannelScope::Right);
    }

    #[test]
    fn fast_5d_batch_and_embedded_cover_extraction_work_on_flac() {
        use lofty::config::WriteOptions;
        use lofty::file::{AudioFile, TaggedFileExt};
        use lofty::picture::{MimeType, Picture, PictureType};
        use lofty::probe::Probe;
        use lofty::tag::{ItemKey, Tag};

        let tmp_flac = std::env::temp_dir().join("tw_ffi_fast5d_cover.flac");
        let audio = vec![0xAAu8; 4096];
        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        // STREAMINFO (last block = false 0x00, length = 34): 44100 Hz, 2ch, 16-bit
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        let mut si = [0u8; 34];
        si[10] = 0x0A;
        si[11] = 0xC4;
        si[12] = 0x42;
        si[13] = 0xF0;
        flac.extend_from_slice(&si);
        // PADDING (128 bytes), last = true
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 128]);
        flac.extend_from_slice(&[0u8; 128]);
        flac.extend_from_slice(&audio);
        std::fs::write(&tmp_flac, &flac).unwrap();

        let mut tagged = Probe::open(&tmp_flac).unwrap().read().unwrap();
        let tag_ty = tagged.primary_tag_type();
        if tagged.primary_tag_mut().is_none() {
            tagged.insert_tag(Tag::new(tag_ty));
        }
        let tag = tagged.primary_tag_mut().unwrap();
        tag.insert_text(
            ItemKey::Lyrics,
            "Verse one lyrics long enough to clearly signal vocal singing across lines.\nChorus line repeating words.".to_string(),
        );
        let mut fake_png = vec![0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        fake_png.resize(2048, 0x42);
        tag.push_picture(Picture::new_unchecked(
            PictureType::CoverFront,
            Some(MimeType::Png),
            None,
            fake_png.clone(),
        ));
        tagged.save_to_path(&tmp_flac, WriteOptions::default()).unwrap();

        let cov_json = extract_embedded_cover_json_impl(tmp_flac.to_str().unwrap());
        let cov_val: serde_json::Value = serde_json::from_str(&cov_json).unwrap();
        assert_eq!(cov_val["found"], true);
        let b64 = cov_val["bytes_base64"].as_str().unwrap();
        assert_eq!(b64, encode_base64(&fake_png));

        // Real WAV 5D batch test
        let tmp_wav = std::env::temp_dir().join("tw_ffi_fast5d_batch.wav");
        let sr = 44_100u32;
        let frames = (sr * 6) as usize;
        let mut wav_bytes = Vec::new();
        let data_bytes = (frames * 2) as u32;
        wav_bytes.extend_from_slice(b"RIFF");
        wav_bytes.extend_from_slice(&(36 + data_bytes).to_le_bytes());
        wav_bytes.extend_from_slice(b"WAVEfmt ");
        wav_bytes.extend_from_slice(&16u32.to_le_bytes());
        wav_bytes.extend_from_slice(&1u16.to_le_bytes());
        wav_bytes.extend_from_slice(&1u16.to_le_bytes());
        wav_bytes.extend_from_slice(&sr.to_le_bytes());
        wav_bytes.extend_from_slice(&(sr * 2).to_le_bytes());
        wav_bytes.extend_from_slice(&2u16.to_le_bytes());
        wav_bytes.extend_from_slice(&16u16.to_le_bytes());
        wav_bytes.extend_from_slice(b"data");
        wav_bytes.extend_from_slice(&data_bytes.to_le_bytes());
        for i in 0..frames {
            let s = (0.3 * (2.0 * std::f32::consts::PI * 440.0 * (i as f32 / sr as f32)).sin()
                * 32767.0) as i16;
            wav_bytes.extend_from_slice(&s.to_le_bytes());
        }
        std::fs::write(&tmp_wav, &wav_bytes).unwrap();

        let req = serde_json::to_string(&vec![tmp_wav.to_str().unwrap()]).unwrap();
        let batch_json = analyze_audio_5d_batch_json_impl(&req);
        let batch_arr: Vec<serde_json::Value> = serde_json::from_str(&batch_json).unwrap();
        assert_eq!(batch_arr.len(), 1);
        assert!(batch_arr[0]["error"].is_null());
        assert!(batch_arr[0]["analysis"]["gated_lufs"].as_f64().is_some());

        let _ = std::fs::remove_file(&tmp_flac);
        let _ = std::fs::remove_file(&tmp_wav);
    }

    #[test]
    fn read_header_tags_batch_extracts_tags_without_audio_hashing() {
        use lofty::config::WriteOptions;
        use lofty::file::{AudioFile, TaggedFileExt};
        use lofty::probe::Probe;
        use lofty::tag::{ItemKey, Tag, TagType};

        let tmp_flac = std::env::temp_dir().join("tw_ffi_fast_hdr_batch.flac");
        let missing_path = std::env::temp_dir().join("tw_ffi_fast_hdr_missing_nonexistent.flac");
        let mut flac = Vec::new();
        flac.extend_from_slice(b"fLaC");
        flac.push(0x00);
        flac.extend_from_slice(&[0, 0, 34]);
        let mut si = [0u8; 34];
        si[10] = 0x0A;
        si[11] = 0xC4;
        si[12] = 0x42;
        si[13] = 0xF0;
        flac.extend_from_slice(&si);
        flac.push(0x81);
        flac.extend_from_slice(&[0, 0, 128]);
        flac.extend_from_slice(&[0u8; 128]);
        flac.extend_from_slice(&[0xAAu8; 2048]);
        std::fs::write(&tmp_flac, &flac).unwrap();

        let mut tagged = Probe::open(&tmp_flac).unwrap().read().unwrap();
        let mut tag = Tag::new(TagType::VorbisComments);
        tag.insert_text(ItemKey::AlbumArtist, "Herbert von Karajan".to_string());
        tag.insert_text(ItemKey::TrackArtist, "Berliner Philharmoniker".to_string());
        tag.insert_text(ItemKey::AlbumTitle, "Beethoven Symphonies".to_string());
        tag.insert_text(ItemKey::TrackTitle, "Symphony No. 9".to_string());
        tag.insert_text(ItemKey::DiscNumber, "2".to_string());
        tag.insert_text(ItemKey::TrackNumber, "04".to_string());
        tagged.insert_tag(tag);
        tagged.save_to_path(&tmp_flac, WriteOptions::default()).unwrap();

        let req = serde_json::to_string(&vec![
            tmp_flac.to_str().unwrap(),
            missing_path.to_str().unwrap(),
        ])
        .unwrap();
        let out_json = read_header_tags_batch_json_impl(&req);
        let arr: Vec<serde_json::Value> = serde_json::from_str(&out_json).unwrap();
        assert_eq!(arr.len(), 2);

        assert!(arr[0]["error"].is_null());
        let tags = &arr[0]["tags"];
        assert_eq!(tags["album_artist"], "Herbert von Karajan");
        assert_eq!(tags["artist"], "Berlin Philharmonic");
        assert_eq!(tags["album"], "Beethoven Symphonies");
        assert_eq!(tags["title"], "Symphony No. 9");
        assert_eq!(tags["disc_number"], 2);
        assert_eq!(tags["track_number"], 4);

        assert!(arr[1]["tags"].is_null());
        assert!(arr[1]["error"].as_str().is_some());

        let _ = std::fs::remove_file(&tmp_flac);
    }

    #[test]
    fn waveform_index_cache_serves_repeated_lookups_via_positional_read() {
        let dir = std::env::temp_dir().join(format!("tw_wf_cache_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wf_path = dir.join("waveforms.bin");
        let mut h1 = [0u8; 32];
        h1[0] = 0x12;
        h1[1] = 0x34;
        let mut p1 = [0u8; WAVEFORM_POINTS];
        p1[0] = 77;
        p1[WAVEFORM_POINTS - 1] = 222;
        let encoded = tonewise_sync::WaveformArchive::encode(&[(h1, p1)]);
        std::fs::write(&wf_path, &encoded).unwrap();
        let hex: String = h1.iter().map(|b| format!("{b:02x}")).collect();
        let wf_str = wf_path.to_str().unwrap();
        let first = lookup_waveform_bytes_path_impl(wf_str, &hex).unwrap();
        let second = lookup_waveform_bytes_path_impl(wf_str, &hex).unwrap();
        assert_eq!(first, Some(p1));
        assert_eq!(second, Some(p1));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn classical_dispatch_json_handles_all_core_ops() {
        let is_c: bool = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"is_classical_track","genre":"Classical","title":"Track 1"}"#,
        ))
        .unwrap();
        assert!(is_c);

        let split: serde_json::Value = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"split_work_and_movement","raw_title":"Piano Sonata No. 14, Op. 27: 1. Adagio"}"#,
        ))
        .unwrap();
        assert_eq!(split["work"], "Piano Sonata No. 14, Op. 27");
        assert_eq!(split["movement"], "Adagio");
        assert_eq!(split["movement_number"], 1);

        let abbr: String = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"abbreviate_ensemble","name":"Bavarian Radio Symphony Orchestra"}"#,
        ))
        .unwrap();
        assert_eq!(abbr, "BRSO");

        let abbr_fallback: String = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"abbreviate_ensemble","name":"Example Radio Symphony Orchestra"}"#,
        ))
        .unwrap();
        assert_eq!(abbr_fallback, "Example RSO");

        let batch: Vec<serde_json::Value> = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"batch_analyze_tracks","tracks":[{"genre":"Classical","composer":"Ludwig van Beethoven","title":"Symphony No. 5: I. Allegro"}]}"#,
        ))
        .unwrap();
        assert_eq!(batch.len(), 1);
        assert_eq!(batch[0]["is_classical"], true);
        assert_eq!(batch[0]["era"], "classical");
        assert_eq!(batch[0]["form"], "symphonies");
        assert_eq!(batch[0]["movement_number"], 1);

        let err: serde_json::Value = serde_json::from_str(&classical_dispatch_json_impl(
            r#"{"op":"does_not_exist"}"#,
        ))
        .unwrap();
        assert!(err["error"].as_str().is_some());
    }
}

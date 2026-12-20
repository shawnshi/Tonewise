use lofty::config::{ParseOptions, ParsingMode, WriteOptions};
use lofty::file::{AudioFile, TaggedFileExt};
use lofty::probe::Probe;
use lofty::tag::{Accessor, ItemKey, Tag};
use rayon::prelude::*;
use rusqlite::Connection;
use serde::Serialize;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::io::BufReader;
use std::path::{Path, PathBuf};
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use tonewise_dsp_core::{AudioAnalysisResult, analyze_audio_file};
use tonewise_metadata::{
    DjEnergy, DjVocals, TempoBucket, is_classical_track, normalize_album_artist,
    normalize_dj_scenes, normalize_genre, normalize_year, parse_roman_numeral,
    split_artists_preserving_whitelist, split_composers_preserving_whitelist, split_multi_value,
    split_work_and_movement,
};
use tonewise_rules::{MoodDictionary, dj_scene_bitmask};
use tonewise_sync::{
    AudioFrameFingerprint, WaveformArchive, WaveformArchiveIndex, compute_audio_frame_fingerprint,
    normalize_m3u8_path,
};
use walkdir::WalkDir;

const MANIFEST_SCHEMA_SQL: &str = include_str!("../../../../protocol/schemas/manifest.sql");

const AUDIO_EXTENSIONS: &[&str] = &[
    "flac", "mp3", "m4a", "mp4", "alac", "aac", "ogg", "opus", "wav", "aiff", "aif", "dsf", "dff",
];

#[derive(Debug, Clone)]
pub struct ScannedTrackRecord {
    pub track_uid: String,
    pub audio_frame_blake3: [u8; 32],
    pub header_blake3: [u8; 32],
    pub header_size: u64,
    pub padding_bytes: u64,
    pub rel_path: String,
    pub file_size: u64,
    pub mtime_ms: u64,
    pub analysis: AudioAnalysisResult,
    pub title: String,
    pub album: Option<String>,
    pub album_artist: Option<String>,
    pub artists: Vec<String>,
    pub composers: Vec<String>,
    pub conductors: Vec<String>,
    pub work_name: Option<String>,
    pub movement_name: Option<String>,
    pub movement_number: Option<u32>,
    pub disc_number: u32,
    pub track_number: u32,
    pub publisher: Option<String>,
    pub genre: Option<String>,
    pub year: Option<u16>,
    pub original_date: Option<String>,
    pub release_type: Option<String>,
    pub replaygain_track_db: Option<f32>,
    pub replaygain_album_db: Option<f32>,
    pub replaygain_peak: Option<f32>,
    pub dj_scene: Vec<String>,
    pub dj_vocals: Option<DjVocals>,
    pub dj_energy: Option<DjEnergy>,
    pub tempo_bpm: Option<f32>,
    pub tempo_bucket: Option<TempoBucket>,
    pub moods: Vec<String>,
    pub artists_json: String,
    pub composers_json: String,
    pub conductors_json: String,
    pub dj_scene_json: String,
    pub mood_json: String,
    pub dj_scene_mask: u8,
    pub mood_cluster_mask: u64,
    pub tempo_backfilled: bool,
    pub replaygain_backfilled: bool,
}

#[derive(Debug, Clone)]
struct ExistingManifestRow {
    track_uid: String,
    audio_frame_blake3: [u8; 32],
    file_size: u64,
    mtime_ms: u64,
    waveform_offset: Option<i64>,
}

#[derive(Debug, Serialize)]
pub struct ScanSummary {
    pub scanned_tracks: usize,
    pub tempo_backfilled: usize,
    pub replaygain_backfilled: usize,
    pub waveforms_bytes: usize,
    pub elapsed_ms: u128,
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() <= 1 {
        print_banner();
        return;
    }

    match args[1].as_str() {
        "--version" | "-V" => println!("tonewise-cli {}", env!("CARGO_PKG_VERSION")),
        "scan" => {
            if let Err(e) = cmd_scan(&args[2..]) {
                eprintln!("scan error: {e}");
                std::process::exit(1);
            }
        }
        "export-usb" => {
            if let Err(e) = cmd_export_usb(&args[2..]) {
                eprintln!("export-usb error: {e}");
                std::process::exit(1);
            }
        }
        "--help" | "-h" | "help" => print_usage(),
        other => {
            eprintln!("Unknown command: {other}");
            print_usage();
            std::process::exit(2);
        }
    }
}

fn print_banner() {
    println!(
        "tonewise-cli {} | mood_clusters={} | artist_whitelist={}",
        env!("CARGO_PKG_VERSION"),
        MoodDictionary::global().cluster_count(),
        tonewise_metadata::artist_whitelist().len(),
    );
}

fn print_usage() {
    println!(
        "Tonewise Offline Curation & Sync CLI ({})

USAGE:
  tonewise-cli scan <MUSIC_DIR> [--out <TONEWISE_DIR>] [--threads <N>] [--write-tags] [--fast]
  tonewise-cli export-usb <PLAYLIST_OR_DIR> <DEST_DIR> [--music-root <SRC_ROOT>]",
        env!("CARGO_PKG_VERSION")
    );
}

fn cmd_scan(args: &[String]) -> Result<(), String> {
    let mut music_dir: Option<PathBuf> = None;
    let mut out_dir: Option<PathBuf> = None;
    let mut threads: Option<usize> = None;
    let mut write_tags = false;
    let mut fast_mode = false;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--out" => {
                i += 1;
                out_dir = Some(PathBuf::from(
                    args.get(i).ok_or("--out requires a directory path")?,
                ));
            }
            "--threads" => {
                i += 1;
                let n: usize = args
                    .get(i)
                    .ok_or("--threads requires an integer")?
                    .parse()
                    .map_err(|e| format!("invalid --threads value: {e}"))?;
                threads = Some(n);
            }
            "--write-tags" => write_tags = true,
            "--fast" => fast_mode = true,
            arg if !arg.starts_with('-') && music_dir.is_none() => {
                music_dir = Some(PathBuf::from(arg));
            }
            unknown => return Err(format!("unexpected argument: {unknown}")),
        }
        i += 1;
    }

    let music_root = music_dir.ok_or("missing <MUSIC_DIR>")?;
    let tonewise_dir = out_dir.unwrap_or_else(|| music_root.join(".tonewise"));

    let default_threads = std::thread::available_parallelism()
        .map(|n| n.get() / 2)
        .unwrap_or(4)
        .clamp(2, 8);
    let target_threads = threads.map(|n| n.max(1)).unwrap_or(default_threads);
    let _ = rayon::ThreadPoolBuilder::new()
        .num_threads(target_threads)
        .build_global();

    let summary = scan_library_with_options(&music_root, &tonewise_dir, write_tags, fast_mode)?;
    println!("{}", serde_json::to_string_pretty(&summary).unwrap());
    Ok(())
}

pub fn scan_library(
    music_root: &Path,
    tonewise_dir: &Path,
    write_tags: bool,
) -> Result<ScanSummary, String> {
    scan_library_with_options(music_root, tonewise_dir, write_tags, false)
}

pub fn scan_library_with_options(
    music_root: &Path,
    tonewise_dir: &Path,
    write_tags: bool,
    fast_mode: bool,
) -> Result<ScanSummary, String> {
    if !music_root.is_dir() {
        return Err(format!("music directory not found: {}", music_root.display()));
    }
    let start = Instant::now();

    let mut audio_files: Vec<PathBuf> = WalkDir::new(music_root)
        .follow_links(false)
        .into_iter()
        .filter_entry(|e| {
            let name = e.file_name().to_string_lossy();
            !(e.file_type().is_dir() && name.starts_with('.'))
        })
        .filter_map(Result::ok)
        .filter(|e| e.file_type().is_file() && is_audio_file(e.path()))
        .map(|e| e.into_path())
        .collect();
    audio_files.sort();

    let db_path = tonewise_dir.join("manifest.db");
    let existing_by_rel = if db_path.is_file() {
        read_existing_manifest_index(&db_path).unwrap_or_default()
    } else {
        HashMap::new()
    };

    let mut seen_rel_paths: HashSet<String> = HashSet::with_capacity(audio_files.len());
    let mut kept_rows: Vec<ExistingManifestRow> = Vec::new();
    let mut kept_hashes: HashSet<[u8; 32]> = HashSet::new();
    let mut to_process: Vec<PathBuf> = Vec::new();

    for path in audio_files {
        let rel_path = path
            .strip_prefix(music_root)
            .unwrap_or(&path)
            .to_string_lossy()
            .replace('\\', "/");
        seen_rel_paths.insert(rel_path.clone());

        if let Some(existing) = existing_by_rel.get(&rel_path)
            && let Ok(meta) = fs::metadata(&path)
        {
            let file_size = meta.len();
            let mtime_ms = meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                .map(|d| d.as_millis() as u64)
                .unwrap_or(0);
            let wf_ok = fast_mode || existing.waveform_offset.is_some();
            if existing.file_size == file_size && existing.mtime_ms == mtime_ms && wf_ok {
                if kept_hashes.insert(existing.audio_frame_blake3) {
                    kept_rows.push(existing.clone());
                }
                continue;
            }
        }
        to_process.push(path);
    }

    let results: Vec<Result<ScannedTrackRecord, String>> = to_process
        .par_iter()
        .map(|path| process_single_track(music_root, path, write_tags, fast_mode))
        .collect();

    let mut tracks = Vec::with_capacity(results.len());
    for res in results {
        match res {
            Ok(rec) => tracks.push(rec),
            Err(e) => eprintln!("warning: skipping file: {e}"),
        }
    }

    let mut seen_uids = kept_hashes;
    tracks.retain(|t| seen_uids.insert(t.audio_frame_blake3));

    fs::create_dir_all(tonewise_dir)
        .map_err(|e| format!("failed to create {}: {e}", tonewise_dir.display()))?;

    let version_json = serde_json::json!({
        "schema_version": 1,
        "min_core_version": env!("CARGO_PKG_VERSION"),
    });
    fs::write(
        tonewise_dir.join("protocol_version.json"),
        serde_json::to_string_pretty(&version_json).unwrap() + "\n",
    )
    .map_err(|e| format!("failed writing protocol_version.json: {e}"))?;

    let wf_path = tonewise_dir.join("waveforms.bin");
    let mut existing_wf_map: HashMap<[u8; 16], [u8; 150]> = HashMap::new();
    let existing_wf_len = fs::metadata(&wf_path).map(|m| m.len()).unwrap_or(0);
    let need_wf_rebuild = !fast_mode && (!tracks.is_empty() || existing_wf_len <= 12);

    let (waveforms_bytes, wf_offset_by_prefix) = if need_wf_rebuild {
        if existing_wf_len > 12
            && let Ok(mut f) = fs::File::open(&wf_path)
            && let Ok(entries) = WaveformArchiveIndex::read_all_entries(&mut f)
        {
            existing_wf_map.reserve(entries.len());
            for (pref, pts) in entries {
                existing_wf_map.insert(pref, pts);
            }
        }

        let mut merged_entries: Vec<([u8; 16], [u8; 150])> =
            Vec::with_capacity(kept_rows.len() + tracks.len());
        for k in &kept_rows {
            let mut pref = [0u8; 16];
            pref.copy_from_slice(&k.audio_frame_blake3[..16]);
            if let Some(pts) = existing_wf_map.get(&pref) {
                merged_entries.push((pref, *pts));
            }
        }
        for t in &tracks {
            if !t.analysis.waveform_150.is_empty() {
                let mut pref = [0u8; 16];
                pref.copy_from_slice(&t.audio_frame_blake3[..16]);
                let mut pts = [0u8; 150];
                let len = t.analysis.waveform_150.len().min(150);
                pts[..len].copy_from_slice(&t.analysis.waveform_150[..len]);
                merged_entries.push((pref, pts));
            }
        }

        let waveforms_bin = WaveformArchive::encode_prefixes(&merged_entries);
        let len = waveforms_bin.len();
        fs::write(&wf_path, &waveforms_bin)
            .map_err(|e| format!("failed writing waveforms.bin: {e}"))?;

        let mut prefixes: Vec<[u8; 16]> = merged_entries.iter().map(|(p, _)| *p).collect();
        prefixes.sort_unstable();
        prefixes.dedup();
        let payload_base = 12usize + prefixes.len() * 20usize;
        let offsets: HashMap<[u8; 16], i64> = prefixes
            .iter()
            .enumerate()
            .map(|(sorted_idx, prefix)| (*prefix, (payload_base + sorted_idx * 150) as i64))
            .collect();
        (len, offsets)
    } else {
        (existing_wf_len as usize, HashMap::new())
    };

    write_manifest_db(
        &db_path,
        &tracks,
        &kept_rows,
        &seen_rel_paths,
        &wf_offset_by_prefix,
        true,
    )?;

    let tempo_backfilled = tracks.iter().filter(|t| t.tempo_backfilled).count();
    let replaygain_backfilled = tracks.iter().filter(|t| t.replaygain_backfilled).count();

    Ok(ScanSummary {
        scanned_tracks: kept_rows.len() + tracks.len(),
        tempo_backfilled,
        replaygain_backfilled,
        waveforms_bytes,
        elapsed_ms: start.elapsed().as_millis(),
    })
}

fn read_existing_manifest_index(db_path: &Path) -> Result<HashMap<String, ExistingManifestRow>, String> {
    let conn = Connection::open_with_flags(
        db_path,
        rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY | rusqlite::OpenFlags::SQLITE_OPEN_NO_MUTEX,
    )
    .map_err(|e| format!("open manifest ro failed: {e}"))?;
    let mut stmt = conn
        .prepare("SELECT track_uid, audio_frame_blake3, rel_path, file_size, mtime_ms, waveform_offset FROM tracks")
        .map_err(|e| format!("prepare existing index failed: {e}"))?;
    let mut map = HashMap::new();
    let rows = stmt
        .query_map([], |r| {
            let uid: String = r.get(0)?;
            let af_blob: Vec<u8> = r.get(1)?;
            let rel: String = r.get(2)?;
            let fsize: i64 = r.get(3)?;
            let mtime: i64 = r.get(4)?;
            let wf_off: Option<i64> = r.get(5)?;
            Ok((uid, af_blob, rel, fsize, mtime, wf_off))
        })
        .map_err(|e| format!("query existing index failed: {e}"))?;
    for row in rows.flatten() {
        let (uid, af_blob, rel, fsize, mtime, wf_off) = row;
        if af_blob.len() == 32 && fsize >= 0 && mtime >= 0 {
            let mut af = [0u8; 32];
            af.copy_from_slice(&af_blob);
            map.insert(
                rel,
                ExistingManifestRow {
                    track_uid: uid,
                    audio_frame_blake3: af,
                    file_size: fsize as u64,
                    mtime_ms: mtime as u64,
                    waveform_offset: wf_off,
                },
            );
        }
    }
    Ok(map)
}

fn process_single_track(
    music_root: &Path,
    path: &Path,
    write_tags: bool,
    fast_mode: bool,
) -> Result<ScannedTrackRecord, String> {
    let rel_path = path
        .strip_prefix(music_root)
        .unwrap_or(path)
        .to_string_lossy()
        .replace('\\', "/");

    let ext_lower = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    let is_dsd = matches!(ext_lower.as_str(), "dsf" | "dff");

    let read_opts = |read_props: bool| {
        ParseOptions::new()
            .read_properties(read_props)
            .read_cover_art(write_tags)
            .parsing_mode(ParsingMode::Relaxed)
    };
    let mut tagged = match Probe::open(path).and_then(|p| p.options(read_opts(true)).read()) {
        Ok(t) => Some(t),
        Err(first_err) => match Probe::open(path).and_then(|p| p.options(read_opts(false)).read()) {
            Ok(t) => Some(t),
            Err(_) if is_dsd => None,
            Err(_) => return Err(format!("{}: lofty read failed: {first_err}", path.display())),
        },
    };

    let dsd_fallback_analysis = |codec: &str| AudioAnalysisResult {
        codec: codec.to_string(),
        duration_ms: 0,
        sample_rate_hz: 2_822_400,
        bit_depth: Some(1),
        bitrate_kbps: None,
        waveform_150: Vec::new(),
        estimated_bpm: None,
        tempo_bucket: None,
        replaygain_track_db: None,
        peak_linear: 0.0,
        bpm_confidence: None,
        gated_lufs: None,
        short_term_p95_lufs: None,
        dynamic_range_db: None,
        vocal_likelihood: None,
        spectral_brightness: None,
        onset_rate_hz: None,
        tonal_stability: None,
    };

    let analysis = if fast_mode {
        if let Some(ref t) = tagged {
            let props = t.properties();
            AudioAnalysisResult {
                codec: canonical_codec_name(Some(t.file_type()), &ext_lower),
                duration_ms: props.duration().as_millis() as u64,
                sample_rate_hz: props.sample_rate().unwrap_or(44100),
                bit_depth: props.bit_depth().map(|b| b as u32),
                bitrate_kbps: props.audio_bitrate().or_else(|| props.overall_bitrate()),
                waveform_150: Vec::new(),
                estimated_bpm: None,
                tempo_bucket: None,
                replaygain_track_db: None,
                peak_linear: 0.0,
                bpm_confidence: None,
                gated_lufs: None,
                short_term_p95_lufs: None,
                dynamic_range_db: None,
                vocal_likelihood: None,
                spectral_brightness: None,
                onset_rate_hz: None,
                tonal_stability: None,
            }
        } else {
            dsd_fallback_analysis(&ext_lower)
        }
    } else {
        match analyze_audio_file(path) {
            Ok(mut res) => {
                if let Some(ref t) = tagged {
                    res.codec = canonical_codec_name(Some(t.file_type()), &ext_lower);
                } else if !ext_lower.is_empty() {
                    res.codec = ext_lower.clone();
                }
                res
            }
            Err(_) if is_dsd => dsd_fallback_analysis(&ext_lower),
            Err(e) => return Err(format!("{}: analysis failed: {e}", path.display())),
        }
    };

    let primary_tag = tagged
        .as_ref()
        .and_then(|t| t.primary_tag().or_else(|| t.first_tag()));

    let fallback_title = path
        .file_stem()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_else(|| "Unknown".to_string());
    let title = primary_tag
        .and_then(|t| t.title().map(|s| s.to_string()))
        .unwrap_or(fallback_title);
    let album = primary_tag.and_then(|t| t.album().map(|s| s.to_string()));
    let raw_genres: Vec<&str> = primary_tag
        .map(|t| t.get_strings(&ItemKey::Genre).collect())
        .unwrap_or_default();
    let genre = if !raw_genres.is_empty() {
        let norm = normalize_genre(&raw_genres.join("; "));
        if norm.is_empty() { None } else { Some(norm) }
    } else {
        primary_tag
            .and_then(|t| t.genre())
            .map(|s| normalize_genre(&s))
            .filter(|s| !s.is_empty())
    };

    let mut album_artist = None;
    let mut raw_artists = Vec::new();
    let mut composers = Vec::new();
    let mut conductors = Vec::new();
    let mut work_name = None;
    let mut movement_name = None;
    let mut movement_number = None;
    let disc_number = primary_tag.and_then(|t| t.disk()).unwrap_or(0);
    let track_number = primary_tag.and_then(|t| t.track()).unwrap_or(0);
    let mut publisher = primary_tag.and_then(|t| {
        t.get_string(&ItemKey::Publisher)
            .or_else(|| t.get_string(&ItemKey::Label))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
    });
    let mut year = primary_tag.and_then(|t| t.year()).map(|y| y as u16);
    let mut original_date = None;
    let mut release_type = None;
    let mut rg_track = None;
    let mut rg_album = None;
    let mut rg_peak = None;
    let mut dj_scene = Vec::new();
    let mut dj_vocals = None;
    let mut dj_energy = None;
    let mut tempo_bpm = None;
    let mut moods = Vec::new();

    if let Some(tag) = primary_tag {
        album_artist = tag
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
        for item in tag.get_strings(&ItemKey::TrackArtists) {
            raw_artists.extend(split_artists_preserving_whitelist(item));
        }
        if raw_artists.is_empty()
            && let Some(a) = tag.artist()
        {
            raw_artists = split_artists_preserving_whitelist(&a);
        }

        for item in tag.get_strings(&ItemKey::Composer) {
            composers.extend(split_composers_preserving_whitelist(item));
        }
        for item in tag.get_strings(&ItemKey::Conductor) {
            conductors.extend(split_artists_preserving_whitelist(item));
        }
        work_name = tag
            .get_string(&ItemKey::Work)
            .or_else(|| tag.get_string(&ItemKey::ContentGroup))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string);
        movement_name = tag
            .get_string(&ItemKey::Movement)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string);
        movement_number = tag
            .get_string(&ItemKey::MovementNumber)
            .and_then(parse_movement_number);

        original_date = tag
            .get_string(&ItemKey::OriginalReleaseDate)
            .or_else(|| tag.get_string(&ItemKey::RecordingDate))
            .map(str::to_string);
        if year.is_none()
            && let Some(ref d) = original_date
        {
            year = normalize_year(d);
        }
        release_type = tag
            .get_string(&ItemKey::FlagCompilation)
            .filter(|v| v.trim() == "1")
            .map(|_| "compilation".to_string());

        rg_track = tag
            .get_string(&ItemKey::ReplayGainTrackGain)
            .and_then(parse_gain_db);
        rg_album = tag
            .get_string(&ItemKey::ReplayGainAlbumGain)
            .and_then(parse_gain_db);
        rg_peak = tag
            .get_string(&ItemKey::ReplayGainTrackPeak)
            .and_then(|s| s.trim().parse::<f32>().ok());

        tempo_bpm = tag
            .get_string(&ItemKey::Bpm)
            .or_else(|| tag.get_string(&ItemKey::IntegerBpm))
            .and_then(|s| s.trim().parse::<f32>().ok());
        for m in tag.get_strings(&ItemKey::Mood) {
            moods.extend(split_multi_value(m));
        }

        // Unknown/custom TXXX or Vorbis keys (DJ_SCENE / DJ_VOCALS / DJ_ENERGY / TEMPO)
        for item in tag.items() {
            let desc = match item.key() {
                ItemKey::Unknown(k) => k.to_ascii_uppercase(),
                _ => continue,
            };
            let Some(val) = item.value().text() else {
                continue;
            };
            match desc.as_str() {
                "DJ_SCENE" => dj_scene.extend(normalize_dj_scenes(val)),
                "DJ_VOCALS" => {
                    if let Some(parsed) = DjVocals::parse(val) {
                        dj_vocals = Some(parsed);
                    }
                }
                "DJ_ENERGY" => {
                    if let Some(parsed) = DjEnergy::parse(val) {
                        dj_energy = Some(parsed);
                    }
                }
                "TEMPO" if tempo_bpm.is_none() => {
                    if let Ok(b) = val.trim().parse::<f32>() {
                        tempo_bpm = Some(b);
                    }
                }
                "WORK" | "GROUPING" | "CONTENTGROUP" if work_name.is_none() => {
                    let trimmed = val.trim();
                    if !trimmed.is_empty() {
                        work_name = Some(trimmed.to_string());
                    }
                }
                "MOVEMENT" | "MOVEMENTNAME" if movement_name.is_none() => {
                    let trimmed = val.trim();
                    if !trimmed.is_empty() {
                        movement_name = Some(trimmed.to_string());
                    }
                }
                "MOVEMENTNUMBER" if movement_number.is_none() => {
                    movement_number = parse_movement_number(val);
                }
                "COMPOSER" if composers.is_empty() => {
                    composers.extend(split_composers_preserving_whitelist(val));
                }
                "CONDUCTOR" if conductors.is_empty() => {
                    conductors.extend(split_artists_preserving_whitelist(val));
                }
                "REPLAYGAIN_ALBUM_GAIN" if rg_album.is_none() => {
                    rg_album = parse_gain_db(val);
                }
                "REPLAYGAIN_TRACK_GAIN" if rg_track.is_none() => {
                    rg_track = parse_gain_db(val);
                }
                "PUBLISHER" | "LABEL" | "ORGANIZATION" if publisher.is_none() => {
                    let trimmed = val.trim();
                    if !trimmed.is_empty() {
                        publisher = Some(trimmed.to_string());
                    }
                }
                _ => {}
            }
        }
    }

    let mut tempo_backfilled = false;
    if tempo_bpm.is_none()
        && let Some(est) = analysis.estimated_bpm
    {
        tempo_bpm = Some(est);
        tempo_backfilled = true;
    }
    let tempo_bucket = tempo_bpm.and_then(tonewise_metadata::bpm_to_tempo_bucket);

    let mut replaygain_backfilled = false;
    if rg_track.is_none()
        && let Some(est_rg) = analysis.replaygain_track_db
    {
        rg_track = Some(est_rg);
        rg_peak = Some(analysis.peak_linear);
        replaygain_backfilled = true;
    }

    if write_tags
        && (tempo_backfilled || replaygain_backfilled)
        && let Some(ref mut tf) = tagged
    {
        let tag_type = tf.primary_tag_type();
        if tf.primary_tag_mut().is_none() {
            tf.insert_tag(Tag::new(tag_type));
        }
        if let Some(tag) = tf.primary_tag_mut() {
            if tempo_backfilled && let Some(bpm) = tempo_bpm {
                tag.insert_text(ItemKey::Bpm, format!("{bpm:.1}"));
            }
            if replaygain_backfilled && let Some(gain) = rg_track {
                tag.insert_text(ItemKey::ReplayGainTrackGain, format!("{gain:+.2} dB"));
                if let Some(pk) = rg_peak {
                    tag.insert_text(ItemKey::ReplayGainTrackPeak, format!("{pk:.6}"));
                }
            }
        }
        save_tagged_file_atomically(path, tf)?;
    }

    let genre_str = genre.as_deref().unwrap_or("");
    let primary_composer = composers.first().map(String::as_str);
    let primary_conductor = conductors.first().map(String::as_str);
    if is_classical_track(
        genre_str,
        work_name.as_deref(),
        primary_composer,
        primary_conductor,
        &title,
    ) && (work_name.is_none() || movement_name.is_none() || movement_number.is_none())
    {
        let parsed = split_work_and_movement(
            &title,
            work_name.as_deref(),
            movement_name.as_deref(),
            movement_number,
        );
        if work_name.is_none() && !parsed.work.is_empty() {
            work_name = Some(parsed.work);
        }
        if movement_name.is_none() && !parsed.movement.is_empty() {
            movement_name = Some(parsed.movement);
        }
        if movement_number.is_none() {
            movement_number = parsed.movement_number;
        }
    }

    let fp = compute_fingerprint_from_path(path)?;
    let audio_frame_blake3 = hex_to_32(&fp.audio_frame_blake3_hex)
        .ok_or_else(|| "invalid blake3 hex".to_string())?;
    let header_blake3 =
        hex_to_32(&fp.header_blake3_hex).ok_or_else(|| "invalid header blake3 hex".to_string())?;
    let padding_bytes = fp.padding_bytes;

    let meta = fs::metadata(path).map_err(|e| format!("{}: metadata failed: {e}", path.display()))?;
    let mtime_ms = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0);

    dedup_preserve_order(&mut dj_scene);
    dedup_preserve_order(&mut moods);

    let serialize_vec = |v: &[String]| -> String {
        if v.is_empty() {
            "[]".to_string()
        } else {
            serde_json::to_string(v).unwrap()
        }
    };
    let artists_json = serialize_vec(&raw_artists);
    let composers_json = serialize_vec(&composers);
    let conductors_json = serialize_vec(&conductors);
    let dj_scene_json = serialize_vec(&dj_scene);
    let mood_json = serialize_vec(&moods);
    let dj_scene_mask = dj_scene_bitmask(&dj_scene);
    let mood_cluster_mask = MoodDictionary::global().resolve_cluster_bitmask(&moods);

    Ok(ScannedTrackRecord {
        track_uid: fp.audio_frame_blake3_hex.clone(),
        audio_frame_blake3,
        header_blake3,
        header_size: fp.header_size,
        padding_bytes,
        rel_path,
        file_size: fp.file_size,
        mtime_ms,
        analysis,
        title,
        album,
        album_artist,
        artists: raw_artists,
        composers,
        conductors,
        work_name,
        movement_name,
        movement_number,
        disc_number,
        track_number,
        publisher,
        genre,
        year,
        original_date,
        release_type,
        replaygain_track_db: rg_track,
        replaygain_album_db: rg_album,
        replaygain_peak: rg_peak,
        dj_scene,
        dj_vocals,
        dj_energy,
        tempo_bpm,
        tempo_bucket,
        moods,
        artists_json,
        composers_json,
        conductors_json,
        dj_scene_json,
        mood_json,
        dj_scene_mask,
        mood_cluster_mask,
        tempo_backfilled,
        replaygain_backfilled,
    })
}

fn save_tagged_file_atomically(
    path: &Path,
    tagged: &lofty::file::TaggedFile,
) -> Result<(), String> {
    use std::sync::atomic::{AtomicU64, Ordering};

    static TEMP_SEQ: AtomicU64 = AtomicU64::new(0);
    let seq = TEMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let base_name = path
        .file_name()
        .map(|n| n.to_string_lossy().to_string())
        .unwrap_or_else(|| "audio".to_string());
    let tmp_path = parent.join(format!("{base_name}.twtmp.{pid}.{seq}"));

    use lofty::tag::TagExt;

    fs::copy(path, &tmp_path)
        .map_err(|e| format!("{}: temp copy failed: {e}", path.display()))?;
    let save_res = if let Some(primary) = tagged.primary_tag() {
        primary.save_to_path(&tmp_path, WriteOptions::default())
    } else {
        tagged.save_to_path(&tmp_path, WriteOptions::default())
    };
    if let Err(e) = save_res {
        let _ = fs::remove_file(&tmp_path);
        return Err(format!("{}: tag writeback failed: {e}", path.display()));
    }
    if let Ok(f) = fs::File::open(&tmp_path) {
        let _ = f.sync_data();
    }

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

        let bak_path = parent.join(format!("{base_name}.twbak.{pid}.{seq}"));
        let _ = fs::remove_file(&bak_path);
        if let Err(e) = fs::rename(path, &bak_path) {
            let _ = fs::remove_file(&tmp_path);
            return Err(format!("{}: backup rename failed: {e}", path.display()));
        }
        if let Err(e) = fs::rename(&tmp_path, path) {
            let _ = fs::rename(&bak_path, path);
            let _ = fs::remove_file(&tmp_path);
            return Err(format!("{}: atomic replace failed: {e}", path.display()));
        }
        let _ = fs::remove_file(&bak_path);
        Ok(())
    }

    #[cfg(not(windows))]
    {
        if let Err(e) = fs::rename(&tmp_path, path) {
            let _ = fs::remove_file(&tmp_path);
            return Err(format!("{}: atomic rename failed: {e}", path.display()));
        }
        Ok(())
    }
}

fn ensure_manifest_v3_schema(conn: &Connection) -> Result<(), String> {
    let current_ver: Option<String> = conn
        .query_row(
            "SELECT value FROM schema_meta WHERE key = 'schema_version'",
            [],
            |r| r.get(0),
        )
        .ok();
    if current_ver.as_deref() == Some("3") {
        return Ok(());
    }

    let mut existing = HashSet::new();
    {
        let mut stmt = conn
            .prepare("SELECT name FROM pragma_table_info('tracks')")
            .map_err(|e| format!("pragma_table_info failed: {e}"))?;
        let rows = stmt
            .query_map([], |r| r.get::<_, String>(0))
            .map_err(|e| format!("pragma query failed: {e}"))?;
        for col in rows.flatten() {
            existing.insert(col.to_ascii_lowercase());
        }
    }

    if existing.is_empty() {
        return Ok(());
    }

    let upgrade_cols: &[(&str, &str)] = &[
        ("disc_number", "ALTER TABLE tracks ADD COLUMN disc_number INTEGER NOT NULL DEFAULT 0"),
        ("track_number", "ALTER TABLE tracks ADD COLUMN track_number INTEGER NOT NULL DEFAULT 0"),
        ("publisher", "ALTER TABLE tracks ADD COLUMN publisher TEXT"),
        ("legacy_play_count", "ALTER TABLE tracks ADD COLUMN legacy_play_count INTEGER NOT NULL DEFAULT 0"),
        ("lastfm_pulled_count", "ALTER TABLE tracks ADD COLUMN lastfm_pulled_count INTEGER NOT NULL DEFAULT 0"),
        ("local_unsynced_expired_count", "ALTER TABLE tracks ADD COLUMN local_unsynced_expired_count INTEGER NOT NULL DEFAULT 0"),
        ("dj_scene_mask", "ALTER TABLE tracks ADD COLUMN dj_scene_mask INTEGER NOT NULL DEFAULT 0"),
        ("mood_cluster_mask", "ALTER TABLE tracks ADD COLUMN mood_cluster_mask INTEGER NOT NULL DEFAULT 0"),
    ];
    for (col, sql) in upgrade_cols {
        if !existing.contains(*col) {
            conn.execute_batch(sql)
                .map_err(|e| format!("manifest v3 alter column {col} failed: {e}"))?;
        }
    }

    conn.execute_batch(
        "CREATE INDEX IF NOT EXISTS idx_tracks_rel_path ON tracks (rel_path);
         CREATE INDEX IF NOT EXISTS idx_tracks_rel_path_stat ON tracks (rel_path, file_size, mtime_ms, waveform_offset);
         CREATE INDEX IF NOT EXISTS idx_tracks_album ON tracks (album);
         CREATE INDEX IF NOT EXISTS idx_tracks_album_order ON tracks (album, disc_number, track_number);
         CREATE INDEX IF NOT EXISTS idx_tracks_genre ON tracks (genre);
         CREATE INDEX IF NOT EXISTS idx_tracks_energy ON tracks (dj_energy);
         CREATE INDEX IF NOT EXISTS idx_tracks_vocals ON tracks (dj_vocals);
         CREATE INDEX IF NOT EXISTS idx_tracks_tempo_bucket ON tracks (tempo_bucket);
         CREATE INDEX IF NOT EXISTS idx_tracks_rating ON tracks (rating);
         CREATE INDEX IF NOT EXISTS idx_tracks_year ON tracks (year);
         CREATE INDEX IF NOT EXISTS idx_tracks_play_count ON tracks (play_count_total);
         CREATE INDEX IF NOT EXISTS idx_tracks_scene_mask ON tracks (dj_scene_mask);
         CREATE INDEX IF NOT EXISTS idx_tracks_mood_mask ON tracks (mood_cluster_mask);
         CREATE INDEX IF NOT EXISTS idx_tracks_work ON tracks (album_artist, work_name);
         CREATE INDEX IF NOT EXISTS idx_tracks_work_name ON tracks (work_name);
         CREATE INDEX IF NOT EXISTS idx_tracks_last_played ON tracks (last_played_ts);
         CREATE INDEX IF NOT EXISTS idx_tracks_pending_wf ON tracks (track_uid) WHERE waveform_offset IS NULL;
         CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts5(
             title, album, album_artist, artists_json, composers_json, conductors_json,
             work_name, movement_name, genre, publisher,
             content='tracks', content_rowid='rowid',
             tokenize='unicode61 remove_diacritics 2'
         );
         CREATE TRIGGER IF NOT EXISTS tracks_ai AFTER INSERT ON tracks BEGIN
             INSERT INTO tracks_fts(
                 rowid, title, album, album_artist, artists_json, composers_json,
                 conductors_json, work_name, movement_name, genre, publisher
             ) VALUES (
                 new.rowid, new.title, new.album, new.album_artist, new.artists_json, new.composers_json,
                 new.conductors_json, new.work_name, new.movement_name, new.genre, new.publisher
             );
         END;
         CREATE TRIGGER IF NOT EXISTS tracks_ad AFTER DELETE ON tracks BEGIN
             INSERT INTO tracks_fts(
                 tracks_fts, rowid, title, album, album_artist, artists_json, composers_json,
                 conductors_json, work_name, movement_name, genre, publisher
             ) VALUES (
                 'delete', old.rowid, old.title, old.album, old.album_artist, old.artists_json, old.composers_json,
                 old.conductors_json, old.work_name, old.movement_name, old.genre, old.publisher
             );
         END;
         CREATE TRIGGER IF NOT EXISTS tracks_au AFTER UPDATE OF
             title, album, album_artist, artists_json, composers_json,
             conductors_json, work_name, movement_name, genre, publisher
         ON tracks BEGIN
             INSERT INTO tracks_fts(
                 tracks_fts, rowid, title, album, album_artist, artists_json, composers_json,
                 conductors_json, work_name, movement_name, genre, publisher
             ) VALUES (
                 'delete', old.rowid, old.title, old.album, old.album_artist, old.artists_json, old.composers_json,
                 old.conductors_json, old.work_name, old.movement_name, old.genre, old.publisher
             );
             INSERT INTO tracks_fts(
                 rowid, title, album, album_artist, artists_json, composers_json,
                 conductors_json, work_name, movement_name, genre, publisher
             ) VALUES (
                 new.rowid, new.title, new.album, new.album_artist, new.artists_json, new.composers_json,
                 new.conductors_json, new.work_name, new.movement_name, new.genre, new.publisher
             );
         END;",
    )
    .map_err(|e| format!("manifest v3 index/fts init failed: {e}"))?;

    // Backfill bitmasks for upgraded v1/v2 rows and rebuild FTS5 index once.
    {
        let mut updates: Vec<(String, i64, i64)> = Vec::new();
        let dict = MoodDictionary::global();
        let mut q = conn
            .prepare("SELECT track_uid, dj_scene_json, mood_json FROM tracks WHERE dj_scene_json <> '[]' OR mood_json <> '[]'")
            .map_err(|e| format!("manifest v3 mask query failed: {e}"))?;
        let rows = q
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                ))
            })
            .map_err(|e| format!("manifest v3 mask read failed: {e}"))?;
        for row in rows.flatten() {
            let (uid, sc_json, md_json) = row;
            let scenes: Vec<String> = serde_json::from_str(&sc_json).unwrap_or_default();
            let moods: Vec<String> = serde_json::from_str(&md_json).unwrap_or_default();
            let sm = dj_scene_bitmask(&scenes) as i64;
            let mm = dict.resolve_cluster_bitmask(&moods) as i64;
            if sm != 0 || mm != 0 {
                updates.push((uid, sm, mm));
            }
        }
        drop(q);
        if !updates.is_empty() {
            let mut u = conn
                .prepare("UPDATE tracks SET dj_scene_mask = ?1, mood_cluster_mask = ?2 WHERE track_uid = ?3")
                .map_err(|e| format!("manifest v3 mask prepare failed: {e}"))?;
            for (uid, sm, mm) in updates {
                u.execute(rusqlite::params![sm, mm, uid])
                    .map_err(|e| format!("manifest v3 mask update failed: {e}"))?;
            }
        }
    }

    conn.execute_batch(
        "INSERT INTO tracks_fts(tracks_fts) VALUES('rebuild');
         CREATE TABLE IF NOT EXISTS schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
         INSERT INTO schema_meta (key, value) VALUES ('schema_version', '3')
         ON CONFLICT(key) DO UPDATE SET value = '3';
         INSERT INTO schema_meta (key, value) VALUES ('loudness_analysis_version', '2')
         ON CONFLICT(key) DO UPDATE SET value = '2';",
    )
    .map_err(|e| format!("manifest v3 fts rebuild/stamp failed: {e}"))?;
    Ok(())
}

fn write_manifest_db(
    db_path: &Path,
    tracks: &[ScannedTrackRecord],
    kept_rows: &[ExistingManifestRow],
    seen_rel_paths: &HashSet<String>,
    wf_offset_by_prefix: &HashMap<[u8; 16], i64>,
    prune_deleted: bool,
) -> Result<(), String> {
    let mut conn =
        Connection::open(db_path).map_err(|e| format!("sqlite open failed: {e}"))?;
    conn.busy_timeout(std::time::Duration::from_millis(5000))
        .map_err(|e| format!("sqlite busy_timeout failed: {e}"))?;
    conn.execute_batch(
        "PRAGMA journal_mode = WAL;
         PRAGMA synchronous = NORMAL;
         PRAGMA foreign_keys = ON;
         PRAGMA cache_size = -65536;
         PRAGMA temp_store = MEMORY;
         PRAGMA mmap_size = 268435456;",
    )
    .map_err(|e| format!("sqlite pragma setup failed: {e}"))?;

    let ver_opt: Option<String> = conn
        .query_row(
            "SELECT value FROM schema_meta WHERE key = 'schema_version'",
            [],
            |r| r.get(0),
        )
        .ok();
    match ver_opt.as_deref() {
        Some("3") => {}
        None => {
            conn.execute_batch(MANIFEST_SCHEMA_SQL)
                .map_err(|e| format!("sqlite schema init failed: {e}"))?;
        }
        Some(_) => {
            ensure_manifest_v3_schema(&conn)?;
        }
    }

    let now_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);

    let tx = conn
        .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        .map_err(|e| format!("sqlite tx begin failed: {e}"))?;

    if !tracks.is_empty() {
        let mut dedup_af_stmt = tx
            .prepare("DELETE FROM tracks WHERE audio_frame_blake3 = ?1 AND track_uid <> ?2")
            .map_err(|e| format!("sqlite prepare dedup failed: {e}"))?;
        let mut stmt = tx
            .prepare(
                "INSERT INTO tracks (
                    track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                    rel_path, file_size, mtime_ms, codec, sample_rate_hz, bit_depth, bitrate_kbps, duration_ms,
                    title, album, album_artist, artists_json, composers_json, conductors_json,
                    work_name, movement_name, movement_number, disc_number, track_number, publisher,
                    genre, year, original_date, release_type,
                    replaygain_track_db, replaygain_album_db, replaygain_peak,
                    dj_scene_json, dj_scene_ts, dj_vocals, dj_vocals_ts, dj_energy, dj_energy_ts,
                    tempo_bpm, tempo_bucket, tempo_ts, mood_json, mood_ts,
                    dj_scene_mask, mood_cluster_mask,
                    waveform_offset
                ) VALUES (
                    ?1, ?2, ?3, ?4, ?5,
                    ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13,
                    ?14, ?15, ?16, ?17, ?18, ?19,
                    ?20, ?21, ?22, ?23, ?24, ?25,
                    ?26, ?27, ?28, ?29,
                    ?30, ?31, ?32,
                    ?33, ?34, ?35, ?36, ?37, ?38,
                    ?39, ?40, ?41, ?42, ?43,
                    ?44, ?45,
                    ?46
                )
                ON CONFLICT(track_uid) DO UPDATE SET
                    header_size = excluded.header_size,
                    header_blake3 = excluded.header_blake3,
                    padding_bytes = excluded.padding_bytes,
                    rel_path = excluded.rel_path,
                    file_size = excluded.file_size,
                    mtime_ms = excluded.mtime_ms,
                    codec = excluded.codec,
                    sample_rate_hz = excluded.sample_rate_hz,
                    bit_depth = excluded.bit_depth,
                    bitrate_kbps = excluded.bitrate_kbps,
                    duration_ms = excluded.duration_ms,
                    title = excluded.title,
                    album = excluded.album,
                    album_artist = excluded.album_artist,
                    artists_json = excluded.artists_json,
                    composers_json = excluded.composers_json,
                    conductors_json = excluded.conductors_json,
                    work_name = COALESCE(NULLIF(excluded.work_name, ''), tracks.work_name),
                    movement_name = COALESCE(NULLIF(excluded.movement_name, ''), tracks.movement_name),
                    movement_number = COALESCE(excluded.movement_number, tracks.movement_number),
                    disc_number = CASE WHEN excluded.disc_number > 0 THEN excluded.disc_number ELSE tracks.disc_number END,
                    track_number = CASE WHEN excluded.track_number > 0 THEN excluded.track_number ELSE tracks.track_number END,
                    publisher = COALESCE(NULLIF(excluded.publisher, ''), tracks.publisher),
                    genre = excluded.genre,
                    year = excluded.year,
                    original_date = excluded.original_date,
                    release_type = COALESCE(excluded.release_type, tracks.release_type),
                    replaygain_track_db = excluded.replaygain_track_db,
                    replaygain_album_db = excluded.replaygain_album_db,
                    replaygain_peak = excluded.replaygain_peak,
                    dj_scene_json = CASE WHEN tracks.dj_scene_ts = 0 THEN excluded.dj_scene_json ELSE tracks.dj_scene_json END,
                    dj_scene_ts = CASE WHEN tracks.dj_scene_ts = 0 THEN excluded.dj_scene_ts ELSE tracks.dj_scene_ts END,
                    dj_scene_mask = CASE WHEN tracks.dj_scene_ts = 0 THEN excluded.dj_scene_mask ELSE tracks.dj_scene_mask END,
                    dj_vocals = CASE WHEN tracks.dj_vocals_ts = 0 THEN excluded.dj_vocals ELSE tracks.dj_vocals END,
                    dj_vocals_ts = CASE WHEN tracks.dj_vocals_ts = 0 THEN excluded.dj_vocals_ts ELSE tracks.dj_vocals_ts END,
                    dj_energy = CASE WHEN tracks.dj_energy_ts = 0 THEN excluded.dj_energy ELSE tracks.dj_energy END,
                    dj_energy_ts = CASE WHEN tracks.dj_energy_ts = 0 THEN excluded.dj_energy_ts ELSE tracks.dj_energy_ts END,
                    tempo_bpm = CASE WHEN tracks.tempo_ts = 0 THEN excluded.tempo_bpm ELSE tracks.tempo_bpm END,
                    tempo_bucket = CASE WHEN tracks.tempo_ts = 0 THEN excluded.tempo_bucket ELSE tracks.tempo_bucket END,
                    tempo_ts = CASE WHEN tracks.tempo_ts = 0 THEN excluded.tempo_ts ELSE tracks.tempo_ts END,
                    mood_json = CASE WHEN tracks.mood_ts = 0 THEN excluded.mood_json ELSE tracks.mood_json END,
                    mood_ts = CASE WHEN tracks.mood_ts = 0 THEN excluded.mood_ts ELSE tracks.mood_ts END,
                    mood_cluster_mask = CASE WHEN tracks.mood_ts = 0 THEN excluded.mood_cluster_mask ELSE tracks.mood_cluster_mask END,
                    waveform_offset = COALESCE(excluded.waveform_offset, tracks.waveform_offset)",
            )
            .map_err(|e| format!("sqlite prepare failed: {e}"))?;

        for t in tracks.iter() {
            dedup_af_stmt
                .execute(rusqlite::params![t.audio_frame_blake3.as_slice(), t.track_uid])
                .map_err(|e| format!("sqlite audio_frame_blake3 dedup failed: {e}"))?;
            let dj_vocals_str = t.dj_vocals.map(DjVocals::as_str);
            let dj_energy_str = t.dj_energy.map(DjEnergy::as_str);
            let tempo_bucket_str = t.tempo_bucket.map(|b| match b {
                TempoBucket::VerySlow => "Very Slow",
                TempoBucket::Slow => "Slow",
                TempoBucket::Moderate => "Moderate",
                TempoBucket::Fast => "Fast",
                TempoBucket::VeryFast => "Very Fast",
            });
            let wf_offset = if t.analysis.waveform_150.is_empty() {
                None::<i64>
            } else {
                let mut prefix = [0u8; 16];
                prefix.copy_from_slice(&t.audio_frame_blake3[..16]);
                wf_offset_by_prefix.get(&prefix).copied()
            };

            stmt.execute(rusqlite::params![
                t.track_uid,
                t.audio_frame_blake3.as_slice(),
                t.header_size as i64,
                t.header_blake3.as_slice(),
                t.padding_bytes as i64,
                t.rel_path,
                t.file_size as i64,
                t.mtime_ms as i64,
                t.analysis.codec,
                t.analysis.sample_rate_hz as i64,
                t.analysis.bit_depth.map(|v| v as i64),
                t.analysis.bitrate_kbps.map(|v| v as i64),
                t.analysis.duration_ms as i64,
                t.title,
                t.album,
                t.album_artist,
                t.artists_json,
                t.composers_json,
                t.conductors_json,
                t.work_name,
                t.movement_name,
                t.movement_number.map(|v| v as i64),
                t.disc_number as i64,
                t.track_number as i64,
                t.publisher,
                t.genre,
                t.year.map(|v| v as i64),
                t.original_date,
                t.release_type,
                t.replaygain_track_db,
                t.replaygain_album_db,
                t.replaygain_peak,
                t.dj_scene_json,
                if t.dj_scene.is_empty() { 0i64 } else { now_ms },
                dj_vocals_str,
                if dj_vocals_str.is_some() { now_ms } else { 0i64 },
                dj_energy_str,
                if dj_energy_str.is_some() { now_ms } else { 0i64 },
                t.tempo_bpm,
                tempo_bucket_str,
                if t.tempo_bpm.is_some() { now_ms } else { 0i64 },
                t.mood_json,
                if t.moods.is_empty() { 0i64 } else { now_ms },
                t.dj_scene_mask as i64,
                t.mood_cluster_mask as i64,
                wf_offset,
            ])
            .map_err(|e| format!("sqlite insert failed for {}: {e}", t.rel_path))?;
        }
    }

    if !wf_offset_by_prefix.is_empty() && !kept_rows.is_empty() {
        let mut wf_stmt = tx
            .prepare("UPDATE tracks SET waveform_offset = ?1 WHERE track_uid = ?2")
            .map_err(|e| format!("sqlite prepare wf offset update failed: {e}"))?;
        for k in kept_rows {
            let mut prefix = [0u8; 16];
            prefix.copy_from_slice(&k.audio_frame_blake3[..16]);
            if let Some(&new_off) = wf_offset_by_prefix.get(&prefix)
                && k.waveform_offset != Some(new_off)
            {
                wf_stmt
                    .execute(rusqlite::params![new_off, k.track_uid])
                    .map_err(|e| format!("sqlite wf offset update failed: {e}"))?;
            }
        }
    }

    if prune_deleted {
        let mut active_uids: HashSet<&str> =
            HashSet::with_capacity(kept_rows.len() + tracks.len());
        for k in kept_rows {
            active_uids.insert(k.track_uid.as_str());
        }
        for t in tracks {
            active_uids.insert(t.track_uid.as_str());
        }
        let mut to_delete: Vec<String> = Vec::new();
        {
            let mut q = tx
                .prepare("SELECT track_uid, rel_path FROM tracks")
                .map_err(|e| format!("sqlite select for prune failed: {e}"))?;
            let rows = q
                .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))
                .map_err(|e| format!("sqlite prune row read failed: {e}"))?;
            for (uid, rel) in rows.flatten() {
                if !active_uids.contains(uid.as_str()) && !seen_rel_paths.contains(rel.as_str()) {
                    to_delete.push(uid);
                }
            }
        }
        if !to_delete.is_empty() {
            let mut del_stmt = tx
                .prepare("DELETE FROM tracks WHERE track_uid = ?1")
                .map_err(|e| format!("sqlite prepare delete failed: {e}"))?;
            for uid in to_delete {
                del_stmt
                    .execute(rusqlite::params![uid])
                    .map_err(|e| format!("sqlite delete pruned track failed: {e}"))?;
            }
        }
    }

    tx.commit()
        .map_err(|e| format!("sqlite commit failed: {e}"))?;
    let _ = conn.execute_batch("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;");
    Ok(())
}

fn cmd_export_usb(args: &[String]) -> Result<(), String> {
    let mut source: Option<PathBuf> = None;
    let mut dest_dir: Option<PathBuf> = None;
    let mut music_root: Option<PathBuf> = None;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--music-root" => {
                i += 1;
                music_root = Some(PathBuf::from(
                    args.get(i).ok_or("--music-root requires a path")?,
                ));
            }
            arg if !arg.starts_with('-') => {
                if source.is_none() {
                    source = Some(PathBuf::from(arg));
                } else if dest_dir.is_none() {
                    dest_dir = Some(PathBuf::from(arg));
                } else {
                    return Err(format!("unexpected positional argument: {arg}"));
                }
            }
            unknown => return Err(format!("unexpected argument: {unknown}")),
        }
        i += 1;
    }

    let src = source.ok_or("missing <PLAYLIST_OR_DIR>")?;
    let dst = dest_dir.ok_or("missing <DEST_DIR>")?;
    let count = export_usb_playlists(&src, &dst, music_root.as_deref())?;
    println!("Exported {count} UTF-8 .m3u8 playlist(s) to {}", dst.display());
    Ok(())
}

pub fn export_usb_playlists(
    source: &Path,
    dest_dir: &Path,
    music_root: Option<&Path>,
) -> Result<usize, String> {
    let files: Vec<PathBuf> = if source.is_file() {
        vec![source.to_path_buf()]
    } else if source.is_dir() {
        WalkDir::new(source)
            .into_iter()
            .filter_map(Result::ok)
            .filter(|e| {
                e.file_type().is_file()
                    && e.path()
                        .extension()
                        .and_then(|x| x.to_str())
                        .is_some_and(|x| x.eq_ignore_ascii_case("m3u") || x.eq_ignore_ascii_case("m3u8"))
            })
            .map(|e| e.into_path())
            .collect()
    } else {
        return Err(format!("playlist source not found: {}", source.display()));
    };

    fs::create_dir_all(dest_dir)
        .map_err(|e| format!("failed to create {}: {e}", dest_dir.display()))?;

    let root_norm = music_root.map(|r| normalize_m3u8_path(&r.to_string_lossy()));
    let mut exported = 0usize;

    for file in files {
        let content = fs::read_to_string(&file)
            .map_err(|e| format!("failed reading {}: {e}", file.display()))?;
        let mut lines_out = Vec::new();
        for raw_line in content.lines() {
            let line = raw_line.trim().trim_start_matches('\u{feff}');
            if line.is_empty() {
                continue;
            }
            if line.starts_with('#') {
                lines_out.push(line.to_string());
                continue;
            }
            let mut norm = normalize_m3u8_path(line);
            if let Some(ref root) = root_norm {
                let prefix = if root.ends_with('/') {
                    root.clone()
                } else {
                    format!("{root}/")
                };
                if norm.to_ascii_lowercase().starts_with(&prefix.to_ascii_lowercase()) {
                    norm = norm[prefix.len()..].to_string();
                }
            } else if norm.len() >= 3 && norm.as_bytes()[1] == b':' && norm.as_bytes()[2] == b'/' {
                // Strip Windows drive letter prefix when exporting without explicit --music-root
                norm = norm[3..].to_string();
            }
            lines_out.push(norm);
        }

        let stem = file
            .file_stem()
            .map(|s| s.to_string_lossy().to_string())
            .unwrap_or_else(|| "playlist".to_string());
        let out_path = dest_dir.join(format!("{stem}.m3u8"));
        // Strict UTF-8 without BOM and LF line endings for car head units
        let body = lines_out.join("\n") + "\n";
        fs::write(&out_path, body.as_bytes())
            .map_err(|e| format!("failed writing {}: {e}", out_path.display()))?;
        exported += 1;
    }

    Ok(exported)
}

fn is_internal_temp_file_name(file_name: &str) -> bool {
    let lower = file_name.to_ascii_lowercase();
    lower.contains(".twtmp.")
        || lower.contains(".twbak.")
        || lower.contains(".tonewise_tmp_")
        || lower.starts_with("tw_tmp_")
}

fn is_audio_file(path: &Path) -> bool {
    if path
        .file_name()
        .and_then(|n| n.to_str())
        .is_some_and(is_internal_temp_file_name)
    {
        return false;
    }
    path.extension()
        .and_then(|e| e.to_str())
        .is_some_and(|ext| {
            let lower = ext.to_ascii_lowercase();
            AUDIO_EXTENSIONS.contains(&lower.as_str())
        })
}

fn canonical_codec_name(file_type: Option<lofty::file::FileType>, ext_lower: &str) -> String {
    use lofty::file::FileType;
    match file_type {
        Some(FileType::Flac) => "flac".to_string(),
        Some(FileType::Mpeg) => "mp3".to_string(),
        Some(FileType::Vorbis) => "ogg".to_string(),
        Some(FileType::Opus) => "opus".to_string(),
        Some(FileType::Wav) => "wav".to_string(),
        Some(FileType::Aiff) => "aiff".to_string(),
        Some(FileType::Aac) => "aac".to_string(),
        Some(FileType::Ape) => "ape".to_string(),
        Some(FileType::WavPack) => "wv".to_string(),
        Some(FileType::Mp4) => {
            if matches!(ext_lower, "m4a" | "alac" | "aac") {
                ext_lower.to_string()
            } else {
                "mp4".to_string()
            }
        }
        Some(other) => {
            if !ext_lower.is_empty() {
                ext_lower.to_string()
            } else {
                format!("{other:?}").to_ascii_lowercase()
            }
        }
        None => ext_lower.to_string(),
    }
}

fn parse_gain_db(s: &str) -> Option<f32> {
    s.trim()
        .trim_end_matches("dB")
        .trim_end_matches("db")
        .trim()
        .parse::<f32>()
        .ok()
}

fn compute_fingerprint_from_path(path: &Path) -> Result<AudioFrameFingerprint, String> {
    let f = fs::File::open(path).map_err(|e| format!("open failed: {e}"))?;
    let mut reader = BufReader::new(f);
    compute_audio_frame_fingerprint(&mut reader).map_err(|e| format!("blake3 failed: {e}"))
}

fn hex_to_32(hex: &str) -> Option<[u8; 32]> {
    if hex.len() != 64 {
        return None;
    }
    let mut out = [0u8; 32];
    for (i, slot) in out.iter_mut().enumerate() {
        *slot = u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(out)
}

fn dedup_preserve_order(items: &mut Vec<String>) {
    let mut seen = HashSet::new();
    items.retain(|s| seen.insert(s.to_ascii_lowercase()));
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn write_test_wav(path: &Path, sample_rate: u32, secs: u32) {
        let total = (sample_rate * secs) as usize;
        let beat_interval = (sample_rate / 2) as usize; // 120 BPM
        let mut f = fs::File::create(path).unwrap();
        let data_bytes = (total * 2) as u32;
        f.write_all(b"RIFF").unwrap();
        f.write_all(&(36 + data_bytes).to_le_bytes()).unwrap();
        f.write_all(b"WAVEfmt ").unwrap();
        f.write_all(&16u32.to_le_bytes()).unwrap();
        f.write_all(&1u16.to_le_bytes()).unwrap();
        f.write_all(&1u16.to_le_bytes()).unwrap();
        f.write_all(&sample_rate.to_le_bytes()).unwrap();
        f.write_all(&(sample_rate * 2).to_le_bytes()).unwrap();
        f.write_all(&2u16.to_le_bytes()).unwrap();
        f.write_all(&16u16.to_le_bytes()).unwrap();
        f.write_all(b"data").unwrap();
        f.write_all(&data_bytes.to_le_bytes()).unwrap();
        for i in 0..total {
            let pos = i % beat_interval;
            let sample = if pos < 1000 {
                let env = (-(pos as f32) / 250.0).exp();
                (0.6 * env * (2.0 * std::f32::consts::PI * 440.0 * i as f32 / sample_rate as f32).sin()
                    * 32767.0) as i16
            } else {
                0
            };
            f.write_all(&sample.to_le_bytes()).unwrap();
        }
    }

    #[test]
    fn cli_scan_builds_manifest_db_and_waveforms_bin() {
        let base = std::env::temp_dir().join("tw_cli_scan_test");
        let _ = fs::remove_dir_all(&base);
        let music = base.join("Music");
        let album = music.join("Bach");
        fs::create_dir_all(&album).unwrap();
        let wav_path = album.join("01_Prelude.wav");
        write_test_wav(&wav_path, 44100, 6);

        let tonewise_dir = music.join(".tonewise");
        let summary = scan_library(&music, &tonewise_dir, false).expect("scan_library succeeds");
        assert_eq!(summary.scanned_tracks, 1);
        assert_eq!(summary.tempo_backfilled, 1);
        assert_eq!(summary.replaygain_backfilled, 1);

        // Verify manifest.db row
        let conn = Connection::open(tonewise_dir.join("manifest.db")).unwrap();
        let (rel_path, tempo_bucket, wf_off, fp_blob): (String, Option<String>, i64, Vec<u8>) = conn
            .query_row(
                "SELECT rel_path, tempo_bucket, waveform_offset, audio_frame_blake3 FROM tracks",
                [],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .unwrap();
        assert_eq!(rel_path, "Bach/01_Prelude.wav");
        assert_eq!(tempo_bucket.as_deref(), Some("Fast"));
        assert_eq!(wf_off, 12 + 20);
        assert_eq!(fp_blob.len(), 32);

        // Verify waveforms.bin lookup matches
        let wf_bytes = fs::read(tonewise_dir.join("waveforms.bin")).unwrap();
        let mut prefix = [0u8; 16];
        prefix.copy_from_slice(&fp_blob[..16]);
        let envelope = WaveformArchive::lookup_bytes(&wf_bytes, &prefix).expect("waveform found");
        assert_eq!(envelope.len(), 150);
        assert_eq!(&wf_bytes[wf_off as usize..wf_off as usize + 150], &envelope);
        assert!(envelope.iter().any(|&v| v > 200));

        drop(conn);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cli_scan_preserves_existing_ledger_and_writes_real_waveform_offsets_for_multiple_tracks() {
        let base = std::env::temp_dir().join("tw_cli_preserve_ledger_test");
        let _ = fs::remove_dir_all(&base);
        let music = base.join("Music");
        let album = music.join("Suite");
        fs::create_dir_all(&album).unwrap();
        let wav1 = album.join("01_Slow.wav");
        let wav2 = album.join("02_Fast.wav");
        write_test_wav(&wav1, 44100, 2);
        write_test_wav(&wav2, 48000, 6);

        let tonewise_dir = music.join(".tonewise");
        scan_library(&music, &tonewise_dir, false).expect("initial scan");

        let conn = Connection::open(tonewise_dir.join("manifest.db")).unwrap();
        conn.execute(
            "UPDATE tracks SET rating = 5, play_count_total = 42 WHERE rel_path = 'Suite/01_Slow.wav'",
            [],
        )
        .unwrap();
        drop(conn);

        // Rescan: must preserve rating=5 and play_count_total=42, and write accurate waveforms.bin offsets
        scan_library(&music, &tonewise_dir, false).expect("rescan preserves ledger");

        let conn = Connection::open(tonewise_dir.join("manifest.db")).unwrap();
        let wf_bytes = fs::read(tonewise_dir.join("waveforms.bin")).unwrap();
        let mut stmt = conn
            .prepare("SELECT rel_path, rating, play_count_total, waveform_offset, audio_frame_blake3 FROM tracks")
            .unwrap();
        let rows: Vec<(String, i64, i64, i64, Vec<u8>)> = stmt
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)))
            .unwrap()
            .map(|r| r.unwrap())
            .collect();
        assert_eq!(rows.len(), 2);
        for (rel, rating, plays, off, fp_blob) in &rows {
            if rel == "Suite/01_Slow.wav" {
                assert_eq!(*rating, 5);
                assert_eq!(*plays, 42);
            }
            let mut prefix = [0u8; 16];
            prefix.copy_from_slice(&fp_blob[..16]);
            let envelope = WaveformArchive::lookup_bytes(&wf_bytes, &prefix).unwrap();
            assert_eq!(&wf_bytes[*off as usize..*off as usize + 150], &envelope);
        }

        drop(stmt);
        drop(conn);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cli_export_usb_writes_utf8_no_bom_posix_m3u8() {
        let base = std::env::temp_dir().join("tw_cli_usb_test");
        let _ = fs::remove_dir_all(&base);
        fs::create_dir_all(&base).unwrap();
        let src = base.join("Focus.m3u");
        fs::write(
            &src,
            "\u{FEFF}#EXTM3U\r\nD:\\Music\\Bach\\01.flac\r\nD:\\Music\\Jazz\\02.flac\r\n",
        )
        .unwrap();

        let dest = base.join("usb_playlists");
        let count = export_usb_playlists(&src, &dest, Some(Path::new("D:\\Music"))).unwrap();
        assert_eq!(count, 1);

        let exported_bytes = fs::read(dest.join("Focus.m3u8")).unwrap();
        assert!(!exported_bytes.starts_with(&[0xEF, 0xBB, 0xBF]));
        let text = String::from_utf8(exported_bytes).unwrap();
        assert_eq!(text, "#EXTM3U\nBach/01.flac\nJazz/02.flac\n");

        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cli_scan_deduplicates_identical_audio_files_and_supports_fast_mode() {
        let base = std::env::temp_dir().join("tw_cli_dedup_fast_test");
        let _ = fs::remove_dir_all(&base);
        let music = base.join("Music");
        let album_a = music.join("AlbumA");
        let album_b = music.join("AlbumB");
        fs::create_dir_all(&album_a).unwrap();
        fs::create_dir_all(&album_b).unwrap();

        let wav_a = album_a.join("01_Dup.wav");
        let wav_b = album_b.join("01_DupCopy.wav");
        write_test_wav(&wav_a, 44100, 4);
        fs::copy(&wav_a, &wav_b).unwrap();

        let tonewise_dir = music.join(".tonewise");
        let full_summary =
            scan_library_with_options(&music, &tonewise_dir, false, false).expect("full scan dedups");
        assert_eq!(full_summary.scanned_tracks, 1);

        let conn = Connection::open(tonewise_dir.join("manifest.db")).unwrap();
        let count: i64 = conn
            .query_row("SELECT COUNT(*) FROM tracks", [], |r| r.get(0))
            .unwrap();
        assert_eq!(count, 1);

        let fast_summary =
            scan_library_with_options(&music, &tonewise_dir, false, true).expect("fast scan dedups");
        assert_eq!(fast_summary.scanned_tracks, 1);
        assert_eq!(fast_summary.tempo_backfilled, 0);

        let (fast_count, wf_off): (i64, Option<i64>) = conn
            .query_row(
                "SELECT (SELECT COUNT(*) FROM tracks), waveform_offset FROM tracks LIMIT 1",
                [],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .unwrap();
        assert_eq!(fast_count, 1);
        assert_eq!(wf_off, Some(32));

        // Fresh directory scanned directly in fast mode leaves waveform_offset NULL
        let fresh_tonewise_dir = base.join("FreshTonewise");
        scan_library_with_options(&music, &fresh_tonewise_dir, false, true).expect("fresh fast scan");
        let fresh_conn = Connection::open(fresh_tonewise_dir.join("manifest.db")).unwrap();
        let fresh_wf_off: Option<i64> = fresh_conn
            .query_row("SELECT waveform_offset FROM tracks LIMIT 1", [], |r| r.get(0))
            .unwrap();
        assert_eq!(fresh_wf_off, None);

        drop(fresh_conn);
        drop(conn);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn parse_movement_number_handles_slash_and_text_formats() {
        assert_eq!(parse_movement_number("1/4"), Some(1));
        assert_eq!(parse_movement_number("03 of 4"), Some(3));
        assert_eq!(parse_movement_number(" 2 "), Some(2));
        assert_eq!(parse_movement_number("0"), None);
        assert_eq!(parse_movement_number("0/4"), None);
        assert_eq!(parse_movement_number("abc"), None);
    }

    #[test]
    fn cli_scan_upgrades_v1_manifest_prunes_deleted_files_and_guards_blake3_conflict() {
        let base = std::env::temp_dir().join("tw_cli_v2_prune_test");
        let _ = fs::remove_dir_all(&base);
        let music = base.join("Music");
        let disc2 = music.join("AlbumCD2");
        fs::create_dir_all(&disc2).unwrap();

        let wav_keep = disc2.join("01_Keep.wav");
        let wav_del = disc2.join("02_DeleteMe.wav");
        write_test_wav(&wav_keep, 44100, 3);
        write_test_wav(&wav_del, 48000, 3);

        let tonewise_dir = music.join(".tonewise");
        fs::create_dir_all(&tonewise_dir).unwrap();
        let db_path = tonewise_dir.join("manifest.db");

        // Seed synthetic v1 manifest without v2 columns (disc_number, track_number, publisher, ledger cols)
        {
            let conn = Connection::open(&db_path).unwrap();
            conn.execute_batch(
                "CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                 INSERT INTO schema_meta (key, value) VALUES ('schema_version', '1');
                 CREATE TABLE tracks (
                     track_uid TEXT PRIMARY KEY,
                     audio_frame_blake3 BLOB NOT NULL UNIQUE,
                     header_size INTEGER NOT NULL DEFAULT 0,
                     header_blake3 BLOB NOT NULL,
                     padding_bytes INTEGER NOT NULL DEFAULT 0,
                     rel_path TEXT NOT NULL,
                     file_size INTEGER NOT NULL,
                     mtime_ms INTEGER NOT NULL,
                     codec TEXT NOT NULL,
                     sample_rate_hz INTEGER NOT NULL,
                     bit_depth INTEGER,
                     bitrate_kbps INTEGER,
                     duration_ms INTEGER NOT NULL,
                     title TEXT NOT NULL,
                     album TEXT,
                     album_artist TEXT,
                     artists_json TEXT NOT NULL DEFAULT '[]',
                     composers_json TEXT NOT NULL DEFAULT '[]',
                     conductors_json TEXT NOT NULL DEFAULT '[]',
                     work_name TEXT,
                     movement_name TEXT,
                     movement_number INTEGER,
                     genre TEXT,
                     year INTEGER,
                     original_date TEXT,
                     release_type TEXT,
                     replaygain_track_db REAL,
                     replaygain_album_db REAL,
                     replaygain_peak REAL,
                     dj_scene_json TEXT NOT NULL DEFAULT '[]',
                     dj_scene_ts INTEGER NOT NULL DEFAULT 0,
                     dj_vocals TEXT,
                     dj_vocals_ts INTEGER NOT NULL DEFAULT 0,
                     dj_energy TEXT,
                     dj_energy_ts INTEGER NOT NULL DEFAULT 0,
                     tempo_bpm REAL,
                     tempo_bucket TEXT,
                     tempo_ts INTEGER NOT NULL DEFAULT 0,
                     mood_json TEXT NOT NULL DEFAULT '[]',
                     mood_ts INTEGER NOT NULL DEFAULT 0,
                     rating INTEGER DEFAULT 0,
                     rating_ts INTEGER NOT NULL DEFAULT 0,
                     play_count_total INTEGER NOT NULL DEFAULT 0,
                     last_played_ts INTEGER NOT NULL DEFAULT 0,
                     waveform_offset INTEGER
                 );",
            )
            .unwrap();

            // Simulate legacy track_uid != canonical hex for same audio_frame_blake3 of wav_keep
            let fp_keep = compute_fingerprint_from_path(&wav_keep).unwrap();
            let fp_bytes = hex_to_32(&fp_keep.audio_frame_blake3_hex).unwrap();
            let hdr_bytes = hex_to_32(&fp_keep.header_blake3_hex).unwrap();
            conn.execute(
                "INSERT INTO tracks (track_uid, audio_frame_blake3, header_size, header_blake3, rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms, title, play_count_total)
                 VALUES ('legacy-uid-keep', ?1, 0, ?2, 'AlbumCD2/01_Keep.wav', 100, 1, 'wav', 44100, 3000, 'Keep Old', 7)",
                rusqlite::params![fp_bytes.as_slice(), hdr_bytes.as_slice()],
            ).unwrap();
        }

        // First scan must upgrade schema_version to '3', replace conflicting audio_frame_blake3 UID without UNIQUE error, and record both tracks
        let s1 = scan_library(&music, &tonewise_dir, false).expect("scan upgrades v1 cleanly");
        assert_eq!(s1.scanned_tracks, 2);

        // Delete wav_del on disk and rescan -> deleted track must be pruned from tracks table
        fs::remove_file(&wav_del).unwrap();
        let s2 = scan_library(&music, &tonewise_dir, false).expect("rescan prunes deleted file");
        assert_eq!(s2.scanned_tracks, 1);

        let conn = Connection::open(&db_path).unwrap();
        let schema_ver: String = conn
            .query_row("SELECT value FROM schema_meta WHERE key = 'schema_version'", [], |r| r.get(0))
            .unwrap();
        assert_eq!(schema_ver, "3");

        let fts_hits: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM tracks_fts WHERE tracks_fts MATCH '\"01_Keep\"*'",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(fts_hits, 1);

        let count: i64 = conn
            .query_row("SELECT COUNT(*) FROM tracks", [], |r| r.get(0))
            .unwrap();
        assert_eq!(count, 1);

        let remaining_rel: String = conn
            .query_row("SELECT rel_path FROM tracks LIMIT 1", [], |r| r.get(0))
            .unwrap();
        assert_eq!(remaining_rel, "AlbumCD2/01_Keep.wav");

        drop(conn);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn cli_incremental_scan_skips_unchanged_and_carries_forward_waveforms() {
        let base = std::env::temp_dir().join("tw_cli_incremental_test");
        let _ = fs::remove_dir_all(&base);
        let music = base.join("Music");
        let album = music.join("Suite");
        fs::create_dir_all(&album).unwrap();
        let wav1 = album.join("01.wav");
        let wav2 = album.join("02.wav");
        write_test_wav(&wav1, 44100, 4);
        write_test_wav(&wav2, 48000, 4);

        let tonewise_dir = music.join(".tonewise");
        let s1 = scan_library(&music, &tonewise_dir, false).expect("initial scan");
        assert_eq!(s1.scanned_tracks, 2);

        // Second scan with no file modifications must skip decoding/backfilling and retain 2 tracks + waveforms
        let s2 = scan_library(&music, &tonewise_dir, false).expect("incremental rescan");
        assert_eq!(s2.scanned_tracks, 2);
        assert_eq!(s2.tempo_backfilled, 0);
        assert_eq!(s2.replaygain_backfilled, 0);

        // Add 3rd track -> incremental scan processes only 3rd track and carries forward waveforms for 1 & 2
        let wav3 = album.join("03.wav");
        write_test_wav(&wav3, 44100, 5);
        let s3 = scan_library(&music, &tonewise_dir, false).expect("incremental add 3rd track");
        assert_eq!(s3.scanned_tracks, 3);
        assert_eq!(s3.tempo_backfilled, 1);

        let conn = Connection::open(tonewise_dir.join("manifest.db")).unwrap();
        let wf_bytes = fs::read(tonewise_dir.join("waveforms.bin")).unwrap();
        let mut stmt = conn
            .prepare("SELECT waveform_offset, audio_frame_blake3 FROM tracks")
            .unwrap();
        let rows: Vec<(i64, Vec<u8>)> = stmt
            .query_map([], |r| Ok((r.get(0)?, r.get(1)?)))
            .unwrap()
            .map(|r| r.unwrap())
            .collect();
        assert_eq!(rows.len(), 3);
        for (off, fp) in rows {
            let mut pref = [0u8; 16];
            pref.copy_from_slice(&fp[..16]);
            let pts = WaveformArchive::lookup_bytes(&wf_bytes, &pref).unwrap();
            assert_eq!(&wf_bytes[off as usize..off as usize + 150], &pts);
        }

        drop(stmt);
        drop(conn);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn is_audio_file_rejects_internal_temp_files() {
        for ignored in [
            "track.twtmp.abcd1234.flac",
            "track.TWTMP.99.ogg",
            "track.twbak.1234.flac",
            "track.tonewise_tmp_abcd1234.flac",
            "track.TONEWISE_TMP_abcd1234.flac",
            "tw_tmp_abcd1234.flac",
            "TW_TMP_abcd1234.flac",
        ] {
            assert!(
                !is_audio_file(Path::new(ignored)),
                "expected internal temp file to be ignored: {ignored}"
            );
        }

        for accepted in ["track.flac", "track.ogg", "Symphony No. 4.FLAC"] {
            assert!(
                is_audio_file(Path::new(accepted)),
                "expected normal audio file to be accepted: {accepted}"
            );
        }
    }
}

fn parse_movement_number(raw: &str) -> Option<u32> {
    let trimmed = raw.trim();
    if let Some(roman) = parse_roman_numeral(trimmed.trim_end_matches('.')) {
        return Some(roman);
    }
    let digits: String = trimmed
        .chars()
        .skip_while(|c| !c.is_ascii_digit())
        .take_while(|c| c.is_ascii_digit())
        .collect();
    if digits.is_empty() {
        return None;
    }
    digits.parse::<u32>().ok().filter(|&n| n > 0)
}

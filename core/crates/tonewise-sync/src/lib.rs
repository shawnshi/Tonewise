pub mod fingerprint;
pub mod patch;
pub mod session;
pub mod waveform;

pub use fingerprint::{AudioFrameFingerprint, compute_audio_frame_fingerprint};
pub use patch::{
    HeaderPatchOutcome, LwwTrackState, TagMutationEvent, apply_header_delta_patch,
    apply_header_delta_patch_with_backup, apply_lww_mutations, apply_lww_mutations_batch,
};
pub use session::{SessionSlot, merge_session_slots};
pub use waveform::{WAVEFORM_POINTS, WaveformArchive, WaveformArchiveIndex, decode_hex_prefix16};

use serde::{Deserialize, Serialize};
use std::collections::HashSet;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct MergeConflict {
    pub index: usize,
    pub ours: Vec<String>,
    pub theirs: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct M3u8MergeResult {
    pub merged: Vec<String>,
    pub conflicts: Vec<MergeConflict>,
}

/// Normalizes a playlist path entry into UTF-8 POSIX relative form (`/` separators, no BOM).
pub fn normalize_m3u8_path(raw: &str) -> String {
    raw.trim()
        .trim_start_matches('\u{feff}')
        .replace('\\', "/")
}

/// Performs an ordered-set 3-way merge of M3U8 playlist entries against a common ancestor `base`.
pub fn merge_m3u8_three_way(
    base: &[String],
    ours: &[String],
    theirs: &[String],
) -> M3u8MergeResult {
    let base_norm: Vec<String> = base.iter().map(|s| normalize_m3u8_path(s)).collect();
    let ours_norm: Vec<String> = ours.iter().map(|s| normalize_m3u8_path(s)).collect();
    let theirs_norm: Vec<String> = theirs.iter().map(|s| normalize_m3u8_path(s)).collect();

    let base_set: HashSet<&String> = base_norm.iter().collect();
    let ours_set: HashSet<&String> = ours_norm.iter().collect();
    let theirs_set: HashSet<&String> = theirs_norm.iter().collect();

    let mut base_surv = Vec::new();
    let mut base_seen = HashSet::new();
    for item in &base_norm {
        if ours_set.contains(item) && theirs_set.contains(item) && base_seen.insert(item.clone()) {
            base_surv.push(item.clone());
        }
    }

    let mut ours_surv = Vec::new();
    let mut ours_surv_seen = HashSet::new();
    for item in &ours_norm {
        if base_set.contains(item) && theirs_set.contains(item) && ours_surv_seen.insert(item.clone()) {
            ours_surv.push(item.clone());
        }
    }

    let mut theirs_surv = Vec::new();
    let mut theirs_surv_seen = HashSet::new();
    for item in &theirs_norm {
        if base_set.contains(item) && ours_set.contains(item) && theirs_surv_seen.insert(item.clone()) {
            theirs_surv.push(item.clone());
        }
    }

    let mut merged = if ours_surv != base_surv && theirs_surv == base_surv {
        ours_surv
    } else if theirs_surv != base_surv && ours_surv == base_surv {
        theirs_surv
    } else {
        base_surv
    };

    let mut seen: HashSet<String> = merged.iter().cloned().collect();
    let mut conflicts = Vec::new();

    // 2. Collect additions from both sides preserving relative order.
    let ours_added: Vec<String> = ours_norm
        .iter()
        .filter(|item| !base_set.contains(*item))
        .cloned()
        .collect();
    let theirs_added: Vec<String> = theirs_norm
        .iter()
        .filter(|item| !base_set.contains(*item))
        .cloned()
        .collect();

    if !ours_added.is_empty() && !theirs_added.is_empty() && ours_added != theirs_added {
        conflicts.push(MergeConflict {
            index: merged.len(),
            ours: ours_added.clone(),
            theirs: theirs_added.clone(),
        });
    }

    for item in ours_added.into_iter().chain(theirs_added) {
        if seen.insert(item.clone()) {
            merged.push(item);
        }
    }

    M3u8MergeResult { merged, conflicts }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryEvent {
    pub track_uid: String,
    pub utc_ts_ms: u64,
    pub device_id: String,
    pub listened_ms: u64,
    #[serde(default = "default_true")]
    pub completed: bool,
    #[serde(default)]
    pub scene_id: Option<String>,
}

fn default_true() -> bool {
    true
}

/// Idempotently merges append-only playback logs using `(track_uid, utc_ts_ms, device_id)`,
/// deterministically retaining completed / longer plays on duplicate keys.
pub fn merge_history_events(mut events: Vec<HistoryEvent>) -> Vec<HistoryEvent> {
    events.sort_by(|a, b| {
        a.utc_ts_ms
            .cmp(&b.utc_ts_ms)
            .then_with(|| a.track_uid.cmp(&b.track_uid))
            .then_with(|| a.device_id.cmp(&b.device_id))
            .then_with(|| b.completed.cmp(&a.completed))
            .then_with(|| b.listened_ms.cmp(&a.listened_ms))
            .then_with(|| a.scene_id.cmp(&b.scene_id))
    });
    events.dedup_by(|a, b| {
        a.utc_ts_ms == b.utc_ts_ms
            && a.track_uid == b.track_uid
            && a.device_id == b.device_id
    });
    events
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Deserialize)]
    struct M3u8GoldenFile {
        cases: Vec<M3u8GoldenCase>,
    }

    #[derive(Deserialize)]
    struct M3u8GoldenCase {
        name: String,
        base: Vec<String>,
        ours: Vec<String>,
        theirs: Vec<String>,
        expected_merged: Vec<String>,
        expected_conflict_count: usize,
    }

    #[test]
    fn golden_m3u8_three_way_merge_matches_exactly() {
        let raw = include_str!("../../../../protocol/fixtures/m3u8_merge_golden.json");
        let golden: M3u8GoldenFile =
            serde_json::from_str(raw).expect("valid m3u8_merge_golden.json");

        for case in &golden.cases {
            let res = merge_m3u8_three_way(&case.base, &case.ours, &case.theirs);
            assert_eq!(
                res.merged, case.expected_merged,
                "merged mismatch on case '{}'",
                case.name
            );
            assert_eq!(
                res.conflicts.len(),
                case.expected_conflict_count,
                "conflict count mismatch on case '{}'",
                case.name
            );
        }
    }

    #[test]
    fn history_events_deduplicate_idempotently() {
        let e1 = HistoryEvent {
            track_uid: "u1".into(),
            utc_ts_ms: 1000,
            device_id: "phone".into(),
            listened_ms: 210_000,
            completed: true,
            scene_id: None,
        };
        let e2 = e1.clone();
        let e3 = HistoryEvent {
            track_uid: "u2".into(),
            utc_ts_ms: 500,
            device_id: "pc".into(),
            listened_ms: 180_000,
            completed: true,
            scene_id: Some("focus".into()),
        };

        let merged = merge_history_events(vec![e1, e2, e3]);
        assert_eq!(merged.len(), 2);
        assert_eq!(merged[0].track_uid, "u2");
        assert_eq!(merged[1].track_uid, "u1");
    }

    #[test]
    fn m3u8_preserves_single_side_reorder_and_history_dedup_prefers_completed_commutatively() {
        let base = vec!["a.flac".into(), "b.flac".into()];
        let reordered = vec!["b.flac".into(), "a.flac".into()];
        assert_eq!(
            merge_m3u8_three_way(&base, &reordered, &base).merged,
            reordered
        );
        assert_eq!(
            merge_m3u8_three_way(&base, &base, &reordered).merged,
            reordered
        );

        let incomplete = HistoryEvent {
            track_uid: "u1".into(),
            utc_ts_ms: 1000,
            device_id: "phone".into(),
            listened_ms: 10_000,
            completed: false,
            scene_id: None,
        };
        let completed = HistoryEvent {
            track_uid: "u1".into(),
            utc_ts_ms: 1000,
            device_id: "phone".into(),
            listened_ms: 200_000,
            completed: true,
            scene_id: None,
        };
        let m1 = merge_history_events(vec![incomplete.clone(), completed.clone()]);
        let m2 = merge_history_events(vec![completed.clone(), incomplete]);
        assert_eq!(m1, m2);
        assert!(m1[0].completed);
    }
}

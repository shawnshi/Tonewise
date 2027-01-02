use serde::{Deserialize, Serialize};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet};
use std::sync::OnceLock;
use tonewise_metadata::{DjEnergy, DjVocals, TempoBucket};

const MOOD_CLUSTERS_JSON: &str =
    include_str!("../../../../protocol/dictionaries/mood_clusters.json");

#[derive(Debug, Clone, Deserialize)]
struct MoodClustersFile {
    clusters: Vec<MoodClusterDef>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct MoodClusterDef {
    pub id: String,
    pub label_zh: String,
    pub label_en: String,
    pub synonyms: Vec<String>,
}

pub struct MoodDictionary {
    synonym_to_cluster: HashMap<String, String>,
    synonym_to_bit: HashMap<String, u64>,
    clusters: Vec<MoodClusterDef>,
}

static MOOD_DICT: OnceLock<MoodDictionary> = OnceLock::new();

impl MoodDictionary {
    pub fn global() -> &'static MoodDictionary {
        MOOD_DICT.get_or_init(|| {
            let parsed: MoodClustersFile = serde_json::from_str(MOOD_CLUSTERS_JSON)
                .expect("invalid protocol/dictionaries/mood_clusters.json");
            let mut map = HashMap::new();
            let mut bit_map = HashMap::new();
            for (idx, cluster) in parsed.clusters.iter().enumerate() {
                let bit = if idx < 64 { 1u64 << idx } else { 0 };
                let cid_lower = cluster.id.to_lowercase();
                map.insert(cid_lower.clone(), cluster.id.clone());
                if bit != 0 {
                    bit_map.insert(cid_lower, bit);
                }
                for syn in &cluster.synonyms {
                    let s_lower = syn.trim().to_lowercase();
                    map.insert(s_lower.clone(), cluster.id.clone());
                    if bit != 0 {
                        bit_map.insert(s_lower, bit);
                    }
                }
            }
            MoodDictionary {
                synonym_to_cluster: map,
                synonym_to_bit: bit_map,
                clusters: parsed.clusters,
            }
        })
    }

    pub fn cluster_count(&self) -> usize {
        self.clusters.len()
    }

    pub fn resolve_cluster(&self, mood: &str) -> Option<&str> {
        let trimmed = mood.trim();
        if trimmed.is_ascii() {
            let mut buf = [0u8; 64];
            if trimmed.len() <= buf.len() {
                for (dst, &b) in buf[..trimmed.len()].iter_mut().zip(trimmed.as_bytes()) {
                    *dst = b.to_ascii_lowercase();
                }
                if let Ok(s) = std::str::from_utf8(&buf[..trimmed.len()]) {
                    return self.synonym_to_cluster.get(s).map(String::as_str);
                }
            }
        }
        self.synonym_to_cluster
            .get(&trimmed.to_lowercase())
            .map(String::as_str)
    }

    #[inline]
    pub fn resolve_cluster_bit(&self, mood: &str) -> u64 {
        let trimmed = mood.trim();
        if trimmed.is_empty() {
            return 0;
        }
        if trimmed.is_ascii() && trimmed.len() <= 64 {
            let mut buf = [0u8; 64];
            for (dst, &b) in buf[..trimmed.len()].iter_mut().zip(trimmed.as_bytes()) {
                *dst = b.to_ascii_lowercase();
            }
            if let Ok(s) = std::str::from_utf8(&buf[..trimmed.len()]) {
                return self.synonym_to_bit.get(s).copied().unwrap_or(0);
            }
        }
        self.synonym_to_bit
            .get(&trimmed.to_lowercase())
            .copied()
            .unwrap_or(0)
    }

    pub fn resolve_cluster_bitmask(&self, moods: &[String]) -> u64 {
        let mut mask = 0u64;
        for m in moods {
            mask |= self.resolve_cluster_bit(m);
        }
        mask
    }
}

pub fn dj_scene_bitmask(scenes: &[String]) -> u8 {
    let mut mask = 0u8;
    for s in scenes {
        mask |= scene_bit(s);
    }
    mask
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SortArc {
    Flat,
    EnergyAsc,
    EnergyDescSleep,
    WorkShuffle,
    #[serde(rename = "rediscovery_90d")]
    Rediscovery90d,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SceneCard {
    pub id: String,
    pub title: String,
    pub updated_at_ms: u64,
    pub sort_arc: SortArc,
    #[serde(default = "default_true")]
    pub tempo_null_passthrough: bool,
    #[serde(default = "default_true")]
    pub expand_whole_works: bool,
    pub rule: RuleExpr,
}

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(untagged)]
pub enum RuleExpr {
    All { all: Vec<RuleExpr> },
    Any { any: Vec<RuleExpr> },
    Not { not: Box<RuleExpr> },
    Leaf { predicate: Predicate },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Predicate {
    pub field: String,
    pub op: String,
    pub values: Vec<serde_json::Value>,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct RuleTrack {
    pub track_uid: String,
    pub title: String,
    #[serde(default)]
    pub dj_scene: Vec<String>,
    pub dj_vocals: Option<DjVocals>,
    pub dj_energy: Option<DjEnergy>,
    pub tempo_bucket: Option<TempoBucket>,
    #[serde(default)]
    pub moods: Vec<String>,
    pub genre: Option<String>,
    #[serde(default)]
    pub rating: u8,
    #[serde(default)]
    pub unplayed_days: u32,
    #[serde(default)]
    pub work_key: Option<String>,
    #[serde(default)]
    pub movement_order: Option<i32>,
    #[serde(default)]
    pub disc_number: Option<i32>,
    #[serde(default)]
    pub track_number: Option<i32>,
    #[serde(default)]
    pub composers: Vec<String>,
    #[serde(default)]
    pub conductors: Vec<String>,
    #[serde(default)]
    pub work_name: Option<String>,
}

#[inline]
fn normalized_work_key(track: &RuleTrack) -> Option<Cow<'_, str>> {
    let raw = track.work_key.as_deref()?.trim();
    if raw.is_empty() {
        return None;
    }
    if raw.bytes().all(|b| !b.is_ascii_uppercase() && b.is_ascii()) {
        Some(Cow::Borrowed(raw))
    } else {
        Some(Cow::Owned(raw.to_lowercase()))
    }
}

fn block_avg_energy_milli(block: &[(usize, &RuleTrack)]) -> u64 {
    if block.is_empty() {
        return 0;
    }
    let sum: u64 = block.iter().map(|(_, t)| energy_rank(t.dj_energy) as u64).sum();
    (sum * 1000) / (block.len() as u64)
}

fn positive_order_key(val: Option<i32>) -> (u8, i32) {
    match val {
        Some(n) if n > 0 => (0u8, n),
        _ => (1u8, i32::MAX),
    }
}

#[derive(Clone, Copy)]
enum NumericOp {
    In,
    NotIn,
    Gte,
    Gt,
    Lte,
    Lt,
    Eq,
    Neq,
}

enum NumericField {
    Rating,
    UnplayedDays,
}

#[inline]
fn scene_bit(s: &str) -> u8 {
    let t = s.trim();
    if t.eq_ignore_ascii_case("focus") {
        1 << 0
    } else if t.eq_ignore_ascii_case("coding") {
        1 << 1
    } else if t.eq_ignore_ascii_case("relax") {
        1 << 2
    } else if t.eq_ignore_ascii_case("energy") {
        1 << 3
    } else if t.eq_ignore_ascii_case("pop") {
        1 << 4
    } else {
        0
    }
}

#[inline]
fn vocals_bit(v: DjVocals) -> u8 {
    match v {
        DjVocals::Vocal => 1 << 0,
        DjVocals::Instrumental => 1 << 1,
        DjVocals::Unknown => 1 << 2,
    }
}

#[inline]
fn vocals_str_bit(s: &str) -> u8 {
    let t = s.trim();
    if t.eq_ignore_ascii_case("vocal") {
        1 << 0
    } else if t.eq_ignore_ascii_case("instrumental") {
        1 << 1
    } else if t.eq_ignore_ascii_case("unknown") {
        1 << 2
    } else {
        0
    }
}

#[inline]
fn energy_bit(e: DjEnergy) -> u8 {
    match e {
        DjEnergy::Low => 1 << 0,
        DjEnergy::Medium => 1 << 1,
        DjEnergy::High => 1 << 2,
        DjEnergy::Unknown => 1 << 3,
    }
}

#[inline]
fn energy_str_bit(s: &str) -> u8 {
    let t = s.trim();
    if t.eq_ignore_ascii_case("low") {
        1 << 0
    } else if t.eq_ignore_ascii_case("medium") {
        1 << 1
    } else if t.eq_ignore_ascii_case("high") {
        1 << 2
    } else if t.eq_ignore_ascii_case("unknown") {
        1 << 3
    } else {
        0
    }
}

#[inline]
fn tempo_bit(b: TempoBucket) -> u8 {
    match b {
        TempoBucket::VerySlow => 1 << 0,
        TempoBucket::Slow => 1 << 1,
        TempoBucket::Moderate => 1 << 2,
        TempoBucket::Fast => 1 << 3,
        TempoBucket::VeryFast => 1 << 4,
    }
}

#[inline]
fn tempo_str_bit(s: &str) -> u8 {
    let t = s.trim();
    if t.eq_ignore_ascii_case("very slow") {
        1 << 0
    } else if t.eq_ignore_ascii_case("slow") {
        1 << 1
    } else if t.eq_ignore_ascii_case("moderate") {
        1 << 2
    } else if t.eq_ignore_ascii_case("fast") {
        1 << 3
    } else if t.eq_ignore_ascii_case("very fast") {
        1 << 4
    } else {
        0
    }
}

enum CompiledPredicate {
    Always(bool),
    Numeric {
        field: NumericField,
        op: NumericOp,
        values: Box<[u64]>,
    },
    DjScene {
        negated: bool,
        mask: u8,
        extra_lower: Box<[String]>,
    },
    DjVocals {
        negated: bool,
        mask: u8,
    },
    DjEnergy {
        negated: bool,
        mask: u8,
    },
    TempoBucket {
        negated: bool,
        mask: u8,
        null_passthrough: bool,
    },
    MoodCluster {
        negated: bool,
        mask: u64,
    },
    Genre {
        negated: bool,
        values_lower: Box<[String]>,
    },
    Composers {
        negated: bool,
        values_lower: Box<[String]>,
    },
    Conductors {
        negated: bool,
        values_lower: Box<[String]>,
    },
    WorkName {
        negated: bool,
        values_lower: Box<[String]>,
    },
}

enum CompiledExpr {
    All(Box<[CompiledExpr]>),
    Any(Box<[CompiledExpr]>),
    Not(Box<CompiledExpr>),
    Leaf(CompiledPredicate),
}

const MAX_RULE_DEPTH: usize = 32;

fn compile_expr(expr: &RuleExpr, tempo_null_passthrough: bool, dict: &MoodDictionary) -> CompiledExpr {
    compile_expr_bounded(expr, tempo_null_passthrough, dict, 0)
}

fn compile_expr_bounded(
    expr: &RuleExpr,
    tempo_null_passthrough: bool,
    dict: &MoodDictionary,
    depth: usize,
) -> CompiledExpr {
    if depth >= MAX_RULE_DEPTH {
        return CompiledExpr::Leaf(CompiledPredicate::Always(false));
    }
    match expr {
        RuleExpr::All { all } => CompiledExpr::All(
            all.iter()
                .map(|e| compile_expr_bounded(e, tempo_null_passthrough, dict, depth + 1))
                .collect(),
        ),
        RuleExpr::Any { any } => CompiledExpr::Any(
            any.iter()
                .map(|e| compile_expr_bounded(e, tempo_null_passthrough, dict, depth + 1))
                .collect(),
        ),
        RuleExpr::Not { not } => CompiledExpr::Not(Box::new(compile_expr_bounded(
            not,
            tempo_null_passthrough,
            dict,
            depth + 1,
        ))),
        RuleExpr::Leaf { predicate } => {
            CompiledExpr::Leaf(compile_predicate(predicate, tempo_null_passthrough, dict))
        }
    }
}

fn compile_predicate(
    pred: &Predicate,
    tempo_null_passthrough: bool,
    dict: &MoodDictionary,
) -> CompiledPredicate {
    let op_trimmed = pred.op.trim();
    match pred.field.as_str() {
        "min_rating" | "rating" | "unplayed_days_gte" | "unplayed_days" => {
            let field = if matches!(pred.field.as_str(), "min_rating" | "rating") {
                NumericField::Rating
            } else {
                NumericField::UnplayedDays
            };
            let op_lower = op_trimmed.to_ascii_lowercase();
            let op = match op_lower.as_str() {
                "in" => NumericOp::In,
                "not_in" => NumericOp::NotIn,
                "gte" | ">=" => NumericOp::Gte,
                "gt" | ">" => NumericOp::Gt,
                "lte" | "<=" => NumericOp::Lte,
                "lt" | "<" => NumericOp::Lt,
                "eq" | "=" | "==" => NumericOp::Eq,
                "neq" | "!=" => NumericOp::Neq,
                _ => return CompiledPredicate::Always(false),
            };
            let vals: Box<[u64]> = match op {
                NumericOp::In | NumericOp::NotIn => {
                    if pred.values.is_empty() {
                        return CompiledPredicate::Always(matches!(op, NumericOp::NotIn));
                    }
                    let parsed: Vec<u64> = pred.values.iter().filter_map(parse_json_u64).collect();
                    if parsed.is_empty() {
                        return CompiledPredicate::Always(false);
                    }
                    parsed.into_boxed_slice()
                }
                _ => {
                    let Some(threshold) = pred.values.first().and_then(parse_json_u64) else {
                        return CompiledPredicate::Always(false);
                    };
                    Box::new([threshold])
                }
            };
            return CompiledPredicate::Numeric {
                field,
                op,
                values: vals,
            };
        }
        _ => {}
    }

    let op_lower = op_trimmed.to_ascii_lowercase();
    let negated = match op_lower.as_str() {
        "in" | "eq" => false,
        "not_in" | "neq" => true,
        _ => return CompiledPredicate::Always(false),
    };

    let str_values: Vec<String> = pred
        .values
        .iter()
        .filter_map(|v| v.as_str().map(|s| s.trim().to_lowercase()))
        .collect();

    match pred.field.as_str() {
        "dj_scene" => {
            let mut mask = 0u8;
            let mut extra = Vec::new();
            for s in str_values {
                let b = scene_bit(&s);
                if b != 0 {
                    mask |= b;
                } else {
                    extra.push(s);
                }
            }
            CompiledPredicate::DjScene {
                negated,
                mask,
                extra_lower: extra.into_boxed_slice(),
            }
        }
        "dj_vocals" => {
            let mut mask = 0u8;
            for s in &str_values {
                mask |= vocals_str_bit(s);
            }
            CompiledPredicate::DjVocals { negated, mask }
        }
        "dj_energy" => {
            let mut mask = 0u8;
            for s in &str_values {
                mask |= energy_str_bit(s);
            }
            CompiledPredicate::DjEnergy { negated, mask }
        }
        "tempo_bucket" => {
            let mut mask = 0u8;
            for s in &str_values {
                mask |= tempo_str_bit(s);
            }
            CompiledPredicate::TempoBucket {
                negated,
                mask,
                null_passthrough: tempo_null_passthrough,
            }
        }
        "mood_cluster" => {
            let mut mask = 0u64;
            for s in &str_values {
                mask |= dict.resolve_cluster_bit(s);
            }
            CompiledPredicate::MoodCluster { negated, mask }
        }
        "genre" => CompiledPredicate::Genre {
            negated,
            values_lower: dedup_box(str_values),
        },
        "composer" | "composers" => CompiledPredicate::Composers {
            negated,
            values_lower: dedup_box_nonempty(str_values),
        },
        "conductor" | "conductors" => CompiledPredicate::Conductors {
            negated,
            values_lower: dedup_box_nonempty(str_values),
        },
        "work_name" => CompiledPredicate::WorkName {
            negated,
            values_lower: dedup_box_nonempty(str_values),
        },
        _ => CompiledPredicate::Always(false),
    }
}

fn dedup_box(vals: Vec<String>) -> Box<[String]> {
    let mut out = Vec::with_capacity(vals.len());
    for v in vals {
        if !out.contains(&v) {
            out.push(v);
        }
    }
    out.into_boxed_slice()
}

fn dedup_box_nonempty(vals: Vec<String>) -> Box<[String]> {
    let mut out = Vec::with_capacity(vals.len());
    for v in vals {
        if !v.is_empty() && !out.contains(&v) {
            out.push(v);
        }
    }
    out.into_boxed_slice()
}

#[inline]
fn str_eq_lower(raw_trimmed: &str, needle_lower: &str) -> bool {
    if raw_trimmed.is_ascii() && needle_lower.is_ascii() {
        raw_trimmed.eq_ignore_ascii_case(needle_lower)
    } else {
        raw_trimmed.to_lowercase() == needle_lower
    }
}

#[inline]
fn str_contains_lower_haystack(raw_trimmed: &str, needles_lower: &[String]) -> bool {
    if raw_trimmed.is_empty() || needles_lower.is_empty() {
        return false;
    }
    if raw_trimmed.is_ascii() && needles_lower.iter().all(|n| n.is_ascii()) {
        for q in needles_lower {
            if raw_trimmed.len() >= q.len()
                && raw_trimmed
                    .as_bytes()
                    .windows(q.len())
                    .any(|w| w.eq_ignore_ascii_case(q.as_bytes()))
            {
                return true;
            }
        }
        return false;
    }
    let whole = raw_trimmed.to_lowercase();
    needles_lower
        .iter()
        .any(|q| whole == *q || whole.contains(q.as_str()))
}

#[inline]
fn eval_compiled_expr(expr: &CompiledExpr, track: &RuleTrack, dict: &MoodDictionary) -> bool {
    match expr {
        CompiledExpr::All(sub) => sub.iter().all(|e| eval_compiled_expr(e, track, dict)),
        CompiledExpr::Any(sub) => sub.iter().any(|e| eval_compiled_expr(e, track, dict)),
        CompiledExpr::Not(sub) => !eval_compiled_expr(sub, track, dict),
        CompiledExpr::Leaf(pred) => eval_compiled_predicate(pred, track, dict),
    }
}

#[inline]
fn eval_compiled_predicate(
    pred: &CompiledPredicate,
    track: &RuleTrack,
    dict: &MoodDictionary,
) -> bool {
    match pred {
        CompiledPredicate::Always(v) => *v,
        CompiledPredicate::Numeric { field, op, values } => {
            let actual = match field {
                NumericField::Rating => track.rating as u64,
                NumericField::UnplayedDays => track.unplayed_days as u64,
            };
            match op {
                NumericOp::In => values.iter().any(|&v| v == actual),
                NumericOp::NotIn => values.iter().all(|&v| v != actual),
                NumericOp::Gte => actual >= values[0],
                NumericOp::Gt => actual > values[0],
                NumericOp::Lte => actual <= values[0],
                NumericOp::Lt => actual < values[0],
                NumericOp::Eq => actual == values[0],
                NumericOp::Neq => actual != values[0],
            }
        }
        CompiledPredicate::DjScene {
            negated,
            mask,
            extra_lower,
        } => {
            let hit = track.dj_scene.iter().any(|s| {
                let b = scene_bit(s);
                if b != 0 {
                    (*mask & b) != 0
                } else if !extra_lower.is_empty() {
                    let t = s.trim();
                    extra_lower.iter().any(|q| str_eq_lower(t, q))
                } else {
                    false
                }
            });
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::DjVocals { negated, mask } => {
            let actual = vocals_bit(track.dj_vocals.unwrap_or(DjVocals::Unknown));
            let hit = (*mask & actual) != 0;
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::DjEnergy { negated, mask } => {
            let actual = energy_bit(track.dj_energy.unwrap_or(DjEnergy::Unknown));
            let hit = (*mask & actual) != 0;
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::TempoBucket {
            negated,
            mask,
            null_passthrough,
        } => match track.tempo_bucket {
            None => *null_passthrough,
            Some(bucket) => {
                let hit = (*mask & tempo_bit(bucket)) != 0;
                if *negated { !hit } else { hit }
            }
        },
        CompiledPredicate::MoodCluster { negated, mask } => {
            let hit = *mask != 0
                && track
                    .moods
                    .iter()
                    .any(|m| (dict.resolve_cluster_bit(m) & *mask) != 0);
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::Genre {
            negated,
            values_lower,
        } => {
            let hit = track
                .genre
                .as_ref()
                .map(|g| {
                    let whole_trimmed = g.trim();
                    values_lower.iter().any(|q| str_eq_lower(whole_trimmed, q))
                        || g.split([';', ',', '/']).any(|part| {
                            let pt = part.trim();
                            !pt.is_empty() && values_lower.iter().any(|q| str_eq_lower(pt, q))
                        })
                })
                .unwrap_or(false);
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::Composers {
            negated,
            values_lower,
        } => {
            let hit = track
                .composers
                .iter()
                .any(|c| str_contains_lower_haystack(c.trim(), values_lower));
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::Conductors {
            negated,
            values_lower,
        } => {
            let hit = track
                .conductors
                .iter()
                .any(|c| str_contains_lower_haystack(c.trim(), values_lower));
            if *negated { !hit } else { hit }
        }
        CompiledPredicate::WorkName {
            negated,
            values_lower,
        } => {
            let hit = track
                .work_name
                .as_ref()
                .map(|w| str_contains_lower_haystack(w.trim(), values_lower))
                .unwrap_or(false);
            if *negated { !hit } else { hit }
        }
    }
}

fn evaluate_scene_with_work_keys(
    scene: &SceneCard,
    tracks: &[RuleTrack],
    work_keys: &[Option<Cow<'_, str>>],
    dict: &MoodDictionary,
) -> Vec<String> {
    let compiled = compile_expr(&scene.rule, scene.tempo_null_passthrough, dict);
    let mut direct_hits = vec![false; tracks.len()];
    let mut matched_work_keys: HashSet<&str> = HashSet::new();

    for (idx, track) in tracks.iter().enumerate() {
        if eval_compiled_expr(&compiled, track, dict) {
            direct_hits[idx] = true;
            if scene.expand_whole_works
                && let Some(wk) = work_keys[idx].as_deref()
            {
                matched_work_keys.insert(wk);
            }
        }
    }

    enum TrackBlock<'a> {
        Single(usize, &'a RuleTrack),
        Work(Vec<(usize, &'a RuleTrack)>),
    }

    impl<'a> TrackBlock<'a> {
        #[inline]
        fn len(&self) -> usize {
            match self {
                Self::Single(_, _) => 1,
                Self::Work(v) => v.len(),
            }
        }

        #[inline]
        fn avg_energy_milli(&self) -> u64 {
            match self {
                Self::Single(_, t) => u64::from(energy_rank(t.dj_energy)) * 1000,
                Self::Work(v) => block_avg_energy_milli(v),
            }
        }

        #[inline]
        fn max_unplayed_days(&self) -> u32 {
            match self {
                Self::Single(_, t) => t.unplayed_days,
                Self::Work(v) => v.iter().map(|(_, t)| t.unplayed_days).max().unwrap_or(0),
            }
        }

        fn push_work(&mut self, item: (usize, &'a RuleTrack)) {
            match self {
                Self::Single(first_idx, first_track) => {
                    let first = (*first_idx, *first_track);
                    *self = Self::Work(vec![first, item]);
                }
                Self::Work(v) => v.push(item),
            }
        }
    }

    let mut blocks: Vec<(usize, TrackBlock<'_>)> = Vec::new();
    let mut work_indices: HashMap<&str, usize> = HashMap::new();

    for (idx, track) in tracks.iter().enumerate() {
        let include = direct_hits[idx]
            || (scene.expand_whole_works
                && !matched_work_keys.is_empty()
                && work_keys[idx]
                    .as_deref()
                    .map(|wk| matched_work_keys.contains(wk))
                    .unwrap_or(false));
        if !include {
            continue;
        }
        if let Some(work_key) = work_keys[idx].as_deref() {
            if let Some(&slot) = work_indices.get(work_key) {
                blocks[slot].1.push_work((idx, track));
            } else {
                let slot = blocks.len();
                work_indices.insert(work_key, slot);
                blocks.push((idx, TrackBlock::Single(idx, track)));
            }
        } else {
            blocks.push((idx, TrackBlock::Single(idx, track)));
        }
    }

    for (_, blk) in &mut blocks {
        if let TrackBlock::Work(items) = blk
            && items.len() > 1
        {
            items.sort_by_key(|(idx, track)| {
                (
                    positive_order_key(track.disc_number),
                    positive_order_key(track.movement_order),
                    positive_order_key(track.track_number),
                    *idx,
                )
            });
        }
    }

    match scene.sort_arc {
        SortArc::Flat | SortArc::WorkShuffle => {}
        SortArc::EnergyAsc => {
            blocks.sort_by_cached_key(|(first_idx, blk)| (blk.avg_energy_milli(), *first_idx));
        }
        SortArc::EnergyDescSleep => {
            blocks.sort_by_cached_key(|(first_idx, blk)| {
                (std::cmp::Reverse(blk.avg_energy_milli()), *first_idx)
            });
        }
        SortArc::Rediscovery90d => {
            blocks.sort_by_cached_key(|(first_idx, blk)| {
                (std::cmp::Reverse(blk.max_unplayed_days()), *first_idx)
            });
        }
    }

    let total_out: usize = blocks.iter().map(|(_, blk)| blk.len()).sum();
    let mut out = Vec::with_capacity(total_out);
    for (_, blk) in blocks {
        match blk {
            TrackBlock::Single(_, t) => out.push(t.track_uid.clone()),
            TrackBlock::Work(items) => {
                for (_, t) in items {
                    out.push(t.track_uid.clone());
                }
            }
        }
    }
    out
}

pub fn evaluate_scene(scene: &SceneCard, tracks: &[RuleTrack]) -> Vec<String> {
    let dict = MoodDictionary::global();
    let work_keys: Vec<Option<Cow<'_, str>>> = tracks.iter().map(normalized_work_key).collect();
    evaluate_scene_with_work_keys(scene, tracks, &work_keys, dict)
}

pub fn evaluate_scenes_batch(scenes: &[SceneCard], tracks: &[RuleTrack]) -> Vec<(String, Vec<String>)> {
    let dict = MoodDictionary::global();
    let work_keys: Vec<Option<Cow<'_, str>>> = tracks.iter().map(normalized_work_key).collect();
    scenes
        .iter()
        .map(|s| {
            (
                s.id.clone(),
                evaluate_scene_with_work_keys(s, tracks, &work_keys, dict),
            )
        })
        .collect()
}

fn energy_rank(energy: Option<DjEnergy>) -> u8 {
    match energy {
        Some(DjEnergy::Low) => 1,
        Some(DjEnergy::Medium) => 2,
        Some(DjEnergy::High) => 3,
        Some(DjEnergy::Unknown) | None => 0,
    }
}

fn parse_json_u64(v: &serde_json::Value) -> Option<u64> {
    if let Some(u) = v.as_u64() {
        return Some(u);
    }
    if let Some(i) = v.as_i64() {
        return (i >= 0).then_some(i as u64);
    }
    if let Some(f) = v.as_f64() {
        return (f.is_finite() && f >= 0.0).then_some(f.round() as u64);
    }
    v.as_str().and_then(|s| s.trim().parse::<u64>().ok())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Deserialize)]
    struct GoldenFile {
        tracks: Vec<RuleTrack>,
        cases: Vec<GoldenCase>,
    }

    #[derive(Deserialize)]
    struct GoldenCase {
        name: String,
        scene: SceneCard,
        expected_track_uids: Vec<String>,
    }

    #[test]
    fn golden_rules_fixtures_match_exactly() {
        let raw = include_str!("../../../../protocol/fixtures/rules_golden.json");
        let golden: GoldenFile = serde_json::from_str(raw).expect("valid rules_golden.json");
        assert_eq!(MoodDictionary::global().cluster_count(), 5);

        for case in &golden.cases {
            let actual = evaluate_scene(&case.scene, &golden.tracks);
            assert_eq!(
                actual, case.expected_track_uids,
                "golden case '{}' mismatch",
                case.name
            );
        }
    }

    #[test]
    fn matches_unknown_vocals_energy_and_all_five_scenes() {
        let tracks = vec![
            RuleTrack {
                track_uid: "t_coding".into(),
                title: "Deep Code".into(),
                dj_scene: vec!["coding".into(), "focus".into()],
                dj_vocals: Some(DjVocals::Unknown),
                dj_energy: None,
                tempo_bucket: None,
                moods: vec![],
                genre: None,
                rating: 4,
                unplayed_days: 0,
                ..Default::default()
            },
            RuleTrack {
                track_uid: "t_pop".into(),
                title: "Upbeat Pop".into(),
                dj_scene: vec!["pop".into(), "energy".into()],
                dj_vocals: Some(DjVocals::Vocal),
                dj_energy: Some(DjEnergy::High),
                tempo_bucket: None,
                moods: vec![],
                genre: None,
                rating: 4,
                unplayed_days: 0,
                ..Default::default()
            },
        ];

        let scene = SceneCard {
            id: "55555555-5555-4555-8555-555555555555".into(),
            title: "Coding Unknown".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::All {
                all: vec![
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "dj_scene".into(),
                            op: "in".into(),
                            values: vec![serde_json::json!("coding")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "dj_vocals".into(),
                            op: "eq".into(),
                            values: vec![serde_json::json!("unknown")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "dj_energy".into(),
                            op: "eq".into(),
                            values: vec![serde_json::json!("unknown")],
                        },
                    },
                ],
            },
        };

        assert_eq!(evaluate_scene(&scene, &tracks), vec!["t_coding"]);
    }

    #[test]
    fn phase2_operators_tempo_null_passthrough_and_multi_genre_behave_accurately() {
        let tracks = vec![
            RuleTrack {
                track_uid: "t_null_tempo".into(),
                title: "No Tempo".into(),
                dj_scene: vec!["focus".into()],
                dj_vocals: Some(DjVocals::Instrumental),
                dj_energy: Some(DjEnergy::Low),
                tempo_bucket: None,
                moods: vec!["Calm".into()],
                genre: Some("Classical; Chamber Music".into()),
                rating: 3,
                unplayed_days: 15,
                ..Default::default()
            },
            RuleTrack {
                track_uid: "t_fast_rock".into(),
                title: "Fast Rock".into(),
                dj_scene: vec!["energy".into()],
                dj_vocals: Some(DjVocals::Vocal),
                dj_energy: Some(DjEnergy::High),
                tempo_bucket: Some(TempoBucket::Fast),
                moods: vec!["Energetic".into()],
                genre: Some("Rock / Indie".into()),
                rating: 5,
                unplayed_days: 5,
                ..Default::default()
            },
        ];

        // 1. tempo_null_passthrough=false with not_in must NOT match track with null tempo_bucket
        let strict_not_in = SceneCard {
            id: "s1".into(),
            title: "Strict Not In".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: false,
            expand_whole_works: true,
            rule: RuleExpr::Leaf {
                predicate: Predicate {
                    field: "tempo_bucket".into(),
                    op: "not_in".into(),
                    values: vec![serde_json::json!("slow")],
                },
            },
        };
        assert_eq!(evaluate_scene(&strict_not_in, &tracks), vec!["t_fast_rock"]);

        // 2. neq + multi-genre + numeric lt/eq
        let multi_op = SceneCard {
            id: "s2".into(),
            title: "Chamber <= 3".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::All {
                all: vec![
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "dj_vocals".into(),
                            op: "neq".into(),
                            values: vec![serde_json::json!("vocal")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "genre".into(),
                            op: "in".into(),
                            values: vec![serde_json::json!("chamber music")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "rating".into(),
                            op: "lt".into(),
                            values: vec![serde_json::json!(4)],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "unplayed_days".into(),
                            op: "eq".into(),
                            values: vec![serde_json::json!(15)],
                        },
                    },
                ],
            },
        };
        assert_eq!(evaluate_scene(&multi_op, &tracks), vec!["t_null_tempo"]);

        // 3. Unknown operator must return false rather than acting like "in"
        let unknown_op = SceneCard {
            id: "s3".into(),
            title: "Bad Op".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::Leaf {
                predicate: Predicate {
                    field: "genre".into(),
                    op: "bogus_op".into(),
                    values: vec![serde_json::json!("classical")],
                },
            },
        };
        assert!(evaluate_scene(&unknown_op, &tracks).is_empty());

        // Empty not_in on numeric field matches all (consistent with string not_in [])
        let empty_numeric_not_in = SceneCard {
            id: "s4".into(),
            title: "Empty Numeric Not In".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::Leaf {
                predicate: Predicate {
                    field: "rating".into(),
                    op: "not_in".into(),
                    values: vec![],
                },
            },
        };
        assert_eq!(evaluate_scene(&empty_numeric_not_in, &tracks).len(), 2);
    }

    #[test]
    fn classical_work_blocks_stay_atomic_across_sort_arcs_and_predicates() {
        let tracks = vec![
            RuleTrack {
                track_uid: "sym_m3".into(),
                title: "Sym 5 III".into(),
                dj_energy: Some(DjEnergy::High),
                genre: Some("Classical".into()),
                unplayed_days: 10,
                work_key: Some("beethoven_sym5::album_karajan".into()),
                movement_order: Some(3),
                composers: vec!["Ludwig van Beethoven".into()],
                conductors: vec!["Herbert von Karajan".into()],
                work_name: Some("Symphony No. 5 in C minor".into()),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "solo_mid".into(),
                title: "Intermezzo".into(),
                dj_energy: Some(DjEnergy::Medium),
                genre: Some("Classical".into()),
                unplayed_days: 40,
                composers: vec!["Johannes Brahms".into()],
                ..Default::default()
            },
            RuleTrack {
                track_uid: "sym_m1".into(),
                title: "Sym 5 I".into(),
                dj_energy: Some(DjEnergy::Medium),
                genre: Some("Classical".into()),
                unplayed_days: 120,
                work_key: Some("beethoven_sym5::album_karajan".into()),
                movement_order: Some(1),
                composers: vec!["Ludwig van Beethoven".into()],
                conductors: vec!["Herbert von Karajan".into()],
                work_name: Some("Symphony No. 5 in C minor".into()),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "sym_m2".into(),
                title: "Sym 5 II".into(),
                dj_energy: Some(DjEnergy::Low),
                genre: Some("Classical".into()),
                unplayed_days: 5,
                work_key: Some("beethoven_sym5::album_karajan".into()),
                movement_order: Some(2),
                composers: vec!["Ludwig van Beethoven".into()],
                conductors: vec!["Herbert von Karajan".into()],
                work_name: Some("Symphony No. 5 in C minor".into()),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "solo_high".into(),
                title: "Toccata".into(),
                dj_energy: Some(DjEnergy::High),
                genre: Some("Classical".into()),
                unplayed_days: 20,
                composers: vec!["Sergei Prokofiev".into()],
                ..Default::default()
            },
        ];

        // 1. Composer + conductor + work_name filtering and negative predicate
        let filtered = SceneCard {
            id: "classical_filter".into(),
            title: "Beethoven by Karajan".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::EnergyAsc,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::All {
                all: vec![
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "composer".into(),
                            op: "in".into(),
                            values: vec![serde_json::json!("Beethoven")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "conductor".into(),
                            op: "in".into(),
                            values: vec![serde_json::json!("Karajan")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "work_name".into(),
                            op: "in".into(),
                            values: vec![serde_json::json!("Symphony No. 5")],
                        },
                    },
                    RuleExpr::Leaf {
                        predicate: Predicate {
                            field: "composer".into(),
                            op: "not_in".into(),
                            values: vec![serde_json::json!("Brahms")],
                        },
                    },
                ],
            },
        };
        assert_eq!(
            evaluate_scene(&filtered, &tracks),
            vec!["sym_m1", "sym_m2", "sym_m3"]
        );

        // 2. EnergyAsc keeps multi-movement work atomic (avg energy 2000 == Medium) & movement-ordered
        let energy_asc = SceneCard {
            id: "classical_asc".into(),
            title: "Energy Asc".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::EnergyAsc,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::Leaf {
                predicate: Predicate {
                    field: "genre".into(),
                    op: "in".into(),
                    values: vec![serde_json::json!("classical")],
                },
            },
        };
        assert_eq!(
            evaluate_scene(&energy_asc, &tracks),
            vec!["sym_m1", "sym_m2", "sym_m3", "solo_mid", "solo_high"]
        );

        // 3. EnergyDescSleep keeps work atomic and places solo_high before the Medium-avg work block
        let sleep_arc = SceneCard {
            sort_arc: SortArc::EnergyDescSleep,
            ..energy_asc.clone()
        };
        assert_eq!(
            evaluate_scene(&sleep_arc, &tracks),
            vec!["solo_high", "sym_m1", "sym_m2", "sym_m3", "solo_mid"]
        );

        // 4. Rediscovery90d ranks work block by max unplayed_days (120) and keeps m1->m2->m3 intact
        let rediscovery = SceneCard {
            sort_arc: SortArc::Rediscovery90d,
            ..energy_asc
        };
        assert_eq!(
            evaluate_scene(&rediscovery, &tracks),
            vec!["sym_m1", "sym_m2", "sym_m3", "solo_mid", "solo_high"]
        );
    }

    #[test]
    fn partial_work_hits_expand_to_full_work_and_flat_orders_by_disc_movement_track() {
        let tracks = vec![
            RuleTrack {
                track_uid: "opera_cd2_m1".into(),
                title: "Act II Scene 1".into(),
                dj_energy: Some(DjEnergy::High),
                unplayed_days: 5,
                work_key: Some("opera_alb|cond::don_giovanni".into()),
                movement_order: Some(1),
                disc_number: Some(2),
                track_number: Some(1),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "opera_cd1_m2".into(),
                title: "Act I Scene 2".into(),
                dj_energy: Some(DjEnergy::Low),
                unplayed_days: 120,
                work_key: Some("opera_alb|cond::don_giovanni".into()),
                movement_order: Some(2),
                disc_number: Some(1),
                track_number: Some(2),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "opera_cd1_m1".into(),
                title: "Act I Scene 1".into(),
                dj_energy: Some(DjEnergy::Medium),
                unplayed_days: 10,
                work_key: Some("opera_alb|cond::don_giovanni".into()),
                movement_order: Some(1),
                disc_number: Some(1),
                track_number: Some(1),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "no_mvt_t2".into(),
                title: "Part 2".into(),
                dj_energy: Some(DjEnergy::Low),
                work_key: Some("suite_alb::cello_suite".into()),
                movement_order: None,
                disc_number: Some(1),
                track_number: Some(2),
                ..Default::default()
            },
            RuleTrack {
                track_uid: "no_mvt_t1".into(),
                title: "Part 1".into(),
                dj_energy: Some(DjEnergy::High),
                work_key: Some("suite_alb::cello_suite".into()),
                movement_order: None,
                disc_number: Some(1),
                track_number: Some(1),
                ..Default::default()
            },
        ];

        // Even though only low-energy movements match dj_energy=low, expand_whole_works completes each work,
        // SortArc::Flat groups them, and disc_number takes precedence over movement_order (then track_number).
        let low_flat = SceneCard {
            id: "low_flat".into(),
            title: "Low Flat".into(),
            updated_at_ms: 0,
            sort_arc: SortArc::Flat,
            tempo_null_passthrough: true,
            expand_whole_works: true,
            rule: RuleExpr::Leaf {
                predicate: Predicate {
                    field: "dj_energy".into(),
                    op: "eq".into(),
                    values: vec![serde_json::json!("low")],
                },
            },
        };
        assert_eq!(
            evaluate_scene(&low_flat, &tracks),
            vec![
                "opera_cd1_m1",
                "opera_cd1_m2",
                "opera_cd2_m1",
                "no_mvt_t1",
                "no_mvt_t2",
            ]
        );

        // Opt-out via expand_whole_works=false returns only directly matched tracks.
        let partial_only = SceneCard {
            expand_whole_works: false,
            ..low_flat.clone()
        };
        assert_eq!(
            evaluate_scene(&partial_only, &tracks),
            vec!["opera_cd1_m2", "no_mvt_t2"]
        );

        // Batch evaluation matches per-scene evaluation exactly
        let batch = evaluate_scenes_batch(&[low_flat.clone(), partial_only.clone()], &tracks);
        assert_eq!(batch.len(), 2);
        assert_eq!(batch[0].1, evaluate_scene(&low_flat, &tracks));
        assert_eq!(batch[1].1, evaluate_scene(&partial_only, &tracks));
    }
}

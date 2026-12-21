use std::collections::BTreeMap;
use std::f64::consts::PI;

use serde::{Deserialize, Serialize};

use crate::{BiquadFilter, ChannelScope, DspProfile, FilterKind};

pub const STANDARD_TEN_BAND_FREQS: [f32; 10] = [
    31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0,
];

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CanonicalGenre {
    Classical,
    Jazz,
    PopRnb,
    RockMetal,
    FolkAcoustic,
    ElectronicDance,
    OstAmbient,
    Other,
}

impl CanonicalGenre {
    pub const ALL: [Self; 8] = [
        Self::Classical,
        Self::Jazz,
        Self::PopRnb,
        Self::RockMetal,
        Self::FolkAcoustic,
        Self::ElectronicDance,
        Self::OstAmbient,
        Self::Other,
    ];

    pub fn slot_key(self) -> &'static str {
        match self {
            Self::Classical => "classical",
            Self::Jazz => "jazz",
            Self::PopRnb => "pop_rnb",
            Self::RockMetal => "rock_metal",
            Self::FolkAcoustic => "folk_acoustic",
            Self::ElectronicDance => "electronic_dance",
            Self::OstAmbient => "ost_ambient",
            Self::Other => "other",
        }
    }

    pub fn display_name(self) -> &'static str {
        match self {
            Self::Classical => "古典",
            Self::Jazz => "爵士",
            Self::PopRnb => "流行 / R&B",
            Self::RockMetal => "摇滚 / 金属",
            Self::FolkAcoustic => "民谣 / 原声",
            Self::ElectronicDance => "电子 / 舞曲",
            Self::OstAmbient => "原声 / 氛围",
            Self::Other => "其他",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum VocalClass {
    Vocal,
    Instrumental,
    Unknown,
}

impl VocalClass {
    pub const ALL: [Self; 3] = [Self::Vocal, Self::Instrumental, Self::Unknown];

    pub fn slot_key(self) -> &'static str {
        match self {
            Self::Vocal => "vocal",
            Self::Instrumental => "instrumental",
            Self::Unknown => "unknown",
        }
    }

    pub fn display_name(self) -> &'static str {
        match self {
            Self::Vocal => "人声",
            Self::Instrumental => "纯器乐",
            Self::Unknown => "未知",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AutoEqRuleOverride {
    #[serde(default)]
    pub preamp_db: f32,
    #[serde(default)]
    pub filters: Vec<BiquadFilter>,
    #[serde(default)]
    pub crossfeed_override: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AutoEqPolicy {
    #[serde(default)]
    pub enabled: bool,
    #[serde(default = "default_true")]
    pub classical_auto_crossfeed: bool,
    #[serde(default = "default_true")]
    pub lock_within_classical_work: bool,
    #[serde(default)]
    pub updated_at_ms: u64,
    #[serde(default)]
    pub custom_rules: BTreeMap<String, AutoEqRuleOverride>,
}

impl Default for AutoEqPolicy {
    fn default() -> Self {
        Self {
            enabled: false,
            classical_auto_crossfeed: true,
            lock_within_classical_work: true,
            updated_at_ms: 0,
            custom_rules: BTreeMap::new(),
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct TrackAutoEqInput {
    #[serde(default)]
    pub genres: Vec<String>,
    #[serde(default)]
    pub dj_vocals: Option<String>,
    #[serde(default)]
    pub work_name: Option<String>,
    #[serde(default)]
    pub work_key: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ResolvedAutoEq {
    pub applied: bool,
    pub genre_family: CanonicalGenre,
    pub vocal_class: VocalClass,
    pub matched_rule_key: String,
    pub display_label: String,
    pub is_custom_rule: bool,
    pub locked_to_previous_work: bool,
    pub preamp_db: f32,
    pub filters: Vec<BiquadFilter>,
    pub enable_crossfeed: bool,
    pub has_non_zero_eq: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AutoEqCatalogEntry {
    pub slot_key: String,
    pub genre_family: CanonicalGenre,
    pub vocal_class: VocalClass,
    pub label: String,
    pub default_preamp_db: f32,
    pub default_filters: Vec<BiquadFilter>,
    pub default_crossfeed: bool,
}

fn split_genre_tokens(genres: &[String]) -> Vec<String> {
    let mut out = Vec::new();
    for raw in genres {
        for part in raw.split([';', '/', ',', '、', '|']) {
            let trimmed = part.trim();
            if !trimmed.is_empty() {
                out.push(trimmed.to_lowercase());
            }
        }
    }
    out
}

fn contains_any(haystack: &str, needles: &[&str]) -> bool {
    needles.iter().any(|n| haystack.contains(n))
}

fn is_classical_token(t: &str) -> bool {
    contains_any(
        t,
        &[
            "classical",
            "古典",
            "交响",
            "协奏",
            "奏鸣",
            "室内乐",
            "歌剧",
            "巴洛克",
            "浪漫派",
            "symphon",
            "concerto",
            "konzert",
            "sonat",
            "chamber",
            "opera",
            "baroque",
            "choral",
            "orchestra",
            "quartet",
            "quintet",
            "partita",
            "cantata",
            "oratorio",
            "requiem",
            "fugal",
            "fugue",
            "nocturne",
            "prelude",
            "etude",
        ],
    )
}

pub fn classify_genre(genres: &[String], work_name: Option<&str>) -> CanonicalGenre {
    let tokens = split_genre_tokens(genres);
    for t in &tokens {
        if is_classical_token(t) {
            return CanonicalGenre::Classical;
        }
        if contains_any(
            t,
            &["jazz", "爵士", "swing", "bebop", "bossa", "smooth jazz", "fusion"],
        ) {
            return CanonicalGenre::Jazz;
        }
        if contains_any(
            t,
            &[
                "pop",
                "r&b",
                "rnb",
                "soul",
                "hip-hop",
                "hip hop",
                "rap",
                "mandopop",
                "cantopop",
                "c-pop",
                "j-pop",
                "k-pop",
                "tai-pop",
                "ballad",
                "disco",
                "funk",
                "reggaeton",
                "流行",
                "说唱",
                "嘻哈",
                "节奏布鲁斯",
            ],
        ) {
            return CanonicalGenre::PopRnb;
        }
        if contains_any(
            t,
            &[
                "rock",
                "metal",
                "punk",
                "indie",
                "alternative",
                "grunge",
                "post-rock",
                "shoegaze",
                "摇滚",
                "金属",
                "朋克",
                "独立",
            ],
        ) {
            return CanonicalGenre::RockMetal;
        }
        if contains_any(
            t,
            &[
                "folk",
                "acoustic",
                "country",
                "blues",
                "unplugged",
                "bluegrass",
                "singer-songwriter",
                "民谣",
                "原声木吉他",
                "乡村",
                "蓝调",
                "布鲁斯",
            ],
        ) {
            return CanonicalGenre::FolkAcoustic;
        }
        if contains_any(
            t,
            &[
                "electronic",
                "edm",
                "dance",
                "techno",
                "house",
                "trance",
                "synth",
                "electro",
                "dubstep",
                "drum & bass",
                "drum and bass",
                "dnb",
                "lo-fi",
                "lofi",
                "电子",
                "舞曲",
            ],
        ) {
            return CanonicalGenre::ElectronicDance;
        }
        if contains_any(
            t,
            &[
                "soundtrack",
                "ost",
                "ambient",
                "new age",
                "film score",
                "score",
                "anime",
                "acg",
                "game",
                "cinematic",
                "原声",
                "配乐",
                "新世纪",
                "氛围",
                "电影原声",
            ],
        ) {
            return CanonicalGenre::OstAmbient;
        }
    }

    if tokens.is_empty()
        && let Some(work) = work_name
    {
        let w = work.trim().to_lowercase();
        if is_classical_token(&w) {
            return CanonicalGenre::Classical;
        }
    }

    CanonicalGenre::Other
}

pub fn classify_vocal(
    dj_vocals: Option<&str>,
    genres: &[String],
    work_name: Option<&str>,
) -> VocalClass {
    if let Some(raw) = dj_vocals {
        let v = raw.trim().to_lowercase();
        if v == "vocal" {
            return VocalClass::Vocal;
        }
        if v == "instrumental" {
            return VocalClass::Instrumental;
        }
    }

    let mut combined = split_genre_tokens(genres).join(" ");
    if let Some(w) = work_name {
        combined.push(' ');
        combined.push_str(&w.trim().to_lowercase());
    }

    let vocal_signals = [
        "opera",
        "歌剧",
        "choral",
        "choir",
        "合唱",
        "lieder",
        "art song",
        "声乐",
        "cantata",
        "oratorio",
        "requiem",
        "vocal jazz",
        "vocal",
        "rap",
        "hip-hop",
        "hip hop",
        "mandopop",
        "cantopop",
        "c-pop",
        "j-pop",
        "k-pop",
        "pop",
        "ballad",
        "r&b",
        "soul",
        "singer-songwriter",
    ];
    if contains_any(&combined, &vocal_signals) {
        return VocalClass::Vocal;
    }

    let instrumental_signals = [
        "instrumental",
        "纯音乐",
        "纯器乐",
        "器乐",
        "symphon",
        "concerto",
        "konzert",
        "sonat",
        "quartet",
        "quintet",
        "trio",
        "etude",
        "étude",
        "nocturne",
        "prelude",
        "prélude",
        "fugue",
        "partita",
        "chamber",
        "室内乐",
        "solo piano",
        "piano solo",
        "string quartet",
    ];
    if contains_any(&combined, &instrumental_signals) {
        return VocalClass::Instrumental;
    }

    VocalClass::Unknown
}

fn default_ten_bands() -> Vec<BiquadFilter> {
    STANDARD_TEN_BAND_FREQS
        .iter()
        .map(|&freq_hz| BiquadFilter {
            kind: FilterKind::Peaking,
            freq_hz,
            gain_db: 0.0,
            q: 1.41,
            channel: ChannelScope::All,
        })
        .collect()
}

fn make_rule_bands(edits: &[(usize, FilterKind, f32, f32)]) -> Vec<BiquadFilter> {
    let mut bands = default_ten_bands();
    for &(idx, kind, gain_db, q) in edits {
        if let Some(b) = bands.get_mut(idx) {
            b.kind = kind;
            b.gain_db = gain_db;
            b.q = q;
        }
    }
    bands
}

fn normalize_filter_slots(mut filters: Vec<BiquadFilter>) -> Vec<BiquadFilter> {
    if filters.is_empty() {
        return default_ten_bands();
    }
    if filters.len() < 10 {
        for freq in STANDARD_TEN_BAND_FREQS.iter().skip(filters.len()) {
            filters.push(BiquadFilter {
                kind: FilterKind::Peaking,
                freq_hz: *freq,
                gain_db: 0.0,
                q: 1.41,
                channel: ChannelScope::All,
            });
        }
    } else if filters.len() > 64 {
        filters.truncate(64);
    }
    filters
}

fn is_active_filter(f: &BiquadFilter) -> bool {
    (f.gain_db.is_finite() && f.gain_db.abs() > 1e-4)
        || matches!(
            f.kind,
            FilterKind::LowPass | FilterKind::HighPass | FilterKind::Notch
        )
}

fn has_non_zero_filters(filters: &[BiquadFilter], preamp_db: f32) -> bool {
    if preamp_db.is_finite() && preamp_db.abs() > 1e-4 {
        return true;
    }
    filters.iter().any(is_active_filter)
}

fn default_spec(genre: CanonicalGenre, vocal: VocalClass) -> (f32, Vec<BiquadFilter>, bool) {
    use CanonicalGenre::*;
    use FilterKind::*;
    use VocalClass::*;

    match (genre, vocal) {
        (Classical, Instrumental) | (Classical, Unknown) => (0.0, default_ten_bands(), true),
        (Classical, Vocal) => (
            0.0,
            make_rule_bands(&[
                (6, Peaking, 1.0, 1.0),
                (7, Peaking, 0.5, 1.41),
                (8, Peaking, -0.5, 1.41),
            ]),
            false,
        ),
        (Jazz, Vocal) => (
            0.0,
            make_rule_bands(&[
                (3, Peaking, 0.8, 1.2),
                (6, Peaking, 1.5, 1.2),
                (8, HighShelf, 0.8, 0.71),
            ]),
            false,
        ),
        (Jazz, Instrumental) => (
            0.0,
            make_rule_bands(&[(1, LowShelf, 1.0, 0.71), (8, HighShelf, 1.0, 0.71)]),
            false,
        ),
        (Jazz, Unknown) => (
            0.0,
            make_rule_bands(&[(1, LowShelf, 0.8, 0.71), (8, HighShelf, 0.8, 0.71)]),
            false,
        ),
        (PopRnb, Vocal) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.5, 0.71),
                (3, Peaking, -0.8, 1.2),
                (6, Peaking, 1.2, 1.2),
                (7, Peaking, 0.8, 1.41),
                (8, HighShelf, 1.0, 0.71),
            ]),
            false,
        ),
        (PopRnb, Instrumental) => (
            0.0,
            make_rule_bands(&[(1, LowShelf, 1.5, 0.71), (8, HighShelf, 1.0, 0.71)]),
            false,
        ),
        (PopRnb, Unknown) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.2, 0.71),
                (3, Peaking, -0.6, 1.2),
                (6, Peaking, 1.0, 1.2),
                (8, HighShelf, 0.8, 0.71),
            ]),
            false,
        ),
        (RockMetal, Vocal) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.5, 0.71),
                (3, Peaking, -1.0, 1.2),
                (6, Peaking, 1.5, 1.2),
                (7, Peaking, -0.8, 1.41),
            ]),
            false,
        ),
        (RockMetal, Instrumental) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.8, 0.71),
                (3, Peaking, -1.0, 1.2),
                (7, Peaking, -0.5, 1.41),
            ]),
            false,
        ),
        (RockMetal, Unknown) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.5, 0.71),
                (3, Peaking, -1.0, 1.2),
                (7, Peaking, -0.5, 1.41),
            ]),
            false,
        ),
        (FolkAcoustic, Vocal) => (
            0.0,
            make_rule_bands(&[
                (3, Peaking, -0.5, 1.2),
                (6, Peaking, 1.2, 1.2),
                (8, HighShelf, 1.2, 0.71),
            ]),
            false,
        ),
        (FolkAcoustic, Instrumental) => (
            0.0,
            make_rule_bands(&[(3, Peaking, -0.5, 1.2), (8, HighShelf, 1.2, 0.71)]),
            false,
        ),
        (FolkAcoustic, Unknown) => (
            0.0,
            make_rule_bands(&[(3, Peaking, -0.5, 1.2), (8, HighShelf, 1.0, 0.71)]),
            false,
        ),
        (ElectronicDance, Vocal) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.8, 0.71),
                (3, Peaking, -1.0, 1.2),
                (6, Peaking, 1.2, 1.2),
            ]),
            false,
        ),
        (ElectronicDance, Instrumental) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 2.0, 0.71),
                (3, Peaking, -1.0, 1.2),
                (8, HighShelf, 1.2, 0.71),
            ]),
            false,
        ),
        (ElectronicDance, Unknown) => (
            0.0,
            make_rule_bands(&[
                (1, LowShelf, 1.8, 0.71),
                (3, Peaking, -1.0, 1.2),
                (8, HighShelf, 1.0, 0.71),
            ]),
            false,
        ),
        (OstAmbient, Vocal) => (0.0, make_rule_bands(&[(6, Peaking, 1.0, 1.2)]), false),
        (OstAmbient, Instrumental) => (
            0.0,
            make_rule_bands(&[(1, LowShelf, 1.0, 0.71), (8, HighShelf, 0.8, 0.71)]),
            false,
        ),
        (OstAmbient, Unknown) => (0.0, default_ten_bands(), false),
        (Other, Vocal) => (
            0.0,
            make_rule_bands(&[(3, Peaking, -0.6, 1.2), (6, Peaking, 1.2, 1.2)]),
            false,
        ),
        (Other, Instrumental) | (Other, Unknown) => (0.0, default_ten_bands(), false),
    }
}

pub fn default_auto_eq_catalog() -> Vec<AutoEqCatalogEntry> {
    let mut entries = Vec::with_capacity(CanonicalGenre::ALL.len() * VocalClass::ALL.len());
    for genre in CanonicalGenre::ALL {
        for vocal in VocalClass::ALL {
            let slot_key = format!("{}:{}", genre.slot_key(), vocal.slot_key());
            let label = format!("{} · {}", genre.display_name(), vocal.display_name());
            let (default_preamp_db, default_filters, default_crossfeed) = default_spec(genre, vocal);
            entries.push(AutoEqCatalogEntry {
                slot_key,
                genre_family: genre,
                vocal_class: vocal,
                label,
                default_preamp_db,
                default_filters,
                default_crossfeed,
            });
        }
    }
    entries
}

pub fn resolve_auto_eq(
    policy: &AutoEqPolicy,
    track: &TrackAutoEqInput,
    previous_work_key: Option<&str>,
    previous_resolved: Option<&ResolvedAutoEq>,
) -> ResolvedAutoEq {
    let genre_family = classify_genre(&track.genres, track.work_name.as_deref());
    let vocal_class = classify_vocal(
        track.dj_vocals.as_deref(),
        &track.genres,
        track.work_name.as_deref(),
    );
    let exact_key = format!("{}:{}", genre_family.slot_key(), vocal_class.slot_key());
    let label = format!("{} · {}", genre_family.display_name(), vocal_class.display_name());

    if !policy.enabled {
        return ResolvedAutoEq {
            applied: false,
            genre_family,
            vocal_class,
            matched_rule_key: exact_key,
            display_label: label,
            is_custom_rule: false,
            locked_to_previous_work: false,
            preamp_db: 0.0,
            filters: default_ten_bands(),
            enable_crossfeed: false,
            has_non_zero_eq: false,
        };
    }

    if policy.lock_within_classical_work
        && genre_family == CanonicalGenre::Classical
        && let (Some(prev_key), Some(cur_key), Some(prev_res)) = (
            previous_work_key.map(str::trim).filter(|s| !s.is_empty()),
            track.work_key.as_deref().map(str::trim).filter(|s| !s.is_empty()),
            previous_resolved,
        )
        && prev_key.eq_ignore_ascii_case(cur_key)
        && prev_res.applied
    {
        let mut locked = prev_res.clone();
        locked.locked_to_previous_work = true;
        locked.filters = normalize_filter_slots(locked.filters);
        locked.has_non_zero_eq = has_non_zero_filters(&locked.filters, locked.preamp_db);
        return locked;
    }

    let candidate_keys = [
        exact_key.clone(),
        format!("{}:any", genre_family.slot_key()),
        format!("any:{}", vocal_class.slot_key()),
    ];

    let (_, default_filters, default_crossfeed) = default_spec(genre_family, vocal_class);
    let classical_crossfeed =
        genre_family == CanonicalGenre::Classical && vocal_class != VocalClass::Vocal && policy.classical_auto_crossfeed;

    for key in &candidate_keys {
        if let Some(custom) = policy.custom_rules.get(key) {
            let filters = normalize_filter_slots(custom.filters.clone());
            let raw_preamp = if custom.preamp_db.is_finite() { custom.preamp_db } else { 0.0 };
            let preamp_db = raw_preamp.clamp(-48.0, 6.0);
            let enable_crossfeed = custom
                .crossfeed_override
                .unwrap_or(default_crossfeed && policy.classical_auto_crossfeed);
            return ResolvedAutoEq {
                applied: true,
                genre_family,
                vocal_class,
                matched_rule_key: key.clone(),
                display_label: format!("{label} (自定义)"),
                is_custom_rule: true,
                locked_to_previous_work: false,
                preamp_db,
                has_non_zero_eq: has_non_zero_filters(&filters, preamp_db),
                filters,
                enable_crossfeed,
            };
        }
    }

    ResolvedAutoEq {
        applied: true,
        genre_family,
        vocal_class,
        matched_rule_key: exact_key,
        display_label: label,
        is_custom_rule: false,
        locked_to_previous_work: false,
        preamp_db: 0.0,
        has_non_zero_eq: has_non_zero_filters(&default_filters, 0.0),
        filters: default_filters,
        enable_crossfeed: if genre_family == CanonicalGenre::Classical {
            classical_crossfeed
        } else {
            default_crossfeed
        },
    }
}

struct NormalizedBiquad {
    nb0: f64,
    nb1: f64,
    nb2: f64,
    na1: f64,
    na2: f64,
}

fn precompute_normalized_biquad(filter: &BiquadFilter, sample_rate_hz: f64) -> NormalizedBiquad {
    let fs = if sample_rate_hz.is_finite() { sample_rate_hz.max(8000.0) } else { 48000.0 };
    let raw_fc = if filter.freq_hz.is_finite() { filter.freq_hz as f64 } else { 1000.0 };
    let raw_q = if filter.q.is_finite() { filter.q as f64 } else { 0.707 };
    let raw_gain = if filter.gain_db.is_finite() { filter.gain_db as f64 } else { 0.0 };
    let fc = raw_fc.clamp(10.0, fs * 0.49);
    let w0 = 2.0 * PI * fc / fs;
    let cos_w0 = w0.cos();
    let sin_w0 = w0.sin();
    let q = raw_q.clamp(0.05, 30.0);
    let alpha = sin_w0 / (2.0 * q);
    let a = 10.0_f64.powf(raw_gain.clamp(-48.0, 48.0) / 40.0);

    let (b0, b1, b2, a0, a1, a2) = match filter.kind {
        FilterKind::Peaking => (
            1.0 + alpha * a,
            -2.0 * cos_w0,
            1.0 - alpha * a,
            1.0 + alpha / a,
            -2.0 * cos_w0,
            1.0 - alpha / a,
        ),
        FilterKind::LowShelf => {
            let k = 2.0 * a.sqrt() * alpha;
            (
                a * ((a + 1.0) - (a - 1.0) * cos_w0 + k),
                2.0 * a * ((a - 1.0) - (a + 1.0) * cos_w0),
                a * ((a + 1.0) - (a - 1.0) * cos_w0 - k),
                (a + 1.0) + (a - 1.0) * cos_w0 + k,
                -2.0 * ((a - 1.0) + (a + 1.0) * cos_w0),
                (a + 1.0) + (a - 1.0) * cos_w0 - k,
            )
        }
        FilterKind::HighShelf => {
            let k = 2.0 * a.sqrt() * alpha;
            (
                a * ((a + 1.0) + (a - 1.0) * cos_w0 + k),
                -2.0 * a * ((a - 1.0) + (a + 1.0) * cos_w0),
                a * ((a + 1.0) + (a - 1.0) * cos_w0 - k),
                (a + 1.0) - (a - 1.0) * cos_w0 + k,
                2.0 * ((a - 1.0) - (a + 1.0) * cos_w0),
                (a + 1.0) - (a - 1.0) * cos_w0 - k,
            )
        }
        FilterKind::LowPass => (
            (1.0 - cos_w0) * 0.5,
            1.0 - cos_w0,
            (1.0 - cos_w0) * 0.5,
            1.0 + alpha,
            -2.0 * cos_w0,
            1.0 - alpha,
        ),
        FilterKind::HighPass => (
            (1.0 + cos_w0) * 0.5,
            -(1.0 + cos_w0),
            (1.0 + cos_w0) * 0.5,
            1.0 + alpha,
            -2.0 * cos_w0,
            1.0 - alpha,
        ),
        FilterKind::Notch => (
            1.0,
            -2.0 * cos_w0,
            1.0,
            1.0 + alpha,
            -2.0 * cos_w0,
            1.0 - alpha,
        ),
    };

    NormalizedBiquad {
        nb0: b0 / a0,
        nb1: b1 / a0,
        nb2: b2 / a0,
        na1: a1 / a0,
        na2: a2 / a0,
    }
}

fn eval_chain_peak_boost_db(
    biquads: &[NormalizedBiquad],
    probe_freqs: &[f64],
    fs: f64,
) -> f64 {
    if biquads.is_empty() {
        return 0.0;
    }
    let mut max_db = 0.0_f64;
    for &freq in probe_freqs {
        let w = 2.0 * PI * freq / fs;
        let (sw, cw) = w.sin_cos();
        let (s2w, c2w) = (2.0 * w).sin_cos();
        let mut mag_sq = 1.0_f64;
        for b in biquads {
            let num_re = b.nb0 + b.nb1 * cw + b.nb2 * c2w;
            let num_im = -(b.nb1 * sw + b.nb2 * s2w);
            let den_re = 1.0 + b.na1 * cw + b.na2 * c2w;
            let den_im = -(b.na1 * sw + b.na2 * s2w);
            let den_sq = den_re * den_re + den_im * den_im;
            if den_sq > 1e-24 {
                mag_sq *= (num_re * num_re + num_im * num_im) / den_sq;
            }
        }
        if mag_sq > 1.0 && mag_sq.is_finite() {
            let db = 10.0 * mag_sq.log10();
            if db > max_db {
                max_db = db;
            }
        }
    }
    max_db
}

pub(crate) fn compute_cascade_peak_boost_db(filters: &[BiquadFilter], sample_rate_hz: f64) -> f32 {
    let fs = if sample_rate_hz.is_finite() && sample_rate_hz > 0.0 {
        sample_rate_hz.max(8000.0)
    } else {
        48000.0
    };
    let active: Vec<&BiquadFilter> = filters.iter().filter(|f| is_active_filter(f)).collect();
    if active.is_empty() {
        return 0.0f32;
    }

    let left_biquads: Vec<NormalizedBiquad> = active
        .iter()
        .filter(|f| f.channel != ChannelScope::Right)
        .map(|f| precompute_normalized_biquad(f, fs))
        .collect();
    let right_biquads: Vec<NormalizedBiquad> = active
        .iter()
        .filter(|f| f.channel != ChannelScope::Left)
        .map(|f| precompute_normalized_biquad(f, fs))
        .collect();

    let f_min = 10.0_f64.ln();
    let f_max = (fs * 0.49).max(100.0).ln();
    let steps = 256usize;
    let inv_steps_minus_1 = 1.0 / ((steps - 1) as f64);
    let mut probe_freqs = Vec::with_capacity(steps + 2 + active.len() * 9);
    probe_freqs.push(0.0);
    probe_freqs.push(fs * 0.49);
    for i in 0..steps {
        probe_freqs.push((f_min + (f_max - f_min) * (i as f64) * inv_steps_minus_1).exp());
    }
    for f in &active {
        if f.freq_hz.is_finite() {
            let fc = (f.freq_hz as f64).clamp(10.0, fs * 0.49);
            probe_freqs.push(fc);
            // Resonant LP/HP and high-Q LowShelf/HighShelf filters (Q > 1/sqrt(2)) peak off-center.
            if matches!(
                f.kind,
                FilterKind::LowPass | FilterKind::HighPass | FilterKind::LowShelf | FilterKind::HighShelf
            ) && f.q.is_finite()
            {
                let q = (f.q as f64).clamp(0.05, 30.0);
                if q > std::f64::consts::FRAC_1_SQRT_2 {
                    let factor = (1.0 - 1.0 / (2.0 * q * q)).max(0.0).sqrt();
                    let f_res = if matches!(f.kind, FilterKind::LowPass | FilterKind::LowShelf) {
                        fc * factor
                    } else if factor > 1e-4 {
                        fc / factor
                    } else {
                        fc
                    };
                    probe_freqs.push(f_res.clamp(10.0, fs * 0.49));
                    if matches!(f.kind, FilterKind::LowShelf | FilterKind::HighShelf) {
                        for &mult in &[0.65, 0.75, 0.85, 0.92, 1.08, 1.18, 1.35] {
                            probe_freqs.push((fc * mult).clamp(10.0, fs * 0.49));
                        }
                    }
                }
            }
        }
    }

    let left_peak = eval_chain_peak_boost_db(&left_biquads, &probe_freqs, fs);
    let right_peak = eval_chain_peak_boost_db(&right_biquads, &probe_freqs, fs);
    left_peak.max(right_peak) as f32
}

pub fn compose_dsp_profiles(device_profile: &DspProfile, content_profile: &DspProfile) -> DspProfile {
    compose_dsp_profiles_at_rate(device_profile, content_profile, 48000.0)
}

pub fn compose_dsp_profiles_at_rate(
    device_profile: &DspProfile,
    content_profile: &DspProfile,
    sample_rate_hz: f64,
) -> DspProfile {
    let total = device_profile.filters.len() + content_profile.filters.len();
    let prune_inactive = total > 64;
    let mut filters = Vec::with_capacity(total.min(64));
    // Prune zero-gain placeholder bands only when combined bands would exceed the 64-band cap
    // so UI slot alignment (<=64 bands) stays intact while active bands are never evicted.
    for f in &device_profile.filters {
        if prune_inactive && !is_active_filter(f) {
            continue;
        }
        if filters.len() >= 64 {
            break;
        }
        filters.push(f.clone());
    }
    for f in &content_profile.filters {
        if prune_inactive && !is_active_filter(f) {
            continue;
        }
        if filters.len() >= 64 {
            break;
        }
        filters.push(f.clone());
    }

    let peak_boost_db = compute_cascade_peak_boost_db(&filters, sample_rate_hz);
    let dev_pre = if device_profile.preamp_db.is_finite() {
        device_profile.preamp_db
    } else {
        0.0
    };
    let cnt_pre = if content_profile.preamp_db.is_finite() {
        content_profile.preamp_db
    } else {
        0.0
    };
    let preamp_db = (-peak_boost_db).min(dev_pre.min(cnt_pre)).clamp(-48.0, 6.0);
    DspProfile { preamp_db, filters }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classifies_multilingual_and_multi_genre_tracks() {
        assert_eq!(
            classify_genre(&["交响曲; 古典".to_string()], None),
            CanonicalGenre::Classical
        );
        assert_eq!(
            classify_genre(&["Vocal Jazz / Swing".to_string()], None),
            CanonicalGenre::Jazz
        );
        assert_eq!(
            classify_genre(&["Mandopop".to_string()], None),
            CanonicalGenre::PopRnb
        );
        assert_eq!(
            classify_genre(&[], Some("Symphony No. 9 in D minor")),
            CanonicalGenre::Classical
        );
    }

    #[test]
    fn classifies_vocal_with_explicit_override_and_safe_heuristics() {
        assert_eq!(
            classify_vocal(Some("instrumental"), &["Pop".to_string()], None),
            VocalClass::Instrumental
        );
        assert_eq!(
            classify_vocal(Some("unknown"), &["Classical; Opera".to_string()], None),
            VocalClass::Vocal
        );
        assert_eq!(
            classify_vocal(None, &["Classical".to_string()], Some("Piano Concerto No. 2")),
            VocalClass::Instrumental
        );
        assert_eq!(
            classify_vocal(None, &["Alternative".to_string()], None),
            VocalClass::Unknown
        );
    }

    #[test]
    fn classical_instrumental_stays_flat_and_links_crossfeed() {
        let policy = AutoEqPolicy {
            enabled: true,
            classical_auto_crossfeed: true,
            lock_within_classical_work: true,
            ..Default::default()
        };
        let track = TrackAutoEqInput {
            genres: vec!["Classical".to_string()],
            dj_vocals: Some("instrumental".to_string()),
            work_name: Some("Symphony No. 5".to_string()),
            work_key: Some("alb|cond::sym5".to_string()),
        };
        let res = resolve_auto_eq(&policy, &track, None, None);
        assert!(res.applied);
        assert_eq!(res.genre_family, CanonicalGenre::Classical);
        assert_eq!(res.vocal_class, VocalClass::Instrumental);
        assert!(!res.has_non_zero_eq);
        assert!(res.filters.iter().all(|f| f.gain_db.abs() < 1e-6));
        assert!(res.enable_crossfeed);
    }

    #[test]
    fn locks_vocal_character_within_same_classical_work() {
        let policy = AutoEqPolicy {
            enabled: true,
            classical_auto_crossfeed: true,
            lock_within_classical_work: true,
            ..Default::default()
        };
        let mov1 = TrackAutoEqInput {
            genres: vec!["Classical".to_string()],
            dj_vocals: Some("instrumental".to_string()),
            work_name: Some("Symphony No. 9".to_string()),
            work_key: Some("beethoven9".to_string()),
        };
        let res1 = resolve_auto_eq(&policy, &mov1, None, None);
        let mov4 = TrackAutoEqInput {
            genres: vec!["Classical".to_string()],
            dj_vocals: Some("vocal".to_string()),
            work_name: Some("Symphony No. 9".to_string()),
            work_key: Some("beethoven9".to_string()),
        };
        let res4 = resolve_auto_eq(&policy, &mov4, Some("beethoven9"), Some(&res1));
        assert!(res4.locked_to_previous_work);
        assert!(!res4.has_non_zero_eq);
        assert!(res4.enable_crossfeed);
    }

    #[test]
    fn custom_rule_takes_precedence_and_compose_prevents_same_band_clipping() {
        let mut policy = AutoEqPolicy {
            enabled: true,
            ..Default::default()
        };
        policy.custom_rules.insert(
            "jazz:vocal".to_string(),
            AutoEqRuleOverride {
                preamp_db: -1.0,
                filters: vec![BiquadFilter {
                    kind: FilterKind::LowShelf,
                    freq_hz: 62.0,
                    gain_db: 3.0,
                    q: 0.71,
                    channel: ChannelScope::All,
                }],
                crossfeed_override: Some(true),
            },
        );
        let track = TrackAutoEqInput {
            genres: vec!["Jazz".to_string()],
            dj_vocals: Some("vocal".to_string()),
            ..Default::default()
        };
        let resolved = resolve_auto_eq(&policy, &track, None, None);
        assert!(resolved.is_custom_rule);
        assert_eq!(resolved.filters.len(), 10);
        assert!(resolved.enable_crossfeed);

        let device = DspProfile {
            preamp_db: 0.0,
            filters: vec![BiquadFilter {
                kind: FilterKind::LowShelf,
                freq_hz: 62.0,
                gain_db: 4.0,
                q: 0.71,
                channel: ChannelScope::All,
            }],
        };
        let content = DspProfile {
            preamp_db: resolved.preamp_db,
            filters: resolved.filters,
        };
        let composed = compose_dsp_profiles(&device, &content);
        assert!(composed.preamp_db <= -6.8, "same-band boost must protect headroom, got {}", composed.preamp_db);

        let disjoint_device = DspProfile {
            preamp_db: 0.0,
            filters: vec![BiquadFilter {
                kind: FilterKind::Peaking,
                freq_hz: 8000.0,
                gain_db: 3.0,
                q: 1.41,
                channel: ChannelScope::All,
            }],
        };
        let disjoint_content = DspProfile {
            preamp_db: 0.0,
            filters: vec![BiquadFilter {
                kind: FilterKind::Peaking,
                freq_hz: 62.0,
                gain_db: 2.5,
                q: 1.41,
                channel: ChannelScope::All,
            }],
        };
        let composed_disjoint = compose_dsp_profiles(&disjoint_device, &disjoint_content);
        assert!(
            composed_disjoint.preamp_db > -3.5 && composed_disjoint.preamp_db <= -2.9,
            "disjoint bands should not over-attenuate sum of gains, got {}",
            composed_disjoint.preamp_db
        );

        let narrow_high_q = DspProfile {
            preamp_db: 0.0,
            filters: vec![BiquadFilter {
                kind: FilterKind::Peaking,
                freq_hz: 1070.0,
                gain_db: 12.0,
                q: 15.0,
                channel: ChannelScope::All,
            }],
        };
        let composed_q = compose_dsp_profiles(&narrow_high_q, &DspProfile::default());
        assert!(composed_q.preamp_db <= -11.9, "high-Q peak missed: {}", composed_q.preamp_db);
    }
}

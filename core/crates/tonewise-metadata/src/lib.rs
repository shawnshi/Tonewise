use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::sync::OnceLock;

pub mod classical;
pub mod cue;
#[cfg(feature = "probe")]
pub mod probe;
pub mod sacd_iso;
pub use classical::{
    ParsedWorkMovement, SeparatedPerformers, abbreviate_ensemble, build_classical_credit_tiers,
    classify_composer_era, classify_work_form, format_roman_numeral, is_classical_track,
    parse_movement_prefix, parse_roman_numeral, separate_performers, split_work_and_movement,
};
pub use cue::{CueSheet, CueTrack, parse_cue_sheet};
pub use sacd_iso::{SacdFrameFormat, SacdIsoInfo, SacdTrackInfo, parse_sacd_iso};

const ARTIST_WHITELIST_JSON: &str =
    include_str!("../../../../protocol/dictionaries/artist_whitelist.json");
const ARTIST_ALIASES_JSON: &str =
    include_str!("../../../../protocol/dictionaries/artist_aliases.json");
const GENRE_ALIASES_JSON: &str =
    include_str!("../../../../protocol/dictionaries/genre_aliases.json");

#[derive(Debug, Clone, Deserialize)]
struct ArtistWhitelistFile {
    protected_names: Vec<String>,
}

#[derive(Debug, Clone, Deserialize)]
struct ArtistAliasesFile {
    #[serde(default)]
    canonical_aliases: HashMap<String, String>,
    #[serde(default)]
    multi_value_aliases: HashMap<String, Vec<String>>,
    #[serde(default)]
    composer_short_aliases: HashMap<String, String>,
}

struct ArtistAliasTable {
    canonical_aliases: HashMap<String, String>,
    multi_value_aliases: HashMap<String, Vec<String>>,
    composer_short_aliases: HashMap<String, String>,
}

struct WhitelistEntry {
    raw: String,
    lower_chars: Vec<char>,
    is_ascii: bool,
}

static WHITELIST: OnceLock<Vec<String>> = OnceLock::new();
static WHITELIST_COMPILED: OnceLock<Vec<WhitelistEntry>> = OnceLock::new();
static ALIASES: OnceLock<ArtistAliasTable> = OnceLock::new();

pub fn artist_whitelist() -> &'static [String] {
    WHITELIST
        .get_or_init(|| {
            let parsed: ArtistWhitelistFile = serde_json::from_str(ARTIST_WHITELIST_JSON)
                .expect("invalid protocol/dictionaries/artist_whitelist.json");
            parsed.protected_names
        })
        .as_slice()
}

fn compiled_whitelist() -> &'static [WhitelistEntry] {
    WHITELIST_COMPILED
        .get_or_init(|| {
            artist_whitelist()
                .iter()
                .map(|raw| {
                    let lower_chars: Vec<char> =
                        raw.chars().flat_map(char::to_lowercase).collect();
                    let is_ascii = raw.is_ascii();
                    WhitelistEntry {
                        raw: raw.clone(),
                        lower_chars,
                        is_ascii,
                    }
                })
                .collect()
        })
        .as_slice()
}

fn artist_aliases() -> &'static ArtistAliasTable {
    ALIASES.get_or_init(|| {
        let parsed: ArtistAliasesFile = serde_json::from_str(ARTIST_ALIASES_JSON)
            .expect("invalid protocol/dictionaries/artist_aliases.json");
        let mut canonical_aliases = HashMap::with_capacity(parsed.canonical_aliases.len());
        for (k, v) in parsed.canonical_aliases {
            let norm_k = normalize_punctuation_and_hygiene(&k).to_lowercase();
            let norm_v = normalize_punctuation_and_hygiene(&v);
            if !norm_k.is_empty() && !norm_v.is_empty() {
                canonical_aliases.insert(norm_k, norm_v);
            }
        }
        let mut multi_value_aliases = HashMap::with_capacity(parsed.multi_value_aliases.len());
        for (k, vals) in parsed.multi_value_aliases {
            let norm_k = normalize_punctuation_and_hygiene(&k).to_lowercase();
            let norm_vals: Vec<String> = vals
                .into_iter()
                .map(|v| normalize_punctuation_and_hygiene(&v))
                .filter(|v| !v.is_empty())
                .collect();
            if !norm_k.is_empty() && !norm_vals.is_empty() {
                multi_value_aliases.insert(norm_k, norm_vals);
            }
        }
        let mut composer_short_aliases =
            HashMap::with_capacity(parsed.composer_short_aliases.len());
        for (k, v) in parsed.composer_short_aliases {
            let norm_k = normalize_punctuation_and_hygiene(&k).to_lowercase();
            let norm_v = normalize_punctuation_and_hygiene(&v);
            if !norm_k.is_empty() && !norm_v.is_empty() {
                composer_short_aliases.insert(norm_k, norm_v);
            }
        }
        ArtistAliasTable {
            canonical_aliases,
            multi_value_aliases,
            composer_short_aliases,
        }
    })
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DjVocals {
    Vocal,
    Instrumental,
    Unknown,
}

impl DjVocals {
    pub fn parse(raw: &str) -> Option<Self> {
        let trimmed = raw.trim();
        if trimmed.eq_ignore_ascii_case("vocal") {
            Some(Self::Vocal)
        } else if trimmed.eq_ignore_ascii_case("instrumental") {
            Some(Self::Instrumental)
        } else if trimmed.eq_ignore_ascii_case("unknown") {
            Some(Self::Unknown)
        } else {
            None
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Vocal => "vocal",
            Self::Instrumental => "instrumental",
            Self::Unknown => "unknown",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DjEnergy {
    Low,
    Medium,
    High,
    Unknown,
}

impl DjEnergy {
    pub fn parse(raw: &str) -> Option<Self> {
        let trimmed = raw.trim();
        if trimmed.eq_ignore_ascii_case("low") {
            Some(Self::Low)
        } else if trimmed.eq_ignore_ascii_case("medium") {
            Some(Self::Medium)
        } else if trimmed.eq_ignore_ascii_case("high") {
            Some(Self::High)
        } else if trimmed.eq_ignore_ascii_case("unknown") {
            Some(Self::Unknown)
        } else {
            None
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Low => "low",
            Self::Medium => "medium",
            Self::High => "high",
            Self::Unknown => "unknown",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DjScene {
    Focus,
    Coding,
    Relax,
    Energy,
    Pop,
}

impl DjScene {
    pub fn parse(raw: &str) -> Option<Self> {
        let trimmed = raw.trim();
        if trimmed.eq_ignore_ascii_case("focus") {
            Some(Self::Focus)
        } else if trimmed.eq_ignore_ascii_case("coding") {
            Some(Self::Coding)
        } else if trimmed.eq_ignore_ascii_case("relax") {
            Some(Self::Relax)
        } else if trimmed.eq_ignore_ascii_case("energy") {
            Some(Self::Energy)
        } else if trimmed.eq_ignore_ascii_case("pop") {
            Some(Self::Pop)
        } else {
            None
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Focus => "focus",
            Self::Coding => "coding",
            Self::Relax => "relax",
            Self::Energy => "energy",
            Self::Pop => "pop",
        }
    }
}

/// Parses and deduplicates multi-value `DJ_SCENE` tags against the 5 canonical scenes:
/// `focus`, `coding`, `relax`, `energy`, `pop`.
pub fn normalize_dj_scenes(raw: &str) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for part in raw.split([';', ',', '/', '\0']) {
        if let Some(scene) = DjScene::parse(part) {
            let canonical = scene.as_str();
            if seen.insert(canonical) {
                out.push(canonical.to_string());
            }
        }
    }
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TempoBucket {
    #[serde(rename = "Very Slow")]
    VerySlow,
    Slow,
    Moderate,
    Fast,
    #[serde(rename = "Very Fast")]
    VeryFast,
}

impl TempoBucket {
    pub fn as_str(self) -> &'static str {
        match self {
            TempoBucket::VerySlow => "Very Slow",
            TempoBucket::Slow => "Slow",
            TempoBucket::Moderate => "Moderate",
            TempoBucket::Fast => "Fast",
            TempoBucket::VeryFast => "Very Fast",
        }
    }
}

pub fn bpm_to_tempo_bucket(bpm: f32) -> Option<TempoBucket> {
    if !bpm.is_finite() || bpm <= 0.0 {
        return None;
    }
    Some(match bpm {
        x if x < 65.0 => TempoBucket::VerySlow,
        x if x < 90.0 => TempoBucket::Slow,
        x if x < 120.0 => TempoBucket::Moderate,
        x if x < 150.0 => TempoBucket::Fast,
        _ => TempoBucket::VeryFast,
    })
}

pub fn split_multi_value(raw: &str) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for part in raw.split([';', '\0']) {
        let trimmed = part.trim();
        if !trimmed.is_empty() {
            let key = trimmed.to_lowercase();
            if seen.insert(key) {
                out.push(trimmed.to_string());
            }
        }
    }
    out
}

fn find_case_insensitive_span_precompiled(
    haystack: &str,
    needle_raw: &str,
    needle_lower: &[char],
    needle_ascii: bool,
) -> Option<(usize, usize)> {
    if needle_lower.is_empty() {
        return None;
    }
    // UTF-8 guarantees ASCII bytes (0x00..0x7F) never occur as continuation or lead bytes
    // of multi-byte characters, so direct byte-slice matching is always valid for ASCII needles.
    if needle_ascii {
        let nb = needle_raw.as_bytes();
        let hb = haystack.as_bytes();
        if hb.len() < nb.len() {
            return None;
        }
        for i in 0..=(hb.len() - nb.len()) {
            if hb[i..i + nb.len()].eq_ignore_ascii_case(nb) {
                return Some((i, i + nb.len()));
            }
        }
        return None;
    }
    for (start_byte, _) in haystack.char_indices() {
        let mut matched = 0usize;
        let mut failed = false;
        for (rel_byte, h_ch) in haystack[start_byte..].char_indices() {
            for lc in h_ch.to_lowercase() {
                if matched < needle_lower.len() && needle_lower[matched] == lc {
                    matched += 1;
                } else {
                    failed = true;
                    break;
                }
            }
            if failed {
                break;
            }
            if matched == needle_lower.len() {
                let end_byte = start_byte + rel_byte + h_ch.len_utf8();
                return Some((start_byte, end_byte));
            }
        }
    }
    None
}

fn normalize_punctuation_and_whitespace(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut prev_space = true;
    for ch in raw.chars() {
        match ch {
            '\u{200B}' | '\u{FEFF}' => {}
            '\u{2010}' | '\u{2011}' | '\u{2012}' | '\u{2013}' | '\u{2212}' | '\u{FE63}'
            | '\u{FF0D}' => {
                out.push('-');
                prev_space = false;
            }
            '\u{2018}' | '\u{2019}' | '\u{201B}' | '\u{02BC}' | '\u{FF07}' => {
                out.push('\'');
                prev_space = false;
            }
            c if c.is_whitespace() => {
                if !prev_space {
                    out.push(' ');
                    prev_space = true;
                }
            }
            c => {
                out.push(c);
                prev_space = false;
            }
        }
    }
    if out.ends_with(' ') {
        out.pop();
    }
    out
}

/// Normalizes Unicode hyphens/apostrophes, strips zero-width characters, collapses whitespace,
/// and removes trailing `(writer)` role suffixes (case-insensitive).
pub fn normalize_punctuation_and_hygiene(raw: &str) -> String {
    let mut s = normalize_punctuation_and_whitespace(raw);
    loop {
        let len = s.len();
        if len >= 8 && s.is_char_boundary(len - 8) && s.as_bytes()[len - 8..].eq_ignore_ascii_case(b"(writer)") {
            s.truncate(len - 8);
            let trimmed_len = s.trim_end().len();
            s.truncate(trimmed_len);
        } else {
            break;
        }
    }
    let trimmed = s.trim();
    if trimmed.len() == s.len() {
        s
    } else {
        trimmed.to_string()
    }
}

fn normalize_performer_already_clean(clean: String) -> String {
    if clean.is_empty() {
        return clean;
    }
    let table = artist_aliases();
    let key = clean.to_lowercase();
    if let Some(canonical) = table.canonical_aliases.get(&key) {
        return canonical.clone();
    }
    clean
}

fn normalize_composer_already_clean(clean: String) -> String {
    if clean.is_empty() {
        return clean;
    }
    let table = artist_aliases();
    let key = clean.to_lowercase();
    if let Some(expanded) = table.composer_short_aliases.get(&key) {
        let expanded_key = expanded.to_lowercase();
        if let Some(canonical) = table.canonical_aliases.get(&expanded_key) {
            return canonical.clone();
        }
        return expanded.clone();
    }
    if let Some(canonical) = table.canonical_aliases.get(&key) {
        return canonical.clone();
    }
    clean
}

pub fn normalize_performer_name(raw: &str) -> String {
    normalize_performer_already_clean(normalize_punctuation_and_hygiene(raw))
}

pub fn normalize_composer_name(raw: &str) -> String {
    normalize_composer_already_clean(normalize_punctuation_and_hygiene(raw))
}

fn protect_whitelist_and_jrsr(working: &mut String, check_jrsr: bool) -> Vec<(String, String)> {
    let mut replacements: Vec<(String, String)> = Vec::new();
    let mut seq = 0usize;
    for (idx, entry) in compiled_whitelist().iter().enumerate() {
        while let Some((start, end)) = find_case_insensitive_span_precompiled(
            working,
            &entry.raw,
            &entry.lower_chars,
            entry.is_ascii,
        ) {
            let token = format!("__TW_PROTECTED_{idx}_{seq}__");
            seq += 1;
            let original_slice = working[start..end].to_string();
            working.replace_range(start..end, &token);
            replacements.push((token, original_slice));
        }
    }

    if !check_jrsr || !working.contains(',') {
        return replacements;
    }

    loop {
        let mut found: Option<(usize, usize)> = None;
        for (comma_idx, ch) in working.char_indices() {
            if ch != ',' {
                continue;
            }
            let after_comma = comma_idx + 1;
            let rest_after_comma = &working[after_comma..];
            let ws_bytes = rest_after_comma
                .char_indices()
                .find(|(_, c)| !c.is_whitespace())
                .map(|(i, _)| i)
                .unwrap_or(rest_after_comma.len());
            let word_start = after_comma + ws_bytes;
            let tail = &working[word_start..];
            let matched_len = ["jr.", "sr.", "jr", "sr"]
                .into_iter()
                .find(|pat| {
                    tail.len() >= pat.len()
                        && tail.is_char_boundary(pat.len())
                        && tail[..pat.len()].eq_ignore_ascii_case(pat)
                })
                .map(|pat| pat.len());
            if let Some(mlen) = matched_len {
                let end = word_start + mlen;
                let boundary_ok = working[end..]
                    .chars()
                    .next()
                    .is_none_or(|c| c.is_whitespace() || matches!(c, ',' | ';' | '/' | '\0'));
                let next_non_ws_ok = working[end..]
                    .trim_start()
                    .chars()
                    .next()
                    .is_none_or(|c| matches!(c, ',' | ';' | '/' | '\0' | '&'));
                if boundary_ok && next_non_ws_ok {
                    found = Some((comma_idx, end));
                    break;
                }
            }
        }
        if let Some((start, end)) = found {
            let token = format!("__TW_JRSR_{seq}__");
            seq += 1;
            let original_slice = working[start..end].to_string();
            working.replace_range(start..end, &token);
            replacements.push((token, original_slice));
        } else {
            break;
        }
    }

    replacements
}

fn restore_placeholders<'a>(
    s: &'a str,
    replacements: &[(String, String)],
) -> std::borrow::Cow<'a, str> {
    let trimmed = s.trim();
    if replacements.is_empty() {
        return std::borrow::Cow::Borrowed(trimmed);
    }
    let mut res = trimmed.to_string();
    for (token, original) in replacements.iter().rev() {
        if res.contains(token.as_str()) {
            res = res.replace(token.as_str(), original);
        }
    }
    std::borrow::Cow::Owned(res.trim().to_string())
}

pub fn normalize_album_artist(raw: &str) -> String {
    let clean = normalize_punctuation_and_hygiene(raw);
    if clean.is_empty() {
        return String::new();
    }
    let table = artist_aliases();
    let full_key = clean.to_lowercase();
    if let Some(multi) = table.multi_value_aliases.get(&full_key) {
        return multi.join(", ");
    }
    if let Some(canonical) = table.canonical_aliases.get(&full_key) {
        return canonical.clone();
    }

    if !clean.contains([';', ',', '&']) {
        return clean;
    }

    let mut working = clean;
    let replacements = protect_whitelist_and_jrsr(&mut working, true);

    let delimiters = ["; ", ", ", " & ", ";", ","];
    let mut out = String::new();
    let mut pending_delim: Option<&str> = None;
    let mut has_emitted = false;
    let mut pos = 0usize;
    while pos <= working.len() {
        let mut best: Option<(usize, &str)> = None;
        for &delim in &delimiters {
            if let Some(rel) = working[pos..].find(delim) {
                let abs = pos + rel;
                match best {
                    None => best = Some((abs, delim)),
                    Some((b_abs, b_delim)) => {
                        if abs < b_abs || (abs == b_abs && delim.len() > b_delim.len()) {
                            best = Some((abs, delim));
                        }
                    }
                }
            }
        }

        let (seg_end, next_pos, matched_delim) = match best {
            Some((abs, delim)) => (abs, abs + delim.len(), Some(delim)),
            None => (working.len(), working.len() + 1, None),
        };

        let restored = restore_placeholders(&working[pos..seg_end], &replacements);
        let seg_clean = normalize_punctuation_and_hygiene(&restored);
        if !seg_clean.is_empty() {
            if has_emitted && let Some(d) = pending_delim {
                out.push_str(d);
            }
            let seg_key = seg_clean.to_lowercase();
            if let Some(multi) = table.multi_value_aliases.get(&seg_key) {
                out.push_str(&multi.join(", "));
            } else {
                out.push_str(&normalize_performer_already_clean(seg_clean));
            }
            has_emitted = true;
            pending_delim = matched_delim;
        } else if !has_emitted {
            pending_delim = None;
        }

        pos = next_pos;
    }

    out.trim().to_string()
}

fn split_entities_internal(raw: &str, composer_mode: bool) -> Vec<String> {
    let mut working = normalize_punctuation_and_whitespace(raw);
    if working.is_empty() {
        return Vec::new();
    }

    let has_split_delim = working.contains([';', '/', '\0']);
    let replacements = if has_split_delim {
        protect_whitelist_and_jrsr(&mut working, false)
    } else {
        Vec::new()
    };
    let table = artist_aliases();
    let mut result = Vec::new();
    let mut seen = HashSet::new();

    for chunk in working.split([';', '/', '\0']) {
        let restored = restore_placeholders(chunk, &replacements);
        let cleaned = normalize_punctuation_and_hygiene(&restored);
        if cleaned.is_empty() {
            continue;
        }
        let key = cleaned.to_lowercase();
        if let Some(expanded_list) = table.multi_value_aliases.get(&key) {
            for item in expanded_list {
                let normalized = if composer_mode {
                    normalize_composer_name(item)
                } else {
                    normalize_performer_name(item)
                };
                if !normalized.is_empty() && seen.insert(normalized.to_lowercase()) {
                    result.push(normalized);
                }
            }
        } else {
            let normalized = if composer_mode {
                normalize_composer_already_clean(cleaned)
            } else {
                normalize_performer_already_clean(cleaned)
            };
            if !normalized.is_empty() && seen.insert(normalized.to_lowercase()) {
                result.push(normalized);
            }
        }
    }
    result
}

/// Splits artist tags on `/` and `;` while protecting known multi-word/delimited band names
/// from `protocol/dictionaries/artist_whitelist.json` (e.g. `Above & Beyond`, `AC/DC`),
/// normalizing punctuation/hygiene and canonical aliases.
pub fn split_artists_preserving_whitelist(raw: &str) -> Vec<String> {
    split_entities_internal(raw, false)
}

/// Splits composer tags on `/` and `;` while protecting whitelisted names, normalizing punctuation,
/// expanding composer-only surname abbreviations and canonical aliases.
pub fn split_composers_preserving_whitelist(raw: &str) -> Vec<String> {
    split_entities_internal(raw, true)
}

/// Extracts a 4-digit year (1800..=2100) from raw date/year strings such as `"2015"` or `"2019-08-15"`.
pub fn normalize_year(raw: &str) -> Option<u16> {
    let trimmed = raw.trim();
    if trimmed.len() < 4 {
        return None;
    }
    let bytes = trimmed.as_bytes();
    for (idx, win) in bytes.windows(4).enumerate() {
        if win.iter().all(|b| b.is_ascii_digit()) {
            let left_digit = idx > 0 && bytes[idx - 1].is_ascii_digit();
            if left_digit {
                continue;
            }
            let right_idx = idx + 4;
            // Reject 5+ digit numbers (e.g. "Op. 18502"), while permitting 8-digit YYYYMMDD dates.
            let right_digits = bytes[right_idx..]
                .iter()
                .take_while(|b| b.is_ascii_digit())
                .count();
            if right_digits != 0 && right_digits != 4 {
                continue;
            }
            if right_digits == 4 {
                let mm = std::str::from_utf8(&bytes[right_idx..right_idx + 2])
                    .ok()
                    .and_then(|s| s.parse::<u8>().ok())
                    .unwrap_or(0);
                let dd = std::str::from_utf8(&bytes[right_idx + 2..right_idx + 4])
                    .ok()
                    .and_then(|s| s.parse::<u8>().ok())
                    .unwrap_or(0);
                if !(1..=12).contains(&mm) || !(1..=31).contains(&dd) {
                    continue;
                }
            }
            let s = std::str::from_utf8(win).ok()?;
            if let Ok(year) = s.parse::<u16>()
                && (1800..=2100).contains(&year)
            {
                return Some(year);
            }
        }
    }
    None
}

#[derive(Debug, Clone, Deserialize)]
struct GenreAliasesFile {
    #[serde(default)]
    canonical_aliases: HashMap<String, String>,
}

static GENRE_ALIASES: OnceLock<HashMap<String, String>> = OnceLock::new();

fn genre_aliases() -> &'static HashMap<String, String> {
    GENRE_ALIASES.get_or_init(|| {
        let parsed: GenreAliasesFile = serde_json::from_str(GENRE_ALIASES_JSON)
            .expect("invalid protocol/dictionaries/genre_aliases.json");
        let mut map = HashMap::with_capacity(parsed.canonical_aliases.len());
        for (k, v) in parsed.canonical_aliases {
            let norm_k = k.trim().to_lowercase();
            let norm_v = v.trim().to_string();
            if !norm_k.is_empty() && !norm_v.is_empty() {
                map.insert(norm_k, norm_v);
            }
        }
        map
    })
}

pub fn normalize_genre(raw: &str) -> String {
    let trimmed_all = raw.trim();
    if trimmed_all.is_empty() {
        return String::new();
    }

    let aliases = genre_aliases();
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for part in trimmed_all.split([';', ',', '|', '、']) {
        let trimmed = part.trim();
        if trimmed.is_empty() {
            continue;
        }
        let canonical = aliases
            .get(&trimmed.to_lowercase())
            .cloned()
            .unwrap_or_else(|| trimmed.to_string());
        if seen.insert(canonical.to_lowercase()) {
            out.push(canonical);
        }
    }
    out.join("; ")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn whitelist_protects_delimited_artist_names() {
        assert_eq!(
            split_artists_preserving_whitelist("Above & Beyond"),
            vec!["Above & Beyond"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("AC/DC / Slash"),
            vec!["AC/DC", "Slash"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("卢家宏 / 李宗盛"),
            vec!["卢家宏", "李宗盛"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("İbrahim / AC/DC"),
            vec!["İbrahim", "AC/DC"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("AC/DC / AC/DC"),
            vec!["AC/DC"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("K/DA / Au/Ra / HUNTR/X / The 3 1/2 / YURiCa/花たん"),
            vec!["K/DA", "Au/Ra", "HUNTR/X", "The 3 1/2", "YURiCa/花たん"]
        );
    }

    #[test]
    fn normalizes_year_and_multi_scene() {
        assert_eq!(normalize_year("2015"), Some(2015));
        assert_eq!(normalize_year("2019-..."), Some(2019));
        assert_eq!(normalize_year("2000-04-12T00:00:00Z"), Some(2000));
        assert_eq!(normalize_year("unknown"), None);
        assert_eq!(
            split_multi_value("relax; focus ;RELAX"),
            vec!["relax", "focus"]
        );
        assert_eq!(bpm_to_tempo_bucket(58.0), Some(TempoBucket::VerySlow));
        assert_eq!(bpm_to_tempo_bucket(108.0), Some(TempoBucket::Moderate));
    }

    #[test]
    fn validates_canonical_dj_enums_and_scenes() {
        assert_eq!(DjVocals::parse("vocal"), Some(DjVocals::Vocal));
        assert_eq!(DjVocals::parse("Instrumental"), Some(DjVocals::Instrumental));
        assert_eq!(DjVocals::parse(" UNKNOWN "), Some(DjVocals::Unknown));
        assert_eq!(DjVocals::parse("choir"), None);

        assert_eq!(DjEnergy::parse("low"), Some(DjEnergy::Low));
        assert_eq!(DjEnergy::parse("medium"), Some(DjEnergy::Medium));
        assert_eq!(DjEnergy::parse("HIGH"), Some(DjEnergy::High));
        assert_eq!(DjEnergy::parse("unknown"), Some(DjEnergy::Unknown));
        assert_eq!(DjEnergy::parse("extreme"), None);

        assert_eq!(
            normalize_dj_scenes("Focus; coding, relax / invalid; ENERGY; pop; focus"),
            vec!["focus", "coding", "relax", "energy", "pop"]
        );
    }

    #[test]
    fn normalizes_punctuation_hygiene_and_aliases() {
        assert_eq!(
            normalize_punctuation_and_hygiene("Camille Saint\u{2010}Sa\u{00EB}ns"),
            "Camille Saint-Saëns"
        );
        assert_eq!(
            normalize_punctuation_and_hygiene("Destiny\u{2019}s Child"),
            "Destiny's Child"
        );
        assert_eq!(
            normalize_punctuation_and_hygiene("  Fritz\u{00A0}  Reiner  "),
            "Fritz Reiner"
        );
        assert_eq!(
            normalize_punctuation_and_hygiene("Beyonc\u{00E9} (Writer)"),
            "Beyoncé"
        );
        assert_eq!(
            normalize_punctuation_and_hygiene("Royce da 5\u{2032}9\u{2033}"),
            "Royce da 5\u{2032}9\u{2033}"
        );

        assert_eq!(
            split_artists_preserving_whitelist(
                "Дмитрий Дмитриевич Шостакович; Berliner Philharmoniker; Николaй Кaпустин"
            ),
            vec![
                "Dmitri Shostakovich",
                "Berlin Philharmonic",
                "Nikolai Kapustin"
            ]
        );
        assert_eq!(
            split_artists_preserving_whitelist("Արամ Խաչատրյան / 小澤征爾"),
            vec!["Aram Khachaturian", "Seiji Ozawa"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("Модест Петрович Мусоргский-Maurice Ravel"),
            vec!["Modest Mussorgsky", "Maurice Ravel"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("Tugan Sokhiev: Vienna Philharmonic Orchestra"),
            vec!["Tugan Sokhiev", "Vienna Philharmonic"]
        );
        assert_eq!(
            split_artists_preserving_whitelist("Monk"),
            vec!["Monk"]
        );
        assert_eq!(
            split_composers_preserving_whitelist("Monk; Bach; P. Lawrence; Beyoncé (writer)"),
            vec![
                "Thelonious Monk",
                "Johann Sebastian Bach",
                "Philip Lawrence",
                "Beyoncé"
            ]
        );
        assert_eq!(
            normalize_album_artist(
                "Ludwig van Beethoven; Bayerisches Staatsorchester, Carlos Kleiber"
            ),
            "Ludwig van Beethoven; Bavarian State Orchestra, Carlos Kleiber"
        );
        assert_eq!(
            normalize_album_artist("Johann Strauss, Jr."),
            "Johann Strauss II"
        );
        assert_eq!(
            normalize_album_artist("Above & Beyond, Wiener Philharmoniker"),
            "Above & Beyond, Vienna Philharmonic"
        );
        assert_eq!(normalize_album_artist("(Writer), Mozart"), "Mozart");
        assert_eq!(normalize_year("Op. 18502"), None);
        assert_eq!(normalize_year("20240115"), Some(2024));
    }

    #[test]
    fn normalizes_genres_across_scripts_cases_and_subgenres() {
        assert_eq!(normalize_genre("  ポップ "), "Pop");
        assert_eq!(normalize_genre("ワールド"), "World Music");
        assert_eq!(normalize_genre("Europe"), "World Music");
        assert_eq!(normalize_genre("クラシック"), "Classical");
        assert_eq!(normalize_genre("Cantopop/HK-Pop"), "Cantopop");
        assert_eq!(normalize_genre("C-Pop"), "Mandopop");
        assert_eq!(normalize_genre("中国风"), "Mandopop");
        assert_eq!(normalize_genre("中国音楽"), "Mandopop");
        assert_eq!(normalize_genre("中国音乐"), "Mandopop");
        assert_eq!(normalize_genre("reggaetón"), "Latin");
        assert_eq!(normalize_genre("R&B/Soul"), "R&B");
        assert_eq!(normalize_genre("ヒップホップ／ラップ"), "Hip-Hop");
        assert_eq!(normalize_genre("Singer/Songwriter; pop; 流行"), "Folk; Pop");
        assert_eq!(normalize_genre("   "), "");
    }

    #[test]
    fn shared_probe_helpers_cover_tempo_lyrics_gain_movement_and_dedup() {
        assert_eq!(TempoBucket::VerySlow.as_str(), "Very Slow");
        assert_eq!(TempoBucket::Slow.as_str(), "Slow");
        assert_eq!(TempoBucket::Moderate.as_str(), "Moderate");
        assert_eq!(TempoBucket::Fast.as_str(), "Fast");
        assert_eq!(TempoBucket::VeryFast.as_str(), "Very Fast");

        assert_eq!(parse_gain_db("-6.25 dB"), Some(-6.25));
        assert_eq!(parse_gain_db("+1.5db"), Some(1.5));
        assert_eq!(parse_gain_db("NaN dB"), None);
        assert_eq!(parse_gain_db("inf"), None);

        assert_eq!(parse_movement_number("IV."), Some(4));
        assert_eq!(parse_movement_number("1/4"), Some(1));
        assert_eq!(parse_movement_number("03 of 4"), Some(3));
        assert_eq!(parse_movement_number("0"), None);
        assert_eq!(parse_movement_number("abc"), None);

        assert_eq!(
            classify_lyrics_text("[ti:Nocturne]\n[00:01.00]纯音乐，敬请欣赏"),
            Some("instrumental")
        );
        assert_eq!(
            classify_lyrics_text("[00:01.00]This is a lyrical line with enough characters to count as vocal music"),
            Some("vocal")
        );
        assert_eq!(classify_lyrics_text("[ti:Only Meta]\n[ar:Artist]"), None);

        let mut items = vec!["Alpha".to_string(), "alpha".to_string(), "Beta".to_string()];
        dedup_strings_ci(&mut items);
        assert_eq!(items, vec!["Alpha", "Beta"]);
    }
}

pub fn classify_lyrics_text(raw: &str) -> Option<&'static str> {
    let mut body = String::with_capacity(raw.len());
    for line in raw.lines() {
        let mut rest = line.trim();
        while let Some(after_open) = rest.strip_prefix('[') {
            let Some(close_idx) = after_open.find(']') else {
                break;
            };
            let tag = after_open[..close_idx].trim();
            let is_lrc_meta = tag.starts_with("ti:")
                || tag.starts_with("ar:")
                || tag.starts_with("al:")
                || tag.starts_with("by:")
                || tag.starts_with("offset:")
                || tag.starts_with("re:")
                || tag.starts_with("ve:");
            if is_lrc_meta {
                rest = "";
                break;
            }
            let is_ts = tag
                .chars()
                .all(|c| c.is_ascii_digit() || matches!(c, ':' | '.' | '-'));
            if is_ts && !tag.is_empty() {
                rest = after_open[close_idx + 1..].trim_start();
            } else {
                break;
            }
        }
        if !rest.is_empty() {
            body.push_str(rest);
            body.push(' ');
        }
    }

    let trimmed = body.trim();
    if trimmed.is_empty() {
        return None;
    }
    let lower = trimmed.to_lowercase();
    let non_ws_chars = lower.chars().filter(|c| !c.is_whitespace()).count();
    let inst_markers = [
        "纯音乐",
        "純音樂",
        "instrumental",
        "off vocal",
        "no lyrics",
        "伴奏",
        "敬请欣赏",
        "请欣赏",
        "無歌詞",
        "无歌词",
    ];
    if non_ws_chars <= 64 && inst_markers.iter().any(|m| lower.contains(m)) {
        return Some("instrumental");
    }
    if non_ws_chars >= 24 {
        return Some("vocal");
    }
    None
}

pub fn parse_gain_db(s: &str) -> Option<f32> {
    s.trim()
        .trim_end_matches("dB")
        .trim_end_matches("db")
        .trim()
        .parse::<f32>()
        .ok()
        .filter(|v| v.is_finite())
}

/// Parses an EBU R128 Q7.8 fixed-point gain tag (`R128_TRACK_GAIN` / `R128_ALBUM_GAIN`)
/// and shifts from `-23 LUFS` reference to ReplayGain 2.0's `-18 LUFS` scale (`+5.0 dB`).
pub fn parse_r128_gain_db(raw: &str) -> Option<f32> {
    let trimmed = raw
        .trim()
        .trim_end_matches("dB")
        .trim_end_matches("db")
        .trim();
    let val = trimmed.parse::<f64>().ok()?;
    if !val.is_finite() {
        return None;
    }
    Some((val / 256.0 + 5.0).clamp(-24.0, 24.0) as f32)
}

/// Parses Apple Sound Check (`iTunNORM`) 10x8 hex fields into a dB gain adjustment.
/// Field pair `[0, 1]` targets 1000 mW RMS normalization; fallback `[2, 3]` targets 2500.
pub fn parse_itunnorm_db(raw: &str) -> Option<f32> {
    let tokens: Vec<u32> = raw
        .split_whitespace()
        .take(4)
        .filter_map(|t| u32::from_str_radix(t.trim_start_matches("0x").trim_start_matches("0X"), 16).ok())
        .collect();
    if tokens.len() < 2 {
        return None;
    }
    let v01 = tokens[0].max(tokens[1]);
    let db = if v01 > 0 {
        -10.0 * (v01 as f64 / 1000.0).log10()
    } else if tokens.len() >= 4 {
        let v23 = tokens[2].max(tokens[3]);
        if v23 > 0 {
            -10.0 * (v23 as f64 / 2500.0).log10()
        } else {
            return None;
        }
    } else {
        return None;
    };
    if !db.is_finite() {
        return None;
    }
    Some(db.clamp(-24.0, 24.0) as f32)
}

/// Returns true if `raw` matches Apple's `iTunNORM` 10-field 8-hex-digit format.
pub fn looks_like_itunnorm(raw: &str) -> bool {
    let mut count = 0usize;
    for tok in raw.split_whitespace() {
        if tok.len() != 8 || !tok.chars().all(|c| c.is_ascii_hexdigit()) {
            return false;
        }
        count += 1;
    }
    count == 10
}

pub fn parse_movement_number(raw: &str) -> Option<u32> {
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

pub fn dedup_strings_ci(items: &mut Vec<String>) {
    let mut seen = HashSet::new();
    items.retain(|s| seen.insert(s.to_ascii_lowercase()));
}

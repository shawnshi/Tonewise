use crate::normalize_composer_name;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::OnceLock;

const COMPOSER_METADATA_JSON: &str =
    include_str!("../../../../protocol/dictionaries/composer_metadata.json");

#[derive(Debug, Clone, Deserialize)]
struct ComposerMetadataFile {
    #[serde(default)]
    composer_eras: HashMap<String, String>,
    #[serde(default)]
    ensemble_abbreviations: HashMap<String, String>,
    #[serde(default)]
    known_conductors: HashMap<String, String>,
    #[serde(default)]
    ensemble_repairs: HashMap<String, String>,
}

struct ComposerMetadataTables {
    composer_eras: HashMap<String, &'static str>,
    ensemble_abbreviations: HashMap<String, String>,
    known_conductors: HashMap<String, String>,
    ensemble_repairs: HashMap<String, String>,
}

static METADATA_TABLES: OnceLock<ComposerMetadataTables> = OnceLock::new();

fn metadata_tables() -> &'static ComposerMetadataTables {
    METADATA_TABLES.get_or_init(|| {
        let parsed: ComposerMetadataFile = serde_json::from_str(COMPOSER_METADATA_JSON)
            .expect("invalid protocol/dictionaries/composer_metadata.json");
        let mut composer_eras = HashMap::with_capacity(parsed.composer_eras.len());
        for (k, v) in parsed.composer_eras {
            let era = match v.trim().to_ascii_lowercase().as_str() {
                "baroque" => "baroque",
                "classical" => "classical",
                "romantic" => "romantic",
                "modern" => "modern",
                _ => continue,
            };
            composer_eras.insert(k.trim().to_lowercase(), era);
        }
        let mut ensemble_abbreviations = HashMap::with_capacity(parsed.ensemble_abbreviations.len());
        for (k, v) in parsed.ensemble_abbreviations {
            let clean_k = k.trim().to_lowercase();
            let clean_v = v.trim().to_string();
            if !clean_k.is_empty() && !clean_v.is_empty() {
                ensemble_abbreviations.insert(clean_k, clean_v);
            }
        }
        let mut known_conductors = HashMap::with_capacity(parsed.known_conductors.len());
        for (k, v) in parsed.known_conductors {
            let clean_k = k.trim().to_lowercase();
            let clean_v = v.trim().to_string();
            if !clean_k.is_empty() && !clean_v.is_empty() {
                known_conductors.insert(clean_k, clean_v);
            }
        }
        let mut ensemble_repairs = HashMap::with_capacity(parsed.ensemble_repairs.len());
        for (k, v) in parsed.ensemble_repairs {
            let clean_k = k.trim().to_lowercase();
            let clean_v = v.trim().to_string();
            if !clean_k.is_empty() && !clean_v.is_empty() {
                ensemble_repairs.insert(clean_k, clean_v);
            }
        }
        ComposerMetadataTables {
            composer_eras,
            ensemble_abbreviations,
            known_conductors,
            ensemble_repairs,
        }
    })
}

const CLASSICAL_GENRE_TOKENS: &[&str] = &[
    "classical",
    "古典",
    "交响",
    "协奏",
    "奏鸣",
    "室内乐",
    "歌剧",
    "巴洛克",
    "orchestra",
    "symphon",
    "concerto",
    "sonata",
    "chamber",
    "opera",
    "baroque",
    "choral",
];

const NON_CLASSICAL_GENRE_TOKENS: &[&str] = &[
    "pop",
    "rock",
    "metal",
    "jazz",
    "hip-hop",
    "hip hop",
    "rap",
    "r&b",
    "electronic",
    "edm",
    "dance",
    "country",
    "folk",
    "blues",
    "reggae",
    "indie",
    "punk",
    "soul",
    "funk",
    "k-pop",
    "j-pop",
    "c-pop",
    "mandopop",
    "cantopop",
    "tai-pop",
    "new age",
    "ambient",
    "traditional",
    "latin",
    "ballad",
    "disco",
    "alternative",
    "world music",
    "acoustic",
    "fado",
    "reggaeton",
    "acg",
    "anime",
    "soundtrack",
    "ost",
    "game",
    "流行",
    "摇滚",
    "爵士",
    "电子",
    "民谣",
    "说唱",
    "嘻哈",
    "原声",
];

const CLASSICAL_WORK_SIGNAL_TOKENS: &[&str] = &[
    "symphony",
    "symphonie",
    "concerto",
    "konzert",
    "sonata",
    "sonate",
    "quartet",
    "quintet",
    "trio",
    "variation",
    "prelude",
    "prélude",
    "nocturne",
    "etude",
    "étude",
    "fugue",
    "toccata",
    "suite",
    "partita",
    "requiem",
    "cantata",
    "oratorio",
    "overture",
    "ouvertüre",
    "rhapsody in ",
    "rhapsody on ",
    "serenade",
    "divertimento",
    "scherzo",
    "chaconne",
    "passacaglia",
    "mass in",
    "op.",
    "bwv",
    "kv",
    "k.",
    "hob.",
    "rv ",
    "woo",
    "wab ",
    "hwv",
    "twv",
    "zwv",
    "wq.",
    "trv",
    "wwv",
    "cnw",
    "交响",
    "协奏",
    "奏鸣",
    "四重奏",
    "变奏曲",
    "前奏曲",
    "夜曲",
    "练习曲",
    "组曲",
    "弥撒",
    "安魂曲",
    "歌剧",
];

const ENSEMBLE_TOKENS: &[&str] = &[
    "orchestra",
    "philharmonic",
    "philharmoniker",
    "symphoniker",
    "sinfonia",
    "quartet",
    "quintet",
    "sextet",
    "octet",
    "trio",
    "ensemble",
    "choir",
    "chorus",
    "academy",
    "consort",
    "staatskapelle",
    "gewandhaus",
    "orchestre",
    "orchester",
    "camerata",
    "solisti",
    "virtuosi",
    "乐团",
    "爱乐",
    "交响",
    "合唱团",
    "四重奏",
    "五重奏",
    "三重奏",
    "室内乐团",
];

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ParsedWorkMovement {
    pub work: String,
    pub movement: String,
    pub movement_number: Option<u32>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SeparatedPerformers {
    pub soloists: Vec<String>,
    pub ensemble: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ClassicalNowPlayingLines {
    pub line1: String,
    pub line2: String,
    pub line3_tiers: Vec<String>,
    pub work_title: String,
}

pub fn is_classical_genre(genre: &str) -> bool {
    let lower = genre.trim().to_lowercase();
    !lower.is_empty() && CLASSICAL_GENRE_TOKENS.iter().any(|t| lower.contains(t))
}

pub fn is_explicit_non_classical_genre(genre: &str) -> bool {
    let lower = genre.trim().to_lowercase();
    !lower.is_empty() && NON_CLASSICAL_GENRE_TOKENS.iter().any(|t| lower.contains(t))
}

pub fn has_classical_work_signal(text: &str) -> bool {
    let lower = text.trim().to_lowercase();
    !lower.is_empty()
        && CLASSICAL_WORK_SIGNAL_TOKENS
            .iter()
            .any(|t| lower.contains(t))
}

pub fn is_classical_track(
    genre: &str,
    work: Option<&str>,
    composer: Option<&str>,
    conductor: Option<&str>,
    title: &str,
) -> bool {
    let genre_lower = genre.trim().to_lowercase();
    if !genre_lower.is_empty() && CLASSICAL_GENRE_TOKENS.iter().any(|t| genre_lower.contains(t)) {
        return true;
    }
    let work_clean = work.unwrap_or("").trim();
    if !genre_lower.is_empty() && NON_CLASSICAL_GENRE_TOKENS.iter().any(|t| genre_lower.contains(t)) {
        return has_classical_work_signal(work_clean) || has_classical_work_signal(title);
    }
    if !work_clean.is_empty() || !conductor.unwrap_or("").trim().is_empty() {
        return true;
    }
    !composer.unwrap_or("").trim().is_empty()
}

pub fn parse_roman_numeral(raw: &str) -> Option<u32> {
    let s = raw.trim().to_ascii_uppercase();
    if s.is_empty() || !s.chars().all(|c| matches!(c, 'I' | 'V' | 'X' | 'L' | 'C')) {
        return None;
    }
    let mut total: i32 = 0;
    let mut prev: i32 = 0;
    for ch in s.chars().rev() {
        let val = match ch {
            'I' => 1,
            'V' => 5,
            'X' => 10,
            'L' => 50,
            'C' => 100,
            _ => return None,
        };
        if val < prev {
            total -= val;
        } else {
            total += val;
            prev = val;
        }
    }
    if total <= 0 || total > 99 {
        return None;
    }
    let n = total as u32;
    if format_roman_numeral(n) == s {
        Some(n)
    } else {
        None
    }
}

pub fn format_roman_numeral(n: u32) -> String {
    if n == 0 || n > 99 {
        return n.to_string();
    }
    let tens = ["", "X", "XX", "XXX", "XL", "L", "LX", "LXX", "LXXX", "XC"];
    let ones = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX"];
    format!("{}{}", tens[(n / 10) as usize], ones[(n % 10) as usize])
}

/// Normalizes Unicode dashes, curly quotes, NBSP, and repeated whitespace.
pub fn normalize_classical_punctuation(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut prev_space = true;
    for ch in text.chars() {
        let mapped = match ch {
            '\u{2010}' | '\u{2011}' | '\u{2012}' | '\u{2013}' | '\u{2014}' | '\u{2015}' | '\u{2212}' => '-',
            '\u{2018}' | '\u{2019}' => '\'',
            '\u{201C}' | '\u{201D}' => '"',
            '\u{00A0}' | '\t' | '\r' | '\n' => ' ',
            other => other,
        };
        if mapped == ' ' {
            if !prev_space {
                out.push(' ');
                prev_space = true;
            }
        } else {
            out.push(mapped);
            prev_space = false;
        }
    }
    if out.ends_with(' ') {
        out.pop();
    }
    out
}

/// Builds a normalized match key for detecting fragmented work titles across punctuation/case/catalog spacing.
pub fn build_canonical_work_match_key(work: &str) -> String {
    let norm = normalize_classical_punctuation(work).to_lowercase();
    let mut cleaned = String::with_capacity(norm.len());
    let mut prev_space = true;
    for ch in norm.chars() {
        let is_sep = matches!(ch, ',' | '.' | '-' | ':' | '：' | ';' | '(' | ')' | '[' | ']' | '/' | '\'' | '"');
        if is_sep || ch.is_whitespace() {
            if !prev_space {
                cleaned.push(' ');
                prev_space = true;
            }
        } else {
            cleaned.push(ch);
            prev_space = false;
        }
    }
    if cleaned.ends_with(' ') {
        cleaned.pop();
    }
    let tokens: Vec<&str> = cleaned
        .split_whitespace()
        .map(|t| if t == "nr" { "no" } else { t })
        .collect();
    tokens.join(" ")
}

fn parse_chinese_movement_ordinal(raw: &str) -> Option<u32> {
    let s = raw.trim();
    if s.is_empty() {
        return None;
    }
    if let Ok(n) = s.parse::<u32>()
        && n > 0
        && n <= 99
    {
        return Some(n);
    }
    match s {
        "一" => Some(1),
        "二" => Some(2),
        "三" => Some(3),
        "四" => Some(4),
        "五" => Some(5),
        "六" => Some(6),
        "七" => Some(7),
        "八" => Some(8),
        "九" => Some(9),
        "十" => Some(10),
        "十一" => Some(11),
        "十二" => Some(12),
        "十三" => Some(13),
        "十四" => Some(14),
        "十五" => Some(15),
        "十六" => Some(16),
        "十七" => Some(17),
        "十八" => Some(18),
        "十九" => Some(19),
        "二十" => Some(20),
        _ => None,
    }
}

fn parse_labeled_movement_prefix(trimmed: &str) -> Option<(u32, String)> {
    // Chinese: "第1乐章：快板" / "第一乐章 快板"
    if let Some(after_di) = trimmed.strip_prefix('第')
        && let Some(idx) = after_di.find("乐章")
    {
        let num_part = after_di[..idx].trim();
        if let Some(num) = parse_chinese_movement_ordinal(num_part) {
            let rest = after_di[idx + "乐章".len()..]
                .trim_start_matches(['.', ':', '：', '-', '–', '—', '\u{2010}', '\u{2011}', ' '])
                .trim();
            return Some((num, rest.to_string()));
        }
    }

    // Labeled prefixes requiring an explicit delimiter after the ordinal:
    // "No. 2: Allegro", "Nr. 3 - Adagio", "Var. IV. ...", "Variation 3: ...", "Act II: ...", "Part II - ..."
    let lower = trimmed.to_ascii_lowercase();
    let prefixes = [
        "no.", "nr.", "var.", "variation ", "variatio ", "act ", "atto ", "part ", "book ",
    ];
    for p in prefixes {
        if lower.starts_with(p) {
            let after_label = trimmed[p.len()..].trim_start();
            let token_end = after_label
                .char_indices()
                .find(|(_, c)| !(c.is_ascii_alphanumeric()))
                .map(|(i, _)| i)
                .unwrap_or(after_label.len());
            if token_end == 0 || token_end >= after_label.len() {
                continue;
            }
            let num_token = &after_label[..token_end];
            let rest = &after_label[token_end..];
            let is_delimited = rest.starts_with('.')
                || rest.starts_with(':')
                || rest.starts_with('：')
                || rest.starts_with(" - ")
                || rest.starts_with(" – ")
                || rest.starts_with(" — ");
            if !is_delimited {
                continue;
            }
            let parsed_num = num_token
                .parse::<u32>()
                .ok()
                .filter(|&n| n > 0 && n <= 99)
                .or_else(|| parse_roman_numeral(num_token));
            if let Some(num) = parsed_num {
                let after = rest
                    .trim_start_matches(['.', ':', '：', '-', '–', '—', ' '])
                    .trim();
                if !after.is_empty() {
                    return Some((num, after.to_string()));
                }
            }
        }
    }
    None
}

/// Parses a leading movement ordinal such as `I. Allegro`, `IV - Presto`, `2. Adagio`,
/// `第1乐章: 快板`, `No. 2: Allegro`, or `Var. IV - ...` into `(Some(number), remaining_title)`.
pub fn parse_movement_prefix(raw: &str) -> (Option<u32>, String) {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return (None, String::new());
    }

    if let Some((num, rest)) = parse_labeled_movement_prefix(trimmed) {
        return (Some(num), rest);
    }

    // Try Roman numeral prefix: e.g., "I. Allegro", "II - Adagio", "IV: Presto"
    let first_non_roman = trimmed
        .char_indices()
        .find(|(_, c)| !matches!(c.to_ascii_uppercase(), 'I' | 'V' | 'X' | 'L' | 'C'))
        .map(|(i, _)| i)
        .unwrap_or(trimmed.len());

    if first_non_roman > 0 && first_non_roman < trimmed.len() {
        let token = &trimmed[..first_non_roman];
        let rest = &trimmed[first_non_roman..];
        let is_delimited = rest.starts_with('.')
            || rest.starts_with(':')
            || rest.starts_with('：')
            || rest.starts_with(" - ")
            || rest.starts_with(" – ")
            || rest.starts_with(" — ")
            || rest.starts_with(" \u{2010} ");
        if is_delimited && let Some(num) = parse_roman_numeral(token) {
            let after = rest
                .trim_start_matches(['.', ':', '：', '-', '–', '—', '\u{2010}', ' '])
                .trim();
            return (Some(num), after.to_string());
        }
    }

    // Try Arabic numeral prefix: e.g., "1. Allegro", "02 - Adagio", "3: Presto"
    let first_non_digit = trimmed
        .char_indices()
        .find(|(_, c)| !c.is_ascii_digit())
        .map(|(i, _)| i)
        .unwrap_or(trimmed.len());
    if first_non_digit > 0 && first_non_digit < trimmed.len() {
        let digits = &trimmed[..first_non_digit];
        let rest = &trimmed[first_non_digit..];
        if (rest.starts_with('.')
            || rest.starts_with(": ")
            || rest.starts_with('：')
            || rest.starts_with(" - ")
            || rest.starts_with(" – ")
            || rest.starts_with(" — "))
            && let Ok(num) = digits.parse::<u32>()
            && num > 0
            && num <= 99
        {
            let after = rest.trim_start_matches(['.', ':', '：', '-', '–', '—', ' ']).trim();
            if !after.is_empty() {
                return (Some(num), after.to_string());
            }
        }
    }

    (None, trimmed.to_string())
}

const CATALOG_MARKERS: &[&str] = &[
    "hob.", "hob", "op.", "op", "bwv", "k.", "kv", "rv", "woo",
    "d.", "s.", "wab", "l.", "hwv", "twv", "zwv", "wq.", "sz.",
    "b.", "trv", "wwv", "fp", "m.", "th", "jw", "cnw", "h.", "anh.", "p.", "g.", "ms",
];

fn contains_word_bounded_marker(haystack: &str, marker: &str) -> bool {
    let bytes = haystack.as_bytes();
    let mlen = marker.len();
    let mut start = 0;
    while let Some(rel) = haystack[start..].find(marker) {
        let idx = start + rel;
        let before_ok = idx == 0 || !bytes[idx - 1].is_ascii_alphanumeric();
        let after_idx = idx + mlen;
        let after_ok = after_idx >= bytes.len()
            || !bytes[after_idx].is_ascii_alphabetic();
        if before_ok && after_ok {
            return true;
        }
        start = idx + 1;
    }
    false
}

fn is_protected_catalog_colon(s: &str, colon_byte: usize) -> bool {
    let mut after = &s[colon_byte + 1..];
    if let Some(stripped) = after.strip_prefix(' ') {
        after = stripped;
    }
    let digit_end = after
        .char_indices()
        .find(|(_, c)| !c.is_ascii_digit())
        .map(|(i, _)| i)
        .unwrap_or(after.len());
    if digit_end == 0 {
        return false;
    }
    let tail_after_digits = &after[digit_end..];
    if tail_after_digits.starts_with('.')
        || tail_after_digits.starts_with(" - ")
        || tail_after_digits.starts_with(" – ")
        || tail_after_digits.starts_with(" — ")
        || tail_after_digits.starts_with(" \u{2010} ")
    {
        return false;
    }
    let before = s[..colon_byte].trim_end();
    let lower_before = before.to_ascii_lowercase();
    let window_start = lower_before
        .char_indices()
        .rev()
        .nth(23)
        .map(|(i, _)| i)
        .unwrap_or(0);
    let tail = &lower_before[window_start..];
    CATALOG_MARKERS.iter().any(|m| contains_word_bounded_marker(tail, m))
}

fn find_work_movement_split(title: &str) -> Option<(String, String)> {
    // 1. First look for unprotected ':' or '：'
    for (idx, ch) in title.char_indices() {
        if ch == ':' && !is_protected_catalog_colon(title, idx) {
            let left = title[..idx].trim();
            let right = title[idx + 1..].trim();
            if !left.is_empty() && !right.is_empty() {
                return Some((left.to_string(), right.to_string()));
            }
        } else if ch == '：' {
            let left = title[..idx].trim();
            let right = title[idx + ch.len_utf8()..].trim();
            if !left.is_empty() && !right.is_empty() {
                return Some((left.to_string(), right.to_string()));
            }
        }
    }

    // 2. Look for spaced dash separators (" — ", " – ", " - ")
    for sep in [" — ", " – ", " - "] {
        if let Some(pos) = title.find(sep) {
            let left = title[..pos].trim();
            let right = title[pos + sep.len()..].trim();
            if !left.is_empty() && !right.is_empty() {
                return Some((left.to_string(), right.to_string()));
            }
        }
    }

    None
}

fn strip_movement_suffix_from_work(work: &str) -> Option<(String, String, u32)> {
    for (idx, ch) in work.char_indices() {
        let split = if ch == ':' && !is_protected_catalog_colon(work, idx) {
            Some((work[..idx].trim(), work[idx + 1..].trim()))
        } else if ch == '：' {
            Some((work[..idx].trim(), work[idx + ch.len_utf8()..].trim()))
        } else {
            None
        };
        if let Some((left, right)) = split {
            if left.is_empty() || right.is_empty() {
                continue;
            }
            let (parsed_num, clean_right) = parse_movement_prefix(right);
            if let Some(num) = parsed_num
                && !clean_right.is_empty()
            {
                return Some((left.to_string(), clean_right, num));
            }
        }
    }
    None
}

pub fn split_work_and_movement(
    raw_title: &str,
    explicit_work: Option<&str>,
    explicit_movement: Option<&str>,
    explicit_mvt_num: Option<u32>,
) -> ParsedWorkMovement {
    let title = raw_title.trim();
    let exp_work = explicit_work.map(str::trim).filter(|s| !s.is_empty());
    let exp_mvt = explicit_movement.map(str::trim).filter(|s| !s.is_empty());

    if let Some(work) = exp_work {
        let stripped = strip_movement_suffix_from_work(work);
        let (effective_work, stripped_mvt, stripped_num) = match stripped {
            Some((w, m, n)) => (w, Some(m), Some(n)),
            None => (work.to_string(), None, None),
        };
        let raw_mvt_source = if let Some(mvt) = exp_mvt {
            mvt.to_string()
        } else if let Some((left, right)) = find_work_movement_split(title)
            && (left.eq_ignore_ascii_case(&effective_work) || left.eq_ignore_ascii_case(work))
        {
            right
        } else if let Some(mvt) = stripped_mvt {
            mvt
        } else {
            title.to_string()
        };

        let (parsed_num, clean_mvt) = parse_movement_prefix(&raw_mvt_source);
        let final_mvt = if clean_mvt.eq_ignore_ascii_case(&effective_work) {
            String::new()
        } else {
            clean_mvt
        };
        return ParsedWorkMovement {
            work: effective_work,
            movement: final_mvt,
            movement_number: explicit_mvt_num.or(parsed_num).or(stripped_num),
        };
    }

    if let Some((left, right)) = find_work_movement_split(title) {
        let mvt_source = exp_mvt.unwrap_or(&right);
        let (parsed_num, clean_mvt) = parse_movement_prefix(mvt_source);
        return ParsedWorkMovement {
            work: left,
            movement: clean_mvt,
            movement_number: explicit_mvt_num.or(parsed_num),
        };
    }

    let (parsed_num, clean_title) = parse_movement_prefix(title);
    if parsed_num.is_some() {
        return ParsedWorkMovement {
            work: clean_title.clone(),
            movement: exp_mvt.unwrap_or(&clean_title).to_string(),
            movement_number: explicit_mvt_num.or(parsed_num),
        };
    }

    ParsedWorkMovement {
        work: title.to_string(),
        movement: exp_mvt.unwrap_or("").to_string(),
        movement_number: explicit_mvt_num,
    }
}

pub fn classify_composer_era(composer: &str, raw_genre: &str) -> Option<&'static str> {
    let tables = metadata_tables();
    let trimmed = composer.trim();
    if !trimmed.is_empty() {
        let norm = normalize_composer_name(trimmed).to_lowercase();
        if let Some(&era) = tables.composer_eras.get(&norm) {
            return Some(era);
        }
        let raw_lower = trimmed.to_lowercase();
        if let Some(&era) = tables.composer_eras.get(&raw_lower) {
            return Some(era);
        }
    }

    let g = raw_genre.trim().to_lowercase();
    if g.contains("baroque") || g.contains("巴洛克") {
        Some("baroque")
    } else if g.contains("romantic") || g.contains("浪漫") {
        Some("romantic")
    } else if g.contains("modern") || g.contains("contemporary") || g.contains("20th") || g.contains("现代") {
        Some("modern")
    } else if g.contains("classical era") || g.contains("古典主义") {
        Some("classical")
    } else {
        None
    }
}

pub fn classify_work_form(work_title: &str, raw_genre: &str) -> &'static str {
    let wt = work_title.trim();
    let rg = raw_genre.trim();
    if wt.is_empty() && rg.is_empty() {
        return "other";
    }
    let w_lower = wt.to_lowercase();
    let g_lower = rg.to_lowercase();
    let has = |tok: &str| w_lower.contains(tok) || g_lower.contains(tok);
    if has("symphon") || has("sinfonia") || has("交响") {
        return "symphonies";
    }
    if has("concerto") || has("konzert") || has("concertino") || has("协奏") {
        return "concertos";
    }
    if has("quartet")
        || has("quintet")
        || has("sextet")
        || has("septet")
        || has("octet")
        || has("string trio")
        || has("piano trio")
        || has("chamber")
        || has("四重奏")
        || has("五重奏")
        || has("三重奏")
        || has("室内乐")
    {
        return "chamber";
    }
    if has("sonata")
        || has("sonate")
        || has("partita")
        || has("variation")
        || has("nocturne")
        || has("etude")
        || has("étude")
        || has("prelude")
        || has("prélude")
        || has("fugue")
        || has("toccata")
        || has("impromptu")
        || has("ballade")
        || has("scherzo")
        || has("mazurka")
        || has("polonaise")
        || has("waltz")
        || has("valse")
        || has("chaconne")
        || has("solo")
        || has("奏鸣")
        || has("变奏曲")
        || has("夜曲")
        || has("练习曲")
        || has("前奏曲")
        || (has("suite") && !(w_lower.contains("orchestral suite") || g_lower.contains("orchestral suite")))
        || has("组曲")
    {
        return "solo";
    }
    "other"
}

pub fn is_ensemble_name(name: &str) -> bool {
    let lower = name.trim().to_lowercase();
    !lower.is_empty()
        && (ENSEMBLE_TOKENS.iter().any(|t| lower.contains(t))
            || metadata_tables().ensemble_repairs.contains_key(&lower))
}

pub fn repair_ensemble_name(name: &str) -> Option<String> {
    let lower = name.trim().to_lowercase();
    if lower.is_empty() {
        return None;
    }
    metadata_tables().ensemble_repairs.get(&lower).cloned()
}

pub fn is_known_conductor(name: &str) -> Option<String> {
    let lower = name.trim().to_lowercase();
    if lower.is_empty() {
        return None;
    }
    metadata_tables().known_conductors.get(&lower).cloned()
}

pub fn extract_known_conductors(candidates: &[String]) -> Vec<String> {
    let mut found = Vec::new();
    for raw in candidates {
        if let Some(canon) = is_known_conductor(raw)
            && !found.iter().any(|f: &String| f.eq_ignore_ascii_case(&canon))
        {
            found.push(canon);
        }
    }
    found
}

pub fn strip_composer_leak_from_performers(performers: &[String], composers: &[String]) -> Vec<String> {
    let comp_norms: Vec<String> = composers
        .iter()
        .flat_map(|c| {
            let trimmed = c.trim();
            let norm = normalize_composer_name(trimmed).to_lowercase();
            let surname = short_surname(trimmed).to_lowercase();
            vec![trimmed.to_lowercase(), norm, surname]
        })
        .filter(|s| !s.is_empty())
        .collect();
    if comp_norms.is_empty() {
        return performers.to_vec();
    }
    let filtered: Vec<String> = performers
        .iter()
        .filter(|p| {
            let trimmed = p.trim();
            let low = trimmed.to_lowercase();
            let norm = normalize_composer_name(trimmed).to_lowercase();
            !comp_norms.iter().any(|c| c == &low || c == &norm)
        })
        .cloned()
        .collect();
    if filtered.is_empty() {
        performers.to_vec()
    } else {
        filtered
    }
}

pub fn separate_performers(
    artists: &[String],
    album_artist: Option<&str>,
    conductors: &[String],
    explicit_orchestra: Option<&str>,
    explicit_soloists: &[String],
) -> SeparatedPerformers {
    let conductor_keys: Vec<String> = conductors
        .iter()
        .map(|c| c.trim().to_lowercase())
        .filter(|c| !c.is_empty())
        .collect();

    let mut ensemble: Option<String> = explicit_orchestra
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    let mut soloists: Vec<String> = explicit_soloists
        .iter()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .collect();

    for raw in artists {
        let clean = raw.trim();
        if clean.is_empty() {
            continue;
        }
        let lower = clean.to_lowercase();
        if is_ensemble_name(clean) {
            if ensemble.is_none() {
                ensemble = Some(clean.to_string());
            }
            continue;
        }
        if conductor_keys.iter().any(|ck| ck == &lower) {
            continue;
        }
        if !soloists.iter().any(|s| s.eq_ignore_ascii_case(clean)) {
            soloists.push(clean.to_string());
        }
    }

    if ensemble.is_none()
        && let Some(aa) = album_artist.map(str::trim).filter(|s| !s.is_empty())
        && is_ensemble_name(aa)
    {
        ensemble = Some(aa.to_string());
    }

    SeparatedPerformers { soloists, ensemble }
}

pub fn abbreviate_ensemble(name: &str) -> String {
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    let tables = metadata_tables();
    if let Some(abbr) = tables.ensemble_abbreviations.get(&trimmed.to_lowercase()) {
        return abbr.clone();
    }

    let replacements = [
        ("Radio Symphony Orchestra", "RSO"),
        ("Philharmonic Orchestra", "PO"),
        ("Symphony Orchestra", "SO"),
        ("Chamber Orchestra", "CO"),
        ("Philharmoniker", "Phil."),
        ("Symphoniker", "Sym."),
    ];
    let mut out = trimmed.to_string();
    for (pat, rep) in replacements {
        if out.contains(pat) {
            out = out.replace(pat, rep);
        }
    }
    out
}

fn is_cjk_char(c: char) -> bool {
    matches!(
        c as u32,
        0x4E00..=0x9FFF | 0x3400..=0x4DBF | 0x3040..=0x30FF | 0xAC00..=0xD7AF
    )
}

pub fn short_surname(name: &str) -> String {
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    if let Some((surname, _)) = trimmed.split_once(',') {
        let s = surname.trim();
        if !s.is_empty() {
            return s.to_string();
        }
    }
    let parts: Vec<&str> = trimmed.split_whitespace().collect();
    if parts.is_empty() {
        return trimmed.to_string();
    }
    if parts
        .iter()
        .all(|p| !p.is_empty() && p.chars().all(is_cjk_char))
    {
        return parts.concat();
    }
    if parts.len() >= 2 {
        let prev = parts[parts.len() - 2].to_ascii_lowercase();
        let is_compound = matches!(
            prev.as_str(),
            "vaughan"
                | "de"
                | "di"
                | "da"
                | "del"
                | "della"
                | "dos"
                | "das"
                | "du"
                | "la"
                | "le"
                | "saint"
                | "st."
        );
        if is_compound {
            return format!("{} {}", parts[parts.len() - 2], parts[parts.len() - 1]);
        }
    }
    parts[parts.len() - 1].to_string()
}

pub fn build_classical_credit_tiers(
    composer: &str,
    conductors: &[String],
    soloists: &[String],
    ensemble: Option<&str>,
    year: Option<i32>,
) -> Vec<String> {
    let clean_composer = composer.trim();
    let clean_conductors: Vec<&str> = conductors
        .iter()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
        .collect();
    let clean_soloists: Vec<&str> = soloists
        .iter()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
        .collect();
    let clean_ensemble = ensemble.map(str::trim).filter(|s| !s.is_empty());
    let year_str = year.filter(|&y| y > 0).map(|y| y.to_string());

    fn join_parts(parts: &[Option<&str>]) -> String {
        parts
            .iter()
            .flatten()
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" · ")
    }

    fn format_performer_credit(conductors: &[&str], soloists: &[&str]) -> Option<String> {
        let c = if conductors.is_empty() {
            None
        } else {
            Some(conductors.join(", "))
        };
        let s = if soloists.is_empty() {
            None
        } else {
            Some(soloists.join(", "))
        };
        match (c, s) {
            (Some(cv), Some(sv)) => Some(format!("{cv} / {sv}")),
            (Some(cv), None) => Some(cv),
            (None, Some(sv)) => Some(sv),
            (None, None) => None,
        }
    }

    let perf_all = format_performer_credit(&clean_conductors, &clean_soloists);
    let first_solo = clean_soloists.first().copied();
    let perf_first_solo = format_performer_credit(
        &clean_conductors,
        first_solo.as_slice(),
    );
    let conductor_only = if clean_conductors.is_empty() {
        first_solo.map(str::to_string)
    } else {
        Some(clean_conductors.join(", "))
    };
    let abbr_ensemble = clean_ensemble.map(abbreviate_ensemble);

    let comp_opt = (!clean_composer.is_empty()).then_some(clean_composer);
    let yr_opt = year_str.as_deref();

    let raw_tiers = vec![
        join_parts(&[comp_opt, perf_all.as_deref(), clean_ensemble, yr_opt]),
        join_parts(&[comp_opt, perf_all.as_deref(), abbr_ensemble.as_deref(), yr_opt]),
        join_parts(&[
            comp_opt,
            perf_first_solo.as_deref(),
            abbr_ensemble.as_deref(),
            yr_opt,
        ]),
        join_parts(&[comp_opt, conductor_only.as_deref(), yr_opt]),
        join_parts(&[
            (!clean_composer.is_empty())
                .then(|| short_surname(clean_composer))
                .as_deref(),
            conductor_only.as_deref().map(short_surname).as_deref(),
            yr_opt,
        ]),
    ];

    let mut deduped = Vec::with_capacity(raw_tiers.len());
    for t in raw_tiers {
        if !t.is_empty() && !deduped.contains(&t) {
            deduped.push(t);
        }
    }
    deduped
}

fn starts_with_composer_prefix(work: &str, prefix: &str) -> bool {
    if prefix.is_empty() {
        return false;
    }
    let work_lower = work.to_lowercase();
    let pref_lower = prefix.to_lowercase();
    for sep in [":", "：", " - ", " — ", " – "] {
        let mut full = String::with_capacity(pref_lower.len() + sep.len());
        full.push_str(&pref_lower);
        full.push_str(sep);
        if work_lower.starts_with(&full) {
            return true;
        }
    }
    false
}

pub fn format_classical_composer_work_line(
    composer: &str,
    work_title: &str,
    fallback_title: Option<&str>,
) -> String {
    let clean_composer = composer.trim();
    let clean_work = {
        let wt = work_title.trim();
        if wt.is_empty() {
            fallback_title.unwrap_or("").trim()
        } else {
            wt
        }
    };
    if clean_composer.is_empty() {
        return clean_work.to_string();
    }
    if clean_work.is_empty() {
        return clean_composer.to_string();
    }

    let surname = short_surname(clean_composer);
    if starts_with_composer_prefix(clean_work, clean_composer)
        || (!surname.is_empty()
            && !surname.eq_ignore_ascii_case(clean_composer)
            && starts_with_composer_prefix(clean_work, &surname))
    {
        return clean_work.to_string();
    }

    format!("{clean_composer} - {clean_work}")
}

pub fn strip_leading_composer_prefix(work_title: &str, composers: &[String]) -> String {
    let trimmed = work_title.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    let clean_composers: Vec<&str> = composers
        .iter()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
        .collect();
    if clean_composers.is_empty() {
        return trimmed.to_string();
    }

    let mut raw_candidates: Vec<String> = Vec::new();
    let push_unique = |list: &mut Vec<String>, val: String| {
        if !val.is_empty() && !list.iter().any(|existing| existing == &val) {
            list.push(val);
        }
    };
    if clean_composers.len() > 1 {
        push_unique(&mut raw_candidates, clean_composers.join(", "));
    }
    for c in clean_composers {
        push_unique(&mut raw_candidates, c.to_string());
        let norm = normalize_composer_name(c);
        push_unique(&mut raw_candidates, norm);
        let surname = short_surname(c);
        push_unique(&mut raw_candidates, surname);
    }

    raw_candidates.sort_by_key(|c| std::cmp::Reverse(c.chars().count()));
    let trimmed_lower = trimmed.to_lowercase();
    for prefix in raw_candidates {
        let pref_lower = prefix.to_lowercase();
        for sep in [":", "：", " - ", " — ", " – "] {
            let full_lower = format!("{pref_lower}{sep}");
            if trimmed_lower.starts_with(&full_lower) {
                // Find the matching byte index in `trimmed` safely using char count.
                let skip_chars = prefix.chars().count() + sep.chars().count();
                let byte_idx = trimmed
                    .char_indices()
                    .nth(skip_chars)
                    .map(|(i, _)| i)
                    .unwrap_or(trimmed.len());
                let remainder = trimmed[byte_idx..].trim();
                if !remainder.is_empty() {
                    return remainder.to_string();
                }
            }
        }
    }
    trimmed.to_string()
}

pub fn build_classical_performer_credit_tiers(
    artists: &[String],
    conductors: &[String],
    year: Option<i32>,
) -> Vec<String> {
    let mut clean_conductors: Vec<&str> = Vec::new();
    let mut conductor_keys: Vec<String> = Vec::new();
    for raw in conductors {
        let clean = raw.trim();
        if clean.is_empty() {
            continue;
        }
        let key = clean.to_lowercase();
        if !conductor_keys.contains(&key) {
            conductor_keys.push(key);
            clean_conductors.push(clean);
        }
    }

    let mut clean_artists: Vec<&str> = Vec::new();
    let mut artist_keys: Vec<String> = Vec::new();
    for raw in artists {
        let clean = raw.trim();
        if clean.is_empty() {
            continue;
        }
        let key = clean.to_lowercase();
        if !conductor_keys.contains(&key) && !artist_keys.contains(&key) {
            artist_keys.push(key);
            clean_artists.push(clean);
        }
    }

    let year_str = year.filter(|&y| y > 0).map(|y| y.to_string());
    let join_parts = |parts: &[Option<&str>]| -> String {
        parts
            .iter()
            .flatten()
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" · ")
    };

    let abbr_artists: Vec<String> = clean_artists
        .iter()
        .map(|a| {
            if is_ensemble_name(a) {
                abbreviate_ensemble(a)
            } else {
                (*a).to_string()
            }
        })
        .collect();
    let artists_full = (!clean_artists.is_empty()).then(|| clean_artists.join(", "));
    let artists_abbr = (!abbr_artists.is_empty()).then(|| abbr_artists.join(", "));
    let first_artist_abbr = abbr_artists.first().map(String::as_str);
    let conductors_full = (!clean_conductors.is_empty()).then(|| clean_conductors.join(", "));
    let short_artist = clean_artists.first().map(|first| {
        if is_ensemble_name(first) {
            abbr_artists[0].clone()
        } else {
            short_surname(first)
        }
    });
    let short_conductor = clean_conductors.first().map(|c| short_surname(c));
    let yr_opt = year_str.as_deref();

    let raw_tiers = vec![
        join_parts(&[artists_full.as_deref(), conductors_full.as_deref(), yr_opt]),
        join_parts(&[artists_abbr.as_deref(), conductors_full.as_deref(), yr_opt]),
        join_parts(&[first_artist_abbr, conductors_full.as_deref(), yr_opt]),
        join_parts(&[short_artist.as_deref(), short_conductor.as_deref(), yr_opt]),
    ];

    let mut deduped = Vec::with_capacity(raw_tiers.len());
    for tier in raw_tiers {
        if !tier.is_empty() && !deduped.contains(&tier) {
            deduped.push(tier);
        }
    }
    deduped
}

#[allow(clippy::too_many_arguments)]
pub fn format_classical_now_playing(
    raw_title: &str,
    explicit_work: Option<&str>,
    explicit_movement: Option<&str>,
    explicit_mvt_num: Option<u32>,
    album: Option<&str>,
    composers: &[String],
    artists: &[String],
    conductors: &[String],
    year: Option<i32>,
) -> ClassicalNowPlayingLines {
    let parsed = split_work_and_movement(raw_title, explicit_work, explicit_movement, explicit_mvt_num);
    let fallback_title = raw_title.trim();
    let work_title = if parsed.work.trim().is_empty() {
        fallback_title.to_string()
    } else {
        parsed.work
    };
    let movement_line = if !parsed.movement.trim().is_empty() {
        match parsed.movement_number {
            Some(mn) => format!("{}. {}", format_roman_numeral(mn), parsed.movement),
            None => parsed.movement,
        }
    } else {
        album.unwrap_or("").trim().to_string()
    };

    let mut clean_composers: Vec<String> = Vec::new();
    let mut seen_composers: Vec<String> = Vec::new();
    for raw in composers {
        let clean = raw.trim();
        if clean.is_empty() {
            continue;
        }
        let key = clean.to_lowercase();
        if !seen_composers.contains(&key) {
            seen_composers.push(key);
            clean_composers.push(clean.to_string());
        }
    }
    let composer_credit = clean_composers.join(", ");

    let line1 = format_classical_composer_work_line(&composer_credit, &work_title, Some(fallback_title));
    let stripped_work = strip_leading_composer_prefix(&work_title, &clean_composers);
    let clean_work_title = if stripped_work.is_empty() {
        work_title
    } else {
        stripped_work
    };
    let line3_tiers = build_classical_performer_credit_tiers(artists, conductors, year);
    ClassicalNowPlayingLines {
        line1,
        line2: movement_line,
        line3_tiers,
        work_title: clean_work_title,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const GOLDEN_JSON: &str = include_str!("../../../../protocol/fixtures/classical_golden.json");

    #[derive(Deserialize)]
    struct GoldenFile {
        is_classical_cases: Vec<IsClassicalCase>,
        split_work_cases: Vec<SplitWorkCase>,
        era_cases: Vec<EraCase>,
        form_cases: Vec<FormCase>,
        performer_separation_cases: Vec<PerformerSepCase>,
        credit_tier_cases: Vec<CreditTierCase>,
    }

    #[derive(Deserialize)]
    struct IsClassicalCase {
        name: String,
        genre: String,
        work: String,
        composer: String,
        conductor: String,
        title: String,
        expected: bool,
    }

    #[derive(Deserialize)]
    struct SplitWorkCase {
        name: String,
        raw_title: String,
        explicit_work: Option<String>,
        explicit_movement: Option<String>,
        explicit_mvt_num: Option<u32>,
        expected_work: String,
        expected_movement: String,
        expected_mvt_num: Option<u32>,
    }

    #[derive(Deserialize)]
    struct EraCase {
        composer: String,
        genre: String,
        expected: Option<String>,
    }

    #[derive(Deserialize)]
    struct FormCase {
        work: String,
        genre: String,
        expected: String,
    }

    #[derive(Deserialize)]
    struct PerformerSepCase {
        artists: Vec<String>,
        album_artist: Option<String>,
        conductors: Vec<String>,
        explicit_orchestra: Option<String>,
        explicit_soloists: Vec<String>,
        expected_soloists: Vec<String>,
        expected_ensemble: Option<String>,
    }

    #[derive(Deserialize)]
    struct CreditTierCase {
        composer: String,
        conductors: Vec<String>,
        soloists: Vec<String>,
        ensemble: Option<String>,
        year: Option<i32>,
        expected_tiers: Vec<String>,
    }

    #[test]
    fn passes_all_classical_golden_fixtures() {
        let golden: GoldenFile =
            serde_json::from_str(GOLDEN_JSON).expect("valid classical_golden.json");

        for c in golden.is_classical_cases {
            let actual = is_classical_track(
                &c.genre,
                (!c.work.is_empty()).then_some(c.work.as_str()),
                (!c.composer.is_empty()).then_some(c.composer.as_str()),
                (!c.conductor.is_empty()).then_some(c.conductor.as_str()),
                &c.title,
            );
            assert_eq!(actual, c.expected, "is_classical case failed: {}", c.name);
        }

        for c in golden.split_work_cases {
            let actual = split_work_and_movement(
                &c.raw_title,
                c.explicit_work.as_deref(),
                c.explicit_movement.as_deref(),
                c.explicit_mvt_num,
            );
            assert_eq!(actual.work, c.expected_work, "work failed: {}", c.name);
            assert_eq!(
                actual.movement, c.expected_movement,
                "movement failed: {}",
                c.name
            );
            assert_eq!(
                actual.movement_number, c.expected_mvt_num,
                "mvt_num failed: {}",
                c.name
            );
        }

        for c in golden.era_cases {
            let actual = classify_composer_era(&c.composer, &c.genre).map(str::to_string);
            assert_eq!(actual, c.expected, "era failed for {}", c.composer);
        }

        for c in golden.form_cases {
            let actual = classify_work_form(&c.work, &c.genre);
            assert_eq!(actual, c.expected, "form failed for {}", c.work);
        }

        for c in golden.performer_separation_cases {
            let actual = separate_performers(
                &c.artists,
                c.album_artist.as_deref(),
                &c.conductors,
                c.explicit_orchestra.as_deref(),
                &c.explicit_soloists,
            );
            assert_eq!(actual.soloists, c.expected_soloists);
            assert_eq!(actual.ensemble, c.expected_ensemble);
        }

        for c in golden.credit_tier_cases {
            let actual = build_classical_credit_tiers(
                &c.composer,
                &c.conductors,
                &c.soloists,
                c.ensemble.as_deref(),
                c.year,
            );
            assert_eq!(actual, c.expected_tiers);
        }
    }

    #[test]
    fn supports_roman_numerals_up_to_99_and_compound_cjk_surnames() {
        assert_eq!(parse_roman_numeral("XL"), Some(40));
        assert_eq!(parse_roman_numeral("XLII"), Some(42));
        assert_eq!(parse_roman_numeral("L"), Some(50));
        assert_eq!(parse_roman_numeral("LXIV"), Some(64));
        assert_eq!(parse_roman_numeral("XC"), Some(90));
        assert_eq!(parse_roman_numeral("XCIX"), Some(99));
        assert_eq!(parse_roman_numeral("XXXX"), None);
        assert_eq!(parse_roman_numeral("IL"), None);
        assert_eq!(parse_roman_numeral("IC"), None);
        assert_eq!(parse_roman_numeral("C"), None);
        assert_eq!(format_roman_numeral(42), "XLII");
        assert_eq!(format_roman_numeral(99), "XCIX");
        assert_eq!(
            parse_movement_prefix("XLII. Aria"),
            (Some(42), "Aria".to_string())
        );

        assert_eq!(short_surname("Ludwig van Beethoven"), "Beethoven");
        assert_eq!(short_surname("Ralph Vaughan Williams"), "Vaughan Williams");
        assert_eq!(short_surname("Manuel de Falla"), "de Falla");
        assert_eq!(short_surname("Beethoven, Ludwig van"), "Beethoven");
        assert_eq!(short_surname("谭盾"), "谭盾");
        assert_eq!(short_surname("陈 其钢"), "陈其钢");
    }

    #[test]
    fn supports_extended_catalogs_movement_prefixes_and_entity_repairs() {
        assert_eq!(
            parse_movement_prefix("第1乐章：快板"),
            (Some(1), "快板".to_string())
        );
        assert_eq!(
            parse_movement_prefix("第三乐章 - 如歌的慢板"),
            (Some(3), "如歌的慢板".to_string())
        );
        assert_eq!(
            parse_movement_prefix("No. 2: Allegretto"),
            (Some(2), "Allegretto".to_string())
        );
        assert_eq!(
            parse_movement_prefix("Var. IV - Molto espressivo"),
            (Some(4), "Molto espressivo".to_string())
        );
        assert_eq!(
            parse_movement_prefix("Act II: Overture"),
            (Some(2), "Overture".to_string())
        );
        assert_eq!(
            parse_movement_prefix("II - Adagio"),
            (Some(2), "Adagio".to_string())
        );
        assert_eq!(
            parse_movement_prefix("02 - Adagio"),
            (Some(2), "Adagio".to_string())
        );
        // Word-boundary guard on catalog colons: "Chopin:1. Nocturne" must still split
        let chopin = split_work_and_movement("Chopin:1. Nocturne", None, None, None);
        assert_eq!(chopin.work, "Chopin");
        assert_eq!(chopin.movement, "Nocturne");
        assert_eq!(chopin.movement_number, Some(1));

        assert_eq!(
            normalize_classical_punctuation("Carmen\u{2010}Fantasie,  Op. 25"),
            "Carmen-Fantasie, Op. 25"
        );
        assert_eq!(
            build_canonical_work_match_key("Carmen\u{2010}Fantasie, Op. 25"),
            build_canonical_work_match_key("Carmen-Fantasie, Op.25")
        );
        assert_eq!(
            build_canonical_work_match_key("Symphony Nr. 7"),
            build_canonical_work_match_key("Symphony No. 7")
        );

        assert!(is_ensemble_name("Vienna Philharmoni"));
        assert_eq!(
            repair_ensemble_name("Vienna Philharmoni"),
            Some("Vienna Philharmonic".to_string())
        );
        assert_eq!(
            extract_known_conductors(&[
                "Anne-Sophie Mutter".to_string(),
                "Karajan".to_string(),
                "Vienna Philharmonic".to_string()
            ]),
            vec!["Herbert von Karajan".to_string()]
        );
        assert_eq!(
            strip_composer_leak_from_performers(
                &["Anton Bruckner".to_string(), "Vienna Philharmonic".to_string()],
                &["Anton Bruckner".to_string()]
            ),
            vec!["Vienna Philharmonic".to_string()]
        );

        // Protected catalog colons for extended catalogs
        let wab = split_work_and_movement("Symphony No. 7, WAB 107: I. Allegro moderato", None, None, None);
        assert_eq!(wab.work, "Symphony No. 7, WAB 107");
        assert_eq!(wab.movement, "Allegro moderato");
        assert_eq!(wab.movement_number, Some(1));

        let hwv = split_work_and_movement("Messiah, HWV 56:12: Chorus", None, None, None);
        assert_eq!(hwv.work, "Messiah, HWV 56:12");
        assert_eq!(hwv.movement, "Chorus");

        let hob_spaced = split_work_and_movement("Piano Sonata No. 52, Hob. XVI: 52: I. Allegro", None, None, None);
        assert_eq!(hob_spaced.work, "Piano Sonata No. 52, Hob. XVI: 52");
        assert_eq!(hob_spaced.movement, "Allegro");
        assert_eq!(hob_spaced.movement_number, Some(1));

        let op27 = split_work_and_movement("Piano Sonata No. 14, Op. 27: 1. Adagio", None, None, None);
        assert_eq!(op27.work, "Piano Sonata No. 14, Op. 27");
        assert_eq!(op27.movement, "Adagio");
        assert_eq!(op27.movement_number, Some(1));

        let d960 = split_work_and_movement("Piano Sonata in B-flat major, D. 960: I. Molto moderato", None, None, None);
        assert_eq!(d960.work, "Piano Sonata in B-flat major, D. 960");
        assert_eq!(d960.movement, "Molto moderato");
        assert_eq!(d960.movement_number, Some(1));

        assert_eq!(
            abbreviate_ensemble("Bavarian Radio Symphony Orchestra"),
            "BRSO"
        );
        assert_eq!(
            abbreviate_ensemble("Example Radio Symphony Orchestra"),
            "Example RSO"
        );

        let np = format_classical_now_playing(
            "Beethoven: Symphony No. 5, Op. 67: I. Allegro con brio",
            Some("Beethoven: Symphony No. 5, Op. 67"),
            Some("I. Allegro con brio"),
            Some(1),
            Some("Beethoven Symphonies"),
            &["Ludwig van Beethoven".to_string()],
            &["Berliner Philharmoniker".to_string()],
            &["Herbert von Karajan".to_string()],
            Some(1963),
        );
        assert_eq!(np.line1, "Beethoven: Symphony No. 5, Op. 67");
        assert_eq!(np.work_title, "Symphony No. 5, Op. 67");
        assert_eq!(np.line2, "I. Allegro con brio");
        assert_eq!(np.line3_tiers.last().map(String::as_str), Some("BPO · Karajan · 1963"));
    }
}

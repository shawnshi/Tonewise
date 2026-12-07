#[cfg(feature = "analysis")]
pub mod analysis;
pub mod auto_eq;
#[cfg(feature = "analysis")]
pub mod stream_decoder;

#[cfg(feature = "analysis")]
pub use analysis::{
    AudioAnalysisError, AudioAnalysisResult, ENVELOPE_POINTS, analyze_audio_file, estimate_bpm,
    estimate_track_replaygain_db, extract_150_rms_envelope,
};
#[cfg(feature = "analysis")]
pub use stream_decoder::SymphoniaStreamDecoder;
pub use auto_eq::{
    AutoEqCatalogEntry, AutoEqPolicy, AutoEqRuleOverride, CanonicalGenre, ResolvedAutoEq,
    STANDARD_TEN_BAND_FREQS, TrackAutoEqInput, VocalClass, classify_genre, classify_vocal,
    compose_dsp_profiles, default_auto_eq_catalog, resolve_auto_eq,
};

use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum FilterKind {
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BiquadFilter {
    pub kind: FilterKind,
    pub freq_hz: f32,
    pub gain_db: f32,
    pub q: f32,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct DspProfile {
    pub preamp_db: f32,
    pub filters: Vec<BiquadFilter>,
}

#[derive(Debug, Error)]
pub enum DspParseError {
    #[error("invalid numeric value on line {line}: {detail}")]
    InvalidNumber { line: usize, detail: String },
}

pub fn parse_equalizer_apo(text: &str) -> Result<DspProfile, DspParseError> {
    let mut profile = DspProfile::default();
    for (idx, raw_line) in text.lines().enumerate() {
        let line_no = idx + 1;
        let line = raw_line.trim().trim_start_matches('\u{feff}');
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        if let Some(rest) = line.strip_prefix("Preamp:") {
            let db_str = rest.trim().trim_end_matches("dB").trim();
            let val = db_str.parse::<f32>().map_err(|e| DspParseError::InvalidNumber {
                line: line_no,
                detail: e.to_string(),
            })?;
            if !val.is_finite() {
                return Err(DspParseError::InvalidNumber {
                    line: line_no,
                    detail: "non-finite preamp value".to_string(),
                });
            }
            profile.preamp_db = val;
        } else if let Some(rest) = strip_apo_filter_prefix(line) {
            let tokens: Vec<&str> = rest.split_whitespace().collect();
            if tokens.len() < 4 || !tokens[0].eq_ignore_ascii_case("ON") {
                continue;
            }
            let kind = match tokens[1].to_uppercase().as_str() {
                "PK" => FilterKind::Peaking,
                "LSC" | "LS" => FilterKind::LowShelf,
                "HSC" | "HS" => FilterKind::HighShelf,
                "LP" | "LPQ" => FilterKind::LowPass,
                "HP" | "HPQ" => FilterKind::HighPass,
                _ => continue,
            };
            let mut freq_hz = None;
            let mut gain_db = 0.0f32;
            let mut q = 0.707f32;
            let mut i = 2;
            while i + 1 < tokens.len() {
                match tokens[i] {
                    "Fc" => {
                        let fc = tokens[i + 1].parse::<f32>().map_err(|e| {
                            DspParseError::InvalidNumber {
                                line: line_no,
                                detail: e.to_string(),
                            }
                        })?;
                        if !fc.is_finite() || fc <= 0.0 {
                            return Err(DspParseError::InvalidNumber {
                                line: line_no,
                                detail: "Fc must be finite and > 0".to_string(),
                            });
                        }
                        freq_hz = Some(fc);
                        i += 2;
                    }
                    "Gain" => {
                        let g = tokens[i + 1].parse::<f32>().map_err(|e| {
                            DspParseError::InvalidNumber {
                                line: line_no,
                                detail: e.to_string(),
                            }
                        })?;
                        if !g.is_finite() {
                            return Err(DspParseError::InvalidNumber {
                                line: line_no,
                                detail: "Gain must be finite".to_string(),
                            });
                        }
                        gain_db = g;
                        i += 2;
                    }
                    "Q" => {
                        let qv = tokens[i + 1].parse::<f32>().map_err(|e| {
                            DspParseError::InvalidNumber {
                                line: line_no,
                                detail: e.to_string(),
                            }
                        })?;
                        if !qv.is_finite() || qv <= 0.0 {
                            return Err(DspParseError::InvalidNumber {
                                line: line_no,
                                detail: "Q must be finite and > 0".to_string(),
                            });
                        }
                        q = qv;
                        i += 2;
                    }
                    _ => i += 1,
                }
            }
            if let Some(fc) = freq_hz {
                profile.filters.push(BiquadFilter {
                    kind,
                    freq_hz: fc,
                    gain_db,
                    q,
                });
            }
        }
    }
    Ok(profile)
}

fn strip_apo_filter_prefix(line: &str) -> Option<&str> {
    if line.len() < 7 || !line[..6].eq_ignore_ascii_case("Filter") {
        return None;
    }
    let after = &line[6..];
    let colon_idx = after.find(':')?;
    let middle = after[..colon_idx].trim();
    if !middle.is_empty() && !middle.chars().all(|c| c.is_ascii_digit()) {
        return None;
    }
    Some(&after[colon_idx + 1..])
}

/// Computes clipping-safe total preamp gain in dB:
/// `G_total = min(replay_gain_db - peak_boost_db, replay_gain_db + explicit_preamp_db)`.
pub fn effective_preamp_db(profile: &DspProfile, replay_gain_db: f32) -> f32 {
    let safe_rg = if replay_gain_db.is_finite() { replay_gain_db } else { 0.0 };
    let safe_preamp = if profile.preamp_db.is_finite() { profile.preamp_db } else { 0.0 };
    let max_single_boost = profile
        .filters
        .iter()
        .filter(|f| f.gain_db.is_finite())
        .map(|f| f.gain_db.max(0.0))
        .fold(0.0f32, f32::max);
    let cascade_boost = auto_eq::compute_cascade_peak_boost_db(&profile.filters, 48000.0);
    let peak_boost = max_single_boost.max(cascade_boost);
    let rg_envelope = safe_rg - peak_boost;
    rg_envelope.min(safe_preamp + safe_rg)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_equalizer_apo_and_guards_clipping_preamp() {
        let apo = "\
Preamp: -4.5 dB
Filter: ON LSC Fc 85 Hz Gain 4.5 dB Q 0.71
Filter: ON HSC Fc 6000 Hz Gain -2.5 dB Q 0.71
";
        let profile = parse_equalizer_apo(apo).expect("valid EqualizerAPO");
        assert_eq!(profile.preamp_db, -4.5);
        assert_eq!(profile.filters.len(), 2);
        assert_eq!(profile.filters[0].kind, FilterKind::LowShelf);
        assert!((effective_preamp_db(&profile, -3.0) - (-7.5)).abs() < 1e-5);
    }

    #[test]
    fn parses_numbered_equalizer_apo_filters() {
        let apo = "\
Preamp: -2.0 dB
Filter 1: ON PK Fc 1000 Hz Gain 2.5 dB Q 1.41
Filter 12: ON LSC Fc 80 Hz Gain 3.0 dB Q 0.71
FilterBank: ON PK Fc 500 Hz Gain 1.0 dB Q 1.0
";
        let profile = parse_equalizer_apo(apo).expect("numbered APO filters");
        assert_eq!(profile.preamp_db, -2.0);
        assert_eq!(profile.filters.len(), 2);
        assert_eq!(profile.filters[0].kind, FilterKind::Peaking);
        assert_eq!(profile.filters[1].kind, FilterKind::LowShelf);
    }

    #[test]
    fn rejects_nan_apo_values_and_protects_overlapping_bands() {
        assert!(parse_equalizer_apo("Filter: ON PK Fc 1000 Gain 3 Q NaN").is_err());
        assert!(parse_equalizer_apo("Preamp: NaN dB").is_err());
        let overlap = DspProfile {
            preamp_db: 0.0,
            filters: vec![
                BiquadFilter { kind: FilterKind::Peaking, freq_hz: 1000.0, gain_db: 6.0, q: 1.41 },
                BiquadFilter { kind: FilterKind::Peaking, freq_hz: 1000.0, gain_db: 6.0, q: 1.41 },
            ],
        };
        assert!(effective_preamp_db(&overlap, 0.0) <= -11.9);
    }
}

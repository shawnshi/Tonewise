#[cfg(feature = "analysis")]
pub mod analysis;
pub mod auto_eq;
pub mod fir_convolver;
pub mod iso226;
pub mod resampler;
pub mod rt_engine;
#[cfg(feature = "analysis")]
pub mod stream_decoder;

#[cfg(feature = "analysis")]
pub use analysis::{
    AudioAnalysisError, AudioAnalysisResult, ENVELOPE_POINTS, LOUDNESS_ANALYSIS_VERSION,
    analyze_audio_5d_fast, analyze_audio_file, estimate_bpm, estimate_track_replaygain_db,
    extract_150_rms_envelope,
};
pub use auto_eq::{
    AutoEqCatalogEntry, AutoEqPolicy, AutoEqRuleOverride, CanonicalGenre, ResolvedAutoEq,
    STANDARD_TEN_BAND_FREQS, TrackAutoEqInput, VocalClass, classify_genre, classify_vocal,
    compose_dsp_profiles, compose_dsp_profiles_at_rate, default_auto_eq_catalog, resolve_auto_eq,
};
pub use fir_convolver::{MAX_FIR_TAPS, RustPartitionedFirConvolver, resample_impulse_kaiser};
pub use iso226::{Iso226ContourProcessor, compute_iso226_gains_db, iso226_spl_at_anchor};
pub use resampler::{ResamplerPhaseMode, RustHighPrecisionResampler};
pub use rt_engine::{
    CrossfeedModel, DspTelemetry, RtBiquadBand, RtDspConfig, TonewiseRtDspEngine,
    compute_cascaded_peak_boost_db, compute_effective_preamp_and_rms_shift,
};
#[cfg(feature = "analysis")]
pub use stream_decoder::SymphoniaStreamDecoder;

use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum FilterKind {
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
    Notch,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum ChannelScope {
    #[default]
    All,
    Left,
    Right,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BiquadFilter {
    pub kind: FilterKind,
    pub freq_hz: f32,
    pub gain_db: f32,
    pub q: f32,
    #[serde(default)]
    pub channel: ChannelScope,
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

fn strip_unit_suffix<'a>(token: &'a str, suffix: &str) -> &'a str {
    let trimmed = token.trim();
    if trimmed.len() > suffix.len()
        && trimmed[trimmed.len() - suffix.len()..].eq_ignore_ascii_case(suffix)
    {
        trimmed[..trimmed.len() - suffix.len()].trim()
    } else {
        trimmed
    }
}

fn parse_apo_number(token: &str, suffix: &str, line: usize, label: &str) -> Result<f32, DspParseError> {
    let clean = strip_unit_suffix(token, suffix);
    let val = clean.parse::<f32>().map_err(|e| DspParseError::InvalidNumber {
        line,
        detail: e.to_string(),
    })?;
    if !val.is_finite() {
        return Err(DspParseError::InvalidNumber {
            line,
            detail: format!("{label} must be finite"),
        });
    }
    Ok(val)
}

pub fn parse_equalizer_apo(text: &str) -> Result<DspProfile, DspParseError> {
    let mut profile = DspProfile::default();
    let mut preamp_sum = 0.0f64;
    let mut current_channel = ChannelScope::All;

    for (idx, raw_line) in text.lines().enumerate() {
        let line_no = idx + 1;
        let line = raw_line.trim_start_matches('\u{feff}').trim();
        if line.is_empty()
            || line.starts_with('#')
            || line.starts_with(';')
            || line.starts_with("//")
            || line.starts_with('*')
        {
            continue;
        }

        if line.len() >= 8 && line[..8].eq_ignore_ascii_case("Channel:") {
            let rest = line[8..].trim();
            let mut has_all = false;
            let mut has_left = false;
            let mut has_right = false;
            for tok in rest.split(|c: char| c.is_whitespace() || c == ',') {
                let t = tok.trim();
                if t.is_empty() {
                    continue;
                }
                if t.eq_ignore_ascii_case("ALL") {
                    has_all = true;
                } else if t.eq_ignore_ascii_case("L")
                    || t.eq_ignore_ascii_case("FL")
                    || t.eq_ignore_ascii_case("LEFT")
                    || t == "1"
                {
                    has_left = true;
                } else if t.eq_ignore_ascii_case("R")
                    || t.eq_ignore_ascii_case("FR")
                    || t.eq_ignore_ascii_case("RIGHT")
                    || t == "2"
                {
                    has_right = true;
                }
            }
            current_channel = if has_all || (has_left && has_right) {
                ChannelScope::All
            } else if has_left {
                ChannelScope::Left
            } else if has_right {
                ChannelScope::Right
            } else {
                ChannelScope::All
            };
        } else if line.len() >= 7 && line[..7].eq_ignore_ascii_case("Preamp:") {
            let rest = line[7..].trim();
            let db_str = strip_unit_suffix(rest, "dB");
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
            preamp_sum += val as f64;
        } else if let Some(rest) = strip_apo_filter_prefix(line) {
            let tokens: Vec<&str> = rest.split_whitespace().collect();
            if tokens.len() < 4 || !tokens[0].eq_ignore_ascii_case("ON") {
                continue;
            }
            let kind = match tokens[1].to_ascii_uppercase().as_str() {
                "PK" | "PEQ" | "PKQ" => FilterKind::Peaking,
                "LSC" | "LSQ" | "LS" => FilterKind::LowShelf,
                "HSC" | "HSQ" | "HS" => FilterKind::HighShelf,
                "LP" | "LPQ" => FilterKind::LowPass,
                "HP" | "HPQ" => FilterKind::HighPass,
                "NO" | "NOTCH" => FilterKind::Notch,
                _ => continue,
            };
            let mut freq_hz = None;
            let mut gain_db = 0.0f32;
            let mut q = if kind == FilterKind::Notch {
                4.0f32
            } else {
                0.707f32
            };
            let mut slope_s: Option<f32> = None;
            let mut i = 2;
            while i + 1 < tokens.len() {
                let key = tokens[i];
                if key.eq_ignore_ascii_case("Fc") {
                    let fc = parse_apo_number(tokens[i + 1], "Hz", line_no, "Fc")?;
                    if fc <= 0.0 {
                        return Err(DspParseError::InvalidNumber {
                            line: line_no,
                            detail: "Fc must be > 0".to_string(),
                        });
                    }
                    freq_hz = Some(fc);
                    i += 2;
                } else if key.eq_ignore_ascii_case("Gain") {
                    gain_db = parse_apo_number(tokens[i + 1], "dB", line_no, "Gain")?;
                    i += 2;
                } else if key.eq_ignore_ascii_case("Q") {
                    let qv = parse_apo_number(tokens[i + 1], "", line_no, "Q")?;
                    if qv <= 0.0 {
                        return Err(DspParseError::InvalidNumber {
                            line: line_no,
                            detail: "Q must be > 0".to_string(),
                        });
                    }
                    q = qv;
                    i += 2;
                } else if key.eq_ignore_ascii_case("BW")
                    && i + 2 < tokens.len()
                    && tokens[i + 1].eq_ignore_ascii_case("Oct")
                {
                    let bw = parse_apo_number(tokens[i + 2], "", line_no, "BW Oct")?;
                    if bw <= 0.0 {
                        return Err(DspParseError::InvalidNumber {
                            line: line_no,
                            detail: "BW Oct must be > 0".to_string(),
                        });
                    }
                    let two_bw = 2.0_f64.powf(bw as f64);
                    let denom = (two_bw - 1.0).max(1e-6);
                    q = (two_bw.sqrt() / denom) as f32;
                    i += 3;
                } else if key.eq_ignore_ascii_case("S") {
                    let sv = parse_apo_number(tokens[i + 1], "", line_no, "S")?;
                    if sv <= 0.0 {
                        return Err(DspParseError::InvalidNumber {
                            line: line_no,
                            detail: "Shelf slope S must be > 0".to_string(),
                        });
                    }
                    slope_s = Some(sv);
                    i += 2;
                } else {
                    i += 1;
                }
            }
            if let Some(s) = slope_s
                && matches!(kind, FilterKind::LowShelf | FilterKind::HighShelf)
            {
                let a = 10.0_f64.powf((gain_db.clamp(-48.0, 48.0) as f64) / 40.0);
                let inner = (a + 1.0 / a) * (1.0 / (s as f64) - 1.0) + 2.0;
                if inner > 1e-9 {
                    q = (1.0 / inner.sqrt()) as f32;
                }
            }
            if let Some(fc) = freq_hz {
                profile.filters.push(BiquadFilter {
                    kind,
                    freq_hz: fc.clamp(10.0, 96000.0),
                    gain_db: gain_db.clamp(-48.0, 48.0),
                    q: q.clamp(0.05, 30.0),
                    channel: current_channel,
                });
            }
        }
    }
    profile.preamp_db = (preamp_sum as f32).clamp(-48.0, 24.0);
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
    effective_preamp_db_at_rate(profile, replay_gain_db, 48000.0)
}

pub fn effective_preamp_db_at_rate(
    profile: &DspProfile,
    replay_gain_db: f32,
    sample_rate_hz: f64,
) -> f32 {
    let safe_rg = if replay_gain_db.is_finite() {
        replay_gain_db
    } else {
        0.0
    };
    let safe_preamp = if profile.preamp_db.is_finite() {
        profile.preamp_db
    } else {
        0.0
    };
    let cascade_boost = auto_eq::compute_cascade_peak_boost_db(&profile.filters, sample_rate_hz);
    let rg_envelope = safe_rg - cascade_boost;
    rg_envelope.min(safe_preamp + safe_rg)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_equalizer_apo_and_guards_clipping_preamp() {
        let apo = "\u{feff}  \n\
* comment line\n\
preamp: -2.0dB\n\
Preamp: -2.5 dB\n\
Channel: L\n\
Filter: ON LSC Fc 85Hz Gain 4.5dB Q 0.71\n\
Channel: ALL\n\
Filter: ON HSC Fc 6000 Hz Gain -2.5 dB Q 0.71\n\
Filter: ON NO Fc 3200Hz Q 8.0\n\
";
        let profile = parse_equalizer_apo(apo).expect("valid EqualizerAPO");
        assert!((profile.preamp_db - (-4.5)).abs() < 1e-5);
        assert_eq!(profile.filters.len(), 3);
        assert_eq!(profile.filters[0].kind, FilterKind::LowShelf);
        assert_eq!(profile.filters[0].channel, ChannelScope::Left);
        assert_eq!(profile.filters[1].channel, ChannelScope::All);
        assert_eq!(profile.filters[2].kind, FilterKind::Notch);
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
                BiquadFilter {
                    kind: FilterKind::Peaking,
                    freq_hz: 1000.0,
                    gain_db: 6.0,
                    q: 1.41,
                    channel: ChannelScope::All,
                },
                BiquadFilter {
                    kind: FilterKind::Peaking,
                    freq_hz: 1000.0,
                    gain_db: 6.0,
                    q: 1.41,
                    channel: ChannelScope::All,
                },
            ],
        };
        assert!(effective_preamp_db(&overlap, 0.0) <= -11.9);
    }

    #[test]
    fn independent_left_and_right_boosts_do_not_double_attenuate_preamp() {
        let lr_profile = DspProfile {
            preamp_db: 0.0,
            filters: vec![
                BiquadFilter {
                    kind: FilterKind::Peaking,
                    freq_hz: 1000.0,
                    gain_db: 4.0,
                    q: 1.41,
                    channel: ChannelScope::Left,
                },
                BiquadFilter {
                    kind: FilterKind::Peaking,
                    freq_hz: 1000.0,
                    gain_db: 4.0,
                    q: 1.41,
                    channel: ChannelScope::Right,
                },
            ],
        };
        let eff = effective_preamp_db(&lr_profile, 0.0);
        assert!(
            eff >= -4.1 && eff <= -3.9,
            "expected ~ -4.0 dB for L/R separate boosts, got {eff}"
        );
    }
}

use serde::{Deserialize, Serialize};
use std::f64::consts::PI;
use std::fs::File;
use std::path::Path;
use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::DecoderOptions;
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::FormatOptions;
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use thiserror::Error;
use tonewise_metadata::{TempoBucket, bpm_to_tempo_bucket};

pub const ENVELOPE_POINTS: usize = 150;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AudioAnalysisResult {
    pub codec: String,
    pub duration_ms: u64,
    pub sample_rate_hz: u32,
    pub bit_depth: Option<u32>,
    pub bitrate_kbps: Option<u32>,
    pub waveform_150: Vec<u8>,
    pub estimated_bpm: Option<f32>,
    pub tempo_bucket: Option<TempoBucket>,
    pub replaygain_track_db: Option<f32>,
    pub peak_linear: f32,
    #[serde(default)]
    pub bpm_confidence: Option<f32>,
    #[serde(default)]
    pub gated_lufs: Option<f32>,
    #[serde(default)]
    pub short_term_p95_lufs: Option<f32>,
    #[serde(default)]
    pub dynamic_range_db: Option<f32>,
    #[serde(default)]
    pub vocal_likelihood: Option<f32>,
    #[serde(default)]
    pub spectral_brightness: Option<f32>,
    #[serde(default)]
    pub onset_rate_hz: Option<f32>,
    #[serde(default)]
    pub tonal_stability: Option<f32>,
}

#[derive(Debug, Error)]
pub enum AudioAnalysisError {
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
    #[error("audio probe/decode error: {0}")]
    Decode(String),
    #[error("no supported audio track found")]
    NoAudioTrack,
}

#[derive(Clone, Copy, Default)]
struct BiquadState {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
    z1: f64,
    z2: f64,
}

impl BiquadState {
    fn highpass(fs: f64, fc: f64, q: f64) -> Self {
        let w0 = 2.0 * PI * fc.clamp(10.0, fs * 0.45) / fs;
        let cos_w0 = w0.cos();
        let alpha = w0.sin() / (2.0 * q.max(0.1));
        let a0 = 1.0 + alpha;
        let b0 = ((1.0 + cos_w0) * 0.5) / a0;
        let b1 = -(1.0 + cos_w0) / a0;
        let b2 = ((1.0 + cos_w0) * 0.5) / a0;
        let a1 = (-2.0 * cos_w0) / a0;
        let a2 = (1.0 - alpha) / a0;
        Self {
            b0,
            b1,
            b2,
            a1,
            a2,
            z1: 0.0,
            z2: 0.0,
        }
    }

    fn high_shelf(fs: f64, fc: f64, q: f64, gain_db: f64) -> Self {
        let w0 = 2.0 * PI * fc.clamp(100.0, fs * 0.45) / fs;
        let cos_w0 = w0.cos();
        let alpha = w0.sin() / (2.0 * q.max(0.1));
        let a = 10.0_f64.powf(gain_db / 40.0);
        let two_sqrt_a_alpha = 2.0 * a.sqrt() * alpha;
        let a0 = (a + 1.0) - (a - 1.0) * cos_w0 + two_sqrt_a_alpha;
        let b0 = (a * ((a + 1.0) + (a - 1.0) * cos_w0 + two_sqrt_a_alpha)) / a0;
        let b1 = (-2.0 * a * ((a - 1.0) + (a + 1.0) * cos_w0)) / a0;
        let b2 = (a * ((a + 1.0) + (a - 1.0) * cos_w0 - two_sqrt_a_alpha)) / a0;
        let a1 = (2.0 * ((a - 1.0) - (a + 1.0) * cos_w0)) / a0;
        let a2 = ((a + 1.0) - (a - 1.0) * cos_w0 - two_sqrt_a_alpha) / a0;
        Self {
            b0,
            b1,
            b2,
            a1,
            a2,
            z1: 0.0,
            z2: 0.0,
        }
    }

    #[inline]
    fn process(&mut self, x: f64) -> f64 {
        let y = self.b0 * x + self.z1;
        self.z1 = self.b1 * x - self.a1 * y + self.z2;
        self.z2 = self.b2 * x - self.a2 * y;
        y
    }
}

#[derive(Clone, Copy, Default)]
struct HopFeature {
    full_rms: f32,
    low_rms: f32,
    formant_rms: f32,
    high_rms: f32,
    side_formant_rms: f32,
    side_outer_rms: f32,
    zcr_hz: f32,
}

struct StreamingFeatureAccumulator {
    sample_rate_hz: u32,
    hop_frames: usize,
    max_hops: usize,
    started_active: bool,
    has_stereo: bool,
    a_low: f32,
    a_mid: f32,
    lp_low: f32,
    lp_mid: f32,
    side_lp_low: f32,
    side_lp_mid: f32,
    prev_sign_pos: bool,
    cur_count: usize,
    cur_full_sq: f64,
    cur_low_sq: f64,
    cur_formant_sq: f64,
    cur_high_sq: f64,
    cur_side_formant_sq: f64,
    cur_side_outer_sq: f64,
    cur_zero_crossings: u32,
    hops: Vec<HopFeature>,

    k_hp: BiquadState,
    k_hs: BiquadState,
    lufs_block_frames: usize,
    cur_lufs_count: usize,
    cur_lufs_sq: f64,
    lufs_blocks_z: Vec<f64>,
}

impl StreamingFeatureAccumulator {
    fn new(sample_rate_hz: u32, total_frames_hint: Option<u64>) -> Self {
        let sr = sample_rate_hz.max(1);
        let fs_raw = sr as f64;
        let fs_filter = fs_raw.max(8_000.0);
        let hop_frames = (sr as usize / 100).max(1);
        // Up to 180 seconds of active (post-silence) 10ms hops (~504 KB max)
        let max_hops = 18_000usize;
        let est_hops = total_frames_hint
            .map(|n| (n as usize / hop_frames).min(max_hops))
            .unwrap_or(6_000);
        let a_low = (1.0 - (-2.0 * PI * (220.0_f64).min(fs_raw * 0.45) / fs_raw).exp()) as f32;
        let a_mid = (1.0 - (-2.0 * PI * (3400.0_f64).min(fs_raw * 0.45) / fs_raw).exp()) as f32;
        let lufs_block_frames = (sr as usize / 5).max(512); // 200 ms blocks
        let est_lufs_blocks = total_frames_hint
            .map(|n| (n / lufs_block_frames as u64).clamp(16, 65_536) as usize)
            .unwrap_or(1_500);

        Self {
            sample_rate_hz: sr,
            hop_frames,
            max_hops,
            started_active: false,
            has_stereo: false,
            a_low,
            a_mid,
            lp_low: 0.0,
            lp_mid: 0.0,
            side_lp_low: 0.0,
            side_lp_mid: 0.0,
            prev_sign_pos: false,
            cur_count: 0,
            cur_full_sq: 0.0,
            cur_low_sq: 0.0,
            cur_formant_sq: 0.0,
            cur_high_sq: 0.0,
            cur_side_formant_sq: 0.0,
            cur_side_outer_sq: 0.0,
            cur_zero_crossings: 0,
            hops: Vec::with_capacity(est_hops),
            k_hp: BiquadState::highpass(fs_filter, 38.135, 0.5003),
            k_hs: BiquadState::high_shelf(fs_filter, 1681.97, 0.7071, 4.0),
            lufs_block_frames,
            cur_lufs_count: 0,
            cur_lufs_sq: 0.0,
            lufs_blocks_z: Vec::with_capacity(est_lufs_blocks),
        }
    }

    #[inline]
    fn push_frame(&mut self, mono: f32, side: f32, is_stereo: bool) {
        if is_stereo {
            self.has_stereo = true;
        }
        // 1. BS.1770 K-weighted loudness accumulation
        let kw = self.k_hs.process(self.k_hp.process(mono as f64));
        self.cur_lufs_sq += kw * kw;
        self.cur_lufs_count += 1;
        if self.cur_lufs_count == self.lufs_block_frames {
            self.lufs_blocks_z
                .push(self.cur_lufs_sq / self.lufs_block_frames as f64);
            self.cur_lufs_sq = 0.0;
            self.cur_lufs_count = 0;
        }

        // 2. 10ms multi-band hop accumulation (up to 180s after initial silence)
        if self.hops.len() >= self.max_hops {
            return;
        }

        self.lp_low += self.a_low * (mono - self.lp_low);
        self.lp_mid += self.a_mid * (mono - self.lp_mid);
        let low = self.lp_low;
        let formant = self.lp_mid - self.lp_low;
        let high = mono - self.lp_mid;

        let sign_pos = mono >= 0.0;
        if self.cur_count > 0 && sign_pos != self.prev_sign_pos {
            self.cur_zero_crossings += 1;
        }
        self.prev_sign_pos = sign_pos;

        self.cur_full_sq += (mono as f64) * (mono as f64);
        self.cur_low_sq += (low as f64) * (low as f64);
        self.cur_formant_sq += (formant as f64) * (formant as f64);
        self.cur_high_sq += (high as f64) * (high as f64);

        if is_stereo {
            self.side_lp_low += self.a_low * (side - self.side_lp_low);
            self.side_lp_mid += self.a_mid * (side - self.side_lp_mid);
            let s_formant = self.side_lp_mid - self.side_lp_low;
            let s_outer = self.side_lp_low + (side - self.side_lp_mid);
            self.cur_side_formant_sq += (s_formant as f64) * (s_formant as f64);
            self.cur_side_outer_sq += (s_outer as f64) * (s_outer as f64);
        }

        self.cur_count += 1;
        if self.cur_count == self.hop_frames {
            let inv = 1.0 / self.hop_frames as f64;
            let full_rms = (self.cur_full_sq * inv).sqrt() as f32;
            // Skip dead-silent lead-in so long intros do not consume the active analysis window
            if self.started_active || full_rms >= 1.5e-4 {
                self.started_active = true;
                let hop_dur_sec = self.hop_frames as f32 / self.sample_rate_hz as f32;
                let zcr_hz = (self.cur_zero_crossings as f32 * 0.5) / hop_dur_sec.max(1e-5);
                self.hops.push(HopFeature {
                    full_rms,
                    low_rms: (self.cur_low_sq * inv).sqrt() as f32,
                    formant_rms: (self.cur_formant_sq * inv).sqrt() as f32,
                    high_rms: (self.cur_high_sq * inv).sqrt() as f32,
                    side_formant_rms: (self.cur_side_formant_sq * inv).sqrt() as f32,
                    side_outer_rms: (self.cur_side_outer_sq * inv).sqrt() as f32,
                    zcr_hz,
                });
            }
            self.cur_count = 0;
            self.cur_full_sq = 0.0;
            self.cur_low_sq = 0.0;
            self.cur_formant_sq = 0.0;
            self.cur_high_sq = 0.0;
            self.cur_side_formant_sq = 0.0;
            self.cur_side_outer_sq = 0.0;
            self.cur_zero_crossings = 0;
        }
    }

    fn finalize_loudness(&mut self) -> (Option<f32>, Option<f32>, Option<f32>) {
        if self.cur_lufs_count >= self.lufs_block_frames / 4 {
            self.lufs_blocks_z
                .push(self.cur_lufs_sq / self.cur_lufs_count as f64);
            self.cur_lufs_count = 0;
            self.cur_lufs_sq = 0.0;
        }
        if self.lufs_blocks_z.is_empty() {
            return (None, None, None);
        }

        // BS.1770-4 Stage 1: -70 LUFS absolute gate
        let abs_gate_z = 10.0_f64.powf((-70.0 + 0.691) / 10.0);
        let active_z: Vec<f64> = self
            .lufs_blocks_z
            .iter()
            .copied()
            .filter(|&z| z > abs_gate_z)
            .collect();
        if active_z.is_empty() {
            return (None, None, None);
        }

        // Stage 2: -10 LU relative gate for integrated loudness
        let mean_abs = active_z.iter().sum::<f64>() / active_z.len() as f64;
        let rel_gate_10 = mean_abs * 0.1;
        let gated_10: Vec<f64> = active_z
            .iter()
            .copied()
            .filter(|&z| z >= rel_gate_10)
            .collect();
        let mean_gated = if gated_10.is_empty() {
            mean_abs
        } else {
            gated_10.iter().sum::<f64>() / gated_10.len() as f64
        };
        let gated_lufs = ((-0.691 + 10.0 * mean_gated.log10()).clamp(-55.0, 0.0) * 100.0).round()
            as f32
            / 100.0;

        // EBU R128 LRA proxy: -20 LU relative gate, P95 - P10
        let rel_gate_20 = mean_abs * 0.01;
        let mut lra_db: Vec<f64> = active_z
            .iter()
            .copied()
            .filter(|&z| z >= rel_gate_20)
            .map(|z| -0.691 + 10.0 * z.log10())
            .collect();
        if lra_db.is_empty() {
            return (Some(gated_lufs), Some(gated_lufs), Some(0.0));
        }
        lra_db.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let p95 = lra_db[(lra_db.len() * 95 / 100).min(lra_db.len() - 1)];
        let p10 = lra_db[(lra_db.len() * 10 / 100).min(lra_db.len() - 1)];
        let raw_dr = p95 - p10;
        let dr = if raw_dr.is_finite() {
            (raw_dr.clamp(0.0, 60.0) * 100.0).round() as f32 / 100.0
        } else {
            0.0
        };
        let p95_f32 = if p95.is_finite() {
            (p95.clamp(-55.0, 0.0) * 100.0).round() as f32 / 100.0
        } else {
            gated_lufs
        };
        (Some(gated_lufs), Some(p95_f32), Some(dr))
    }
}

/// Extracts a 150-point normalized RMS envelope (`0..=255`) from mono `f32` samples.
pub fn extract_150_rms_envelope(mono_samples: &[f32]) -> [u8; ENVELOPE_POINTS] {
    let mut rms = [0.0f32; ENVELOPE_POINTS];
    if mono_samples.is_empty() {
        return [0u8; ENVELOPE_POINTS];
    }

    let len = mono_samples.len();
    for (bucket, slot) in rms.iter_mut().enumerate() {
        let start = ((bucket as u64 * len as u64) / ENVELOPE_POINTS as u64) as usize;
        let end = (((bucket + 1) as u64 * len as u64) / ENVELOPE_POINTS as u64)
            .max(start as u64 + 1)
            .min(len as u64) as usize;
        let slice = &mono_samples[start..end];
        let sum_sq: f64 = slice.iter().map(|&s| (s as f64) * (s as f64)).sum();
        *slot = (sum_sq / slice.len() as f64).sqrt() as f32;
    }

    normalize_rms_buckets(&rms)
}

fn normalize_rms_buckets(rms: &[f32; ENVELOPE_POINTS]) -> [u8; ENVELOPE_POINTS] {
    let max_rms = rms.iter().copied().fold(0.0f32, f32::max);
    let mut out = [0u8; ENVELOPE_POINTS];
    if max_rms <= 1e-7 {
        return out;
    }
    for (i, &val) in rms.iter().enumerate() {
        let norm = (val / max_rms).clamp(0.0, 1.0);
        // Mild perceptual curve so quiet classical passages remain visible without saturating peaks.
        out[i] = (norm.powf(0.8) * 255.0).round().clamp(0.0, 255.0) as u8;
    }
    out
}

fn estimate_tempo_from_onset_flux(
    raw_flux: &[f32],
    env_rate: f32,
) -> (Option<f32>, Option<f32>, f32) {
    if raw_flux.len() < 250 || env_rate <= 0.0 {
        return (None, None, 0.0);
    }

    // Local adaptive threshold (~300ms window) removes slow swells while preserving sharp rhythmic attacks
    let half_win = ((0.15 * env_rate).round() as usize).clamp(3, 25);
    let mut prefix = Vec::with_capacity(raw_flux.len() + 1);
    prefix.push(0.0f64);
    for &v in raw_flux {
        prefix.push(prefix.last().copied().unwrap_or(0.0) + v as f64);
    }

    let mut onset = Vec::with_capacity(raw_flux.len());
    for i in 0..raw_flux.len() {
        let s = i.saturating_sub(half_win);
        let e = (i + half_win + 1).min(raw_flux.len());
        let local_mean = ((prefix[e] - prefix[s]) / (e - s) as f64) as f32;
        onset.push((raw_flux[i] - local_mean * 1.05).max(0.0));
    }

    let mean_onset = onset.iter().sum::<f32>() / onset.len() as f32;
    let var_onset = onset
        .iter()
        .map(|&v| {
            let d = v - mean_onset;
            d * d
        })
        .sum::<f32>()
        / onset.len() as f32;
    let std_onset = var_onset.sqrt();

    // Count salient onset peaks separated by >= 80ms to compute physical onset rate (Hz)
    let min_peak_gap = ((0.08 * env_rate).round() as usize).max(2);
    // Require minimum physical modulation depth (0.045 normalized jump per 10ms) so smooth sustained pads/swells
    // with microscopic beating ripple are never mistaken for rhythmic beats.
    let peak_thresh = (mean_onset + 0.65 * std_onset).max(0.045);
    let mut peak_count = 0usize;
    let mut last_peak_idx = 0usize;
    for i in 1..onset.len().saturating_sub(1) {
        if onset[i] > peak_thresh
            && onset[i] >= onset[i - 1]
            && onset[i] >= onset[i + 1]
            && (peak_count == 0 || i >= last_peak_idx + min_peak_gap)
        {
            peak_count += 1;
            last_peak_idx = i;
        }
    }
    let duration_sec = (onset.len() as f32 / env_rate).max(0.1);
    let onset_rate_hz = peak_count as f32 / duration_sec;

    let mut sorted_onset = onset.clone();
    sorted_onset.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let top_k = (sorted_onset.len() / 120).clamp(3, 32).min(sorted_onset.len());
    let top_mean = sorted_onset[sorted_onset.len() - top_k..]
        .iter()
        .sum::<f32>()
        / top_k as f32;
    let attack_depth_factor = ((top_mean - 0.04) / 0.18).clamp(0.0, 1.0) as f64;

    if mean_onset <= 1e-6 || std_onset <= 1e-6 || attack_depth_factor <= 0.05 {
        return (None, Some(0.10), onset_rate_hz);
    }

    let min_lag = ((60.0 / 215.0) * env_rate).round().max(2.0) as usize;
    let max_lag = (((60.0 / 38.0) * env_rate).round() as usize)
        .min((onset.len() / 2).saturating_sub(2));
    if min_lag >= max_lag {
        return (None, Some(0.10), onset_rate_hz);
    }

    // Prefix sum of squares for exact O(1) normalized autocorrelation denominator
    let mut prefix_sq = Vec::with_capacity(onset.len() + 1);
    prefix_sq.push(0.0f64);
    for &v in &onset {
        let vf = v as f64;
        prefix_sq.push(prefix_sq.last().copied().unwrap_or(0.0) + vf * vf);
    }

    let corr_len = max_lag + 1;
    let mut norm_corr = vec![0.0f64; corr_len];
    for lag in min_lag..=max_lag {
        let len = onset.len() - lag;
        let e_a = prefix_sq[len];
        let e_b = prefix_sq[lag + len] - prefix_sq[lag];
        let denom = (e_a * e_b).sqrt();
        if denom <= 1e-12 {
            continue;
        }
        let a = &onset[..len];
        let b = &onset[lag..lag + len];
        let mut s0 = 0.0f64;
        let mut s1 = 0.0f64;
        let mut s2 = 0.0f64;
        let mut s3 = 0.0f64;
        let chunks = len / 4;
        for c in 0..chunks {
            let base = c * 4;
            s0 += (a[base] as f64) * (b[base] as f64);
            s1 += (a[base + 1] as f64) * (b[base + 1] as f64);
            s2 += (a[base + 2] as f64) * (b[base + 2] as f64);
            s3 += (a[base + 3] as f64) * (b[base + 3] as f64);
        }
        let mut dot = s0 + s1 + s2 + s3;
        for i in (chunks * 4)..len {
            dot += (a[i] as f64) * (b[i] as f64);
        }
        norm_corr[lag] = (dot / denom).clamp(0.0, 1.0);
    }

    let sample_corr = |target_lag: usize| -> f64 {
        if target_lag < min_lag || target_lag > max_lag {
            return 0.0;
        }
        let lo = target_lag.saturating_sub(1).max(min_lag);
        let hi = (target_lag + 1).min(max_lag);
        norm_corr[lo..=hi].iter().copied().fold(0.0f64, f64::max)
    };

    let mut comb_scores = Vec::with_capacity(max_lag - min_lag + 1);
    let mut best_lag = 0usize;
    let mut best_score = 0.0f64;

    for lag in min_lag..=max_lag {
        let base_r = norm_corr[lag];
        let r2 = sample_corr(lag * 2);
        let r3 = sample_corr(lag * 3);
        let comb = base_r + 0.42 * r2 + 0.20 * r3;

        let cand_bpm = 60.0 * env_rate / lag as f32;
        // Gentle log-Gaussian perceptual prior around 108 BPM without crushing true Largo (<60) or Presto (>160)
        let oct_dist = (cand_bpm / 108.0).log2() as f64;
        let prior = 0.88 + 0.20 * (-0.5 * (oct_dist / 0.95).powi(2)).exp();
        let weighted = comb * prior;
        comb_scores.push(weighted);
        if weighted > best_score {
            best_score = weighted;
            best_lag = lag;
        }
    }

    if best_lag == 0 || best_score <= 1e-6 {
        return (None, Some(0.10), onset_rate_hz);
    }

    // Parabolic sub-lag interpolation around best_lag for 0.1 BPM precision
    let refined_lag = if best_lag > min_lag && best_lag < max_lag {
        let y0 = norm_corr[best_lag - 1];
        let y1 = norm_corr[best_lag];
        let y2 = norm_corr[best_lag + 1];
        let denom = y0 - 2.0 * y1 + y2;
        if denom.abs() > 1e-9 {
            let delta = (0.5 * (y0 - y2) / denom).clamp(-0.5, 0.5);
            best_lag as f64 + delta
        } else {
            best_lag as f64
        }
    } else {
        best_lag as f64
    };

    let mut bpm = (60.0 * env_rate as f64 / refined_lag) as f32;
    let r_best = norm_corr[best_lag];

    // Physics-aware octave disambiguation (preserves genuine Very Slow <65 BPM and Very Fast >=150 BPM)
    if bpm < 62.0 {
        let half_lag = best_lag / 2;
        let r_double_bpm = sample_corr(half_lag);
        if onset_rate_hz >= 2.6 && r_double_bpm >= r_best * 0.72 && bpm * 2.0 <= 215.0 {
            bpm *= 2.0;
        }
    } else if bpm > 152.0 {
        let double_lag = best_lag * 2;
        let r_half_bpm = sample_corr(double_lag);
        if onset_rate_hz < 2.4 && (double_lag > max_lag || r_half_bpm >= r_best * 0.78) {
            bpm *= 0.5;
        }
    } else if (62.0..=82.0).contains(&bpm) {
        let half_lag = best_lag / 2;
        let r_double_bpm = sample_corr(half_lag);
        if onset_rate_hz >= 4.8 && r_double_bpm >= r_best * 0.88 {
            bpm *= 2.0;
        }
    }

    comb_scores.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let median_score = comb_scores[comb_scores.len() / 2];
    let prominence = best_score / (median_score + 1e-6);
    let r_peak = r_best.max(0.85 * sample_corr(best_lag * 2));

    let raw_conf = if onset_rate_hz < 0.25 || peak_count < 3 {
        0.15
    } else {
        let c_corr = (r_peak / 0.40).clamp(0.0, 1.0);
        let c_prom = ((prominence - 1.15) / 1.55).clamp(0.0, 1.0);
        ((0.55 * c_corr + 0.45 * c_prom) * attack_depth_factor).clamp(0.12, 0.98) as f32
    };

    let rounded_bpm = (bpm.clamp(38.0, 215.0) * 10.0).round() / 10.0;
    let rounded_conf = (raw_conf * 100.0).round() / 100.0;
    (Some(rounded_bpm), Some(rounded_conf), onset_rate_hz)
}

/// Estimates track BPM in `[38.0, 215.0]` from a 10 ms RMS energy envelope (~100 Hz).
pub fn estimate_bpm_from_energies(frame_energies: &[f32], env_rate: f32) -> Option<f32> {
    if frame_energies.len() < 250 || env_rate <= 0.0 {
        return None;
    }
    let mut flux = Vec::with_capacity(frame_energies.len() - 1);
    for w in frame_energies.windows(2) {
        flux.push((w[1] - w[0]).max(0.0));
    }
    let (bpm, conf, _) = estimate_tempo_from_onset_flux(&flux, env_rate);
    if conf.unwrap_or(0.0) < 0.22 {
        return None;
    }
    bpm
}

/// Estimates track BPM using dual-band spectral flux + comb autocorrelation.
pub fn estimate_bpm(mono_samples: &[f32], sample_rate_hz: u32) -> Option<f32> {
    if sample_rate_hz == 0 || mono_samples.len() < sample_rate_hz as usize * 3 {
        return None;
    }

    let mut acc = StreamingFeatureAccumulator::new(sample_rate_hz, Some(mono_samples.len() as u64));
    for &s in mono_samples {
        acc.push_frame(s, 0.0, false);
    }
    let env_rate = sample_rate_hz as f32 / acc.hop_frames as f32;
    let (bpm, conf, _, _, _, _) = analyze_hop_features(&acc.hops, env_rate, false);
    if conf.unwrap_or(0.0) < 0.22 {
        return None;
    }
    bpm
}

fn analyze_hop_features(
    hops: &[HopFeature],
    env_rate: f32,
    has_stereo: bool,
) -> (
    Option<f32>,
    Option<f32>,
    Option<f32>,
    Option<f32>,
    Option<f32>,
    Option<f32>,
) {
    if hops.len() < 100 || env_rate <= 0.0 {
        return (None, None, None, None, None, None);
    }

    let max_full = hops.iter().map(|h| h.full_rms).fold(0.0f32, f32::max);
    if max_full <= 1e-6 {
        return (None, None, None, None, None, None);
    }
    let active_gate = (max_full * 0.04).max(1.5e-4);

    let mut active_count = 0usize;
    let mut sum_low_e = 0.0f64;
    let mut sum_formant_e = 0.0f64;
    let mut sum_high_e = 0.0f64;
    let mut sum_side_formant_e = 0.0f64;
    let mut sum_side_outer_e = 0.0f64;
    let mut sum_zcr = 0.0f64;
    let mut sum_zcr_sq = 0.0f64;

    for h in hops {
        if h.full_rms >= active_gate {
            active_count += 1;
            sum_low_e += (h.low_rms as f64) * (h.low_rms as f64);
            sum_formant_e += (h.formant_rms as f64) * (h.formant_rms as f64);
            sum_high_e += (h.high_rms as f64) * (h.high_rms as f64);
            sum_side_formant_e += (h.side_formant_rms as f64) * (h.side_formant_rms as f64);
            sum_side_outer_e += (h.side_outer_rms as f64) * (h.side_outer_rms as f64);
            sum_zcr += h.zcr_hz as f64;
            sum_zcr_sq += (h.zcr_hz as f64) * (h.zcr_hz as f64);
        }
    }

    if active_count < 6 {
        return (None, None, None, None, None, None);
    }

    let mean_low = ((sum_low_e / active_count as f64).sqrt() as f32).max(1e-5);
    let mean_formant = ((sum_formant_e / active_count as f64).sqrt() as f32).max(1e-5);
    let mean_high = ((sum_high_e / active_count as f64).sqrt() as f32).max(1e-5);

    // 1. Multi-band onset flux for BPM & onset rate
    let mut flux = Vec::with_capacity(hops.len().saturating_sub(1));
    for w in hops.windows(2) {
        let d_low = ((w[1].low_rms - w[0].low_rms).max(0.0)) / mean_low;
        let d_mid = ((w[1].formant_rms - w[0].formant_rms).max(0.0)) / mean_formant;
        let d_high = ((w[1].high_rms - w[0].high_rms).max(0.0)) / mean_high;
        flux.push(0.46 * d_low + 0.36 * d_mid + 0.18 * d_high);
    }
    let (bpm, bpm_conf, onset_rate_hz) = estimate_tempo_from_onset_flux(&flux, env_rate);

    // 2. Spectral brightness (0..=1) from 3-band energy balance + active ZCR
    let total_band_e = (sum_low_e + sum_formant_e + sum_high_e).max(1e-12);
    let low_share = sum_low_e / total_band_e;
    let formant_share = sum_formant_e / total_band_e;
    let high_share = sum_high_e / total_band_e;
    let mean_zcr = sum_zcr / active_count as f64;
    let zcr_var = (sum_zcr_sq / active_count as f64 - mean_zcr * mean_zcr).max(0.0);
    let zcr_std = zcr_var.sqrt();

    let energy_brightness = (0.38 * formant_share + 2.8 * high_share)
        / (low_share + 0.45 * formant_share + 2.8 * high_share + 1e-9);
    let zcr_brightness = (mean_zcr / 2800.0).clamp(0.0, 1.0);
    let brightness = (0.68 * energy_brightness + 0.32 * zcr_brightness).clamp(0.03, 0.97) as f32;

    // 3. Tonal/envelope stability (1.0 = smooth harmonic/ambient, 0.0 = turbulent/aggressive)
    let flux_mean = flux.iter().sum::<f32>() / flux.len().max(1) as f32;
    let flux_std = (flux
        .iter()
        .map(|&v| (v - flux_mean) * (v - flux_mean))
        .sum::<f32>()
        / flux.len().max(1) as f32)
        .sqrt();
    let turbulence =
        0.55 * (flux_std / 0.55).clamp(0.0, 1.0) + 0.45 * (zcr_std as f32 / 1400.0).clamp(0.0, 1.0);
    let tonal_stability = (1.0 - turbulence).clamp(0.05, 0.98);

    // 4. Acoustic Vocal Likelihood (0..=1):
    //    (a) Formant-band dominance (220-3400 Hz)
    //    (b) 3-7 Hz syllabic amplitude modulation in the formant band (speech/singing articulation)
    //    (c) Unvoiced consonant sibilance -> voiced vowel formant alternation
    //    (d) Stereo center-channel bulge in formant band vs outer bands
    let formant_score = ((formant_share - 0.18) / 0.48).clamp(0.0, 1.0);

    // 20ms (2-hop) log formant envelope -> 3-7 Hz bandpass (diff of 3-step and 12-step moving averages at 50 Hz)
    let mut log_formant = Vec::with_capacity(hops.len() / 2);
    for pair in hops.chunks_exact(2) {
        let f_avg = 0.5 * (pair[0].formant_rms + pair[1].formant_rms);
        log_formant.push((f_avg.max(1e-5)).ln());
    }
    let syllabic_score = if log_formant.len() >= 25 {
        let mut pf = Vec::with_capacity(log_formant.len() + 1);
        pf.push(0.0f64);
        for &v in &log_formant {
            pf.push(pf.last().copied().unwrap_or(0.0) + v as f64);
        }
        let mut bp_sq = 0.0f64;
        let mut env_sq = 0.0f64;
        let global_mean = pf[log_formant.len()] / log_formant.len() as f64;
        for i in 0..log_formant.len() {
            let s_fast = i.saturating_sub(1);
            let e_fast = (i + 2).min(log_formant.len());
            let m_fast = (pf[e_fast] - pf[s_fast]) / (e_fast - s_fast) as f64;

            let s_slow = i.saturating_sub(6);
            let e_slow = (i + 7).min(log_formant.len());
            let m_slow = (pf[e_slow] - pf[s_slow]) / (e_slow - s_slow) as f64;

            let bp = m_fast - m_slow;
            bp_sq += bp * bp;
            let dv = log_formant[i] as f64 - global_mean;
            env_sq += dv * dv;
        }
        let bp_rms = (bp_sq / log_formant.len() as f64).sqrt();
        let env_rms = (env_sq / log_formant.len() as f64).sqrt();
        // True syllabic articulation produces substantial 3-7 Hz modulation (~0.22..0.90 log units)
        let abs_mod = ((bp_rms - 0.08) / 0.42).clamp(0.0, 1.0);
        let rel_mod = if env_rms > 0.05 {
            ((bp_rms / env_rms - 0.18) / 0.45).clamp(0.0, 1.0)
        } else {
            0.0
        };
        0.65 * abs_mod + 0.35 * rel_mod
    } else {
        0.25
    };

    // Consonant sibilance -> vowel formant alternation within 80ms (8 hops) without simultaneous bass drum hit
    let mut cv_transitions = 0usize;
    let mut last_sibilant_idx: Option<usize> = None;
    let mut last_vowel_idx: Option<usize> = None;
    for (i, h) in hops.iter().enumerate() {
        if h.full_rms < active_gate * 0.75 {
            continue;
        }
        let is_sibilant = h.zcr_hz > 2500.0
            && h.high_rms > h.formant_rms * 0.45
            && h.low_rms < mean_low * 1.35;
        let is_voiced_vowel = h.zcr_hz > 180.0
            && h.zcr_hz < 1850.0
            && h.formant_rms > h.low_rms * 0.85
            && h.formant_rms > h.high_rms * 1.8
            && h.formant_rms > mean_formant * 0.65;

        if is_sibilant {
            if let Some(vi) = last_vowel_idx
                && i.saturating_sub(vi) <= 8
            {
                cv_transitions += 1;
                last_vowel_idx = None;
            }
            last_sibilant_idx = Some(i);
        } else if is_voiced_vowel {
            if let Some(si) = last_sibilant_idx
                && i.saturating_sub(si) <= 8
            {
                cv_transitions += 1;
                last_sibilant_idx = None;
            }
            last_vowel_idx = Some(i);
        }
    }
    let active_sec = (active_count as f64 / env_rate as f64).max(0.5);
    let cv_per_sec = cv_transitions as f64 / active_sec;
    let sibilance_score = (cv_per_sec / 1.4).clamp(0.0, 1.0);

    let raw_vocal = if has_stereo && (sum_side_formant_e + sum_side_outer_e) > 1e-10 {
        let outer_mid_e = sum_low_e + sum_high_e;
        let mid_ratio_formant = sum_formant_e / (sum_formant_e + sum_side_formant_e + 1e-12);
        let mid_ratio_outer = outer_mid_e / (outer_mid_e + sum_side_outer_e + 1e-12);
        let bulge = (mid_ratio_formant - mid_ratio_outer).max(-0.20);
        let stereo_center_score = (0.55 * ((mid_ratio_formant - 0.55) / 0.40).clamp(0.0, 1.0)
            + 0.45 * ((bulge + 0.02) / 0.18).clamp(0.0, 1.0))
        .clamp(0.0, 1.0);

        0.24 * formant_score
            + 0.30 * syllabic_score
            + 0.24 * sibilance_score
            + 0.22 * stereo_center_score
    } else {
        0.30 * formant_score + 0.38 * syllabic_score + 0.32 * sibilance_score
    };

    let vocal_likelihood = ((raw_vocal.clamp(0.02, 0.97) * 100.0).round() / 100.0) as f32;
    let rounded_brightness = (brightness * 100.0).round() / 100.0;
    let rounded_onset = (onset_rate_hz * 100.0).round() / 100.0;
    let rounded_stability = (tonal_stability * 100.0).round() / 100.0;

    (
        bpm,
        bpm_conf,
        Some(vocal_likelihood),
        Some(rounded_brightness),
        Some(rounded_onset),
        Some(rounded_stability),
    )
}

/// Estimates ReplayGain 2.0 track gain in dB referenced to `-18.0 dBFS` RMS.
pub fn estimate_track_replaygain_db(mono_samples: &[f32]) -> Option<f32> {
    if mono_samples.is_empty() {
        return None;
    }
    let sum_sq: f64 = mono_samples.iter().map(|&s| (s as f64) * (s as f64)).sum();
    let rms = (sum_sq / mono_samples.len() as f64).sqrt();
    if rms <= 1e-8 {
        return None;
    }
    let dbfs = 20.0 * rms.log10();
    let gain = (-18.0 - dbfs).clamp(-24.0, 24.0);
    Some(((gain * 100.0).round() / 100.0) as f32)
}

#[inline]
fn process_pcm_chunk(
    interleaved: &[f32],
    start_frame: usize,
    chunk_frames: usize,
    ch_count: usize,
    peak_linear: &mut f32,
    acc: &mut StreamingFeatureAccumulator,
) -> f64 {
    let mut sum_sq = 0.0f64;
    match ch_count {
        1 => {
            let mut pk = *peak_linear;
            for &raw_s in &interleaved[start_frame..start_frame + chunk_frames] {
                let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                let a = s.abs();
                if a > pk {
                    pk = a;
                }
                let sd = s as f64;
                sum_sq += sd * sd;
                acc.push_frame(s, 0.0, false);
            }
            *peak_linear = pk;
        }
        2 => {
            let mut pk = *peak_linear;
            let start = start_frame * 2;
            let end = start + chunk_frames * 2;
            for pair in interleaved[start..end].chunks_exact(2) {
                let s0 = if pair[0].is_finite() { pair[0] } else { 0.0 };
                let s1 = if pair[1].is_finite() { pair[1] } else { 0.0 };
                let a0 = s0.abs();
                let a1 = s1.abs();
                if a0 > pk {
                    pk = a0;
                }
                if a1 > pk {
                    pk = a1;
                }
                let mono = (s0 + s1) * 0.5;
                let side = (s0 - s1) * 0.5;
                let md = mono as f64;
                sum_sq += md * md;
                acc.push_frame(mono, side, true);
            }
            *peak_linear = pk;
        }
        _ => {
            let mut pk = *peak_linear;
            let inv_ch = 1.0 / (ch_count as f32);
            let start = start_frame * ch_count;
            let end = start + chunk_frames * ch_count;
            for frame in interleaved[start..end].chunks_exact(ch_count) {
                let mut ch_sum = 0.0f32;
                for &raw_s in frame {
                    let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                    let a = s.abs();
                    if a > pk {
                        pk = a;
                    }
                    ch_sum += s;
                }
                let f0 = if frame[0].is_finite() { frame[0] } else { 0.0 };
                let f1 = if frame[1].is_finite() { frame[1] } else { 0.0 };
                let mono = ch_sum * inv_ch;
                let side = (f0 - f1) * 0.5;
                let md = mono as f64;
                sum_sq += md * md;
                acc.push_frame(mono, side, true);
            }
            *peak_linear = pk;
        }
    }
    sum_sq
}

/// Streams and decodes any Symphonia-supported audio file in one pass to extract duration,
/// 150-point RMS waveform, multi-band BPM + clarity, K-weighted gated LUFS/LRA, and vocal/timbre features.
pub fn analyze_audio_file(path: &Path) -> Result<AudioAnalysisResult, AudioAnalysisError> {
    let file_meta_len = std::fs::metadata(path).map(|m| m.len()).unwrap_or(0);
    let file = File::open(path)?;
    let mss = MediaSourceStream::new(Box::new(file), Default::default());

    let mut hint = Hint::new();
    if let Some(ext) = path.extension().and_then(|e| e.to_str()) {
        hint.with_extension(ext);
    }

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| AudioAnalysisError::Decode(e.to_string()))?;

    let mut format = probed.format;
    let track = format
        .default_track()
        .ok_or(AudioAnalysisError::NoAudioTrack)?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    let sample_rate_hz = codec_params.sample_rate.filter(|&sr| sr > 0).unwrap_or(44100);
    let bit_depth = codec_params.bits_per_sample;
    let total_frames_hint = codec_params.n_frames;
    let codec_name = format!("{:?}", codec_params.codec);

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| AudioAnalysisError::Decode(e.to_string()))?;

    let mut sample_buf: Option<SampleBuffer<f32>> = None;
    let mut peak_linear = 0.0f32;
    let mut total_frames: u64 = 0;

    let mut feature_acc = StreamingFeatureAccumulator::new(sample_rate_hz, total_frames_hint);
    let env_rate = sample_rate_hz as f32 / feature_acc.hop_frames as f32;

    // Keep per-block RMS history (~20ms blocks) that re-bins cleanly to 150 points.
    let block_frames = (sample_rate_hz as usize / 50).max(256);
    let mut block_rms_sq: Vec<f64> = Vec::with_capacity(
        total_frames_hint
            .map(|n| (n / block_frames as u64).clamp(150, 131_072) as usize)
            .unwrap_or(4096),
    );
    let mut cur_block_sum_sq = 0.0f64;
    let mut cur_block_count = 0usize;
    let mut global_sum_sq = 0.0f64;

    loop {
        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref err))
                if err.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(SymphoniaError::ResetRequired) => break,
            Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
        };

        if packet.track_id() != track_id {
            continue;
        }

        let decoded = match decoder.decode(&packet) {
            Ok(d) => d,
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
        };

        let spec = *decoded.spec();
        let ch_count = spec.channels.count().max(1);
        let frames = decoded.frames();
        if frames == 0 {
            continue;
        }

        let buf = sample_buf
            .get_or_insert_with(|| SampleBuffer::<f32>::new(decoded.capacity() as u64, spec));
        if buf.capacity() < frames * ch_count {
            *buf = SampleBuffer::<f32>::new(decoded.capacity() as u64, spec);
        }
        buf.copy_interleaved_ref(decoded);
        let interleaved = buf.samples();

        let mut frame_pos = 0usize;
        while frame_pos < frames {
            let block_rem = block_frames - cur_block_count;
            let chunk_frames = (frames - frame_pos).min(block_rem);
            let chunk_sq = process_pcm_chunk(
                interleaved,
                frame_pos,
                chunk_frames,
                ch_count,
                &mut peak_linear,
                &mut feature_acc,
            );

            global_sum_sq += chunk_sq;
            cur_block_sum_sq += chunk_sq;
            cur_block_count += chunk_frames;
            if cur_block_count == block_frames {
                block_rms_sq.push(cur_block_sum_sq / (block_frames as f64));
                cur_block_sum_sq = 0.0;
                cur_block_count = 0;
            }

            frame_pos += chunk_frames;
        }
        total_frames += frames as u64;
    }

    if cur_block_count > 0 {
        block_rms_sq.push(cur_block_sum_sq / cur_block_count as f64);
    }

    let mut rms_150 = [0.0f32; ENVELOPE_POINTS];
    if !block_rms_sq.is_empty() {
        let n = block_rms_sq.len();
        for (i, slot) in rms_150.iter_mut().enumerate() {
            let s = ((i as u64 * n as u64) / ENVELOPE_POINTS as u64) as usize;
            let e = (((i + 1) as u64 * n as u64) / ENVELOPE_POINTS as u64)
                .max(s as u64 + 1)
                .min(n as u64) as usize;
            let avg_sq: f64 = block_rms_sq[s..e].iter().sum::<f64>() / (e - s) as f64;
            *slot = avg_sq.sqrt() as f32;
        }
    }
    let waveform = normalize_rms_buckets(&rms_150);

    let duration_ms = if total_frames > 0 {
        total_frames * 1000 / sample_rate_hz as u64
    } else if let Some(n_frames) = total_frames_hint {
        n_frames * 1000 / sample_rate_hz as u64
    } else {
        0
    };

    let bitrate_kbps = (file_meta_len * 8)
        .checked_div(duration_ms)
        .map(|v| v as u32);

    let (gated_lufs, short_term_p95_lufs, dynamic_range_db) = feature_acc.finalize_loudness();

    let (
        estimated_bpm,
        bpm_confidence,
        vocal_likelihood,
        spectral_brightness,
        onset_rate_hz,
        tonal_stability,
    ) = if total_frames >= sample_rate_hz as u64 * 3 {
        analyze_hop_features(&feature_acc.hops, env_rate, feature_acc.has_stereo)
    } else {
        (None, None, None, None, None, None)
    };
    let tempo_bucket = estimated_bpm
        .filter(|_| bpm_confidence.unwrap_or(0.0) >= 0.22)
        .and_then(bpm_to_tempo_bucket);
    let filtered_bpm = estimated_bpm.filter(|_| bpm_confidence.unwrap_or(0.0) >= 0.22);

    let replaygain_track_db = if let Some(lufs) = gated_lufs {
        let gain = (-18.0 - lufs).clamp(-24.0, 24.0);
        Some(((gain * 100.0).round() / 100.0) as f32)
    } else if total_frames > 0 {
        let rms = (global_sum_sq / total_frames as f64).sqrt();
        if rms > 1e-8 {
            let dbfs = 20.0 * rms.log10();
            let gain = (-18.0 - dbfs).clamp(-24.0, 24.0);
            Some(((gain * 100.0).round() / 100.0) as f32)
        } else {
            None
        }
    } else {
        None
    };

    Ok(AudioAnalysisResult {
        codec: codec_name,
        duration_ms,
        sample_rate_hz,
        bit_depth,
        bitrate_kbps,
        waveform_150: waveform.to_vec(),
        estimated_bpm: filtered_bpm,
        tempo_bucket,
        replaygain_track_db,
        peak_linear,
        bpm_confidence,
        gated_lufs,
        short_term_p95_lufs,
        dynamic_range_db,
        vocal_likelihood,
        spectral_brightness,
        onset_rate_hz,
        tonal_stability,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn write_pcm16_wav(path: &Path, sample_rate: u32, channels: u16, interleaved: &[f32]) {
        let mut f = File::create(path).unwrap();
        let data_bytes = (interleaved.len() * 2) as u32;
        let block_align = channels * 2;
        let byte_rate = sample_rate * block_align as u32;
        f.write_all(b"RIFF").unwrap();
        f.write_all(&(36 + data_bytes).to_le_bytes()).unwrap();
        f.write_all(b"WAVEfmt ").unwrap();
        f.write_all(&16u32.to_le_bytes()).unwrap();
        f.write_all(&1u16.to_le_bytes()).unwrap(); // PCM
        f.write_all(&channels.to_le_bytes()).unwrap();
        f.write_all(&sample_rate.to_le_bytes()).unwrap();
        f.write_all(&byte_rate.to_le_bytes()).unwrap();
        f.write_all(&block_align.to_le_bytes()).unwrap();
        f.write_all(&16u16.to_le_bytes()).unwrap();
        f.write_all(b"data").unwrap();
        f.write_all(&data_bytes.to_le_bytes()).unwrap();
        for &sample in interleaved {
            let i16_val = (sample * 32767.0).clamp(-32768.0, 32767.0) as i16;
            f.write_all(&i16_val.to_le_bytes()).unwrap();
        }
    }

    #[test]
    fn extracts_150_point_envelope_and_estimates_120_bpm_from_synthetic_wav() {
        let sample_rate = 44_100u32;
        let duration_secs = 12u32;
        let total_samples = (sample_rate * duration_secs) as usize;
        let beat_interval = (sample_rate / 2) as usize; // 120 BPM = 2 beats/sec

        let mut mono = vec![0.0f32; total_samples];
        for (i, s) in mono.iter_mut().enumerate() {
            let pos_in_beat = i % beat_interval;
            if pos_in_beat < 1200 {
                let env = (-(pos_in_beat as f32) / 300.0).exp();
                let tone =
                    (2.0 * std::f32::consts::PI * 440.0 * i as f32 / sample_rate as f32).sin();
                *s = 0.7 * env * tone;
            }
        }

        let bpm = estimate_bpm(&mono, sample_rate).expect("should detect BPM");
        assert!((bpm - 120.0).abs() <= 2.5, "expected ~120 BPM, got {bpm}");

        let env = extract_150_rms_envelope(&mono);
        assert_eq!(env.len(), 150);
        assert!(env.iter().any(|&v| v > 200));

        let rg = estimate_track_replaygain_db(&mono).expect("should estimate ReplayGain");
        assert!(rg.is_finite());

        let tmp = std::env::temp_dir().join("tw_test_120bpm.wav");
        write_pcm16_wav(&tmp, sample_rate, 1, &mono);

        let res = analyze_audio_file(&tmp).expect("Symphonia WAV analysis succeeded");
        let _ = std::fs::remove_file(&tmp);

        assert_eq!(res.sample_rate_hz, 44100);
        assert_eq!(res.waveform_150.len(), 150);
        assert!(res.duration_ms >= 11_900 && res.duration_ms <= 12_100);
        let decoded_bpm = res.estimated_bpm.expect("decoded BPM present");
        assert!((decoded_bpm - 120.0).abs() <= 2.5, "got {decoded_bpm}");
        assert_eq!(res.tempo_bucket, Some(TempoBucket::Fast));
        assert!(res.bpm_confidence.unwrap_or(0.0) >= 0.75);
    }

    #[test]
    fn preserves_very_slow_52_bpm_and_very_fast_168_bpm_and_low_confidence_on_ambient_drone() {
        let sr = 44_100u32;
        let total = (sr * 14) as usize;

        // 1) 52 BPM Largo pulse (1.1538s interval) -> must NOT double to 104 BPM
        let largo_interval = ((60.0 / 52.0) * sr as f32).round() as usize;
        let mut largo = vec![0.0f32; total];
        for (i, s) in largo.iter_mut().enumerate() {
            let pos = i % largo_interval;
            if pos < 3600 {
                let env = (-(pos as f32) / 900.0).exp();
                let t = i as f32 / sr as f32;
                *s = 0.65 * env * (2.0 * std::f32::consts::PI * 196.0 * t).sin();
            }
        }
        let largo_bpm = estimate_bpm(&largo, sr).expect("should detect 52 BPM");
        assert!(
            (largo_bpm - 52.0).abs() <= 2.5,
            "expected ~52 BPM Very Slow, got {largo_bpm}"
        );
        assert_eq!(bpm_to_tempo_bucket(largo_bpm), Some(TempoBucket::VerySlow));

        // 2) 168 BPM Presto pulse -> must stay Very Fast
        let presto_interval = ((60.0 / 168.0) * sr as f32).round() as usize;
        let mut presto = vec![0.0f32; total];
        for (i, s) in presto.iter_mut().enumerate() {
            let pos = i % presto_interval;
            if pos < 1100 {
                let env = (-(pos as f32) / 220.0).exp();
                let t = i as f32 / sr as f32;
                *s = 0.7
                    * env
                    * (0.6 * (2.0 * std::f32::consts::PI * 110.0 * t).sin()
                        + 0.4 * (2.0 * std::f32::consts::PI * 2400.0 * t).sin());
            }
        }
        let presto_bpm = estimate_bpm(&presto, sr).expect("should detect 168 BPM");
        assert!(
            (presto_bpm - 168.0).abs() <= 3.5,
            "expected ~168 BPM Very Fast, got {presto_bpm}"
        );
        assert_eq!(bpm_to_tempo_bucket(presto_bpm), Some(TempoBucket::VeryFast));

        // 3) Beatless sustained ambient pad -> low BPM confidence & high tonal stability
        let tmp_pad = std::env::temp_dir().join("tw_test_ambient_pad.wav");
        let mut pad = vec![0.0f32; (sr * 10) as usize];
        for (i, s) in pad.iter_mut().enumerate() {
            let t = i as f32 / sr as f32;
            let swell = (std::f32::consts::PI * t / 10.0).sin();
            *s = 0.35
                * swell
                * (0.6 * (2.0 * std::f32::consts::PI * 220.0 * t).sin()
                    + 0.4 * (2.0 * std::f32::consts::PI * 330.0 * t).sin());
        }
        write_pcm16_wav(&tmp_pad, sr, 1, &pad);
        let pad_res = analyze_audio_file(&tmp_pad).unwrap();
        let _ = std::fs::remove_file(&tmp_pad);
        assert!(
            pad_res.bpm_confidence.unwrap_or(0.0) < 0.35,
            "expected low beat confidence for beatless pad, got {:?}",
            pad_res.bpm_confidence
        );
        assert!(pad_res.tonal_stability.unwrap_or(0.0) >= 0.70);
    }

    #[test]
    fn distinguishes_center_syllabic_vocal_from_wide_stereo_instrumental_and_gates_silence() {
        let sr = 44_100u32;
        let frames = (sr * 10) as usize;

        // A) Stereo vocal-like signal: 4.5 Hz syllabic formant bursts (700+1400 Hz) panned center
        //    with brief unvoiced sibilant lead-in (5.2 kHz) over wide stereo bass/high accompaniment.
        let mut vocal_stereo = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let t = i as f32 / sr as f32;
            let syl_phase = (t * 4.4).fract();
            let sibilant = if syl_phase < 0.12 {
                0.28 * ((2.0 * std::f32::consts::PI * 5100.0 * t).sin()
                    + 0.7 * (2.0 * std::f32::consts::PI * 6300.0 * t).cos())
            } else {
                0.0
            };
            let vowel_env = if (0.12..0.72).contains(&syl_phase) {
                ((syl_phase - 0.12) / 0.60 * std::f32::consts::PI).sin()
            } else {
                0.02
            };
            let vowel = vowel_env
                * (0.55 * (2.0 * std::f32::consts::PI * 620.0 * t).sin()
                    + 0.35 * (2.0 * std::f32::consts::PI * 1350.0 * t).sin());
            let center_vox = sibilant + 0.55 * vowel;
            let pad_l = 0.18 * (2.0 * std::f32::consts::PI * 130.0 * t).sin();
            let pad_r = 0.18 * (2.0 * std::f32::consts::PI * 131.5 * t).cos();
            vocal_stereo.push((center_vox + pad_l).clamp(-0.98, 0.98));
            vocal_stereo.push((center_vox + pad_r).clamp(-0.98, 0.98));
        }

        // B) Wide stereo instrumental chordal arpeggio (low+mid+high spread across L/R, no 4Hz speech/sibilance)
        let mut inst_stereo = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let t = i as f32 / sr as f32;
            let l = 0.35 * (2.0 * std::f32::consts::PI * 164.8 * t).sin()
                + 0.22 * (2.0 * std::f32::consts::PI * 659.2 * t).sin();
            let r = 0.35 * (2.0 * std::f32::consts::PI * 196.0 * t).cos()
                + 0.22 * (2.0 * std::f32::consts::PI * 987.8 * t).cos();
            inst_stereo.push(l);
            inst_stereo.push(r);
        }

        let tmp_vox = std::env::temp_dir().join("tw_test_vocal_stereo.wav");
        let tmp_inst = std::env::temp_dir().join("tw_test_inst_stereo.wav");
        write_pcm16_wav(&tmp_vox, sr, 2, &vocal_stereo);
        write_pcm16_wav(&tmp_inst, sr, 2, &inst_stereo);

        let res_vox = analyze_audio_file(&tmp_vox).unwrap();
        let res_inst = analyze_audio_file(&tmp_inst).unwrap();
        let _ = std::fs::remove_file(&tmp_vox);
        let _ = std::fs::remove_file(&tmp_inst);

        let p_vox = res_vox.vocal_likelihood.unwrap();
        let p_inst = res_inst.vocal_likelihood.unwrap();
        assert!(
            p_vox >= 0.62 && p_inst <= 0.28 && p_vox - p_inst >= 0.38,
            "expected strong vocal separation, got vocal={p_vox}, inst={p_inst}"
        );

        // C) Gated LUFS: 4s active tone + 8s trailing silence must match active loudness within 0.8 dB
        let mut padded_silence = vec![0.0f32; (sr * 12) as usize];
        let mut active_only = vec![0.0f32; (sr * 4) as usize];
        for i in 0..active_only.len() {
            let s = 0.5 * (2.0 * std::f32::consts::PI * 1000.0 * (i as f32 / sr as f32)).sin();
            active_only[i] = s;
            padded_silence[i] = s;
        }
        let tmp_act = std::env::temp_dir().join("tw_test_lufs_act.wav");
        let tmp_sil = std::env::temp_dir().join("tw_test_lufs_sil.wav");
        write_pcm16_wav(&tmp_act, sr, 1, &active_only);
        write_pcm16_wav(&tmp_sil, sr, 1, &padded_silence);
        let lufs_act = analyze_audio_file(&tmp_act).unwrap().gated_lufs.unwrap();
        let lufs_sil = analyze_audio_file(&tmp_sil).unwrap().gated_lufs.unwrap();
        let _ = std::fs::remove_file(&tmp_act);
        let _ = std::fs::remove_file(&tmp_sil);
        assert!(
            (lufs_act - lufs_sil).abs() <= 0.8,
            "BS.1770 gating should ignore trailing silence: active={lufs_act}, padded={lufs_sil}"
        );
    }
}

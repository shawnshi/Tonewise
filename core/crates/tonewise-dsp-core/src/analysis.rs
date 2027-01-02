use serde::{Deserialize, Serialize};
use std::f64::consts::PI;
use std::fs::File;
use std::path::Path;
use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::DecoderOptions;
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::{FormatOptions, SeekMode, SeekTo};
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use symphonia::core::units::Time;
use thiserror::Error;
use tonewise_metadata::{TempoBucket, bpm_to_tempo_bucket};

pub const ENVELOPE_POINTS: usize = 150;
pub const LOUDNESS_ANALYSIS_VERSION: u32 = 2;
const MAX_LOUDNESS_CHANNELS: usize = 8;
const TP_TAPS: usize = 12;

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
    /// ITU-R BS.1770-4 Stage 2 RLB high-pass with exact unnormalized numerator [1, -2, 1].
    fn bs1770_rlb_highpass(fs: f64, fc: f64, q: f64) -> Self {
        let f_clamped = fc.clamp(10.0, fs * 0.45);
        let k = (PI * f_clamped / fs).tan();
        let q_safe = q.max(0.1);
        let denom = 1.0 + k / q_safe + k * k;
        Self {
            b0: 1.0,
            b1: -2.0,
            b2: 1.0,
            a1: (2.0 * (k * k - 1.0)) / denom,
            a2: (1.0 - k / q_safe + k * k) / denom,
            z1: 0.0,
            z2: 0.0,
        }
    }

    /// ITU-R BS.1770-4 Stage 1 K-weighting head-acoustics high-shelf (Brecht De Man 2018).
    fn bs1770_high_shelf(fs: f64, fc: f64, q: f64, gain_db: f64) -> Self {
        let f_clamped = fc.clamp(100.0, fs * 0.45);
        let k = (PI * f_clamped / fs).tan();
        let q_safe = q.max(0.1);
        let vh = 10.0_f64.powf(gain_db / 20.0);
        let vb = vh.powf(0.4996667741545416);
        let a0 = 1.0 + k / q_safe + k * k;
        Self {
            b0: (vh + vb * k / q_safe + k * k) / a0,
            b1: 2.0 * (k * k - vh) / a0,
            b2: (vh - vb * k / q_safe + k * k) / a0,
            a1: 2.0 * (k * k - 1.0) / a0,
            a2: (1.0 - k / q_safe + k * k) / a0,
            z1: 0.0,
            z2: 0.0,
        }
    }

    /// 2nd-order Butterworth low-pass anti-aliasing filter for decimated fast analysis.
    fn butterworth_lowpass(fs: f64, fc: f64) -> Self {
        let f_clamped = fc.clamp(20.0, fs * 0.45);
        let k = (PI * f_clamped / fs).tan();
        let k2 = k * k;
        let sqrt2 = std::f64::consts::SQRT_2;
        let norm = 1.0 / (1.0 + sqrt2 * k + k2);
        Self {
            b0: k2 * norm,
            b1: 2.0 * k2 * norm,
            b2: k2 * norm,
            a1: 2.0 * (k2 - 1.0) * norm,
            a2: (1.0 - sqrt2 * k + k2) * norm,
            z1: 0.0,
            z2: 0.0,
        }
    }

    #[inline]
    fn reset(&mut self) {
        self.z1 = 0.0;
        self.z2 = 0.0;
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

fn bs1770_channel_weight(ch_count: usize, ch_idx: usize) -> f64 {
    match ch_count {
        1 | 2 | 3 => 1.0,
        4 => match ch_idx {
            0 | 1 => 1.0,
            _ => 1.41, // Quadraphonic / L R Ls Rs
        },
        5 => match ch_idx {
            0 | 1 | 2 => 1.0, // L R C
            _ => 1.41,        // Ls Rs
        },
        _ => match ch_idx {
            0..=2 => 1.0,  // L, R, C
            3 => 0.0,      // LFE excluded per ITU-R BS.1770-4
            4..=7 => 1.41, // Surround / rear / side channels (+1.5 dB weight per ITU-R BS.1770-4)
            _ => 1.0,
        },
    }
}

fn bessel_i0(x: f64) -> f64 {
    let mut sum = 1.0;
    let mut term = 1.0;
    let half_x = 0.5 * x;
    for k in 1..=24 {
        let ratio = half_x / (k as f64);
        term *= ratio * ratio;
        sum += term;
        if term < 1e-15 * sum {
            break;
        }
    }
    sum
}

fn true_peak_polyphase_table() -> &'static [[f64; TP_TAPS]; 3] {
    static TABLE: std::sync::OnceLock<[[f64; TP_TAPS]; 3]> = std::sync::OnceLock::new();
    TABLE.get_or_init(|| {
        let beta = 6.5;
        let half = (TP_TAPS / 2) as f64;
        let inv_i0 = 1.0 / bessel_i0(beta);
        let mut out = [[0.0f64; TP_TAPS]; 3];
        for (p, taps) in out.iter_mut().enumerate() {
            let mu = ((p + 1) as f64) * 0.25;
            let mut sum = 0.0;
            for (k, slot) in taps.iter_mut().enumerate() {
                let x = (k as f64 - (half - 1.0)) - mu;
                let sinc = if x.abs() < 1e-12 {
                    1.0
                } else {
                    (PI * x).sin() / (PI * x)
                };
                let norm = (x + half) / (TP_TAPS as f64) * 2.0 - 1.0;
                let arg = 1.0 - norm * norm;
                let win = if arg > 0.0 {
                    bessel_i0(beta * arg.sqrt()) * inv_i0
                } else {
                    0.0
                };
                let w = sinc * win;
                *slot = w;
                sum += w;
            }
            let inv_sum = if sum.abs() > 1e-12 { 1.0 / sum } else { 1.0 };
            for slot in taps.iter_mut() {
                *slot *= inv_sum;
            }
        }
        out
    })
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

    k_hp: [BiquadState; MAX_LOUDNESS_CHANNELS],
    k_hs: [BiquadState; MAX_LOUDNESS_CHANNELS],
    sub_block_frames: usize, // 100 ms sub-block for 400ms/75%-overlap & 3000ms short-term
    cur_sub_count: usize,
    cur_sub_ch_sq: [f64; MAX_LOUDNESS_CHANNELS],
    last_ch_count: usize,
    sub_blocks_weighted_z: Vec<f64>,
    tp_hist: [[f64; TP_TAPS]; MAX_LOUDNESS_CHANNELS],
    tp_pos: usize,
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
        let sub_block_frames = (sr as usize / 10).max(256); // 100 ms step
        let est_sub_blocks = total_frames_hint
            .map(|n| (n / sub_block_frames as u64).clamp(16, 131_072) as usize)
            .unwrap_or(3_000);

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
            k_hp: [BiquadState::bs1770_rlb_highpass(fs_filter, 38.13547087602444, 0.5003270373238773);
                MAX_LOUDNESS_CHANNELS],
            k_hs: [BiquadState::bs1770_high_shelf(fs_filter, 1681.974450955533, 0.7071752369554196, 3.999843853973347);
                MAX_LOUDNESS_CHANNELS],
            sub_block_frames,
            cur_sub_count: 0,
            cur_sub_ch_sq: [0.0; MAX_LOUDNESS_CHANNELS],
            last_ch_count: 1,
            sub_blocks_weighted_z: Vec::with_capacity(est_sub_blocks),
            tp_hist: [[0.0; TP_TAPS]; MAX_LOUDNESS_CHANNELS],
            tp_pos: 0,
        }
    }

    fn reset_sample_rate(&mut self, new_sr: u32) {
        let sr = new_sr.max(1);
        if sr == self.sample_rate_hz {
            return;
        }
        let fs_raw = sr as f64;
        let fs_filter = fs_raw.max(8_000.0);
        self.sample_rate_hz = sr;
        self.hop_frames = (sr as usize / 100).max(1);
        self.a_low = (1.0 - (-2.0 * PI * (220.0_f64).min(fs_raw * 0.45) / fs_raw).exp()) as f32;
        self.a_mid = (1.0 - (-2.0 * PI * (3400.0_f64).min(fs_raw * 0.45) / fs_raw).exp()) as f32;
        self.sub_block_frames = (sr as usize / 10).max(256);
        self.k_hp = [BiquadState::bs1770_rlb_highpass(fs_filter, 38.13547087602444, 0.5003270373238773);
            MAX_LOUDNESS_CHANNELS];
        self.k_hs = [BiquadState::bs1770_high_shelf(fs_filter, 1681.974450955533, 0.7071752369554196, 3.999843853973347);
            MAX_LOUDNESS_CHANNELS];
    }

    fn reset_filter_states(&mut self) {
        self.lp_low = 0.0;
        self.lp_mid = 0.0;
        self.side_lp_low = 0.0;
        self.side_lp_mid = 0.0;
        self.prev_sign_pos = false;
        for c in 0..MAX_LOUDNESS_CHANNELS {
            self.k_hp[c].reset();
            self.k_hs[c].reset();
        }
    }

    #[inline]
    fn update_true_peak(&mut self, frame: &[f32], peak_linear: &mut f32) {
        let active_ch = frame.len().min(MAX_LOUDNESS_CHANNELS);
        let mut pk = *peak_linear as f64;
        let pos = self.tp_pos;
        let mut phases: Option<&'static [[f64; TP_TAPS]; 3]> = None;
        for (c, &raw_s) in frame.iter().take(active_ch).enumerate() {
            let s = if raw_s.is_finite() { raw_s as f64 } else { 0.0 };
            self.tp_hist[c][pos] = s;
            let abs_s = s.abs();
            if abs_s > pk {
                pk = abs_s;
            }
            // Check FIR center taps (not only newest sample) so delayed fs/4 and shifted impulses
            // never bypass 4x inter-sample peak interpolation.
            let hist = &self.tp_hist[c];
            let c0 = hist[(pos + 5) % TP_TAPS].abs();
            let c1 = hist[(pos + 6) % TP_TAPS].abs();
            let c2 = hist[(pos + 7) % TP_TAPS].abs();
            let c3 = hist[(pos + 8) % TP_TAPS].abs();
            let center_max = c0.max(c1).max(c2).max(c3);
            if center_max >= 0.35 || abs_s >= 0.35 {
                let table = *phases.get_or_insert_with(true_peak_polyphase_table);
                for taps in table {
                    let mut acc = 0.0f64;
                    let mut idx = (pos + 1) % TP_TAPS;
                    for &tap in taps {
                        acc += hist[idx] * tap;
                        idx += 1;
                        if idx == TP_TAPS {
                            idx = 0;
                        }
                    }
                    let a = acc.abs();
                    if a > pk {
                        pk = a;
                    }
                }
            }
        }
        self.tp_pos = pos + 1;
        if self.tp_pos >= TP_TAPS {
            self.tp_pos = 0;
        }
        *peak_linear = pk as f32;
    }

    #[inline]
    fn push_frame_channels(&mut self, channels: &[f32], mono: f32, side: f32, is_stereo: bool) {
        if is_stereo {
            self.has_stereo = true;
        }
        let ch_count = channels.len().clamp(1, MAX_LOUDNESS_CHANNELS);
        self.last_ch_count = ch_count;

        // 1. ITU-R BS.1770-4 per-channel K-weighted loudness accumulation (100 ms sub-blocks)
        for c in 0..ch_count {
            let s = if channels[c].is_finite() {
                channels[c] as f64
            } else {
                0.0
            };
            let kw = self.k_hs[c].process(self.k_hp[c].process(s));
            self.cur_sub_ch_sq[c] += kw * kw;
        }
        self.cur_sub_count += 1;
        if self.cur_sub_count == self.sub_block_frames {
            let inv = 1.0 / self.sub_block_frames as f64;
            let mut weighted_sum = 0.0f64;
            for c in 0..ch_count {
                let g = bs1770_channel_weight(ch_count, c);
                weighted_sum += g * (self.cur_sub_ch_sq[c] * inv);
                self.cur_sub_ch_sq[c] = 0.0;
            }
            self.sub_blocks_weighted_z.push(weighted_sum);
            self.cur_sub_count = 0;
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
        if self.sub_blocks_weighted_z.is_empty() && self.cur_sub_count >= self.sub_block_frames / 2 {
            let inv = 1.0 / self.cur_sub_count as f64;
            let mut weighted_sum = 0.0f64;
            for c in 0..self.last_ch_count {
                let g = bs1770_channel_weight(self.last_ch_count, c);
                weighted_sum += g * (self.cur_sub_ch_sq[c] * inv);
                self.cur_sub_ch_sq[c] = 0.0;
            }
            self.sub_blocks_weighted_z.push(weighted_sum);
            self.cur_sub_count = 0;
        }
        if self.sub_blocks_weighted_z.is_empty() {
            return (None, None, None);
        }

        // BS.1770-4: 400 ms gating blocks with 75% overlap (4 x 100 ms sub-blocks, 100 ms hop)
        let blocks_400ms: Vec<f64> = if self.sub_blocks_weighted_z.len() >= 4 {
            self.sub_blocks_weighted_z
                .windows(4)
                .map(|w| 0.25 * (w[0] + w[1] + w[2] + w[3]))
                .collect()
        } else {
            let mean_z = self.sub_blocks_weighted_z.iter().sum::<f64>()
                / self.sub_blocks_weighted_z.len() as f64;
            vec![mean_z]
        };

        // BS.1770-4 Stage 1: -70 LUFS absolute gate
        let abs_gate_z = 10.0_f64.powf((-70.0 + 0.691) / 10.0);
        let active_z: Vec<f64> = blocks_400ms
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
        let gated_lufs = ((-0.691 + 10.0 * mean_gated.log10()).clamp(-70.0, 12.0) * 100.0).round()
            as f32
            / 100.0;

        // EBU Tech 3342 LRA & Short-Term P95: 3000 ms sliding windows (30 x 100 ms sub-blocks), -20 LU relative gate
        let st_blocks: Vec<f64> = if self.sub_blocks_weighted_z.len() >= 30 {
            let mut v = Vec::with_capacity(self.sub_blocks_weighted_z.len() - 29);
            let mut sum: f64 = self.sub_blocks_weighted_z[..30].iter().sum();
            v.push(sum / 30.0);
            for i in 30..self.sub_blocks_weighted_z.len() {
                sum += self.sub_blocks_weighted_z[i] - self.sub_blocks_weighted_z[i - 30];
                v.push(sum.max(0.0) / 30.0);
            }
            v
        } else {
            blocks_400ms
        };
        let st_active: Vec<f64> = st_blocks
            .into_iter()
            .filter(|&z| z > abs_gate_z)
            .collect();
        let st_mean = if st_active.is_empty() {
            mean_abs
        } else {
            st_active.iter().sum::<f64>() / st_active.len() as f64
        };
        let rel_gate_20 = st_mean * 0.01;
        let mut lra_db: Vec<f64> = st_active
            .into_iter()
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
            (p95.clamp(-70.0, 12.0) * 100.0).round() as f32 / 100.0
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
        acc.push_frame_channels(&[s], s, 0.0, false);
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
    let flux = build_windowed_onset_flux(hops, &[], mean_low, mean_formant, mean_high);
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

/// Estimates ReplayGain 2.0 track gain in dB using ITU-R BS.1770 K-weighted loudness (`-18.0 LUFS` target).
pub fn estimate_track_replaygain_db(mono_samples: &[f32]) -> Option<f32> {
    estimate_track_replaygain_db_with_sr(mono_samples, 44_100)
}

/// Estimates ReplayGain 2.0 track gain in dB at an explicit sample rate using ITU-R BS.1770-4 K-weighting.
pub fn estimate_track_replaygain_db_with_sr(mono_samples: &[f32], sample_rate_hz: u32) -> Option<f32> {
    if mono_samples.is_empty() {
        return None;
    }
    let mut acc = StreamingFeatureAccumulator::new(sample_rate_hz.max(8_000), Some(mono_samples.len() as u64));
    for &raw_s in mono_samples {
        let s = if raw_s.is_finite() { raw_s } else { 0.0 };
        acc.push_frame_channels(&[s], s, 0.0, false);
    }
    if let (Some(lufs), _, _) = acc.finalize_loudness() {
        let gain = (-18.0 - lufs).clamp(-24.0, 24.0);
        return Some(((gain * 100.0).round() / 100.0) as f32);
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
            for &raw_s in &interleaved[start_frame..start_frame + chunk_frames] {
                let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                let sd = s as f64;
                sum_sq += sd * sd;
                acc.update_true_peak(&[s], peak_linear);
                acc.push_frame_channels(&[s], s, 0.0, false);
            }
        }
        2 => {
            let start = start_frame * 2;
            let end = start + chunk_frames * 2;
            for pair in interleaved[start..end].chunks_exact(2) {
                let s0 = if pair[0].is_finite() { pair[0] } else { 0.0 };
                let s1 = if pair[1].is_finite() { pair[1] } else { 0.0 };
                let mono = (s0 + s1) * 0.5;
                let side = (s0 - s1) * 0.5;
                let md = mono as f64;
                sum_sq += md * md;
                acc.update_true_peak(&[s0, s1], peak_linear);
                acc.push_frame_channels(&[s0, s1], mono, side, true);
            }
        }
        _ => {
            let inv_ch = 1.0 / (ch_count as f32);
            let start = start_frame * ch_count;
            let end = start + chunk_frames * ch_count;
            for frame in interleaved[start..end].chunks_exact(ch_count) {
                let mut ch_sum = 0.0f32;
                for &raw_s in frame {
                    let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                    ch_sum += s;
                }
                let f0 = if frame[0].is_finite() { frame[0] } else { 0.0 };
                let f1 = if frame[1].is_finite() { frame[1] } else { 0.0 };
                let mono = ch_sum * inv_ch;
                let side = (f0 - f1) * 0.5;
                let md = mono as f64;
                sum_sq += md * md;
                acc.update_true_peak(frame, peak_linear);
                acc.push_frame_channels(frame, mono, side, true);
            }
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

    let fmt_opts = FormatOptions {
        enable_gapless: true,
        ..Default::default()
    };
    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &fmt_opts,
            &MetadataOptions::default(),
        )
        .map_err(|e| AudioAnalysisError::Decode(e.to_string()))?;

    let mut format = probed.format;
    let track = format
        .default_track()
        .ok_or(AudioAnalysisError::NoAudioTrack)?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    let mut sample_rate_hz = codec_params.sample_rate.filter(|&sr| sr > 0).unwrap_or(44100);
    let has_header_sr = codec_params.sample_rate.is_some_and(|sr| sr > 0);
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
    let mut env_rate = sample_rate_hz as f32 / feature_acc.hop_frames as f32;

    // Keep per-block RMS history (~20ms blocks) that re-bins cleanly to 150 points.
    let mut block_frames = (sample_rate_hz as usize / 50).max(256);
    let mut block_rms_sq: Vec<f64> = Vec::with_capacity(
        total_frames_hint
            .map(|n| (n / block_frames as u64).clamp(150, 131_072) as usize)
            .unwrap_or(4096),
    );
    let mut cur_block_sum_sq = 0.0f64;
    let mut cur_block_count = 0usize;
    let mut global_sum_sq = 0.0f64;
    let mut seen_first_packet = false;
    let mut consecutive_decode_errors = 0usize;
    const MAX_CONSECUTIVE_DECODE_ERRORS: usize = 64;

    loop {
        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref err))
                if err.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(SymphoniaError::ResetRequired) => {
                consecutive_decode_errors += 1;
                if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                    break;
                }
                decoder.reset();
                continue;
            }
            Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
        };

        if packet.track_id() != track_id {
            continue;
        }

        let decoded = match decoder.decode(&packet) {
            Ok(d) => {
                consecutive_decode_errors = 0;
                d
            }
            Err(SymphoniaError::DecodeError(_)) => {
                consecutive_decode_errors += 1;
                if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                    break;
                }
                continue;
            }
            Err(SymphoniaError::ResetRequired) => {
                consecutive_decode_errors += 1;
                if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                    break;
                }
                decoder.reset();
                continue;
            }
            Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
        };

        let spec = *decoded.spec();
        if !seen_first_packet && !has_header_sr && spec.rate > 0 && spec.rate != sample_rate_hz {
            sample_rate_hz = spec.rate;
            feature_acc.reset_sample_rate(sample_rate_hz);
            env_rate = sample_rate_hz as f32 / feature_acc.hop_frames as f32;
            block_frames = (sample_rate_hz as usize / 50).max(256);
        }
        seen_first_packet = true;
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

fn build_windowed_onset_flux(
    hops: &[HopFeature],
    window_breaks: &[usize],
    mean_low: f32,
    mean_formant: f32,
    mean_high: f32,
) -> Vec<f32> {
    let mut flux = Vec::with_capacity(hops.len().saturating_sub(1));
    for (idx, w) in hops.windows(2).enumerate() {
        let next_idx = idx + 1;
        if window_breaks.contains(&next_idx) {
            flux.push(0.0);
        } else {
            let d_low = ((w[1].low_rms - w[0].low_rms).max(0.0)) / mean_low;
            let d_mid = ((w[1].formant_rms - w[0].formant_rms).max(0.0)) / mean_formant;
            let d_high = ((w[1].high_rms - w[0].high_rms).max(0.0)) / mean_high;
            flux.push(0.46 * d_low + 0.36 * d_mid + 0.18 * d_high);
        }
    }
    flux
}

fn analyze_hop_features_with_breaks(
    hops: &[HopFeature],
    window_breaks: &[usize],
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
    if window_breaks.is_empty() {
        return analyze_hop_features(hops, env_rate, has_stereo);
    }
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

    let flux = build_windowed_onset_flux(hops, window_breaks, mean_low, mean_formant, mean_high);
    let (bpm, bpm_conf, onset_rate_hz) = estimate_tempo_from_onset_flux(&flux, env_rate);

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

    let formant_score = ((formant_share - 0.18) / 0.48).clamp(0.0, 1.0);

    let mut log_formant = Vec::with_capacity(hops.len() / 2);
    for pair in hops.chunks_exact(2) {
        let f_avg = 0.5 * (pair[0].formant_rms + pair[1].formant_rms);
        log_formant.push((f_avg.max(1e-5)).ln());
    }
    let syllabic_score = if log_formant.len() >= 25 {
        let n = log_formant.len();
        let mut pref = Vec::with_capacity(n + 1);
        pref.push(0.0f32);
        for &v in &log_formant {
            pref.push(pref.last().copied().unwrap_or(0.0) + v);
        }
        let mut mod_sq = 0.0f64;
        for i in 0..n {
            let ma_fast = (pref[(i + 2).min(n)] - pref[i.saturating_sub(1)])
                / (((i + 2).min(n) - i.saturating_sub(1)) as f32);
            let ma_slow = (pref[(i + 6).min(n)] - pref[i.saturating_sub(6)])
                / (((i + 6).min(n) - i.saturating_sub(6)) as f32);
            let bp = (ma_fast - ma_slow) as f64;
            mod_sq += bp * bp;
        }
        let mod_rms = (mod_sq / n as f64).sqrt();
        ((mod_rms - 0.08) / 0.34).clamp(0.0, 1.0)
    } else {
        0.0
    };

    let mut sibilance_alternation = 0.0f64;
    if hops.len() >= 10 {
        let mut sib_hits = 0usize;
        for w in hops.windows(4) {
            let high_lead = w[0].high_rms / (w[0].formant_rms + 1e-4) > 0.48 && w[0].zcr_hz > 1500.0;
            let vowel_follow =
                w[2].formant_rms > w[0].formant_rms * 1.15 && w[2].high_rms < w[2].formant_rms * 0.45;
            if high_lead && vowel_follow {
                sib_hits += 1;
            }
        }
        let sib_rate_hz = (sib_hits as f64) / (hops.len() as f64 / env_rate as f64);
        sibilance_alternation = (sib_rate_hz / 1.8).clamp(0.0, 1.0);
    }

    let vocal_likelihood = if has_stereo && sum_side_outer_e + sum_side_formant_e > 1e-9 {
        let side_formant_ratio = sum_side_formant_e / (sum_formant_e + 1e-9);
        let side_outer_ratio = sum_side_outer_e / (sum_low_e + sum_high_e + 1e-9);
        let center_bulge = ((side_outer_ratio - side_formant_ratio + 0.12) / 0.42).clamp(0.0, 1.0);
        (0.32 * formant_score
            + 0.36 * syllabic_score
            + 0.16 * sibilance_alternation
            + 0.16 * center_bulge)
            .clamp(0.02, 0.98) as f32
    } else {
        (0.36 * formant_score + 0.44 * syllabic_score + 0.20 * sibilance_alternation)
            .clamp(0.02, 0.98) as f32
    };

    (
        bpm,
        bpm_conf,
        Some(vocal_likelihood),
        Some(brightness),
        Some(onset_rate_hz),
        Some(tonal_stability),
    )
}

#[inline]
fn process_pcm_chunk_5d_fast(
    interleaved: &[f32],
    start_frame: usize,
    chunk_frames: usize,
    ch_count: usize,
    stride: usize,
    aa_lp: &mut [BiquadState; MAX_LOUDNESS_CHANNELS],
    acc: &mut StreamingFeatureAccumulator,
) -> f64 {
    let mut sum_sq = 0.0f64;
    let step = stride.max(1);
    let use_aa = step > 1;
    let mut dec_buf = [0.0f32; MAX_LOUDNESS_CHANNELS];
    match ch_count {
        1 => {
            let slice = &interleaved[start_frame..start_frame + chunk_frames];
            if use_aa {
                let lp = &mut aa_lp[0];
                for (i, &raw_s) in slice.iter().enumerate() {
                    let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                    let filt = lp.process(s as f64) as f32;
                    if i % step == 0 {
                        let fd = filt as f64;
                        sum_sq += fd * fd;
                        acc.push_frame_channels(&[filt], filt, 0.0, false);
                    }
                }
            } else {
                for &raw_s in slice {
                    let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                    let sd = s as f64;
                    sum_sq += sd * sd;
                    acc.push_frame_channels(&[s], s, 0.0, false);
                }
            }
        }
        2 => {
            let start = start_frame * 2;
            let end = start + chunk_frames * 2;
            let slice = &interleaved[start..end];
            if use_aa {
                let mut f_idx = 0usize;
                for pair in slice.chunks_exact(2) {
                    let raw0 = if pair[0].is_finite() { pair[0] } else { 0.0 };
                    let raw1 = if pair[1].is_finite() { pair[1] } else { 0.0 };
                    let s0 = aa_lp[0].process(raw0 as f64) as f32;
                    let s1 = aa_lp[1].process(raw1 as f64) as f32;
                    if f_idx % step == 0 {
                        let mono = (s0 + s1) * 0.5;
                        let side = (s0 - s1) * 0.5;
                        let md = mono as f64;
                        sum_sq += md * md;
                        acc.push_frame_channels(&[s0, s1], mono, side, true);
                    }
                    f_idx += 1;
                }
            } else {
                for pair in slice.chunks_exact(2) {
                    let s0 = if pair[0].is_finite() { pair[0] } else { 0.0 };
                    let s1 = if pair[1].is_finite() { pair[1] } else { 0.0 };
                    let mono = (s0 + s1) * 0.5;
                    let side = (s0 - s1) * 0.5;
                    let md = mono as f64;
                    sum_sq += md * md;
                    acc.push_frame_channels(&[s0, s1], mono, side, true);
                }
            }
        }
        _ => {
            let inv_ch = 1.0 / (ch_count as f32);
            let start = start_frame * ch_count;
            let end = start + chunk_frames * ch_count;
            let slice = &interleaved[start..end];
            let active_aa = ch_count.min(MAX_LOUDNESS_CHANNELS);
            if use_aa {
                let mut f_idx = 0usize;
                for frame in slice.chunks_exact(ch_count) {
                    for c in 0..active_aa {
                        let raw_s = if frame[c].is_finite() { frame[c] } else { 0.0 };
                        dec_buf[c] = aa_lp[c].process(raw_s as f64) as f32;
                    }
                    if f_idx % step == 0 {
                        let mut ch_sum = 0.0f32;
                        for &s in &dec_buf[..active_aa] {
                            ch_sum += s;
                        }
                        let mono = ch_sum * inv_ch;
                        let side = (dec_buf[0] - dec_buf[1]) * 0.5;
                        let md = mono as f64;
                        sum_sq += md * md;
                        acc.push_frame_channels(&dec_buf[..active_aa], mono, side, true);
                    }
                    f_idx += 1;
                }
            } else {
                let mut idx = 0usize;
                while idx + ch_count <= slice.len() {
                    let frame = &slice[idx..idx + ch_count];
                    let mut ch_sum = 0.0f32;
                    for &raw_s in frame {
                        let s = if raw_s.is_finite() { raw_s } else { 0.0 };
                        ch_sum += s;
                    }
                    let f0 = if frame[0].is_finite() { frame[0] } else { 0.0 };
                    let f1 = if frame[1].is_finite() { frame[1] } else { 0.0 };
                    let mono = ch_sum * inv_ch;
                    let side = (f0 - f1) * 0.5;
                    let md = mono as f64;
                    sum_sq += md * md;
                    acc.push_frame_channels(frame, mono, side, true);
                    idx += ch_count;
                }
            }
        }
    }
    sum_sq
}

/// High-speed 5D acoustic analyzer optimized for batch metadata tagging:
/// - Skips 4x polyphase true-peak oversampling (saves ~70% inner-loop MACs).
/// - Decimates Hi-Res streams (>50 kHz) to <=48 kHz effective rate for filter stability & 2-4x speedup.
/// - On long tracks (>75s), seeks to 3 representative windows (18%/18s, 46%/24s, 74%/18s = 60s max)
///   and isolates onset-flux differences across seek boundaries.
pub fn analyze_audio_5d_fast(path: &Path) -> Result<AudioAnalysisResult, AudioAnalysisError> {
    let file_meta_len = std::fs::metadata(path).map(|m| m.len()).unwrap_or(0);
    let file = File::open(path)?;
    let mss = MediaSourceStream::new(Box::new(file), Default::default());

    let mut hint = Hint::new();
    if let Some(ext) = path.extension().and_then(|e| e.to_str()) {
        hint.with_extension(ext);
    }

    let fmt_opts = FormatOptions {
        enable_gapless: true,
        ..Default::default()
    };
    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &fmt_opts,
            &MetadataOptions::default(),
        )
        .map_err(|e| AudioAnalysisError::Decode(e.to_string()))?;

    let mut format = probed.format;
    let track = format
        .default_track()
        .ok_or(AudioAnalysisError::NoAudioTrack)?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    let mut sample_rate_hz = codec_params.sample_rate.filter(|&sr| sr > 0).unwrap_or(44100);
    let has_header_sr = codec_params.sample_rate.is_some_and(|sr| sr > 0);
    let bit_depth = codec_params.bits_per_sample;
    let total_frames_hint = codec_params.n_frames;
    let codec_name = format!("{:?}", codec_params.codec);

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| AudioAnalysisError::Decode(e.to_string()))?;

    let header_duration_ms = total_frames_hint
        .map(|n| n * 1000 / sample_rate_hz.max(1) as u64)
        .unwrap_or(0);

    let mut stride = if sample_rate_hz > 50_000 {
        (sample_rate_hz / 44_100).max(1) as usize
    } else {
        1usize
    };
    let mut eff_sr = (sample_rate_hz / stride as u32).max(8_000);
    let mut aa_lp = [BiquadState::butterworth_lowpass(sample_rate_hz.max(8_000) as f64, (eff_sr as f64) * 0.42);
        MAX_LOUDNESS_CHANNELS];
    let mut feature_acc = StreamingFeatureAccumulator::new(eff_sr, total_frames_hint);
    let mut env_rate = eff_sr as f32 / feature_acc.hop_frames as f32;

    let mut sample_buf: Option<SampleBuffer<f32>> = None;
    let mut processed_eff_frames: u64 = 0;
    let mut decoded_raw_frames: u64 = 0;
    let mut global_sum_sq = 0.0f64;
    let mut seen_first_packet = false;
    let mut window_breaks: Vec<usize> = Vec::new();

    // Helper closure-style decode loop bounded by `max_raw_frames`
    let decode_window = |format: &mut Box<dyn symphonia::core::formats::FormatReader>,
                         decoder: &mut Box<dyn symphonia::core::codecs::Decoder>,
                         sample_buf: &mut Option<SampleBuffer<f32>>,
                         feature_acc: &mut StreamingFeatureAccumulator,
                         aa_lp: &mut [BiquadState; MAX_LOUDNESS_CHANNELS],
                         sample_rate_hz: &mut u32,
                         stride: &mut usize,
                         eff_sr: &mut u32,
                         env_rate: &mut f32,
                         seen_first_packet: &mut bool,
                         max_raw_frames: u64,
                         global_sum_sq: &mut f64,
                         processed_eff_frames: &mut u64|
     -> Result<u64, AudioAnalysisError> {
        let mut window_raw_frames = 0u64;
        let mut consecutive_decode_errors = 0usize;
        const MAX_CONSECUTIVE_DECODE_ERRORS: usize = 64;
        while window_raw_frames < max_raw_frames {
            let packet = match format.next_packet() {
                Ok(p) => p,
                Err(SymphoniaError::IoError(ref err))
                    if err.kind() == std::io::ErrorKind::UnexpectedEof =>
                {
                    break;
                }
                Err(SymphoniaError::ResetRequired) => {
                    consecutive_decode_errors += 1;
                    if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                        break;
                    }
                    decoder.reset();
                    continue;
                }
                Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
            };

            if packet.track_id() != track_id {
                continue;
            }

            let decoded = match decoder.decode(&packet) {
                Ok(d) => {
                    consecutive_decode_errors = 0;
                    d
                }
                Err(SymphoniaError::DecodeError(_)) => {
                    consecutive_decode_errors += 1;
                    if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                        break;
                    }
                    continue;
                }
                Err(SymphoniaError::ResetRequired) => {
                    consecutive_decode_errors += 1;
                    if consecutive_decode_errors > MAX_CONSECUTIVE_DECODE_ERRORS {
                        break;
                    }
                    decoder.reset();
                    continue;
                }
                Err(e) => return Err(AudioAnalysisError::Decode(e.to_string())),
            };

            let spec = *decoded.spec();
            if !*seen_first_packet && !has_header_sr && spec.rate > 0 && spec.rate != *sample_rate_hz {
                *sample_rate_hz = spec.rate;
                *stride = if *sample_rate_hz > 50_000 {
                    (*sample_rate_hz / 44_100).max(1) as usize
                } else {
                    1usize
                };
                *eff_sr = (*sample_rate_hz / *stride as u32).max(8_000);
                *aa_lp = [BiquadState::butterworth_lowpass(
                    (*sample_rate_hz).max(8_000) as f64,
                    (*eff_sr as f64) * 0.42,
                ); MAX_LOUDNESS_CHANNELS];
                feature_acc.reset_sample_rate(*eff_sr);
                *env_rate = *eff_sr as f32 / feature_acc.hop_frames as f32;
            }
            *seen_first_packet = true;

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

            let take_frames = frames.min((max_raw_frames - window_raw_frames) as usize);
            let chunk_sq = process_pcm_chunk_5d_fast(
                interleaved,
                0,
                take_frames,
                ch_count,
                *stride,
                aa_lp,
                feature_acc,
            );
            *global_sum_sq += chunk_sq;
            window_raw_frames += take_frames as u64;
            *processed_eff_frames += ((take_frames + *stride - 1) / *stride) as u64;
        }
        Ok(window_raw_frames)
    };

    if header_duration_ms > 75_000 {
        let windows_spec = [
            ((header_duration_ms * 18) / 100, 18u64),
            ((header_duration_ms * 46) / 100, 24u64),
            ((header_duration_ms * 74) / 100, 18u64),
        ];
        let mut any_seek_succeeded = false;
        for &(start_ms, len_sec) in &windows_spec {
            let target_time = Time::new(start_ms / 1000, (start_ms % 1000) as f64 / 1000.0);
            let seek_to = SeekTo::Time {
                time: target_time,
                track_id: Some(track_id),
            };
            if format.seek(SeekMode::Coarse, seek_to).is_ok() {
                decoder.reset();
                any_seek_succeeded = true;
                if !feature_acc.hops.is_empty() {
                    window_breaks.push(feature_acc.hops.len());
                }
                feature_acc.cur_count = 0;
                feature_acc.cur_full_sq = 0.0;
                feature_acc.cur_low_sq = 0.0;
                feature_acc.cur_formant_sq = 0.0;
                feature_acc.cur_high_sq = 0.0;
                feature_acc.cur_side_formant_sq = 0.0;
                feature_acc.cur_side_outer_sq = 0.0;
                feature_acc.cur_zero_crossings = 0;
                feature_acc.cur_sub_count = 0;
                feature_acc.cur_sub_ch_sq = [0.0; MAX_LOUDNESS_CHANNELS];
                feature_acc.reset_filter_states();
                for lp in &mut aa_lp {
                    lp.reset();
                }

                let max_frames = sample_rate_hz as u64 * len_sec;
                decoded_raw_frames += decode_window(
                    &mut format,
                    &mut decoder,
                    &mut sample_buf,
                    &mut feature_acc,
                    &mut aa_lp,
                    &mut sample_rate_hz,
                    &mut stride,
                    &mut eff_sr,
                    &mut env_rate,
                    &mut seen_first_packet,
                    max_frames,
                    &mut global_sum_sq,
                    &mut processed_eff_frames,
                )?;
            } else if !any_seek_succeeded {
                // Container is unseekable: decode sequential 65s cap once and stop
                let max_frames = sample_rate_hz as u64 * 65;
                decoded_raw_frames += decode_window(
                    &mut format,
                    &mut decoder,
                    &mut sample_buf,
                    &mut feature_acc,
                    &mut aa_lp,
                    &mut sample_rate_hz,
                    &mut stride,
                    &mut eff_sr,
                    &mut env_rate,
                    &mut seen_first_packet,
                    max_frames,
                    &mut global_sum_sq,
                    &mut processed_eff_frames,
                )?;
                break;
            }
        }
    } else {
        let max_frames = sample_rate_hz as u64 * 80;
        decoded_raw_frames += decode_window(
            &mut format,
            &mut decoder,
            &mut sample_buf,
            &mut feature_acc,
            &mut aa_lp,
            &mut sample_rate_hz,
            &mut stride,
            &mut eff_sr,
            &mut env_rate,
            &mut seen_first_packet,
            max_frames,
            &mut global_sum_sq,
            &mut processed_eff_frames,
        )?;
    }

    let duration_ms = if header_duration_ms > 0 {
        header_duration_ms
    } else if decoded_raw_frames > 0 {
        decoded_raw_frames * 1000 / sample_rate_hz.max(1) as u64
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
    ) = if processed_eff_frames >= eff_sr as u64 * 3 {
        analyze_hop_features_with_breaks(&feature_acc.hops, &window_breaks, env_rate, feature_acc.has_stereo)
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
    } else if processed_eff_frames > 0 {
        let rms = (global_sum_sq / processed_eff_frames as f64).sqrt();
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
        waveform_150: vec![0u8; ENVELOPE_POINTS],
        estimated_bpm: filtered_bpm,
        tempo_bucket,
        replaygain_track_db,
        peak_linear: 0.0,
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

    #[test]
    fn bs1770_stereo_channels_sum_power_and_exclude_lfe() {
        let sr = 44_100u32;
        let frames = (sr * 3) as usize;
        let amp = 0.25f32;
        let mut mono = Vec::with_capacity(frames);
        let mut dual_mono = Vec::with_capacity(frames * 2);
        let mut surround_with_lfe = Vec::with_capacity(frames * 6);

        for i in 0..frames {
            let s = amp * (2.0 * std::f32::consts::PI * 997.0 * (i as f32 / sr as f32)).sin();
            let lfe = 0.8 * (2.0 * std::f32::consts::PI * 50.0 * (i as f32 / sr as f32)).sin();
            mono.push(s);
            dual_mono.push(s);
            dual_mono.push(s);
            // 5.1 layout: L=s, R=0, C=0, LFE=lfe (must be excluded!), Ls=0, Rs=0
            surround_with_lfe.extend_from_slice(&[s, 0.0, 0.0, lfe, 0.0, 0.0]);
        }

        let tmp_m = std::env::temp_dir().join("tw_bs1770_mono.wav");
        let tmp_s = std::env::temp_dir().join("tw_bs1770_stereo.wav");
        let tmp_51 = std::env::temp_dir().join("tw_bs1770_51.wav");
        write_pcm16_wav(&tmp_m, sr, 1, &mono);
        write_pcm16_wav(&tmp_s, sr, 2, &dual_mono);
        write_pcm16_wav(&tmp_51, sr, 6, &surround_with_lfe);

        let lufs_m = analyze_audio_file(&tmp_m).unwrap().gated_lufs.unwrap();
        let lufs_s = analyze_audio_file(&tmp_s).unwrap().gated_lufs.unwrap();
        let lufs_51 = analyze_audio_file(&tmp_51).unwrap().gated_lufs.unwrap();
        let _ = std::fs::remove_file(&tmp_m);
        let _ = std::fs::remove_file(&tmp_s);
        let _ = std::fs::remove_file(&tmp_51);

        // Dual-mono stereo (L=R=s) has 2x power = +3.01 dB vs mono (s) per ITU-R BS.1770-4
        let delta = lufs_s - lufs_m;
        assert!(
            (delta - 3.01).abs() <= 0.15,
            "expected dual-mono stereo to be +3.01 LU louder than mono, got delta={delta} (m={lufs_m}, s={lufs_s})"
        );
        // 5.1 with only L=s and heavy LFE must match mono within 0.15 LU (LFE weight = 0.0)
        assert!(
            (lufs_51 - lufs_m).abs() <= 0.15,
            "expected LFE channel to be excluded in BS.1770-4: mono={lufs_m}, 5.1={lufs_51}"
        );
    }

    #[test]
    fn fast_5d_windowed_analysis_matches_full_analysis_on_long_track() {
        let sr = 44_100u32;
        let duration_secs = 96u32; // >75s triggers 3-window fast seek mode
        let total_frames = (sr * duration_secs) as usize;
        let beat_interval = (sr / 2) as usize; // 120 BPM

        let mut stereo = Vec::with_capacity(total_frames * 2);
        for i in 0..total_frames {
            let pos = i % beat_interval;
            let val = if pos < 1200 {
                let env = (-(pos as f32) / 300.0).exp();
                let t = i as f32 / sr as f32;
                0.65 * env * (2.0 * std::f32::consts::PI * 440.0 * t).sin()
            } else {
                let t = i as f32 / sr as f32;
                0.04 * (2.0 * std::f32::consts::PI * 220.0 * t).sin()
            };
            stereo.push(val);
            stereo.push(val);
        }

        let tmp = std::env::temp_dir().join("tw_test_fast_5d_96s.wav");
        write_pcm16_wav(&tmp, sr, 2, &stereo);

        let full = analyze_audio_file(&tmp).unwrap();
        let fast = analyze_audio_5d_fast(&tmp).unwrap();
        let _ = std::fs::remove_file(&tmp);

        assert_eq!(full.duration_ms, fast.duration_ms);
        let full_bpm = full.estimated_bpm.unwrap();
        let fast_bpm = fast.estimated_bpm.unwrap();
        assert!(
            (full_bpm - fast_bpm).abs() <= 1.5,
            "BPM mismatch: full={full_bpm}, fast={fast_bpm}"
        );
        let full_lufs = full.gated_lufs.unwrap();
        let fast_lufs = fast.gated_lufs.unwrap();
        assert!(
            (full_lufs - fast_lufs).abs() <= 1.0,
            "LUFS mismatch: full={full_lufs}, fast={fast_lufs}"
        );
        assert_eq!(full.tempo_bucket, fast.tempo_bucket);
    }

    #[test]
    fn bs1770_k_weighting_997hz_calibration_within_ebu_01_lu() {
        // EBU Tech 3341 calibration: 997 Hz mono sine at -20.00 dBFS RMS (-20 dBFS peak = 0.1 * sqrt(2) -> 0.1 RMS)
        // Expected K-weighted loudness = -20.00 + 0.00 (wait: 997 Hz sine -20 dBFS RMS reads -20.00 LUFS ±0.1 LU)
        // Reference check: -23 dBFS peak mono sine at 997 Hz => mean_sq = 0.5 * 10^(-23/10) => -23.00 - 3.01 = -26.01 LUFS
        // Using EBU Tech 3341 exact 997 Hz stereo calibration: L=R=-23.0 dBFS peak => -23.0 LUFS ± 0.1 LU!
        let sr = 48_000u32;
        let frames = (sr * 4) as usize;
        let peak = 10.0_f32.powf(-23.0 / 20.0);
        let mut stereo = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let s = peak * (2.0 * std::f32::consts::PI * 997.0 * (i as f32 / sr as f32)).sin();
            stereo.push(s);
            stereo.push(s);
        }
        let tmp = std::env::temp_dir().join("tw_ebu_997hz_48k.wav");
        write_pcm16_wav(&tmp, sr, 2, &stereo);
        let lufs = analyze_audio_file(&tmp).unwrap().gated_lufs.unwrap();
        let _ = std::fs::remove_file(&tmp);
        assert!(
            (lufs - (-23.0)).abs() <= 0.10,
            "ITU-R BS.1770-4 / EBU Tech 3341 997 Hz calibration failed: expected -23.00 LUFS ±0.10, got {lufs:.3} LUFS"
        );
    }
}

use crate::{BiquadFilter, ChannelScope, FilterKind, auto_eq::compute_cascade_peak_boost_db};
use std::collections::VecDeque;
use std::f64::consts::PI;

pub const RT_MAX_BIQUADS: usize = 64;
pub const RT_MAX_CHANNELS: usize = 8;
const TRUE_PEAK_TAPS: usize = 12;
const CROSSFEED_BUF_CAP: usize = 512;
const LIMITER_MAX_DELAY: usize = 2048;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
#[repr(u8)]
pub enum CrossfeedModel {
    #[default]
    Bauer = 0,
    Bs2bCmoy = 1,
    Bs2bJmeier = 2,
    Linkwitz = 3,
}

impl CrossfeedModel {
    pub fn from_u8(v: u8) -> Self {
        match v {
            1 => Self::Bs2bCmoy,
            2 => Self::Bs2bJmeier,
            3 => Self::Linkwitz,
            _ => Self::Bauer,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RtBiquadBand {
    pub kind: FilterKind,
    pub channel: ChannelScope,
    pub enabled: bool,
    pub freq_hz: f64,
    pub gain_db: f64,
    pub q: f64,
}

impl Default for RtBiquadBand {
    fn default() -> Self {
        Self {
            kind: FilterKind::Peaking,
            channel: ChannelScope::All,
            enabled: false,
            freq_hz: 1000.0,
            gain_db: 0.0,
            q: 1.41,
        }
    }
}

#[derive(Debug, Clone)]
pub struct RtDspConfig {
    pub enabled: bool,
    pub external_bridge_mode: bool,
    pub gain_matched_bypass: bool,
    pub preamp_db: f64,
    pub headroom_db: f64,
    pub crossfeed_enabled: bool,
    pub crossfeed_model: CrossfeedModel,
    pub crossfeed_cutoff_hz: f64,
    pub crossfeed_feed_db: f64,
    pub crossfeed_delay_ms: f64,
    pub balance_db: f64,
    pub invert_left_phase: bool,
    pub invert_right_phase: bool,
    pub mono_fold: bool,
    pub night_drc_strength: u8,
    pub limiter_enabled: bool,
    pub limiter_ceiling_db: f64,
    pub bands: Vec<RtBiquadBand>,
    /// Optional precomputed peak boost (if `< 0.0`, computed automatically on `configure`).
    pub precomputed_max_boost_db: f64,
    /// Optional precomputed A/B loudness shift (if non-finite, computed automatically on `configure`).
    pub precomputed_rms_shift_db: f64,
}

impl Default for RtDspConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            external_bridge_mode: false,
            gain_matched_bypass: false,
            preamp_db: 0.0,
            headroom_db: 0.0,
            crossfeed_enabled: false,
            crossfeed_model: CrossfeedModel::Bauer,
            crossfeed_cutoff_hz: 700.0,
            crossfeed_feed_db: 4.5,
            crossfeed_delay_ms: 0.28,
            balance_db: 0.0,
            invert_left_phase: false,
            invert_right_phase: false,
            mono_fold: false,
            night_drc_strength: 0,
            limiter_enabled: true,
            limiter_ceiling_db: -0.2,
            bands: Vec::new(),
            precomputed_max_boost_db: -1.0,
            precomputed_rms_shift_db: f64::NAN,
        }
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct DspTelemetry {
    pub peak_true_peak_db: f64,
    pub limiter_gr_db: f64,
    pub true_peak_clip_count: u64,
}

#[derive(Clone, Copy)]
struct NormCoeffs {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
}

impl NormCoeffs {
    const IDENTITY: Self = Self {
        b0: 1.0,
        b1: 0.0,
        b2: 0.0,
        a1: 0.0,
        a2: 0.0,
    };

    fn from_band(band: &RtBiquadBand, sample_rate_hz: f64) -> Self {
        if !band.enabled {
            return Self::IDENTITY;
        }
        let raw_gain = if band.gain_db.is_finite() {
            band.gain_db.clamp(-48.0, 48.0)
        } else {
            0.0
        };
        if raw_gain.abs() <= 1e-4
            && !matches!(
                band.kind,
                FilterKind::LowPass | FilterKind::HighPass | FilterKind::Notch
            )
        {
            return Self::IDENTITY;
        }
        let fs = sample_rate_hz.max(8000.0);
        let raw_fc = if band.freq_hz.is_finite() {
            band.freq_hz
        } else {
            1000.0
        };
        let raw_q = if band.q.is_finite() { band.q } else { 0.707 };
        let fc = raw_fc.clamp(10.0, fs * 0.49);
        let q = raw_q.clamp(0.05, 30.0);
        let w0 = 2.0 * PI * fc / fs;
        let cos_w0 = w0.cos();
        let sin_w0 = w0.sin();
        let alpha = sin_w0 / (2.0 * q);
        let a = 10.0_f64.powf(raw_gain / 40.0);

        let (b0, b1, b2, a0, a1, a2) = match band.kind {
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
        let inv_a0 = if a0.abs() > 1e-18 { 1.0 / a0 } else { 1.0 };
        Self {
            b0: b0 * inv_a0,
            b1: b1 * inv_a0,
            b2: b2 * inv_a0,
            a1: a1 * inv_a0,
            a2: a2 * inv_a0,
        }
    }

    fn is_identity(&self) -> bool {
        (self.b0 - 1.0).abs() < 1e-9
            && self.b1.abs() < 1e-9
            && self.b2.abs() < 1e-9
            && self.a1.abs() < 1e-9
            && self.a2.abs() < 1e-9
    }

    #[inline]
    fn magnitude_at(&self, freq_hz: f64, fs: f64) -> f64 {
        let w = 2.0 * PI * freq_hz / fs;
        let (sw, cw) = w.sin_cos();
        let (s2w, c2w) = (2.0 * w).sin_cos();
        let num_re = self.b0 + self.b1 * cw + self.b2 * c2w;
        let num_im = -(self.b1 * sw + self.b2 * s2w);
        let den_re = 1.0 + self.a1 * cw + self.a2 * c2w;
        let den_im = -(self.a1 * sw + self.a2 * s2w);
        let den_sq = den_re * den_re + den_im * den_im;
        if den_sq <= 1e-24 {
            return 1.0;
        }
        ((num_re * num_re + num_im * num_im) / den_sq).sqrt()
    }
}

#[derive(Clone, Copy)]
struct BiquadSlot {
    active: bool,
    channel: ChannelScope,
    cur: NormCoeffs,
    target: NormCoeffs,
    step: NormCoeffs,
    ramp_remaining: usize,
    is_steady_identity: bool,
    z1: [f64; RT_MAX_CHANNELS],
    z2: [f64; RT_MAX_CHANNELS],
}

impl Default for BiquadSlot {
    fn default() -> Self {
        Self {
            active: false,
            channel: ChannelScope::All,
            cur: NormCoeffs::IDENTITY,
            target: NormCoeffs::IDENTITY,
            step: NormCoeffs {
                b0: 0.0,
                b1: 0.0,
                b2: 0.0,
                a1: 0.0,
                a2: 0.0,
            },
            ramp_remaining: 0,
            is_steady_identity: true,
            z1: [0.0; RT_MAX_CHANNELS],
            z2: [0.0; RT_MAX_CHANNELS],
        }
    }
}

impl BiquadSlot {
    fn set_target(&mut self, target: NormCoeffs, channel: ChannelScope, ramp_frames: usize, smooth: bool) {
        self.active = true;
        self.channel = channel;
        self.target = target;
        if !smooth || ramp_frames <= 1 {
            self.cur = target;
            self.ramp_remaining = 0;
            self.is_steady_identity = target.is_identity();
            return;
        }
        let inv = 1.0 / (ramp_frames as f64);
        self.step = NormCoeffs {
            b0: (target.b0 - self.cur.b0) * inv,
            b1: (target.b1 - self.cur.b1) * inv,
            b2: (target.b2 - self.cur.b2) * inv,
            a1: (target.a1 - self.cur.a1) * inv,
            a2: (target.a2 - self.cur.a2) * inv,
        };
        self.ramp_remaining = ramp_frames;
        self.is_steady_identity = false;
    }

    #[inline]
    fn advance_frame_ramp(&mut self) {
        if self.ramp_remaining > 0 {
            self.cur.b0 += self.step.b0;
            self.cur.b1 += self.step.b1;
            self.cur.b2 += self.step.b2;
            self.cur.a1 += self.step.a1;
            self.cur.a2 += self.step.a2;
            self.ramp_remaining -= 1;
            if self.ramp_remaining == 0 {
                self.cur = self.target;
                self.is_steady_identity = self.target.is_identity();
                if self.is_steady_identity {
                    self.z1 = [0.0; RT_MAX_CHANNELS];
                    self.z2 = [0.0; RT_MAX_CHANNELS];
                }
            }
        }
    }

    #[inline]
    fn applies_to_channel(&self, ch: usize) -> bool {
        match self.channel {
            ChannelScope::All => true,
            ChannelScope::Left => ch == 0,
            ChannelScope::Right => ch == 1,
        }
    }

    #[inline]
    fn process_sample(&mut self, x: f64, ch: usize) -> f64 {
        if self.is_steady_identity || !self.applies_to_channel(ch) {
            return x;
        }
        let safe_x = if x.is_finite() { x } else { 0.0 };
        let y = self.cur.b0 * safe_x + self.z1[ch];
        let mut z1 = self.cur.b1 * safe_x - self.cur.a1 * y + self.z2[ch];
        let mut z2 = self.cur.b2 * safe_x - self.cur.a2 * y;
        if !z1.is_finite() || z1.abs() < 1e-25 {
            z1 = 0.0;
        }
        if !z2.is_finite() || z2.abs() < 1e-25 {
            z2 = 0.0;
        }
        self.z1[ch] = z1;
        self.z2[ch] = z2;
        if y.is_finite() { y } else { 0.0 }
    }

    fn reset_state(&mut self) {
        self.z1 = [0.0; RT_MAX_CHANNELS];
        self.z2 = [0.0; RT_MAX_CHANNELS];
    }
}

#[inline]
pub fn soft_limit_sample(normalized: f64, ceiling: f64) -> f64 {
    if normalized.is_nan() {
        return 0.0;
    }
    let c = if ceiling.is_finite() {
        ceiling.clamp(0.1, 1.0)
    } else {
        1.0
    };
    if !normalized.is_finite() {
        return if normalized > 0.0 { c } else { -c };
    }
    let knee = c * 0.97;
    let abs_x = normalized.abs();
    if abs_x <= knee {
        return normalized;
    }
    let headroom = c - knee;
    let u = (abs_x - knee) / headroom;
    let shaped = knee + headroom * (u / (1.0 + u));
    if normalized >= 0.0 { shaped } else { -shaped }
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

fn true_peak_polyphase_table() -> &'static [[f64; TRUE_PEAK_TAPS]; 3] {
    static TABLE: std::sync::OnceLock<[[f64; TRUE_PEAK_TAPS]; 3]> = std::sync::OnceLock::new();
    TABLE.get_or_init(|| {
        let beta = 6.5;
        let half = (TRUE_PEAK_TAPS / 2) as f64;
        let inv_i0 = 1.0 / bessel_i0(beta);
        let mut out = [[0.0f64; TRUE_PEAK_TAPS]; 3];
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
                let norm = (x + half) / (TRUE_PEAK_TAPS as f64) * 2.0 - 1.0;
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

pub fn compute_cascaded_peak_boost_db(bands: &[RtBiquadBand], sample_rate_hz: f64) -> f64 {
    let dto_filters: Vec<BiquadFilter> = bands
        .iter()
        .filter(|b| b.enabled)
        .map(|b| BiquadFilter {
            kind: b.kind,
            freq_hz: b.freq_hz as f32,
            gain_db: b.gain_db as f32,
            q: b.q as f32,
            channel: b.channel,
        })
        .collect();
    compute_cascade_peak_boost_db(&dto_filters, sample_rate_hz) as f64
}

pub fn compute_effective_preamp_and_rms_shift(
    bands: &[RtBiquadBand],
    preamp_db: f64,
    sample_rate_hz: f64,
) -> (f64, f64) {
    let fs = if sample_rate_hz.is_finite() && sample_rate_hz > 0.0 {
        sample_rate_hz.max(8000.0)
    } else {
        48000.0
    };
    let max_boost = compute_cascaded_peak_boost_db(bands, fs);
    let safe_preamp = if preamp_db.is_finite() { preamp_db } else { 0.0 };
    let eff_preamp = (-max_boost).min(safe_preamp);

    let active_left: Vec<NormCoeffs> = bands
        .iter()
        .filter(|b| b.enabled && b.channel != ChannelScope::Right)
        .map(|b| NormCoeffs::from_band(b, fs))
        .filter(|c| !c.is_identity())
        .collect();
    let active_right: Vec<NormCoeffs> = bands
        .iter()
        .filter(|b| b.enabled && b.channel != ChannelScope::Left)
        .map(|b| NormCoeffs::from_band(b, fs))
        .filter(|c| !c.is_identity())
        .collect();

    if active_left.is_empty() && active_right.is_empty() {
        return (max_boost, eff_preamp.clamp(-15.0, 6.0));
    }

    let steps = 24usize;
    let f_min = 40.0_f64.ln();
    let f_max = (14000.0_f64).min(fs * 0.45).max(100.0).ln();
    let mut power_sum = 0.0f64;
    for i in 0..steps {
        let freq = (f_min + (f_max - f_min) * (i as f64) / ((steps - 1) as f64)).exp();
        let mut mag_l = 1.0f64;
        for c in &active_left {
            mag_l *= c.magnitude_at(freq, fs);
        }
        let mut mag_r = 1.0f64;
        for c in &active_right {
            mag_r *= c.magnitude_at(freq, fs);
        }
        power_sum += 0.5 * (mag_l * mag_l + mag_r * mag_r);
    }
    let rms_gain_db = 10.0 * (power_sum / steps as f64).max(1e-6).log10();
    let rms_shift = (eff_preamp + rms_gain_db).clamp(-15.0, 6.0);
    (max_boost, rms_shift)
}

#[derive(Clone, Copy)]
struct CrossfeedBank {
    lp_l: f64,
    lp_r: f64,
    lp_l2: f64,
    lp_r2: f64,
    two_pole: bool,
    alpha_lp: f64,
    direct_dc_gain: f64,
    direct_hf_gain: f64,
    feed_gain: f64,
    delay_samples: usize,
    delay_buf_l: [f64; CROSSFEED_BUF_CAP],
    delay_buf_r: [f64; CROSSFEED_BUF_CAP],
    delay_pos: usize,
}

impl Default for CrossfeedBank {
    fn default() -> Self {
        Self {
            lp_l: 0.0,
            lp_r: 0.0,
            lp_l2: 0.0,
            lp_r2: 0.0,
            two_pole: false,
            alpha_lp: 0.08,
            direct_dc_gain: 1.0,
            direct_hf_gain: 1.0,
            feed_gain: 0.0,
            delay_samples: 12,
            delay_buf_l: [0.0; CROSSFEED_BUF_CAP],
            delay_buf_r: [0.0; CROSSFEED_BUF_CAP],
            delay_pos: 0,
        }
    }
}

impl CrossfeedBank {
    fn reset(&mut self) {
        self.lp_l = 0.0;
        self.lp_r = 0.0;
        self.lp_l2 = 0.0;
        self.lp_r2 = 0.0;
        self.delay_buf_l.fill(0.0);
        self.delay_buf_r.fill(0.0);
        self.delay_pos = 0;
    }

    fn configure(
        &mut self,
        model: CrossfeedModel,
        cutoff_hz: f64,
        feed_db: f64,
        delay_ms: f64,
        fs: f64,
    ) {
        let (eff_cutoff, eff_feed_db, eff_delay_ms, two_pole, bs2b_shelf_comp) = match model {
            CrossfeedModel::Bauer => (
                cutoff_hz.clamp(300.0, 1500.0),
                feed_db.clamp(1.0, 12.0),
                delay_ms.clamp(0.05, 0.50),
                false,
                false,
            ),
            CrossfeedModel::Bs2bCmoy => (700.0, 4.5, 0.28, false, true),
            CrossfeedModel::Bs2bJmeier => (650.0, 9.5, 0.25, false, true),
            CrossfeedModel::Linkwitz => (700.0, 4.5, 0.30, true, false),
        };
        self.two_pole = two_pole;
        self.alpha_lp = (1.0 - (-2.0 * PI * eff_cutoff / fs).exp()).clamp(0.001, 0.999);
        let raw_feed = 10.0_f64.powf(-eff_feed_db / 20.0);
        if bs2b_shelf_comp {
            // BS2B direct-path complementary high-shelf compensation:
            // Direct = (1 - feed)*LP + 1.0*(in - LP) so L+R mono remains flat (~0 dB) from DC to HF.
            self.direct_hf_gain = 1.0;
            self.direct_dc_gain = (1.0 - raw_feed).clamp(0.15, 1.0);
            self.feed_gain = raw_feed;
        } else {
            let norm = 1.0 / (1.0 + raw_feed * raw_feed).sqrt();
            self.direct_hf_gain = norm;
            self.direct_dc_gain = norm;
            self.feed_gain = raw_feed * norm;
        }
        self.delay_samples = ((eff_delay_ms / 1000.0) * fs)
            .round()
            .clamp(1.0, (CROSSFEED_BUF_CAP - 1) as f64) as usize;
    }

    #[inline]
    fn process_stereo(&mut self, in_l: f64, in_r: f64) -> (f64, f64) {
        self.lp_l += self.alpha_lp * (in_l - self.lp_l);
        self.lp_r += self.alpha_lp * (in_r - self.lp_r);
        if !self.lp_l.is_finite() || self.lp_l.abs() < 1e-25 {
            self.lp_l = 0.0;
        }
        if !self.lp_r.is_finite() || self.lp_r.abs() < 1e-25 {
            self.lp_r = 0.0;
        }

        let (feed_src_l, feed_src_r) = if self.two_pole {
            self.lp_l2 += self.alpha_lp * (self.lp_l - self.lp_l2);
            self.lp_r2 += self.alpha_lp * (self.lp_r - self.lp_r2);
            if !self.lp_l2.is_finite() || self.lp_l2.abs() < 1e-25 {
                self.lp_l2 = 0.0;
            }
            if !self.lp_r2.is_finite() || self.lp_r2.abs() < 1e-25 {
                self.lp_r2 = 0.0;
            }
            (self.lp_l2, self.lp_r2)
        } else {
            (self.lp_l, self.lp_r)
        };

        let delayed_r = self.delay_buf_r[self.delay_pos];
        let delayed_l = self.delay_buf_l[self.delay_pos];
        self.delay_buf_l[self.delay_pos] = feed_src_l;
        self.delay_buf_r[self.delay_pos] = feed_src_r;
        self.delay_pos = (self.delay_pos + 1) % self.delay_samples;

        let dir_l = if (self.direct_hf_gain - self.direct_dc_gain).abs() > 1e-9 {
            let hp_l = in_l - self.lp_l;
            self.direct_dc_gain * self.lp_l + self.direct_hf_gain * hp_l
        } else {
            in_l * self.direct_hf_gain
        };
        let dir_r = if (self.direct_hf_gain - self.direct_dc_gain).abs() > 1e-9 {
            let hp_r = in_r - self.lp_r;
            self.direct_dc_gain * self.lp_r + self.direct_hf_gain * hp_r
        } else {
            in_r * self.direct_hf_gain
        };
        (
            dir_l + delayed_r * self.feed_gain,
            dir_r + delayed_l * self.feed_gain,
        )
    }
}

/// Real-time zero-allocation 64-bit IEEE-754 floating-point DSP engine shared across Windows & Android.
pub struct TonewiseRtDspEngine {
    sample_rate_hz: usize,
    channels: usize,
    config: RtDspConfig,
    has_processed_samples: bool,
    ramp_coeff: f64,
    biquad_ramp_frames: usize,

    // Stage 1: Preamp + ReplayGain + Headroom + A/B bypass gain
    cached_max_boost_db: f64,
    cached_rms_shift_db: f64,
    current_stage1_linear: f64,
    current_ab_bypass_linear: f64,
    current_ab_mix: f64,
    current_master_bypass_wet_mix: f64,

    // Stage 2: 64-bit DF2T Biquad bank (pre-allocated 64 slots)
    biquad_slots: [BiquadSlot; RT_MAX_BIQUADS],
    active_biquad_count: usize,
    prev_band_count: usize,

    // Stage 3: Dual-bank Crossfeed (supports clickless model/delay crossfade + stale buffer clear on settle)
    cross_primary: CrossfeedBank,
    cross_fade_old: CrossfeedBank,
    cross_switch_fade: f64,
    current_crossfeed_mix: f64,
    prev_cross_key: (CrossfeedModel, usize),

    // Stage 4: Smooth Balance, Polarity, Mono fold
    target_left_gain: f64,
    target_right_gain: f64,
    current_left_gain: f64,
    current_right_gain: f64,
    current_mono_mix: f64,

    // Stage 4.5: Unified RMS Classical Night DRC
    drc_rms_sq: f64,
    drc_attack_coeff: f64,
    drc_release_coeff: f64,
    drc_ratio: f64,
    drc_makeup_db: f64,
    current_drc_mix: f64,

    // Stage 5: 3ms Lookahead 4x Oversampled True Peak Limiter
    limiter_delay_samples: usize,
    limiter_delay_buf: [[f64; LIMITER_MAX_DELAY]; RT_MAX_CHANNELS],
    limiter_delay_pos: usize,
    limiter_buffered_frames: usize,
    limiter_frame_seq: u64,
    limiter_deque: VecDeque<(u64, f64)>,
    limiter_avg_buf: [f64; LIMITER_MAX_DELAY],
    limiter_avg_pos: usize,
    limiter_avg_sum: f64,
    limiter_release_env: f64,
    limiter_release_coeff: f64,
    limiter_ceiling_linear: f64,
    current_limiter_mix: f64,

    tp_hist: [[f64; TRUE_PEAK_TAPS]; RT_MAX_CHANNELS],
    tp_pos: usize,
    peak_true_peak_linear: f64,
    min_limiter_gain: f64,
    true_peak_clip_count: u64,

    // Pre-allocated per-frame scratch (no RT heap allocation)
    frame_work: [f64; RT_MAX_CHANNELS],
    dry_work: [f64; RT_MAX_CHANNELS],
    ab_work: [f64; RT_MAX_CHANNELS],
}

impl TonewiseRtDspEngine {
    pub fn new(sample_rate_hz: u32, channels: u32) -> Self {
        let sr = (sample_rate_hz as usize).max(8000);
        let ch = (channels as usize).clamp(1, RT_MAX_CHANNELS);
        let fs = sr as f64;
        let limiter_delay_samples = ((0.003 * fs).round() as usize).clamp(8, LIMITER_MAX_DELAY);

        let mut engine = Self {
            sample_rate_hz: sr,
            channels: ch,
            config: RtDspConfig::default(),
            has_processed_samples: false,
            ramp_coeff: 1.0 - (-1.0 / (0.012 * fs)).exp(),
            biquad_ramp_frames: ((0.015 * fs).round() as usize).clamp(32, 4096),
            cached_max_boost_db: 0.0,
            cached_rms_shift_db: 0.0,
            current_stage1_linear: 1.0,
            current_ab_bypass_linear: 1.0,
            current_ab_mix: 0.0,
            current_master_bypass_wet_mix: 0.0,
            biquad_slots: [BiquadSlot::default(); RT_MAX_BIQUADS],
            active_biquad_count: 0,
            prev_band_count: 0,
            cross_primary: CrossfeedBank::default(),
            cross_fade_old: CrossfeedBank::default(),
            cross_switch_fade: 0.0,
            current_crossfeed_mix: 0.0,
            prev_cross_key: (CrossfeedModel::Bauer, 0),
            target_left_gain: 1.0,
            target_right_gain: 1.0,
            current_left_gain: 1.0,
            current_right_gain: 1.0,
            current_mono_mix: 0.0,
            drc_rms_sq: 0.0,
            drc_attack_coeff: 1.0 - (-1.0 / (0.030 * fs)).exp(),
            drc_release_coeff: 1.0 - (-1.0 / (0.400 * fs)).exp(),
            drc_ratio: 1.0,
            drc_makeup_db: 0.0,
            current_drc_mix: 0.0,
            limiter_delay_samples,
            limiter_delay_buf: [[0.0; LIMITER_MAX_DELAY]; RT_MAX_CHANNELS],
            limiter_delay_pos: 0,
            limiter_buffered_frames: 0,
            limiter_frame_seq: 0,
            limiter_deque: VecDeque::with_capacity(limiter_delay_samples + 16),
            limiter_avg_buf: [1.0; LIMITER_MAX_DELAY],
            limiter_avg_pos: 0,
            limiter_avg_sum: limiter_delay_samples as f64,
            limiter_release_env: 1.0,
            limiter_release_coeff: (-1.0 / (0.08 * fs)).exp(),
            limiter_ceiling_linear: 10.0_f64.powf(-0.2 / 20.0),
            current_limiter_mix: 0.0,
            tp_hist: [[0.0; TRUE_PEAK_TAPS]; RT_MAX_CHANNELS],
            tp_pos: 0,
            peak_true_peak_linear: 0.0,
            min_limiter_gain: 1.0,
            true_peak_clip_count: 0,
            frame_work: [0.0; RT_MAX_CHANNELS],
            dry_work: [0.0; RT_MAX_CHANNELS],
            ab_work: [0.0; RT_MAX_CHANNELS],
        };
        engine.cross_primary.configure(CrossfeedModel::Bauer, 700.0, 4.5, 0.28, fs);
        engine.prev_cross_key = (CrossfeedModel::Bauer, engine.cross_primary.delay_samples);
        engine
    }

    pub fn sample_rate_hz(&self) -> usize {
        self.sample_rate_hz
    }

    pub fn channels(&self) -> usize {
        self.channels
    }

    pub fn reset_state(&mut self) {
        for slot in &mut self.biquad_slots {
            slot.reset_state();
        }
        self.cross_primary.reset();
        self.cross_fade_old.reset();
        self.cross_switch_fade = 0.0;
        self.drc_rms_sq = 0.0;
        self.reset_limiter_state();
        self.tp_hist = [[0.0; TRUE_PEAK_TAPS]; RT_MAX_CHANNELS];
        self.tp_pos = 0;
        self.has_processed_samples = false;
        self.peak_true_peak_linear = 0.0;
        self.min_limiter_gain = 1.0;
    }

    fn reset_limiter_state(&mut self) {
        for ch in 0..RT_MAX_CHANNELS {
            self.limiter_delay_buf[ch][..self.limiter_delay_samples].fill(0.0);
        }
        self.limiter_delay_pos = 0;
        self.limiter_buffered_frames = 0;
        self.limiter_frame_seq = 0;
        self.limiter_deque.clear();
        self.limiter_avg_buf[..self.limiter_delay_samples].fill(1.0);
        self.limiter_avg_pos = 0;
        self.limiter_avg_sum = self.limiter_delay_samples as f64;
        self.limiter_release_env = 1.0;
    }

    pub fn reset_clip_count(&mut self) {
        self.true_peak_clip_count = 0;
    }

    pub fn read_telemetry(&mut self, reset_peak: bool) -> DspTelemetry {
        let peak_db = if self.peak_true_peak_linear > 1e-9 {
            20.0 * self.peak_true_peak_linear.log10()
        } else {
            -120.0
        };
        let gr_db = if self.min_limiter_gain < 0.9999 {
            20.0 * self.min_limiter_gain.max(1e-6).log10()
        } else {
            0.0
        };
        if reset_peak {
            self.peak_true_peak_linear = 0.0;
            self.min_limiter_gain = 1.0;
        }
        DspTelemetry {
            peak_true_peak_db: peak_db,
            limiter_gr_db: gr_db,
            true_peak_clip_count: self.true_peak_clip_count,
        }
    }

    pub fn configure(&mut self, cfg: RtDspConfig) {
        let fs = self.sample_rate_hz as f64;
        let smooth = self.has_processed_samples;

        // Reconcile biquad slots smoothly up to RT_MAX_BIQUADS
        let new_count = cfg.bands.len().min(RT_MAX_BIQUADS);
        let common = self.prev_band_count.min(new_count);
        for i in 0..common {
            let b = &cfg.bands[i];
            let target = NormCoeffs::from_band(b, fs);
            self.biquad_slots[i].set_target(target, b.channel, self.biquad_ramp_frames, smooth);
        }
        for i in common..new_count {
            let b = &cfg.bands[i];
            let target = NormCoeffs::from_band(b, fs);
            if smooth {
                self.biquad_slots[i] = BiquadSlot::default();
                self.biquad_slots[i].set_target(target, b.channel, self.biquad_ramp_frames, true);
            } else {
                self.biquad_slots[i] = BiquadSlot::default();
                self.biquad_slots[i].set_target(target, b.channel, 0, false);
            }
        }
        for i in new_count..self.prev_band_count {
            self.biquad_slots[i].set_target(
                NormCoeffs::IDENTITY,
                ChannelScope::All,
                self.biquad_ramp_frames,
                smooth,
            );
        }
        self.active_biquad_count = self.prev_band_count.max(new_count);
        self.prev_band_count = new_count;

        // Crossfeed setup with clickless crossfade on delay/model changes
        let mut next_bank = self.cross_primary;
        next_bank.configure(
            cfg.crossfeed_model,
            cfg.crossfeed_cutoff_hz,
            cfg.crossfeed_feed_db,
            cfg.crossfeed_delay_ms,
            fs,
        );
        let new_key = (cfg.crossfeed_model, next_bank.delay_samples);
        if smooth && self.current_crossfeed_mix > 1e-5 && new_key != self.prev_cross_key {
            self.cross_fade_old = self.cross_primary;
            self.cross_primary = next_bank;
            self.cross_primary.reset();
            self.cross_switch_fade = 1.0;
        } else {
            if !smooth || self.current_crossfeed_mix <= 1e-6 {
                next_bank.reset();
            }
            self.cross_primary = next_bank;
        }
        self.prev_cross_key = new_key;

        // Night DRC parameters (RMS soft-knee)
        (self.drc_ratio, self.drc_makeup_db) = match cfg.night_drc_strength.min(3) {
            1 => (1.3, 2.0),
            2 => (1.6, 3.5),
            3 => (2.0, 5.0),
            _ => (1.0, 0.0),
        };

        // Limiter ceiling
        self.limiter_ceiling_linear = 10.0_f64.powf(cfg.limiter_ceiling_db.clamp(-3.0, -0.05) / 20.0);

        // Balance & polarity
        let bal = cfg.balance_db.clamp(-6.0, 6.0);
        self.target_left_gain = (if bal > 0.0 {
            10.0_f64.powf(-bal / 20.0)
        } else {
            1.0
        }) * (if cfg.invert_left_phase { -1.0 } else { 1.0 });
        self.target_right_gain = (if bal < 0.0 {
            10.0_f64.powf(bal / 20.0)
        } else {
            1.0
        }) * (if cfg.invert_right_phase { -1.0 } else { 1.0 });
        if !smooth {
            self.current_left_gain = self.target_left_gain;
            self.current_right_gain = self.target_right_gain;
        }

        // Preamp & RMS A/B shift (prefer precomputed from UI/control thread)
        if cfg.precomputed_max_boost_db >= 0.0
            && cfg.precomputed_max_boost_db.is_finite()
            && cfg.precomputed_rms_shift_db.is_finite()
        {
            self.cached_max_boost_db = cfg.precomputed_max_boost_db;
            self.cached_rms_shift_db = cfg.precomputed_rms_shift_db;
        } else {
            let (boost, shift) =
                compute_effective_preamp_and_rms_shift(&cfg.bands, cfg.preamp_db, fs);
            self.cached_max_boost_db = boost;
            self.cached_rms_shift_db = shift;
        }

        self.config = cfg;
    }

    #[inline]
    fn stage1_targets(&self, replay_gain_db: f64) -> (f64, f64) {
        let rg = if replay_gain_db.is_finite() {
            replay_gain_db
        } else {
            0.0
        };
        let headroom = if self.config.external_bridge_mode {
            0.0
        } else {
            self.config.headroom_db.clamp(-6.0, 0.0)
        };
        let wet_db = if !self.config.enabled || self.config.external_bridge_mode {
            rg + headroom
        } else {
            let preamp = if self.config.preamp_db.is_finite() {
                self.config.preamp_db
            } else {
                0.0
            };
            (rg - self.cached_max_boost_db).min(rg + preamp) + headroom
        };
        let wet_lin = 10.0_f64.powf(wet_db.clamp(-36.0, 24.0) / 20.0);
        let ab_db = rg + headroom + self.cached_rms_shift_db;
        let ab_lin = 10.0_f64.powf(ab_db.clamp(-36.0, 24.0) / 20.0);
        (wet_lin, ab_lin)
    }

    #[inline]
    fn estimate_true_peak(&mut self, sample: f64, ch: usize, write_pos: usize) -> f64 {
        let safe = if sample.is_finite() { sample } else { 0.0 };
        self.tp_hist[ch][write_pos] = safe;
        let abs_s = safe.abs();
        if abs_s < 0.65 {
            return abs_s;
        }
        let phases = true_peak_polyphase_table();
        let mut max_tp = abs_s;
        let hist = &self.tp_hist[ch];
        for taps in phases {
            let mut acc = 0.0;
            let mut idx = (write_pos + 1) % TRUE_PEAK_TAPS;
            for &tap in taps {
                acc += hist[idx] * tap;
                idx += 1;
                if idx == TRUE_PEAK_TAPS {
                    idx = 0;
                }
            }
            let a = acc.abs();
            if a > max_tp {
                max_tp = a;
            }
        }
        max_tp
    }

    #[inline]
    fn push_limiter_peak(&mut self, peak: f64) -> f64 {
        let seq = self.limiter_frame_seq;
        self.limiter_frame_seq += 1;
        let min_valid = seq.saturating_sub((self.limiter_delay_samples - 1) as u64);
        while let Some(&(front_seq, _)) = self.limiter_deque.front() {
            if front_seq < min_valid {
                self.limiter_deque.pop_front();
            } else {
                break;
            }
        }
        while let Some(&(_, back_val)) = self.limiter_deque.back() {
            if back_val <= peak {
                self.limiter_deque.pop_back();
            } else {
                break;
            }
        }
        self.limiter_deque.push_back((seq, peak));
        self.limiter_deque.front().map(|x| x.1).unwrap_or(peak)
    }

    /// Processes interleaved `f64` samples in-place across the full Tonewise DSP chain.
    /// Zero heap allocations.
    pub fn process_full_f64(
        &mut self,
        interleaved: &mut [f64],
        frames: usize,
        replay_gain_db: f64,
    ) {
        let ch_count = self.channels;
        if frames == 0 || ch_count == 0 || interleaved.len() < frames * ch_count {
            return;
        }
        let (stage1_target, ab_target) = self.stage1_targets(replay_gain_db);
        let active_internal =
            self.config.enabled && !self.config.external_bridge_mode;
        let target_wet_mix = if active_internal { 1.0 } else { 0.0 };
        let target_ab_mix = if active_internal && self.config.gain_matched_bypass {
            1.0
        } else {
            0.0
        };
        let run_crossfeed = active_internal
            && !self.config.gain_matched_bypass
            && self.config.crossfeed_enabled
            && ch_count == 2;
        let target_cross_mix = if run_crossfeed { 1.0 } else { 0.0 };
        let target_mono_mix = if active_internal && !self.config.gain_matched_bypass && self.config.mono_fold {
            1.0
        } else {
            0.0
        };
        let target_left = if active_internal && !self.config.gain_matched_bypass {
            self.target_left_gain
        } else {
            1.0
        };
        let target_right = if active_internal && !self.config.gain_matched_bypass {
            self.target_right_gain
        } else {
            1.0
        };
        let run_drc = !self.config.external_bridge_mode
            && !self.config.gain_matched_bypass
            && self.config.night_drc_strength > 0;
        let target_drc_mix = if run_drc { 1.0 } else { 0.0 };

        let run_limiter = self.config.limiter_enabled
            && (!self.config.external_bridge_mode
                || self.config.enabled
                || replay_gain_db.abs() > 1e-4
                || self.config.headroom_db.abs() > 1e-4
                || run_drc);

        if !self.has_processed_samples {
            self.current_stage1_linear = stage1_target;
            self.current_ab_bypass_linear = ab_target;
            self.current_ab_mix = target_ab_mix;
            self.current_master_bypass_wet_mix = target_wet_mix;
            self.current_crossfeed_mix = target_cross_mix;
            self.current_left_gain = target_left;
            self.current_right_gain = target_right;
            self.current_mono_mix = target_mono_mix;
            self.current_drc_mix = target_drc_mix;
            self.current_limiter_mix = if run_limiter { 1.0 } else { 0.0 };
            self.has_processed_samples = true;
        }

        let need_limiter_loop = run_limiter || self.current_limiter_mix > 1e-6;
        let ramp = self.ramp_coeff;

        for frame in 0..frames {
            let base = frame * ch_count;

            self.current_stage1_linear += (stage1_target - self.current_stage1_linear) * ramp;
            if (stage1_target - self.current_stage1_linear).abs() < 1e-7 {
                self.current_stage1_linear = stage1_target;
            }
            self.current_ab_bypass_linear += (ab_target - self.current_ab_bypass_linear) * ramp;
            if (ab_target - self.current_ab_bypass_linear).abs() < 1e-7 {
                self.current_ab_bypass_linear = ab_target;
            }
            self.current_master_bypass_wet_mix +=
                (target_wet_mix - self.current_master_bypass_wet_mix) * ramp;
            if (target_wet_mix - self.current_master_bypass_wet_mix).abs() < 1e-6 {
                self.current_master_bypass_wet_mix = target_wet_mix;
            }
            self.current_ab_mix += (target_ab_mix - self.current_ab_mix) * ramp;
            if (target_ab_mix - self.current_ab_mix).abs() < 1e-6 {
                self.current_ab_mix = target_ab_mix;
            }

            let run_biquads = self.current_master_bypass_wet_mix > 1e-6 && self.active_biquad_count > 0;
            if run_biquads {
                for idx in 0..self.active_biquad_count {
                    self.biquad_slots[idx].advance_frame_ramp();
                }
            }

            // Stage 1 & 2: Preamp + RG + Headroom + Biquad64 (with smooth wet/dry blend for Master DSP toggle)
            for c in 0..ch_count {
                let raw = interleaved[base + c];
                let safe = if raw.is_finite() { raw } else { 0.0 };
                let stage1_out = safe * self.current_stage1_linear;
                self.dry_work[c] = stage1_out;
                self.ab_work[c] = safe * self.current_ab_bypass_linear;

                let mut wet = stage1_out;
                if run_biquads {
                    for idx in 0..self.active_biquad_count {
                        wet = self.biquad_slots[idx].process_sample(wet, c);
                    }
                }
                self.frame_work[c] = stage1_out
                    + (wet - stage1_out) * self.current_master_bypass_wet_mix;
            }

            // Stage 3: Crossfeed (clickless wet/dry + clickless model crossfade)
            if (run_crossfeed || self.current_crossfeed_mix > 1e-6) && ch_count == 2 {
                self.current_crossfeed_mix += (target_cross_mix - self.current_crossfeed_mix) * ramp;
                if self.current_crossfeed_mix <= 1e-6 && target_cross_mix == 0.0 {
                    self.current_crossfeed_mix = 0.0;
                    self.cross_primary.reset();
                    self.cross_fade_old.reset();
                    self.cross_switch_fade = 0.0;
                } else {
                    let in_l = self.frame_work[0];
                    let in_r = self.frame_work[1];
                    let (mut wet_l, mut wet_r) = self.cross_primary.process_stereo(in_l, in_r);
                    if self.cross_switch_fade > 1e-6 {
                        let (old_l, old_r) = self.cross_fade_old.process_stereo(in_l, in_r);
                        let f = self.cross_switch_fade;
                        wet_l = wet_l + (old_l - wet_l) * f;
                        wet_r = wet_r + (old_r - wet_r) * f;
                        self.cross_switch_fade += (0.0 - self.cross_switch_fade) * ramp;
                        if self.cross_switch_fade <= 1e-6 {
                            self.cross_switch_fade = 0.0;
                            self.cross_fade_old.reset();
                        }
                    }
                    let mix = self.current_crossfeed_mix;
                    self.frame_work[0] = in_l + (wet_l - in_l) * mix;
                    self.frame_work[1] = in_r + (wet_r - in_r) * mix;
                }
            }

            // Stage 4: Smooth Balance, Polarity Invert & Mono Fold
            self.current_left_gain += (target_left - self.current_left_gain) * ramp;
            self.current_right_gain += (target_right - self.current_right_gain) * ramp;
            if (target_left - self.current_left_gain).abs() < 1e-7 {
                self.current_left_gain = target_left;
            }
            if (target_right - self.current_right_gain).abs() < 1e-7 {
                self.current_right_gain = target_right;
            }
            self.current_mono_mix += (target_mono_mix - self.current_mono_mix) * ramp;
            if (target_mono_mix - self.current_mono_mix).abs() < 1e-7 {
                self.current_mono_mix = target_mono_mix;
            }

            if ch_count >= 2 {
                let mut l = self.frame_work[0] * self.current_left_gain;
                let mut r = self.frame_work[1] * self.current_right_gain;
                if self.current_mono_mix > 1e-7 {
                    let m = 0.5 * (l + r);
                    l += (m - l) * self.current_mono_mix;
                    r += (m - r) * self.current_mono_mix;
                }
                self.frame_work[0] = l;
                self.frame_work[1] = r;
            } else {
                self.frame_work[0] *= self.current_left_gain;
            }

            // Stage 4.5: Classical Night DRC (Unified RMS soft-knee + smooth wet/dry mix)
            self.current_drc_mix += (target_drc_mix - self.current_drc_mix) * ramp;
            if (target_drc_mix - self.current_drc_mix).abs() < 1e-6 {
                self.current_drc_mix = target_drc_mix;
            }
            if self.current_drc_mix > 1e-6 && self.drc_ratio > 1.001 {
                let mut inst_sq = 0.0f64;
                for c in 0..ch_count {
                    let sq = self.frame_work[c] * self.frame_work[c];
                    if sq > inst_sq {
                        inst_sq = sq;
                    }
                }
                let coeff = if inst_sq > self.drc_rms_sq {
                    self.drc_attack_coeff
                } else {
                    self.drc_release_coeff
                };
                self.drc_rms_sq += coeff * (inst_sq - self.drc_rms_sq);
                if !self.drc_rms_sq.is_finite() || self.drc_rms_sq < 1e-24 {
                    self.drc_rms_sq = 0.0;
                }
                let env_db = 10.0 * self.drc_rms_sq.max(1e-12).log10();
                const THRESH_DB: f64 = -24.0;
                const KNEE_DB: f64 = 12.0;
                let out_db = if 2.0 * (env_db - THRESH_DB) < -KNEE_DB {
                    env_db
                } else if 2.0 * (env_db - THRESH_DB).abs() <= KNEE_DB {
                    let d = env_db - THRESH_DB + KNEE_DB * 0.5;
                    env_db + ((1.0 / self.drc_ratio) - 1.0) * (d * d) / (2.0 * KNEE_DB)
                } else {
                    THRESH_DB + (env_db - THRESH_DB) / self.drc_ratio
                };
                let drc_gain = 10.0_f64.powf(((out_db - env_db) + self.drc_makeup_db) / 20.0);
                let eff_drc_gain = 1.0 + (drc_gain - 1.0) * self.current_drc_mix;
                for c in 0..ch_count {
                    self.frame_work[c] *= eff_drc_gain;
                }
            } else if target_drc_mix == 0.0 && self.current_drc_mix <= 1e-6 {
                self.drc_rms_sq = 0.0;
            }

            // Gain-matched A/B blend
            if self.current_ab_mix > 1e-6 {
                let ab_m = self.current_ab_mix;
                for c in 0..ch_count {
                    self.frame_work[c] += (self.ab_work[c] - self.frame_work[c]) * ab_m;
                }
            }

            // Stage 5: 3ms Lookahead 4x True Peak Limiter (zero-pop mix out, completely transparent when OFF)
            if need_limiter_loop {
                let mut future_peak = 0.0f64;
                let write_pos = self.tp_pos;
                for c in 0..ch_count {
                    let sample = self.frame_work[c];
                    self.dry_work[c] = sample;
                    let delayed = self.limiter_delay_buf[c][self.limiter_delay_pos];
                    self.limiter_delay_buf[c][self.limiter_delay_pos] = sample;
                    let tp = self.estimate_true_peak(sample, c, write_pos);
                    let peak = tp.max(sample.abs());
                    if peak > future_peak {
                        future_peak = peak;
                    }
                    self.frame_work[c] = delayed;
                }
                if future_peak > 1.0 {
                    self.true_peak_clip_count += 1;
                }
                self.tp_pos = (write_pos + 1) % TRUE_PEAK_TAPS;
                self.limiter_delay_pos = (self.limiter_delay_pos + 1) % self.limiter_delay_samples;
                if self.limiter_buffered_frames < self.limiter_delay_samples {
                    self.limiter_buffered_frames += 1;
                }

                let window_peak = self.push_limiter_peak(future_peak);
                let mut delayed_peak = 0.0f64;
                for c in 0..ch_count {
                    delayed_peak = delayed_peak.max(self.frame_work[c].abs());
                }
                let max_peak = window_peak.max(delayed_peak);
                let raw_gain = if max_peak > self.limiter_ceiling_linear {
                    self.limiter_ceiling_linear / max_peak
                } else {
                    1.0
                };
                self.limiter_release_env = if raw_gain < self.limiter_release_env {
                    raw_gain
                } else {
                    self.limiter_release_env * self.limiter_release_coeff
                        + raw_gain * (1.0 - self.limiter_release_coeff)
                };
                self.limiter_avg_sum -= self.limiter_avg_buf[self.limiter_avg_pos];
                self.limiter_avg_buf[self.limiter_avg_pos] = self.limiter_release_env;
                self.limiter_avg_sum += self.limiter_release_env;
                self.limiter_avg_pos = (self.limiter_avg_pos + 1) % self.limiter_delay_samples;
                if self.limiter_avg_pos == 0 {
                    self.limiter_avg_sum = self.limiter_avg_buf[..self.limiter_delay_samples]
                        .iter()
                        .sum();
                }
                let smooth_gain =
                    (self.limiter_avg_sum / self.limiter_delay_samples as f64).clamp(0.0, 1.0);

                if run_limiter {
                    if self.limiter_buffered_frames >= self.limiter_delay_samples
                        && self.current_limiter_mix < 1.0
                    {
                        self.current_limiter_mix += (1.0 - self.current_limiter_mix) * ramp;
                        if 1.0 - self.current_limiter_mix < 1e-6 {
                            self.current_limiter_mix = 1.0;
                        }
                    }
                } else {
                    self.current_limiter_mix += (0.0 - self.current_limiter_mix) * ramp;
                    if self.current_limiter_mix <= 1e-6 {
                        self.current_limiter_mix = 0.0;
                    }
                }

                if smooth_gain < 1.0 && self.current_limiter_mix > 1e-6 && smooth_gain < self.min_limiter_gain {
                    self.min_limiter_gain = smooth_gain;
                }
                if self.current_limiter_mix > 1e-6 {
                    let post_tp = (max_peak * smooth_gain).min(self.limiter_ceiling_linear);
                    if post_tp > self.peak_true_peak_linear {
                        self.peak_true_peak_linear = post_tp;
                    }
                } else {
                    let mut pre_tp = 0.0f64;
                    for c in 0..ch_count {
                        pre_tp = pre_tp.max(self.dry_work[c].abs());
                    }
                    if pre_tp > self.peak_true_peak_linear {
                        self.peak_true_peak_linear = pre_tp;
                    }
                }

                let l_mix = self.current_limiter_mix;
                for c in 0..ch_count {
                    let limited = soft_limit_sample(
                        self.frame_work[c] * smooth_gain,
                        self.limiter_ceiling_linear,
                    );
                    let out = if l_mix >= 1.0 - 1e-7 {
                        limited
                    } else if l_mix <= 1e-7 {
                        let d = self.dry_work[c];
                        if run_limiter {
                            soft_limit_sample(d, self.limiter_ceiling_linear)
                        } else {
                            d
                        }
                    } else {
                        let d = self.dry_work[c];
                        let safe_d = if run_limiter {
                            soft_limit_sample(d, self.limiter_ceiling_linear)
                        } else {
                            d
                        };
                        safe_d + (limited - safe_d) * l_mix
                    };
                    interleaved[base + c] = out;
                }
            } else {
                let mut frame_tp = 0.0f64;
                let write_pos = self.tp_pos;
                for c in 0..ch_count {
                    let v = self.frame_work[c];
                    let tp = self.estimate_true_peak(v, c, write_pos);
                    frame_tp = frame_tp.max(v.abs()).max(tp);
                    interleaved[base + c] = v;
                }
                self.tp_pos = (write_pos + 1) % TRUE_PEAK_TAPS;
                if frame_tp > 1.0 {
                    self.true_peak_clip_count += 1;
                }
                if frame_tp > self.peak_true_peak_linear {
                    self.peak_true_peak_linear = frame_tp;
                }
            }
        }

        if !run_limiter && self.current_limiter_mix <= 1e-6 && self.limiter_buffered_frames > 0 {
            self.reset_limiter_state();
            self.current_limiter_mix = 0.0;
        }
        self.prune_settled_surplus_biquads();
    }

    // -------------------------------------------------------------------------
    // Individual modular stage processors (used by Desktop when interleaving
    // Desktop-only nodes such as ISO 226, Partitioned FIR, Fractional Delay,
    // and Master Digital Volume).
    // -------------------------------------------------------------------------

    pub fn process_biquad_f64(&mut self, interleaved: &mut [f64], frames: usize) {
        let ch_count = self.channels;
        if frames == 0 || ch_count == 0 || interleaved.len() < frames * ch_count {
            return;
        }
        if self.active_biquad_count == 0 {
            return;
        }
        for frame in 0..frames {
            let base = frame * ch_count;
            for idx in 0..self.active_biquad_count {
                self.biquad_slots[idx].advance_frame_ramp();
            }
            for c in 0..ch_count {
                let mut x = interleaved[base + c];
                for idx in 0..self.active_biquad_count {
                    x = self.biquad_slots[idx].process_sample(x, c);
                }
                interleaved[base + c] = x;
            }
        }
        self.prune_settled_surplus_biquads();
    }

    pub fn process_crossfeed_f64(
        &mut self,
        interleaved: &mut [f64],
        frames: usize,
        crossfeed_active: bool,
    ) {
        let ch_count = self.channels;
        if frames == 0 || ch_count != 2 || interleaved.len() < frames * 2 {
            return;
        }
        let target_mix = if crossfeed_active { 1.0 } else { 0.0 };
        if !self.has_processed_samples {
            self.current_crossfeed_mix = target_mix;
        }
        if !crossfeed_active && self.current_crossfeed_mix <= 1e-6 {
            return;
        }
        let ramp = self.ramp_coeff;
        for frame in 0..frames {
            let base = frame * 2;
            self.current_crossfeed_mix += (target_mix - self.current_crossfeed_mix) * ramp;
            if self.current_crossfeed_mix <= 1e-6 && target_mix == 0.0 {
                self.current_crossfeed_mix = 0.0;
                self.cross_primary.reset();
                self.cross_fade_old.reset();
                self.cross_switch_fade = 0.0;
                continue;
            }
            let in_l = interleaved[base];
            let in_r = interleaved[base + 1];
            let (mut wet_l, mut wet_r) = self.cross_primary.process_stereo(in_l, in_r);
            if self.cross_switch_fade > 1e-6 {
                let (old_l, old_r) = self.cross_fade_old.process_stereo(in_l, in_r);
                let f = self.cross_switch_fade;
                wet_l += (old_l - wet_l) * f;
                wet_r += (old_r - wet_r) * f;
                self.cross_switch_fade += (0.0 - self.cross_switch_fade) * ramp;
                if self.cross_switch_fade <= 1e-6 {
                    self.cross_switch_fade = 0.0;
                    self.cross_fade_old.reset();
                }
            }
            let mix = self.current_crossfeed_mix;
            interleaved[base] = in_l + (wet_l - in_l) * mix;
            interleaved[base + 1] = in_r + (wet_r - in_r) * mix;
        }
    }

    pub fn process_night_drc_f64(
        &mut self,
        interleaved: &mut [f64],
        frames: usize,
        drc_active: bool,
    ) {
        let ch_count = self.channels;
        if frames == 0 || ch_count == 0 || interleaved.len() < frames * ch_count {
            return;
        }
        let target_mix = if drc_active && self.drc_ratio > 1.001 {
            1.0
        } else {
            0.0
        };
        if !self.has_processed_samples {
            self.current_drc_mix = target_mix;
        }
        if target_mix == 0.0 && self.current_drc_mix <= 1e-6 {
            self.drc_rms_sq = 0.0;
            return;
        }
        let ramp = self.ramp_coeff;
        for frame in 0..frames {
            let base = frame * ch_count;
            self.current_drc_mix += (target_mix - self.current_drc_mix) * ramp;
            if (target_mix - self.current_drc_mix).abs() < 1e-6 {
                self.current_drc_mix = target_mix;
            }
            if self.current_drc_mix <= 1e-6 || self.drc_ratio <= 1.001 {
                self.drc_rms_sq = 0.0;
                continue;
            }
            let mut inst_sq = 0.0f64;
            for c in 0..ch_count {
                let s = interleaved[base + c];
                let sq = s * s;
                if sq > inst_sq {
                    inst_sq = sq;
                }
            }
            let coeff = if inst_sq > self.drc_rms_sq {
                self.drc_attack_coeff
            } else {
                self.drc_release_coeff
            };
            self.drc_rms_sq += coeff * (inst_sq - self.drc_rms_sq);
            if !self.drc_rms_sq.is_finite() || self.drc_rms_sq < 1e-24 {
                self.drc_rms_sq = 0.0;
            }
            let env_db = 10.0 * self.drc_rms_sq.max(1e-12).log10();
            const THRESH_DB: f64 = -24.0;
            const KNEE_DB: f64 = 12.0;
            let out_db = if 2.0 * (env_db - THRESH_DB) < -KNEE_DB {
                env_db
            } else if 2.0 * (env_db - THRESH_DB).abs() <= KNEE_DB {
                let d = env_db - THRESH_DB + KNEE_DB * 0.5;
                env_db + ((1.0 / self.drc_ratio) - 1.0) * (d * d) / (2.0 * KNEE_DB)
            } else {
                THRESH_DB + (env_db - THRESH_DB) / self.drc_ratio
            };
            let drc_gain = 10.0_f64.powf(((out_db - env_db) + self.drc_makeup_db) / 20.0);
            let eff_gain = 1.0 + (drc_gain - 1.0) * self.current_drc_mix;
            for c in 0..ch_count {
                interleaved[base + c] *= eff_gain;
            }
        }
    }

    pub fn process_limiter_f64(
        &mut self,
        interleaved: &mut [f64],
        frames: usize,
        run_limiter: bool,
    ) {
        let ch_count = self.channels;
        if frames == 0 || ch_count == 0 || interleaved.len() < frames * ch_count {
            return;
        }
        if !self.has_processed_samples {
            self.current_limiter_mix = if run_limiter { 1.0 } else { 0.0 };
            self.has_processed_samples = true;
        }
        let need_limiter_loop = run_limiter || self.current_limiter_mix > 1e-6;
        let ramp = self.ramp_coeff;

        if !need_limiter_loop {
            for frame in 0..frames {
                let base = frame * ch_count;
                let mut frame_tp = 0.0f64;
                let write_pos = self.tp_pos;
                for c in 0..ch_count {
                    let v = interleaved[base + c];
                    let safe = if v.is_finite() { v } else { 0.0 };
                    let tp = self.estimate_true_peak(safe, c, write_pos);
                    frame_tp = frame_tp.max(safe.abs()).max(tp);
                    interleaved[base + c] = safe;
                }
                self.tp_pos = (write_pos + 1) % TRUE_PEAK_TAPS;
                if frame_tp > 1.0 {
                    self.true_peak_clip_count += 1;
                }
                if frame_tp > self.peak_true_peak_linear {
                    self.peak_true_peak_linear = frame_tp;
                }
            }
            return;
        }

        for frame in 0..frames {
            let base = frame * ch_count;
            let mut future_peak = 0.0f64;
            let write_pos = self.tp_pos;
            for c in 0..ch_count {
                let raw = interleaved[base + c];
                let sample = if raw.is_finite() { raw } else { 0.0 };
                self.dry_work[c] = sample;
                let delayed = self.limiter_delay_buf[c][self.limiter_delay_pos];
                self.limiter_delay_buf[c][self.limiter_delay_pos] = sample;
                let tp = self.estimate_true_peak(sample, c, write_pos);
                let peak = tp.max(sample.abs());
                if peak > future_peak {
                    future_peak = peak;
                }
                self.frame_work[c] = delayed;
            }
            if future_peak > 1.0 {
                self.true_peak_clip_count += 1;
            }
            self.tp_pos = (write_pos + 1) % TRUE_PEAK_TAPS;
            self.limiter_delay_pos = (self.limiter_delay_pos + 1) % self.limiter_delay_samples;
            if self.limiter_buffered_frames < self.limiter_delay_samples {
                self.limiter_buffered_frames += 1;
            }
            let window_peak = self.push_limiter_peak(future_peak);
            let mut delayed_peak = 0.0f64;
            for c in 0..ch_count {
                delayed_peak = delayed_peak.max(self.frame_work[c].abs());
            }
            let max_peak = window_peak.max(delayed_peak);
            let raw_gain = if max_peak > self.limiter_ceiling_linear {
                self.limiter_ceiling_linear / max_peak
            } else {
                1.0
            };
            self.limiter_release_env = if raw_gain < self.limiter_release_env {
                raw_gain
            } else {
                self.limiter_release_env * self.limiter_release_coeff
                    + raw_gain * (1.0 - self.limiter_release_coeff)
            };
            self.limiter_avg_sum -= self.limiter_avg_buf[self.limiter_avg_pos];
            self.limiter_avg_buf[self.limiter_avg_pos] = self.limiter_release_env;
            self.limiter_avg_sum += self.limiter_release_env;
            self.limiter_avg_pos = (self.limiter_avg_pos + 1) % self.limiter_delay_samples;
            if self.limiter_avg_pos == 0 {
                self.limiter_avg_sum = self.limiter_avg_buf[..self.limiter_delay_samples]
                    .iter()
                    .sum();
            }
            let smooth_gain =
                (self.limiter_avg_sum / self.limiter_delay_samples as f64).clamp(0.0, 1.0);

            if run_limiter {
                if self.limiter_buffered_frames >= self.limiter_delay_samples
                    && self.current_limiter_mix < 1.0
                {
                    self.current_limiter_mix += (1.0 - self.current_limiter_mix) * ramp;
                    if 1.0 - self.current_limiter_mix < 1e-6 {
                        self.current_limiter_mix = 1.0;
                    }
                }
            } else {
                self.current_limiter_mix += (0.0 - self.current_limiter_mix) * ramp;
                if self.current_limiter_mix <= 1e-6 {
                    self.current_limiter_mix = 0.0;
                }
            }

            if smooth_gain < 1.0 && self.current_limiter_mix > 1e-6 && smooth_gain < self.min_limiter_gain {
                self.min_limiter_gain = smooth_gain;
            }
            if self.current_limiter_mix > 1e-6 {
                let post_tp = (max_peak * smooth_gain).min(self.limiter_ceiling_linear);
                if post_tp > self.peak_true_peak_linear {
                    self.peak_true_peak_linear = post_tp;
                }
            }

            let l_mix = self.current_limiter_mix;
            for c in 0..ch_count {
                let limited = soft_limit_sample(
                    self.frame_work[c] * smooth_gain,
                    self.limiter_ceiling_linear,
                );
                interleaved[base + c] = if l_mix >= 1.0 - 1e-7 {
                    limited
                } else if l_mix <= 1e-7 {
                    let d = self.dry_work[c];
                    if run_limiter {
                        soft_limit_sample(d, self.limiter_ceiling_linear)
                    } else {
                        d
                    }
                } else {
                    let d = self.dry_work[c];
                    let safe_d = if run_limiter {
                        soft_limit_sample(d, self.limiter_ceiling_linear)
                    } else {
                        d
                    };
                    safe_d + (limited - safe_d) * l_mix
                };
            }
        }
        if !run_limiter && self.current_limiter_mix <= 1e-6 && self.limiter_buffered_frames > 0 {
            self.reset_limiter_state();
            self.current_limiter_mix = 0.0;
        }
    }

    /// Drains up to `max_frames` remaining inside the 3 ms lookahead limiter buffer at EOF.
    /// Zero heap allocations. Returns actual frames drained.
    pub fn drain_limiter_f64(&mut self, out: &mut [f64], max_frames: usize) -> usize {
        let ch_count = self.channels;
        if self.limiter_buffered_frames == 0 || max_frames == 0 || ch_count == 0 {
            return 0;
        }
        let cap_frames = (out.len() / ch_count).min(max_frames);
        let frames_to_drain = self.limiter_buffered_frames.min(cap_frames);
        for f in 0..frames_to_drain {
            let fade = 1.0 - ((f as f64) + 1.0) / (frames_to_drain as f64);
            let base = f * ch_count;
            for c in 0..ch_count {
                let delayed = self.limiter_delay_buf[c][self.limiter_delay_pos];
                self.limiter_delay_buf[c][self.limiter_delay_pos] = 0.0;
                let s = if self.config.limiter_enabled {
                    soft_limit_sample(delayed * self.limiter_release_env, self.limiter_ceiling_linear)
                } else {
                    delayed
                };
                out[base + c] = s * fade;
            }
            self.limiter_delay_pos = (self.limiter_delay_pos + 1) % self.limiter_delay_samples;
        }
        self.limiter_buffered_frames -= frames_to_drain;
        if self.limiter_buffered_frames == 0 {
            self.reset_limiter_state();
        }
        frames_to_drain
    }

    pub fn is_settling(&self) -> bool {
        if !self.has_processed_samples {
            return false;
        }
        for i in 0..self.active_biquad_count {
            if self.biquad_slots[i].ramp_remaining > 0 {
                return true;
            }
        }
        self.current_crossfeed_mix > 1e-6
            || self.cross_switch_fade > 1e-6
            || (self.current_left_gain - 1.0).abs() > 1e-6
            || (self.current_right_gain - 1.0).abs() > 1e-6
            || self.current_mono_mix > 1e-6
            || self.current_ab_mix > 1e-6
            || self.current_drc_mix > 1e-6
            || (!self.config.limiter_enabled && self.current_limiter_mix > 1e-6)
    }

    pub fn mark_processed(&mut self) {
        self.has_processed_samples = true;
    }

    fn prune_settled_surplus_biquads(&mut self) {
        while self.active_biquad_count > self.prev_band_count {
            let last = self.active_biquad_count - 1;
            if self.biquad_slots[last].is_steady_identity {
                self.biquad_slots[last] = BiquadSlot::default();
                self.active_biquad_count -= 1;
            } else {
                break;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn limiter_off_is_transparent_above_0965() {
        let mut engine = TonewiseRtDspEngine::new(48000, 2);
        engine.configure(RtDspConfig {
            enabled: false,
            limiter_enabled: false,
            ..Default::default()
        });
        let frames = 256usize;
        let mut buf = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = 0.99 * (2.0 * PI * 1000.0 * (f as f64) / 48000.0).sin();
            buf[f * 2] = v;
            buf[f * 2 + 1] = v;
        }
        let orig = buf.clone();
        engine.process_full_f64(&mut buf, frames, 0.0);
        for (a, b) in buf.iter().zip(orig.iter()) {
            assert!((a - b).abs() < 1e-12, "limiter OFF modified sample: {a} vs {b}");
        }
    }

    #[test]
    fn bs2b_crossfeed_keeps_mono_center_flat() {
        for model in [CrossfeedModel::Bs2bCmoy, CrossfeedModel::Bs2bJmeier] {
            let mut engine = TonewiseRtDspEngine::new(48000, 2);
            engine.configure(RtDspConfig {
                enabled: true,
                crossfeed_enabled: true,
                crossfeed_model: model,
                limiter_enabled: false,
                ..Default::default()
            });
            let measure = |eng: &mut TonewiseRtDspEngine, freq_hz: f64| -> f64 {
                eng.reset_state();
                let frames = 4096usize;
                let mut buf = vec![0.0f64; frames * 2];
                for f in 0..frames {
                    let s = 0.4 * (2.0 * PI * freq_hz * (f as f64) / 48000.0).sin();
                    buf[f * 2] = s;
                    buf[f * 2 + 1] = s;
                }
                eng.process_full_f64(&mut buf, frames, 0.0);
                let mut sq = 0.0;
                for f in frames / 2..frames {
                    sq += buf[f * 2] * buf[f * 2];
                }
                (sq / (frames / 2) as f64).sqrt()
            };
            let rms_low = measure(&mut engine, 80.0);
            let rms_high = measure(&mut engine, 6000.0);
            let diff_db = 20.0 * (rms_low / rms_high).log10();
            assert!(
                diff_db.abs() < 0.6,
                "model={model:?} mono tilt too large: {diff_db:.3} dB"
            );
        }
    }

    #[test]
    fn toggling_limiter_off_mid_stream_has_zero_3ms_delay_pop() {
        let mut engine = TonewiseRtDspEngine::new(48000, 2);
        engine.configure(RtDspConfig {
            enabled: true,
            limiter_enabled: true,
            limiter_ceiling_db: -0.2,
            ..Default::default()
        });
        let frames = 512usize;
        let mut buf1 = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = 0.5 * (2.0 * PI * 120.0 * (f as f64) / 48000.0).sin();
            buf1[f * 2] = v;
            buf1[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut buf1, frames, 0.0);
        let prev_l = buf1[buf1.len() - 2];

        engine.configure(RtDspConfig {
            enabled: false,
            limiter_enabled: false,
            ..Default::default()
        });
        let mut buf2 = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = 0.5 * (2.0 * PI * 120.0 * ((frames + f) as f64) / 48000.0).sin();
            buf2[f * 2] = v;
            buf2[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut buf2, frames, 0.0);
        let jump = (buf2[0] - prev_l).abs();
        assert!(jump < 0.04, "expected clickless limiter off ramp, got jump={jump:.5}");
    }
}

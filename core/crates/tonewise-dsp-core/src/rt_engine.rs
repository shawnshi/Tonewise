use crate::{
    BiquadFilter, ChannelScope, FilterKind, auto_eq::compute_cascade_peak_boost_db,
    fir_convolver::RustPartitionedFirConvolver, iso226::Iso226ContourProcessor,
};
use std::collections::VecDeque;
use std::f64::consts::PI;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

#[inline]
fn sanitize_clamp(v: f64, lo: f64, hi: f64, fallback: f64) -> f64 {
    if v.is_finite() { v.clamp(lo, hi) } else { fallback }
}

pub const RT_MAX_BIQUADS: usize = 64;
pub const RT_MAX_CHANNELS: usize = 8;
const TRUE_PEAK_TAPS: usize = 12;
const TRUE_PEAK_HALF: usize = TRUE_PEAK_TAPS / 2;
const CROSSFEED_BUF_CAP: usize = 512;
const LIMITER_MAX_DELAY: usize = 2048;
/// 1 / sqrt(sqrt(2) - 1): scales cascaded identical 1-pole LPF corners so combined -3 dB hits target fc.
const TWO_POLE_CASCADE_CORNER_SCALE: f64 = 1.553_773_974_030_037_4;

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
    pub bands: [RtBiquadBand; RT_MAX_BIQUADS],
    pub band_count: usize,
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
            bands: [RtBiquadBand::default(); RT_MAX_BIQUADS],
            band_count: 0,
            precomputed_max_boost_db: -1.0,
            precomputed_rms_shift_db: f64::NAN,
        }
    }
}

impl RtDspConfig {
    #[inline]
    pub fn active_bands(&self) -> &[RtBiquadBand] {
        &self.bands[..self.band_count.min(RT_MAX_BIQUADS)]
    }

    pub fn set_bands(&mut self, slice: &[RtBiquadBand]) {
        let count = slice.len().min(RT_MAX_BIQUADS);
        self.bands[..count].copy_from_slice(&slice[..count]);
        self.band_count = count;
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

    fn unity_at(kind: FilterKind, freq_hz: f64, q: f64, sample_rate_hz: f64) -> Self {
        let fs = sample_rate_hz.max(8000.0);
        let fc = (if freq_hz.is_finite() { freq_hz } else { 1000.0 }).clamp(10.0, fs * 0.49);
        let qq = (if q.is_finite() { q } else { 0.707 }).clamp(0.05, 30.0);
        let w0 = 2.0 * PI * fc / fs;
        let (sin_w0, cos_w0) = w0.sin_cos();
        let alpha = sin_w0 / (2.0 * qq);
        let (a0, a1, a2) = match kind {
            FilterKind::Peaking => (1.0 + alpha, -2.0 * cos_w0, 1.0 - alpha),
            FilterKind::LowShelf => (2.0 + 2.0 * alpha, -4.0 * cos_w0, 2.0 - 2.0 * alpha),
            FilterKind::HighShelf => (2.0 + 2.0 * alpha, -4.0 * cos_w0, 2.0 - 2.0 * alpha),
            FilterKind::LowPass | FilterKind::HighPass | FilterKind::Notch => {
                return Self::IDENTITY;
            }
        };
        let inv_a0 = if a0.abs() > 1e-18 { 1.0 / a0 } else { 1.0 };
        Self {
            b0: 1.0,
            b1: a1 * inv_a0,
            b2: a2 * inv_a0,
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
    kind: FilterKind,
    freq_hz: f64,
    q: f64,
    snap_to_identity_after_ramp: bool,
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
            kind: FilterKind::Peaking,
            freq_hz: 1000.0,
            q: 1.41,
            snap_to_identity_after_ramp: false,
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
    fn is_shelf_or_peaking(kind: FilterKind) -> bool {
        matches!(kind, FilterKind::Peaking | FilterKind::LowShelf | FilterKind::HighShelf)
    }

    fn set_target_band(
        &mut self,
        target: NormCoeffs,
        channel: ChannelScope,
        kind: FilterKind,
        freq_hz: f64,
        q: f64,
        sample_rate_hz: f64,
        ramp_frames: usize,
        smooth: bool,
    ) {
        let target_is_id = target.is_identity();
        self.active = true;
        if !smooth || ramp_frames <= 1 {
            self.channel = channel;
            self.kind = kind;
            self.freq_hz = freq_hz;
            self.q = q;
            self.cur = target;
            self.target = target;
            self.snap_to_identity_after_ramp = false;
            self.ramp_remaining = 0;
            self.is_steady_identity = target_is_id;
            if target_is_id {
                self.z1 = [0.0; RT_MAX_CHANNELS];
                self.z2 = [0.0; RT_MAX_CHANNELS];
            }
            return;
        }

        // Prevent pole collapse when enabling/disabling Peaking/LowShelf/HighShelf filters:
        // linear interpolation between RBJ poles and IDENTITY (0,0) collapses 98% of a low shelf
        // on Sample 1. Instead, ramp to/from the 0 dB unity allpass pole/zero pair at the same (fc, q).
        let (eff_target, snap_after) = if target_is_id
            && !self.is_steady_identity
            && Self::is_shelf_or_peaking(self.kind)
        {
            (
                NormCoeffs::unity_at(self.kind, self.freq_hz, self.q, sample_rate_hz),
                true,
            )
        } else {
            if !target_is_id && self.is_steady_identity && Self::is_shelf_or_peaking(kind) {
                self.cur = NormCoeffs::unity_at(kind, freq_hz, q, sample_rate_hz);
                self.z1 = [0.0; RT_MAX_CHANNELS];
                self.z2 = [0.0; RT_MAX_CHANNELS];
                self.channel = channel;
            }
            (target, false)
        };

        if !target_is_id {
            self.channel = channel;
            self.kind = kind;
            self.freq_hz = freq_hz;
            self.q = q;
        }
        self.target = eff_target;
        self.snap_to_identity_after_ramp = snap_after;
        let inv = 1.0 / (ramp_frames as f64);
        self.step = NormCoeffs {
            b0: (eff_target.b0 - self.cur.b0) * inv,
            b1: (eff_target.b1 - self.cur.b1) * inv,
            b2: (eff_target.b2 - self.cur.b2) * inv,
            a1: (eff_target.a1 - self.cur.a1) * inv,
            a2: (eff_target.a2 - self.cur.a2) * inv,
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
                if self.snap_to_identity_after_ramp {
                    self.cur = NormCoeffs::IDENTITY;
                    self.target = NormCoeffs::IDENTITY;
                    self.snap_to_identity_after_ramp = false;
                    self.is_steady_identity = true;
                    self.z1 = [0.0; RT_MAX_CHANNELS];
                    self.z2 = [0.0; RT_MAX_CHANNELS];
                } else {
                    self.cur = self.target;
                    self.is_steady_identity = self.target.is_identity();
                    if self.is_steady_identity {
                        self.z1 = [0.0; RT_MAX_CHANNELS];
                        self.z2 = [0.0; RT_MAX_CHANNELS];
                    }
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
    // Strictly linear & 0.000% THD below ceiling; only catch samples strictly exceeding ceiling.
    if normalized > c {
        c
    } else if normalized < -c {
        -c
    } else {
        normalized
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

/// Computes exact ITU-R BS.1770-4 K-weighting filter coefficients for any sample rate >= 8 kHz.
fn bs1770_k_weighting_coeffs(fs: f64) -> (NormCoeffs, NormCoeffs) {
    // Stage 1: Head acoustics high-shelf (Brecht De Man 2018 / ITU-R BS.1770-4 bilinear transform)
    let f0_hs = 1681.974450955533_f64.clamp(100.0, fs * 0.45);
    let q_hs = 0.7071752369554196_f64;
    let db_hs = 3.999843853973347_f64;
    let k_hs = (PI * f0_hs / fs).tan();
    let vh = 10.0_f64.powf(db_hs / 20.0);
    let vb = vh.powf(0.4996667741545416);
    let a0_hs = 1.0 + k_hs / q_hs + k_hs * k_hs;
    let hs = NormCoeffs {
        b0: (vh + vb * k_hs / q_hs + k_hs * k_hs) / a0_hs,
        b1: 2.0 * (k_hs * k_hs - vh) / a0_hs,
        b2: (vh - vb * k_hs / q_hs + k_hs * k_hs) / a0_hs,
        a1: 2.0 * (k_hs * k_hs - 1.0) / a0_hs,
        a2: (1.0 - k_hs / q_hs + k_hs * k_hs) / a0_hs,
    };
    // Stage 2: RLB high-pass (unnormalized numerator [1, -2, 1] per ITU-R BS.1770-4)
    let f0_hp = 38.13547087602444_f64.clamp(10.0, fs * 0.45);
    let q_hp = 0.5003270373238773_f64;
    let k_hp = (PI * f0_hp / fs).tan();
    let a0_hp = 1.0 + k_hp / q_hp + k_hp * k_hp;
    let hp = NormCoeffs {
        b0: 1.0,
        b1: -2.0,
        b2: 1.0,
        a1: 2.0 * (k_hp * k_hp - 1.0) / a0_hp,
        a2: (1.0 - k_hp / q_hp + k_hp * k_hp) / a0_hp,
    };
    (hs, hp)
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

    let (k_hs, k_hp) = bs1770_k_weighting_coeffs(fs);
    let steps = 128usize;
    let f_min = 20.0_f64.ln();
    let f_max = (20000.0_f64).min(fs * 0.45).max(100.0).ln();
    let mut weighted_power_sum = 0.0f64;
    let mut weight_sum = 0.0f64;
    for i in 0..steps {
        let freq = (f_min + (f_max - f_min) * (i as f64) / ((steps - 1) as f64)).exp();
        let kw = k_hs.magnitude_at(freq, fs) * k_hp.magnitude_at(freq, fs);
        let w = kw * kw;
        let mut mag_l = 1.0f64;
        for c in &active_left {
            mag_l *= c.magnitude_at(freq, fs);
        }
        let mut mag_r = 1.0f64;
        for c in &active_right {
            mag_r *= c.magnitude_at(freq, fs);
        }
        weighted_power_sum += w * 0.5 * (mag_l * mag_l + mag_r * mag_r);
        weight_sum += w;
    }
    let avg_power = if weight_sum > 1e-12 {
        weighted_power_sum / weight_sum
    } else {
        1.0
    };
    let rms_gain_db = 10.0 * avg_power.max(1e-6).log10();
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
        let (eff_cutoff, eff_feed_db, eff_delay_ms, two_pole) = match model {
            CrossfeedModel::Bauer => (
                sanitize_clamp(cutoff_hz, 300.0, 1500.0, 700.0),
                sanitize_clamp(feed_db, 1.0, 12.0, 4.5),
                sanitize_clamp(delay_ms, 0.05, 0.50, 0.28),
                false,
            ),
            // BS2B canonical models rely on the 1-pole LPF natural ~0.22 ms group delay
            // with zero extra delay line to prevent midrange comb-filter craters.
            CrossfeedModel::Bs2bCmoy => (700.0, 4.5, 0.0, false),
            CrossfeedModel::Bs2bJmeier => (650.0, 9.5, 0.0, false),
            CrossfeedModel::Linkwitz => (700.0, 4.5, 0.30, true),
        };
        self.two_pole = two_pole;
        let corner_hz = if two_pole {
            (eff_cutoff * TWO_POLE_CASCADE_CORNER_SCALE).min(fs * 0.45)
        } else {
            eff_cutoff.min(fs * 0.45)
        };
        self.alpha_lp = (1.0 - (-2.0 * PI * corner_hz / fs).exp()).clamp(0.001, 0.999);
        // Exact complementary high-shelf normalization for ALL 4 models:
        // direct_dc = 1 / (1 + r), feed = r / (1 + r), direct_hf = 1.0
        // => DC mono gain = 1.000 (0 dB bloat), HF mono gain = 1.000,
        //    and direct_dc > feed for every feed_db > 0 (stereo bass polarity preserved).
        let raw_feed = 10.0_f64.powf(-eff_feed_db / 20.0);
        let norm = 1.0 / (1.0 + raw_feed);
        self.direct_hf_gain = 1.0;
        self.direct_dc_gain = norm;
        self.feed_gain = raw_feed * norm;

        let lp_gd_samples = if two_pole {
            2.0 * (1.0 - self.alpha_lp) / self.alpha_lp
        } else {
            (1.0 - self.alpha_lp) / self.alpha_lp
        };
        let extra_samples = if eff_delay_ms <= 1e-6 {
            0usize
        } else {
            ((eff_delay_ms / 1000.0) * fs - lp_gd_samples)
                .round()
                .clamp(0.0, (CROSSFEED_BUF_CAP - 1) as f64) as usize
        };
        self.delay_samples = extra_samples;
        if self.delay_samples > 0 {
            self.delay_pos %= self.delay_samples;
        } else {
            self.delay_pos = 0;
        }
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

        let (delayed_l, delayed_r) = if self.delay_samples == 0 {
            (feed_src_l, feed_src_r)
        } else {
            if self.delay_pos >= self.delay_samples {
                self.delay_pos = 0;
            }
            let dr = self.delay_buf_r[self.delay_pos];
            let dl = self.delay_buf_l[self.delay_pos];
            self.delay_buf_l[self.delay_pos] = feed_src_l;
            self.delay_buf_r[self.delay_pos] = feed_src_r;
            self.delay_pos += 1;
            if self.delay_pos >= self.delay_samples {
                self.delay_pos = 0;
            }
            (dl, dr)
        };

        // Complementary direct path derived from the same filter node as feed_src
        // so L+R mono remains flat from DC through the crossover region.
        let dir_l = self.direct_dc_gain * feed_src_l + self.direct_hf_gain * (in_l - feed_src_l);
        let dir_r = self.direct_dc_gain * feed_src_r + self.direct_hf_gain * (in_r - feed_src_r);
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
    has_processed_samples: AtomicBool,
    uses_full_pipeline: AtomicBool,
    settling_flag: AtomicBool,
    ramp_coeff: f64,
    biquad_ramp_frames: usize,

    // Stage 1: Preamp + ReplayGain + Headroom + A/B bypass gain
    cached_max_boost_db: f64,
    cached_rms_shift_db: f64,
    current_stage1_linear: f64,
    last_stage1_target: f64,
    current_ab_bypass_linear: f64,
    current_ab_mix: f64,
    current_master_bypass_wet_mix: f64,

    // Stage 2: 64-bit DF2T Biquad bank (pre-allocated 64 slots)
    biquad_slots: [BiquadSlot; RT_MAX_BIQUADS],
    active_biquad_count: usize,
    prev_band_count: usize,
    any_biquad_ramping: bool,

    // Stage 2.5: Optional Uniform Partitioned FFT Convolver (AutoEQ FIR / Room Correction)
    fir: Option<RustPartitionedFirConvolver>,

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

    // Stage 4.5: Unified RMS Classical Night DRC (120 Hz sidechain HPF, symmetric RMS, dB smoother, silence gate)
    drc_rms_sq: f64,
    drc_rms_coeff: f64,
    drc_attack_coeff: f64,
    drc_release_coeff: f64,
    drc_sc_hp_coeff: f64,
    drc_sc_hp_prev_x: [f64; RT_MAX_CHANNELS],
    drc_sc_hp_prev_y: [f64; RT_MAX_CHANNELS],
    drc_ratio: f64,
    drc_makeup_db: f64,
    drc_cur_ratio: f64,
    drc_cur_makeup_db: f64,
    drc_gr_db_env: f64,
    drc_makeup_db_env: f64,
    current_drc_mix: f64,
    drc_ctrl_counter: usize,
    drc_gain_cur: f64,
    drc_gain_step: f64,

    // Stage 4.85: ISO 226:2023 Dynamic Equal-Loudness Contour (95 Hz / 175 Hz / 11 kHz)
    iso226: Iso226ContourProcessor,

    // Stage 5: 3ms Lookahead + FIR-delay-compensated 4x Oversampled True Peak Limiter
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
    limiter_release_fast: f64,
    limiter_release_slow: f64,
    limiter_release_fast_coeff: f64,
    limiter_release_slow_coeff: f64,
    limiter_slow_attack_coeff: f64,
    limiter_ceiling_linear: f64,
    current_limiter_mix: f64,

    // Doubled history buffer eliminates wraparound branch inside 12-tap FIR
    tp_table: &'static [[f64; TRUE_PEAK_TAPS]; 3],
    tp_hist: [[f64; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS],
    tp_pos: usize,
    tp_post_hist: [[f64; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS],
    tp_post_pos: usize,
    peak_true_peak_linear_bits: AtomicU64,
    min_limiter_gain_bits: AtomicU64,
    true_peak_clip_count: AtomicU64,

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
        let limiter_attack_samples =
            ((0.003 * fs).round() as usize).clamp(8, LIMITER_MAX_DELAY - TRUE_PEAK_HALF);
        let limiter_delay_samples = limiter_attack_samples + TRUE_PEAK_HALF;

        let mut engine = Self {
            sample_rate_hz: sr,
            channels: ch,
            config: RtDspConfig::default(),
            has_processed_samples: AtomicBool::new(false),
            uses_full_pipeline: AtomicBool::new(false),
            settling_flag: AtomicBool::new(false),
            ramp_coeff: 1.0 - (-1.0 / (0.012 * fs)).exp(),
            biquad_ramp_frames: ((0.015 * fs).round() as usize).clamp(32, 4096),
            cached_max_boost_db: 0.0,
            cached_rms_shift_db: 0.0,
            current_stage1_linear: 1.0,
            last_stage1_target: 1.0,
            current_ab_bypass_linear: 1.0,
            current_ab_mix: 0.0,
            current_master_bypass_wet_mix: 0.0,
            biquad_slots: [BiquadSlot::default(); RT_MAX_BIQUADS],
            active_biquad_count: 0,
            prev_band_count: 0,
            any_biquad_ramping: false,
            fir: None,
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
            drc_rms_coeff: 1.0 - (-1.0 / (0.025 * fs)).exp(),
            drc_attack_coeff: 1.0 - (-1.0 / (0.015 * fs)).exp(),
            drc_release_coeff: 1.0 - (-1.0 / (0.400 * fs)).exp(),
            drc_sc_hp_coeff: (-2.0 * PI * 120.0 / fs).exp().clamp(0.0, 0.9999),
            drc_sc_hp_prev_x: [0.0; RT_MAX_CHANNELS],
            drc_sc_hp_prev_y: [0.0; RT_MAX_CHANNELS],
            drc_ratio: 1.0,
            drc_makeup_db: 0.0,
            drc_cur_ratio: 1.0,
            drc_cur_makeup_db: 0.0,
            drc_gr_db_env: 0.0,
            drc_makeup_db_env: 0.0,
            current_drc_mix: 0.0,
            drc_ctrl_counter: 0,
            drc_gain_cur: 1.0,
            drc_gain_step: 0.0,
            iso226: Iso226ContourProcessor::new(fs),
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
            limiter_release_fast: 1.0,
            limiter_release_slow: 1.0,
            limiter_release_fast_coeff: (-1.0 / (0.025 * fs)).exp(),
            limiter_release_slow_coeff: (-1.0 / (0.300 * fs)).exp(),
            limiter_slow_attack_coeff: (-1.0 / (0.030 * fs)).exp(),
            limiter_ceiling_linear: 10.0_f64.powf(-0.2 / 20.0),
            current_limiter_mix: 0.0,
            tp_table: true_peak_polyphase_table(),
            tp_hist: [[0.0; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS],
            tp_pos: 0,
            tp_post_hist: [[0.0; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS],
            tp_post_pos: 0,
            peak_true_peak_linear_bits: AtomicU64::new(0.0_f64.to_bits()),
            min_limiter_gain_bits: AtomicU64::new(1.0_f64.to_bits()),
            true_peak_clip_count: AtomicU64::new(0),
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

    pub fn set_iso226(&mut self, enabled: bool, ref_spl_db: f64, volume_atten_db: f64) {
        self.iso226.configure(enabled, ref_spl_db, volume_atten_db);
        self.update_settling_flag();
    }

    pub fn iso226_gains_db(&self) -> (f64, f64, f64) {
        self.iso226.active_gains_db()
    }

    pub fn load_fir_ir(
        &mut self,
        left_ir: &[f64],
        right_ir: &[f64],
        ir_sample_rate_hz: u32,
        dry_wet_mix: f64,
    ) {
        if left_ir.is_empty() && right_ir.is_empty() {
            self.clear_fir_ir();
            return;
        }
        if let Some(ref mut existing) = self.fir {
            existing.swap_ir(left_ir, right_ir, ir_sample_rate_hz, dry_wet_mix);
        } else {
            self.fir = Some(RustPartitionedFirConvolver::new(
                self.sample_rate_hz as u32,
                self.channels,
                left_ir,
                right_ir,
                ir_sample_rate_hz,
                dry_wet_mix,
            ));
        }
        self.update_settling_flag();
    }

    pub fn set_fir_mix(&mut self, dry_wet_mix: f64) {
        if let Some(ref mut fir) = self.fir {
            fir.set_mix(dry_wet_mix);
            self.update_settling_flag();
        }
    }

    pub fn clear_fir_ir(&mut self) {
        self.fir = None;
        self.update_settling_flag();
    }

    pub fn fir_tap_count(&self) -> usize {
        self.fir.as_ref().map(|f| f.tap_count()).unwrap_or(0)
    }

    pub fn reset_state(&mut self) {
        for slot in &mut self.biquad_slots {
            slot.reset_state();
        }
        self.cross_primary.reset();
        self.cross_fade_old.reset();
        self.cross_switch_fade = 0.0;
        self.drc_rms_sq = 0.0;
        self.drc_sc_hp_prev_x = [0.0; RT_MAX_CHANNELS];
        self.drc_sc_hp_prev_y = [0.0; RT_MAX_CHANNELS];
        self.drc_gr_db_env = 0.0;
        self.drc_makeup_db_env = 0.0;
        self.drc_ctrl_counter = 0;
        self.drc_gain_cur = 1.0;
        self.drc_gain_step = 0.0;
        self.iso226.reset();
        if let Some(ref mut fir) = self.fir {
            fir.reset();
        }
        self.reset_limiter_state();
        self.tp_hist = [[0.0; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS];
        self.tp_pos = 0;
        self.tp_post_hist = [[0.0; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS];
        self.tp_post_pos = 0;
        self.has_processed_samples.store(false, Ordering::Relaxed);
        self.uses_full_pipeline.store(false, Ordering::Relaxed);
        self.settling_flag.store(false, Ordering::Relaxed);
        self.peak_true_peak_linear_bits.store(0.0_f64.to_bits(), Ordering::Relaxed);
        self.min_limiter_gain_bits.store(1.0_f64.to_bits(), Ordering::Relaxed);
    }

    #[inline]
    fn record_peak_tp(&self, value: f64) {
        if !value.is_finite() || value <= 0.0 {
            return;
        }
        let mut cur_bits = self.peak_true_peak_linear_bits.load(Ordering::Relaxed);
        loop {
            let cur = f64::from_bits(cur_bits);
            if value <= cur {
                return;
            }
            match self.peak_true_peak_linear_bits.compare_exchange_weak(
                cur_bits,
                value.to_bits(),
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => return,
                Err(actual) => cur_bits = actual,
            }
        }
    }

    #[inline]
    fn record_min_limiter_gain(&self, value: f64) {
        if !value.is_finite() {
            return;
        }
        let mut cur_bits = self.min_limiter_gain_bits.load(Ordering::Relaxed);
        loop {
            let cur = f64::from_bits(cur_bits);
            if value >= cur {
                return;
            }
            match self.min_limiter_gain_bits.compare_exchange_weak(
                cur_bits,
                value.to_bits(),
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => return,
                Err(actual) => cur_bits = actual,
            }
        }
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
        self.limiter_release_fast = 1.0;
        self.limiter_release_slow = 1.0;
        self.tp_post_hist = [[0.0; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS];
        self.tp_post_pos = 0;
    }

    pub fn reset_clip_count(&self) {
        self.true_peak_clip_count.store(0, Ordering::Relaxed);
    }

    pub fn read_telemetry(&self, reset_peak: bool) -> DspTelemetry {
        let peak_lin = f64::from_bits(if reset_peak {
            self.peak_true_peak_linear_bits
                .swap(0.0_f64.to_bits(), Ordering::Relaxed)
        } else {
            self.peak_true_peak_linear_bits.load(Ordering::Relaxed)
        });
        let min_gain = f64::from_bits(if reset_peak {
            self.min_limiter_gain_bits
                .swap(1.0_f64.to_bits(), Ordering::Relaxed)
        } else {
            self.min_limiter_gain_bits.load(Ordering::Relaxed)
        });
        let peak_db = if peak_lin > 1e-9 {
            20.0 * peak_lin.log10()
        } else {
            -120.0
        };
        let gr_db = if min_gain < 0.9999 {
            20.0 * min_gain.max(1e-6).log10()
        } else {
            0.0
        };
        DspTelemetry {
            peak_true_peak_db: peak_db,
            limiter_gr_db: gr_db,
            true_peak_clip_count: self.true_peak_clip_count.load(Ordering::Relaxed),
        }
    }

    pub fn configure(&mut self, cfg: RtDspConfig) {
        let fs = self.sample_rate_hz as f64;
        let smooth = self.has_processed_samples.load(Ordering::Relaxed);

        // Reconcile biquad slots smoothly up to RT_MAX_BIQUADS
        let new_count = cfg.band_count.min(RT_MAX_BIQUADS);
        let common = self.prev_band_count.min(new_count);
        for i in 0..common {
            let b = &cfg.bands[i];
            let target = NormCoeffs::from_band(b, fs);
            self.biquad_slots[i].set_target_band(
                target,
                b.channel,
                b.kind,
                b.freq_hz,
                b.q,
                fs,
                self.biquad_ramp_frames,
                smooth,
            );
        }
        for i in common..new_count {
            let b = &cfg.bands[i];
            let target = NormCoeffs::from_band(b, fs);
            self.biquad_slots[i] = BiquadSlot::default();
            self.biquad_slots[i].set_target_band(
                target,
                b.channel,
                b.kind,
                b.freq_hz,
                b.q,
                fs,
                if smooth { self.biquad_ramp_frames } else { 0 },
                smooth,
            );
        }
        for i in new_count..self.prev_band_count {
            let keep_ch = self.biquad_slots[i].channel;
            let keep_kind = self.biquad_slots[i].kind;
            let keep_fc = self.biquad_slots[i].freq_hz;
            let keep_q = self.biquad_slots[i].q;
            self.biquad_slots[i].set_target_band(
                NormCoeffs::IDENTITY,
                keep_ch,
                keep_kind,
                keep_fc,
                keep_q,
                fs,
                self.biquad_ramp_frames,
                smooth,
            );
        }
        self.active_biquad_count = self.prev_band_count.max(new_count);
        self.prev_band_count = new_count;
        self.any_biquad_ramping = self.biquad_slots[..self.active_biquad_count]
            .iter()
            .any(|s| s.ramp_remaining > 0);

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

        // Night DRC parameters (RMS soft-knee; ratio & makeup ramp smoothly per-frame)
        (self.drc_ratio, self.drc_makeup_db) = match cfg.night_drc_strength.min(3) {
            1 => (1.3, 2.0),
            2 => (1.6, 3.5),
            3 => (2.0, 5.0),
            _ => (1.0, 0.0),
        };
        if !smooth || self.current_drc_mix <= 1e-6 {
            self.drc_cur_ratio = self.drc_ratio;
            self.drc_cur_makeup_db = self.drc_makeup_db;
        }

        // Limiter ceiling
        self.limiter_ceiling_linear =
            10.0_f64.powf(sanitize_clamp(cfg.limiter_ceiling_db, -3.0, -0.05, -0.2) / 20.0);

        // Balance & polarity
        let bal = sanitize_clamp(cfg.balance_db, -6.0, 6.0, 0.0);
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
                compute_effective_preamp_and_rms_shift(cfg.active_bands(), cfg.preamp_db, fs);
            self.cached_max_boost_db = boost;
            self.cached_rms_shift_db = shift;
        }

        self.config = cfg;
        self.update_settling_flag();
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
            sanitize_clamp(self.config.headroom_db, -6.0, 0.0, 0.0)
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
    fn eval_tp_in_buf(
        table: &[[f64; TRUE_PEAK_TAPS]; 3],
        buf: &mut [[f64; TRUE_PEAK_TAPS * 2]; RT_MAX_CHANNELS],
        sample: f64,
        ch: usize,
        write_pos: usize,
    ) -> f64 {
        let safe = if sample.is_finite() { sample } else { 0.0 };
        let hist = &mut buf[ch];
        hist[write_pos] = safe;
        hist[write_pos + TRUE_PEAK_TAPS] = safe;
        let window = &hist[write_pos + 1..write_pos + 1 + TRUE_PEAK_TAPS];
        // Check FIR center taps (not newest sample) so delayed fs/4 and shifted impulses
        // never bypass 4x inter-sample peak interpolation.
        let center_peak = window[4]
            .abs()
            .max(window[5].abs())
            .max(window[6].abs())
            .max(window[7].abs());
        let abs_s = safe.abs();
        if center_peak < 0.35 && abs_s < 0.35 {
            return center_peak.max(abs_s);
        }
        let mut max_tp = abs_s.max(window[5].abs()).max(window[6].abs());
        for taps in table {
            let mut acc = 0.0;
            for k in 0..TRUE_PEAK_TAPS {
                acc += window[k] * taps[k];
            }
            let a = acc.abs();
            if a > max_tp {
                max_tp = a;
            }
        }
        max_tp
    }

    #[inline]
    fn estimate_true_peak(&mut self, sample: f64, ch: usize, write_pos: usize) -> f64 {
        Self::eval_tp_in_buf(self.tp_table, &mut self.tp_hist, sample, ch, write_pos)
    }

    #[inline]
    fn estimate_post_true_peak(&mut self, sample: f64, ch: usize, write_pos: usize) -> f64 {
        Self::eval_tp_in_buf(self.tp_table, &mut self.tp_post_hist, sample, ch, write_pos)
    }

    #[inline]
    fn advance_limiter_envelope(&mut self, raw_gain: f64) -> f64 {
        // Dual-stage program-dependent auto-release:
        // Brief transients recover via 25 ms fast branch; sustained limiting holds 300 ms slow branch.
        self.limiter_release_fast = if raw_gain < self.limiter_release_fast {
            raw_gain
        } else {
            self.limiter_release_fast * self.limiter_release_fast_coeff
                + raw_gain * (1.0 - self.limiter_release_fast_coeff)
        };
        self.limiter_release_slow = if raw_gain < self.limiter_release_slow {
            self.limiter_release_slow * self.limiter_slow_attack_coeff
                + raw_gain * (1.0 - self.limiter_slow_attack_coeff)
        } else {
            self.limiter_release_slow * self.limiter_release_slow_coeff
                + raw_gain * (1.0 - self.limiter_release_slow_coeff)
        };
        self.limiter_release_env = self.limiter_release_fast.min(self.limiter_release_slow);
        self.limiter_avg_sum -= self.limiter_avg_buf[self.limiter_avg_pos];
        self.limiter_avg_buf[self.limiter_avg_pos] = self.limiter_release_env;
        self.limiter_avg_sum += self.limiter_release_env;
        self.limiter_avg_pos += 1;
        if self.limiter_avg_pos >= self.limiter_delay_samples {
            self.limiter_avg_pos = 0;
            self.limiter_avg_sum = self.limiter_avg_buf[..self.limiter_delay_samples]
                .iter()
                .sum();
        }
        (self.limiter_avg_sum / self.limiter_delay_samples as f64).clamp(0.0, 1.0)
    }

    #[inline]
    fn compute_drc_target_parts_db(&self) -> (f64, f64) {
        let env_db = 10.0 * self.drc_rms_sq.max(1e-12).log10();
        const THRESH_DB: f64 = -24.0;
        const KNEE_DB: f64 = 12.0;
        let ratio = self.drc_cur_ratio.max(1.0);
        let comp_db = if 2.0 * (env_db - THRESH_DB) < -KNEE_DB {
            0.0
        } else if 2.0 * (env_db - THRESH_DB).abs() <= KNEE_DB {
            let d = env_db - THRESH_DB + KNEE_DB * 0.5;
            ((1.0 / ratio) - 1.0) * (d * d) / (2.0 * KNEE_DB)
        } else {
            (THRESH_DB + (env_db - THRESH_DB) / ratio) - env_db
        };
        // Silence floor gate: full makeup above -55 dBFS, smoothly tapered to 0 dB at -72 dBFS
        // so quiet room tone / pauses are never pumped upward.
        let gate = ((env_db + 72.0) / 17.0).clamp(0.0, 1.0);
        let eff_makeup = self.drc_cur_makeup_db * gate;
        (comp_db, eff_makeup)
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
        self.uses_full_pipeline.store(true, Ordering::Relaxed);
        let (stage1_target, ab_target) = self.stage1_targets(replay_gain_db);
        self.last_stage1_target = stage1_target;
        let active_internal =
            self.config.enabled && !self.config.external_bridge_mode;
        let target_wet_mix = if active_internal { 1.0 } else { 0.0 };
        let target_ab_mix = if active_internal && self.config.gain_matched_bypass {
            1.0
        } else {
            0.0
        };
        // Keep Stage 3/4/4.5 active behind A/B crossfade so toggling A/B does not double-ramp
        // or reset crossfeed/DRC states while blending against gain-matched dry `ab_work`.
        let run_crossfeed = active_internal
            && self.config.crossfeed_enabled
            && ch_count == 2;
        let target_cross_mix = if run_crossfeed { 1.0 } else { 0.0 };
        let target_mono_mix = if active_internal && self.config.mono_fold {
            1.0
        } else {
            0.0
        };
        let target_left = if active_internal {
            self.target_left_gain
        } else {
            1.0
        };
        let target_right = if active_internal {
            self.target_right_gain
        } else {
            1.0
        };
        let run_drc = !self.config.external_bridge_mode
            && self.config.night_drc_strength > 0;
        let target_drc_mix = if run_drc { 1.0 } else { 0.0 };

        let run_limiter = self.config.limiter_enabled
            && (!self.config.external_bridge_mode
                || self.config.enabled
                || replay_gain_db.abs() > 1e-4
                || self.config.headroom_db.abs() > 1e-4
                || run_drc);

        if !self.has_processed_samples.load(Ordering::Relaxed) {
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
            self.has_processed_samples.store(true, Ordering::Relaxed);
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
                let was_non_zero = self.current_master_bypass_wet_mix > 0.0;
                self.current_master_bypass_wet_mix = target_wet_mix;
                if target_wet_mix == 0.0 && was_non_zero {
                    for idx in 0..self.active_biquad_count {
                        self.biquad_slots[idx].reset_state();
                    }
                }
            }
            self.current_ab_mix += (target_ab_mix - self.current_ab_mix) * ramp;
            if (target_ab_mix - self.current_ab_mix).abs() < 1e-6 {
                self.current_ab_mix = target_ab_mix;
            }

            let run_biquads = self.current_master_bypass_wet_mix > 1e-6 && self.active_biquad_count > 0;
            if run_biquads && self.any_biquad_ramping {
                let mut still_ramping = false;
                for idx in 0..self.active_biquad_count {
                    self.biquad_slots[idx].advance_frame_ramp();
                    if self.biquad_slots[idx].ramp_remaining > 0 {
                        still_ramping = true;
                    }
                }
                self.any_biquad_ramping = still_ramping;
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

            // Stage 2.5: Optional Partitioned FFT Convolution (AutoEQ FIR / Room Correction)
            if self.current_master_bypass_wet_mix > 1e-6
                && let Some(ref mut fir) = self.fir
            {
                fir.begin_frame();
                let wet_m = self.current_master_bypass_wet_mix;
                for c in 0..ch_count {
                    let dry_s = self.frame_work[c];
                    let conv_s = fir.process_sample(dry_s, c);
                    self.frame_work[c] = dry_s + (conv_s - dry_s) * wet_m;
                }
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

            // Stage 4.5: Classical Night DRC (120 Hz sidechain HPF, symmetric RMS, dB smoother, silence gate)
            self.current_drc_mix += (target_drc_mix - self.current_drc_mix) * ramp;
            if (target_drc_mix - self.current_drc_mix).abs() < 1e-6 {
                self.current_drc_mix = target_drc_mix;
            }
            self.drc_cur_ratio += (self.drc_ratio - self.drc_cur_ratio) * ramp;
            self.drc_cur_makeup_db += (self.drc_makeup_db - self.drc_cur_makeup_db) * ramp;
            if self.current_drc_mix > 1e-6 && (self.drc_cur_ratio > 1.001 || self.drc_cur_makeup_db.abs() > 1e-4) {
                let mut sc_sq = 0.0f64;
                let hp_c = self.drc_sc_hp_coeff;
                for c in 0..ch_count {
                    let x = self.frame_work[c];
                    let y = hp_c * (self.drc_sc_hp_prev_y[c] + x - self.drc_sc_hp_prev_x[c]);
                    self.drc_sc_hp_prev_x[c] = x;
                    self.drc_sc_hp_prev_y[c] = if y.is_finite() && y.abs() >= 1e-25 { y } else { 0.0 };
                    let sq = self.drc_sc_hp_prev_y[c] * self.drc_sc_hp_prev_y[c];
                    if sq > sc_sq {
                        sc_sq = sq;
                    }
                }
                self.drc_rms_sq += self.drc_rms_coeff * (sc_sq - self.drc_rms_sq);
                if !self.drc_rms_sq.is_finite() || self.drc_rms_sq < 1e-24 {
                    self.drc_rms_sq = 0.0;
                }
                let (target_comp_db, target_makeup_db) = self.compute_drc_target_parts_db();
                let gr_coeff = if target_comp_db < self.drc_gr_db_env {
                    self.drc_attack_coeff
                } else {
                    self.drc_release_coeff
                };
                self.drc_gr_db_env += gr_coeff * (target_comp_db - self.drc_gr_db_env);
                self.drc_makeup_db_env += self.drc_attack_coeff * (target_makeup_db - self.drc_makeup_db_env);
                if self.drc_ctrl_counter == 0 {
                    let target_drc_gain =
                        10.0_f64.powf((self.drc_gr_db_env + self.drc_makeup_db_env) / 20.0);
                    self.drc_gain_step = (target_drc_gain - self.drc_gain_cur) * (1.0 / 16.0);
                    self.drc_ctrl_counter = 16;
                }
                self.drc_gain_cur += self.drc_gain_step;
                self.drc_ctrl_counter -= 1;
                let eff_drc_gain = 1.0 + (self.drc_gain_cur - 1.0) * self.current_drc_mix;
                for c in 0..ch_count {
                    self.frame_work[c] *= eff_drc_gain;
                }
            } else if target_drc_mix == 0.0 && self.current_drc_mix <= 1e-6 {
                self.drc_rms_sq = 0.0;
                self.drc_sc_hp_prev_x = [0.0; RT_MAX_CHANNELS];
                self.drc_sc_hp_prev_y = [0.0; RT_MAX_CHANNELS];
                self.drc_gr_db_env = 0.0;
                self.drc_makeup_db_env = 0.0;
                self.drc_ctrl_counter = 0;
                self.drc_gain_cur = 1.0;
                self.drc_gain_step = 0.0;
                self.drc_cur_ratio = self.drc_ratio;
                self.drc_cur_makeup_db = self.drc_makeup_db;
            }

            // Gain-matched A/B blend
            if self.current_ab_mix > 1e-6 {
                let ab_m = self.current_ab_mix;
                for c in 0..ch_count {
                    self.frame_work[c] += (self.ab_work[c] - self.frame_work[c]) * ab_m;
                }
            }

            // Stage 4.85: ISO 226:2023 Dynamic Equal-Loudness Contour
            if !self.config.external_bridge_mode && self.iso226.is_active_or_settling() {
                self.iso226.begin_frame();
                for c in 0..ch_count {
                    self.frame_work[c] = self.iso226.process_sample(self.frame_work[c], c);
                }
            }

            // Stage 5: 3ms Lookahead + FIR-delay-compensated 4x True Peak Limiter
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
                self.tp_pos = write_pos + 1;
                if self.tp_pos >= TRUE_PEAK_TAPS {
                    self.tp_pos = 0;
                }
                self.limiter_delay_pos += 1;
                if self.limiter_delay_pos >= self.limiter_delay_samples {
                    self.limiter_delay_pos = 0;
                }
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
                let smooth_gain = self.advance_limiter_envelope(raw_gain);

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

                if smooth_gain < 1.0 && self.current_limiter_mix > 1e-6 {
                    self.record_min_limiter_gain(smooth_gain);
                }

                // When turning ON before delay buffer fills, output undelayed `self.dry_work[c]` so there
                // is zero initial silence step. When ramping OFF (buffer full), crossfade delayed dry with
                // delayed limited to eliminate the 3 ms metallic comb-filter notch.
                let l_mix = self.current_limiter_mix;
                let mut post_tp = 0.0f64;
                let post_pos = self.tp_post_pos;
                for c in 0..ch_count {
                    let delayed_dry = self.frame_work[c];
                    let limited = soft_limit_sample(
                        delayed_dry * smooth_gain,
                        self.limiter_ceiling_linear,
                    );
                    let out = if l_mix >= 1.0 - 1e-7 {
                        limited
                    } else if l_mix <= 1e-7 {
                        if run_limiter {
                            soft_limit_sample(self.dry_work[c], self.limiter_ceiling_linear)
                        } else {
                            delayed_dry
                        }
                    } else {
                        // Ramp ON: crossfade from undelayed dry_work to limited (no jump when delay fills).
                        // Ramp OFF: crossfade from limited to delayed_dry (zero 3 ms comb filter).
                        let base_dry = if run_limiter {
                            self.dry_work[c]
                        } else {
                            delayed_dry
                        };
                        let safe_d = if run_limiter {
                            soft_limit_sample(base_dry, self.limiter_ceiling_linear)
                        } else {
                            base_dry
                        };
                        safe_d + (limited - safe_d) * l_mix
                    };
                    interleaved[base + c] = out;
                    let tp = self.estimate_post_true_peak(out, c, post_pos);
                    post_tp = post_tp.max(out.abs()).max(tp);
                }
                self.tp_post_pos = post_pos + 1;
                if self.tp_post_pos >= TRUE_PEAK_TAPS {
                    self.tp_post_pos = 0;
                }
                if post_tp > 1.0 {
                    self.true_peak_clip_count.fetch_add(1, Ordering::Relaxed);
                }
                self.record_peak_tp(post_tp);
            } else {
                let mut frame_tp = 0.0f64;
                let write_pos = self.tp_pos;
                for c in 0..ch_count {
                    let v = self.frame_work[c];
                    let tp = self.estimate_true_peak(v, c, write_pos);
                    frame_tp = frame_tp.max(v.abs()).max(tp);
                    interleaved[base + c] = v;
                }
                self.tp_pos = write_pos + 1;
                if self.tp_pos >= TRUE_PEAK_TAPS {
                    self.tp_pos = 0;
                }
                if frame_tp > 1.0 {
                    self.true_peak_clip_count.fetch_add(1, Ordering::Relaxed);
                }
                self.record_peak_tp(frame_tp);
            }
        }

        if !run_limiter && self.current_limiter_mix <= 1e-6 && self.limiter_buffered_frames > 0 {
            self.reset_limiter_state();
            self.current_limiter_mix = 0.0;
        }
        self.prune_settled_surplus_biquads();
        self.update_settling_flag();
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
        self.has_processed_samples.store(true, Ordering::Relaxed);
        if self.active_biquad_count == 0 {
            self.update_settling_flag();
            return;
        }
        if !self.any_biquad_ramping && ch_count == 2 {
            let count = self.active_biquad_count;
            let total = frames * 2;
            let slice = &mut interleaved[..total];
            for idx in 0..count {
                let slot = &mut self.biquad_slots[idx];
                if slot.is_steady_identity {
                    continue;
                }
                let (b0, b1, b2, a1, a2) =
                    (slot.cur.b0, slot.cur.b1, slot.cur.b2, slot.cur.a1, slot.cur.a2);
                match slot.channel {
                    ChannelScope::All => {
                        let (mut z1l, mut z2l) = (slot.z1[0], slot.z2[0]);
                        let (mut z1r, mut z2r) = (slot.z1[1], slot.z2[1]);
                        for pair in slice.chunks_exact_mut(2) {
                            let xl = if pair[0].is_finite() { pair[0] } else { 0.0 };
                            let yl = b0 * xl + z1l;
                            z1l = b1 * xl - a1 * yl + z2l;
                            z2l = b2 * xl - a2 * yl;
                            pair[0] = if yl.is_finite() { yl } else { 0.0 };

                            let xr = if pair[1].is_finite() { pair[1] } else { 0.0 };
                            let yr = b0 * xr + z1r;
                            z1r = b1 * xr - a1 * yr + z2r;
                            z2r = b2 * xr - a2 * yr;
                            pair[1] = if yr.is_finite() { yr } else { 0.0 };
                        }
                        slot.z1[0] = if z1l.is_finite() && z1l.abs() >= 1e-25 { z1l } else { 0.0 };
                        slot.z2[0] = if z2l.is_finite() && z2l.abs() >= 1e-25 { z2l } else { 0.0 };
                        slot.z1[1] = if z1r.is_finite() && z1r.abs() >= 1e-25 { z1r } else { 0.0 };
                        slot.z2[1] = if z2r.is_finite() && z2r.abs() >= 1e-25 { z2r } else { 0.0 };
                    }
                    ChannelScope::Left => {
                        let (mut z1l, mut z2l) = (slot.z1[0], slot.z2[0]);
                        for pair in slice.chunks_exact_mut(2) {
                            let xl = if pair[0].is_finite() { pair[0] } else { 0.0 };
                            let yl = b0 * xl + z1l;
                            z1l = b1 * xl - a1 * yl + z2l;
                            z2l = b2 * xl - a2 * yl;
                            pair[0] = if yl.is_finite() { yl } else { 0.0 };
                        }
                        slot.z1[0] = if z1l.is_finite() && z1l.abs() >= 1e-25 { z1l } else { 0.0 };
                        slot.z2[0] = if z2l.is_finite() && z2l.abs() >= 1e-25 { z2l } else { 0.0 };
                    }
                    ChannelScope::Right => {
                        let (mut z1r, mut z2r) = (slot.z1[1], slot.z2[1]);
                        for pair in slice.chunks_exact_mut(2) {
                            let xr = if pair[1].is_finite() { pair[1] } else { 0.0 };
                            let yr = b0 * xr + z1r;
                            z1r = b1 * xr - a1 * yr + z2r;
                            z2r = b2 * xr - a2 * yr;
                            pair[1] = if yr.is_finite() { yr } else { 0.0 };
                        }
                        slot.z1[1] = if z1r.is_finite() && z1r.abs() >= 1e-25 { z1r } else { 0.0 };
                        slot.z2[1] = if z2r.is_finite() && z2r.abs() >= 1e-25 { z2r } else { 0.0 };
                    }
                }
            }
            self.prune_settled_surplus_biquads();
            self.update_settling_flag();
            return;
        }
        for frame in 0..frames {
            let base = frame * ch_count;
            if self.any_biquad_ramping {
                let mut still_ramping = false;
                for idx in 0..self.active_biquad_count {
                    self.biquad_slots[idx].advance_frame_ramp();
                    if self.biquad_slots[idx].ramp_remaining > 0 {
                        still_ramping = true;
                    }
                }
                self.any_biquad_ramping = still_ramping;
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
        self.update_settling_flag();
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
        if !self.has_processed_samples.swap(true, Ordering::Relaxed) {
            self.current_crossfeed_mix = target_mix;
        }
        if !crossfeed_active && self.current_crossfeed_mix <= 1e-6 {
            self.update_settling_flag();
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
            let raw_l = interleaved[base];
            let raw_r = interleaved[base + 1];
            let in_l = if raw_l.is_finite() { raw_l } else { 0.0 };
            let in_r = if raw_r.is_finite() { raw_r } else { 0.0 };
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
        self.update_settling_flag();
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
        if !self.has_processed_samples.swap(true, Ordering::Relaxed) {
            self.current_drc_mix = target_mix;
        }
        if target_mix == 0.0 && self.current_drc_mix <= 1e-6 {
            self.drc_rms_sq = 0.0;
            self.drc_ctrl_counter = 0;
            self.drc_gain_cur = 1.0;
            self.drc_gain_step = 0.0;
            self.update_settling_flag();
            return;
        }
        let ramp = self.ramp_coeff;
        for frame in 0..frames {
            let base = frame * ch_count;
            self.current_drc_mix += (target_mix - self.current_drc_mix) * ramp;
            if (target_mix - self.current_drc_mix).abs() < 1e-6 {
                self.current_drc_mix = target_mix;
            }
            self.drc_cur_ratio += (self.drc_ratio - self.drc_cur_ratio) * ramp;
            self.drc_cur_makeup_db += (self.drc_makeup_db - self.drc_cur_makeup_db) * ramp;
            if self.current_drc_mix <= 1e-6 || (self.drc_cur_ratio <= 1.001 && self.drc_cur_makeup_db.abs() <= 1e-4) {
                self.drc_rms_sq = 0.0;
                self.drc_sc_hp_prev_x = [0.0; RT_MAX_CHANNELS];
                self.drc_sc_hp_prev_y = [0.0; RT_MAX_CHANNELS];
                self.drc_gr_db_env = 0.0;
                self.drc_ctrl_counter = 0;
                self.drc_gain_cur = 1.0;
                self.drc_gain_step = 0.0;
                if target_mix == 0.0 {
                    self.drc_cur_ratio = self.drc_ratio;
                    self.drc_cur_makeup_db = self.drc_makeup_db;
                }
                continue;
            }
            let mut sc_sq = 0.0f64;
            let hp_c = self.drc_sc_hp_coeff;
            for c in 0..ch_count {
                let raw_x = interleaved[base + c];
                let x = if raw_x.is_finite() { raw_x } else { 0.0 };
                let y = hp_c * (self.drc_sc_hp_prev_y[c] + x - self.drc_sc_hp_prev_x[c]);
                self.drc_sc_hp_prev_x[c] = x;
                self.drc_sc_hp_prev_y[c] = if y.is_finite() && y.abs() >= 1e-25 { y } else { 0.0 };
                let sq = self.drc_sc_hp_prev_y[c] * self.drc_sc_hp_prev_y[c];
                if sq > sc_sq {
                    sc_sq = sq;
                }
            }
            self.drc_rms_sq += self.drc_rms_coeff * (sc_sq - self.drc_rms_sq);
            if !self.drc_rms_sq.is_finite() || self.drc_rms_sq < 1e-24 {
                self.drc_rms_sq = 0.0;
            }
            let (target_comp_db, target_makeup_db) = self.compute_drc_target_parts_db();
            let gr_coeff = if target_comp_db < self.drc_gr_db_env {
                self.drc_attack_coeff
            } else {
                self.drc_release_coeff
            };
            self.drc_gr_db_env += gr_coeff * (target_comp_db - self.drc_gr_db_env);
            self.drc_makeup_db_env += self.drc_attack_coeff * (target_makeup_db - self.drc_makeup_db_env);
            if self.drc_ctrl_counter == 0 {
                let target_drc_gain =
                    10.0_f64.powf((self.drc_gr_db_env + self.drc_makeup_db_env) / 20.0);
                self.drc_gain_step = (target_drc_gain - self.drc_gain_cur) * (1.0 / 16.0);
                self.drc_ctrl_counter = 16;
            }
            self.drc_gain_cur += self.drc_gain_step;
            self.drc_ctrl_counter -= 1;
            let eff_gain = 1.0 + (self.drc_gain_cur - 1.0) * self.current_drc_mix;
            for c in 0..ch_count {
                interleaved[base + c] *= eff_gain;
            }
        }
        self.update_settling_flag();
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
        if !self.has_processed_samples.swap(true, Ordering::Relaxed) {
            self.current_limiter_mix = if run_limiter { 1.0 } else { 0.0 };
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
                self.tp_pos = write_pos + 1;
                if self.tp_pos >= TRUE_PEAK_TAPS {
                    self.tp_pos = 0;
                }
                if frame_tp > 1.0 {
                    self.true_peak_clip_count.fetch_add(1, Ordering::Relaxed);
                }
                self.record_peak_tp(frame_tp);
            }
            self.update_settling_flag();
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
            self.tp_pos = write_pos + 1;
            if self.tp_pos >= TRUE_PEAK_TAPS {
                self.tp_pos = 0;
            }
            self.limiter_delay_pos += 1;
            if self.limiter_delay_pos >= self.limiter_delay_samples {
                self.limiter_delay_pos = 0;
            }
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
            let smooth_gain = self.advance_limiter_envelope(raw_gain);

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

            if smooth_gain < 1.0 && self.current_limiter_mix > 1e-6 {
                self.record_min_limiter_gain(smooth_gain);
            }

            let l_mix = self.current_limiter_mix;
            let mut post_tp = 0.0f64;
            let post_pos = self.tp_post_pos;
            for c in 0..ch_count {
                let delayed_dry = self.frame_work[c];
                let limited = soft_limit_sample(
                    delayed_dry * smooth_gain,
                    self.limiter_ceiling_linear,
                );
                let out = if l_mix >= 1.0 - 1e-7 {
                    limited
                } else if l_mix <= 1e-7 {
                    if run_limiter {
                        soft_limit_sample(self.dry_work[c], self.limiter_ceiling_linear)
                    } else {
                        delayed_dry
                    }
                } else {
                    let base_dry = if run_limiter {
                        self.dry_work[c]
                    } else {
                        delayed_dry
                    };
                    let safe_d = if run_limiter {
                        soft_limit_sample(base_dry, self.limiter_ceiling_linear)
                    } else {
                        base_dry
                    };
                    safe_d + (limited - safe_d) * l_mix
                };
                interleaved[base + c] = out;
                let tp = self.estimate_post_true_peak(out, c, post_pos);
                post_tp = post_tp.max(out.abs()).max(tp);
            }
            self.tp_post_pos = post_pos + 1;
            if self.tp_post_pos >= TRUE_PEAK_TAPS {
                self.tp_post_pos = 0;
            }
            if post_tp > 1.0 {
                self.true_peak_clip_count.fetch_add(1, Ordering::Relaxed);
            }
            self.record_peak_tp(post_tp);
        }
        if !run_limiter && self.current_limiter_mix <= 1e-6 && self.limiter_buffered_frames > 0 {
            self.reset_limiter_state();
            self.current_limiter_mix = 0.0;
        }
        self.update_settling_flag();
    }

    /// Drains up to `max_frames` remaining inside the lookahead limiter buffer at EOF
    /// by feeding zero samples through the exact sliding-window boxcar smoother (zero notch/click).
    /// Zero heap allocations. Returns actual frames drained.
    pub fn drain_limiter_f64(&mut self, out: &mut [f64], max_frames: usize) -> usize {
        let ch_count = self.channels;
        if self.limiter_buffered_frames == 0 || max_frames == 0 || ch_count == 0 {
            return 0;
        }
        let cap_frames = (out.len() / ch_count).min(max_frames);
        let frames_to_drain = self.limiter_buffered_frames.min(cap_frames);
        let fade_len = frames_to_drain.min(32);
        let fade_start = frames_to_drain.saturating_sub(fade_len);
        for f in 0..frames_to_drain {
            let base = f * ch_count;
            let mut delayed_peak = 0.0f64;
            let write_pos = self.tp_pos;
            let mut zero_tp = 0.0f64;
            for c in 0..ch_count {
                let delayed = self.limiter_delay_buf[c][self.limiter_delay_pos];
                self.limiter_delay_buf[c][self.limiter_delay_pos] = 0.0;
                self.frame_work[c] = delayed;
                delayed_peak = delayed_peak.max(delayed.abs());
                let tp = self.estimate_true_peak(0.0, c, write_pos);
                zero_tp = zero_tp.max(tp);
            }
            self.tp_pos = write_pos + 1;
            if self.tp_pos >= TRUE_PEAK_TAPS {
                self.tp_pos = 0;
            }
            let window_peak = self.push_limiter_peak(zero_tp);
            let max_peak = window_peak.max(delayed_peak);
            let raw_gain = if max_peak > self.limiter_ceiling_linear {
                self.limiter_ceiling_linear / max_peak
            } else {
                1.0
            };
            let smooth_gain = self.advance_limiter_envelope(raw_gain);
            // Smooth raised-cosine taper on only the final <=32 drained frames so EOF hits 0.0 clicklessly
            // without notching the preceding 3 ms limiter tail.
            let tail_fade = if f >= fade_start && fade_len > 0 {
                let t = ((f - fade_start + 1) as f64) / (fade_len as f64);
                0.5 * (1.0 + (PI * t).cos())
            } else {
                1.0
            };
            for c in 0..ch_count {
                let delayed = self.frame_work[c];
                let s = if self.config.limiter_enabled {
                    soft_limit_sample(delayed * smooth_gain, self.limiter_ceiling_linear)
                } else {
                    delayed
                };
                out[base + c] = s * tail_fade;
            }
            self.limiter_delay_pos += 1;
            if self.limiter_delay_pos >= self.limiter_delay_samples {
                self.limiter_delay_pos = 0;
            }
        }
        self.limiter_buffered_frames -= frames_to_drain;
        if self.limiter_buffered_frames == 0 {
            self.reset_limiter_state();
        }
        self.update_settling_flag();
        frames_to_drain
    }

    #[inline]
    fn compute_is_settling(&self) -> bool {
        if !self.has_processed_samples.load(Ordering::Relaxed) {
            return false;
        }
        if self.any_biquad_ramping {
            return true;
        }
        let active_internal = self.config.enabled && !self.config.external_bridge_mode;
        let target_cross_mix = if active_internal && self.config.crossfeed_enabled && self.channels == 2 {
            1.0
        } else {
            0.0
        };
        let target_drc_mix = if !self.config.external_bridge_mode && self.config.night_drc_strength > 0 {
            1.0
        } else {
            0.0
        };
        let target_limiter_mix = if self.config.limiter_enabled && !self.config.external_bridge_mode {
            1.0
        } else {
            0.0
        };
        let modular_settling = (self.current_crossfeed_mix - target_cross_mix).abs() > 1e-6
            || self.cross_switch_fade > 1e-6
            || (self.current_drc_mix - target_drc_mix).abs() > 1e-6
            || self.iso226.is_settling()
            || self.fir.as_ref().is_some_and(|f| f.is_settling())
            || (!self.config.limiter_enabled && (self.current_limiter_mix > 1e-6 || self.limiter_buffered_frames > 0));
        if !self.uses_full_pipeline.load(Ordering::Relaxed) {
            return modular_settling;
        }
        let target_wet_mix = if active_internal { 1.0 } else { 0.0 };
        let target_ab_mix = if active_internal && self.config.gain_matched_bypass { 1.0 } else { 0.0 };
        let target_mono_mix = if active_internal && self.config.mono_fold { 1.0 } else { 0.0 };
        let target_left = if active_internal { self.target_left_gain } else { 1.0 };
        let target_right = if active_internal { self.target_right_gain } else { 1.0 };
        modular_settling
            || (self.current_master_bypass_wet_mix - target_wet_mix).abs() > 1e-6
            || (self.current_stage1_linear - self.last_stage1_target).abs() > 1e-6
            || (self.current_left_gain - target_left).abs() > 1e-6
            || (self.current_right_gain - target_right).abs() > 1e-6
            || (self.current_mono_mix - target_mono_mix).abs() > 1e-6
            || (self.current_ab_mix - target_ab_mix).abs() > 1e-6
            || (self.current_limiter_mix - target_limiter_mix).abs() > 1e-6
    }

    #[inline]
    fn update_settling_flag(&self) {
        self.settling_flag.store(self.compute_is_settling(), Ordering::Relaxed);
    }

    pub fn is_settling(&self) -> bool {
        self.settling_flag.load(Ordering::Relaxed)
    }

    pub fn mark_processed(&self) {
        self.has_processed_samples.store(true, Ordering::Relaxed);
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

    #[test]
    fn atomic_telemetry_resets_safely_and_steady_stereo_biquad_matches_reference() {
        let mut engine = TonewiseRtDspEngine::new(48000, 2);
        let mut cfg = RtDspConfig {
            enabled: true,
            limiter_enabled: true,
            limiter_ceiling_db: -0.2,
            night_drc_strength: 2,
            ..Default::default()
        };
        cfg.set_bands(&[RtBiquadBand {
            kind: FilterKind::Peaking,
            channel: ChannelScope::All,
            enabled: true,
            freq_hz: 1000.0,
            gain_db: 3.0,
            q: 1.0,
        }]);
        engine.configure(cfg);
        let mut buf = vec![0.0f64; 2048 * 2];
        for f in 0..2048 {
            let v = 0.85 * (2.0 * PI * 1000.0 * (f as f64) / 48000.0).sin();
            buf[f * 2] = v;
            buf[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut buf, 2048, 0.0);
        // Non-resetting read preserves peak
        let t1 = engine.read_telemetry(false);
        let t2 = engine.read_telemetry(true);
        assert!(t1.peak_true_peak_db > -20.0, "expected active peak, got {}", t1.peak_true_peak_db);
        assert!((t1.peak_true_peak_db - t2.peak_true_peak_db).abs() < 1e-6);
        let t3 = engine.read_telemetry(false);
        assert_eq!(t3.peak_true_peak_db, -120.0);

        // Steady-state stereo biquad fast path yields finite output with positive gain at 1 kHz
        let mut bq_eng = TonewiseRtDspEngine::new(48000, 2);
        let mut bq_cfg = RtDspConfig {
            enabled: true,
            limiter_enabled: false,
            ..Default::default()
        };
        bq_cfg.set_bands(&[RtBiquadBand {
            kind: FilterKind::Peaking,
            channel: ChannelScope::All,
            enabled: true,
            freq_hz: 1000.0,
            gain_db: 6.0,
            q: 1.0,
        }]);
        bq_eng.configure(bq_cfg);
        let mut bq_buf = vec![0.0f64; 1024 * 2];
        for f in 0..1024 {
            let v = 0.25 * (2.0 * PI * 1000.0 * (f as f64) / 48000.0).sin();
            bq_buf[f * 2] = v;
            bq_buf[f * 2 + 1] = v;
        }
        bq_eng.process_biquad_f64(&mut bq_buf, 1024);
        assert!(bq_buf.iter().all(|s| s.is_finite()));
        let peak_l = bq_buf.iter().step_by(2).skip(512).fold(0.0f64, |m, &x| m.max(x.abs()));
        assert!(peak_l > 0.45 && peak_l < 0.55, "expected ~+6dB boost peak ~0.50, got {peak_l}");
    }

    #[test]
    fn crossfeed_all_4_models_preserve_stereo_polarity_and_flat_midrange_mono() {
        for model in [
            CrossfeedModel::Bauer,
            CrossfeedModel::Bs2bCmoy,
            CrossfeedModel::Bs2bJmeier,
            CrossfeedModel::Linkwitz,
        ] {
            let mut engine = TonewiseRtDspEngine::new(48000, 2);
            engine.configure(RtDspConfig {
                enabled: true,
                crossfeed_enabled: true,
                crossfeed_model: model,
                crossfeed_cutoff_hz: 700.0,
                crossfeed_feed_db: 4.5,
                crossfeed_delay_ms: 0.28,
                limiter_enabled: false,
                ..Default::default()
            });

            // 1. Low-frequency (50 Hz) left-only stereo polarity MUST stay positive (L > R, never inverted)
            let frames = 4096usize;
            let mut left_only = vec![0.0f64; frames * 2];
            for f in 0..frames {
                left_only[f * 2] = 0.5 * (2.0 * PI * 50.0 * (f as f64) / 48000.0).sin();
            }
            engine.process_full_f64(&mut left_only, frames, 0.0);
            let rms_l = (left_only.iter().step_by(2).skip(frames / 2).map(|x| x * x).sum::<f64>()
                / (frames / 2) as f64)
                .sqrt();
            let rms_r = (left_only.iter().skip(1).step_by(2).skip(frames / 2).map(|x| x * x).sum::<f64>()
                / (frames / 2) as f64)
                .sqrt();
            let sep_db = 20.0 * (rms_l / rms_r.max(1e-9)).log10();
            assert!(
                sep_db > 3.5,
                "model={model:?} inverted or collapsed stereo bass separation: {sep_db:.2} dB"
            );

            // 2. Mono response across 60..6000 Hz must have NO bass bloat or comb-filter crater
            let measure_mono_db = |eng: &mut TonewiseRtDspEngine, freq: f64| -> f64 {
                eng.reset_state();
                let mut buf = vec![0.0f64; frames * 2];
                for f in 0..frames {
                    let s = 0.4 * (2.0 * PI * freq * (f as f64) / 48000.0).sin();
                    buf[f * 2] = s;
                    buf[f * 2 + 1] = s;
                }
                eng.process_full_f64(&mut buf, frames, 0.0);
                let out_rms = (buf.iter().step_by(2).skip(frames / 2).map(|x| x * x).sum::<f64>()
                    / (frames / 2) as f64)
                    .sqrt();
                let in_rms = 0.4 * std::f64::consts::FRAC_1_SQRT_2;
                20.0 * (out_rms / in_rms).log10()
            };
            for freq in [60.0, 200.0, 700.0, 1000.0, 2000.0, 6000.0] {
                let db = measure_mono_db(&mut engine, freq);
                assert!(
                    db.abs() < 1.25,
                    "model={model:?} mono response anomaly at {freq} Hz: {db:.2} dB"
                );
            }
        }
    }

    #[test]
    fn limiter_has_zero_thd_below_ceiling_and_catches_shifted_impulse_isp() {
        // 1. Clean sine at -0.25 dBFS (0.9716) with ceiling -0.20 dBFS (0.9772) => 0.000% THD
        let mut engine = TonewiseRtDspEngine::new(48000, 2);
        engine.configure(RtDspConfig {
            enabled: true,
            limiter_enabled: true,
            limiter_ceiling_db: -0.2,
            ..Default::default()
        });
        let frames = 2048usize;
        let amp = 10.0_f64.powf(-0.25 / 20.0);
        let mut buf = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = amp * (2.0 * PI * 1000.0 * (f as f64) / 48000.0).sin();
            buf[f * 2] = v;
            buf[f * 2 + 1] = v;
        }
        let orig = buf.clone();
        engine.process_full_f64(&mut buf, frames, 0.0);
        let delay = engine.limiter_delay_samples;
        let mut max_err = 0.0f64;
        for f in (delay + 128)..(frames - 16) {
            let err = (buf[f * 2] - orig[(f - delay) * 2]).abs();
            if err > max_err {
                max_err = err;
            }
        }
        assert!(
            max_err < 1e-12,
            "limiter distorted clean -0.25 dBFS signal below -0.20 dBFS ceiling: max_err={max_err}"
        );

        // 2. fs/4 pattern [0.95, 0.95, -0.95, -0.95] with ISP = 1.343 (+2.56 dBTP) must be caught
        engine.reset_state();
        let mut isp = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = if (f & 2) == 0 { 0.95 } else { -0.95 };
            isp[f * 2] = v;
            isp[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut isp, frames, 0.0);
        let tel = engine.read_telemetry(true);
        assert!(
            tel.limiter_gr_db < -1.5,
            "expected limiter to engage on fs/4 ISP, got gr={:.2} dB",
            tel.limiter_gr_db
        );
        assert!(
            tel.peak_true_peak_db <= -0.1,
            "expected post-limiter true peak <= -0.1 dBTP, got {:.2} dBTP",
            tel.peak_true_peak_db
        );
        assert_eq!(tel.true_peak_clip_count, 0);
    }

    #[test]
    fn low_shelf_disable_ramp_has_no_sample1_pole_collapse_spike() {
        let mut engine = TonewiseRtDspEngine::new(48000, 2);
        let mut cfg_on = RtDspConfig {
            enabled: true,
            limiter_enabled: false,
            ..Default::default()
        };
        cfg_on.set_bands(&[RtBiquadBand {
            kind: FilterKind::LowShelf,
            channel: ChannelScope::All,
            enabled: true,
            freq_hz: 40.0,
            gain_db: 6.0,
            q: 0.707,
        }]);
        engine.configure(cfg_on);

        let frames = 4096usize;
        let mut warmup = vec![0.0f64; frames * 2];
        for f in 0..frames {
            let v = 0.25 * (2.0 * PI * 40.0 * (f as f64) / 48000.0).sin();
            warmup[f * 2] = v;
            warmup[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut warmup, frames, 0.0);
        let prev = warmup[(frames - 1) * 2];
        let prev2 = warmup[(frames - 2) * 2];
        let steady_slope = (prev - prev2).abs().max(1e-4);

        let mut cfg_off = RtDspConfig {
            enabled: true,
            limiter_enabled: false,
            ..Default::default()
        };
        cfg_off.set_bands(&[RtBiquadBand {
            kind: FilterKind::LowShelf,
            channel: ChannelScope::All,
            enabled: false,
            freq_hz: 40.0,
            gain_db: 6.0,
            q: 0.707,
        }]);
        engine.configure(cfg_off);

        let mut ramp_buf = vec![0.0f64; 1024 * 2];
        for f in 0..1024 {
            let v = 0.25 * (2.0 * PI * 40.0 * ((frames + f) as f64) / 48000.0).sin();
            ramp_buf[f * 2] = v;
            ramp_buf[f * 2 + 1] = v;
        }
        engine.process_full_f64(&mut ramp_buf, 1024, 0.0);
        let first_step = (ramp_buf[0] - prev).abs();
        assert!(
            first_step < steady_slope * 3.0 + 0.01,
            "Sample 1 pole-collapse spike detected: step={first_step:.5} vs steady_slope={steady_slope:.5}"
        );
    }

    #[test]
    fn resonant_low_shelf_peak_boost_is_detected_by_auto_eq() {
        let boost = compute_cascaded_peak_boost_db(
            &[RtBiquadBand {
                kind: FilterKind::LowShelf,
                channel: ChannelScope::All,
                enabled: true,
                freq_hz: 100.0,
                gain_db: 6.0,
                q: 4.0,
            }],
            48000.0,
        );
        assert!(
            boost > 12.0,
            "expected resonant LowShelf overshoot >12 dB at ~81 Hz, got {boost:.2} dB"
        );
    }
}

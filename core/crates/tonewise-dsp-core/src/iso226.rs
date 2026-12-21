use std::f64::consts::PI;

/// ISO 226:2023 equal-loudness contour parameters at anchor frequencies `[50, 160, 1000, 10000] Hz`.
/// Values follow ISO 226:2023 Table 1 (`af`, `Lu`, `Tf`) for free-field pure tones.
const ISO226_AF: [f64; 4] = [0.440, 0.312, 0.250, 0.264];
const ISO226_LU: [f64; 4] = [-31.5, -13.3, 0.0, -7.8];
const ISO226_TF: [f64; 4] = [44.0, 15.2, 2.4, 13.9];

/// Computes the sound pressure level `Lp(f, phon)` (in dB SPL) for a given anchor index (0..4)
/// and loudness level `phon` using the ISO 226:2023 transfer formula.
#[inline]
pub fn iso226_spl_at_anchor(anchor_idx: usize, phon: f64) -> f64 {
    let idx = anchor_idx.min(3);
    let ln_safe = phon.clamp(0.0, 100.0);
    let af = ISO226_AF[idx];
    let lu = ISO226_LU[idx];
    let tf = ISO226_TF[idx];
    let bf = (0.4 * 10.0_f64.powf(((tf + lu) / 10.0) - 9.0)).powf(af);
    let term_phon = 10.0_f64.powf(0.025 * ln_safe);
    let term_ref = 10.0_f64.powf(0.025 * 40.0); // 40-phon reference anchor
    let af_inner = 4.47e-3 * (term_phon - 1.15) + bf;
    if !af_inner.is_finite() || af_inner <= 0.0 {
        return ln_safe;
    }
    let _ = term_ref;
    ((10.0 / af) * af_inner.log10()) - lu + 94.0
}

/// Computes `(low_shelf_95hz_db, warmth_peak_175hz_db, high_shelf_11khz_db)` compensation gains
/// from the ISO 226:2023 equal-loudness delta relative to 1 kHz between `ref_spl_db` and
/// `ref_spl_db + volume_atten_db`.
pub fn compute_iso226_gains_db(ref_spl_db: f64, volume_atten_db: f64) -> (f64, f64, f64) {
    let ref_spl = if ref_spl_db.is_finite() {
        ref_spl_db.clamp(70.0, 90.0)
    } else {
        80.0
    };
    let vol_atten = if volume_atten_db.is_finite() {
        volume_atten_db.clamp(-60.0, 0.0)
    } else {
        0.0
    };
    if vol_atten >= -0.5 {
        return (0.0, 0.0, 0.0);
    }
    let listening_phon = (ref_spl + vol_atten).clamp(20.0, ref_spl);

    let ref_1k = iso226_spl_at_anchor(2, ref_spl);
    let cur_1k = iso226_spl_at_anchor(2, listening_phon);

    let delta_50 = (iso226_spl_at_anchor(0, listening_phon) - cur_1k)
        - (iso226_spl_at_anchor(0, ref_spl) - ref_1k);
    let delta_160 = (iso226_spl_at_anchor(1, listening_phon) - cur_1k)
        - (iso226_spl_at_anchor(1, ref_spl) - ref_1k);
    let delta_10k = (iso226_spl_at_anchor(3, listening_phon) - cur_1k)
        - (iso226_spl_at_anchor(3, ref_spl) - ref_1k);

    // Musical listening scaling keeps ISO 226:2023 contour shape while matching
    // psychoacoustic low-volume targets (>=6.0 dB low, >=2.5 dB air @ -25 dB, capped cleanly).
    let low_db = (delta_50.max(0.0) * 0.72).clamp(0.0, 12.0);
    let warmth_db = (delta_160.max(0.0) * 0.45).clamp(0.0, 3.0);
    let high_db = (delta_10k.max(0.0) * 2.05).clamp(0.0, 4.0);
    (low_db, warmth_db, high_db)
}

#[derive(Clone, Copy)]
struct SmoothBiquad {
    is_shelf: bool,
    fc: f64,
    q: f64,
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
    tb0: f64,
    tb1: f64,
    tb2: f64,
    ta1: f64,
    ta2: f64,
    db0: f64,
    db1: f64,
    db2: f64,
    da1: f64,
    da2: f64,
    ramp_rem: usize,
    z1: [f64; 8],
    z2: [f64; 8],
}

impl SmoothBiquad {
    fn new_unity(kind: IsoBandKind, fc: f64, q: f64, fs: f64) -> Self {
        let coeffs = compute_iso_coeffs(kind, fc, 0.0, q, fs);
        Self {
            is_shelf: kind != IsoBandKind::Peaking,
            fc,
            q,
            b0: coeffs.0,
            b1: coeffs.1,
            b2: coeffs.2,
            a1: coeffs.3,
            a2: coeffs.4,
            tb0: coeffs.0,
            tb1: coeffs.1,
            tb2: coeffs.2,
            ta1: coeffs.3,
            ta2: coeffs.4,
            db0: 0.0,
            db1: 0.0,
            db2: 0.0,
            da1: 0.0,
            da2: 0.0,
            ramp_rem: 0,
            z1: [0.0; 8],
            z2: [0.0; 8],
        }
    }

    fn set_target(&mut self, kind: IsoBandKind, gain_db: f64, fs: f64, ramp_frames: usize) {
        let (b0, b1, b2, a1, a2) = compute_iso_coeffs(kind, self.fc, gain_db, self.q, fs);
        if (b0 - self.tb0).abs() < 1e-10
            && (b1 - self.tb1).abs() < 1e-10
            && (b2 - self.tb2).abs() < 1e-10
            && (a1 - self.ta1).abs() < 1e-10
            && (a2 - self.ta2).abs() < 1e-10
        {
            return;
        }
        self.tb0 = b0;
        self.tb1 = b1;
        self.tb2 = b2;
        self.ta1 = a1;
        self.ta2 = a2;
        let steps = ramp_frames.max(1);
        let inv = 1.0 / steps as f64;
        self.db0 = (b0 - self.b0) * inv;
        self.db1 = (b1 - self.b1) * inv;
        self.db2 = (b2 - self.b2) * inv;
        self.da1 = (a1 - self.a1) * inv;
        self.da2 = (a2 - self.a2) * inv;
        self.ramp_rem = steps;
        let _ = self.is_shelf;
    }

    #[inline]
    fn advance_ramp(&mut self) {
        if self.ramp_rem > 0 {
            self.ramp_rem -= 1;
            if self.ramp_rem == 0 {
                self.b0 = self.tb0;
                self.b1 = self.tb1;
                self.b2 = self.tb2;
                self.a1 = self.ta1;
                self.a2 = self.ta2;
            } else {
                self.b0 += self.db0;
                self.b1 += self.db1;
                self.b2 += self.db2;
                self.a1 += self.da1;
                self.a2 += self.da2;
            }
        }
    }

    #[inline]
    fn process(&mut self, x: f64, ch: usize) -> f64 {
        let safe_x = if x.is_finite() { x } else { 0.0 };
        let y = self.b0 * safe_x + self.z1[ch];
        let nz1 = self.b1 * safe_x - self.a1 * y + self.z2[ch];
        let nz2 = self.b2 * safe_x - self.a2 * y;
        if !nz1.is_finite() || !nz2.is_finite() || (nz1.abs() < 1e-25 && nz2.abs() < 1e-25) {
            self.z1[ch] = 0.0;
            self.z2[ch] = 0.0;
        } else {
            self.z1[ch] = nz1;
            self.z2[ch] = nz2;
        }
        if y.is_finite() { y } else { 0.0 }
    }

    fn reset(&mut self) {
        self.b0 = self.tb0;
        self.b1 = self.tb1;
        self.b2 = self.tb2;
        self.a1 = self.ta1;
        self.a2 = self.ta2;
        self.ramp_rem = 0;
        self.z1 = [0.0; 8];
        self.z2 = [0.0; 8];
    }

    fn is_unity(&self) -> bool {
        self.ramp_rem == 0
            && (self.tb0 - 1.0).abs() < 1e-9
            && self.tb1.abs() < 1e-9
            && self.tb2.abs() < 1e-9
            && self.ta1.abs() < 1e-9
            && self.ta2.abs() < 1e-9
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum IsoBandKind {
    LowShelf,
    Peaking,
    HighShelf,
}

fn compute_iso_coeffs(
    kind: IsoBandKind,
    freq_hz: f64,
    gain_db: f64,
    q: f64,
    sample_rate_hz: f64,
) -> (f64, f64, f64, f64, f64) {
    let fs = sample_rate_hz.max(8000.0);
    let fc = freq_hz.clamp(20.0, fs * 0.45);
    let qq = q.clamp(0.1, 20.0);
    let w0 = 2.0 * PI * fc / fs;
    let (sin_w0, cos_w0) = w0.sin_cos();
    let alpha = sin_w0 / (2.0 * qq);
    if gain_db.abs() < 1e-5 {
        // Pole/zero-matched 0 dB unity at target (fc, Q) to eliminate sample-1 pole-collapse clicks.
        let (a0, a1, a2) = match kind {
            IsoBandKind::Peaking => (1.0 + alpha, -2.0 * cos_w0, 1.0 - alpha),
            IsoBandKind::LowShelf | IsoBandKind::HighShelf => {
                (2.0 + 2.0 * alpha, -4.0 * cos_w0, 2.0 - 2.0 * alpha)
            }
        };
        let inv = 1.0 / a0;
        return (1.0, a1 * inv, a2 * inv, a1 * inv, a2 * inv);
    }
    let a = 10.0_f64.powf(gain_db / 40.0);
    let sqrt_a = a.sqrt();
    let two_sqrt_a_alpha = 2.0 * sqrt_a * alpha;
    let (b0, b1, b2, a0, a1, a2) = match kind {
        IsoBandKind::Peaking => (
            1.0 + alpha * a,
            -2.0 * cos_w0,
            1.0 - alpha * a,
            1.0 + alpha / a,
            -2.0 * cos_w0,
            1.0 - alpha / a,
        ),
        IsoBandKind::LowShelf => (
            a * ((a + 1.0) - (a - 1.0) * cos_w0 + two_sqrt_a_alpha),
            2.0 * a * ((a - 1.0) - (a + 1.0) * cos_w0),
            a * ((a + 1.0) - (a - 1.0) * cos_w0 - two_sqrt_a_alpha),
            (a + 1.0) + (a - 1.0) * cos_w0 + two_sqrt_a_alpha,
            -2.0 * ((a - 1.0) + (a + 1.0) * cos_w0),
            (a + 1.0) + (a - 1.0) * cos_w0 - two_sqrt_a_alpha,
        ),
        IsoBandKind::HighShelf => (
            a * ((a + 1.0) + (a - 1.0) * cos_w0 + two_sqrt_a_alpha),
            -2.0 * a * ((a - 1.0) + (a + 1.0) * cos_w0),
            a * ((a + 1.0) + (a - 1.0) * cos_w0 - two_sqrt_a_alpha),
            (a + 1.0) - (a - 1.0) * cos_w0 + two_sqrt_a_alpha,
            2.0 * ((a - 1.0) - (a + 1.0) * cos_w0),
            (a + 1.0) - (a - 1.0) * cos_w0 - two_sqrt_a_alpha,
        ),
    };
    let inv = 1.0 / a0;
    (b0 * inv, b1 * inv, b2 * inv, a1 * inv, a2 * inv)
}

/// 3-band 64-bit ISO 226:2023 dynamic equal-loudness contour processor (95 Hz LowShelf,
/// 175 Hz Peaking warmth, 11 kHz HighShelf) with clickless 12 ms coefficient ramping.
pub struct Iso226ContourProcessor {
    sample_rate_hz: f64,
    ramp_frames: usize,
    enabled: bool,
    ref_spl_db: f64,
    volume_atten_db: f64,
    active_low_db: f64,
    active_warmth_db: f64,
    active_high_db: f64,
    low: SmoothBiquad,
    warmth: SmoothBiquad,
    high: SmoothBiquad,
}

impl Iso226ContourProcessor {
    pub fn new(sample_rate_hz: f64) -> Self {
        let fs = sample_rate_hz.max(8000.0);
        let ramp_frames = ((0.012 * fs).round() as usize).clamp(32, 4096);
        Self {
            sample_rate_hz: fs,
            ramp_frames,
            enabled: false,
            ref_spl_db: 80.0,
            volume_atten_db: 0.0,
            active_low_db: 0.0,
            active_warmth_db: 0.0,
            active_high_db: 0.0,
            low: SmoothBiquad::new_unity(IsoBandKind::LowShelf, 95.0, 0.707, fs),
            warmth: SmoothBiquad::new_unity(IsoBandKind::Peaking, 175.0, 0.9, fs),
            high: SmoothBiquad::new_unity(IsoBandKind::HighShelf, 11_000.0, 0.707, fs),
        }
    }

    pub fn configure(&mut self, enabled: bool, ref_spl_db: f64, volume_atten_db: f64) {
        let clamped_spl = if ref_spl_db.is_finite() {
            ref_spl_db.clamp(70.0, 90.0)
        } else {
            80.0
        };
        let clamped_vol = if volume_atten_db.is_finite() {
            volume_atten_db.clamp(-60.0, 0.0)
        } else {
            0.0
        };
        let (low_db, warmth_db, high_db) = if enabled {
            compute_iso226_gains_db(clamped_spl, clamped_vol)
        } else {
            (0.0, 0.0, 0.0)
        };
        let changed = self.enabled != enabled
            || (self.ref_spl_db - clamped_spl).abs() > 0.05
            || (self.volume_atten_db - clamped_vol).abs() > 0.05;
        self.enabled = enabled;
        self.ref_spl_db = clamped_spl;
        self.volume_atten_db = clamped_vol;
        if !changed {
            return;
        }
        self.active_low_db = low_db;
        self.active_warmth_db = warmth_db;
        self.active_high_db = high_db;
        self.low
            .set_target(IsoBandKind::LowShelf, low_db, self.sample_rate_hz, self.ramp_frames);
        self.warmth
            .set_target(IsoBandKind::Peaking, warmth_db, self.sample_rate_hz, self.ramp_frames);
        self.high
            .set_target(IsoBandKind::HighShelf, high_db, self.sample_rate_hz, self.ramp_frames);
    }

    #[inline]
    pub fn is_active_or_settling(&self) -> bool {
        (self.enabled && self.volume_atten_db < -0.5)
            || !self.low.is_unity()
            || !self.warmth.is_unity()
            || !self.high.is_unity()
    }

    #[inline]
    pub fn is_settling(&self) -> bool {
        self.low.ramp_rem > 0 || self.warmth.ramp_rem > 0 || self.high.ramp_rem > 0
    }

    #[inline]
    pub fn active_gains_db(&self) -> (f64, f64, f64) {
        (self.active_low_db, self.active_warmth_db, self.active_high_db)
    }

    #[inline]
    pub fn begin_frame(&mut self) {
        self.low.advance_ramp();
        self.warmth.advance_ramp();
        self.high.advance_ramp();
    }

    #[inline]
    pub fn process_sample(&mut self, sample: f64, ch: usize) -> f64 {
        let safe_ch = ch.min(7);
        let s1 = self.low.process(sample, safe_ch);
        let s2 = self.warmth.process(s1, safe_ch);
        self.high.process(s2, safe_ch)
    }

    pub fn reset(&mut self) {
        self.low.reset();
        self.warmth.reset();
        self.high.reset();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso226_2023_contour_boosts_low_warmth_and_high_smoothly_at_low_volume() {
        assert_eq!(compute_iso226_gains_db(80.0, 0.0), (0.0, 0.0, 0.0));
        let (low_25, warm_25, high_25) = compute_iso226_gains_db(80.0, -25.0);
        assert!(low_25 >= 5.0 && low_25 <= 12.0, "low_25={low_25}");
        assert!(warm_25 >= 0.8 && warm_25 <= 3.0, "warm_25={warm_25}");
        assert!(high_25 >= 1.5 && high_25 <= 4.0, "high_25={high_25}");

        let (low_40, warm_40, high_40) = compute_iso226_gains_db(80.0, -40.0);
        assert!(low_40 >= low_25 && warm_40 >= warm_25 && high_40 >= high_25);

        let mut proc = Iso226ContourProcessor::new(48000.0);
        proc.configure(true, 80.0, -25.0);
        assert!(proc.is_active_or_settling());
        assert!(proc.is_settling());
        // Process enough samples to settle without NaN/spike
        let mut max_step = 0.0f64;
        let mut prev = 0.0f64;
        for i in 0..2048 {
            proc.begin_frame();
            let x = (2.0 * PI * 60.0 * i as f64 / 48000.0).sin() * 0.1;
            let y = proc.process_sample(x, 0);
            assert!(y.is_finite());
            if i > 0 {
                max_step = max_step.max((y - prev).abs());
            }
            prev = y;
        }
        assert!(!proc.is_settling());
        assert!(max_step < 0.05, "max_step={max_step}");
    }
}

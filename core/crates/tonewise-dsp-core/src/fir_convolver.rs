use std::f64::consts::PI;

pub const MAX_FIR_TAPS: usize = 65_536;
const DEFAULT_PARTITION_SIZE: usize = 256;

#[derive(Clone, Copy, Default)]
pub struct Complex64 {
    pub re: f64,
    pub im: f64,
}

impl Complex64 {
    #[inline]
    pub const fn new(re: f64, im: f64) -> Self {
        Self { re, im }
    }

    #[inline]
    pub fn mul_add_into(&self, other: &Self, acc: &mut Self) {
        acc.re += self.re * other.re - self.im * other.im;
        acc.im += self.re * other.im + self.im * other.re;
    }
}

/// Pure-Rust in-place radix-2 Cooley-Tukey complex FFT (`len` must be a power of 2).
pub fn fft_in_place(buf: &mut [Complex64], inverse: bool) {
    let n = buf.len();
    debug_assert!(n.is_power_of_two());
    if n <= 1 {
        return;
    }
    // Bit-reversal permutation
    let mut j = 0usize;
    for i in 1..n {
        let mut bit = n >> 1;
        while (j & bit) != 0 {
            j ^= bit;
            bit >>= 1;
        }
        j ^= bit;
        if i < j {
            buf.swap(i, j);
        }
    }
    let sign = if inverse { 1.0 } else { -1.0 };
    let mut len = 2usize;
    while len <= n {
        let half = len >> 1;
        let angle = sign * (2.0 * PI) / (len as f64);
        let wlen = Complex64::new(angle.cos(), angle.sin());
        let mut i = 0usize;
        while i < n {
            let mut w = Complex64::new(1.0, 0.0);
            for k in 0..half {
                let u = buf[i + k];
                let v_raw = buf[i + k + half];
                let v = Complex64::new(
                    v_raw.re * w.re - v_raw.im * w.im,
                    v_raw.re * w.im + v_raw.im * w.re,
                );
                buf[i + k] = Complex64::new(u.re + v.re, u.im + v.im);
                buf[i + k + half] = Complex64::new(u.re - v.re, u.im - v.im);
                let next_re = w.re * wlen.re - w.im * wlen.im;
                let next_im = w.re * wlen.im + w.im * wlen.re;
                w.re = next_re;
                w.im = next_im;
            }
            i += len;
        }
        len <<= 1;
    }
    if inverse {
        let inv_n = 1.0 / (n as f64);
        for c in buf.iter_mut() {
            c.re *= inv_n;
            c.im *= inv_n;
        }
    }
}

pub(crate) fn bessel_i0(x: f64) -> f64 {
    let mut sum = 1.0;
    let mut term = 1.0;
    let half_x = 0.5 * x;
    for k in 1..=30 {
        let ratio = half_x / (k as f64);
        term *= ratio * ratio;
        sum += term;
        if term < 1e-16 * sum {
            break;
        }
    }
    sum
}

/// Kaiser-windowed sinc resampling for impulse responses when `ir_rate != target_rate`.
pub fn resample_impulse_kaiser(ir: &[f64], src_rate: u32, dst_rate: u32) -> Vec<f64> {
    if ir.is_empty() || src_rate == 0 || dst_rate == 0 || src_rate == dst_rate {
        return ir.iter().map(|&v| if v.is_finite() { v } else { 0.0 }).collect();
    }
    let src_clamped = src_rate.clamp(8_000, 768_000) as f64;
    let dst_clamped = dst_rate.clamp(8_000, 768_000) as f64;
    let ratio = dst_clamped / src_clamped;
    let out_len = ((ir.len() as f64 * ratio).round() as usize).clamp(1, MAX_FIR_TAPS);
    let cutoff = ratio.min(1.0) * 0.45;
    let half_wing = ((16.0 / ratio.min(1.0)).ceil() as isize).clamp(1, 512);
    let beta = 9.0;
    let inv_i0 = 1.0 / bessel_i0(beta);
    let inv_ratio = 1.0 / ratio;
    let scale = ratio.min(1.0);
    let mut out = vec![0.0f64; out_len];

    for (n, slot) in out.iter_mut().enumerate() {
        let src_pos = (n as f64) * inv_ratio;
        let center = src_pos.floor() as isize;
        let mut acc = 0.0;
        let mut w_sum = 0.0;
        for k in (center - half_wing)..=(center + half_wing) {
            if k < 0 || (k as usize) >= ir.len() {
                continue;
            }
            let d = src_pos - k as f64;
            let norm = d / (half_wing as f64 + 1.0);
            let arg = 1.0 - norm * norm;
            if arg <= 0.0 {
                continue;
            }
            let win = bessel_i0(beta * arg.sqrt()) * inv_i0;
            let arg_s = 2.0 * cutoff * d;
            let sinc = if arg_s.abs() < 1e-12 {
                2.0 * cutoff
            } else {
                (PI * arg_s).sin() / (PI * d)
            };
            let w = sinc * win;
            acc += ir[k as usize] * w;
            w_sum += w;
        }
        let _ = w_sum;
        *slot = acc * scale * 2.0;
    }

    // Preserve total impulse energy
    let src_e: f64 = ir.iter().map(|v| v * v).sum();
    let dst_e: f64 = out.iter().map(|v| v * v).sum();
    if src_e > 1e-20 && dst_e > 1e-20 {
        let g = (src_e / dst_e).sqrt();
        for v in &mut out {
            *v *= g;
        }
    }
    out
}

struct ChannelConvolver {
    part_size: usize,
    fft_size: usize,
    num_parts: usize,
    ir_spectra: Vec<Vec<Complex64>>,
    fdl: Vec<Vec<Complex64>>,
    fdl_pos: usize,
    in_buf: Vec<f64>,
    in_pos: usize,
    out_buf: Vec<f64>,
    fft_work: Vec<Complex64>,
    acc_work: Vec<Complex64>,
    dry_ring: Vec<f64>,
    dry_pos: usize,
}

impl ChannelConvolver {
    fn from_ir(ir: &[f64], part_size: usize, peak_delay: usize) -> Self {
        let fft_size = part_size * 2;
        let num_parts = ir.len().div_ceil(part_size).max(1);
        let mut ir_spectra = Vec::with_capacity(num_parts);
        let mut fft_buf = vec![Complex64::default(); fft_size];
        for p in 0..num_parts {
            for slot in &mut fft_buf {
                *slot = Complex64::default();
            }
            let start = p * part_size;
            let end = (start + part_size).min(ir.len());
            for (i, &tap) in ir[start..end].iter().enumerate() {
                let safe_tap = if tap.is_finite() { tap } else { 0.0 };
                fft_buf[i] = Complex64::new(safe_tap, 0.0);
            }
            fft_in_place(&mut fft_buf, false);
            ir_spectra.push(fft_buf.clone());
        }
        let dry_len = (peak_delay + 1).max(1);
        Self {
            part_size,
            fft_size,
            num_parts,
            ir_spectra,
            fdl: vec![vec![Complex64::default(); fft_size]; num_parts],
            fdl_pos: 0,
            in_buf: vec![0.0; fft_size],
            in_pos: 0,
            out_buf: vec![0.0; part_size],
            fft_work: vec![Complex64::default(); fft_size],
            acc_work: vec![Complex64::default(); fft_size],
            dry_ring: vec![0.0; dry_len],
            dry_pos: 0,
        }
    }

    #[inline]
    fn process_sample(&mut self, sample: f64, dry_wet_mix: f64) -> f64 {
        let safe = if sample.is_finite() { sample } else { 0.0 };
        let dry = if self.dry_ring.len() == 1 {
            safe
        } else {
            let d = self.dry_ring[self.dry_pos];
            self.dry_ring[self.dry_pos] = safe;
            self.dry_pos += 1;
            if self.dry_pos >= self.dry_ring.len() {
                self.dry_pos = 0;
            }
            d
        };

        // Overlap-save input slide
        self.in_buf[self.part_size + self.in_pos] = safe;
        let wet = self.out_buf[self.in_pos];
        self.in_pos += 1;

        if self.in_pos >= self.part_size {
            for i in 0..self.fft_size {
                self.fft_work[i] = Complex64::new(self.in_buf[i], 0.0);
            }
            fft_in_place(&mut self.fft_work, false);
            self.fdl[self.fdl_pos].copy_from_slice(&self.fft_work);

            for slot in &mut self.acc_work {
                *slot = Complex64::default();
            }
            for p in 0..self.num_parts {
                let hist_idx = (self.fdl_pos + self.num_parts - p) % self.num_parts;
                let x = &self.fdl[hist_idx];
                let h = &self.ir_spectra[p];
                for k in 0..self.fft_size {
                    x[k].mul_add_into(&h[k], &mut self.acc_work[k]);
                }
            }
            fft_in_place(&mut self.acc_work, true);
            for i in 0..self.part_size {
                self.out_buf[i] = self.acc_work[self.part_size + i].re;
            }
            // Shift overlap-save history left by part_size
            self.in_buf.copy_within(self.part_size..self.fft_size, 0);
            self.in_pos = 0;
            self.fdl_pos = (self.fdl_pos + 1) % self.num_parts;
        }

        dry * (1.0 - dry_wet_mix) + wet * dry_wet_mix
    }

    fn reset(&mut self) {
        for slot in &mut self.fdl {
            for c in slot.iter_mut() {
                *c = Complex64::default();
            }
        }
        self.fdl_pos = 0;
        self.in_buf.fill(0.0);
        self.in_pos = 0;
        self.out_buf.fill(0.0);
        self.dry_ring.fill(0.0);
        self.dry_pos = 0;
    }
}

/// Uniform partitioned overlap-save FFT convolver (max 65,536 taps) with automatic
/// peak-delay dry alignment and 15 ms clickless crossfade on IR swap.
pub struct RustPartitionedFirConvolver {
    sample_rate_hz: u32,
    channels: usize,
    part_size: usize,
    peak_delay_samples: usize,
    tap_count: usize,
    target_mix: f64,
    current_mix: f64,
    mix_ramp_coeff: f64,
    primary: Vec<ChannelConvolver>,
    fading_old: Option<Vec<ChannelConvolver>>,
    retired_old: Option<Vec<ChannelConvolver>>,
    swap_fade: f64,
    swap_step: f64,
}

impl RustPartitionedFirConvolver {
    pub fn new(
        sample_rate_hz: u32,
        channels: usize,
        left_ir: &[f64],
        right_ir: &[f64],
        ir_sample_rate_hz: u32,
        dry_wet_mix: f64,
    ) -> Self {
        let ch = channels.clamp(1, 8);
        let sr = sample_rate_hz.max(8000);
        let fs = sr as f64;
        let part_size = DEFAULT_PARTITION_SIZE;
        let mut l = resample_impulse_kaiser(
            &left_ir[..left_ir.len().min(MAX_FIR_TAPS)],
            if ir_sample_rate_hz == 0 { sr } else { ir_sample_rate_hz },
            sr,
        );
        let mut r = if right_ir.is_empty() {
            l.clone()
        } else {
            resample_impulse_kaiser(
                &right_ir[..right_ir.len().min(MAX_FIR_TAPS)],
                if ir_sample_rate_hz == 0 { sr } else { ir_sample_rate_hz },
                sr,
            )
        };
        if l.is_empty() {
            l.push(1.0);
        }
        if r.is_empty() {
            r = l.clone();
        }
        let peak_l = l
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.abs().partial_cmp(&b.1.abs()).unwrap_or(std::cmp::Ordering::Equal))
            .map(|(i, _)| i)
            .unwrap_or(0);
        let peak_r = r
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.abs().partial_cmp(&b.1.abs()).unwrap_or(std::cmp::Ordering::Equal))
            .map(|(i, _)| i)
            .unwrap_or(0);
        let peak_delay = peak_l.max(peak_r);
        let tap_count = l.len().max(r.len());

        let mut primary = Vec::with_capacity(ch);
        for c in 0..ch {
            let ir = if c % 2 == 1 { &r } else { &l };
            primary.push(ChannelConvolver::from_ir(ir, part_size, peak_delay));
        }

        let clamped_mix = if dry_wet_mix.is_finite() {
            dry_wet_mix.clamp(0.0, 1.0)
        } else {
            1.0
        };
        let fade_frames = (0.015 * fs).round().max(16.0);
        Self {
            sample_rate_hz: sr,
            channels: ch,
            part_size,
            peak_delay_samples: peak_delay,
            tap_count,
            target_mix: clamped_mix,
            current_mix: clamped_mix,
            mix_ramp_coeff: 1.0 - (-1.0 / (0.012 * fs)).exp(),
            primary,
            fading_old: None,
            retired_old: None,
            swap_fade: 0.0,
            swap_step: 1.0 / fade_frames,
        }
    }

    pub fn swap_ir(&mut self, left_ir: &[f64], right_ir: &[f64], ir_sample_rate_hz: u32, dry_wet_mix: f64) {
        // Free any previously retired bank on the control thread, never on the RT audio thread.
        drop(self.retired_old.take());
        let old = std::mem::replace(
            &mut self.primary,
            Self::new(
                self.sample_rate_hz,
                self.channels,
                left_ir,
                right_ir,
                ir_sample_rate_hz,
                dry_wet_mix,
            )
            .primary,
        );
        self.tap_count = left_ir.len().max(right_ir.len()).min(MAX_FIR_TAPS);
        self.fading_old = Some(old);
        self.swap_fade = 1.0;
        self.set_mix(dry_wet_mix);
    }

    pub fn set_mix(&mut self, dry_wet_mix: f64) {
        if dry_wet_mix.is_finite() {
            self.target_mix = dry_wet_mix.clamp(0.0, 1.0);
        }
    }

    pub fn tap_count(&self) -> usize {
        self.tap_count
    }

    pub fn peak_delay_samples(&self) -> usize {
        self.peak_delay_samples
    }

    pub fn part_size(&self) -> usize {
        self.part_size
    }

    pub fn is_settling(&self) -> bool {
        self.swap_fade > 1e-6 || (self.target_mix - self.current_mix).abs() > 1e-6
    }

    #[inline]
    pub fn begin_frame(&mut self) {
        self.current_mix += (self.target_mix - self.current_mix) * self.mix_ramp_coeff;
        if (self.target_mix - self.current_mix).abs() < 1e-7 {
            self.current_mix = self.target_mix;
        }
        if self.swap_fade > 0.0 {
            self.swap_fade = (self.swap_fade - self.swap_step).max(0.0);
            if self.swap_fade <= 1e-6 {
                self.swap_fade = 0.0;
                // Park old bank for control-thread release instead of dropping megabytes on the RT audio thread.
                if let Some(old) = self.fading_old.take() {
                    if self.retired_old.is_none() {
                        self.retired_old = Some(old);
                    }
                }
            }
        }
    }

    #[inline]
    pub fn process_sample(&mut self, sample: f64, ch: usize) -> f64 {
        if ch >= self.primary.len() {
            return sample;
        }
        let mix = self.current_mix;
        let cur = self.primary[ch].process_sample(sample, mix);
        if let Some(ref mut old_bank) = self.fading_old {
            let old_s = old_bank[ch].process_sample(sample, mix);
            let f = self.swap_fade;
            old_s * f + cur * (1.0 - f)
        } else {
            cur
        }
    }

    pub fn reset(&mut self) {
        for c in &mut self.primary {
            c.reset();
        }
        self.fading_old = None;
        self.swap_fade = 0.0;
        self.current_mix = self.target_mix;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unit_impulse_convolves_transparently_with_partition_latency() {
        let mut ir = vec![0.0; 128];
        ir[0] = 1.0;
        let mut conv = RustPartitionedFirConvolver::new(48000, 2, &ir, &ir, 48000, 1.0);
        let mut out = Vec::with_capacity(1024);
        for i in 0..1024 {
            conv.begin_frame();
            let x = if i == 300 { 0.8 } else { 0.0 };
            out.push(conv.process_sample(x, 0));
        }
        // Output impulse appears at 300 + part_size (256) = 556
        let peak_idx = out
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.abs().partial_cmp(&b.1.abs()).unwrap())
            .unwrap()
            .0;
        assert_eq!(peak_idx, 300 + conv.part_size());
        assert!((out[peak_idx] - 0.8).abs() < 1e-10);
    }

    #[test]
    fn mismatched_rate_ir_resamples_and_preserves_energy() {
        let mut ir = vec![0.0; 64];
        ir[16] = 0.7;
        ir[17] = -0.3;
        let res = resample_impulse_kaiser(&ir, 44100, 48000);
        let e_src: f64 = ir.iter().map(|v| v * v).sum();
        let e_dst: f64 = res.iter().map(|v| v * v).sum();
        assert!(res.len() >= 68 && res.len() <= 71, "len={}", res.len());
        assert!((e_src - e_dst).abs() < 1e-9, "e_src={e_src} e_dst={e_dst}");
    }
}

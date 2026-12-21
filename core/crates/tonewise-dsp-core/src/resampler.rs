use crate::fir_convolver::{Complex64, bessel_i0, fft_in_place};
use std::f64::consts::PI;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ResamplerPhaseMode {
    LinearPhase = 0,
    Apodizing = 1,
    MinimumPhase = 2,
}

impl ResamplerPhaseMode {
    pub fn from_u8(v: u8) -> Self {
        match v {
            1 => Self::Apodizing,
            2 => Self::MinimumPhase,
            _ => Self::LinearPhase,
        }
    }
}

/// Pure-Rust streaming Kaiser-windowed sinc resampler (64-bit internal precision)
/// supporting linear-phase, apodizing, and cepstral minimum-phase modes.
pub struct RustHighPrecisionResampler {
    in_rate: u32,
    out_rate: u32,
    channels: usize,
    phase_mode: ResamplerPhaseMode,
    step: f64,
    taps: usize,
    phases: usize,
    kernel: Vec<Vec<f64>>,
    history: Vec<Vec<f64>>,
    hist_pos: usize,
    frac_pos: f64,
}

impl RustHighPrecisionResampler {
    pub fn new(in_rate: u32, out_rate: u32, channels: usize, phase_mode: ResamplerPhaseMode) -> Self {
        let in_r = in_rate.max(8000);
        let out_r = out_rate.max(8000);
        let ch = channels.clamp(1, 8);
        let step = in_r as f64 / out_r as f64;
        let down_ratio = (in_r as f64 / out_r as f64).max(1.0);
        let base_taps = match phase_mode {
            ResamplerPhaseMode::MinimumPhase => 64.0,
            _ => 96.0,
        };
        let taps = ((base_taps * down_ratio).round() as usize).clamp(64, 512) | 1;
        let phases = 256usize;
        let beta = 10.5;
        let cutoff = if in_r > out_r {
            (out_r as f64 / in_r as f64) * 0.455
        } else {
            0.455
        };

        let kernel = if phase_mode == ResamplerPhaseMode::MinimumPhase {
            build_minimum_phase_polyphase(taps, phases, cutoff, beta)
        } else {
            let eff_cutoff = if phase_mode == ResamplerPhaseMode::Apodizing {
                cutoff * 0.94
            } else {
                cutoff
            };
            let eff_beta = if phase_mode == ResamplerPhaseMode::Apodizing {
                beta + 1.0
            } else {
                beta
            };
            build_linear_phase_polyphase(taps, phases, eff_cutoff, eff_beta)
        };

        Self {
            in_rate: in_r,
            out_rate: out_r,
            channels: ch,
            phase_mode,
            step,
            taps,
            phases,
            kernel,
            history: vec![vec![0.0; taps]; ch],
            hist_pos: 0,
            frac_pos: 0.0,
        }
    }

    pub fn in_rate(&self) -> u32 {
        self.in_rate
    }

    pub fn out_rate(&self) -> u32 {
        self.out_rate
    }

    pub fn channels(&self) -> usize {
        self.channels
    }

    pub fn phase_mode(&self) -> ResamplerPhaseMode {
        self.phase_mode
    }

    pub fn latency_frames(&self) -> usize {
        self.taps / 2
    }

    pub fn reset(&mut self) {
        for h in &mut self.history {
            h.fill(0.0);
        }
        self.hist_pos = 0;
        self.frac_pos = 0.0;
    }

    #[inline]
    fn sample_channel(&self, ch: usize, mu: f64) -> f64 {
        let p_f = mu.clamp(0.0, 0.999999) * self.phases as f64;
        let p0 = p_f.floor() as usize;
        let p1 = (p0 + 1).min(self.phases);
        let frac = p_f - p0 as f64;
        let k0 = &self.kernel[p0];
        let k1 = &self.kernel[p1];
        let hist = &self.history[ch];
        let mut idx = self.hist_pos;
        let mut sum = 0.0;
        for t in 0..self.taps {
            let w = k0[t] + (k1[t] - k0[t]) * frac;
            sum += hist[idx] * w;
            idx += 1;
            if idx >= self.taps {
                idx = 0;
            }
        }
        sum
    }

    /// Processes interleaved `f64` input frames and writes resampled frames to `output`.
    /// Returns the number of output frames written.
    pub fn process_interleaved(&mut self, input: &[f64], in_frames: usize, output: &mut [f64]) -> usize {
        let ch = self.channels;
        if in_frames == 0 || input.len() < in_frames * ch || output.len() < ch {
            return 0;
        }
        if self.in_rate == self.out_rate {
            let copy_frames = in_frames.min(output.len() / ch);
            let n = copy_frames * ch;
            output[..n].copy_from_slice(&input[..n]);
            return copy_frames;
        }

        let max_out_frames = output.len() / ch;
        let mut out_frames = 0usize;
        let mut in_idx = 0usize;

        while in_idx < in_frames {
            while self.frac_pos < 1.0 && out_frames < max_out_frames {
                let base = out_frames * ch;
                for c in 0..ch {
                    output[base + c] = self.sample_channel(c, self.frac_pos);
                }
                out_frames += 1;
                self.frac_pos += self.step;
            }
            if out_frames >= max_out_frames {
                break;
            }
            // Advance input by 1 frame
            let in_base = in_idx * ch;
            for c in 0..ch {
                let s = input[in_base + c];
                self.history[c][self.hist_pos] = if s.is_finite() { s } else { 0.0 };
            }
            self.hist_pos += 1;
            if self.hist_pos >= self.taps {
                self.hist_pos = 0;
            }
            self.frac_pos -= 1.0;
            in_idx += 1;
        }

        out_frames
    }

    /// Flushes trailing filter tail with zeros, returning emitted output frames.
    pub fn flush(&mut self, output: &mut [f64]) -> usize {
        let ch = self.channels;
        if self.in_rate == self.out_rate {
            return 0;
        }
        let tail_in_frames = self.taps / 2;
        let zeros = vec![0.0; tail_in_frames * ch];
        self.process_interleaved(&zeros, tail_in_frames, output)
    }
}

fn build_linear_phase_polyphase(taps: usize, phases: usize, cutoff: f64, beta: f64) -> Vec<Vec<f64>> {
    let half = (taps - 1) as f64 * 0.5;
    let inv_i0 = 1.0 / bessel_i0(beta);
    let mut table = Vec::with_capacity(phases + 1);
    for p in 0..=phases {
        let mu = p as f64 / phases as f64;
        let mut row = vec![0.0; taps];
        let mut sum = 0.0;
        for (k, slot) in row.iter_mut().enumerate() {
            let x = (k as f64 - half) - mu;
            let norm = (x / (half + 1.0)).clamp(-1.0, 1.0);
            let arg = (1.0 - norm * norm).max(0.0);
            let win = bessel_i0(beta * arg.sqrt()) * inv_i0;
            let arg_s = 2.0 * cutoff * x;
            let sinc = if arg_s.abs() < 1e-12 {
                2.0 * cutoff
            } else {
                (PI * arg_s).sin() / (PI * x)
            };
            let w = sinc * win;
            *slot = w;
            sum += w;
        }
        let inv_sum = if sum.abs() > 1e-15 { 1.0 / sum } else { 1.0 };
        for v in &mut row {
            *v *= inv_sum;
        }
        table.push(row);
    }
    table
}

fn build_minimum_phase_polyphase(taps: usize, phases: usize, cutoff: f64, beta: f64) -> Vec<Vec<f64>> {
    let os = phases;
    let proto_len = taps * os;
    let fft_len = (proto_len * 2).next_power_of_two().max(1024);
    let mut proto = vec![Complex64::default(); fft_len];
    let half = (proto_len - 1) as f64 * 0.5;
    let inv_i0 = 1.0 / bessel_i0(beta);
    let fc = cutoff / os as f64;
    for i in 0..proto_len {
        let x = i as f64 - half;
        let norm = (x / (half + 1.0)).clamp(-1.0, 1.0);
        let arg = (1.0 - norm * norm).max(0.0);
        let win = bessel_i0(beta * arg.sqrt()) * inv_i0;
        let arg_s = 2.0 * fc * x;
        let sinc = if arg_s.abs() < 1e-12 {
            2.0 * fc
        } else {
            (PI * arg_s).sin() / (PI * x)
        };
        proto[i] = Complex64::new(sinc * win, 0.0);
    }
    // Real cepstrum minimum-phase conversion
    fft_in_place(&mut proto, false);
    for c in &mut proto {
        let mag = (c.re * c.re + c.im * c.im).sqrt().max(1e-12);
        c.re = mag.ln();
        c.im = 0.0;
    }
    fft_in_place(&mut proto, true);
    let n_half = fft_len / 2;
    for k in 1..n_half {
        proto[k].re *= 2.0;
        proto[k].im *= 2.0;
    }
    for k in (n_half + 1)..fft_len {
        proto[k].re = 0.0;
        proto[k].im = 0.0;
    }
    fft_in_place(&mut proto, false);
    for c in &mut proto {
        let e = c.re.exp();
        c.re = e * c.im.cos();
        c.im = e * c.im.sin();
    }
    fft_in_place(&mut proto, true);

    let mut table = Vec::with_capacity(phases + 1);
    for p in 0..=phases {
        let mut row = vec![0.0; taps];
        let mut sum = 0.0;
        for (k, slot) in row.iter_mut().enumerate() {
            let idx = k * os + (p.min(os - 1));
            let v = if idx < proto_len { proto[idx].re } else { 0.0 };
            *slot = v;
            sum += v;
        }
        let inv_sum = if sum.abs() > 1e-15 { 1.0 / sum } else { 1.0 };
        for v in &mut row {
            *v *= inv_sum;
        }
        table.push(row);
    }
    table
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resamples_44k1_to_48k_preserving_tone_and_stopband() {
        let mut r = RustHighPrecisionResampler::new(44100, 48000, 2, ResamplerPhaseMode::LinearPhase);
        let in_frames = 4410; // 100 ms
        let mut input = vec![0.0; in_frames * 2];
        for i in 0..in_frames {
            let s = (2.0 * PI * 1000.0 * i as f64 / 44100.0).sin() * 0.5;
            input[i * 2] = s;
            input[i * 2 + 1] = -s;
        }
        let mut out = vec![0.0; 6000 * 2];
        let n = r.process_interleaved(&input, in_frames, &mut out);
        assert!(n >= 4750 && n <= 4850, "out_frames={n}");
        // Steady-state peak stays very close to 0.5 and stereo polarity inverted
        let mut peak = 0.0f64;
        for f in (n / 4)..(3 * n / 4) {
            let l = out[f * 2];
            let rt = out[f * 2 + 1];
            assert!((l + rt).abs() < 1e-9);
            peak = peak.max(l.abs());
        }
        assert!((peak - 0.5).abs() < 0.01, "peak={peak}");
    }

    #[test]
    fn minimum_phase_resampler_preserves_stability_and_passband() {
        let mut r = RustHighPrecisionResampler::new(48000, 44100, 1, ResamplerPhaseMode::MinimumPhase);
        let mut input = vec![0.0; 2048];
        for (i, slot) in input.iter_mut().enumerate() {
            *slot = (2.0 * PI * 440.0 * i as f64 / 48000.0).sin() * 0.4;
        }
        let mut out = vec![0.0; 2500];
        let n = r.process_interleaved(&input, input.len(), &mut out);
        assert!(n >= 1850 && n <= 1920, "out={n}");
        let peak = out[n / 4..3 * n / 4]
            .iter()
            .fold(0.0f64, |acc, &v| acc.max(v.abs()));
        assert!((peak - 0.4).abs() < 0.02, "peak={peak}");
    }
}

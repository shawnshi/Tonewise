use std::fs::File;
use std::io::ErrorKind;
use std::path::Path;
use symphonia::core::audio::{SampleBuffer, SignalSpec};
use symphonia::core::codecs::{CODEC_TYPE_NULL, Decoder, DecoderOptions};
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::{FormatOptions, FormatReader, SeekMode, SeekTo};
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use symphonia::core::units::{Time, TimeBase};

const MAX_CONSECUTIVE_DECODE_ERRORS: usize = 16;

/// Streaming audio decoder backed by `symphonia`.
/// Supports lossless 64-bit float internal buffering (preserving 32-bit PCM precision),
/// gapless packet decode, bounded recoverable packet skipping, and sub-packet accurate seeking.
pub struct SymphoniaStreamDecoder {
    format: Box<dyn FormatReader>,
    decoder: Box<dyn Decoder>,
    track_id: u32,
    sample_rate: u32,
    channels: u32,
    bits_per_sample: u32,
    duration_ms: u64,
    time_base: Option<TimeBase>,
    sample_buf: Option<SampleBuffer<f64>>,
    buf_cursor: usize,
    buf_len: usize,
    pending_sr: u32,
    pending_ch: u32,
    start_ms: u64,
    end_frame: Option<u64>,
    emitted_frames: u64,
    eof: bool,
}

impl SymphoniaStreamDecoder {
    pub fn open<P: AsRef<Path>>(path: P) -> Result<Self, String> {
        let path_ref = path.as_ref();
        let file = File::open(path_ref).map_err(|e| format!("open failed: {e}"))?;
        let mss = MediaSourceStream::new(Box::new(file), Default::default());

        let mut hint = Hint::new();
        if let Some(ext) = path_ref.extension().and_then(|s| s.to_str()) {
            hint.with_extension(ext);
        }

        let fmt_opts = FormatOptions {
            enable_gapless: true,
            ..Default::default()
        };
        let probed = symphonia::default::get_probe()
            .format(&hint, mss, &fmt_opts, &MetadataOptions::default())
            .map_err(|e| format!("format probe failed: {e}"))?;

        let mut format = probed.format;
        let track = format
            .default_track()
            .filter(|t| t.codec_params.codec != CODEC_TYPE_NULL)
            .or_else(|| {
                format
                    .tracks()
                    .iter()
                    .find(|t| t.codec_params.codec != CODEC_TYPE_NULL)
            })
            .ok_or_else(|| "no supported audio track found".to_string())?;

        let track_id = track.id;
        let codec_params = track.codec_params.clone();
        let mut decoder = symphonia::default::get_codecs()
            .make(&codec_params, &DecoderOptions::default())
            .map_err(|e| format!("decoder creation failed: {e}"))?;

        let mut sample_rate = codec_params.sample_rate.unwrap_or(0);
        let mut channels = codec_params
            .channels
            .map(|c| c.count() as u32)
            .unwrap_or(0);
        // 0 indicates unknown or lossy bit depth (never falsify as 24-bit).
        let bits_per_sample = codec_params.bits_per_sample.unwrap_or(0);
        let time_base = codec_params.time_base;

        let duration_ms = if let Some(n_frames) = codec_params.n_frames {
            if let Some(tb) = time_base {
                let t = tb.calc_time(n_frames);
                t.seconds
                    .saturating_mul(1000)
                    .saturating_add((t.frac * 1000.0).round() as u64)
            } else if sample_rate > 0 {
                (n_frames as u128 * 1000 / sample_rate as u128) as u64
            } else {
                0
            }
        } else {
            0
        };

        let mut sample_buf: Option<SampleBuffer<f64>> = None;
        if sample_rate > 0 && channels > 0 {
            if let Some(ch_layout) = codec_params.channels {
                let max_frames = codec_params.max_frames_per_packet.unwrap_or(4096).max(4096);
                let spec = SignalSpec::new(sample_rate, ch_layout);
                sample_buf = Some(SampleBuffer::<f64>::new(max_frames, spec));
            }
        }

        let mut buf_len = 0usize;
        let mut eof = false;

        if sample_rate == 0 || channels == 0 {
            let mut decoded_any = false;
            for _ in 0..MAX_CONSECUTIVE_DECODE_ERRORS {
                match Self::decode_next_packet(
                    format.as_mut(),
                    decoder.as_mut(),
                    track_id,
                    &mut sample_buf,
                    None,
                ) {
                    Ok(Some((sr, ch, len, _pkt_ts))) => {
                        if sample_rate == 0 {
                            sample_rate = sr;
                        }
                        if channels == 0 {
                            channels = ch;
                        }
                        buf_len = len;
                        decoded_any = true;
                        break;
                    }
                    Ok(None) => {
                        eof = true;
                        break;
                    }
                    Err(PacketError::Recoverable) => continue,
                    Err(PacketError::Fatal(msg)) => return Err(msg),
                }
            }
            if (!decoded_any && !eof) || sample_rate == 0 || channels == 0 {
                return Err("unable to determine audio stream sample rate or channels".to_string());
            }
        }

        Ok(Self {
            format,
            decoder,
            track_id,
            sample_rate,
            channels,
            bits_per_sample,
            duration_ms,
            time_base,
            sample_buf,
            buf_cursor: 0,
            buf_len,
            pending_sr: sample_rate,
            pending_ch: channels,
            start_ms: 0,
            end_frame: None,
            emitted_frames: 0,
            eof,
        })
    }

    /// Opens a virtual track range (e.g., from a CUE sheet) starting at `start_ms`
    /// and emitting clean EOF once `end_ms` is reached.
    pub fn open_range<P: AsRef<Path>>(
        path: P,
        start_ms: u64,
        end_ms: Option<u64>,
    ) -> Result<Self, String> {
        let mut dec = Self::open(path)?;
        let raw_duration = dec.duration_ms;
        dec.start_ms = start_ms;
        if let Some(end) = end_ms {
            let clamped_end = if raw_duration > 0 {
                end.min(raw_duration)
            } else {
                end
            };
            if clamped_end <= start_ms {
                dec.eof = true;
                dec.end_frame = Some(0);
                dec.duration_ms = 0;
                return Ok(dec);
            }
            let range_ms = clamped_end - start_ms;
            let frames = ((range_ms as u128) * (dec.sample_rate as u128) + 500) / 1000;
            dec.end_frame = Some(frames as u64);
            dec.duration_ms = range_ms;
        } else if raw_duration > start_ms {
            dec.duration_ms = raw_duration - start_ms;
        }
        if start_ms > 0 {
            let _ = dec.seek_ms(0)?;
        }
        Ok(dec)
    }

    pub fn sample_rate(&self) -> u32 {
        self.sample_rate
    }

    pub fn channels(&self) -> u32 {
        self.channels
    }

    pub fn bits_per_sample(&self) -> u32 {
        self.bits_per_sample
    }

    pub fn duration_ms(&self) -> u64 {
        self.duration_ms
    }

    pub fn read_interleaved_f32(&mut self, out: &mut [f32]) -> Result<usize, String> {
        if self.pending_sr != self.sample_rate || self.pending_ch != self.channels {
            self.sample_rate = self.pending_sr;
            self.channels = self.pending_ch;
        }
        let ch = self.channels as usize;
        if out.is_empty() || ch == 0 {
            return Ok(0);
        }
        let aligned_out = (out.len() / ch) * ch;
        if aligned_out == 0 {
            return Ok(0);
        }

        let mut written = 0usize;
        let mut decode_errors = 0usize;
        while written < aligned_out {
            if self.buf_cursor < self.buf_len {
                if let Some(ref sb) = self.sample_buf {
                    let mut avail = self.buf_len - self.buf_cursor;
                    if let Some(max_frames) = self.end_frame {
                        let rem_frames = max_frames.saturating_sub(self.emitted_frames);
                        if rem_frames == 0 {
                            self.eof = true;
                            break;
                        }
                        avail = avail.min((rem_frames as usize).saturating_mul(ch));
                    }
                    let take = avail.min(aligned_out - written);
                    if take == 0 {
                        self.eof = true;
                        break;
                    }
                    let src = &sb.samples()[self.buf_cursor..self.buf_cursor + take];
                    let dst = &mut out[written..written + take];
                    for (d, &s) in dst.iter_mut().zip(src.iter()) {
                        *d = s as f32;
                    }
                    self.buf_cursor += take;
                    written += take;
                    self.emitted_frames = self.emitted_frames.saturating_add((take / ch) as u64);
                    if self.buf_cursor >= self.buf_len {
                        self.buf_cursor = 0;
                        self.buf_len = 0;
                    }
                    if let Some(max_frames) = self.end_frame
                        && self.emitted_frames >= max_frames
                    {
                        self.eof = true;
                        break;
                    }
                    continue;
                }
            }
            if self.eof {
                break;
            }
            match Self::decode_next_packet(
                self.format.as_mut(),
                self.decoder.as_mut(),
                self.track_id,
                &mut self.sample_buf,
                None,
            ) {
                Ok(Some((sr, pkt_ch, len, _pkt_ts))) => {
                    decode_errors = 0;
                    if sr != self.sample_rate || pkt_ch != self.channels {
                        self.buf_cursor = 0;
                        self.buf_len = len;
                        self.pending_sr = sr;
                        self.pending_ch = pkt_ch;
                        if written > 0 {
                            break;
                        }
                        self.sample_rate = sr;
                        self.channels = pkt_ch;
                        // Update alignment for the new channel count and continue instead of returning premature EOF.
                        if self.channels == 0 {
                            break;
                        }
                        continue;
                    }
                    self.buf_cursor = 0;
                    self.buf_len = len;
                }
                Ok(None) => {
                    self.eof = true;
                    break;
                }
                Err(PacketError::Recoverable) => {
                    decode_errors += 1;
                    if decode_errors >= MAX_CONSECUTIVE_DECODE_ERRORS {
                        return Err("too many consecutive decode errors".to_string());
                    }
                }
                Err(PacketError::Fatal(msg)) => return Err(msg),
            }
        }
        Ok(written)
    }

    pub fn read_interleaved_f64(&mut self, out: &mut [f64]) -> Result<usize, String> {
        if self.pending_sr != self.sample_rate || self.pending_ch != self.channels {
            self.sample_rate = self.pending_sr;
            self.channels = self.pending_ch;
        }
        let ch = self.channels as usize;
        if out.is_empty() || ch == 0 {
            return Ok(0);
        }
        let aligned_cap = (out.len() / ch) * ch;
        if aligned_cap == 0 {
            return Ok(0);
        }

        let mut written = 0usize;
        let mut decode_errors = 0usize;

        while written < aligned_cap {
            if self.buf_cursor < self.buf_len {
                if let Some(ref sb) = self.sample_buf {
                    let mut avail = self.buf_len - self.buf_cursor;
                    if let Some(max_frames) = self.end_frame {
                        let rem_frames = max_frames.saturating_sub(self.emitted_frames);
                        if rem_frames == 0 {
                            self.eof = true;
                            break;
                        }
                        avail = avail.min((rem_frames as usize).saturating_mul(ch));
                    }
                    let take = avail.min(aligned_cap - written);
                    if take == 0 {
                        self.eof = true;
                        break;
                    }
                    let src = &sb.samples()[self.buf_cursor..self.buf_cursor + take];
                    out[written..written + take].copy_from_slice(src);
                    self.buf_cursor += take;
                    written += take;
                    self.emitted_frames = self.emitted_frames.saturating_add((take / ch) as u64);
                    if self.buf_cursor >= self.buf_len {
                        self.buf_cursor = 0;
                        self.buf_len = 0;
                    }
                    if let Some(max_frames) = self.end_frame
                        && self.emitted_frames >= max_frames
                    {
                        self.eof = true;
                        break;
                    }
                    continue;
                }
            }

            if self.eof {
                break;
            }

            match Self::decode_next_packet(
                self.format.as_mut(),
                self.decoder.as_mut(),
                self.track_id,
                &mut self.sample_buf,
                None,
            ) {
                Ok(Some((sr, pkt_ch, len, _pkt_ts))) => {
                    decode_errors = 0;
                    if sr != self.sample_rate || pkt_ch != self.channels {
                        self.buf_cursor = 0;
                        self.buf_len = len;
                        self.pending_sr = sr;
                        self.pending_ch = pkt_ch;
                        if written > 0 {
                            break;
                        }
                        self.sample_rate = sr;
                        self.channels = pkt_ch;
                        if self.channels == 0 {
                            break;
                        }
                        continue;
                    }
                    self.buf_cursor = 0;
                    self.buf_len = len;
                }
                Ok(None) => {
                    self.eof = true;
                    break;
                }
                Err(PacketError::Recoverable) => {
                    decode_errors += 1;
                    if decode_errors >= MAX_CONSECUTIVE_DECODE_ERRORS {
                        return Err("too many consecutive decode errors".to_string());
                    }
                }
                Err(PacketError::Fatal(msg)) => return Err(msg),
            }
        }

        Ok(written)
    }

    pub fn seek_ms(&mut self, target_ms: u64) -> Result<u64, String> {
        let rel_ms = if self.duration_ms > 0 {
            target_ms.min(self.duration_ms)
        } else {
            target_ms
        };
        let clamped_ms = self.start_ms.saturating_add(rel_ms);
        let target_time = Time::new(clamped_ms / 1000, (clamped_ms % 1000) as f64 / 1000.0);
        let seek_to = SeekTo::Time {
            time: target_time,
            track_id: Some(self.track_id),
        };

        let seeked = match self.format.seek(SeekMode::Accurate, seek_to) {
            Ok(s) => s,
            Err(_) => {
                let coarse_to = SeekTo::Time {
                    time: target_time,
                    track_id: Some(self.track_id),
                };
                self.format
                    .seek(SeekMode::Coarse, coarse_to)
                    .map_err(|e| format!("seek failed: {e}"))?
            }
        };

        // Only clear buffered audio after seek succeeds.
        self.buf_cursor = 0;
        self.buf_len = 0;
        self.eof = false;
        self.decoder.reset();

        // Decode and discard sub-packet frames prior to `required_ts` so seek is sample-accurate
        // and MDCT/bit-reservoir codecs warm up cleanly.
        let mut actual_ts = seeked.actual_ts;
        let mut decode_errors = 0usize;
        if seeked.actual_ts < seeked.required_ts {
            for _ in 0..256 {
                match Self::decode_next_packet(
                    self.format.as_mut(),
                    self.decoder.as_mut(),
                    self.track_id,
                    &mut self.sample_buf,
                    Some(seeked.required_ts),
                ) {
                    Ok(Some((sr, pkt_ch, len, pkt_ts))) => {
                        decode_errors = 0;
                        let ch = pkt_ch.max(1) as usize;
                        let frames = len / ch;
                        let pkt_end_ts = pkt_ts.saturating_add(frames as u64);
                        if pkt_end_ts <= seeked.required_ts {
                            actual_ts = pkt_end_ts;
                            continue;
                        }
                        let skip_frames = seeked.required_ts.saturating_sub(pkt_ts) as usize;
                        let skip_samples = (skip_frames * ch).min(len);
                        self.sample_rate = sr;
                        self.channels = pkt_ch;
                        self.pending_sr = sr;
                        self.pending_ch = pkt_ch;
                        self.buf_cursor = skip_samples;
                        self.buf_len = len;
                        actual_ts = pkt_ts.saturating_add(skip_frames as u64);
                        break;
                    }
                    Ok(None) => {
                        self.eof = true;
                        break;
                    }
                    Err(PacketError::Recoverable) => {
                        decode_errors += 1;
                        if decode_errors >= MAX_CONSECUTIVE_DECODE_ERRORS {
                            break;
                        }
                    }
                    Err(PacketError::Fatal(_)) => break,
                }
            }
        }

        let actual_ms = if let Some(tb) = self.time_base {
            let t = tb.calc_time(actual_ts);
            t.seconds
                .saturating_mul(1000)
                .saturating_add((t.frac * 1000.0).round() as u64)
        } else if self.sample_rate > 0 {
            (actual_ts as u128 * 1000 / self.sample_rate as u128) as u64
        } else {
            clamped_ms
        };
        let rel_actual_ms = actual_ms.saturating_sub(self.start_ms);
        self.emitted_frames =
            (((rel_actual_ms as u128) * (self.sample_rate as u128) + 500) / 1000) as u64;
        Ok(rel_actual_ms)
    }

    fn decode_next_packet(
        format: &mut dyn FormatReader,
        decoder: &mut dyn Decoder,
        track_id: u32,
        sample_buf: &mut Option<SampleBuffer<f64>>,
        discard_before_ts: Option<u64>,
    ) -> Result<Option<(u32, u32, usize, u64)>, PacketError> {
        loop {
            let packet = match format.next_packet() {
                Ok(p) => p,
                Err(SymphoniaError::IoError(ref io_err))
                    if io_err.kind() == ErrorKind::UnexpectedEof =>
                {
                    return Ok(None);
                }
                Err(SymphoniaError::ResetRequired) => {
                    decoder.reset();
                    return Err(PacketError::Recoverable);
                }
                Err(e) => return Err(PacketError::Fatal(format!("next_packet failed: {e}"))),
            };

            if packet.track_id() != track_id {
                continue;
            }
            let pkt_ts = packet.ts();

            match decoder.decode(&packet) {
                Ok(decoded) => {
                    let spec = *decoded.spec();
                    let frames = decoded.frames();
                    if frames == 0 {
                        continue;
                    }
                    let ch = spec.channels.count() as u32;
                    let total_samples = frames * (ch as usize);
                    if let Some(req_ts) = discard_before_ts
                        && pkt_ts.saturating_add(frames as u64) <= req_ts
                    {
                        return Ok(Some((spec.rate, ch, total_samples, pkt_ts)));
                    }
                    let needs_alloc = match sample_buf {
                        Some(sb) => sb.capacity() < total_samples,
                        None => true,
                    };
                    if needs_alloc {
                        *sample_buf = Some(SampleBuffer::<f64>::new(decoded.capacity() as u64, spec));
                    }
                    let sb = sample_buf.as_mut().expect("sample buffer initialized");
                    sb.copy_interleaved_ref(decoded);
                    return Ok(Some((spec.rate, ch, total_samples, pkt_ts)));
                }
                Err(SymphoniaError::DecodeError(_)) => return Err(PacketError::Recoverable),
                Err(SymphoniaError::ResetRequired) => {
                    decoder.reset();
                    return Err(PacketError::Recoverable);
                }
                Err(SymphoniaError::IoError(ref io_err))
                    if io_err.kind() == ErrorKind::UnexpectedEof =>
                {
                    return Ok(None);
                }
                Err(e) => return Err(PacketError::Fatal(format!("decode failed: {e}"))),
            }
        }
    }
}

enum PacketError {
    Recoverable,
    Fatal(String),
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::PI;

    fn write_test_wav(path: &Path, sample_rate: u32, channels: u16, frames: usize, freq_hz: f32) {
        let data_bytes = (frames * (channels as usize) * 2) as u32;
        let mut wav = Vec::with_capacity(44 + data_bytes as usize);
        wav.extend_from_slice(b"RIFF");
        wav.extend_from_slice(&(36 + data_bytes).to_le_bytes());
        wav.extend_from_slice(b"WAVEfmt ");
        wav.extend_from_slice(&16u32.to_le_bytes());
        wav.extend_from_slice(&1u16.to_le_bytes());
        wav.extend_from_slice(&channels.to_le_bytes());
        wav.extend_from_slice(&sample_rate.to_le_bytes());
        wav.extend_from_slice(&(sample_rate * (channels as u32) * 2).to_le_bytes());
        wav.extend_from_slice(&(channels * 2).to_le_bytes());
        wav.extend_from_slice(&16u16.to_le_bytes());
        wav.extend_from_slice(b"data");
        wav.extend_from_slice(&data_bytes.to_le_bytes());
        for f in 0..frames {
            let s = (2.0 * PI * freq_hz * (f as f32) / (sample_rate as f32)).sin() * 0.5;
            let q = (s * 32767.0).round() as i16;
            for _ in 0..channels {
                wav.extend_from_slice(&q.to_le_bytes());
            }
        }
        std::fs::write(path, wav).unwrap();
    }

    #[test]
    fn decodes_seeks_and_reaches_eof_cleanly() {
        let dir = std::env::temp_dir().join(format!("tw_stream_dec_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wav_path = dir.join("sine_2s.wav");
        write_test_wav(&wav_path, 44100, 2, 88200, 1000.0);

        let mut dec = SymphoniaStreamDecoder::open(&wav_path).unwrap();
        assert_eq!(dec.sample_rate(), 44100);
        assert_eq!(dec.channels(), 2);
        assert_eq!(dec.bits_per_sample(), 16);
        assert_eq!(dec.duration_ms(), 2000);

        let mut chunk = [0.0f32; 2048];
        let mut total = 0usize;
        let mut max_abs = 0.0f32;
        loop {
            let n = dec.read_interleaved_f32(&mut chunk).unwrap();
            if n == 0 {
                break;
            }
            for &v in &chunk[..n] {
                max_abs = max_abs.max(v.abs());
            }
            total += n;
        }
        assert_eq!(total, 88200 * 2);
        assert!((max_abs - 0.5).abs() < 0.01);

        let actual_ms = dec.seek_ms(1000).unwrap();
        assert!(actual_ms.abs_diff(1000) <= 50, "actual_ms={actual_ms}");

        let mut after_seek = 0usize;
        loop {
            let n = dec.read_interleaved_f32(&mut chunk).unwrap();
            if n == 0 {
                break;
            }
            after_seek += n;
        }
        assert!(after_seek > 40000 * 2 && after_seek <= 46000 * 2);

        // Virtual track range decode (CUE slice: 500ms..1250ms = 750ms)
        let mut range_dec = SymphoniaStreamDecoder::open_range(&wav_path, 500, Some(1250)).unwrap();
        assert_eq!(range_dec.duration_ms(), 750);
        let mut range_samples = 0usize;
        loop {
            let n = range_dec.read_interleaved_f64(&mut [0.0f64; 1024]).unwrap();
            if n == 0 {
                break;
            }
            range_samples += n;
        }
        let expected_frames = 44100usize * 750 / 1000;
        assert!(
            (range_samples / 2).abs_diff(expected_frames) <= 2,
            "range_frames={} expected={}",
            range_samples / 2,
            expected_frames
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}

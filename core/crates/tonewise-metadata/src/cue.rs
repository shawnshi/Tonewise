use crate::parse_gain_db;
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct CueTrack {
    pub track_number: u32,
    pub title: Option<String>,
    pub performer: Option<String>,
    pub composer: Option<String>,
    pub file_name: String,
    pub index00_frames_75: Option<u64>,
    pub start_frames_75: u64,
    pub end_frames_75: Option<u64>,
    pub start_ms: u64,
    pub end_ms: Option<u64>,
    pub isrc: Option<String>,
    pub replaygain_track_db: Option<f32>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct CueSheet {
    pub title: Option<String>,
    pub performer: Option<String>,
    pub composer: Option<String>,
    pub genre: Option<String>,
    pub year: Option<u16>,
    pub disc_id: Option<String>,
    pub replaygain_album_db: Option<f32>,
    pub tracks: Vec<CueTrack>,
}

fn unquote_cue_value(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.len() >= 2 && trimmed.starts_with('"') && trimmed.ends_with('"') {
        trimmed[1..trimmed.len() - 1].replace("\\\"", "\"")
    } else {
        trimmed.to_string()
    }
}

fn parse_cue_file_name(rest: &str) -> String {
    let trimmed = rest.trim();
    if let Some(after_open) = trimmed.strip_prefix('"') {
        if let Some(end_idx) = after_open.find('"') {
            return after_open[..end_idx].to_string();
        }
        return after_open.to_string();
    }
    trimmed
        .split_whitespace()
        .next()
        .unwrap_or("")
        .to_string()
}

fn parse_mm_ss_ff(raw: &str) -> Option<u64> {
    let mut parts = raw.trim().split(':');
    let mm = parts.next()?.parse::<u64>().ok()?;
    let ss = parts.next()?.parse::<u64>().ok()?;
    let ff = parts.next()?.parse::<u64>().ok()?;
    if ss >= 60 || ff >= 75 {
        return None;
    }
    Some(((mm.saturating_mul(60)).saturating_add(ss)).saturating_mul(75).saturating_add(ff))
}

#[inline]
fn frames_75_to_ms(frames: u64) -> u64 {
    ((frames as u128 * 1000 + 37) / 75) as u64
}

fn split_cmd_rest(line: &str) -> (&str, &str) {
    let trimmed = line.trim();
    if let Some(pos) = trimmed.find(|c: char| c.is_ascii_whitespace()) {
        (&trimmed[..pos], trimmed[pos..].trim())
    } else {
        (trimmed, "")
    }
}

pub fn parse_cue_sheet(text: &str) -> CueSheet {
    let mut sheet = CueSheet::default();
    let mut current_file = String::new();
    let mut current_track: Option<CueTrack> = None;

    let finalize_track = |tracks: &mut Vec<CueTrack>, track_opt: &mut Option<CueTrack>| {
        if let Some(t) = track_opt.take() {
            tracks.push(t);
        }
    };

    for raw_line in text.lines() {
        let line = raw_line.trim_start_matches('\u{feff}').trim();
        if line.is_empty() {
            continue;
        }
        let (cmd, rest) = split_cmd_rest(line);
        if cmd.eq_ignore_ascii_case("FILE") {
            finalize_track(&mut sheet.tracks, &mut current_track);
            current_file = parse_cue_file_name(rest);
        } else if cmd.eq_ignore_ascii_case("TRACK") {
            finalize_track(&mut sheet.tracks, &mut current_track);
            let mut parts = rest.split_whitespace();
            let track_num = parts.next().and_then(|s| s.parse::<u32>().ok()).unwrap_or(0);
            let track_type = parts.next().unwrap_or("AUDIO");
            if track_num > 0 && track_type.eq_ignore_ascii_case("AUDIO") {
                current_track = Some(CueTrack {
                    track_number: track_num,
                    file_name: current_file.clone(),
                    ..CueTrack::default()
                });
            }
        } else if cmd.eq_ignore_ascii_case("TITLE") {
            let val = unquote_cue_value(rest);
            if let Some(ref mut t) = current_track {
                t.title = Some(val);
            } else {
                sheet.title = Some(val);
            }
        } else if cmd.eq_ignore_ascii_case("PERFORMER") {
            let val = unquote_cue_value(rest);
            if let Some(ref mut t) = current_track {
                t.performer = Some(val);
            } else {
                sheet.performer = Some(val);
            }
        } else if cmd.eq_ignore_ascii_case("SONGWRITER") {
            let val = unquote_cue_value(rest);
            if let Some(ref mut t) = current_track {
                t.composer = Some(val);
            } else {
                sheet.composer = Some(val);
            }
        } else if cmd.eq_ignore_ascii_case("ISRC") {
            if let Some(ref mut t) = current_track {
                let code = rest.trim();
                if !code.is_empty() {
                    t.isrc = Some(code.to_string());
                }
            }
        } else if cmd.eq_ignore_ascii_case("INDEX") {
            let mut parts = rest.split_whitespace();
            let idx_num = parts.next().and_then(|s| s.parse::<u32>().ok());
            let time_str = parts.next().unwrap_or("");
            if let (Some(idx), Some(frames), Some(ref mut t)) =
                (idx_num, parse_mm_ss_ff(time_str), current_track.as_mut())
            {
                if idx == 0 {
                    t.index00_frames_75 = Some(frames);
                } else if idx == 1 {
                    t.start_frames_75 = frames;
                    t.start_ms = frames_75_to_ms(frames);
                }
            }
        } else if cmd.eq_ignore_ascii_case("REM") {
            let (rem_key, rem_val) = split_cmd_rest(rest);
            let cleaned = unquote_cue_value(rem_val);
            if rem_key.eq_ignore_ascii_case("GENRE") && sheet.genre.is_none() {
                if !cleaned.is_empty() {
                    sheet.genre = Some(cleaned);
                }
            } else if rem_key.eq_ignore_ascii_case("DATE") && sheet.year.is_none() {
                let digits: String = cleaned.chars().take_while(|c| c.is_ascii_digit()).collect();
                if digits.len() >= 4
                    && let Ok(y) = digits[..4].parse::<u16>()
                {
                    sheet.year = Some(y);
                }
            } else if rem_key.eq_ignore_ascii_case("DISCID") && sheet.disc_id.is_none() {
                if !cleaned.is_empty() {
                    sheet.disc_id = Some(cleaned);
                }
            } else if rem_key.eq_ignore_ascii_case("COMPOSER") {
                if let Some(ref mut t) = current_track {
                    t.composer = Some(cleaned);
                } else {
                    sheet.composer = Some(cleaned);
                }
            } else if rem_key.eq_ignore_ascii_case("REPLAYGAIN_ALBUM_GAIN") {
                sheet.replaygain_album_db = parse_gain_db(&cleaned);
            } else if rem_key.eq_ignore_ascii_case("REPLAYGAIN_TRACK_GAIN")
                && let Some(ref mut t) = current_track
            {
                t.replaygain_track_db = parse_gain_db(&cleaned);
            }
        }
    }

    finalize_track(&mut sheet.tracks, &mut current_track);

    // Derive end_frames_75/end_ms for consecutive tracks sharing the same FILE.
    let len = sheet.tracks.len();
    for i in 0..len.saturating_sub(1) {
        if sheet.tracks[i].file_name == sheet.tracks[i + 1].file_name {
            let next_start = sheet.tracks[i + 1]
                .index00_frames_75
                .unwrap_or(sheet.tracks[i + 1].start_frames_75);
            if next_start > sheet.tracks[i].start_frames_75 {
                sheet.tracks[i].end_frames_75 = Some(next_start);
                sheet.tracks[i].end_ms = Some(frames_75_to_ms(next_start));
            }
        }
    }

    sheet
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_multi_file_classical_cue_with_replaygain_and_indices() {
        let cue = "\u{feff}REM GENRE Classical
REM DATE 1998
REM DISCID AB123456
REM REPLAYGAIN_ALBUM_GAIN -4.25 dB
PERFORMER \"Herbert von Karajan\"
TITLE \"Beethoven: Symphonies\"
FILE \"disc1.flac\" WAVE
  TRACK 01 AUDIO
    TITLE \"I. Allegro con brio\"
    COMPOSER \"Ludwig van Beethoven\"
    ISRC DEE869800001
    REM REPLAYGAIN_TRACK_GAIN -3.50 dB
    INDEX 01 00:00:00
  TRACK 02 AUDIO
    TITLE \"II. Andante con moto\"
    INDEX 00 07:10:00
    INDEX 01 07:12:30
FILE \"disc2.wv\" WAVE
  TRACK 03 AUDIO
    TITLE \"III. Scherzo\"
    INDEX 01 00:00:00
";
        let sheet = parse_cue_sheet(cue);
        assert_eq!(sheet.genre.as_deref(), Some("Classical"));
        assert_eq!(sheet.year, Some(1998));
        assert_eq!(sheet.disc_id.as_deref(), Some("AB123456"));
        assert_eq!(sheet.replaygain_album_db, Some(-4.25));
        assert_eq!(sheet.tracks.len(), 3);

        let t1 = &sheet.tracks[0];
        assert_eq!(t1.track_number, 1);
        assert_eq!(t1.file_name, "disc1.flac");
        assert_eq!(t1.start_ms, 0);
        // Track 2 INDEX 00 is 07:10:00 = 430s = 32250 frames
        assert_eq!(t1.end_frames_75, Some(32250));
        assert_eq!(t1.end_ms, Some(430_000));
        assert_eq!(t1.replaygain_track_db, Some(-3.5));
        assert_eq!(t1.isrc.as_deref(), Some("DEE869800001"));

        let t2 = &sheet.tracks[1];
        assert_eq!(t2.end_frames_75, None); // Next track is a different FILE
        assert_eq!(t2.start_ms, 432_400);

        let t3 = &sheet.tracks[2];
        assert_eq!(t3.file_name, "disc2.wv");
        assert_eq!(t3.start_ms, 0);
    }
}

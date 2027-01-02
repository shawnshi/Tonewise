use serde::{Deserialize, Serialize};
use std::io::{Read, Seek, SeekFrom};

pub const SACD_MASTER_TOC_LSN: u32 = 510;
pub const SACD_SECTOR_SIZE_ISO: usize = 2048;
pub const SACD_SECTOR_SIZE_RAW: usize = 2064;
pub const SACD_RAW_HEADER_OFFSET: usize = 12;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SacdFrameFormat {
    DsdRaw,
    DstCompressed,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SacdTrackInfo {
    pub track_number: u8,
    pub title: Option<String>,
    pub start_lsn: u32,
    pub end_lsn: u32,
    pub start_ms: u64,
    pub duration_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SacdIsoInfo {
    pub sector_size: usize,
    pub data_offset_in_sector: usize,
    pub album_title: Option<String>,
    pub twoch_toc_lsn: u32,
    pub sample_rate_hz: u32,
    pub channel_count: u8,
    pub frame_format: SacdFrameFormat,
    pub track_start_lsn: u32,
    pub track_end_lsn: u32,
    pub tracks: Vec<SacdTrackInfo>,
}

fn read_be_u32(slice: &[u8]) -> u32 {
    if slice.len() < 4 {
        return 0;
    }
    u32::from_be_bytes([slice[0], slice[1], slice[2], slice[3]])
}

fn read_be_u16(slice: &[u8]) -> u16 {
    if slice.len() < 2 {
        return 0;
    }
    u16::from_be_bytes([slice[0], slice[1]])
}

fn read_sector<R: Read + Seek>(
    reader: &mut R,
    lsn: u32,
    sector_size: usize,
    data_offset: usize,
    out: &mut [u8],
) -> Result<(), String> {
    let pos = (lsn as u64)
        .checked_mul(sector_size as u64)
        .and_then(|v| v.checked_add(data_offset as u64))
        .ok_or_else(|| "SACD sector offset overflow".to_string())?;
    reader
        .seek(SeekFrom::Start(pos))
        .map_err(|e| format!("SACD seek failed at LSN {lsn}: {e}"))?;
    reader
        .read_exact(out)
        .map_err(|e| format!("SACD read failed at LSN {lsn}: {e}"))
}

fn parse_sacd_text_ascii(bytes: &[u8]) -> Option<String> {
    let end = bytes.iter().position(|&b| b == 0).unwrap_or(bytes.len());
    let s = std::str::from_utf8(&bytes[..end]).ok()?.trim();
    if s.is_empty() {
        None
    } else {
        Some(s.to_string())
    }
}

/// Parses Scarlet Book SACD ISO Master TOC (`SACDMTOC`) and 2-channel Area TOC (`TWOCHTOC`).
pub fn parse_sacd_iso<R: Read + Seek>(reader: &mut R) -> Result<SacdIsoInfo, String> {
    let mut magic = [0u8; 8];
    let (sector_size, data_offset) = {
        let mut found = None;
        for (sz, off) in [
            (SACD_SECTOR_SIZE_ISO, 0usize),
            (SACD_SECTOR_SIZE_RAW, SACD_RAW_HEADER_OFFSET),
        ] {
            let pos = (SACD_MASTER_TOC_LSN as u64) * (sz as u64) + (off as u64);
            if reader.seek(SeekFrom::Start(pos)).is_ok() && reader.read_exact(&mut magic).is_ok() {
                if &magic == b"SACDMTOC" {
                    found = Some((sz, off));
                    break;
                }
            }
        }
        found.ok_or_else(|| "not a valid Scarlet Book SACD ISO (missing SACDMTOC)".to_string())?
    };

    let mut mtoc = [0u8; SACD_SECTOR_SIZE_ISO];
    read_sector(reader, SACD_MASTER_TOC_LSN, sector_size, data_offset, &mut mtoc)?;
    // Scarlet Book Master TOC: twoch_toc1_lsn is at offset 64..68 (big-endian u32)
    let twoch_toc_lsn = read_be_u32(&mtoc[64..68]);
    if twoch_toc_lsn == 0 {
        return Err("SACD ISO has no 2-channel stereo area".to_string());
    }

    let mut atoc = [0u8; SACD_SECTOR_SIZE_ISO];
    read_sector(reader, twoch_toc_lsn, sector_size, data_offset, &mut atoc)?;
    if &atoc[0..8] != b"TWOCHTOC" {
        return Err("invalid SACD 2-channel Area TOC signature (expected TWOCHTOC)".to_string());
    }

    // Scarlet Book Area TOC fields (standard offsets relative to TWOCHTOC start):
    // 0x0C..0x10: sample_frequency (big-endian u32, e.g. 2_822_400 for DSD64; fallback to 2_822_400 if 0/byte-encoded)
    // 0x40: frame_format (0 = DST, 2 = DSD 3-in-14/raw fixed, 3 = DSD 3-in-16/raw)
    // 0x42: channel_count
    // 0x48..0x4C: track_start_lsn
    // 0x4C..0x50: track_end_lsn
    // 0x54: track_count
    let raw_sf = read_be_u32(&atoc[0x0C..0x10]);
    let sample_rate_hz = match raw_sf {
        2_822_400 | 5_644_800 | 11_289_600 => raw_sf,
        0x04 => 2_822_400,
        _ => match atoc[0x0E] {
            5 => 5_644_800,
            6 => 11_289_600,
            _ => 2_822_400,
        },
    };
    let frame_format_byte = atoc[0x40] & 0x0F;
    let frame_format = if frame_format_byte == 0 {
        SacdFrameFormat::DstCompressed
    } else {
        SacdFrameFormat::DsdRaw
    };
    let channel_count = atoc[0x42].max(2);
    let track_start_lsn = read_be_u32(&atoc[0x48..0x4C]);
    let track_end_lsn = read_be_u32(&atoc[0x4C..0x50]);
    let track_count = atoc[0x54] as usize;

    // Optional Album Title from Master Text / first SACTTXT slot if present at offset 0x100
    let mut album_title = parse_sacd_text_ascii(&mtoc[0x100..0x180]);

    // Parse optional FTTT (track time list) and SACT (track text list) from subsequent TOC sectors
    let mut tracks: Vec<SacdTrackInfo> = Vec::with_capacity(track_count);
    let mut next_sector = [0u8; SACD_SECTOR_SIZE_ISO];
    let mut fttt_sector = None;
    let mut sact_sector = None;
    for delta in 1u32..=10 {
        let Some(lsn) = twoch_toc_lsn.checked_add(delta) else {
            break;
        };
        if read_sector(reader, lsn, sector_size, data_offset, &mut next_sector).is_err() {
            break;
        }
        if &next_sector[0..4] == b"FTTT" || &next_sector[0..4] == b"SACDTRL1" {
            fttt_sector = Some(next_sector);
        } else if &next_sector[0..4] == b"SACDTRL2" {
            // Alternate Scarlet Book track time table
            if fttt_sector.is_none() {
                fttt_sector = Some(next_sector);
            }
        } else if &next_sector[0..4] == b"SACT" || &next_sector[0..4] == b"SACD_Txt" {
            sact_sector = Some(next_sector);
        }
    }

    let total_lsns = track_end_lsn.saturating_sub(track_start_lsn);
    for idx in 0..track_count {
        let mut start_lsn = if track_count > 0 {
            track_start_lsn.saturating_add(((total_lsns as u64) * (idx as u64) / (track_count as u64)) as u32)
        } else {
            track_start_lsn
        };
        let mut start_ms = ((start_lsn.saturating_sub(track_start_lsn)) as u64) * 1000 / 75;
        let mut duration_ms = 0u64;

        if let Some(ref fttt) = fttt_sector {
            let entry_off = 8 + idx * 8;
            if entry_off + 8 <= fttt.len() {
                let t_lsn = read_be_u32(&fttt[entry_off..entry_off + 4]);
                let mm = fttt[entry_off + 4] as u64;
                let ss = fttt[entry_off + 5] as u64;
                let ff = fttt[entry_off + 6] as u64;
                if t_lsn >= track_start_lsn && t_lsn <= track_end_lsn {
                    start_lsn = t_lsn;
                }
                start_ms = (mm * 60 + ss) * 1000 + (ff * 1000 + 37) / 75;
            }
        }

        let mut title = None;
        if let Some(ref sact) = sact_sector {
            if album_title.is_none() {
                album_title = parse_sacd_text_ascii(&sact[8..72]);
            }
            let ptr_off = 8 + idx * 2;
            if ptr_off + 2 <= sact.len() {
                let str_off = read_be_u16(&sact[ptr_off..ptr_off + 2]) as usize;
                if str_off >= 8 && str_off < sact.len() {
                    title = parse_sacd_text_ascii(&sact[str_off..sact.len().min(str_off + 128)]);
                }
            }
        }

        tracks.push(SacdTrackInfo {
            track_number: (idx + 1) as u8,
            title,
            start_lsn,
            end_lsn: track_end_lsn,
            start_ms,
            duration_ms,
        });
        let _ = &mut duration_ms;
    }

    for i in 0..tracks.len() {
        let end_lsn = if i + 1 < tracks.len() {
            tracks[i + 1].start_lsn.max(tracks[i].start_lsn)
        } else {
            track_end_lsn.max(tracks[i].start_lsn)
        };
        tracks[i].end_lsn = end_lsn;
        let next_ms = if i + 1 < tracks.len() {
            tracks[i + 1].start_ms
        } else {
            tracks[i].start_ms + ((end_lsn.saturating_sub(tracks[i].start_lsn)) as u64 * 1000 / 75)
        };
        tracks[i].duration_ms = next_ms.saturating_sub(tracks[i].start_ms);
    }

    Ok(SacdIsoInfo {
        sector_size,
        data_offset_in_sector: data_offset,
        album_title,
        twoch_toc_lsn,
        sample_rate_hz,
        channel_count,
        frame_format,
        track_start_lsn,
        track_end_lsn,
        tracks,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn build_synthetic_sacd_iso(sector_size: usize, data_offset: usize, frame_format: u8) -> Vec<u8> {
        let total_sectors = 600usize;
        let mut buf = vec![0u8; total_sectors * sector_size];
        // Master TOC at sector 510
        let mtoc = SACD_MASTER_TOC_LSN as usize * sector_size + data_offset;
        buf[mtoc..mtoc + 8].copy_from_slice(b"SACDMTOC");
        buf[mtoc + 64..mtoc + 68].copy_from_slice(&512u32.to_be_bytes());
        buf[mtoc + 0x100..mtoc + 0x110].copy_from_slice(b"Mahler No. 5\0\0\0\0");

        // TWOCHTOC at sector 512
        let atoc = 512usize * sector_size + data_offset;
        buf[atoc..atoc + 8].copy_from_slice(b"TWOCHTOC");
        buf[atoc + 0x0C..atoc + 0x10].copy_from_slice(&2_822_400u32.to_be_bytes());
        buf[atoc + 0x40] = frame_format;
        buf[atoc + 0x42] = 2;
        buf[atoc + 0x48..atoc + 0x4C].copy_from_slice(&520u32.to_be_bytes());
        buf[atoc + 0x4C..atoc + 0x50].copy_from_slice(&580u32.to_be_bytes());
        buf[atoc + 0x54] = 2;

        // FTTT at sector 513
        let fttt = 513usize * sector_size + data_offset;
        buf[fttt..fttt + 4].copy_from_slice(b"FTTT");
        buf[fttt + 8..fttt + 12].copy_from_slice(&520u32.to_be_bytes());
        buf[fttt + 12..fttt + 15].copy_from_slice(&[0, 0, 0]);
        buf[fttt + 16..fttt + 20].copy_from_slice(&550u32.to_be_bytes());
        buf[fttt + 20..fttt + 23].copy_from_slice(&[0, 0, 30]); // 400 ms

        // SACT at sector 514
        let sact = 514usize * sector_size + data_offset;
        buf[sact..sact + 4].copy_from_slice(b"SACT");
        buf[sact + 8..sact + 10].copy_from_slice(&64u16.to_be_bytes());
        buf[sact + 10..sact + 12].copy_from_slice(&96u16.to_be_bytes());
        buf[sact + 64..sact + 76].copy_from_slice(b"Trauermarsch");
        buf[sact + 96..sact + 107].copy_from_slice(b"Adagietto\0\0");

        buf
    }

    #[test]
    fn parses_2048_and_2064_byte_sacd_iso_images() {
        let iso2048 = build_synthetic_sacd_iso(SACD_SECTOR_SIZE_ISO, 0, 2);
        let info = parse_sacd_iso(&mut Cursor::new(iso2048)).unwrap();
        assert_eq!(info.sector_size, 2048);
        assert_eq!(info.sample_rate_hz, 2_822_400);
        assert_eq!(info.channel_count, 2);
        assert_eq!(info.frame_format, SacdFrameFormat::DsdRaw);
        assert_eq!(info.album_title.as_deref(), Some("Mahler No. 5"));
        assert_eq!(info.tracks.len(), 2);
        assert_eq!(info.tracks[0].title.as_deref(), Some("Trauermarsch"));
        assert_eq!(info.tracks[0].start_lsn, 520);
        assert_eq!(info.tracks[0].end_lsn, 550);
        assert_eq!(info.tracks[1].title.as_deref(), Some("Adagietto"));
        assert_eq!(info.tracks[1].start_ms, 400);

        let iso2064 = build_synthetic_sacd_iso(SACD_SECTOR_SIZE_RAW, SACD_RAW_HEADER_OFFSET, 0);
        let info_dst = parse_sacd_iso(&mut Cursor::new(iso2064)).unwrap();
        assert_eq!(info_dst.sector_size, 2064);
        assert_eq!(info_dst.data_offset_in_sector, 12);
        assert_eq!(info_dst.frame_format, SacdFrameFormat::DstCompressed);
    }
}

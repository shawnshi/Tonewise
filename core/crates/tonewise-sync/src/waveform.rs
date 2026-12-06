use std::io::{self, Read, Seek, SeekFrom};

pub const WAVEFORM_MAGIC: [u8; 4] = *b"TWWF";
pub const WAVEFORM_VERSION: u16 = 1;
pub const WAVEFORM_POINTS: usize = 150;
const HEADER_SIZE: usize = 12;
const INDEX_ENTRY_SIZE: usize = 20;

pub struct WaveformArchive;

/// Cached in-memory index table for a `TWWF` waveform archive (~20 bytes per track).
/// Reduces lookup from ~16 unbuffered `seek`+`read` syscalls to 1 `seek`+150B `read`.
#[derive(Debug, Clone)]
pub struct WaveformArchiveIndex {
    count: usize,
    payload_base: u64,
    entries: Vec<([u8; 16], u32)>,
}

impl WaveformArchiveIndex {
    pub fn from_reader<R: Read + Seek>(reader: &mut R) -> io::Result<Option<Self>> {
        reader.seek(SeekFrom::Start(0))?;
        let mut hdr = [0u8; HEADER_SIZE];
        if reader.read_exact(&mut hdr).is_err() || hdr[0..4] != WAVEFORM_MAGIC {
            return Ok(None);
        }
        let version = u16::from_le_bytes([hdr[4], hdr[5]]);
        let points = u16::from_le_bytes([hdr[6], hdr[7]]) as usize;
        let count = u32::from_le_bytes([hdr[8], hdr[9], hdr[10], hdr[11]]) as usize;
        if version != WAVEFORM_VERSION || points != WAVEFORM_POINTS || count == 0 {
            return Ok(None);
        }
        let Some(index_bytes) = count.checked_mul(INDEX_ENTRY_SIZE) else {
            return Ok(None);
        };
        let Some(payload_base) = HEADER_SIZE.checked_add(index_bytes) else {
            return Ok(None);
        };
        let file_len = reader.seek(SeekFrom::End(0))?;
        let Some(payload_bytes) = count.checked_mul(WAVEFORM_POINTS) else {
            return Ok(None);
        };
        let Some(total_len) = payload_base.checked_add(payload_bytes) else {
            return Ok(None);
        };
        if (total_len as u64) > file_len {
            return Ok(None);
        }

        reader.seek(SeekFrom::Start(HEADER_SIZE as u64))?;
        let mut raw_index = vec![0u8; index_bytes];
        reader.read_exact(&mut raw_index)?;

        let mut entries = Vec::with_capacity(count);
        for chunk in raw_index.chunks_exact(INDEX_ENTRY_SIZE) {
            let mut prefix = [0u8; 16];
            prefix.copy_from_slice(&chunk[0..16]);
            let idx = u32::from_le_bytes([chunk[16], chunk[17], chunk[18], chunk[19]]);
            entries.push((prefix, idx));
        }
        if !entries.windows(2).all(|w| w[0].0 <= w[1].0) {
            return Ok(None);
        }

        Ok(Some(Self {
            count,
            payload_base: payload_base as u64,
            entries,
        }))
    }

    #[inline]
    pub fn find_offset(&self, prefix16: &[u8; 16]) -> Option<u64> {
        let pos = self
            .entries
            .binary_search_by(|(p, _)| p.cmp(prefix16))
            .ok()?;
        let idx = self.entries[pos].1 as usize;
        if idx >= self.count {
            return None;
        }
        Some(self.payload_base + (idx as u64) * (WAVEFORM_POINTS as u64))
    }

    pub fn lookup_reader<R: Read + Seek>(
        &self,
        reader: &mut R,
        prefix16: &[u8; 16],
    ) -> io::Result<Option<[u8; WAVEFORM_POINTS]>> {
        let Some(offset) = self.find_offset(prefix16) else {
            return Ok(None);
        };
        WaveformArchive::lookup_at_offset(reader, offset)
    }

    /// Reads all `(prefix16, [u8; 150])` entries from an existing archive in a single sequential read
    /// so incremental scans can carry forward cached waveforms without re-decoding unchanged audio.
    pub fn read_all_entries<R: Read + Seek>(
        reader: &mut R,
    ) -> io::Result<Vec<([u8; 16], [u8; WAVEFORM_POINTS])>> {
        let Some(index) = Self::from_reader(reader)? else {
            return Ok(Vec::new());
        };
        let payload_len = index.count * WAVEFORM_POINTS;
        reader.seek(SeekFrom::Start(index.payload_base))?;
        let mut payload = vec![0u8; payload_len];
        reader.read_exact(&mut payload)?;

        let mut out = Vec::with_capacity(index.count);
        for (prefix, idx) in index.entries {
            let idx_usize = idx as usize;
            if idx_usize < index.count {
                let start = idx_usize * WAVEFORM_POINTS;
                let mut pts = [0u8; WAVEFORM_POINTS];
                pts.copy_from_slice(&payload[start..start + WAVEFORM_POINTS]);
                out.push((prefix, pts));
            }
        }
        Ok(out)
    }
}

impl WaveformArchive {
    /// Encodes `(audio_frame_blake3_32, [u8; 150])` pairs into compact `TWWF` binary format
    /// sorted by 16-byte Blake3 prefix for O(log N) binary-search lookup.
    pub fn encode(entries: &[([u8; 32], [u8; WAVEFORM_POINTS])]) -> Vec<u8> {
        let mut keys: Vec<([u8; 16], usize)> = entries
            .iter()
            .enumerate()
            .map(|(src_idx, (hash, _))| {
                let mut prefix = [0u8; 16];
                prefix.copy_from_slice(&hash[..16]);
                (prefix, src_idx)
            })
            .collect();
        Self::encode_indexed_pairs(&mut keys, |src_idx| &entries[src_idx].1)
    }

    /// Encodes precomputed `(prefix16, [u8; 150])` pairs directly without 32-byte expansion.
    pub fn encode_prefixes(entries: &[([u8; 16], [u8; WAVEFORM_POINTS])]) -> Vec<u8> {
        let mut keys: Vec<([u8; 16], usize)> = entries
            .iter()
            .enumerate()
            .map(|(src_idx, (prefix, _))| (*prefix, src_idx))
            .collect();
        Self::encode_indexed_pairs(&mut keys, |src_idx| &entries[src_idx].1)
    }

    fn encode_indexed_pairs<'a>(
        keys: &mut Vec<([u8; 16], usize)>,
        get_points: impl Fn(usize) -> &'a [u8; WAVEFORM_POINTS],
    ) -> Vec<u8> {
        keys.sort_unstable_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
        keys.dedup_by(|a, b| a.0 == b.0);

        let count = keys.len();
        let mut out =
            Vec::with_capacity(HEADER_SIZE + count * (INDEX_ENTRY_SIZE + WAVEFORM_POINTS));

        out.extend_from_slice(&WAVEFORM_MAGIC);
        out.extend_from_slice(&WAVEFORM_VERSION.to_le_bytes());
        out.extend_from_slice(&(WAVEFORM_POINTS as u16).to_le_bytes());
        out.extend_from_slice(&(count as u32).to_le_bytes());

        for (idx, (prefix, _)) in keys.iter().enumerate() {
            out.extend_from_slice(prefix);
            out.extend_from_slice(&(idx as u32).to_le_bytes());
        }
        for (_, src_idx) in keys.iter() {
            out.extend_from_slice(get_points(*src_idx));
        }
        out
    }

    /// O(1) direct waveform read when byte offset from `manifest.db` is known.
    pub fn lookup_at_offset<R: Read + Seek>(
        reader: &mut R,
        offset: u64,
    ) -> io::Result<Option<[u8; WAVEFORM_POINTS]>> {
        reader.seek(SeekFrom::Start(offset))?;
        let mut out = [0u8; WAVEFORM_POINTS];
        match reader.read_exact(&mut out) {
            Ok(()) => Ok(Some(out)),
            Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => Ok(None),
            Err(e) => Err(e),
        }
    }

    pub fn lookup_bytes(archive: &[u8], prefix16: &[u8; 16]) -> Option<[u8; WAVEFORM_POINTS]> {
        if archive.len() < HEADER_SIZE || archive[0..4] != WAVEFORM_MAGIC {
            return None;
        }
        let version = u16::from_le_bytes([archive[4], archive[5]]);
        let points = u16::from_le_bytes([archive[6], archive[7]]) as usize;
        let count = u32::from_le_bytes([archive[8], archive[9], archive[10], archive[11]]) as usize;
        if version != WAVEFORM_VERSION || points != WAVEFORM_POINTS {
            return None;
        }
        let index_bytes = count.checked_mul(INDEX_ENTRY_SIZE)?;
        let payload_base = HEADER_SIZE.checked_add(index_bytes)?;
        let payload_bytes = count.checked_mul(WAVEFORM_POINTS)?;
        let total_len = payload_base.checked_add(payload_bytes)?;
        if archive.len() < total_len {
            return None;
        }

        let mut lo = 0usize;
        let mut hi = count;
        while lo < hi {
            let mid = lo + (hi - lo) / 2;
            let entry_off = HEADER_SIZE + mid * INDEX_ENTRY_SIZE;
            let mid_prefix = &archive[entry_off..entry_off + 16];
            match mid_prefix.cmp(prefix16.as_slice()) {
                std::cmp::Ordering::Less => lo = mid + 1,
                std::cmp::Ordering::Greater => hi = mid,
                std::cmp::Ordering::Equal => {
                    let idx = u32::from_le_bytes([
                        archive[entry_off + 16],
                        archive[entry_off + 17],
                        archive[entry_off + 18],
                        archive[entry_off + 19],
                    ]) as usize;
                    if idx >= count {
                        return None;
                    }
                    let p_off = payload_base.checked_add(idx.checked_mul(WAVEFORM_POINTS)?)?;
                    let p_end = p_off.checked_add(WAVEFORM_POINTS)?;
                    if p_end > archive.len() {
                        return None;
                    }
                    let mut out = [0u8; WAVEFORM_POINTS];
                    out.copy_from_slice(&archive[p_off..p_end]);
                    return Some(out);
                }
            }
        }
        None
    }

    pub fn lookup_reader<R: Read + Seek>(
        reader: &mut R,
        prefix16: &[u8; 16],
    ) -> io::Result<Option<[u8; WAVEFORM_POINTS]>> {
        reader.seek(SeekFrom::Start(0))?;
        let mut hdr = [0u8; HEADER_SIZE];
        if reader.read_exact(&mut hdr).is_err() || hdr[0..4] != WAVEFORM_MAGIC {
            return Ok(None);
        }
        let version = u16::from_le_bytes([hdr[4], hdr[5]]);
        let points = u16::from_le_bytes([hdr[6], hdr[7]]) as usize;
        let count = u32::from_le_bytes([hdr[8], hdr[9], hdr[10], hdr[11]]) as u64;
        if version != WAVEFORM_VERSION || points != WAVEFORM_POINTS || count == 0 {
            return Ok(None);
        }

        let Some(index_bytes) = count.checked_mul(INDEX_ENTRY_SIZE as u64) else {
            return Ok(None);
        };
        let Some(payload_base) = (HEADER_SIZE as u64).checked_add(index_bytes) else {
            return Ok(None);
        };
        let Some(payload_bytes) = count.checked_mul(WAVEFORM_POINTS as u64) else {
            return Ok(None);
        };
        let Some(total_len) = payload_base.checked_add(payload_bytes) else {
            return Ok(None);
        };
        let file_len = reader.seek(SeekFrom::End(0))?;
        if total_len > file_len {
            return Ok(None);
        }
        let mut lo = 0u64;
        let mut hi = count;
        let mut entry = [0u8; INDEX_ENTRY_SIZE];

        while lo < hi {
            let mid = lo + (hi - lo) / 2;
            let entry_off = (HEADER_SIZE as u64) + mid * (INDEX_ENTRY_SIZE as u64);
            reader.seek(SeekFrom::Start(entry_off))?;
            reader.read_exact(&mut entry)?;
            match entry[0..16].cmp(prefix16.as_slice()) {
                std::cmp::Ordering::Less => lo = mid + 1,
                std::cmp::Ordering::Greater => hi = mid,
                std::cmp::Ordering::Equal => {
                    let idx = u32::from_le_bytes([entry[16], entry[17], entry[18], entry[19]])
                        as u64;
                    if idx >= count {
                        return Ok(None);
                    }
                    let Some(p_rel) = idx.checked_mul(WAVEFORM_POINTS as u64) else {
                        return Ok(None);
                    };
                    let Some(p_off) = payload_base.checked_add(p_rel) else {
                        return Ok(None);
                    };
                    reader.seek(SeekFrom::Start(p_off))?;
                    let mut out = [0u8; WAVEFORM_POINTS];
                    reader.read_exact(&mut out)?;
                    return Ok(Some(out));
                }
            }
        }
        Ok(None)
    }
}

pub fn decode_hex_prefix16(hex: &str) -> Option<[u8; 16]> {
    let trimmed = hex.trim();
    if !trimmed.is_ascii()
        || !(trimmed.len() == 32 || trimmed.len() == 64)
        || !trimmed.bytes().all(|b| b.is_ascii_hexdigit())
    {
        return None;
    }
    let mut out = [0u8; 16];
    for (i, slot) in out.iter_mut().enumerate() {
        *slot = u8::from_str_radix(&trimmed[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn waveform_archive_encodes_and_binary_searches() {
        let mut h1 = [0u8; 32];
        h1[0] = 0xAA;
        let mut h2 = [0u8; 32];
        h2[0] = 0x11;
        let mut p1 = [0u8; 150];
        p1[0] = 42;
        p1[149] = 250;
        let mut p2 = [0u8; 150];
        p2[75] = 180;

        let encoded = WaveformArchive::encode(&[(h1, p1), (h2, p2)]);
        assert_eq!(encoded.len(), 12 + 2 * (20 + 150));

        let mut pref1 = [0u8; 16];
        pref1.copy_from_slice(&h1[..16]);
        let mut pref2 = [0u8; 16];
        pref2.copy_from_slice(&h2[..16]);
        let missing = [0xFFu8; 16];

        assert_eq!(WaveformArchive::lookup_bytes(&encoded, &pref1), Some(p1));
        assert_eq!(WaveformArchive::lookup_bytes(&encoded, &pref2), Some(p2));
        assert_eq!(WaveformArchive::lookup_bytes(&encoded, &missing), None);

        let mut cursor = Cursor::new(&encoded);
        assert_eq!(WaveformArchive::lookup_reader(&mut cursor, &pref1).unwrap(), Some(p1));
        assert_eq!(WaveformArchive::lookup_reader(&mut cursor, &pref2).unwrap(), Some(p2));
        assert_eq!(WaveformArchive::lookup_reader(&mut cursor, &missing).unwrap(), None);
    }

    #[test]
    fn waveform_archive_guards_corrupt_oob_and_non_ascii_hex() {
        // Non-ASCII string >= 32 bytes must return None without panicking
        let non_ascii = "中文字符安全测试长度超过三十二字节";
        assert!(non_ascii.len() >= 32);
        assert_eq!(decode_hex_prefix16(non_ascii), None);
        assert_eq!(decode_hex_prefix16("aa".repeat(20).as_str()), None);
        assert!(decode_hex_prefix16("aa".repeat(16).as_str()).is_some());
        assert!(decode_hex_prefix16("ab".repeat(32).as_str()).is_some());

        // Craft archive with OOB idx >= count
        let mut h1 = [0u8; 32];
        h1[0] = 0x11;
        let mut encoded = WaveformArchive::encode(&[(h1, [7u8; 150])]);
        // Set index entry's payload index to 99 (>= count = 1)
        let idx_pos = HEADER_SIZE + 16;
        encoded[idx_pos..idx_pos + 4].copy_from_slice(&99u32.to_le_bytes());
        let mut pref = [0u8; 16];
        pref.copy_from_slice(&h1[..16]);
        assert_eq!(WaveformArchive::lookup_bytes(&encoded, &pref), None);
        assert_eq!(
            WaveformArchive::lookup_reader(&mut Cursor::new(&encoded), &pref).unwrap(),
            None
        );

        // Huge count = u32::MAX must not overflow and must safely return None
        let mut huge_count = Vec::new();
        huge_count.extend_from_slice(&WAVEFORM_MAGIC);
        huge_count.extend_from_slice(&WAVEFORM_VERSION.to_le_bytes());
        huge_count.extend_from_slice(&(WAVEFORM_POINTS as u16).to_le_bytes());
        huge_count.extend_from_slice(&u32::MAX.to_le_bytes());
        huge_count.extend_from_slice(&pref);
        huge_count.extend_from_slice(&0u32.to_le_bytes());
        assert_eq!(WaveformArchive::lookup_bytes(&huge_count, &pref), None);
        assert_eq!(
            WaveformArchive::lookup_reader(&mut Cursor::new(&huge_count), &pref).unwrap(),
            None
        );

        // Unsorted archive index must return None instead of broken binary search
        let mut h2 = [0u8; 32];
        h2[0] = 0xAA;
        let mut unsorted = WaveformArchive::encode(&[(h1, [1u8; 150]), (h2, [2u8; 150])]);
        // Swap the two 20-byte index entries so order becomes [0xAA.., 0x11..]
        let (left, right) = unsorted[HEADER_SIZE..HEADER_SIZE + 40].split_at_mut(20);
        left.swap_with_slice(right);
        assert!(WaveformArchiveIndex::from_reader(&mut Cursor::new(&unsorted)).unwrap().is_none());
    }
}

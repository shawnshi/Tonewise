// HAP TLV8 encoding / decoding for AirPlay 2 transient pair-setup.

pub const TYPE_METHOD: u8 = 0x00;
pub const TYPE_IDENTIFIER: u8 = 0x01;
pub const TYPE_SALT: u8 = 0x02;
pub const TYPE_PUBLIC_KEY: u8 = 0x03;
pub const TYPE_PROOF: u8 = 0x04;
pub const TYPE_ENCRYPTED_DATA: u8 = 0x05;
pub const TYPE_STATE: u8 = 0x06;
pub const TYPE_ERROR: u8 = 0x07;
pub const TYPE_RETRY_DELAY: u8 = 0x08;
pub const TYPE_SIGNATURE: u8 = 0x0A;
pub const TYPE_FLAGS: u8 = 0x13;

pub const METHOD_PAIR_SETUP: u8 = 0x00;
pub const FLAG_TRANSIENT: u32 = 0x10;

#[derive(Debug, Clone, Default)]
pub struct Tlv {
    items: Vec<(u8, Vec<u8>)>,
}

impl Tlv {
    /// Decodes a TLV8 byte slice, concatenating consecutive fragments of the same tag.
    pub fn decode(mut buf: &[u8]) -> Result<Self, String> {
        let mut items: Vec<(u8, Vec<u8>)> = Vec::new();
        while !buf.is_empty() {
            if buf.len() < 2 {
                return Err("truncated TLV8 header".to_string());
            }
            let tag = buf[0];
            let len = buf[1] as usize;
            buf = &buf[2..];
            if buf.len() < len {
                return Err(format!(
                    "truncated TLV8 value for tag 0x{tag:02x}: need {len}, got {}",
                    buf.len()
                ));
            }
            let val = &buf[..len];
            buf = &buf[len..];

            if let Some((last_tag, last_val)) = items.last_mut() {
                if *last_tag == tag {
                    last_val.extend_from_slice(val);
                    continue;
                }
            }
            items.push((tag, val.to_vec()));
        }
        Ok(Self { items })
    }

    pub fn get(&self, tag: u8) -> Option<&[u8]> {
        self.items
            .iter()
            .find(|(t, _)| *t == tag)
            .map(|(_, v)| v.as_slice())
    }

    pub fn get_u8(&self, tag: u8) -> Option<u8> {
        self.get(tag).and_then(|v| v.first().copied())
    }
}

#[derive(Debug, Default)]
pub struct TlvBuilder {
    buf: Vec<u8>,
}

impl TlvBuilder {
    pub fn new() -> Self {
        Self { buf: Vec::new() }
    }

    pub fn add_u8(mut self, tag: u8, val: u8) -> Self {
        self.buf.push(tag);
        self.buf.push(1);
        self.buf.push(val);
        self
    }

    pub fn add_u32_le(self, tag: u8, val: u32) -> Self {
        self.add(tag, &val.to_le_bytes())
    }

    /// Encodes arbitrary-length value, splitting into 255-byte TLV8 chunks as required by HAP.
    pub fn add(mut self, tag: u8, data: &[u8]) -> Self {
        if data.is_empty() {
            self.buf.push(tag);
            self.buf.push(0);
            return self;
        }
        for chunk in data.chunks(255) {
            self.buf.push(tag);
            self.buf.push(chunk.len() as u8);
            self.buf.extend_from_slice(chunk);
        }
        self
    }

    pub fn build(self) -> Vec<u8> {
        self.buf
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrip_fragmented_tlv8() {
        let large: Vec<u8> = (0..600).map(|i| (i & 0xFF) as u8).collect();
        let encoded = TlvBuilder::new()
            .add_u8(TYPE_STATE, 3)
            .add(TYPE_PUBLIC_KEY, &large)
            .add_u32_le(TYPE_FLAGS, FLAG_TRANSIENT)
            .build();
        let decoded = Tlv::decode(&encoded).unwrap();
        assert_eq!(decoded.get_u8(TYPE_STATE), Some(3));
        assert_eq!(decoded.get(TYPE_PUBLIC_KEY), Some(large.as_slice()));
        assert_eq!(
            decoded.get(TYPE_FLAGS),
            Some(FLAG_TRANSIENT.to_le_bytes().as_slice())
        );
    }

    #[test]
    fn rejects_truncated_tlv8() {
        assert!(Tlv::decode(&[0x03]).is_err());
        assert!(Tlv::decode(&[0x03, 0x05, 0x01, 0x02]).is_err());
    }
}

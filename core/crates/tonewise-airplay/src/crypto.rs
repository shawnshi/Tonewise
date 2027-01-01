// AirPlay 2 cryptographic primitives:
// - HKDF-SHA512 session key derivation from HAP transient pair-setup secret
// - ChaCha20-Poly1305 framed RTSP control/event channels
// - ChaCha20-Poly1305 realtime RTP audio sealing (header | ct | tag | 8B ext_seq nonce)

use chacha20poly1305::aead::{Aead, KeyInit, Payload};
use chacha20poly1305::{ChaCha20Poly1305, Nonce};
use hkdf::Hkdf;
use sha2::Sha512;
use zeroize::Zeroize;

const CONTROL_SALT: &[u8] = b"Control-Salt";
const CONTROL_WRITE_INFO: &[u8] = b"Control-Write-Encryption-Key";
const CONTROL_READ_INFO: &[u8] = b"Control-Read-Encryption-Key";
const EVENTS_SALT: &[u8] = b"Events-Salt";
const EVENTS_WRITE_INFO: &[u8] = b"Events-Write-Encryption-Key";
const EVENTS_READ_INFO: &[u8] = b"Events-Read-Encryption-Key";

pub const HAP_BLOCK_MAX: usize = 0x400;
pub const TAG_LEN: usize = 16;

fn hkdf32(salt: &[u8], ikm: &[u8], info: &[u8]) -> [u8; 32] {
    let hk = Hkdf::<Sha512>::new(Some(salt), ikm);
    let mut okm = [0u8; 32];
    hk.expand(info, &mut okm)
        .expect("32 bytes is valid for HKDF-SHA512");
    okm
}

pub struct SessionKeys {
    audio: [u8; 32],
    control_write: [u8; 32],
    control_read: [u8; 32],
    events_tx: [u8; 32],
    events_rx: [u8; 32],
}

impl SessionKeys {
    pub fn from_shared(shared: &[u8]) -> Self {
        let mut audio = [0u8; 32];
        let n = shared.len().min(32);
        audio[..n].copy_from_slice(&shared[..n]);
        Self {
            audio,
            control_write: hkdf32(CONTROL_SALT, shared, CONTROL_WRITE_INFO),
            control_read: hkdf32(CONTROL_SALT, shared, CONTROL_READ_INFO),
            events_tx: hkdf32(EVENTS_SALT, shared, EVENTS_READ_INFO),
            events_rx: hkdf32(EVENTS_SALT, shared, EVENTS_WRITE_INFO),
        }
    }

    pub fn audio_key(&self) -> [u8; 32] {
        self.audio
    }

    pub fn control_writer(&self) -> ChannelCipher {
        ChannelCipher::new(&self.control_write)
    }

    pub fn control_reader(&self) -> ChannelCipher {
        ChannelCipher::new(&self.control_read)
    }

    #[allow(dead_code)]
    pub fn event_ciphers(&self) -> (ChannelCipher, ChannelCipher) {
        (
            ChannelCipher::new(&self.events_tx),
            ChannelCipher::new(&self.events_rx),
        )
    }
}

impl Drop for SessionKeys {
    fn drop(&mut self) {
        self.audio.zeroize();
        self.control_write.zeroize();
        self.control_read.zeroize();
        self.events_tx.zeroize();
        self.events_rx.zeroize();
    }
}

/// Stateful HAP ChaCha20-Poly1305 channel cipher (length-prefixed 1024-byte blocks).
pub struct ChannelCipher {
    cipher: ChaCha20Poly1305,
    counter: u64,
}

impl ChannelCipher {
    pub fn new(key: &[u8; 32]) -> Self {
        Self {
            cipher: ChaCha20Poly1305::new(key.into()),
            counter: 0,
        }
    }

    fn next_nonce(&mut self) -> [u8; 12] {
        let mut nonce = [0u8; 12];
        nonce[4..12].copy_from_slice(&self.counter.to_le_bytes());
        self.counter = self.counter.wrapping_add(1);
        nonce
    }

    pub fn encrypt_message(&mut self, plaintext: &[u8]) -> Result<Vec<u8>, String> {
        let mut out = Vec::with_capacity(
            plaintext.len() + ((plaintext.len() / HAP_BLOCK_MAX) + 1) * (2 + TAG_LEN),
        );
        for chunk in plaintext.chunks(HAP_BLOCK_MAX) {
            let len_bytes = (chunk.len() as u16).to_le_bytes();
            let nonce = self.next_nonce();
            let sealed = self
                .cipher
                .encrypt(
                    Nonce::from_slice(&nonce),
                    Payload {
                        msg: chunk,
                        aad: &len_bytes,
                    },
                )
                .map_err(|e| format!("HAP encrypt failed: {e}"))?;
            out.extend_from_slice(&len_bytes);
            out.extend_from_slice(&sealed);
        }
        Ok(out)
    }

    pub fn decrypt_block(&mut self, len_bytes: [u8; 2], ct_and_tag: &[u8]) -> Result<Vec<u8>, String> {
        let nonce = self.next_nonce();
        self.cipher
            .decrypt(
                Nonce::from_slice(&nonce),
                Payload {
                    msg: ct_and_tag,
                    aad: &len_bytes,
                },
            )
            .map_err(|e| format!("HAP decrypt failed: {e}"))
    }
}

/// Seals a single AirPlay 2 realtime RTP audio packet.
/// Wire layout: `[header 12B][ciphertext][tag 16B][ext_seq_le 8B]`.
/// AAD is `header[4..12]` (timestamp + SSRC). Nonce is `[0,0,0,0] || ext_seq.to_le_bytes()`.
pub fn seal_rtp_audio(
    cipher: &ChaCha20Poly1305,
    header_12: &[u8; 12],
    payload: &[u8],
    ext_seq: u64,
) -> Result<Vec<u8>, String> {
    let seq_le = ext_seq.to_le_bytes();
    let mut nonce = [0u8; 12];
    nonce[4..12].copy_from_slice(&seq_le);
    let sealed = cipher
        .encrypt(
            Nonce::from_slice(&nonce),
            Payload {
                msg: payload,
                aad: &header_12[4..12],
            },
        )
        .map_err(|e| format!("RTP audio seal failed: {e}"))?;
    let mut out = Vec::with_capacity(12 + sealed.len() + 8);
    out.extend_from_slice(header_12);
    out.extend_from_slice(&sealed);
    out.extend_from_slice(&seq_le);
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn session_keys_and_hap_control_roundtrip() {
        let secret = [0xABu8; 64];
        let keys = SessionKeys::from_shared(&secret);
        assert_eq!(keys.audio_key(), [0xABu8; 32]);

        let mut writer = keys.control_writer();
        let mut reader = ChannelCipher::new(&hkdf32(CONTROL_SALT, &secret, CONTROL_WRITE_INFO));

        let msg: Vec<u8> = (0..1500).map(|i| (i % 251) as u8).collect();
        let framed = writer.encrypt_message(&msg).unwrap();

        let mut pos = 0;
        let mut recovered = Vec::new();
        while pos < framed.len() {
            let len_bytes = [framed[pos], framed[pos + 1]];
            let plen = u16::from_le_bytes(len_bytes) as usize;
            pos += 2;
            let ct = &framed[pos..pos + plen + TAG_LEN];
            pos += plen + TAG_LEN;
            recovered.extend_from_slice(&reader.decrypt_block(len_bytes, ct).unwrap());
        }
        assert_eq!(recovered, msg);
    }

    #[test]
    fn rtp_audio_packet_layout_and_roundtrip() {
        let key = [0x11u8; 32];
        let cipher = ChaCha20Poly1305::new((&key).into());
        let header: [u8; 12] = [0x80, 0x60, 0x00, 0x2A, 0x01, 0x02, 0x03, 0x04, 0xDE, 0xAD, 0xBE, 0xEF];
        let alac = b"dummy-alac-frame-bytes";
        let ext_seq = 0x0000_0001_0000_002Au64;
        let pkt = seal_rtp_audio(&cipher, &header, alac, ext_seq).unwrap();

        assert_eq!(pkt.len(), 12 + alac.len() + TAG_LEN + 8);
        assert_eq!(&pkt[..12], &header);
        assert_eq!(&pkt[pkt.len() - 8..], &ext_seq.to_le_bytes());

        let mut nonce = [0u8; 12];
        nonce[4..12].copy_from_slice(&pkt[pkt.len() - 8..]);
        let pt = cipher
            .decrypt(
                Nonce::from_slice(&nonce),
                Payload {
                    msg: &pkt[12..pkt.len() - 8],
                    aad: &pkt[4..12],
                },
            )
            .unwrap();
        assert_eq!(pt.as_slice(), alac);
    }
}

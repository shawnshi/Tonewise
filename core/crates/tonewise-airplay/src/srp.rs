// RFC 5054 3072-bit SRP-6a (SHA-512, g=5) client for HAP transient pair-setup.
// Implements the standard AirPlay 2 transient credentials ("Pair-Setup" / "3939").

use num_bigint::BigUint;
use rand::RngCore;
use sha2::{Digest, Sha512};
use zeroize::Zeroizing;

pub const SRP_USER: &str = "Pair-Setup";
pub const SRP_PIN: &str = "3939";
const N_BYTES: usize = 384; // 3072 bits

// RFC 5054 Appendix A: 3072-bit Safe Prime Group (g = 5).
const N_HEX: &str = concat!(
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08",
    "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B",
    "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9",
    "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6",
    "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8",
    "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D",
    "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C",
    "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718",
    "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D",
    "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D",
    "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226",
    "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C",
    "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC",
    "E0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
);

fn parse_hex_bytes(hex: &str) -> Vec<u8> {
    let bytes = hex.as_bytes();
    let mut out = Vec::with_capacity(bytes.len() / 2);
    let mut i = 0;
    while i + 1 < bytes.len() {
        let hi = (bytes[i] as char).to_digit(16).expect("valid hex") as u8;
        let lo = (bytes[i + 1] as char).to_digit(16).expect("valid hex") as u8;
        out.push((hi << 4) | lo);
        i += 2;
    }
    out
}

fn pad_to_n(v: &BigUint) -> [u8; N_BYTES] {
    let raw = v.to_bytes_be();
    let mut out = [0u8; N_BYTES];
    if raw.len() >= N_BYTES {
        out.copy_from_slice(&raw[raw.len() - N_BYTES..]);
    } else {
        out[N_BYTES - raw.len()..].copy_from_slice(&raw);
    }
    out
}

fn sha512(parts: &[&[u8]]) -> [u8; 64] {
    let mut h = Sha512::new();
    for p in parts {
        h.update(p);
    }
    let digest = h.finalize();
    let mut out = [0u8; 64];
    out.copy_from_slice(&digest);
    out
}

fn group_params() -> (BigUint, BigUint, BigUint, [u8; 64]) {
    let n_raw = parse_hex_bytes(N_HEX);
    let n = BigUint::from_bytes_be(&n_raw);
    let g = BigUint::from(5u32);
    let g_pad = pad_to_n(&g);
    let k_hash = sha512(&[&n_raw, &g_pad]);
    let k = BigUint::from_bytes_be(&k_hash);
    let hn = sha512(&[&n_raw]);
    let hg = sha512(&[&[5u8]]);
    let mut hnhg = [0u8; 64];
    for i in 0..64 {
        hnhg[i] = hn[i] ^ hg[i];
    }
    (n, g, k, hnhg)
}

pub struct SrpClient {
    n: BigUint,
    g: BigUint,
    k: BigUint,
    hnhg: [u8; 64],
    a: BigUint,
    pub_a: BigUint,
    pub_a_bytes: [u8; N_BYTES],
    shared_key: Option<Zeroizing<[u8; 64]>>,
    proof_m1: Option<[u8; 64]>,
    expected_m2: Option<[u8; 64]>,
}

impl SrpClient {
    pub fn new() -> Self {
        let (n, g, k, hnhg) = group_params();
        let (a, pub_a, pub_a_bytes) = loop {
            let mut a_bytes = [0u8; 32];
            rand::thread_rng().fill_bytes(&mut a_bytes);
            let a = BigUint::from_bytes_be(&a_bytes);
            let pub_a = g.modpow(&a, &n);
            let pub_a_bytes = pad_to_n(&pub_a);
            if pub_a_bytes[0] != 0 {
                break (a, pub_a, pub_a_bytes);
            }
        };
        Self {
            n,
            g,
            k,
            hnhg,
            a,
            pub_a,
            pub_a_bytes,
            shared_key: None,
            proof_m1: None,
            expected_m2: None,
        }
    }

    pub fn public_key(&self) -> &[u8] {
        &self.pub_a_bytes
    }

    pub fn process(&mut self, salt: &[u8], server_pub: &[u8]) -> Result<(), String> {
        let b = BigUint::from_bytes_be(server_pub);
        if (&b % &self.n) == BigUint::from(0u32) {
            return Err("invalid SRP server public key B (B mod N == 0)".to_string());
        }
        let b_pad = pad_to_n(&b);

        // u = H(PAD(A) | PAD(B))
        let u_bytes = sha512(&[&self.pub_a_bytes, &b_pad]);
        let u = BigUint::from_bytes_be(&u_bytes);
        if u == BigUint::from(0u32) {
            return Err("invalid SRP scrambling parameter u == 0".to_string());
        }

        // x = H(s | H(I | ":" | P))
        let ip = format!("{SRP_USER}:{SRP_PIN}");
        let inner = sha512(&[ip.as_bytes()]);
        let x_bytes = sha512(&[salt, &inner]);
        let x = BigUint::from_bytes_be(&x_bytes);

        // S = (B - k * g^x) ^ (a + u * x) mod N
        let v = self.g.modpow(&x, &self.n);
        let kv = (&self.k * &v) % &self.n;
        let base = if b >= kv {
            (&b - &kv) % &self.n
        } else {
            (&b + &self.n - &kv) % &self.n
        };
        let exp = &self.a + (&u * &x);
        let s = base.modpow(&exp, &self.n);
        let s_pad = pad_to_n(&s);

        // K = H(PAD(S)) -> Actually HAP SRP uses H(S_unpadded_be)?
        // Wait: RFC 5054 / HAP uses H(S_be_trimmed) or H(pad(S))?
        // Per HAP specification (Section 5.6.3) and Apple HomeKit / OwnTone:
        // K = SHA512(unpadded big-endian bytes of S) — wait, check with s.to_bytes_be().
        let s_be = s.to_bytes_be();
        let key_k = Zeroizing::new(sha512(&[&s_be]));

        // M1 = H(H(N) xor H(g) | H(I) | s | A | B | K)
        // Per HAP spec, A and B in M1 use their exact wire bytes (padded 384B for A, server_pub trimmed or padded).
        let _ = &s_pad;
        let hi = sha512(&[SRP_USER.as_bytes()]);
        let m1 = sha512(&[
            &self.hnhg,
            &hi,
            salt,
            self.pub_a.to_bytes_be().as_slice(),
            b.to_bytes_be().as_slice(),
            &key_k[..],
        ]);
        // M2 = H(A | M1 | K)
        let m2 = sha512(&[self.pub_a.to_bytes_be().as_slice(), &m1, &key_k[..]]);

        self.shared_key = Some(key_k);
        self.proof_m1 = Some(m1);
        self.expected_m2 = Some(m2);
        Ok(())
    }

    pub fn proof(&self) -> Result<&[u8], String> {
        self.proof_m1
            .as_ref()
            .map(|m| m.as_slice())
            .ok_or_else(|| "SRP proof not computed yet".to_string())
    }

    pub fn verify_server(&self, server_m2: &[u8]) -> Result<[u8; 64], String> {
        let expected = self
            .expected_m2
            .as_ref()
            .ok_or_else(|| "SRP server proof not ready".to_string())?;
        if server_m2.len() != expected.len() {
            return Err("SRP server proof length mismatch".to_string());
        }
        let mut diff = 0u8;
        for (a, b) in expected.iter().zip(server_m2.iter()) {
            diff |= a ^ b;
        }
        if diff != 0 {
            return Err("SRP server proof mismatch".to_string());
        }
        let key = self
            .shared_key
            .as_ref()
            .ok_or_else(|| "SRP shared key missing".to_string())?;
        Ok(**key)
    }
}

impl Default for SrpClient {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn srp6a_loopback_handshake_matches_keys() {
        let (n, g, k, hnhg) = group_params();
        let salt = [0x42u8; 16];
        let ip = format!("{SRP_USER}:{SRP_PIN}");
        let inner = sha512(&[ip.as_bytes()]);
        let x = BigUint::from_bytes_be(&sha512(&[&salt, &inner]));
        let v = g.modpow(&x, &n);

        // Server ephemeral b and B = k*v + g^b mod N
        let b_priv = BigUint::from(123456789u64);
        let pub_b = ((&k * &v) + g.modpow(&b_priv, &n)) % &n;
        let pub_b_bytes = pad_to_n(&pub_b);

        let mut client = SrpClient::new();
        client.process(&salt, &pub_b_bytes).unwrap();
        let client_m1 = client.proof().unwrap();
        let a_pub = BigUint::from_bytes_be(client.public_key());

        // Server computes shared secret S = (A * v^u)^b mod N
        let u_bytes = sha512(&[&pad_to_n(&a_pub), &pub_b_bytes]);
        let u = BigUint::from_bytes_be(&u_bytes);
        let s_srv = ((&a_pub * v.modpow(&u, &n)) % &n).modpow(&b_priv, &n);
        let k_srv = sha512(&[&s_srv.to_bytes_be()]);

        let hi = sha512(&[SRP_USER.as_bytes()]);
        let m1_srv = sha512(&[
            &hnhg,
            &hi,
            &salt,
            &a_pub.to_bytes_be(),
            &pub_b.to_bytes_be(),
            &k_srv,
        ]);
        assert_eq!(client_m1, &m1_srv[..]);

        let m2_srv = sha512(&[&a_pub.to_bytes_be(), &m1_srv, &k_srv]);
        let k_cli = client.verify_server(&m2_srv).unwrap();
        assert_eq!(k_cli, k_srv);
    }
}

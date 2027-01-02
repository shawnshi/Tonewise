// AirPlay 2 RTSP/1.0 control client with seamless plaintext -> HAP ChaCha20-Poly1305 upgrade.

use crate::crypto::{ChannelCipher, SessionKeys, TAG_LEN};
use crate::srp::SrpClient;
use crate::tlv8::{
    FLAG_TRANSIENT, METHOD_PAIR_SETUP, TYPE_ERROR, TYPE_FLAGS, TYPE_METHOD, TYPE_PROOF,
    TYPE_PUBLIC_KEY, TYPE_SALT, TYPE_STATE, Tlv, TlvBuilder,
};
use plist::Value;
use rand::Rng;
use std::io::{Cursor, Read, Write};
use std::net::{IpAddr, SocketAddr, TcpStream};
use std::time::Duration;

const X_APPLE_HKP_TRANSIENT: &str = "4";
const PLIST_CONTENT_TYPE: &str = "application/x-apple-binary-plist";
const ALAC_AUDIO_FORMAT_44K_16_2: u64 = 0x40000;

pub struct StreamPorts {
    pub data_port: u16,
    pub control_port: u16,
}

pub struct TimingSetup {
    pub event_port: u16,
    pub timing_port: u16,
}

struct RtspResponse {
    status: u16,
    status_text: String,
    body: Vec<u8>,
}

struct HapReader {
    cipher: ChannelCipher,
    buf: Vec<u8>,
}

impl HapReader {
    fn new(cipher: ChannelCipher) -> Self {
        Self {
            cipher,
            buf: Vec::new(),
        }
    }

    fn read_more(&mut self, stream: &mut TcpStream, method: &str) -> Result<(), String> {
        let mut len_bytes = [0u8; 2];
        stream
            .read_exact(&mut len_bytes)
            .map_err(|e| format!("HAP read header failed ({method}): {e}"))?;
        let plen = u16::from_le_bytes(len_bytes) as usize;
        let mut ct = vec![0u8; plen + TAG_LEN];
        stream
            .read_exact(&mut ct)
            .map_err(|e| format!("HAP read block failed ({method}): {e}"))?;
        let pt = self.cipher.decrypt_block(len_bytes, &ct)?;
        self.buf.extend_from_slice(&pt);
        Ok(())
    }
}

pub struct Ap2RtspClient {
    stream: TcpStream,
    cseq: u32,
    local_ip: IpAddr,
    receiver_ip: IpAddr,
    session_id: u32,
    device_id: String,
    client_instance: String,
    active_remote: String,
    session_uuid: String,
    writer: Option<ChannelCipher>,
    reader: Option<HapReader>,
    torn_down: bool,
}

impl Ap2RtspClient {
    pub fn connect(
        receiver_ip: IpAddr,
        port: u16,
        local_ip: IpAddr,
        timeout: Duration,
    ) -> Result<Self, String> {
        let addr = SocketAddr::new(receiver_ip, port);
        let stream = TcpStream::connect_timeout(&addr, timeout)
            .map_err(|e| format!("connect AirPlay 2 RTSP {addr} failed: {e}"))?;
        let _ = stream.set_read_timeout(Some(timeout));
        let _ = stream.set_write_timeout(Some(timeout));
        let _ = stream.set_nodelay(true);

        let mut rng = rand::thread_rng();
        let mac: [u8; 6] = rng.r#gen();
        let device_id = format!(
            "{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}",
            mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]
        );
        let client_instance = format!("{:016X}", rng.r#gen::<u64>());
        let active_remote = format!("{}", rng.r#gen::<u32>());
        let session_id: u32 = rng.r#gen();
        let u: [u8; 16] = rng.r#gen();
        let session_uuid = format!(
            "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
            u[0], u[1], u[2], u[3], u[4], u[5], (u[6] & 0x0f) | 0x40, u[7],
            (u[8] & 0x3f) | 0x80, u[9], u[10], u[11], u[12], u[13], u[14], u[15]
        );

        Ok(Self {
            stream,
            cseq: 0,
            local_ip,
            receiver_ip,
            session_id,
            device_id,
            client_instance,
            active_remote,
            session_uuid,
            writer: None,
            reader: None,
            torn_down: false,
        })
    }

    pub fn set_io_timeout(&self, timeout: Duration) {
        let _ = self.stream.set_read_timeout(Some(timeout));
        let _ = self.stream.set_write_timeout(Some(timeout));
    }

    /// Executes HomeKit transient pair-setup (M1-M4) and enables ChaCha20-Poly1305 encryption.
    pub fn pair_transient(&mut self) -> Result<SessionKeys, String> {
        let mut srp = SrpClient::new();
        let m1 = TlvBuilder::new()
            .add_u8(TYPE_STATE, 1)
            .add_u8(TYPE_METHOD, METHOD_PAIR_SETUP)
            .add_u8(TYPE_FLAGS, FLAG_TRANSIENT as u8)
            .build();

        let headers = [("X-Apple-HKP", X_APPLE_HKP_TRANSIENT)];
        let r2 = self.request("POST", "/pair-setup", &headers, Some("application/octet-stream"), &m1)?;
        if r2.status != 200 {
            return Err(format!("pair-setup M1/M2 -> {} {}", r2.status, r2.status_text));
        }
        let tlv2 = Tlv::decode(&r2.body)?;
        if let Some(err) = tlv2.get_u8(TYPE_ERROR) {
            return Err(format!("pair-setup M2 returned HAP error {err}"));
        }
        let salt = tlv2
            .get(TYPE_SALT)
            .ok_or_else(|| "pair-setup M2 missing salt".to_string())?;
        let server_pub = tlv2
            .get(TYPE_PUBLIC_KEY)
            .ok_or_else(|| "pair-setup M2 missing public key".to_string())?;
        srp.process(salt, server_pub)?;

        let m3 = TlvBuilder::new()
            .add_u8(TYPE_STATE, 3)
            .add(TYPE_PUBLIC_KEY, srp.public_key())
            .add(TYPE_PROOF, srp.proof()?)
            .build();
        let r4 = self.request("POST", "/pair-setup", &headers, Some("application/octet-stream"), &m3)?;
        if r4.status != 200 {
            return Err(format!("pair-setup M3/M4 -> {} {}", r4.status, r4.status_text));
        }
        let tlv4 = Tlv::decode(&r4.body)?;
        if let Some(err) = tlv4.get_u8(TYPE_ERROR) {
            return Err(format!("pair-setup M4 returned HAP error {err}"));
        }
        let server_proof = tlv4
            .get(TYPE_PROOF)
            .ok_or_else(|| "pair-setup M4 missing proof".to_string())?;
        let shared = srp.verify_server(server_proof)?;
        let keys = SessionKeys::from_shared(&shared);
        self.writer = Some(keys.control_writer());
        self.reader = Some(HapReader::new(keys.control_reader()));
        Ok(keys)
    }

    pub fn setup_timing_ptp(&mut self, clock_id: u64, clock_uuid: &str) -> Result<TimingSetup, String> {
        let mut peer_info = plist::Dictionary::new();
        peer_info.insert(
            "Addresses".into(),
            Value::Array(vec![Value::String(self.local_ip.to_string())]),
        );
        peer_info.insert("ClockID".into(), Value::Integer((clock_id as i64).into()));
        peer_info.insert("DeviceType".into(), Value::Integer(0u64.into()));
        peer_info.insert("ID".into(), Value::String(clock_uuid.to_string()));
        peer_info.insert("SupportsClockPortMatchingOverride".into(), Value::Boolean(false));

        let mut dict = plist::Dictionary::new();
        dict.insert("deviceID".into(), Value::String(self.device_id.clone()));
        dict.insert("sessionUUID".into(), Value::String(self.session_uuid.clone()));
        dict.insert("timingProtocol".into(), Value::String("PTP".to_string()));
        dict.insert("timingPeerInfo".into(), Value::Dictionary(peer_info.clone()));
        dict.insert("timingPeerList".into(), Value::Array(vec![Value::Dictionary(peer_info)]));
        self.send_timing_setup(dict)
    }

    pub fn setup_timing_ntp(&mut self, timing_port: u16) -> Result<TimingSetup, String> {
        let mut dict = plist::Dictionary::new();
        dict.insert("deviceID".into(), Value::String(self.device_id.clone()));
        dict.insert("macAddress".into(), Value::String(self.device_id.clone()));
        dict.insert("name".into(), Value::String("Tonewise".to_string()));
        dict.insert("sessionUUID".into(), Value::String(self.session_uuid.clone()));
        dict.insert("sourceVersion".into(), Value::String("366.0".to_string()));
        dict.insert("timingProtocol".into(), Value::String("NTP".to_string()));
        dict.insert("timingPort".into(), Value::Integer((timing_port as u64).into()));
        self.send_timing_setup(dict)
    }

    fn send_timing_setup(&mut self, dict: plist::Dictionary) -> Result<TimingSetup, String> {
        let body = encode_bplist(&Value::Dictionary(dict))?;
        let uri = self.session_uri();
        let resp = self.request("SETUP", &uri, &[], Some(PLIST_CONTENT_TYPE), &body)?;
        if resp.status != 200 {
            return Err(format!("SETUP(timing) -> {} {}", resp.status, resp.status_text));
        }
        let val = decode_bplist(&resp.body)?;
        let d = val
            .as_dictionary()
            .ok_or_else(|| "SETUP(timing) reply is not a plist dictionary".to_string())?;
        let event_port = d.get("eventPort").and_then(|v| v.as_unsigned_integer()).unwrap_or(0) as u16;
        let timing_port = d.get("timingPort").and_then(|v| v.as_unsigned_integer()).unwrap_or(0) as u16;
        Ok(TimingSetup {
            event_port,
            timing_port,
        })
    }

    pub fn setup_realtime_alac(
        &mut self,
        audio_key: &[u8; 32],
        control_port: u16,
        anchor_latency_samples: u32,
    ) -> Result<StreamPorts, String> {
        let latency_min = anchor_latency_samples.min(11025) as u64;
        let latency_max = anchor_latency_samples.max(88200) as u64;

        let mut stream = plist::Dictionary::new();
        stream.insert("audioFormat".into(), Value::Integer(ALAC_AUDIO_FORMAT_44K_16_2.into()));
        stream.insert("audioMode".into(), Value::String("default".to_string()));
        stream.insert("controlPort".into(), Value::Integer((control_port as u64).into()));
        stream.insert("ct".into(), Value::Integer(2u64.into())); // ALAC
        stream.insert("isMedia".into(), Value::Boolean(true));
        stream.insert("latencyMax".into(), Value::Integer(latency_max.into()));
        stream.insert("latencyMin".into(), Value::Integer(latency_min.into()));
        stream.insert("shk".into(), Value::Data(audio_key.to_vec()));
        stream.insert("spf".into(), Value::Integer(352u64.into()));
        stream.insert("sr".into(), Value::Integer(44100u64.into()));
        stream.insert("type".into(), Value::Integer(96u64.into())); // realtime
        stream.insert("supportsDynamicStreamID".into(), Value::Boolean(false));
        stream.insert("streamConnectionID".into(), Value::Integer((self.session_id as u64).into()));

        let mut root = plist::Dictionary::new();
        root.insert("streams".into(), Value::Array(vec![Value::Dictionary(stream)]));
        let body = encode_bplist(&Value::Dictionary(root))?;
        let uri = self.session_uri();
        let resp = self.request("SETUP", &uri, &[], Some(PLIST_CONTENT_TYPE), &body)?;
        if resp.status != 200 {
            return Err(format!("SETUP(stream 96/ALAC) -> {} {}", resp.status, resp.status_text));
        }
        let val = decode_bplist(&resp.body)?;
        let d = val
            .as_dictionary()
            .ok_or_else(|| "SETUP(stream) reply is not a plist dictionary".to_string())?;
        let s0 = d
            .get("streams")
            .and_then(|v| v.as_array())
            .and_then(|a| a.first())
            .and_then(|v| v.as_dictionary())
            .ok_or_else(|| "SETUP(stream) reply missing streams[0]".to_string())?;
        let data_port = s0
            .get("dataPort")
            .and_then(|v| v.as_unsigned_integer())
            .ok_or_else(|| "SETUP(stream) reply missing dataPort".to_string())? as u16;
        let ctrl_port = s0
            .get("controlPort")
            .and_then(|v| v.as_unsigned_integer())
            .unwrap_or(0) as u16;
        Ok(StreamPorts {
            data_port,
            control_port: ctrl_port,
        })
    }

    pub fn set_peers(&mut self, peers: &[IpAddr]) -> Result<(), String> {
        let arr: Vec<Value> = peers.iter().map(|ip| Value::String(ip.to_string())).collect();
        let body = encode_bplist(&Value::Array(arr))?;
        let uri = self.session_uri();
        let resp = self.request("SETPEERS", &uri, &[], Some(PLIST_CONTENT_TYPE), &body)?;
        if resp.status != 200 {
            return Err(format!("SETPEERS -> {} {}", resp.status, resp.status_text));
        }
        Ok(())
    }

    pub fn record(&mut self) -> Result<(), String> {
        let uri = self.session_uri();
        let resp = self.request("RECORD", &uri, &[], None, &[])?;
        if resp.status != 200 {
            return Err(format!("RECORD -> {} {}", resp.status, resp.status_text));
        }
        Ok(())
    }

    pub fn set_volume(&mut self, db: f32) -> Result<(), String> {
        let body = format!("volume: {db:.6}\r\n").into_bytes();
        let uri = self.session_uri();
        let resp = self.request("SET_PARAMETER", &uri, &[], Some("text/parameters"), &body)?;
        if resp.status != 200 {
            return Err(format!("SET_PARAMETER(volume) -> {} {}", resp.status, resp.status_text));
        }
        Ok(())
    }

    pub fn flush(&mut self, seq: u16, rtptime: u32) -> Result<(), String> {
        let rtp_info = format!("seq={seq};rtptime={rtptime}");
        let uri = self.session_uri();
        let resp = self.request("FLUSH", &uri, &[("RTP-Info", &rtp_info)], None, &[])?;
        if resp.status != 200 {
            return Err(format!("FLUSH -> {} {}", resp.status, resp.status_text));
        }
        Ok(())
    }

    pub fn feedback(&mut self) -> Result<(), String> {
        let resp = self.request("POST", "/feedback", &[], None, &[])?;
        if resp.status != 200 {
            return Err(format!("POST /feedback -> {} {}", resp.status, resp.status_text));
        }
        Ok(())
    }

    pub fn teardown(&mut self) {
        if self.torn_down {
            return;
        }
        self.torn_down = true;
        self.set_io_timeout(Duration::from_millis(350));
        let uri = self.session_uri();
        let _ = self.request("TEARDOWN", &uri, &[], None, &[]);
    }

    fn session_uri(&self) -> String {
        format!("rtsp://{}/{}", self.local_ip, self.session_id)
    }

    fn request(
        &mut self,
        method: &str,
        uri: &str,
        extra_headers: &[(&str, &str)],
        content_type: Option<&str>,
        body: &[u8],
    ) -> Result<RtspResponse, String> {
        self.cseq = self.cseq.wrapping_add(1);
        let mut raw = format!(
            "{method} {uri} RTSP/1.0\r\n\
             CSeq: {}\r\n\
             User-Agent: AirPlay/366.0\r\n\
             Client-Instance: {}\r\n\
             DACP-ID: {}\r\n\
             Active-Remote: {}\r\n",
            self.cseq, self.client_instance, self.device_id.replace(':', ""), self.active_remote
        );
        for (k, v) in extra_headers {
            raw.push_str(&format!("{k}: {v}\r\n"));
        }
        if let Some(ct) = content_type {
            raw.push_str(&format!("Content-Type: {ct}\r\n"));
        }
        if !body.is_empty() {
            raw.push_str(&format!("Content-Length: {}\r\n", body.len()));
        }
        raw.push_str("\r\n");

        let mut msg = raw.into_bytes();
        msg.extend_from_slice(body);

        if let Some(writer) = &mut self.writer {
            let encrypted = writer.encrypt_message(&msg)?;
            self.stream
                .write_all(&encrypted)
                .map_err(|e| format!("RTSP encrypted write failed ({method}): {e}"))?;
        } else {
            self.stream
                .write_all(&msg)
                .map_err(|e| format!("RTSP write failed ({method}): {e}"))?;
        }
        let _ = self.stream.flush();
        self.read_response(method)
    }

    fn read_response(&mut self, method: &str) -> Result<RtspResponse, String> {
        let mut plain = Vec::new();
        loop {
            let header_end = if let Some(reader) = &mut self.reader {
                if let Some(pos) = find_subslice(&reader.buf, b"\r\n\r\n") {
                    Some(pos)
                } else {
                    if reader.buf.len() > 32768 {
                        return Err("encrypted RTSP response header too large".to_string());
                    }
                    reader.read_more(&mut self.stream, method)?;
                    if reader.buf.len() > 32768 && find_subslice(&reader.buf, b"\r\n\r\n").is_none() {
                        return Err("encrypted RTSP response header too large".to_string());
                    }
                    continue;
                }
            } else {
                if let Some(pos) = find_subslice(&plain, b"\r\n\r\n") {
                    Some(pos)
                } else {
                    let mut tmp = [0u8; 1024];
                    let n = self
                        .stream
                        .read(&mut tmp)
                        .map_err(|e| format!("RTSP read failed ({method}): {e}"))?;
                    if n == 0 {
                        return Err(format!("RTSP peer closed during {method}"));
                    }
                    plain.extend_from_slice(&tmp[..n]);
                    if plain.len() > 32768 {
                        return Err("RTSP response header too large".to_string());
                    }
                    continue;
                }
            };

            let end = header_end.unwrap();
            let header_bytes = if let Some(reader) = &mut self.reader {
                reader.buf.drain(..end + 4).collect::<Vec<u8>>()
            } else {
                plain.drain(..end + 4).collect::<Vec<u8>>()
            };
            let header_str = String::from_utf8_lossy(&header_bytes);
            let mut lines = header_str.split("\r\n");
            let status_line = lines.next().unwrap_or("");
            let mut parts = status_line.splitn(3, ' ');
            let _ver = parts.next();
            let status = parts
                .next()
                .and_then(|s| s.parse::<u16>().ok())
                .ok_or_else(|| format!("invalid RTSP status line: {status_line}"))?;
            let status_text = parts.next().unwrap_or("").to_string();

            let mut content_len = 0usize;
            for line in lines {
                if let Some((k, v)) = line.split_once(':') {
                    if k.trim().eq_ignore_ascii_case("Content-Length") {
                        content_len = v.trim().parse::<usize>().unwrap_or(0);
                    }
                }
            }
            if content_len > 1_048_576 {
                return Err("RTSP body too large".to_string());
            }

            let body = if let Some(reader) = &mut self.reader {
                while reader.buf.len() < content_len {
                    reader.read_more(&mut self.stream, method)?;
                }
                reader.buf.drain(..content_len).collect::<Vec<u8>>()
            } else {
                while plain.len() < content_len {
                    let mut tmp = [0u8; 2048];
                    let n = self
                        .stream
                        .read(&mut tmp)
                        .map_err(|e| format!("RTSP read body failed ({method}): {e}"))?;
                    if n == 0 {
                        return Err(format!("RTSP peer closed reading body ({method})"));
                    }
                    plain.extend_from_slice(&tmp[..n]);
                }
                plain.drain(..content_len).collect::<Vec<u8>>()
            };

            let _ = self.receiver_ip;
            return Ok(RtspResponse {
                status,
                status_text,
                body,
            });
        }
    }
}

impl Drop for Ap2RtspClient {
    fn drop(&mut self) {
        self.teardown();
    }
}

fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    haystack.windows(needle.len()).position(|w| w == needle)
}

fn encode_bplist(val: &Value) -> Result<Vec<u8>, String> {
    let mut out = Vec::new();
    plist::to_writer_binary(&mut out, val).map_err(|e| format!("encode bplist failed: {e}"))?;
    Ok(out)
}

fn decode_bplist(bytes: &[u8]) -> Result<Value, String> {
    plist::from_reader(Cursor::new(bytes)).map_err(|e| format!("decode bplist failed: {e}"))
}

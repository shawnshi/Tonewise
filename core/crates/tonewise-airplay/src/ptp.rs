// Minimal IEEE 1588v2 PTP & AirPlay 2 sync packet engine (0xD7 PTP / 0xD4 NTP fallback).
// Serves as PTP grandmaster on UDP 319/320 while tracking the receiver's own clock
// when receivers (like Xiaomi Sound L16A) announce and master their own timeline.

use socket2::{Domain, Protocol, Socket, Type};
use std::net::{IpAddr, Ipv4Addr, SocketAddr, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const PTP_EVENT_PORT: u16 = 319;
pub const PTP_GENERAL_PORT: u16 = 320;
const NTP_EPOCH_OFFSET: u64 = 2_208_988_800;

const PTP_VERSION: u8 = 2;
const MSG_SYNC: u8 = 0x0;
const MSG_DELAY_REQ: u8 = 0x1;
const MSG_FOLLOW_UP: u8 = 0x8;
const MSG_DELAY_RESP: u8 = 0x9;
const MSG_ANNOUNCE: u8 = 0xB;
const MSG_SIGNALING: u8 = 0xC;
const PORT_NUMBER: [u8; 2] = [0x80, 0x05];

#[derive(Clone)]
pub struct PtpTimeline {
    start: Instant,
    clock_id: u64,
    peer_clock_id: Arc<AtomicU64>,
    peer_offset_ns: Arc<AtomicI64>,
    peer_locked: Arc<AtomicBool>,
    peer_packets: Arc<AtomicU64>,
}

impl PtpTimeline {
    pub fn new(clock_id: u64) -> Self {
        Self {
            start: Instant::now(),
            clock_id,
            peer_clock_id: Arc::new(AtomicU64::new(0)),
            peer_offset_ns: Arc::new(AtomicI64::new(0)),
            peer_locked: Arc::new(AtomicBool::new(false)),
            peer_packets: Arc::new(AtomicU64::new(0)),
        }
    }

    pub fn clock_id(&self) -> u64 {
        self.clock_id
    }

    pub fn clock_id_hex(&self) -> String {
        let b = self.clock_id.to_be_bytes();
        format!(
            "{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}:{:02X}",
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7]
        )
    }

    pub fn ns_at(&self, at: Instant) -> u64 {
        at.saturating_duration_since(self.start).as_nanos() as u64
    }

    pub fn now_ns(&self) -> u64 {
        self.ns_at(Instant::now())
    }

    pub fn locked_to_receiver(&self) -> bool {
        self.peer_locked.load(Ordering::Acquire)
    }

    pub fn peer_packets(&self) -> u64 {
        self.peer_packets.load(Ordering::Acquire)
    }

    pub fn sync_clock_at(&self, at: Instant) -> (u64, u64) {
        let local_ns = self.ns_at(at);
        if self.peer_locked.load(Ordering::Acquire) {
            let peer_id = self.peer_clock_id.load(Ordering::Acquire);
            if peer_id != 0 {
                let offset = self.peer_offset_ns.load(Ordering::Acquire);
                let peer_ns = (local_ns as i128 + offset as i128).max(0) as u64;
                return (peer_id, peer_ns);
            }
        }
        (self.clock_id, local_ns)
    }

    pub fn note_peer_sync(&self, t1_ns: u64, t2_ns: u64) {
        let sample = (t1_ns as i128 - t2_ns as i128).clamp(i64::MIN as i128, i64::MAX as i128) as i64;
        if !self.peer_locked.load(Ordering::Acquire) {
            self.peer_offset_ns.store(sample, Ordering::Release);
            self.peer_locked.store(true, Ordering::Release);
        } else {
            let prev = self.peer_offset_ns.load(Ordering::Acquire);
            // If offset jumps wildly (e.g. peer restarted clock), re-lock directly; otherwise smooth.
            let diff = (sample as i128 - prev as i128).unsigned_abs();
            let next = if diff > 50_000_000 {
                sample
            } else {
                prev + ((sample - prev) / 8)
            };
            self.peer_offset_ns.store(next, Ordering::Release);
        }
    }
}

pub struct PtpService {
    timeline: PtpTimeline,
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}

impl PtpService {
    pub fn start(local_ip: Ipv4Addr, peer_ip: Ipv4Addr, clock_id: u64) -> Result<Self, String> {
        let event_sock = bind_reuse_udp(local_ip, PTP_EVENT_PORT)
            .map_err(|e| format!("bind PTP event :319 failed: {e}"))?;
        let general_sock = bind_reuse_udp(local_ip, PTP_GENERAL_PORT)
            .map_err(|e| format!("bind PTP general :320 failed: {e}"))?;

        event_sock
            .set_nonblocking(true)
            .map_err(|e| format!("set PTP event nonblocking: {e}"))?;
        general_sock
            .set_nonblocking(true)
            .map_err(|e| format!("set PTP general nonblocking: {e}"))?;

        let timeline = PtpTimeline::new(clock_id);
        let tl_bg = timeline.clone();
        let stop = Arc::new(AtomicBool::new(false));
        let stop_bg = Arc::clone(&stop);

        let peer_event = SocketAddr::new(IpAddr::V4(peer_ip), PTP_EVENT_PORT);
        let peer_general = SocketAddr::new(IpAddr::V4(peer_ip), PTP_GENERAL_PORT);

        // Send initial Announce, Signaling, Sync, and Follow_Up before returning so clock is live for SETUP.
        let mut seq_announce: u16 = 1;
        let mut seq_sync: u16 = 1;
        let mut seq_sig: u16 = 1;

        let _ = general_sock.send_to(&build_announce(clock_id, seq_announce), peer_general);
        seq_announce = seq_announce.wrapping_add(1);
        let _ = general_sock.send_to(&build_signaling(clock_id, seq_sig), peer_general);
        seq_sig = seq_sig.wrapping_add(1);
        let t_sync = timeline.now_ns();
        let _ = event_sock.send_to(&build_sync(clock_id, seq_sync), peer_event);
        let _ = general_sock.send_to(&build_follow_up(clock_id, seq_sync, t_sync), peer_general);
        seq_sync = seq_sync.wrapping_add(1);

        let thread = thread::Builder::new()
            .name("tonewise-airplay-ptp".to_string())
            .spawn(move || {
                let mut next_announce = Instant::now() + Duration::from_secs(1);
                let mut next_sync = Instant::now() + Duration::from_millis(125);
                let mut next_sig = Instant::now() + Duration::from_secs(1);
                let mut buf = [0u8; 2048];
                let mut last_peer_sync_rx: Option<(u16, u64)> = None;

                while !stop_bg.load(Ordering::Acquire) {
                    let now = Instant::now();
                    if now >= next_announce {
                        let _ = general_sock.send_to(&build_announce(clock_id, seq_announce), peer_general);
                        seq_announce = seq_announce.wrapping_add(1);
                        next_announce = now + Duration::from_secs(1);
                    }
                    if now >= next_sig {
                        let _ = general_sock.send_to(&build_signaling(clock_id, seq_sig), peer_general);
                        seq_sig = seq_sig.wrapping_add(1);
                        next_sig = now + Duration::from_secs(1);
                    }
                    if now >= next_sync {
                        let t_ns = tl_bg.now_ns();
                        let _ = event_sock.send_to(&build_sync(clock_id, seq_sync), peer_event);
                        let _ = general_sock.send_to(&build_follow_up(clock_id, seq_sync, t_ns), peer_general);
                        seq_sync = seq_sync.wrapping_add(1);
                        next_sync = now + Duration::from_millis(125);
                    }

                    // Drain event socket (:319)
                    for _ in 0..16 {
                        match event_sock.recv_from(&mut buf) {
                            Ok((n, src)) if n >= 34 && src.ip() == IpAddr::V4(peer_ip) => {
                                let rx_ns = tl_bg.now_ns();
                                let msg_type = buf[0] & 0x0F;
                                let seq = u16::from_be_bytes([buf[30], buf[31]]);
                                tl_bg.peer_packets.fetch_add(1, Ordering::Release);
                                if msg_type == MSG_SYNC {
                                    last_peer_sync_rx = Some((seq, rx_ns));
                                } else if msg_type == MSG_DELAY_REQ {
                                    let mut req_port = [0u8; 10];
                                    req_port.copy_from_slice(&buf[20..30]);
                                    let resp = build_delay_resp(clock_id, seq, rx_ns, &req_port);
                                    let _ = general_sock.send_to(&resp, peer_general);
                                }
                            }
                            _ => break,
                        }
                    }

                    // Drain general socket (:320)
                    for _ in 0..32 {
                        match general_sock.recv_from(&mut buf) {
                            Ok((n, src)) if n >= 34 && src.ip() == IpAddr::V4(peer_ip) => {
                                let msg_type = buf[0] & 0x0F;
                                let seq = u16::from_be_bytes([buf[30], buf[31]]);
                                tl_bg.peer_packets.fetch_add(1, Ordering::Release);
                                if msg_type == MSG_ANNOUNCE && n >= 64 {
                                    let mut gm = [0u8; 8];
                                    gm.copy_from_slice(&buf[53..61]);
                                    let gm_id = u64::from_be_bytes(gm);
                                    if gm_id != 0 && gm_id != clock_id {
                                        tl_bg.peer_clock_id.store(gm_id, Ordering::Release);
                                    }
                                } else if msg_type == MSG_FOLLOW_UP && n >= 44 {
                                    let mut src_id = [0u8; 8];
                                    src_id.copy_from_slice(&buf[20..28]);
                                    let peer_id = u64::from_be_bytes(src_id);
                                    if peer_id != 0 && peer_id != clock_id {
                                        tl_bg.peer_clock_id.store(peer_id, Ordering::Release);
                                    }
                                    if let Some(t1_ns) = parse_ptp_timestamp_ns(&buf[34..44]) {
                                        if let Some((s, t2_ns)) = last_peer_sync_rx {
                                            if s == seq {
                                                tl_bg.note_peer_sync(t1_ns, t2_ns);
                                            }
                                        }
                                    }
                                }
                            }
                            _ => break,
                        }
                    }

                    thread::sleep(Duration::from_millis(10));
                }
            })
            .map_err(|e| format!("spawn PTP thread failed: {e}"))?;

        Ok(Self {
            timeline,
            stop,
            thread: Some(thread),
        })
    }

    pub fn timeline(&self) -> PtpTimeline {
        self.timeline.clone()
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

impl Drop for PtpService {
    fn drop(&mut self) {
        self.stop();
    }
}

fn bind_reuse_udp(local_ip: Ipv4Addr, port: u16) -> std::io::Result<UdpSocket> {
    let sock = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;
    sock.set_reuse_address(true)?;
    let addr = SocketAddr::new(IpAddr::V4(local_ip), port);
    if let Err(_) = sock.bind(&addr.into()) {
        // Fallback to wildcard bind if binding specific IP fails on multi-homed setups.
        let any_addr = SocketAddr::new(IpAddr::V4(Ipv4Addr::UNSPECIFIED), port);
        sock.bind(&any_addr.into())?;
    }
    Ok(sock.into())
}

fn write_ptp_header(
    buf: &mut Vec<u8>,
    msg_type: u8,
    total_len: u16,
    flags: u16,
    clock_id: u64,
    seq: u16,
    control: u8,
    log_interval: i8,
) {
    // Non-Apple AirPlay 2 receivers (e.g. Xiaomi Sound L16A) use transportSpecific = 0.
    buf.push(msg_type & 0x0F);
    buf.push(PTP_VERSION);
    buf.extend_from_slice(&total_len.to_be_bytes());
    buf.push(0); // domainNumber
    buf.push(0); // reserved
    buf.extend_from_slice(&flags.to_be_bytes());
    buf.extend_from_slice(&[0u8; 8]); // correctionField
    buf.extend_from_slice(&[0u8; 4]); // reserved
    buf.extend_from_slice(&clock_id.to_be_bytes());
    buf.extend_from_slice(&PORT_NUMBER);
    buf.extend_from_slice(&seq.to_be_bytes());
    buf.push(control);
    buf.push(log_interval as u8);
}

fn write_ptp_timestamp(buf: &mut Vec<u8>, ns: u64) {
    let secs = ns / 1_000_000_000;
    let nanos = (ns % 1_000_000_000) as u32;
    let secs_be = secs.to_be_bytes();
    buf.extend_from_slice(&secs_be[2..8]); // 48-bit seconds
    buf.extend_from_slice(&nanos.to_be_bytes());
}

fn parse_ptp_timestamp_ns(bytes: &[u8]) -> Option<u64> {
    if bytes.len() < 10 {
        return None;
    }
    let mut s = [0u8; 8];
    s[2..8].copy_from_slice(&bytes[0..6]);
    let secs = u64::from_be_bytes(s);
    let nanos = u32::from_be_bytes([bytes[6], bytes[7], bytes[8], bytes[9]]) as u64;
    secs.checked_mul(1_000_000_000)?.checked_add(nanos)
}

fn build_sync(clock_id: u64, seq: u16) -> Vec<u8> {
    let mut buf = Vec::with_capacity(44);
    write_ptp_header(&mut buf, MSG_SYNC, 44, 0x0608, clock_id, seq, 0x00, -3);
    buf.extend_from_slice(&[0u8; 10]); // zero originTimestamp (two-step Sync)
    buf
}

fn build_follow_up(clock_id: u64, seq: u16, origin_ns: u64) -> Vec<u8> {
    // 34B header + 10B originTimestamp + 32B IEEE 802.1AS TLV + 18B Apple clock-id TLV = 94B.
    let mut buf = Vec::with_capacity(94);
    write_ptp_header(&mut buf, MSG_FOLLOW_UP, 94, 0x0408, clock_id, seq, 0x02, -3);
    write_ptp_timestamp(&mut buf, origin_ns);
    // IEEE 802.1AS Follow_Up information TLV (4B header + 28B value)
    buf.extend_from_slice(&0x0003u16.to_be_bytes()); // ORGANIZATION_EXTENSION
    buf.extend_from_slice(&28u16.to_be_bytes());
    buf.extend_from_slice(&[0x00, 0x80, 0xC2]); // IEEE 802.1
    buf.extend_from_slice(&[0x00, 0x00, 0x01]); // Follow_Up information
    buf.extend_from_slice(&[0u8; 22]);
    // Apple clock identity TLV (4B header + 14B value: OUI 00:0d:93, subtype 00:00:04 + clock_id)
    buf.extend_from_slice(&0x0003u16.to_be_bytes());
    buf.extend_from_slice(&14u16.to_be_bytes());
    buf.extend_from_slice(&[0x00, 0x0D, 0x93, 0x00, 0x00, 0x04]);
    buf.extend_from_slice(&clock_id.to_be_bytes());
    debug_assert_eq!(buf.len(), 94);
    buf
}

fn build_delay_resp(clock_id: u64, seq: u16, receive_ns: u64, req_port_id: &[u8; 10]) -> Vec<u8> {
    let mut buf = Vec::with_capacity(54);
    write_ptp_header(&mut buf, MSG_DELAY_RESP, 54, 0x0408, clock_id, seq, 0x03, -3);
    write_ptp_timestamp(&mut buf, receive_ns);
    buf.extend_from_slice(req_port_id);
    debug_assert_eq!(buf.len(), 54);
    buf
}

fn build_announce(clock_id: u64, seq: u16) -> Vec<u8> {
    // 34B header + 30B body + 12B PATH_TRACE TLV (4B hdr + 8B clock_id) = 76B.
    let mut buf = Vec::with_capacity(76);
    write_ptp_header(&mut buf, MSG_ANNOUNCE, 76, 0x0408, clock_id, seq, 0x05, 0);
    buf.extend_from_slice(&[0u8; 10]); // originTimestamp
    buf.extend_from_slice(&0i16.to_be_bytes()); // currentUtcOffset
    buf.push(0); // reserved
    buf.push(128); // grandmasterPriority1
    buf.push(6); // clockClass (OwnTone)
    buf.push(0x21); // clockAccuracy
    buf.extend_from_slice(&0x436Au16.to_be_bytes()); // offsetScaledLogVariance
    buf.push(128); // grandmasterPriority2
    buf.extend_from_slice(&clock_id.to_be_bytes()); // grandmasterIdentity
    buf.extend_from_slice(&0u16.to_be_bytes()); // stepsRemoved
    buf.push(0x20); // timeSource (INTERNAL_OSCILLATOR)
    // PATH_TRACE TLV (0x0008, length 8, clock_id)
    buf.extend_from_slice(&0x0008u16.to_be_bytes());
    buf.extend_from_slice(&8u16.to_be_bytes());
    buf.extend_from_slice(&clock_id.to_be_bytes());
    debug_assert_eq!(buf.len(), 76);
    buf
}

fn build_signaling(clock_id: u64, seq: u16) -> Vec<u8> {
    // 34B header + 10B zero targetPortIdentity + tlv1 (4+22) + tlv2 (4+32) = 106B.
    let mut tlv1 = Vec::with_capacity(22);
    tlv1.extend_from_slice(&[0x00, 0x0D, 0x93, 0x00, 0x00, 0x01, 0x00, 0x00, 0x03, 0x01]);
    tlv1.resize(22, 0);

    let mut tlv2 = Vec::with_capacity(32);
    tlv2.extend_from_slice(&[0x00, 0x0D, 0x93, 0x00, 0x00, 0x05, 0x00, 0x00, 0x03, 0x01]);
    tlv2.resize(32, 0);

    let mut buf = Vec::with_capacity(106);
    write_ptp_header(&mut buf, MSG_SIGNALING, 106, 0x0408, clock_id, seq, 0x05, -128);
    buf.extend_from_slice(&[0u8; 10]); // targetPortIdentity (all zeros per libairptp)
    buf.extend_from_slice(&0x0003u16.to_be_bytes()); // ORGANIZATION_EXTENSION
    buf.extend_from_slice(&(tlv1.len() as u16).to_be_bytes());
    buf.extend_from_slice(&tlv1);
    buf.extend_from_slice(&0x0003u16.to_be_bytes()); // ORGANIZATION_EXTENSION
    buf.extend_from_slice(&(tlv2.len() as u16).to_be_bytes());
    buf.extend_from_slice(&tlv2);
    debug_assert_eq!(buf.len(), 106);
    buf
}

/// Builds a 28-byte AirPlay 2 PTP audio sync packet (PT=87 / 0xD7, or 0x90 0xD7 on first anchor).
pub fn build_sync_ptp_28(
    is_first: bool,
    rtptime: u32,
    latency_samples: u32,
    ptp_ns: u64,
    clock_id: u64,
) -> [u8; 28] {
    let mut pkt = [0u8; 28];
    pkt[0] = if is_first { 0x90 } else { 0x80 };
    pkt[1] = 0xD7;
    pkt[2..4].copy_from_slice(&6u16.to_be_bytes());
    // Timestamp minus latency (playout cursor)
    let minus_lat = rtptime.wrapping_sub(latency_samples);
    pkt[4..8].copy_from_slice(&minus_lat.to_be_bytes());
    pkt[8..16].copy_from_slice(&ptp_ns.to_be_bytes());
    pkt[16..20].copy_from_slice(&rtptime.to_be_bytes());
    pkt[20..28].copy_from_slice(&clock_id.to_be_bytes());
    pkt
}

/// Builds a 20-byte AirPlay NTP audio sync packet (PT=84 / 0xD4, or 0x90 0xD4 on first anchor).
pub fn build_sync_ntp_20(is_first: bool, rtptime: u32, latency_samples: u32, ntp_time: u64) -> [u8; 20] {
    let mut pkt = [0u8; 20];
    pkt[0] = if is_first { 0x90 } else { 0x80 };
    pkt[1] = 0xD4;
    pkt[2..4].copy_from_slice(&7u16.to_be_bytes());
    let minus_lat = rtptime.wrapping_sub(latency_samples);
    pkt[4..8].copy_from_slice(&minus_lat.to_be_bytes());
    pkt[8..16].copy_from_slice(&ntp_time.to_be_bytes());
    pkt[16..20].copy_from_slice(&rtptime.to_be_bytes());
    pkt
}

/// Monotonic-anchored NTP clock so sync packets and 0xD2/0xD3 timing responses share
/// a single drift-free reference without jumping on wall-clock NTP adjustments.
pub struct NtpClock {
    origin_sys: SystemTime,
    origin_inst: Instant,
}

impl NtpClock {
    pub fn new() -> Self {
        Self {
            origin_sys: SystemTime::now(),
            origin_inst: Instant::now(),
        }
    }

    pub fn now(&self) -> u64 {
        self.at(Instant::now())
    }

    pub fn at(&self, at: Instant) -> u64 {
        let target_sys = if at >= self.origin_inst {
            self.origin_sys
                .checked_add(at.duration_since(self.origin_inst))
                .unwrap_or(self.origin_sys)
        } else {
            self.origin_sys
                .checked_sub(self.origin_inst.duration_since(at))
                .unwrap_or(self.origin_sys)
        };
        ntp_from_system_time(target_sys)
    }
}

impl Default for NtpClock {
    fn default() -> Self {
        Self::new()
    }
}

pub fn ntp_now() -> u64 {
    ntp_from_system_time(SystemTime::now())
}

pub fn ntp_at(at: Instant) -> u64 {
    let now_sys = SystemTime::now();
    let now_inst = Instant::now();
    let target_sys = if at >= now_inst {
        now_sys.checked_add(at.duration_since(now_inst)).unwrap_or(now_sys)
    } else {
        now_sys.checked_sub(now_inst.duration_since(at)).unwrap_or(now_sys)
    };
    ntp_from_system_time(target_sys)
}

fn ntp_from_system_time(st: SystemTime) -> u64 {
    let d = st.duration_since(UNIX_EPOCH).unwrap_or_default();
    let secs = d.as_secs().wrapping_add(NTP_EPOCH_OFFSET);
    let frac = ((d.subsec_nanos() as u64) << 32) / 1_000_000_000;
    (secs << 32) | frac
}

/// Spawns an NTP timing responder (handles AirPlay 0x80 0xD2 requests with 0x80 0xD3 replies).
pub fn spawn_ntp_responder(
    sock: UdpSocket,
    stop: Arc<AtomicBool>,
    ntp_packets: Arc<AtomicU64>,
    ntp_clock: Arc<NtpClock>,
) -> JoinHandle<()> {
    let _ = sock.set_read_timeout(Some(Duration::from_millis(200)));
    thread::Builder::new()
        .name("tonewise-airplay-ntp".to_string())
        .spawn(move || {
            crate::session::boost_realtime_thread();
            let mut buf = [0u8; 128];
            while !stop.load(Ordering::Acquire) {
                if let Ok((n, src)) = sock.recv_from(&mut buf) {
                    if n >= 32 && (buf[0] & 0xC0) == 0x80 && buf[1] == 0xD2 {
                        let recv_ntp = ntp_clock.now();
                        let mut resp = [0u8; 32];
                        resp[0] = 0x80;
                        resp[1] = 0xD3;
                        resp[2..4].copy_from_slice(&buf[2..4]);
                        resp[8..16].copy_from_slice(&buf[24..32]);
                        resp[16..24].copy_from_slice(&recv_ntp.to_be_bytes());
                        resp[24..32].copy_from_slice(&ntp_clock.now().to_be_bytes());
                        if sock.send_to(&resp, src).is_ok() {
                            ntp_packets.fetch_add(1, Ordering::Release);
                        }
                    }
                }
            }
        })
        .expect("spawn ntp thread")
}

/// Shared cursor storing the next packet RTP timestamp and scheduled send instant.
pub struct NextPacketCursor(Mutex<(u32, Instant)>);

impl NextPacketCursor {
    pub fn new(rtptime: u32, slot: Instant) -> Arc<Self> {
        Arc::new(Self(Mutex::new((rtptime, slot))))
    }

    pub fn set(&self, rtptime: u32, slot: Instant) {
        *self.0.lock().unwrap_or_else(|e| e.into_inner()) = (rtptime, slot);
    }

    pub fn get(&self) -> (u32, Instant) {
        *self.0.lock().unwrap_or_else(|e| e.into_inner())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sync_ptp_28_byte_layout_is_exact() {
        let pkt = build_sync_ptp_28(true, 100_000, 13_230, 0x0102_0304_0506_0708, 0xAABB_CCDD_EEFF_0011);
        assert_eq!(pkt.len(), 28);
        assert_eq!(pkt[0], 0x90);
        assert_eq!(pkt[1], 0xD7);
        assert_eq!(u16::from_be_bytes([pkt[2], pkt[3]]), 6);
        assert_eq!(u32::from_be_bytes([pkt[4], pkt[5], pkt[6], pkt[7]]), 86_770);
        assert_eq!(u64::from_be_bytes(pkt[8..16].try_into().unwrap()), 0x0102_0304_0506_0708);
        assert_eq!(u32::from_be_bytes([pkt[16], pkt[17], pkt[18], pkt[19]]), 100_000);
        assert_eq!(u64::from_be_bytes(pkt[20..28].try_into().unwrap()), 0xAABB_CCDD_EEFF_0011);

        let pkt2 = build_sync_ptp_28(false, 100_352, 13_230, 123, 456);
        assert_eq!(pkt2[0], 0x80);
    }

    #[test]
    fn ptp_timestamp_roundtrip() {
        let mut buf = Vec::new();
        let original = 12_345_678_901_234u64;
        write_ptp_timestamp(&mut buf, original);
        assert_eq!(buf.len(), 10);
        assert_eq!(parse_ptp_timestamp_ns(&buf), Some(original));
    }

    #[test]
    fn ptp_message_lengths_and_transport_specific_match_spec() {
        let ann = build_announce(0x1122_3344_5566_7788, 1);
        assert_eq!(ann[0], MSG_ANNOUNCE);
        assert_eq!(ann.len(), 76);
        assert_eq!(u16::from_be_bytes([ann[2], ann[3]]), 76);

        let sig = build_signaling(0x1122_3344_5566_7788, 1);
        assert_eq!(sig[0], MSG_SIGNALING);
        assert_eq!(sig.len(), 106);
        assert_eq!(u16::from_be_bytes([sig[2], sig[3]]), 106);

        let fu = build_follow_up(0x1122_3344_5566_7788, 1, 999);
        assert_eq!(fu[0], MSG_FOLLOW_UP);
        assert_eq!(fu.len(), 94);
        assert_eq!(u16::from_be_bytes([fu[2], fu[3]]), 94);

        let dr = build_delay_resp(0x1122_3344_5566_7788, 1, 999, &[0u8; 10]);
        assert_eq!(dr[0], MSG_DELAY_RESP);
        assert_eq!(dr.len(), 54);
        assert_eq!(u16::from_be_bytes([dr[2], dr[3]]), 54);
    }

    #[test]
    fn ntp_at_is_monotonic_and_sync_ntp_20_layout_is_exact() {
        let now = Instant::now();
        let t0 = ntp_at(now);
        let t1 = ntp_at(now + Duration::from_secs(2));
        let secs0 = t0 >> 32;
        let secs1 = t1 >> 32;
        assert!(secs1 >= secs0 + 1 && secs1 <= secs0 + 3, "secs0={secs0}, secs1={secs1}");

        let pkt = build_sync_ntp_20(true, 100_000, 13_230, t1);
        assert_eq!(pkt.len(), 20);
        assert_eq!(pkt[0], 0x90);
        assert_eq!(pkt[1], 0xD4);
        assert_eq!(u16::from_be_bytes([pkt[2], pkt[3]]), 7);
        assert_eq!(u32::from_be_bytes([pkt[4], pkt[5], pkt[6], pkt[7]]), 86_770);
        assert_eq!(u64::from_be_bytes(pkt[8..16].try_into().unwrap()), t1);
        assert_eq!(u32::from_be_bytes([pkt[16], pkt[17], pkt[18], pkt[19]]), 100_000);
    }

    #[test]
    fn ntp_clock_is_monotonic_and_matches_now() {
        let clock = NtpClock::new();
        let t0 = clock.now();
        let inst = Instant::now();
        let t_future = clock.at(inst + Duration::from_secs(3));
        let t_now = clock.at(inst);
        assert!(t_now >= t0, "t_now={t_now} should be >= t0={t0}");
        let delta_secs = (t_future >> 32).wrapping_sub(t_now >> 32);
        assert!(
            (2..=4).contains(&delta_secs),
            "expected ~3s delta, got {delta_secs} (t_now={t_now:#x}, t_future={t_future:#x})"
        );
    }
}

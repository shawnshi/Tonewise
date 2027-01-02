// Live AirPlay 2 Realtime ALAC (16-bit / 44.1 kHz / 2ch / 352 frames) streaming session.

use crate::crypto::seal_rtp_audio;
use crate::ptp::{
    NextPacketCursor, NtpClock, PtpService, PtpTimeline, build_sync_ntp_20, build_sync_ptp_28,
    spawn_ntp_responder,
};
use crate::rtsp::Ap2RtspClient;
use alac_encoder::{AlacEncoder, FormatDescription};
use chacha20poly1305::ChaCha20Poly1305;
use chacha20poly1305::aead::KeyInit;
use crossbeam_channel::{Receiver, Sender, TrySendError, bounded};
use rand::Rng;
use serde::{Deserialize, Serialize};
use socket2::SockRef;
use std::collections::VecDeque;
use std::io::{Read, Write};
use std::net::{IpAddr, Ipv4Addr, SocketAddr, TcpStream, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const AUDIO_QUEUE_CAPACITY: usize = 36;
const MIN_CATCHUP_PACKET_GAP: Duration = Duration::from_micros(1_600);
const ACTIVE_RECV_GRACE: Duration = Duration::from_millis(5);
const STALL_REANCHOR_THRESHOLD: Duration = Duration::from_millis(220);
const IDLE_UNDERRUN_PACKETS: u32 = 40;

#[cfg(target_os = "android")]
pub(crate) fn boost_realtime_thread() {
    const PRIO_PROCESS: i32 = 0;
    const ANDROID_PRIORITY_AUDIO: i32 = -16;
    const PR_SET_TIMERSLACK: i32 = 29;
    const TIMERSLACK_NS: usize = 50_000;
    unsafe extern "C" {
        fn setpriority(which: i32, who: u32, prio: i32) -> i32;
        fn prctl(option: i32, arg2: usize, arg3: usize, arg4: usize, arg5: usize) -> i32;
    }
    unsafe {
        let _ = setpriority(PRIO_PROCESS, 0, ANDROID_PRIORITY_AUDIO);
        let _ = prctl(PR_SET_TIMERSLACK, TIMERSLACK_NS, 0, 0, 0);
    }
}

#[cfg(not(target_os = "android"))]
pub(crate) fn boost_realtime_thread() {}

fn tune_realtime_udp_socket(sock: &UdpSocket) {
    let s = SockRef::from(sock);
    #[cfg(unix)]
    {
        // DSCP EF (0xB8) -> WMM AC_VO voice queue on Wi-Fi APs and Android drivers.
        let _ = s.set_tos(0xB8);
    }
    let _ = s.set_send_buffer_size(262_144);
    let _ = s.set_recv_buffer_size(262_144);
}

/// Finds the local IPv4 address used to reach `target_ip` without sending network traffic.
pub fn local_ipv4_for_target(target_ip: IpAddr) -> Option<Ipv4Addr> {
    let sock = UdpSocket::bind("0.0.0.0:0").ok()?;
    sock.connect((target_ip, 7000)).ok()?;
    match sock.local_addr().ok()?.ip() {
        IpAddr::V4(ip) => Some(ip),
        IpAddr::V6(_) => None,
    }
}

pub const WIRE_SAMPLE_RATE: u32 = 44_100;
pub const WIRE_CHANNELS: usize = 2;
pub const FRAMES_PER_PACKET: usize = 352;
pub const SAMPLES_PER_PACKET: usize = FRAMES_PER_PACKET * WIRE_CHANNELS;
const RETRANSMIT_RING_CAP: usize = 128;

#[derive(Debug, Clone)]
pub struct AirPlaySessionConfig {
    pub host: String,
    pub port: u16,
    pub name: String,
    pub latency_ms: u32,
    pub force_ntp: bool,
}

impl AirPlaySessionConfig {
    pub fn new(host: String, port: u16, name: String, latency_ms: u32) -> Self {
        Self {
            host,
            port,
            name,
            latency_ms: latency_ms.clamp(150, 2000),
            force_ntp: false,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AirPlayStatus {
    pub connected: bool,
    pub timing_protocol: String,
    pub ptp_locked: bool,
    pub ptp_packets: u64,
    #[serde(default)]
    pub ntp_packets: u64,
    pub packets_sent: u64,
    #[serde(default)]
    pub audio_packets_sent: u64,
    #[serde(default)]
    pub silence_packets_sent: u64,
    #[serde(default)]
    pub queued_packets: u64,
    pub retransmits_sent: u64,
    pub last_error: Option<String>,
}

enum ControlCmd {
    SetVolume(f32),
    Flush { seq: u16, rtptime: u32 },
    Close,
}

struct SharedState {
    connected: AtomicBool,
    streaming_active: AtomicBool,
    remainder_frames: AtomicU64,
    packets_sent: AtomicU64,
    audio_packets_sent: AtomicU64,
    silence_packets_sent: AtomicU64,
    retransmits_sent: AtomicU64,
    ntp_packets: Arc<AtomicU64>,
    last_error: Mutex<Option<String>>,
    timing_protocol: String,
}

pub struct AirPlaySession {
    audio_tx: Sender<Vec<i16>>,
    ctrl_tx: Sender<ControlCmd>,
    stop: Arc<AtomicBool>,
    paused: Arc<AtomicBool>,
    flush_gen: Arc<AtomicU64>,
    state: Arc<SharedState>,
    ptp_service: Option<PtpService>,
    sender_thread: Option<JoinHandle<()>>,
    ctrl_thread: Option<JoinHandle<()>>,
    sync_thread: Option<JoinHandle<()>>,
    resend_thread: Option<JoinHandle<()>>,
    event_thread: Option<JoinHandle<()>>,
    ntp_thread: Option<JoinHandle<()>>,
    remainder: Mutex<Vec<i16>>,
    _last_seq: Arc<Mutex<(u16, u32)>>,
}

impl AirPlaySession {
    pub fn open(cfg: AirPlaySessionConfig) -> Result<Self, String> {
        let receiver_ip: IpAddr = cfg
            .host
            .parse()
            .map_err(|e| format!("invalid AirPlay host '{}': {e}", cfg.host))?;
        let receiver_v4 = match receiver_ip {
            IpAddr::V4(v4) => v4,
            IpAddr::V6(_) => return Err("IPv6 AirPlay targets are not supported yet".to_string()),
        };
        let local_v4 = local_ipv4_for_target(receiver_ip)
            .ok_or_else(|| format!("cannot determine local IPv4 route to {receiver_v4}"))?;

        let latency_samples = (cfg.latency_ms as u64 * WIRE_SAMPLE_RATE as u64 / 1000) as u32;
        let mut rng = rand::thread_rng();
        let clock_id: u64 = (rng.r#gen::<u64>() & 0x7FFF_FFFF_FFFF_FFFF) | 1;
        let init_seq: u16 = rng.r#gen();
        let init_rtp: u32 = rng.r#gen();
        // Bind local UDP sockets for audio control & NTP fallback.
        let ctrl_udp = UdpSocket::bind(SocketAddr::new(IpAddr::V4(local_v4), 0))
            .map_err(|e| format!("bind AirPlay control UDP failed: {e}"))?;
        tune_realtime_udp_socket(&ctrl_udp);
        let local_ctrl_port = ctrl_udp
            .local_addr()
            .map_err(|e| format!("query control UDP port failed: {e}"))?
            .port();
        let audio_udp = UdpSocket::bind(SocketAddr::new(IpAddr::V4(local_v4), 0))
            .map_err(|e| format!("bind AirPlay audio UDP failed: {e}"))?;
        tune_realtime_udp_socket(&audio_udp);

        // Start PTP grandmaster if allowed and ports 319/320 are available; otherwise fall back to NTP.
        let ptp_service = if cfg.force_ntp {
            None
        } else {
            PtpService::start(local_v4, receiver_v4, clock_id).ok()
        };
        let timing_protocol = if ptp_service.is_some() { "PTP" } else { "NTP" };
        // Match Apple/OwnTone rtp_common.c: SSRC is 0 for PTP sessions and random non-zero for NTP.
        let ssrc: u32 = if ptp_service.is_some() {
            0
        } else {
            rng.r#gen::<u32>() | 1
        };

        let mut rtsp = Ap2RtspClient::connect(receiver_ip, cfg.port, IpAddr::V4(local_v4), Duration::from_secs(5))?;
        let keys = rtsp.pair_transient()?;

        let stop = Arc::new(AtomicBool::new(false));
        let paused = Arc::new(AtomicBool::new(false));
        let flush_gen = Arc::new(AtomicU64::new(0));
        let ntp_packets = Arc::new(AtomicU64::new(0));
        let ntp_clock = Arc::new(NtpClock::new());
        struct OpenGuard {
            active: bool,
            stop: Arc<AtomicBool>,
            ntp_thread: Option<JoinHandle<()>>,
            event_thread: Option<JoinHandle<()>>,
            sync_thread: Option<JoinHandle<()>>,
            resend_thread: Option<JoinHandle<()>>,
            ctrl_thread: Option<JoinHandle<()>>,
        }
        impl Drop for OpenGuard {
            fn drop(&mut self) {
                if !self.active {
                    return;
                }
                self.stop.store(true, Ordering::Release);
                for h in [
                    self.ctrl_thread.take(),
                    self.resend_thread.take(),
                    self.sync_thread.take(),
                    self.event_thread.take(),
                    self.ntp_thread.take(),
                ] {
                    if let Some(handle) = h {
                        let _ = handle.join();
                    }
                }
            }
        }
        let mut open_guard = OpenGuard {
            active: true,
            stop: Arc::clone(&stop),
            ntp_thread: None,
            event_thread: None,
            sync_thread: None,
            resend_thread: None,
            ctrl_thread: None,
        };
        let timing_setup = if let Some(ptp) = &ptp_service {
            let cid = ptp.timeline().clock_id();
            let u: [u8; 16] = rng.r#gen();
            let clock_uuid = format!(
                "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
                u[0], u[1], u[2], u[3], u[4], u[5], (u[6] & 0x0f) | 0x40, u[7],
                (u[8] & 0x3f) | 0x80, u[9], u[10], u[11], u[12], u[13], u[14], u[15]
            );
            rtsp.setup_timing_ptp(cid, &clock_uuid)?
        } else {
            let ntp_udp = UdpSocket::bind(SocketAddr::new(IpAddr::V4(local_v4), 0))
                .map_err(|e| format!("bind NTP timing UDP failed: {e}"))?;
            tune_realtime_udp_socket(&ntp_udp);
            let ntp_port = ntp_udp.local_addr().map_err(|e| e.to_string())?.port();
            // Spawn NTP responder BEFORE SETUP(timing) so initial 0xD2 probes are answered immediately
            // without queueing RTT skew while reading RTSP replies.
            open_guard.ntp_thread = Some(spawn_ntp_responder(
                ntp_udp,
                Arc::clone(&stop),
                Arc::clone(&ntp_packets),
                Arc::clone(&ntp_clock),
            ));
            rtsp.setup_timing_ntp(ntp_port)?
        };

        // Connect AirPlay 2 TCP event channel before SETUP(stream) / RECORD so receivers
        // that gate playback on the event socket do not stall.
        open_guard.event_thread = if timing_setup.event_port != 0 {
            let ev_addr = SocketAddr::new(IpAddr::V4(receiver_v4), timing_setup.event_port);
            if let Ok(mut ev_stream) = TcpStream::connect_timeout(&ev_addr, Duration::from_secs(3)) {
                let _ = ev_stream.set_read_timeout(Some(Duration::from_millis(250)));
                let _ = ev_stream.set_write_timeout(Some(Duration::from_secs(1)));
                let _ = ev_stream.set_nodelay(true);
                let (mut ev_tx, mut ev_rx) = keys.event_ciphers();
                let stop_ev = Arc::clone(&stop);
                thread::Builder::new()
                    .name("tonewise-airplay-event".to_string())
                    .spawn(move || {
                        const MAX_EVENT_PLAIN_BYTES: usize = 1024 * 1024;
                        let mut len_bytes = [0u8; 2];
                        let mut len_read = 0usize;
                        let mut ct = Vec::new();
                        let mut plain = Vec::new();
                        while !stop_ev.load(Ordering::Acquire) {
                            while len_read < 2 && !stop_ev.load(Ordering::Acquire) {
                                match ev_stream.read(&mut len_bytes[len_read..]) {
                                    Ok(0) => return,
                                    Ok(n) => len_read += n,
                                    Err(e)
                                        if e.kind() == std::io::ErrorKind::TimedOut
                                            || e.kind() == std::io::ErrorKind::WouldBlock =>
                                    {
                                        continue;
                                    }
                                    Err(_) => return,
                                }
                            }
                            if stop_ev.load(Ordering::Acquire) || len_read < 2 {
                                break;
                            }
                            len_read = 0;
                            let plen = u16::from_le_bytes(len_bytes) as usize;
                            ct.resize(plen + 16, 0);
                            if ev_stream.read_exact(&mut ct).is_err() {
                                break;
                            }
                            if let Ok(pt) = ev_rx.decrypt_block(len_bytes, &ct) {
                                if plain.len().saturating_add(pt.len()) > MAX_EVENT_PLAIN_BYTES {
                                    plain.clear();
                                    break;
                                }
                                plain.extend_from_slice(&pt);
                                while let Some(cseq) = try_pop_rtsp_cseq(&mut plain) {
                                    let reply = format!(
                                        "RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\nContent-Length: 0\r\n\r\n"
                                    );
                                    if let Ok(enc) = ev_tx.encrypt_message(reply.as_bytes()) {
                                        if ev_stream.write_all(&enc).is_err() {
                                            return;
                                        }
                                    }
                                }
                            }
                        }
                    })
                    .ok()
            } else {
                None
            }
        } else {
            None
        };

        rtsp.record()?;
        let audio_key = keys.audio_key();
        let ports = rtsp.setup_realtime_alac(&audio_key, local_ctrl_port, latency_samples)?;
        if ptp_service.is_some() {
            let peers = [IpAddr::V4(receiver_v4), IpAddr::V4(local_v4)];
            if let Err(e) = rtsp.set_peers(&peers) {
                eprintln!("AirPlay 2 SETPEERS warning: {e}");
            }
        }
        rtsp.set_io_timeout(Duration::from_secs(3));

        let data_addr = SocketAddr::new(IpAddr::V4(receiver_v4), ports.data_port);
        let ctrl_addr = SocketAddr::new(IpAddr::V4(receiver_v4), ports.control_port);

        let state = Arc::new(SharedState {
            connected: AtomicBool::new(true),
            streaming_active: AtomicBool::new(false),
            remainder_frames: AtomicU64::new(0),
            packets_sent: AtomicU64::new(0),
            audio_packets_sent: AtomicU64::new(0),
            silence_packets_sent: AtomicU64::new(0),
            retransmits_sent: AtomicU64::new(0),
            ntp_packets,
            last_error: Mutex::new(None),
            timing_protocol: timing_protocol.to_string(),
        });

        let ring: Arc<Mutex<VecDeque<(u16, Vec<u8>)>>> =
            Arc::new(Mutex::new(VecDeque::with_capacity(RETRANSMIT_RING_CAP)));
        let last_seq = Arc::new(Mutex::new((init_seq, init_rtp)));

        // Wait for PTP peer lock OR all 3 initial AirTunes 0xD2/0xD3 NTP timing exchanges
        // (packet 1 steps the receiver clock from 1970 -> current epoch; packets 2 & 3 lock RTT).
        // Sending 0x90 0xD4 before packet 2/3 completes causes AirTunes/366.0 to take ~9-10s to converge!
        let ptp_timeline = ptp_service.as_ref().map(|p| p.timeline());
        if let Some(tl) = &ptp_timeline {
            let deadline = Instant::now() + Duration::from_millis(750);
            while !tl.locked_to_receiver() && Instant::now() < deadline {
                thread::sleep(Duration::from_millis(15));
            }
        } else {
            let deadline = Instant::now() + Duration::from_millis(600);
            while state.ntp_packets.load(Ordering::Acquire) < 3 && Instant::now() < deadline {
                thread::sleep(Duration::from_millis(10));
            }
            // Brief settle so the final 0xD3 UDP reply lands at the receiver before 0x90 0xD4.
            thread::sleep(Duration::from_millis(15));
        }

        let start_slot = Instant::now() + Duration::from_millis(12);
        let cursor = NextPacketCursor::new(init_rtp, start_slot);

        let sender_ctrl_udp = if ports.control_port != 0 {
            Some((ctrl_udp.try_clone().map_err(|e| e.to_string())?, ctrl_addr))
        } else {
            None
        };

        // Spawn 1 Hz periodic sync sender thread (emits 0x80 sync only while actively streaming).
        open_guard.sync_thread = if ports.control_port != 0 {
            let stop_sync = Arc::clone(&stop);
            let paused_sync = Arc::clone(&paused);
            let state_sync = Arc::clone(&state);
            let ctrl_sync = ctrl_udp.try_clone().map_err(|e| e.to_string())?;
            let cursor_sync = Arc::clone(&cursor);
            let tl_sync = ptp_timeline.clone();
            let ntp_clock_sync = Arc::clone(&ntp_clock);
            Some(
                thread::Builder::new()
                    .name("tonewise-airplay-sync".to_string())
                    .spawn(move || {
                        boost_realtime_thread();
                        while !stop_sync.load(Ordering::Acquire) {
                            for _ in 0..10 {
                                if stop_sync.load(Ordering::Acquire) {
                                    return;
                                }
                                thread::sleep(Duration::from_millis(100));
                            }
                            if !state_sync.streaming_active.load(Ordering::Acquire)
                                || paused_sync.load(Ordering::Acquire)
                            {
                                continue;
                            }
                            let (rtp, at) = cursor_sync.get();
                            send_sync_packet(
                                &ctrl_sync,
                                ctrl_addr,
                                false,
                                rtp,
                                at,
                                latency_samples,
                                tl_sync.as_ref(),
                                &ntp_clock_sync,
                            );
                        }
                    })
                    .map_err(|e| e.to_string())?,
            )
        } else {
            None
        };

        // Spawn retransmit responder on control UDP socket (handles 0x80 0xD5).
        open_guard.resend_thread = {
            let stop_rx = Arc::clone(&stop);
            let ctrl_rx = ctrl_udp;
            let _ = ctrl_rx.set_read_timeout(Some(Duration::from_millis(150)));
            let ring_rx = Arc::clone(&ring);
            let state_rx = Arc::clone(&state);
            let audio_resend = audio_udp.try_clone().map_err(|e| e.to_string())?;
            Some(
                thread::Builder::new()
                    .name("tonewise-airplay-resend".to_string())
                    .spawn(move || {
                        boost_realtime_thread();
                        let mut buf = [0u8; 256];
                        while !stop_rx.load(Ordering::Acquire) {
                            if let Ok((n, _)) = ctrl_rx.recv_from(&mut buf) {
                                if n >= 8 && buf[1] == 0xD5 {
                                    let start_seq = u16::from_be_bytes([buf[4], buf[5]]);
                                    let count = u16::from_be_bytes([buf[6], buf[7]]).min(32);
                                    let to_resend: Vec<Vec<u8>> = {
                                        let guard = ring_rx.lock().unwrap_or_else(|e| e.into_inner());
                                        let mut batch = Vec::with_capacity(count as usize);
                                        for i in 0..count {
                                            let want = start_seq.wrapping_add(i);
                                            if let Some((_, bytes)) = guard.iter().find(|(s, _)| *s == want) {
                                                batch.push(bytes.clone());
                                            }
                                        }
                                        batch
                                    };
                                    for bytes in to_resend {
                                        if audio_resend.send_to(&bytes, data_addr).is_ok() {
                                            state_rx.retransmits_sent.fetch_add(1, Ordering::Relaxed);
                                        }
                                    }
                                }
                            }
                        }
                    })
                    .map_err(|e| e.to_string())?,
            )
        };

        // Spawn RTSP control / feedback keepalive thread.
        let (ctrl_tx, ctrl_rx) = bounded::<ControlCmd>(64);
        open_guard.ctrl_thread = {
            let stop_ctrl = Arc::clone(&stop);
            let state_ctrl = Arc::clone(&state);
            Some(
                thread::Builder::new()
                    .name("tonewise-airplay-rtsp".to_string())
                    .spawn(move || run_control_loop(rtsp, ctrl_rx, stop_ctrl, state_ctrl))
                    .map_err(|e| e.to_string())?,
            )
        };

        // Tightly bounded queue (~287 ms of 352-frame packets) for low-latency playback & jitter absorption.
        let (audio_tx, audio_rx) = bounded::<Vec<i16>>(AUDIO_QUEUE_CAPACITY);
        let sender_thread = {
            let stop_tx = Arc::clone(&stop);
            let paused_tx = Arc::clone(&paused);
            let flush_gen_tx = Arc::clone(&flush_gen);
            let state_tx = Arc::clone(&state);
            let cursor_tx = Arc::clone(&cursor);
            let ring_tx = Arc::clone(&ring);
            let last_seq_tx = Arc::clone(&last_seq);
            let ctrl_tx_sender = ctrl_tx.clone();
            let tl_sender = ptp_timeline.clone();
            let ntp_clock_sender = Arc::clone(&ntp_clock);
            Some(
                thread::Builder::new()
                    .name("tonewise-airplay-rtp".to_string())
                    .spawn(move || {
                        run_audio_sender(
                            audio_udp,
                            data_addr,
                            sender_ctrl_udp,
                            ctrl_tx_sender,
                            tl_sender,
                            ntp_clock_sender,
                            latency_samples,
                            audio_key,
                            ssrc,
                            init_seq,
                            init_rtp,
                            start_slot,
                            audio_rx,
                            stop_tx,
                            paused_tx,
                            flush_gen_tx,
                            state_tx,
                            cursor_tx,
                            ring_tx,
                            last_seq_tx,
                        );
                    })
                    .map_err(|e| e.to_string())?,
            )
        };

        open_guard.active = false;
        let ctrl_thread = open_guard.ctrl_thread.take();
        let sync_thread = open_guard.sync_thread.take();
        let resend_thread = open_guard.resend_thread.take();
        let event_thread = open_guard.event_thread.take();
        let ntp_thread = open_guard.ntp_thread.take();

        Ok(Self {
            audio_tx,
            ctrl_tx,
            stop,
            paused,
            flush_gen,
            state,
            ptp_service,
            sender_thread,
            ctrl_thread,
            sync_thread,
            resend_thread,
            event_thread,
            ntp_thread,
            remainder: Mutex::new(Vec::with_capacity(SAMPLES_PER_PACKET * 2)),
            _last_seq: last_seq,
        })
    }

    /// Writes interleaved 16-bit stereo PCM frames at 44100 Hz.
    /// Returns the number of frames consumed, or a negative error if disconnected.
    pub fn write_pcm16(&self, interleaved_pcm16: &[i16]) -> Result<usize, String> {
        if !self.state.connected.load(Ordering::Acquire) || self.stop.load(Ordering::Acquire) {
            let err = self
                .state
                .last_error
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .clone()
                .unwrap_or_else(|| "AirPlay session disconnected".to_string());
            return Err(err);
        }
        let frames_in = interleaved_pcm16.len() / WIRE_CHANNELS;
        let mut remainder = self.remainder.lock().unwrap_or_else(|e| e.into_inner());
        let cap = self.audio_tx.capacity().unwrap_or(AUDIO_QUEUE_CAPACITY);
        let free_slots = cap.saturating_sub(self.audio_tx.len());
        let rem_frames = remainder.len() / WIRE_CHANNELS;
        let max_accept = (free_slots.saturating_add(1) * FRAMES_PER_PACKET).saturating_sub(rem_frames);
        let accept_frames = frames_in.min(max_accept);
        if accept_frames > 0 {
            remainder.extend_from_slice(&interleaved_pcm16[..accept_frames * WIRE_CHANNELS]);
        }

        while remainder.len() >= SAMPLES_PER_PACKET {
            let pkt: Vec<i16> = remainder[..SAMPLES_PER_PACKET].to_vec();
            match self.audio_tx.send_timeout(pkt, Duration::from_millis(250)) {
                Ok(()) => {
                    remainder.drain(..SAMPLES_PER_PACKET);
                }
                Err(_) => {
                    if self.stop.load(Ordering::Acquire)
                        || !self.state.connected.load(Ordering::Acquire)
                    {
                        self.sync_remainder_frames(remainder.len());
                        return Err("AirPlay audio sender stopped".to_string());
                    }
                    break;
                }
            }
        }
        self.sync_remainder_frames(remainder.len());
        Ok(accept_frames)
    }

    fn sync_remainder_frames(&self, rem_samples: usize) {
        self.state
            .remainder_frames
            .store((rem_samples / WIRE_CHANNELS) as u64, Ordering::Release);
    }

    /// Returns total stereo frames currently buffered inside the Rust session
    /// (complete packets in `audio_tx` plus any partial frame remainder).
    /// Safe to call concurrently from lock-free progress queries (`&self`).
    pub fn queued_frames(&self) -> u64 {
        (self.audio_tx.len() * FRAMES_PER_PACKET) as u64
            + self.state.remainder_frames.load(Ordering::Acquire)
    }

    /// Non-blocking write for Media3/ExoPlayer audio sink callbacks.
    /// Drains any pending full packets first and bounds accepted frames to available queue
    /// capacity so `self.remainder` never bloats beyond `< 1` packet.
    pub fn try_write_pcm16(&self, interleaved_pcm16: &[i16]) -> Result<usize, String> {
        if !self.state.connected.load(Ordering::Acquire) || self.stop.load(Ordering::Acquire) {
            let err = self
                .state
                .last_error
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .clone()
                .unwrap_or_else(|| "AirPlay session disconnected".to_string());
            return Err(err);
        }
        let mut remainder = self.remainder.lock().unwrap_or_else(|e| e.into_inner());
        let res = enqueue_nonblocking(&self.audio_tx, &mut remainder, interleaved_pcm16);
        self.sync_remainder_frames(remainder.len());
        res
    }

    pub fn set_volume_db(&self, db: f32) -> Result<(), String> {
        let clamped = if db <= -100.0 {
            -144.0
        } else {
            db.clamp(-30.0, 0.0)
        };
        let _ = self.ctrl_tx.try_send(ControlCmd::SetVolume(clamped));
        Ok(())
    }

    /// Pauses or resumes RTP transmission while keeping buffered packets intact so
    /// the speaker goes silent immediately via RTSP FLUSH without losing queued frames
    /// and re-anchors cleanly with `0x90` + `0xE0` on resume.
    pub fn set_paused(&self, paused: bool) -> Result<(), String> {
        self.paused.store(paused, Ordering::Release);
        Ok(())
    }

    pub fn flush(&self) -> Result<(), String> {
        {
            let mut remainder = self.remainder.lock().unwrap_or_else(|e| e.into_inner());
            remainder.clear();
            self.sync_remainder_frames(0);
        }
        // Delegate RTSP FLUSH emission to `run_audio_sender` so it drains `audio_rx` first
        // and sends the exact next unsent (seq, rtptime) before re-arming 0x90 + 0xE0.
        self.flush_gen.fetch_add(1, Ordering::AcqRel);
        Ok(())
    }

    pub fn status(&self) -> AirPlayStatus {
        let (ptp_locked, ptp_packets) = self
            .ptp_service
            .as_ref()
            .map(|p| {
                let tl = p.timeline();
                (tl.locked_to_receiver(), tl.peer_packets())
            })
            .unwrap_or((false, 0));
        AirPlayStatus {
            connected: self.state.connected.load(Ordering::Acquire),
            timing_protocol: self.state.timing_protocol.clone(),
            ptp_locked,
            ptp_packets,
            ntp_packets: self.state.ntp_packets.load(Ordering::Acquire),
            packets_sent: self.state.packets_sent.load(Ordering::Relaxed),
            audio_packets_sent: self.state.audio_packets_sent.load(Ordering::Relaxed),
            silence_packets_sent: self.state.silence_packets_sent.load(Ordering::Relaxed),
            queued_packets: self.audio_tx.len() as u64,
            retransmits_sent: self.state.retransmits_sent.load(Ordering::Relaxed),
            last_error: self
                .state
                .last_error
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .clone(),
        }
    }

    pub fn close(&mut self) {
        if self.stop.swap(true, Ordering::AcqRel) {
            return;
        }
        let _ = self.ctrl_tx.try_send(ControlCmd::Close);
        if let Some(t) = self.sender_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.sync_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.resend_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.event_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.ctrl_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.ntp_thread.take() {
            let _ = t.join();
        }
        if let Some(mut ptp) = self.ptp_service.take() {
            ptp.stop();
        }
        self.state.connected.store(false, Ordering::Release);
    }
}

impl Drop for AirPlaySession {
    fn drop(&mut self) {
        self.close();
    }
}

fn run_control_loop(
    mut rtsp: Ap2RtspClient,
    rx: Receiver<ControlCmd>,
    stop: Arc<AtomicBool>,
    state: Arc<SharedState>,
) {
    let mut next_feedback = Instant::now() + Duration::from_secs(2);
    let mut pending_volume: Option<f32> = None;

    while !stop.load(Ordering::Acquire) {
        match rx.recv_timeout(Duration::from_millis(80)) {
            Ok(ControlCmd::SetVolume(db)) => {
                pending_volume = Some(db);
                // Coalesce bursts from rapid slider drags.
                while let Ok(next_cmd) = rx.try_recv() {
                    match next_cmd {
                        ControlCmd::SetVolume(v) => pending_volume = Some(v),
                        ControlCmd::Flush { seq, rtptime } => {
                            let _ = rtsp.flush(seq, rtptime);
                        }
                        ControlCmd::Close => {
                            rtsp.teardown();
                            state.connected.store(false, Ordering::Release);
                            return;
                        }
                    }
                }
            }
            Ok(ControlCmd::Flush { seq, rtptime }) => {
                let _ = rtsp.flush(seq, rtptime);
            }
            Ok(ControlCmd::Close) => break,
            Err(crossbeam_channel::RecvTimeoutError::Disconnected) => break,
            Err(crossbeam_channel::RecvTimeoutError::Timeout) => {}
        }

        if let Some(db) = pending_volume.take() {
            if let Err(e) = rtsp.set_volume(db) {
                *state.last_error.lock().unwrap_or_else(|e| e.into_inner()) = Some(e);
            }
        }

        if Instant::now() >= next_feedback {
            if let Err(e) = rtsp.feedback() {
                *state.last_error.lock().unwrap_or_else(|e| e.into_inner()) = Some(e);
                // Do not abort immediately on a single slow feedback reply unless socket closed.
            }
            next_feedback = Instant::now() + Duration::from_secs(2);
        }
    }

    rtsp.teardown();
    state.connected.store(false, Ordering::Release);
}

#[allow(clippy::too_many_arguments)]
fn send_sync_packet(
    ctrl_udp: &UdpSocket,
    ctrl_addr: SocketAddr,
    is_first: bool,
    rtptime: u32,
    at: Instant,
    latency_samples: u32,
    ptp_timeline: Option<&PtpTimeline>,
    ntp_clock: &NtpClock,
) {
    if let Some(tl) = ptp_timeline {
        let (cid, ns) = tl.sync_clock_at(at);
        let pkt = build_sync_ptp_28(is_first, rtptime, latency_samples, ns, cid);
        let _ = ctrl_udp.send_to(&pkt, ctrl_addr);
    } else {
        let pkt = build_sync_ntp_20(is_first, rtptime, latency_samples, ntp_clock.at(at));
        let _ = ctrl_udp.send_to(&pkt, ctrl_addr);
    }
}

/// Parses and drains one complete reverse-RTSP request (headers + optional `Content-Length` body)
/// from the decrypted event channel buffer, returning its `CSeq` value.
fn try_pop_rtsp_cseq(plain: &mut Vec<u8>) -> Option<String> {
    let pos = plain.windows(4).position(|w| w == b"\r\n\r\n")?;
    let hdr_str = String::from_utf8_lossy(&plain[..pos]);
    let mut cseq: Option<String> = None;
    let mut content_len: usize = 0;
    for line in hdr_str.lines() {
        if let Some((k, v)) = line.split_once(':') {
            let key = k.trim();
            if key.eq_ignore_ascii_case("CSeq") {
                cseq = Some(v.trim().to_string());
            } else if key.eq_ignore_ascii_case("Content-Length") {
                content_len = v.trim().parse::<usize>().unwrap_or(0);
            }
        }
    }
    let total_len = pos.checked_add(4)?.checked_add(content_len)?;
    if plain.len() < total_len {
        return None;
    }
    plain.drain(..total_len);
    Some(cseq.unwrap_or_else(|| "0".to_string()))
}

#[allow(clippy::too_many_arguments)]
fn run_audio_sender(
    udp: UdpSocket,
    data_addr: SocketAddr,
    ctrl_sync_udp: Option<(UdpSocket, SocketAddr)>,
    ctrl_tx: Sender<ControlCmd>,
    ptp_timeline: Option<crate::ptp::PtpTimeline>,
    ntp_clock: Arc<NtpClock>,
    latency_samples: u32,
    audio_key: [u8; 32],
    ssrc: u32,
    init_seq: u16,
    init_rtp: u32,
    start_slot: Instant,
    rx: Receiver<Vec<i16>>,
    stop: Arc<AtomicBool>,
    paused: Arc<AtomicBool>,
    flush_gen: Arc<AtomicU64>,
    state: Arc<SharedState>,
    cursor: Arc<NextPacketCursor>,
    ring: Arc<Mutex<VecDeque<(u16, Vec<u8>)>>>,
    last_seq: Arc<Mutex<(u16, u32)>>,
) {
    boost_realtime_thread();
    let input_fmt = FormatDescription::pcm::<i16>(WIRE_SAMPLE_RATE as f64, WIRE_CHANNELS as u32);
    let output_fmt = FormatDescription::alac(
        WIRE_SAMPLE_RATE as f64,
        FRAMES_PER_PACKET as u32,
        WIRE_CHANNELS as u32,
    );
    let mut encoder = AlacEncoder::new(&output_fmt);
    let cipher = ChaCha20Poly1305::new((&audio_key).into());

    let packet_dur = Duration::from_nanos(
        (FRAMES_PER_PACKET as u64 * 1_000_000_000) / WIRE_SAMPLE_RATE as u64,
    );
    let mut base_slot = start_slot;
    let mut packet_idx: u64 = 0;
    let mut seq = init_seq;
    let mut ext_seq = init_seq as u64;
    let mut rtptime = init_rtp;
    let mut is_streaming = false;
    let mut is_first = true;
    let mut consecutive_underruns: u32 = 0;
    let mut last_tail = [0i16; WIRE_CHANNELS];
    let mut last_send_at: Option<Instant> = None;
    let mut encoded_buf = vec![0u8; 8192];
    let mut pcm_bytes = vec![0u8; SAMPLES_PER_PACKET * 2];
    let mut seen_flush_gen = flush_gen.load(Ordering::Acquire);

    while !stop.load(Ordering::Acquire) {
        // 1. Coordinate explicit Seek / Track-switch FLUSH atomically with next unsent (seq, rtptime).
        let cur_flush_gen = flush_gen.load(Ordering::Acquire);
        if cur_flush_gen != seen_flush_gen {
            seen_flush_gen = cur_flush_gen;
            while rx.try_recv().is_ok() {}
            ring.lock().unwrap_or_else(|e| e.into_inner()).clear();
            is_streaming = false;
            state.streaming_active.store(false, Ordering::Release);
            is_first = true;
            consecutive_underruns = 0;
            last_tail = [0; WIRE_CHANNELS];
            last_send_at = None;
            *last_seq.lock().unwrap_or_else(|e| e.into_inner()) = (seq, rtptime);
            let _ = ctrl_tx.try_send(ControlCmd::Flush { seq, rtptime });
        }

        // 2. Coordinate instant Pause without discarding queued audio packets in `rx`.
        if paused.load(Ordering::Acquire) {
            if is_streaming {
                is_streaming = false;
                state.streaming_active.store(false, Ordering::Release);
                is_first = true;
                consecutive_underruns = 0;
                last_tail = [0; WIRE_CHANNELS];
                last_send_at = None;
                *last_seq.lock().unwrap_or_else(|e| e.into_inner()) = (seq, rtptime);
                let _ = ctrl_tx.try_send(ControlCmd::Flush { seq, rtptime });
            }
            thread::sleep(Duration::from_millis(12));
            continue;
        }

        // 3. Armed / idle state: wait for real audio before emitting 0x90 sync anchor + 0xE0 marker.
        if !is_streaming {
            let first_samples = match rx.recv_timeout(Duration::from_millis(15)) {
                Ok(s) => s,
                Err(crossbeam_channel::RecvTimeoutError::Timeout) => continue,
                Err(crossbeam_channel::RecvTimeoutError::Disconnected) => return,
            };
            // Re-check flush/pause that may have raced while waking up.
            let fg = flush_gen.load(Ordering::Acquire);
            if fg != seen_flush_gen {
                continue;
            }
            base_slot = Instant::now() + Duration::from_millis(10);
            is_streaming = true;
            is_first = true;
            consecutive_underruns = 0;
            last_send_at = None;
            cursor.set(rtptime, base_slot);
            state.streaming_active.store(true, Ordering::Release);
            if let Some((ref c_udp, c_addr)) = ctrl_sync_udp {
                send_sync_packet(
                    c_udp,
                    c_addr,
                    true,
                    rtptime,
                    base_slot,
                    latency_samples,
                    ptp_timeline.as_ref(),
                    &ntp_clock,
                );
            }

            if first_samples.len() >= SAMPLES_PER_PACKET {
                last_tail = [
                    first_samples[SAMPLES_PER_PACKET - 2],
                    first_samples[SAMPLES_PER_PACKET - 1],
                ];
            }
            fill_pcm_le_bytes(&first_samples, &mut pcm_bytes);
            if !transmit_rtp_packet(
                &udp,
                data_addr,
                &mut encoder,
                &input_fmt,
                &cipher,
                ssrc,
                is_first,
                seq,
                ext_seq,
                rtptime,
                base_slot,
                &mut last_send_at,
                true,
                &pcm_bytes,
                &mut encoded_buf,
                &state,
                &ring,
            ) {
                return;
            }
            is_first = false;
            seq = seq.wrapping_add(1);
            ext_seq = ext_seq.wrapping_add(1);
            rtptime = rtptime.wrapping_add(FRAMES_PER_PACKET as u32);
            packet_idx = 1;
            let next_slot = base_slot + packet_dur;
            cursor.set(rtptime, next_slot);
            *last_seq.lock().unwrap_or_else(|e| e.into_inner()) = (seq, rtptime);
            continue;
        }

        // 4. Active streaming state: re-anchor with 0x90 if an OS/Wi-Fi stall exceeded buffer headroom.
        let mut target_slot = base_slot + packet_dur.saturating_mul(packet_idx as u32);
        let now = Instant::now();
        if now > target_slot + STALL_REANCHOR_THRESHOLD {
            base_slot = now + Duration::from_millis(10);
            packet_idx = 0;
            target_slot = base_slot;
            is_first = true;
            last_send_at = None;
            cursor.set(rtptime, base_slot);
            if let Some((ref c_udp, c_addr)) = ctrl_sync_udp {
                send_sync_packet(
                    c_udp,
                    c_addr,
                    true,
                    rtptime,
                    base_slot,
                    latency_samples,
                    ptp_timeline.as_ref(),
                    &ntp_clock,
                );
            }
        }

        // Allow a short grace window beyond target_slot before declaring an underrun so minor
        // thread wakeup jitter never punches 8 ms zero-dropouts into active waveforms.
        let grace_deadline = target_slot + ACTIVE_RECV_GRACE;
        let mut aborted_by_flush = false;
        let got_real = loop {
            let fg = flush_gen.load(Ordering::Acquire);
            if fg != seen_flush_gen || paused.load(Ordering::Acquire) {
                aborted_by_flush = true;
                break None;
            }
            match rx.try_recv() {
                Ok(s) => break Some(s),
                Err(crossbeam_channel::TryRecvError::Disconnected) => return,
                Err(crossbeam_channel::TryRecvError::Empty) => {
                    let t = Instant::now();
                    if t >= grace_deadline {
                        break None;
                    }
                    let wait = (grace_deadline - t).min(Duration::from_millis(2));
                    match rx.recv_timeout(wait) {
                        Ok(s) => break Some(s),
                        Err(crossbeam_channel::RecvTimeoutError::Disconnected) => return,
                        Err(crossbeam_channel::RecvTimeoutError::Timeout) => {}
                    }
                }
            }
        };
        if aborted_by_flush {
            continue;
        }

        let is_real = if let Some(samples) = got_real {
            consecutive_underruns = 0;
            if samples.len() >= SAMPLES_PER_PACKET {
                last_tail = [samples[SAMPLES_PER_PACKET - 2], samples[SAMPLES_PER_PACKET - 1]];
            }
            fill_pcm_le_bytes(&samples, &mut pcm_bytes);
            true
        } else {
            consecutive_underruns = consecutive_underruns.saturating_add(1);
            if consecutive_underruns > IDLE_UNDERRUN_PACKETS {
                // Stream naturally drained -> disarm cleanly and flush trailing silence on receiver.
                is_streaming = false;
                state.streaming_active.store(false, Ordering::Release);
                is_first = true;
                consecutive_underruns = 0;
                last_tail = [0; WIRE_CHANNELS];
                last_send_at = None;
                *last_seq.lock().unwrap_or_else(|e| e.into_inner()) = (seq, rtptime);
                let _ = ctrl_tx.try_send(ControlCmd::Flush { seq, rtptime });
                continue;
            }
            fill_declicked_underrun_bytes(&mut last_tail, &mut pcm_bytes);
            false
        };

        if !transmit_rtp_packet(
            &udp,
            data_addr,
            &mut encoder,
            &input_fmt,
            &cipher,
            ssrc,
            is_first,
            seq,
            ext_seq,
            rtptime,
            target_slot,
            &mut last_send_at,
            is_real,
            &pcm_bytes,
            &mut encoded_buf,
            &state,
            &ring,
        ) {
            return;
        }

        is_first = false;
        seq = seq.wrapping_add(1);
        ext_seq = ext_seq.wrapping_add(1);
        rtptime = rtptime.wrapping_add(FRAMES_PER_PACKET as u32);
        packet_idx = packet_idx.wrapping_add(1);
        let next_slot = base_slot + packet_dur.saturating_mul(packet_idx as u32);
        cursor.set(rtptime, next_slot);
        *last_seq.lock().unwrap_or_else(|e| e.into_inner()) = (seq, rtptime);
    }
}

fn fill_pcm_le_bytes(samples: &[i16], pcm_bytes: &mut [u8]) {
    let n = samples.len().min(SAMPLES_PER_PACKET);
    for (i, &s) in samples[..n].iter().enumerate() {
        let b = s.to_le_bytes();
        pcm_bytes[i * 2] = b[0];
        pcm_bytes[i * 2 + 1] = b[1];
    }
    if n < SAMPLES_PER_PACKET {
        pcm_bytes[n * 2..SAMPLES_PER_PACKET * 2].fill(0);
    }
}

fn fill_declicked_underrun_bytes(last_tail: &mut [i16; WIRE_CHANNELS], pcm_bytes: &mut [u8]) {
    const RAMP_FRAMES: usize = 64;
    let l0 = last_tail[0] as f32;
    let r0 = last_tail[1] as f32;
    pcm_bytes.fill(0);
    if l0 != 0.0 || r0 != 0.0 {
        for f in 0..RAMP_FRAMES.min(FRAMES_PER_PACKET) {
            let gain = 1.0 - ((f + 1) as f32 / RAMP_FRAMES as f32);
            let l = ((l0 * gain).round() as i16).to_le_bytes();
            let r = ((r0 * gain).round() as i16).to_le_bytes();
            let base = f * 4;
            pcm_bytes[base] = l[0];
            pcm_bytes[base + 1] = l[1];
            pcm_bytes[base + 2] = r[0];
            pcm_bytes[base + 3] = r[1];
        }
        *last_tail = [0, 0];
    }
}

#[allow(clippy::too_many_arguments)]
fn transmit_rtp_packet(
    udp: &UdpSocket,
    data_addr: SocketAddr,
    encoder: &mut AlacEncoder,
    input_fmt: &FormatDescription,
    cipher: &ChaCha20Poly1305,
    ssrc: u32,
    is_first: bool,
    seq: u16,
    ext_seq: u64,
    rtptime: u32,
    target_slot: Instant,
    last_send_at: &mut Option<Instant>,
    is_real: bool,
    pcm_bytes: &[u8],
    encoded_buf: &mut [u8],
    state: &Arc<SharedState>,
    ring: &Arc<Mutex<VecDeque<(u16, Vec<u8>)>>>,
) -> bool {
    let alac_len = encoder.encode(input_fmt, pcm_bytes, encoded_buf);
    if alac_len == 0 {
        return true;
    }

    let mut hdr = [0u8; 12];
    hdr[0] = 0x80;
    hdr[1] = if is_first { 0xE0 } else { 0x60 }; // PT=96, M=1 on stream start / post-flush
    hdr[2..4].copy_from_slice(&seq.to_be_bytes());
    hdr[4..8].copy_from_slice(&rtptime.to_be_bytes());
    hdr[8..12].copy_from_slice(&ssrc.to_be_bytes());

    let wire_pkt = match seal_rtp_audio(cipher, &hdr, &encoded_buf[..alac_len], ext_seq) {
        Ok(p) => p,
        Err(e) => {
            *state.last_error.lock().unwrap_or_else(|e| e.into_inner()) = Some(e);
            state.connected.store(false, Ordering::Release);
            return false;
        }
    };

    // Pace packet emission: sleep until target_slot in steady state, or enforce a minimum
    // inter-packet gap when catching up so Wi-Fi AP / receiver UDP buffers never drop microbursts.
    let before_send = Instant::now();
    if target_slot > before_send {
        let wait = target_slot - before_send;
        if wait > Duration::from_micros(600) {
            thread::sleep(wait - Duration::from_micros(300));
        }
    } else if let Some(prev) = *last_send_at {
        let earliest = prev + MIN_CATCHUP_PACKET_GAP;
        if earliest > before_send {
            thread::sleep(earliest - before_send);
        }
    }

    let sent_at = Instant::now();
    *last_send_at = Some(sent_at);

    if let Err(e) = udp.send_to(&wire_pkt, data_addr) {
        *state.last_error.lock().unwrap_or_else(|e| e.into_inner()) =
            Some(format!("RTP send failed: {e}"));
    } else {
        state.packets_sent.fetch_add(1, Ordering::Relaxed);
        if is_real {
            state.audio_packets_sent.fetch_add(1, Ordering::Relaxed);
        } else {
            state.silence_packets_sent.fetch_add(1, Ordering::Relaxed);
        }
    }

    {
        let mut g = ring.lock().unwrap_or_else(|e| e.into_inner());
        if g.len() >= RETRANSMIT_RING_CAP {
            g.pop_front();
        }
        g.push_back((seq, wire_pkt));
    }
    true
}

fn enqueue_nonblocking(
    audio_tx: &Sender<Vec<i16>>,
    remainder: &mut Vec<i16>,
    interleaved_pcm16: &[i16],
) -> Result<usize, String> {
    // Drain any buffered full packets first.
    while remainder.len() >= SAMPLES_PER_PACKET {
        let pkt: Vec<i16> = remainder[..SAMPLES_PER_PACKET].to_vec();
        match audio_tx.try_send(pkt) {
            Ok(()) => {
                remainder.drain(..SAMPLES_PER_PACKET);
            }
            Err(TrySendError::Full(_)) => return Ok(0),
            Err(TrySendError::Disconnected(_)) => {
                return Err("AirPlay audio sender stopped".to_string());
            }
        }
    }

    let frames_in = interleaved_pcm16.len() / WIRE_CHANNELS;
    if frames_in == 0 {
        return Ok(0);
    }

    let cap = audio_tx.capacity().unwrap_or(AUDIO_QUEUE_CAPACITY);
    let free_slots = cap.saturating_sub(audio_tx.len());
    if free_slots == 0 {
        return Ok(0);
    }

    let rem_frames = remainder.len() / WIRE_CHANNELS;
    let max_accept_frames = (free_slots * FRAMES_PER_PACKET)
        .saturating_sub(rem_frames)
        .max(FRAMES_PER_PACKET.saturating_sub(rem_frames));
    let accept_frames = frames_in.min(max_accept_frames);
    if accept_frames == 0 {
        return Ok(0);
    }

    remainder.extend_from_slice(&interleaved_pcm16[..accept_frames * WIRE_CHANNELS]);

    while remainder.len() >= SAMPLES_PER_PACKET {
        let pkt: Vec<i16> = remainder[..SAMPLES_PER_PACKET].to_vec();
        match audio_tx.try_send(pkt) {
            Ok(()) => {
                remainder.drain(..SAMPLES_PER_PACKET);
            }
            Err(TrySendError::Full(_)) => break,
            Err(TrySendError::Disconnected(_)) => {
                return Err("AirPlay audio sender stopped".to_string());
            }
        }
    }
    Ok(accept_frames)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn alac_encoder_encodes_352_stereo_frames() {
        let input_fmt = FormatDescription::pcm::<i16>(WIRE_SAMPLE_RATE as f64, WIRE_CHANNELS as u32);
        let output_fmt = FormatDescription::alac(
            WIRE_SAMPLE_RATE as f64,
            FRAMES_PER_PACKET as u32,
            WIRE_CHANNELS as u32,
        );
        let mut encoder = AlacEncoder::new(&output_fmt);
        let mut pcm = vec![0u8; SAMPLES_PER_PACKET * 2];
        for f in 0..FRAMES_PER_PACKET {
            let v = ((f as f64 * 440.0 * 2.0 * std::f64::consts::PI / 44100.0).sin() * 8000.0) as i16;
            let b = v.to_le_bytes();
            pcm[f * 4] = b[0];
            pcm[f * 4 + 1] = b[1];
            pcm[f * 4 + 2] = b[0];
            pcm[f * 4 + 3] = b[1];
        }
        let mut out = vec![0u8; 8192];
        let n = encoder.encode(&input_fmt, &pcm, &mut out);
        assert!(n > 0 && n < pcm.len(), "expected compressed ALAC size, got {n}");
    }

    #[test]
    fn enqueue_nonblocking_bounds_remainder_and_reports_queued_frames() {
        let (tx, rx) = bounded::<Vec<i16>>(2);
        let mut rem = Vec::new();
        // Provide 4096 stereo frames (> 11 packets) against a 2-packet queue.
        let input = vec![1i16; 4096 * WIRE_CHANNELS];
        let accepted = enqueue_nonblocking(&tx, &mut rem, &input).expect("enqueue succeeds");
        assert_eq!(accepted, 2 * FRAMES_PER_PACKET);
        assert_eq!(tx.len(), 2);
        assert!(
            rem.len() < SAMPLES_PER_PACKET,
            "remainder must stay strictly below one packet, got {} samples",
            rem.len()
        );
        let queued_frames = ((tx.len() * FRAMES_PER_PACKET) + (rem.len() / WIRE_CHANNELS)) as u64;
        assert_eq!(queued_frames, (2 * FRAMES_PER_PACKET) as u64);

        // When queue is full, subsequent call accepts 0 frames cleanly.
        let accepted_full = enqueue_nonblocking(&tx, &mut rem, &input).expect("full returns Ok(0)");
        assert_eq!(accepted_full, 0);

        // Partial input + freeing 1 slot accounts accurately for remainder frames.
        let _ = rx.try_recv();
        let partial = vec![2i16; 200 * WIRE_CHANNELS];
        let a1 = enqueue_nonblocking(&tx, &mut rem, &partial).expect("partial enqueue");
        assert_eq!(a1, 200);
        assert_eq!(tx.len(), 1);
        assert_eq!(rem.len(), 200 * WIRE_CHANNELS);
        let queued_partial = ((tx.len() * FRAMES_PER_PACKET) + (rem.len() / WIRE_CHANNELS)) as u64;
        assert_eq!(queued_partial, (FRAMES_PER_PACKET + 200) as u64);

        let a2 = enqueue_nonblocking(&tx, &mut rem, &input).expect("fills remaining slot");
        assert_eq!(a2, FRAMES_PER_PACKET - 200);
        assert_eq!(tx.len(), 2);
        assert_eq!(rem.len(), 0);
    }

    #[test]
    fn try_pop_rtsp_cseq_drains_binary_plist_body_without_corrupting_next_message() {
        let body1 = b"bplist00\xD1\x01\x02_\x10\x0FupdateMRCommand";
        let msg1 = format!(
            "POST /command RTSP/1.0\r\nCSeq: 7\r\nContent-Type: application/x-apple-binary-plist\r\nContent-Length: {}\r\n\r\n",
            body1.len()
        );
        let msg2 = "POST /command RTSP/1.0\r\nCSeq: 8\r\nContent-Length: 0\r\n\r\n";

        let mut buf = Vec::new();
        buf.extend_from_slice(msg1.as_bytes());
        buf.extend_from_slice(&body1[..5]);
        // Partial body must wait until full Content-Length arrives.
        assert_eq!(try_pop_rtsp_cseq(&mut buf), None);

        buf.extend_from_slice(&body1[5..]);
        buf.extend_from_slice(msg2.as_bytes());
        assert_eq!(try_pop_rtsp_cseq(&mut buf), Some("7".to_string()));
        assert_eq!(try_pop_rtsp_cseq(&mut buf), Some("8".to_string()));
        assert!(buf.is_empty());
    }

    #[test]
    fn declicked_underrun_ramps_tail_smoothly_to_zero_once() {
        let mut tail = [16_000i16, -16_000i16];
        let mut pcm = vec![0u8; SAMPLES_PER_PACKET * 2];
        fill_declicked_underrun_bytes(&mut tail, &mut pcm);
        assert_eq!(tail, [0, 0]);
        let l0 = i16::from_le_bytes([pcm[0], pcm[1]]);
        let r0 = i16::from_le_bytes([pcm[2], pcm[3]]);
        assert!(l0 > 14_000 && l0 < 16_000, "l0={l0}");
        assert!(r0 < -14_000 && r0 > -16_000, "r0={r0}");
        let l_end = i16::from_le_bytes([pcm[63 * 4], pcm[63 * 4 + 1]]);
        let r_end = i16::from_le_bytes([pcm[63 * 4 + 2], pcm[63 * 4 + 3]]);
        assert_eq!(l_end, 0);
        assert_eq!(r_end, 0);
    }

    #[test]
    fn armed_pause_and_flush_state_machine_sends_0x90_sync_and_0xe0_marker_on_resume() {
        let data_rx = UdpSocket::bind("127.0.0.1:0").unwrap();
        data_rx.set_read_timeout(Some(Duration::from_millis(80))).unwrap();
        let data_addr = data_rx.local_addr().unwrap();

        let ctrl_rx = UdpSocket::bind("127.0.0.1:0").unwrap();
        ctrl_rx.set_read_timeout(Some(Duration::from_millis(80))).unwrap();
        let ctrl_addr = ctrl_rx.local_addr().unwrap();

        let sender_udp = UdpSocket::bind("127.0.0.1:0").unwrap();
        let sender_ctrl_udp = UdpSocket::bind("127.0.0.1:0").unwrap();

        let (audio_tx, audio_rx) = bounded::<Vec<i16>>(8);
        let (ctrl_tx, ctrl_cmd_rx) = bounded::<ControlCmd>(16);
        let stop = Arc::new(AtomicBool::new(false));
        let paused = Arc::new(AtomicBool::new(false));
        let flush_gen = Arc::new(AtomicU64::new(0));
        let ntp_packets = Arc::new(AtomicU64::new(3));
        let state = Arc::new(SharedState {
            connected: AtomicBool::new(true),
            streaming_active: AtomicBool::new(false),
            remainder_frames: AtomicU64::new(0),
            packets_sent: AtomicU64::new(0),
            audio_packets_sent: AtomicU64::new(0),
            silence_packets_sent: AtomicU64::new(0),
            retransmits_sent: AtomicU64::new(0),
            ntp_packets,
            last_error: Mutex::new(None),
            timing_protocol: "NTP".to_string(),
        });
        let start_slot = Instant::now();
        let cursor = NextPacketCursor::new(10_000, start_slot);
        let ring = Arc::new(Mutex::new(VecDeque::new()));
        let last_seq = Arc::new(Mutex::new((50u16, 10_000u32)));
        let ntp_clock = Arc::new(NtpClock::new());
        let ssrc = 0x1234_5678u32;

        let stop_bg = Arc::clone(&stop);
        let paused_bg = Arc::clone(&paused);
        let fg_bg = Arc::clone(&flush_gen);
        let st_bg = Arc::clone(&state);
        let cur_bg = Arc::clone(&cursor);
        let ring_bg = Arc::clone(&ring);
        let ls_bg = Arc::clone(&last_seq);
        let th = thread::spawn(move || {
            run_audio_sender(
                sender_udp,
                data_addr,
                Some((sender_ctrl_udp, ctrl_addr)),
                ctrl_tx,
                None,
                ntp_clock,
                11_025,
                [7u8; 32],
                ssrc,
                50,
                10_000,
                start_slot,
                audio_rx,
                stop_bg,
                paused_bg,
                fg_bg,
                st_bg,
                cur_bg,
                ring_bg,
                ls_bg,
            );
        });

        // 1. Armed idle: no silence packets sent before real audio arrives!
        thread::sleep(Duration::from_millis(35));
        assert_eq!(state.packets_sent.load(Ordering::Acquire), 0);

        // 2. Push 2 real packets -> emits 0x90 0xD4 sync anchor + 0xE0 marker on packet #1, 0x60 on packet #2.
        audio_tx.send(vec![1000i16; SAMPLES_PER_PACKET]).unwrap();
        audio_tx.send(vec![1000i16; SAMPLES_PER_PACKET]).unwrap();

        let mut cbuf = [0u8; 64];
        let (cn, _) = ctrl_rx.recv_from(&mut cbuf).expect("initial 0x90 sync");
        assert_eq!(cn, 20);
        assert_eq!(cbuf[0], 0x90);
        assert_eq!(cbuf[1], 0xD4);

        let mut dbuf1 = [0u8; 2048];
        let (dn1, _) = data_rx.recv_from(&mut dbuf1).expect("rtp pkt 1");
        assert!(dn1 > 28);
        assert_eq!(dbuf1[1], 0xE0);
        assert_eq!(u16::from_be_bytes([dbuf1[2], dbuf1[3]]), 50);
        assert_eq!(u32::from_be_bytes([dbuf1[8], dbuf1[9], dbuf1[10], dbuf1[11]]), ssrc);

        let mut dbuf2 = [0u8; 2048];
        let _ = data_rx.recv_from(&mut dbuf2).expect("rtp pkt 2");
        assert_eq!(dbuf2[1], 0x60);
        assert_eq!(u16::from_be_bytes([dbuf2[2], dbuf2[3]]), 51);

        // 3. Pause + enqueue 1 packet while paused -> emits exact next-seq Flush(52, 10704) and holds packet.
        paused.store(true, Ordering::Release);
        let cmd = ctrl_cmd_rx.recv_timeout(Duration::from_millis(120)).expect("pause flush cmd");
        match cmd {
            ControlCmd::Flush { seq, rtptime } => {
                assert_eq!(seq, 52);
                assert_eq!(rtptime, 10_000 + 2 * FRAMES_PER_PACKET as u32);
            }
            _ => panic!("expected ControlCmd::Flush on pause"),
        }
        audio_tx.send(vec![2000i16; SAMPLES_PER_PACKET]).unwrap();
        thread::sleep(Duration::from_millis(30));
        assert_eq!(audio_tx.len(), 1, "paused sender must preserve queued packet");

        // 4. Resume -> emits fresh 0x90 0xD4 sync + 0xE0 marker on preserved packet #52!
        paused.store(false, Ordering::Release);
        let (cn2, _) = ctrl_rx.recv_from(&mut cbuf).expect("resume 0x90 sync");
        assert_eq!(cn2, 20);
        assert_eq!(cbuf[0], 0x90);
        let _ = data_rx.recv_from(&mut dbuf1).expect("resumed rtp pkt 52");
        assert_eq!(dbuf1[1], 0xE0);
        assert_eq!(u16::from_be_bytes([dbuf1[2], dbuf1[3]]), 52);

        stop.store(true, Ordering::Release);
        let _ = th.join();
    }
}

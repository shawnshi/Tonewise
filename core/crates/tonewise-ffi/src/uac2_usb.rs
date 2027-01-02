use std::cell::UnsafeCell;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

/// UAC2 sample-rate control range item (`dMIN`, `dMAX`, `dRES` in Hz).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Uac2SampleRateRange {
    pub min_hz: u32,
    pub max_hz: u32,
    pub res_hz: u32,
}

/// Builds a 4-byte little-endian UAC2 `CS_SAM_FREQ_CONTROL` `CUR` payload.
pub fn build_set_sample_rate_payload(sample_rate_hz: u32) -> [u8; 4] {
    sample_rate_hz.to_le_bytes()
}

/// Parses a UAC2 `CS_SAM_FREQ_CONTROL` `RANGE` response (`wNumSubRanges` + 12-byte triplets).
pub fn parse_sample_rate_ranges(data: &[u8]) -> Vec<Uac2SampleRateRange> {
    if data.len() < 2 {
        return Vec::new();
    }
    let count = u16::from_le_bytes([data[0], data[1]]) as usize;
    let mut out = Vec::with_capacity(count.min(64));
    let mut off = 2usize;
    for _ in 0..count {
        if off + 12 > data.len() {
            break;
        }
        let min_hz = u32::from_le_bytes([data[off], data[off + 1], data[off + 2], data[off + 3]]);
        let max_hz = u32::from_le_bytes([data[off + 4], data[off + 5], data[off + 6], data[off + 7]]);
        let res_hz = u32::from_le_bytes([data[off + 8], data[off + 9], data[off + 10], data[off + 11]]);
        out.push(Uac2SampleRateRange {
            min_hz,
            max_hz,
            res_hz,
        });
        off += 12;
    }
    out
}

/// Lock-free single-producer single-consumer byte ring buffer for real-time UAC2 PCM/DoP streaming.
pub struct SpscByteRing {
    buf: Box<[UnsafeCell<u8>]>,
    cap: usize,
    read_pos: AtomicUsize,
    write_pos: AtomicUsize,
    underruns: AtomicU64,
}

// Safety: SpscByteRing enforces single-producer / single-consumer discipline via AtomicUsize Acquire/Release,
// and stores bytes inside `UnsafeCell<u8>` to avoid immutable aliasing UB under `&self`.
unsafe impl Send for SpscByteRing {}
unsafe impl Sync for SpscByteRing {}

impl SpscByteRing {
    pub fn new(capacity_bytes: usize) -> Self {
        let cap = capacity_bytes.max(1024);
        let mut v = Vec::with_capacity(cap);
        v.resize_with(cap, || UnsafeCell::new(0));
        Self {
            buf: v.into_boxed_slice(),
            cap,
            read_pos: AtomicUsize::new(0),
            write_pos: AtomicUsize::new(0),
            underruns: AtomicU64::new(0),
        }
    }

    #[inline]
    pub fn available_read(&self) -> usize {
        let w = self.write_pos.load(Ordering::Acquire);
        let r = self.read_pos.load(Ordering::Relaxed);
        w.wrapping_sub(r)
    }

    #[inline]
    pub fn available_write(&self) -> usize {
        self.cap.saturating_sub(self.available_read())
    }

    pub fn write(&self, src: &[u8]) -> usize {
        let w = self.write_pos.load(Ordering::Relaxed);
        let r = self.read_pos.load(Ordering::Acquire);
        let used = w.wrapping_sub(r);
        let free = self.cap.saturating_sub(used);
        let n = src.len().min(free);
        if n == 0 {
            return 0;
        }
        let start = w % self.cap;
        let first = n.min(self.cap - start);
        let base_ptr = self.buf.as_ptr() as *mut u8;
        unsafe {
            std::ptr::copy_nonoverlapping(src.as_ptr(), base_ptr.add(start), first);
            if n > first {
                std::ptr::copy_nonoverlapping(src.as_ptr().add(first), base_ptr, n - first);
            }
        }
        self.write_pos.store(w.wrapping_add(n), Ordering::Release);
        n
    }

    pub fn read_or_silence(&self, dst: &mut [u8], frame_bytes: usize) -> usize {
        let r = self.read_pos.load(Ordering::Relaxed);
        let w = self.write_pos.load(Ordering::Acquire);
        let avail = w.wrapping_sub(r);
        let aligned_avail = if frame_bytes > 1 {
            (avail / frame_bytes) * frame_bytes
        } else {
            avail
        };
        let n = dst.len().min(aligned_avail);
        if n > 0 {
            let start = r % self.cap;
            let first = n.min(self.cap - start);
            let base_ptr = self.buf.as_ptr() as *const u8;
            unsafe {
                std::ptr::copy_nonoverlapping(base_ptr.add(start), dst.as_mut_ptr(), first);
                if n > first {
                    std::ptr::copy_nonoverlapping(
                        base_ptr,
                        dst.as_mut_ptr().add(first),
                        n - first,
                    );
                }
            }
            self.read_pos.store(r.wrapping_add(n), Ordering::Release);
        }
        if n < dst.len() {
            dst[n..].fill(0);
            self.underruns.fetch_add(1, Ordering::Relaxed);
        }
        n
    }

    pub fn underruns(&self) -> u64 {
        self.underruns.load(Ordering::Relaxed)
    }

    pub fn clear(&self) {
        let w = self.write_pos.load(Ordering::Acquire);
        self.read_pos.store(w, Ordering::Release);
    }
}

/// 16.16 fixed-point fractional UAC2 isochronous packetizer (8 microframes/ms for USB HS).
pub struct Uac2Packetizer {
    sample_rate_hz: u32,
    channels: usize,
    subslot_bytes: usize,
    max_packet_bytes: usize,
    is_high_speed: bool,
    nominal_ff_16_16: u32,
    current_ff_16_16: u32,
    phase_acc: u32,
}

impl Uac2Packetizer {
    pub fn new(
        sample_rate_hz: u32,
        channels: usize,
        subslot_bytes: usize,
        max_packet_bytes: usize,
        is_high_speed: bool,
    ) -> Self {
        let packets_per_sec = if is_high_speed { 8000.0 } else { 1000.0 };
        let ff = ((sample_rate_hz as f64 / packets_per_sec) * 65536.0).round() as u32;
        Self {
            sample_rate_hz,
            channels: channels.max(1),
            subslot_bytes: subslot_bytes.max(1),
            max_packet_bytes: max_packet_bytes.max(channels.max(1) * subslot_bytes.max(1)),
            is_high_speed,
            nominal_ff_16_16: ff,
            current_ff_16_16: ff,
            phase_acc: 0,
        }
    }

    #[inline]
    pub fn frame_bytes(&self) -> usize {
        self.channels * self.subslot_bytes
    }

    #[inline]
    pub fn is_high_speed(&self) -> bool {
        self.is_high_speed
    }

    #[inline]
    pub fn sample_rate_hz(&self) -> u32 {
        self.sample_rate_hz
    }

    /// Updates asynchronous feedback frequency (16.16 format, clamped within +/-2% of nominal).
    pub fn set_feedback_ff_16_16(&mut self, ff: u32) {
        let min_ff = (self.nominal_ff_16_16 as u64 * 98 / 100) as u32;
        let max_ff = (self.nominal_ff_16_16 as u64 * 102 / 100) as u32;
        self.current_ff_16_16 = ff.clamp(min_ff, max_ff);
    }

    /// Computes exact byte size of the next isochronous packet.
    pub fn next_packet_bytes(&mut self) -> usize {
        let sum = self.phase_acc.wrapping_add(self.current_ff_16_16);
        let frames = (sum >> 16) as usize;
        self.phase_acc = sum & 0xFFFF;
        let fb = self.frame_bytes();
        let bytes = frames.saturating_mul(fb);
        let max_aligned = (self.max_packet_bytes / fb) * fb;
        bytes.min(max_aligned.max(fb))
    }
}

pub struct Uac2Stats {
    pub frames_written: u64,
    pub underruns: u64,
    pub urb_errors: u64,
    pub active: bool,
}

#[cfg(target_os = "android")]
mod android_usbdevfs {
    use super::*;
    use std::ffi::{c_int, c_uint, c_ulong, c_void};
    use std::thread::{self, JoinHandle};

    const USBDEVFS_URB_TYPE_ISO: u8 = 0;
    const USBDEVFS_URB_ISO_ASAP: u32 = 0x02;
    const NUM_URBS: usize = 4;
    const PACKETS_PER_URB: usize = 8;

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct UsbDevFsIsoPacketDesc {
        length: c_uint,
        actual_length: c_uint,
        status: c_uint,
    }

    #[repr(C)]
    struct UsbDevFsUrbHeader {
        urb_type: u8,
        endpoint: u8,
        status: c_int,
        flags: c_uint,
        buffer: *mut c_void,
        buffer_length: c_int,
        actual_length: c_int,
        start_frame: c_int,
        number_of_packets: c_int,
        error_count: c_int,
        signr: c_uint,
        usercontext: *mut c_void,
    }

    #[repr(C)]
    struct UsbDevFsIsoUrb {
        header: UsbDevFsUrbHeader,
        iso_frame_desc: [UsbDevFsIsoPacketDesc; PACKETS_PER_URB],
    }

    const fn ioc(dir: c_ulong, ty: c_ulong, nr: c_ulong, size: c_ulong) -> c_ulong {
        (dir << 30) | (size << 16) | (ty << 8) | nr
    }
    const IOC_READ: c_ulong = 2;
    const IOC_WRITE: c_ulong = 1;
    const USBDEVFS_MAGIC: c_ulong = b'U' as c_ulong;

    const fn usbdevfs_submiturb() -> c_int {
        // Linux uapi/linux/usbdevice_fs.h uses sizeof(struct usbdevfs_urb) excluding flexible array.
        ioc(IOC_READ, USBDEVFS_MAGIC, 10, std::mem::size_of::<UsbDevFsUrbHeader>() as c_ulong) as c_int
    }
    const USBDEVFS_DISCARDURB: c_int = ioc(0, USBDEVFS_MAGIC, 11, 0) as c_int;
    const fn usbdevfs_reapurbndelay() -> c_int {
        ioc(IOC_WRITE, USBDEVFS_MAGIC, 13, std::mem::size_of::<*mut c_void>() as c_ulong) as c_int
    }

    unsafe extern "C" {
        // Android Bionic <sys/ioctl.h> declares request as c_int.
        fn ioctl(fd: c_int, request: c_int, ...) -> c_int;
        fn __errno() -> *mut c_int;
    }

    const ERRNO_EINTR: c_int = 4;
    const ERRNO_EIO: c_int = 5;
    const ERRNO_EBADF: c_int = 9;
    const ERRNO_EAGAIN: c_int = 11;
    const ERRNO_ENODEV: c_int = 19;
    const ERRNO_ESHUTDOWN: c_int = 108;

    #[inline]
    fn last_errno() -> c_int {
        unsafe {
            let p = __errno();
            if p.is_null() { 0 } else { *p }
        }
    }

    pub struct Uac2UsbStream {
        ring: Arc<SpscByteRing>,
        write_guard: Mutex<()>,
        stop: Arc<AtomicBool>,
        running: Arc<AtomicBool>,
        frames_written: Arc<AtomicU64>,
        urb_errors: Arc<AtomicU64>,
        frame_bytes: usize,
        worker: Option<JoinHandle<()>>,
    }

    impl Uac2UsbStream {
        pub fn open(
            fd: c_int,
            endpoint_out: u8,
            sample_rate_hz: u32,
            channels: u32,
            subslot_bytes: u32,
            max_packet_bytes: u32,
            is_high_speed: bool,
        ) -> Result<Self, String> {
            if fd < 0 {
                return Err("invalid usbdevfs file descriptor".to_string());
            }
            let rate = sample_rate_hz.clamp(8_000, 768_000);
            let ch = channels.clamp(1, 8) as usize;
            let sub = subslot_bytes.clamp(1, 4) as usize;
            let frame_bytes = ch.checked_mul(sub).ok_or_else(|| "frame_bytes overflow".to_string())?;
            let min_pkt = frame_bytes.checked_mul(8).ok_or_else(|| "min_pkt overflow".to_string())?;
            let max_pkt = (max_packet_bytes as usize).clamp(min_pkt, 65_536);
            let urb_buf_bytes = max_pkt
                .checked_mul(PACKETS_PER_URB)
                .ok_or_else(|| "URB buffer size overflow".to_string())?;
            if urb_buf_bytes > i32::MAX as usize {
                return Err("URB buffer exceeds i32::MAX".to_string());
            }
            let ring_cap = (rate as usize)
                .checked_mul(frame_bytes)
                .map(|v| v / 2)
                .unwrap_or(192_000)
                .max(frame_bytes.saturating_mul(1024));
            let ring = Arc::new(SpscByteRing::new(ring_cap));
            let stop = Arc::new(AtomicBool::new(false));
            let running = Arc::new(AtomicBool::new(true));
            let frames_written = Arc::new(AtomicU64::new(0));
            let urb_errors = Arc::new(AtomicU64::new(0));

            let ring_t = Arc::clone(&ring);
            let stop_t = Arc::clone(&stop);
            let running_t = Arc::clone(&running);
            let err_t = Arc::clone(&urb_errors);

            let worker = thread::Builder::new()
                .name("tonewise-uac2-rt".to_string())
                .spawn(move || {
                    let mut packetizer =
                        Uac2Packetizer::new(rate, ch, sub, max_pkt, is_high_speed);
                    let mut bufs: Vec<Box<[u8]>> = (0..NUM_URBS)
                        .map(|_| vec![0u8; urb_buf_bytes].into_boxed_slice())
                        .collect();
                    let mut urbs: Vec<Box<UsbDevFsIsoUrb>> = (0..NUM_URBS)
                        .map(|i| {
                            Box::new(UsbDevFsIsoUrb {
                                header: UsbDevFsUrbHeader {
                                    urb_type: USBDEVFS_URB_TYPE_ISO,
                                    endpoint: endpoint_out,
                                    status: 0,
                                    flags: USBDEVFS_URB_ISO_ASAP,
                                    buffer: bufs[i].as_mut_ptr() as *mut c_void,
                                    buffer_length: 0,
                                    actual_length: 0,
                                    start_frame: 0,
                                    number_of_packets: PACKETS_PER_URB as c_int,
                                    error_count: 0,
                                    signr: 0,
                                    usercontext: i as *mut c_void,
                                },
                                iso_frame_desc: [UsbDevFsIsoPacketDesc {
                                    length: 0,
                                    actual_length: 0,
                                    status: 0,
                                }; PACKETS_PER_URB],
                            })
                        })
                        .collect();

                    let submit_one = |idx: usize,
                                      bufs: &mut [Box<[u8]>],
                                      urbs: &mut [Box<UsbDevFsIsoUrb>],
                                      pkt: &mut Uac2Packetizer|
                     -> bool {
                        let mut total = 0usize;
                        for p in 0..PACKETS_PER_URB {
                            let sz = pkt.next_packet_bytes().min(max_pkt);
                            if total.saturating_add(sz) > bufs[idx].len() {
                                return false;
                            }
                            let slice = &mut bufs[idx][total..total + sz];
                            ring_t.read_or_silence(slice, frame_bytes);
                            urbs[idx].iso_frame_desc[p] = UsbDevFsIsoPacketDesc {
                                length: sz as c_uint,
                                actual_length: 0,
                                status: 0,
                            };
                            total += sz;
                        }
                        if total > i32::MAX as usize {
                            return false;
                        }
                        urbs[idx].header.buffer = bufs[idx].as_mut_ptr() as *mut c_void;
                        urbs[idx].header.buffer_length = total as c_int;
                        urbs[idx].header.status = 0;
                        urbs[idx].header.actual_length = 0;
                        let rc = unsafe {
                            ioctl(fd, usbdevfs_submiturb(), &mut *urbs[idx] as *mut UsbDevFsIsoUrb)
                        };
                        rc == 0
                    };

                    let mut in_flight = [false; NUM_URBS];
                    for i in 0..NUM_URBS {
                        if submit_one(i, &mut bufs, &mut urbs, &mut packetizer) {
                            in_flight[i] = true;
                        } else {
                            err_t.fetch_add(1, Ordering::Relaxed);
                            break;
                        }
                    }

                    if in_flight.iter().any(|&v| v) {
                        while !stop_t.load(Ordering::Relaxed) {
                            let mut reaped_ptr: *mut c_void = std::ptr::null_mut();
                            let rc = unsafe {
                                ioctl(fd, usbdevfs_reapurbndelay(), &mut reaped_ptr as *mut *mut c_void)
                            };
                            if rc == 0 && !reaped_ptr.is_null() {
                                let reaped = unsafe { &*(reaped_ptr as *const UsbDevFsUrbHeader) };
                                let idx = reaped.usercontext as usize;
                                if idx < NUM_URBS {
                                    in_flight[idx] = false;
                                    if reaped.status != 0 {
                                        err_t.fetch_add(1, Ordering::Relaxed);
                                        if reaped.status == -ERRNO_ENODEV
                                            || reaped.status == -ERRNO_ESHUTDOWN
                                            || reaped.status == -ERRNO_EIO
                                        {
                                            break;
                                        }
                                    }
                                    if !stop_t.load(Ordering::Relaxed) {
                                        if submit_one(idx, &mut bufs, &mut urbs, &mut packetizer) {
                                            in_flight[idx] = true;
                                        } else {
                                            err_t.fetch_add(1, Ordering::Relaxed);
                                            break;
                                        }
                                    }
                                }
                            } else {
                                let err = last_errno();
                                if err == ERRNO_EAGAIN || err == ERRNO_EINTR {
                                    thread::sleep(std::time::Duration::from_micros(250));
                                } else {
                                    // Fatal USB error (ENODEV / ESHUTDOWN / EIO / EBADF etc.) — exit immediately.
                                    err_t.fetch_add(1, Ordering::Relaxed);
                                    break;
                                }
                            }
                        }
                    }

                    // Discard all in-flight URBs and drain reaps before dropping DMA buffers/URB headers.
                    for i in 0..NUM_URBS {
                        if in_flight[i] {
                            unsafe {
                                ioctl(fd, USBDEVFS_DISCARDURB, &mut *urbs[i] as *mut UsbDevFsIsoUrb);
                            }
                        }
                    }
                    let mut drain_iters = 0usize;
                    while in_flight.iter().any(|&v| v) && drain_iters < 400 {
                        let mut reaped_ptr: *mut c_void = std::ptr::null_mut();
                        let rc = unsafe {
                            ioctl(fd, usbdevfs_reapurbndelay(), &mut reaped_ptr as *mut *mut c_void)
                        };
                        if rc == 0 && !reaped_ptr.is_null() {
                            let reaped = unsafe { &*(reaped_ptr as *const UsbDevFsUrbHeader) };
                            let idx = reaped.usercontext as usize;
                            if idx < NUM_URBS {
                                in_flight[idx] = false;
                            }
                            continue;
                        }
                        let err = last_errno();
                        if err == ERRNO_ENODEV || err == ERRNO_EBADF || err == ERRNO_ESHUTDOWN {
                            // Device node is gone; kernel has already detached URBs.
                            in_flight = [false; NUM_URBS];
                            break;
                        }
                        drain_iters += 1;
                        thread::sleep(std::time::Duration::from_micros(500));
                    }
                    // If any URB is still un-reaped after timeout while fd is alive, leak it rather than trigger kernel UAF.
                    for (i, urb) in urbs.into_iter().enumerate() {
                        let buf = bufs.remove(0);
                        if in_flight[i] {
                            std::mem::forget(urb);
                            std::mem::forget(buf);
                        }
                    }
                    running_t.store(false, Ordering::Release);
                })
                .map_err(|e| format!("failed to spawn UAC2 RT thread: {e}"))?;

            Ok(Self {
                ring,
                write_guard: Mutex::new(()),
                stop,
                running,
                frames_written,
                urb_errors,
                frame_bytes,
                worker: Some(worker),
            })
        }

        pub fn write_pcm(&self, bytes: &[u8]) -> Result<usize, i32> {
            if !self.running.load(Ordering::Acquire) {
                return Err(-2);
            }
            let _guard = self.write_guard.lock().unwrap_or_else(|e| e.into_inner());
            if !self.running.load(Ordering::Acquire) {
                return Err(-2);
            }
            let aligned = (bytes.len() / self.frame_bytes) * self.frame_bytes;
            let n = self.ring.write(&bytes[..aligned]);
            self.frames_written
                .fetch_add((n / self.frame_bytes) as u64, Ordering::Relaxed);
            Ok(n)
        }

        pub fn stats(&self) -> Uac2Stats {
            Uac2Stats {
                frames_written: self.frames_written.load(Ordering::Relaxed),
                underruns: self.ring.underruns(),
                urb_errors: self.urb_errors.load(Ordering::Relaxed),
                active: self.running.load(Ordering::Acquire),
            }
        }

        pub fn close(&mut self) {
            self.stop.store(true, Ordering::Release);
            if let Some(h) = self.worker.take() {
                let _ = h.join();
            }
        }
    }

    impl Drop for Uac2UsbStream {
        fn drop(&mut self) {
            self.close();
        }
    }
}

#[cfg(target_os = "android")]
pub use android_usbdevfs::Uac2UsbStream;

#[cfg(not(target_os = "android"))]
pub struct Uac2UsbStream {
    ring: Arc<SpscByteRing>,
    write_guard: Mutex<()>,
    frames_written: AtomicU64,
    frame_bytes: usize,
    active: AtomicBool,
}

#[cfg(not(target_os = "android"))]
impl Uac2UsbStream {
    pub fn open(
        _fd: i32,
        _endpoint_out: u8,
        sample_rate_hz: u32,
        channels: u32,
        subslot_bytes: u32,
        _max_packet_bytes: u32,
        _is_high_speed: bool,
    ) -> Result<Self, String> {
        let rate = sample_rate_hz.clamp(8_000, 768_000);
        let fb = (channels.clamp(1, 8) * subslot_bytes.clamp(1, 4)) as usize;
        Ok(Self {
            ring: Arc::new(SpscByteRing::new((rate as usize).max(48_000) * fb / 4)),
            write_guard: Mutex::new(()),
            frames_written: AtomicU64::new(0),
            frame_bytes: fb,
            active: AtomicBool::new(false),
        })
    }

    pub fn write_pcm(&self, bytes: &[u8]) -> Result<usize, i32> {
        let _guard = self.write_guard.lock().unwrap_or_else(|e| e.into_inner());
        let aligned = (bytes.len() / self.frame_bytes) * self.frame_bytes;
        let n = self.ring.write(&bytes[..aligned]);
        self.frames_written
            .fetch_add((n / self.frame_bytes) as u64, Ordering::Relaxed);
        Ok(n)
    }

    pub fn stats(&self) -> Uac2Stats {
        Uac2Stats {
            frames_written: self.frames_written.load(Ordering::Relaxed),
            underruns: self.ring.underruns(),
            urb_errors: 0,
            active: self.active.load(Ordering::Relaxed),
        }
    }

    pub fn close(&mut self) {
        self.active.store(false, Ordering::Relaxed);
        self.ring.clear();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn uac2_packetizer_44k1_high_speed_averages_exact_sample_rate() {
        let mut pkt = Uac2Packetizer::new(44_100, 2, 4, 256, true);
        let mut total_bytes = 0usize;
        for _ in 0..8000 {
            total_bytes += pkt.next_packet_bytes();
        }
        let total_frames = total_bytes / (2 * 4);
        assert!(
            total_frames.abs_diff(44_100) <= 1,
            "total_frames={total_frames}"
        );
    }

    #[test]
    fn uac2_spsc_ring_wraps_and_emits_silence_on_underrun() {
        let ring = SpscByteRing::new(1024);
        let src = vec![0x5Au8; 640];
        assert_eq!(ring.write(&src), 640);
        let mut out = vec![0xFFu8; 700];
        let got = ring.read_or_silence(&mut out, 8);
        assert_eq!(got, 640);
        assert!(out[..640].iter().all(|&b| b == 0x5A));
        assert!(out[640..].iter().all(|&b| b == 0));
        assert_eq!(ring.underruns(), 1);
    }

    #[test]
    fn uac2_sample_rate_range_parser_decodes_triplets() {
        let mut data = Vec::new();
        data.extend_from_slice(&2u16.to_le_bytes());
        data.extend_from_slice(&44_100u32.to_le_bytes());
        data.extend_from_slice(&44_100u32.to_le_bytes());
        data.extend_from_slice(&0u32.to_le_bytes());
        data.extend_from_slice(&48_000u32.to_le_bytes());
        data.extend_from_slice(&192_000u32.to_le_bytes());
        data.extend_from_slice(&48_000u32.to_le_bytes());
        let ranges = parse_sample_rate_ranges(&data);
        assert_eq!(ranges.len(), 2);
        assert_eq!(ranges[0].min_hz, 44_100);
        assert_eq!(ranges[1].max_hz, 192_000);
        assert_eq!(build_set_sample_rate_payload(96_000), 96_000u32.to_le_bytes());
    }
}

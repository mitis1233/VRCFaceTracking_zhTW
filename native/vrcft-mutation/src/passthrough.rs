//! Passthrough engine ("直輸模式"): receives OSC/UDP on 127.0.0.1 (and ::1), filters by the eye /
//! face switches, and forwards the bytes to the destination. Everything on the packet path runs
//! on plain OS threads with blocking sockets: no allocation per packet, no GC, no async state
//! machines. C# only starts / stops it, flips the switches and polls the counters.
//!
//! Only `std` is used. Counters and switches are atomics, so the C# side never blocks a packet.

use std::io::ErrorKind;
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, UdpSocket};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use crate::osc_filter::{self, Outcome};

pub const PT_ABI_VERSION: u32 = 1;

/// Largest possible UDP payload fits in 64 KiB.
const RECV_BUFFER: usize = 65535;
/// Workers wake this often to look at the stop flag.
const POLL_TIMEOUT: Duration = Duration::from_millis(100);
/// Give up (and let C# restart the session) after this many receive errors in a row.
const MAX_CONSECUTIVE_ERRORS: u32 = 50;
/// Eye data only counts (and is only forwarded) once it has kept arriving for this long. Some
/// programs send a short burst of eye packets when they connect (usually "eyes closed" defaults)
/// and then nothing; forwarding that burst would leave VRChat holding a closed eye.
const EYE_HOLD_MS: i64 = 1500;
/// A silence longer than this ends an eye data run; the next packet starts a new one.
const EYE_RUN_GAP_MS: i64 = 1000;
/// Windows `WSAEMSGSIZE`: datagram larger than the buffer; harmless for one packet.
const WSAEMSGSIZE: i32 = 10040;

/// Same layout as C# `NativePassthroughStats`. 56 bytes.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct PtStats {
    pub rx: u64,
    pub fwd: u64,
    pub filtered: u64,
    pub send_errors: u64,
    /// Milliseconds since the last packet that carried eye data, `-1` if none yet.
    pub eye_age_ms: i64,
    /// Milliseconds since the last packet that carried face data, `-1` if none yet.
    pub face_age_ms: i64,
    /// 1 when the `[::1]` socket is listening.
    pub ipv6: u32,
    /// 1 when a receive thread died; C# should restart the session.
    pub failed: u32,
}

struct Shared {
    stop: AtomicBool,
    allow_eye: AtomicBool,
    allow_face: AtomicBool,
    rx: AtomicU64,
    fwd: AtomicU64,
    filtered: AtomicU64,
    send_errors: AtomicU64,
    last_eye_ms: AtomicI64,
    last_face_ms: AtomicI64,
    /// Start of the current run of eye data (`-1` = none), see `EYE_HOLD_MS`.
    eye_run_ms: AtomicI64,
    eye_hold_ms: AtomicI64,
    failed: AtomicBool,
    last_error: Mutex<String>,
    epoch: Instant,
    dest: SocketAddr,
    send: UdpSocket,
}

impl Shared {
    fn now_ms(&self) -> i64 {
        i64::try_from(self.epoch.elapsed().as_millis()).unwrap_or(i64::MAX)
    }

    fn set_error(&self, text: String) {
        let mut guard = self
            .last_error
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        *guard = text;
    }

    fn note_eye(&self, now: i64) {
        let last = self.last_eye_ms.load(Ordering::Relaxed);
        if last < 0 || now - last > EYE_RUN_GAP_MS {
            self.eye_run_ms.store(now, Ordering::Relaxed);
        }
        self.last_eye_ms.store(now, Ordering::Relaxed);
    }

    /// True once eye data has been arriving continuously for `eye_hold_ms`.
    fn eye_established(&self) -> bool {
        let run = self.eye_run_ms.load(Ordering::Relaxed);
        let last = self.last_eye_ms.load(Ordering::Relaxed);
        run >= 0 && last >= 0 && last - run >= self.eye_hold_ms.load(Ordering::Relaxed)
    }

    fn age(&self, last: &AtomicI64, now: i64) -> i64 {
        let t = last.load(Ordering::Relaxed);
        if t < 0 { -1 } else { (now - t).max(0) }
    }
}

#[derive(Debug)]
pub enum StartError {
    /// Could not bind the IPv4 receive socket (port in use, ...).
    Bind(String),
    /// Anything else: send socket, timeouts, thread spawn.
    Internal(String),
}

/// A running passthrough session. Dropping it stops and joins the workers.
pub struct Passthrough {
    shared: Arc<Shared>,
    threads: Vec<JoinHandle<()>>,
    ipv6: bool,
}

impl Passthrough {
    pub fn start(
        in_port: u16,
        dest: SocketAddr,
        allow_eye: bool,
        allow_face: bool,
    ) -> Result<Self, StartError> {
        let v4 = UdpSocket::bind(SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), in_port))
            .map_err(|e| StartError::Bind(e.to_string()))?;
        v4.set_read_timeout(Some(POLL_TIMEOUT))
            .map_err(|e| StartError::Internal(e.to_string()))?;

        // Other programs that write "localhost" often resolve to ::1 first. Failing to listen
        // there is not an error: not every machine has IPv6.
        let v6 = UdpSocket::bind(SocketAddr::new(IpAddr::V6(Ipv6Addr::LOCALHOST), in_port))
            .ok()
            .and_then(|s| s.set_read_timeout(Some(POLL_TIMEOUT)).ok().map(|()| s));

        let local: SocketAddr = if dest.is_ipv4() {
            SocketAddr::new(IpAddr::V4(Ipv4Addr::UNSPECIFIED), 0)
        } else {
            SocketAddr::new(IpAddr::V6(Ipv6Addr::UNSPECIFIED), 0)
        };
        let send = UdpSocket::bind(local).map_err(|e| StartError::Internal(e.to_string()))?;

        let shared = Arc::new(Shared {
            stop: AtomicBool::new(false),
            allow_eye: AtomicBool::new(allow_eye),
            allow_face: AtomicBool::new(allow_face),
            rx: AtomicU64::new(0),
            fwd: AtomicU64::new(0),
            filtered: AtomicU64::new(0),
            send_errors: AtomicU64::new(0),
            last_eye_ms: AtomicI64::new(-1),
            last_face_ms: AtomicI64::new(-1),
            eye_run_ms: AtomicI64::new(-1),
            eye_hold_ms: AtomicI64::new(EYE_HOLD_MS),
            failed: AtomicBool::new(false),
            last_error: Mutex::new(String::new()),
            epoch: Instant::now(),
            dest,
            send,
        });

        let ipv6 = v6.is_some();
        let mut session = Passthrough {
            shared: Arc::clone(&shared),
            threads: Vec::new(),
            ipv6,
        };

        let mut sockets = vec![("vrcft-pt-v4", v4)];
        if let Some(s) = v6 {
            sockets.push(("vrcft-pt-v6", s));
        }
        for (name, socket) in sockets {
            let worker_shared = Arc::clone(&shared);
            let handle = thread::Builder::new()
                .name(name.to_string())
                .spawn(move || worker_main(&worker_shared, &socket))
                .map_err(|e| StartError::Internal(e.to_string()))?;
            session.threads.push(handle);
        }
        // On a spawn error above, `session` is dropped and joins the workers already running.
        Ok(session)
    }

    pub fn set_forward(&self, allow_eye: bool, allow_face: bool) {
        self.shared.allow_eye.store(allow_eye, Ordering::Relaxed);
        self.shared.allow_face.store(allow_face, Ordering::Relaxed);
    }

    /// How long eye data must keep arriving before it is forwarded (default 1500 ms; 0 = at once).
    pub fn set_eye_hold_ms(&self, ms: i64) {
        self.shared.eye_hold_ms.store(ms.max(0), Ordering::Relaxed);
    }

    pub fn stats(&self) -> PtStats {
        let s = &self.shared;
        let now = s.now_ms();
        PtStats {
            rx: s.rx.load(Ordering::Relaxed),
            fwd: s.fwd.load(Ordering::Relaxed),
            filtered: s.filtered.load(Ordering::Relaxed),
            send_errors: s.send_errors.load(Ordering::Relaxed),
            // a burst that never became a steady stream does not count as eye input
            eye_age_ms: if s.eye_established() { s.age(&s.last_eye_ms, now) } else { -1 },
            face_age_ms: s.age(&s.last_face_ms, now),
            ipv6: u32::from(self.ipv6),
            failed: u32::from(s.failed.load(Ordering::Relaxed)),
        }
    }

    pub fn last_error(&self) -> String {
        self.shared
            .last_error
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .clone()
    }

    fn stop_and_join(&mut self) {
        self.shared.stop.store(true, Ordering::Relaxed);
        for handle in self.threads.drain(..) {
            let _ = handle.join();
        }
    }
}

impl Drop for Passthrough {
    fn drop(&mut self) {
        self.stop_and_join();
    }
}

fn worker_main(shared: &Arc<Shared>, socket: &UdpSocket) {
    let outcome = catch_unwind(AssertUnwindSafe(|| receive_loop(shared, socket)));
    match outcome {
        Ok(()) => {}
        Err(_) => {
            shared.set_error("receive thread panicked".to_string());
            shared.failed.store(true, Ordering::Relaxed);
        }
    }
}

fn receive_loop(shared: &Shared, socket: &UdpSocket) {
    let mut buf = vec![0u8; RECV_BUFFER];
    let mut out: Vec<u8> = Vec::with_capacity(RECV_BUFFER);
    let mut consecutive_errors = 0u32;

    while !shared.stop.load(Ordering::Relaxed) {
        let n = match socket.recv(&mut buf) {
            Ok(n) => {
                consecutive_errors = 0;
                n
            }
            Err(e) => {
                match e.kind() {
                    // read timeout (stop-flag check), signal, or Windows' ICMP "port unreachable"
                    ErrorKind::WouldBlock
                    | ErrorKind::TimedOut
                    | ErrorKind::Interrupted
                    | ErrorKind::ConnectionReset => continue,
                    _ => {}
                }
                if e.raw_os_error() == Some(WSAEMSGSIZE) {
                    continue;
                }
                consecutive_errors += 1;
                if consecutive_errors >= MAX_CONSECUTIVE_ERRORS {
                    shared.set_error(format!("receive failed: {e}"));
                    shared.failed.store(true, Ordering::Relaxed);
                    return;
                }
                thread::sleep(Duration::from_millis(10));
                continue;
            }
        };

        if n == 0 {
            continue;
        }
        let packet = &buf[..n];
        shared.rx.fetch_add(1, Ordering::Relaxed);

        let (has_eye, has_face) = osc_filter::detect(packet);
        if has_eye || has_face {
            let now = shared.now_ms();
            if has_eye {
                shared.note_eye(now);
            }
            if has_face {
                shared.last_face_ms.store(now, Ordering::Relaxed);
            }
        }

        // read on every packet, so a switch takes effect on the very next one
        let allow_eye = shared.allow_eye.load(Ordering::Relaxed) && shared.eye_established();
        let allow_face = shared.allow_face.load(Ordering::Relaxed);
        let data: &[u8] = match osc_filter::filter(packet, allow_eye, allow_face, &mut out) {
            Outcome::Empty => {
                shared.filtered.fetch_add(1, Ordering::Relaxed);
                continue;
            }
            Outcome::Unchanged => packet,
            Outcome::Changed => &out,
        };

        match shared.send.send_to(data, shared.dest) {
            Ok(_) => {
                shared.fwd.fetch_add(1, Ordering::Relaxed);
            }
            Err(e) => {
                let count = shared.send_errors.fetch_add(1, Ordering::Relaxed) + 1;
                if count == 1 || count == 100 || count == 1000 {
                    shared.set_error(format!("send to {} failed: {e}", shared.dest));
                }
            }
        }
    }
}

// ---- C ABI ---------------------------------------------------------------------------------
//
// status codes written by `vrcft_pt_start`: 0 ok, 1 null pointer, 2 bad destination address,
// 3 could not bind the receive port, 4 internal error (panic, socket, thread).
// Other calls return 0 on success, 1 for a null pointer, 3 if Rust panicked.

const ST_OK: i32 = 0;
const ST_NULL: i32 = 1;
const ST_BAD_DEST: i32 = 2;
const ST_BIND: i32 = 3;
const ST_INTERNAL: i32 = 4;

/// Copies `text` into `msg` as NUL-terminated UTF-8, cut at a character boundary.
///
/// # Safety
/// `msg` must be null or valid for `cap` bytes.
unsafe fn write_message(msg: *mut u8, cap: usize, text: &str) {
    if msg.is_null() || cap == 0 {
        return;
    }
    let mut n = text.len().min(cap - 1);
    while n > 0 && !text.is_char_boundary(n) {
        n -= 1;
    }
    // SAFETY: `msg` is valid for `cap` bytes and `n + 1 <= cap`.
    unsafe {
        std::ptr::copy_nonoverlapping(text.as_ptr(), msg, n);
        *msg.add(n) = 0;
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn vrcft_pt_abi_version() -> u32 {
    PT_ABI_VERSION
}

/// `size_of::<PtStats>()`; C# refuses to use the library if its struct has another size.
#[unsafe(no_mangle)]
pub extern "C" fn vrcft_pt_stats_size() -> u32 {
    std::mem::size_of::<PtStats>() as u32
}

/// Starts a session. Returns null on failure, with the reason in `status` and `msg`.
///
/// # Safety
/// `dest_ip` must be null or valid for `dest_len` bytes (UTF-8 text of an IP address);
/// `status` must be null or valid for one `i32`; `msg` must be null or valid for `msg_cap` bytes.
#[allow(clippy::too_many_arguments)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_pt_start(
    in_port: u16,
    dest_ip: *const u8,
    dest_len: usize,
    out_port: u16,
    allow_eye: u8,
    allow_face: u8,
    status: *mut i32,
    msg: *mut u8,
    msg_cap: usize,
) -> *mut Passthrough {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<Passthrough, (i32, String)> {
        if dest_ip.is_null() {
            return Err((ST_NULL, "destination is null".to_string()));
        }
        // SAFETY: non-null, and the caller promised `dest_len` valid bytes.
        let bytes = unsafe { std::slice::from_raw_parts(dest_ip, dest_len) };
        let text = std::str::from_utf8(bytes)
            .map_err(|_| (ST_BAD_DEST, "destination is not UTF-8".to_string()))?;
        let ip: IpAddr = text
            .trim()
            .parse()
            .map_err(|_| (ST_BAD_DEST, format!("bad destination address: {text}")))?;
        Passthrough::start(
            in_port,
            SocketAddr::new(ip, out_port),
            allow_eye != 0,
            allow_face != 0,
        )
        .map_err(|e| match e {
            StartError::Bind(m) => (ST_BIND, m),
            StartError::Internal(m) => (ST_INTERNAL, m),
        })
    }));

    let (code, text, handle) = match result {
        Ok(Ok(p)) => (ST_OK, String::new(), Box::into_raw(Box::new(p))),
        Ok(Err((c, m))) => (c, m, std::ptr::null_mut()),
        Err(_) => (
            ST_INTERNAL,
            "panic while starting".to_string(),
            std::ptr::null_mut(),
        ),
    };
    if !status.is_null() {
        // SAFETY: non-null, and the caller promised it is valid for one i32.
        unsafe { *status = code };
    }
    // SAFETY: caller contract for `msg` / `msg_cap`.
    unsafe { write_message(msg, msg_cap, &text) };
    handle
}

/// Stops the workers (waits for them, up to about 100 ms) and frees the session.
///
/// # Safety
/// `h` must be null or a pointer from `vrcft_pt_start` that was not freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_pt_stop(h: *mut Passthrough) {
    if h.is_null() {
        return;
    }
    // SAFETY: created by `vrcft_pt_start`, freed once. Drop joins the workers.
    let boxed = unsafe { Box::from_raw(h) };
    let _ = catch_unwind(AssertUnwindSafe(move || drop(boxed)));
}

/// # Safety
/// `h` must be null or a live pointer from `vrcft_pt_start`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_pt_set_forward(h: *mut Passthrough, allow_eye: u8, allow_face: u8) -> i32 {
    // SAFETY: caller contract.
    match unsafe { h.as_ref() } {
        Some(p) => {
            p.set_forward(allow_eye != 0, allow_face != 0);
            0
        }
        None => 1,
    }
}

/// # Safety
/// `h` must be null or a live pointer from `vrcft_pt_start`; `out` null or valid for one `PtStats`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_pt_stats(h: *mut Passthrough, out: *mut PtStats) -> i32 {
    // SAFETY: caller contract.
    let (Some(p), false) = (unsafe { h.as_ref() }, out.is_null()) else {
        return 1;
    };
    match catch_unwind(AssertUnwindSafe(|| p.stats())) {
        Ok(stats) => {
            // SAFETY: non-null, and the caller promised it is valid for one `PtStats`.
            unsafe { out.write(stats) };
            0
        }
        Err(_) => 3,
    }
}

/// Last error text (NUL-terminated UTF-8) of a failed send or a dead worker; empty if none.
///
/// # Safety
/// `h` must be null or a live pointer from `vrcft_pt_start`; `buf` null or valid for `cap` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_pt_last_error(h: *mut Passthrough, buf: *mut u8, cap: usize) -> i32 {
    // SAFETY: caller contract.
    let Some(p) = (unsafe { h.as_ref() }) else {
        return 1;
    };
    match catch_unwind(AssertUnwindSafe(|| p.last_error())) {
        Ok(text) => {
            // SAFETY: caller contract for `buf` / `cap`.
            unsafe { write_message(buf, cap, &text) };
            0
        }
        Err(_) => 3,
    }
}

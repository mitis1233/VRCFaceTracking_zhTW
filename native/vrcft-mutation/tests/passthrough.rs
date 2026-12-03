//! Passthrough tests: the OSC filter replayed against tests/data/osc_filter_golden.txt
//! (tools/gen_osc_golden.py), and the whole engine over real loopback UDP sockets.

use std::fs;
use std::net::{IpAddr, Ipv4Addr, SocketAddr, UdpSocket};
use std::time::{Duration, Instant};

use vrcft_mutation::osc_filter::{self, Outcome};
use vrcft_mutation::passthrough::*;

fn unhex(s: &str) -> Vec<u8> {
    if s == "-" {
        return Vec::new();
    }
    (0..s.len() / 2)
        .map(|i| u8::from_str_radix(&s[2 * i..2 * i + 2], 16).unwrap())
        .collect()
}

#[test]
fn osc_filter_matches_golden() {
    let path = concat!(env!("CARGO_MANIFEST_DIR"), "/tests/data/osc_filter_golden.txt");
    let text = fs::read_to_string(path).unwrap();
    let mut out = Vec::new();
    let mut count = 0usize;
    for line in text.lines() {
        let f: Vec<&str> = line.split(' ').collect();
        assert_eq!(f.len(), 7, "bad line {line}");
        let (allow_eye, allow_face) = (f[0] == "1", f[1] == "1");
        let (has_eye, has_face) = (f[2] == "1", f[3] == "1");
        let input = unhex(f[5]);
        let expected = unhex(f[6]);

        assert_eq!(osc_filter::detect(&input), (has_eye, has_face), "detect: {line}");
        let result = osc_filter::filter(&input, allow_eye, allow_face, &mut out);
        match f[4] {
            "E" => assert_eq!(result, Outcome::Empty, "{line}"),
            "U" => assert_eq!(result, Outcome::Unchanged, "{line}"),
            "C" => {
                assert_eq!(result, Outcome::Changed, "{line}");
                assert_eq!(out, expected, "{line}");
            }
            other => panic!("unknown kind {other}"),
        }
        count += 1;
    }
    assert!(count > 10_000, "golden file is too small: {count}");
}

fn msg(addr: &str) -> Vec<u8> {
    let mut v = addr.as_bytes().to_vec();
    v.push(0);
    while v.len() % 4 != 0 {
        v.push(0);
    }
    v.extend_from_slice(b",f\0\0");
    v.extend_from_slice(&0.25f32.to_be_bytes());
    v
}

fn free_port() -> u16 {
    UdpSocket::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port()
}

fn loopback(port: u16) -> SocketAddr {
    SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), port)
}

fn recv_within(sock: &UdpSocket, ms: u64) -> Option<Vec<u8>> {
    sock.set_read_timeout(Some(Duration::from_millis(ms))).unwrap();
    let mut buf = vec![0u8; 65535];
    sock.recv(&mut buf).ok().map(|n| buf[..n].to_vec())
}

fn wait_for(pt: &Passthrough, ok: impl Fn(&PtStats) -> bool) -> PtStats {
    let deadline = Instant::now() + Duration::from_secs(3);
    loop {
        let s = pt.stats();
        if ok(&s) || Instant::now() > deadline {
            return s;
        }
        std::thread::sleep(Duration::from_millis(5));
    }
}

#[test]
fn forwards_and_filters_over_loopback() {
    let sink = UdpSocket::bind("127.0.0.1:0").unwrap();
    let out_port = sink.local_addr().unwrap().port();
    let in_port = free_port();
    let pt = Passthrough::start(in_port, loopback(out_port), true, true).expect("start");
    pt.set_eye_hold_ms(0);

    let client = UdpSocket::bind("127.0.0.1:0").unwrap();
    let target = loopback(in_port);
    let face = msg("/avatar/parameters/JawOpen");
    let eye = msg("/avatar/parameters/EyeLidLeft");

    client.send_to(&face, target).unwrap();
    assert_eq!(recv_within(&sink, 2000), Some(face.clone()));
    client.send_to(&eye, target).unwrap();
    assert_eq!(recv_within(&sink, 2000), Some(eye.clone()));

    // eye switched off: the eye packet is dropped, the face packet behind it still arrives
    pt.set_forward(false, true);
    client.send_to(&eye, target).unwrap();
    client.send_to(&face, target).unwrap();
    assert_eq!(recv_within(&sink, 2000), Some(face.clone()));

    let s = wait_for(&pt, |s| s.rx >= 4 && s.fwd >= 3);
    assert_eq!((s.rx, s.fwd, s.filtered, s.send_errors, s.failed), (4, 3, 1, 0, 0));
    assert!(s.eye_age_ms >= 0 && s.face_age_ms >= 0);
}

#[test]
fn rebuilds_a_bundle_that_is_partly_filtered() {
    let sink = UdpSocket::bind("127.0.0.1:0").unwrap();
    let out_port = sink.local_addr().unwrap().port();
    let in_port = free_port();
    let pt = Passthrough::start(in_port, loopback(out_port), false, true).expect("start");
    pt.set_eye_hold_ms(0);

    let face = msg("/avatar/parameters/JawOpen");
    let eye = msg("/avatar/parameters/EyeLidLeft");
    let mut header = b"#bundle\0".to_vec();
    header.extend_from_slice(&[0, 0, 0, 0, 0, 0, 0, 1]);
    let wrap = |items: &[&Vec<u8>]| -> Vec<u8> {
        let mut b = header.clone();
        for it in items {
            b.extend_from_slice(&(it.len() as i32).to_be_bytes());
            b.extend_from_slice(it);
        }
        b
    };

    let client = UdpSocket::bind("127.0.0.1:0").unwrap();
    client.send_to(&wrap(&[&eye, &face]), loopback(in_port)).unwrap();
    assert_eq!(recv_within(&sink, 2000), Some(wrap(&[&face])));
    drop(pt);
}

#[test]
fn a_short_eye_burst_is_not_forwarded_but_a_steady_stream_is() {
    let sink = UdpSocket::bind("127.0.0.1:0").unwrap();
    let out_port = sink.local_addr().unwrap().port();
    let in_port = free_port();
    let pt = Passthrough::start(in_port, loopback(out_port), true, true).expect("start");
    let client = UdpSocket::bind("127.0.0.1:0").unwrap();
    let target = loopback(in_port);
    let eye = msg("/avatar/parameters/EyeLidLeft");
    let face = msg("/avatar/parameters/JawOpen");

    // a burst of 6 eye packets, then silence: nothing reaches the sink, eye never counts as input
    for _ in 0..6 {
        client.send_to(&eye, target).unwrap();
    }
    assert_eq!(recv_within(&sink, 400), None);
    let s = wait_for(&pt, |s| s.filtered >= 6);
    assert_eq!((s.rx, s.fwd, s.filtered), (6, 0, 6));
    assert_eq!(s.eye_age_ms, -1);

    // face data is not delayed by the eye hold-off
    client.send_to(&face, target).unwrap();
    assert_eq!(recv_within(&sink, 2000), Some(face));

    // wait out the gap so the next packets start a fresh run, then stream for a while
    std::thread::sleep(Duration::from_millis(1100));
    let start = Instant::now();
    let mut got = None;
    while start.elapsed() < Duration::from_secs(4) && got.is_none() {
        client.send_to(&eye, target).unwrap();
        got = recv_within(&sink, 50);
    }
    assert_eq!(got, Some(eye));
    assert!(start.elapsed() >= Duration::from_millis(1400), "forwarded too early: {:?}", start.elapsed());
    assert!(pt.stats().eye_age_ms >= 0);
}

#[test]
fn second_session_on_the_same_port_fails_to_bind_and_stop_is_prompt() {
    let in_port = free_port();
    let dest = loopback(free_port());
    let first = Passthrough::start(in_port, dest, true, true).expect("start");
    assert!(matches!(
        Passthrough::start(in_port, dest, true, true),
        Err(StartError::Bind(_))
    ));

    let t = Instant::now();
    drop(first);
    assert!(t.elapsed() < Duration::from_secs(2), "stop took {:?}", t.elapsed());

    // the port is free again right after the session is gone
    let again = Passthrough::start(in_port, dest, true, true).expect("restart");
    drop(again);
}

#[test]
fn sending_to_nobody_does_not_stop_the_engine() {
    let in_port = free_port();
    let pt = Passthrough::start(in_port, loopback(free_port()), true, true).expect("start");
    let client = UdpSocket::bind("127.0.0.1:0").unwrap();
    for _ in 0..50 {
        client.send_to(&msg("/avatar/parameters/JawOpen"), loopback(in_port)).unwrap();
    }
    let s = wait_for(&pt, |s| s.rx >= 50);
    assert_eq!(s.rx, 50);
    assert_eq!(s.failed, 0);
}

#[test]
fn c_abi_roundtrip() {
    assert_eq!(vrcft_pt_abi_version(), PT_ABI_VERSION);
    assert_eq!(vrcft_pt_stats_size(), 48);

    let in_port = free_port();
    let out_port = free_port();
    let dest = b"127.0.0.1";
    let mut status = -1i32;
    let mut message = [0u8; 256];

    // SAFETY: every pointer is valid for the length passed with it.
    let h = unsafe {
        vrcft_pt_start(in_port, dest.as_ptr(), dest.len(), out_port, 1, 1, &mut status, message.as_mut_ptr(), message.len())
    };
    assert_eq!(status, 0);
    assert!(!h.is_null());

    let mut stats = PtStats::default();
    // SAFETY: `h` is live and `stats` is a valid out-parameter.
    unsafe {
        assert_eq!(vrcft_pt_stats(h, &mut stats), 0);
        assert_eq!(vrcft_pt_set_forward(h, 0, 1), 0);
        assert_eq!(vrcft_pt_last_error(h, message.as_mut_ptr(), message.len()), 0);
    }
    assert_eq!(stats.rx, 0);
    assert_eq!((stats.eye_age_ms, stats.face_age_ms), (-1, -1));
    // SAFETY: `h` came from `vrcft_pt_start` and is freed once.
    unsafe { vrcft_pt_stop(h) };

    let bad = b"not-an-ip";
    // SAFETY: as above.
    let h2 = unsafe {
        vrcft_pt_start(in_port, bad.as_ptr(), bad.len(), out_port, 1, 1, &mut status, message.as_mut_ptr(), message.len())
    };
    assert!(h2.is_null());
    assert_eq!(status, 2);

    // SAFETY: null handles are rejected, not dereferenced.
    unsafe {
        assert_eq!(vrcft_pt_stats(std::ptr::null_mut(), &mut stats), 1);
        vrcft_pt_stop(std::ptr::null_mut());
    }
}

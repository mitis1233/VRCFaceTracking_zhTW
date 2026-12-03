//! OSC packet classifier / filter for the passthrough mode, ported from
//! `VRCFaceTracking.Core/OSC/OscPassthroughFilter.cs`.
//!
//! Works on raw bytes only. A kept message is never re-encoded; only when a bundle keeps some of
//! its elements and drops others is a new bundle written (header and timetag copied unchanged).
//! Behaviour matches the C# code on purpose, including how damaged bundles are cut short.

const BUNDLE_HEADER_LEN: usize = 16; // "#bundle\0" (8) + timetag (8)
const MAX_BUNDLE_DEPTH: usize = 8;
const AVATAR_PREFIX: &[u8] = b"/avatar/parameters/";

fn starts_with_ci(hay: &[u8], needle: &[u8]) -> bool {
    hay.len() >= needle.len() && hay[..needle.len()].eq_ignore_ascii_case(needle)
}

fn find_ci(hay: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() {
        return Some(0);
    }
    if hay.len() < needle.len() {
        return None;
    }
    (0..=hay.len() - needle.len()).find(|&i| hay[i..i + needle.len()].eq_ignore_ascii_case(needle))
}

/// True when the OSC address is eye-tracking data; everything else counts as face data.
///
/// Eye: `/tracking/eye*`, or a parameter name containing `pupil`, `gaze`, `blink`, or `eye`
/// (but `eyebrow` is face). Other `/tracking/*` addresses are face.
pub fn is_eye_address(address: &[u8]) -> bool {
    if address.is_empty() {
        return false;
    }
    if starts_with_ci(address, b"/tracking/eye") {
        return true;
    }
    if starts_with_ci(address, b"/tracking/") {
        return false;
    }

    let name = if starts_with_ci(address, AVATAR_PREFIX) {
        &address[AVATAR_PREFIX.len()..]
    } else {
        address
    };

    if find_ci(name, b"pupil").is_some()
        || find_ci(name, b"gaze").is_some()
        || find_ci(name, b"blink").is_some()
    {
        return true;
    }

    // "eye", but not when it is the start of "eyebrow"
    let mut start = 0;
    while start < name.len() {
        let Some(idx) = find_ci(&name[start..], b"eye") else {
            return false;
        };
        let after = start + idx + 3;
        if !starts_with_ci(&name[after..], b"brow") {
            return true;
        }
        start = after;
    }
    false
}

fn is_bundle(span: &[u8]) -> bool {
    span.len() >= 8 && &span[..8] == b"#bundle\0"
}

fn address_of(span: &[u8]) -> &[u8] {
    match span.iter().position(|&b| b == 0) {
        Some(end) => &span[..end],
        None => span,
    }
}

/// Big-endian i32 at `offset`; the caller has checked `offset + 4 <= span.len()`.
fn read_i32(span: &[u8], offset: usize) -> i32 {
    i32::from_be_bytes([
        span[offset],
        span[offset + 1],
        span[offset + 2],
        span[offset + 3],
    ])
}

/// Which kinds of data a packet carries: `(has_eye, has_face)`.
pub fn detect(packet: &[u8]) -> (bool, bool) {
    let mut eye = false;
    let mut face = false;
    detect_into(packet, &mut eye, &mut face, 0);
    (eye, face)
}

fn detect_into(span: &[u8], eye: &mut bool, face: &mut bool, depth: usize) {
    if span.is_empty() || (*eye && *face) {
        return;
    }

    if is_bundle(span) {
        if span.len() < BUNDLE_HEADER_LEN || depth >= MAX_BUNDLE_DEPTH {
            return;
        }
        let mut offset = BUNDLE_HEADER_LEN;
        while offset + 4 <= span.len() {
            let size = read_i32(span, offset);
            offset += 4;
            if size <= 0 || size as usize > span.len() - offset {
                break;
            }
            let size = size as usize;
            detect_into(&span[offset..offset + size], eye, face, depth + 1);
            offset += size;
        }
        return;
    }

    if span[0] != b'/' {
        return;
    }
    if is_eye_address(address_of(span)) {
        *eye = true;
    } else {
        *face = true;
    }
}

/// What `filter` decided for one UDP packet.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Outcome {
    /// Nothing left to forward.
    Empty,
    /// Forward the original packet as it is (nothing is copied).
    Unchanged,
    /// Forward the bytes written to `out`.
    Changed,
}

/// Filters one UDP packet (a message or a bundle) by the eye / face switches.
/// `out` is only meaningful when the result is `Outcome::Changed`.
pub fn filter(packet: &[u8], allow_eye: bool, allow_face: bool, out: &mut Vec<u8>) -> Outcome {
    out.clear();
    if allow_eye && allow_face {
        return Outcome::Unchanged;
    }
    if !allow_eye && !allow_face {
        return Outcome::Empty;
    }
    let result = filter_element(packet, allow_eye, allow_face, 0, out);
    if result != Outcome::Changed {
        out.clear();
    }
    result
}

// Contract of `filter_element` / `filter_bundle`: on `Empty` the length of `out` is what it was on
// entry; on `Unchanged` the original bytes were appended; on `Changed` the new bytes were appended.
fn filter_element(
    span: &[u8],
    allow_eye: bool,
    allow_face: bool,
    depth: usize,
    out: &mut Vec<u8>,
) -> Outcome {
    if span.is_empty() {
        return Outcome::Empty;
    }
    if is_bundle(span) {
        return filter_bundle(span, allow_eye, allow_face, depth, out);
    }
    if span[0] != b'/' {
        return Outcome::Empty; // not an OSC message, cannot be classified
    }
    let allowed = if is_eye_address(address_of(span)) {
        allow_eye
    } else {
        allow_face
    };
    if allowed {
        out.extend_from_slice(span);
        Outcome::Unchanged
    } else {
        Outcome::Empty
    }
}

fn filter_bundle(
    span: &[u8],
    allow_eye: bool,
    allow_face: bool,
    depth: usize,
    out: &mut Vec<u8>,
) -> Outcome {
    if span.len() < BUNDLE_HEADER_LEN || depth >= MAX_BUNDLE_DEPTH {
        return Outcome::Empty;
    }

    let start = out.len();
    out.extend_from_slice(&span[..BUNDLE_HEADER_LEN]);
    let mut kept = 0usize;
    let mut changed = false;
    let mut offset = BUNDLE_HEADER_LEN;

    while offset + 4 <= span.len() {
        let size = read_i32(span, offset);
        offset += 4;
        if size <= 0 || size as usize > span.len() - offset {
            changed = true; // damaged structure: the rest is dropped
            break;
        }
        let size = size as usize;
        let element = &span[offset..offset + size];
        offset += size;

        let len_pos = out.len();
        out.extend_from_slice(&[0u8; 4]);
        match filter_element(element, allow_eye, allow_face, depth + 1, out) {
            Outcome::Empty => {
                out.truncate(len_pos);
                changed = true;
            }
            result => {
                if result == Outcome::Changed {
                    changed = true;
                }
                let written = (out.len() - len_pos - 4) as i32;
                out[len_pos..len_pos + 4].copy_from_slice(&written.to_be_bytes());
                kept += 1;
            }
        }
    }

    if !changed {
        // identical to the input: hand back the original bytes (also keeps any trailing bytes)
        out.truncate(start);
        out.extend_from_slice(span);
        return Outcome::Unchanged;
    }
    if kept == 0 {
        out.truncate(start);
        return Outcome::Empty;
    }
    Outcome::Changed
}

#[cfg(test)]
mod tests {
    use super::*;

    fn msg(addr: &str) -> Vec<u8> {
        let mut v = addr.as_bytes().to_vec();
        v.push(0);
        while v.len() % 4 != 0 {
            v.push(0);
        }
        v.extend_from_slice(b",f\0\0");
        v.extend_from_slice(&0.5f32.to_be_bytes());
        v
    }

    fn bundle(items: &[Vec<u8>]) -> Vec<u8> {
        let mut v = b"#bundle\0".to_vec();
        v.extend_from_slice(&[0, 0, 0, 0, 0, 0, 0, 1]);
        for it in items {
            v.extend_from_slice(&(it.len() as i32).to_be_bytes());
            v.extend_from_slice(it);
        }
        v
    }

    #[test]
    fn classifies_addresses() {
        assert!(is_eye_address(b"/tracking/eye/LeftRightVec"));
        assert!(is_eye_address(b"/TRACKING/EYE"));
        assert!(!is_eye_address(b"/tracking/face/anything_eye"));
        assert!(is_eye_address(b"/avatar/parameters/LeftEyeLid"));
        assert!(is_eye_address(b"/avatar/parameters/PupilDilation"));
        assert!(is_eye_address(b"/avatar/parameters/GazeX"));
        assert!(is_eye_address(b"/avatar/parameters/BlinkLeft"));
        assert!(!is_eye_address(b"/avatar/parameters/EyeBrowRaise"));
        assert!(is_eye_address(b"/avatar/parameters/eyebrow_eye"));
        assert!(!is_eye_address(b"/avatar/parameters/JawOpen"));
        assert!(!is_eye_address(b""));
    }

    #[test]
    fn single_message_follows_switches() {
        let eye = msg("/avatar/parameters/EyeLidLeft");
        let face = msg("/avatar/parameters/JawOpen");
        let mut out = Vec::new();
        assert_eq!(filter(&eye, true, true, &mut out), Outcome::Unchanged);
        assert_eq!(filter(&eye, false, true, &mut out), Outcome::Empty);
        assert_eq!(filter(&eye, true, false, &mut out), Outcome::Unchanged);
        assert_eq!(filter(&face, true, false, &mut out), Outcome::Empty);
        assert_eq!(filter(&face, false, false, &mut out), Outcome::Empty);
        assert_eq!(detect(&eye), (true, false));
        assert_eq!(detect(&face), (false, true));
    }

    #[test]
    fn bundle_is_rebuilt_only_when_something_is_dropped() {
        let eye = msg("/avatar/parameters/EyeLidLeft");
        let face = msg("/avatar/parameters/JawOpen");
        let b = bundle(&[eye.clone(), face.clone()]);
        let mut out = Vec::new();
        assert_eq!(filter(&b, true, true, &mut out), Outcome::Unchanged);
        assert_eq!(filter(&b, false, true, &mut out), Outcome::Changed);
        assert_eq!(out, bundle(std::slice::from_ref(&face)));
        assert_eq!(filter(&b, true, false, &mut out), Outcome::Changed);
        assert_eq!(out, bundle(std::slice::from_ref(&eye)));
        assert_eq!(detect(&b), (true, true));

        let only_face = bundle(&[face.clone(), face]);
        assert_eq!(filter(&only_face, false, true, &mut out), Outcome::Unchanged);
        assert_eq!(filter(&only_face, true, false, &mut out), Outcome::Empty);
    }

    #[test]
    fn nested_bundle_and_damage() {
        let eye = msg("/avatar/parameters/EyeLidLeft");
        let face = msg("/avatar/parameters/JawOpen");
        let inner = bundle(&[eye.clone(), face.clone()]);
        let outer = bundle(&[inner, eye]);
        let mut out = Vec::new();
        assert_eq!(filter(&outer, false, true, &mut out), Outcome::Changed);
        assert_eq!(out, bundle(&[bundle(&[face])]));

        // an element claiming more bytes than the packet has: cut there, keep what came before
        let mut broken = bundle(&[msg("/avatar/parameters/JawOpen")]);
        broken.extend_from_slice(&1000i32.to_be_bytes());
        broken.extend_from_slice(b"xx");
        assert_eq!(filter(&broken, false, true, &mut out), Outcome::Changed);
        assert_eq!(out, bundle(&[msg("/avatar/parameters/JawOpen")]));

        assert_eq!(filter(b"not osc", true, false, &mut out), Outcome::Empty);
        assert_eq!(filter(b"", true, false, &mut out), Outcome::Empty);
    }
}

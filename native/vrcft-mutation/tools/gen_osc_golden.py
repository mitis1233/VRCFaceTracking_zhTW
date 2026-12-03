#!/usr/bin/env python3
"""Generates tests/data/osc_filter_golden.txt for tests/passthrough.rs.

Two independent implementations are compared before anything is written:
  * `ref_*`  : a line-by-line rewrite of VRCFaceTracking.Core/OSC/OscPassthroughFilter.cs
               (list of kept elements, bundle rebuilt at the end);
  * `rust_*` : the algorithm used by src/osc_filter.rs (one output buffer, truncate / patch).
If they ever disagree the script stops, so the golden file only holds cases where the
buffer-based algorithm provably equals the C# one.

Line format:  allow_eye allow_face has_eye has_face kind in_hex out_hex
kind: E = nothing forwarded, U = forward the input as is, C = forward out_hex
"""
import random, struct, sys, pathlib

MAX_DEPTH = 8
HDR = 16

def is_bundle(b): return len(b) >= 8 and b[:8] == b"#bundle\0"

def starts_ci(s, p): return s[:len(p)].lower() == p.lower() and len(s) >= len(p)
def find_ci(s, p): return s.lower().find(p.lower())

def is_eye(a: bytes) -> bool:
    if not a: return False
    if starts_ci(a, b"/tracking/eye"): return True
    if starts_ci(a, b"/tracking/"): return False
    name = a[len(b"/avatar/parameters/"):] if starts_ci(a, b"/avatar/parameters/") else a
    for k in (b"pupil", b"gaze", b"blink"):
        if find_ci(name, k) >= 0: return True
    start = 0
    while start < len(name):
        idx = find_ci(name[start:], b"eye")
        if idx < 0: return False
        after = start + idx + 3
        if not starts_ci(name[after:], b"brow"): return True
        start = after
    return False

def addr_of(b):
    e = b.find(b"\0")
    return b if e < 0 else b[:e]

# ---------------- reference: C# transcription ----------------
def ref_detect(span, st, depth=0):
    if not span or (st[0] and st[1]): return
    if is_bundle(span):
        if len(span) < HDR or depth >= MAX_DEPTH: return
        off = HDR
        while off + 4 <= len(span):
            size = struct.unpack(">i", span[off:off+4])[0]; off += 4
            if size <= 0 or size > len(span) - off: break
            ref_detect(span[off:off+size], st, depth+1); off += size
        return
    if span[0] != ord("/"): return
    if is_eye(addr_of(span)): st[0] = True
    else: st[1] = True

def ref_elem(el, ae, af, depth):
    if not el: return None
    if is_bundle(el): return ref_bundle(el, ae, af, depth)
    if el[0] != ord("/"): return None
    return el if (ae if is_eye(addr_of(el)) else af) else None

def ref_bundle(b, ae, af, depth):
    if len(b) < HDR or depth >= MAX_DEPTH: return None
    kept = []; changed = False; off = HDR
    while off + 4 <= len(b):
        size = struct.unpack(">i", b[off:off+4])[0]; off += 4
        if size <= 0 or size > len(b) - off: changed = True; break
        el = b[off:off+size]; off += size
        f = ref_elem(el, ae, af, depth+1)
        if f is None: changed = True; continue
        if len(f) != len(el): changed = True
        kept.append(f)
    if not changed: return b
    if not kept: return None
    return b[:HDR] + b"".join(struct.pack(">i", len(k)) + k for k in kept)

def ref_filter(p, ae, af):
    if ae and af: return p
    if not ae and not af: return None
    return ref_elem(p, ae, af, 0)

# ---------------- the Rust algorithm ----------------
def rust_elem(span, ae, af, depth, out):
    if not span: return "E"
    if is_bundle(span): return rust_bundle(span, ae, af, depth, out)
    if span[0] != ord("/"): return "E"
    if (ae if is_eye(addr_of(span)) else af):
        out.extend(span); return "U"
    return "E"

def rust_bundle(span, ae, af, depth, out):
    if len(span) < HDR or depth >= MAX_DEPTH: return "E"
    start = len(out); out.extend(span[:HDR]); kept = 0; changed = False; off = HDR
    while off + 4 <= len(span):
        size = struct.unpack(">i", span[off:off+4])[0]; off += 4
        if size <= 0 or size > len(span) - off: changed = True; break
        el = span[off:off+size]; off += size
        lp = len(out); out.extend(b"\0\0\0\0")
        r = rust_elem(el, ae, af, depth+1, out)
        if r == "E":
            del out[lp:]; changed = True
        else:
            if r == "C": changed = True
            out[lp:lp+4] = struct.pack(">i", len(out) - lp - 4); kept += 1
    if not changed:
        del out[start:]; out.extend(span); return "U"
    if kept == 0:
        del out[start:]; return "E"
    return "C"

def rust_filter(p, ae, af):
    out = bytearray()
    if ae and af: return "U", b""
    if not ae and not af: return "E", b""
    r = rust_elem(p, ae, af, 0, out)
    return r, (bytes(out) if r == "C" else b"")

# ---------------- generators ----------------
ADDRS = [
 b"/tracking/eye/LeftRightVec", b"/tracking/eye", b"/TRACKING/EYE/x", b"/tracking/face/eye", b"/tracking/head",
 b"/avatar/parameters/JawOpen", b"/avatar/parameters/EyeLidLeft", b"/avatar/parameters/EyeBrowRaise",
 b"/avatar/parameters/eyebrow_eye", b"/avatar/parameters/PupilDilation", b"/avatar/parameters/GazeX",
 b"/avatar/parameters/BlinkLeft", b"/avatar/parameters/MouthSmile", b"/avatar/parameters/eyeeyebrow",
 b"/avatar/parameters/EYEBROWeyebrow", b"/foo", b"/", b"/avatar/parameters/", b"eye", b"/a/b/c/Eye/d",
]

def pad(b):
    b = b + b"\0"
    while len(b) % 4: b += b"\0"
    return b

def message(r):
    a = r.choice(ADDRS)
    if r.random() < 0.15: a = a + bytes(r.randrange(33, 127) for _ in range(r.randrange(0, 6)))
    body = pad(a) + b",f\0\0" + struct.pack(">f", r.random())
    if r.random() < 0.1: body = a  # no NUL padding at all
    return body

def bundle(r, depth=0):
    n = r.randrange(0, 6)
    items = []
    for _ in range(n):
        if depth < 9 and r.random() < 0.2: items.append(bundle(r, depth+1))
        else: items.append(message(r))
    b = bytearray(b"#bundle\0" + bytes(r.randrange(256) for _ in range(8)))
    for it in items:
        b += struct.pack(">i", len(it)) + it
        if r.random() < 0.03: b += bytes(r.randrange(256) for _ in range(r.randrange(1, 6)))
    if r.random() < 0.08:  # damage
        k = r.choice(["trunc", "badsize", "zero", "neg", "tail"])
        if k == "trunc" and len(b) > 17: b = b[:r.randrange(17, len(b))]
        elif k == "badsize": b += struct.pack(">i", 100000) + b"zz"
        elif k == "zero": b += struct.pack(">i", 0) + b"zzzz"
        elif k == "neg": b += struct.pack(">i", -5) + b"zzzz"
        else: b += b"\1\2\3"
    return bytes(b)

def deep(r, levels):
    inner = message(r)
    for _ in range(levels):
        inner = b"#bundle\0" + bytes(8) + struct.pack(">i", len(inner)) + inner + (struct.pack(">i", len(message(r))) + message(r) if r.random() < .5 else b"")
    return inner

def packets(r, n):
    for _ in range(n):
        k = r.random()
        if k < 0.3: yield message(r)
        elif k < 0.85: yield bundle(r)
        elif k < 0.95: yield deep(r, r.randrange(1, 11))
        else: yield bytes(r.randrange(256) for _ in range(r.randrange(0, 40)))

def main():
    r = random.Random(20260101)
    lines = []
    for p in packets(r, 4000):
        st = [False, False]; ref_detect(p, st)
        for ae in (False, True):
            for af in (False, True):
                ref = ref_filter(p, ae, af)
                kind, out = rust_filter(p, ae, af)
                if ref is None: exp = ("E", b"")
                elif ref is p or ref == p: exp = ("U", b"")
                else: exp = ("C", ref)
                # the Rust algorithm must give what the C# transcription gives
                if (kind, out) != exp:
                    # a changed result equal to the input would be reported U by the C# code
                    sys.exit(f"MISMATCH ae={ae} af={af} in={p.hex()} ref={exp} rust={(kind, out)}")
                lines.append(f"{int(ae)} {int(af)} {int(st[0])} {int(st[1])} {kind} {p.hex() or '-'} {out.hex() or '-'}")
    path = pathlib.Path(__file__).resolve().parent.parent / "tests" / "data" / "osc_filter_golden.txt"
    path.write_text("\n".join(lines) + "\n")
    print(f"wrote {len(lines)} cases -> {path}")

if __name__ == "__main__":
    main()

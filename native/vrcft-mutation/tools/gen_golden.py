#!/usr/bin/env python3
"""Independent float32 oracle for the mutation pipeline, transliterated from the C# sources
(Filter.cs, Calibration.cs, ParameterAdjustment.cs, Correctors.cs) with numpy float32 scalars,
plus a deterministic frame generator. Writes tests/data/golden.txt (bit patterns in hex).

This stands in for rust-anything's `record` step, which needs a .NET runtime to execute the
C# original; none was available when the port was written. Re-record with real C# before trusting it
for release (see README, "Verification")."""
import json, math, pathlib, sys
import numpy as np

np.seterr(all="ignore")
F = np.float32
T = json.load(open("tests/data/tables.json"))
NAMES, SHAPE_MAP, DEFAULTS = T["names"], T["shape_map"], T["defaults"]
MAX = len(NAMES)            # 88
SHAPES_LEN = MAX + 1
IDX = {n: i for i, n in enumerate(NAMES)}
NG = len(T["groups"]) - 6   # 27 shape groups
PI = F(math.pi)

def bits(x): return "%08x" % int(np.array(x, dtype=np.float32).view(np.uint32))
def unbits(h): return np.array(int(h, 16), dtype=np.uint32).view(np.float32)[()]

# ---------------- Frame container --------------------------------------------------------
class Frame:
    """shapes[89], eyes L/R as [gx, gy, pupil, open], head[6]."""
    def __init__(self, v):
        v = [F(x) for x in v]
        self.shapes = v[:SHAPES_LEN]
        self.L = v[SHAPES_LEN:SHAPES_LEN + 4]
        self.R = v[SHAPES_LEN + 4:SHAPES_LEN + 8]
        self.head = v[SHAPES_LEN + 8:SHAPES_LEN + 14]
    def flat(self): return self.shapes + self.L + self.R + self.head
FLAT = SHAPES_LEN + 14

# ---------------- Filter.cs -------------------------------------------------------------
HZ = F(10)
class Euro:
    def __init__(s): s.xp = F(0); s.dxp = F(0)
    @staticmethod
    def alpha(hz, cutoff):
        tau = F(1) / (F(2) * PI * cutoff)          # 1.0f / (2 * PI * cutoff)
        te = F(1) / hz
        return F(1) / (F(1) + tau / te)
    @staticmethod
    def lowpass(prev, x, a): return a * x + (F(1) - a) * prev
    def filter(s, x, p):
        minc, beta, dc = p
        if np.isnan(x): return F(0)
        dx = (x - s.xp) * HZ
        s.dxp = Euro.lowpass(s.dxp, dx, Euro.alpha(HZ, dc)); edx = s.dxp
        cutoff = minc + beta * np.abs(edx)
        s.xp = Euro.lowpass(s.xp, x, Euro.alpha(HZ, cutoff))
        return s.xp

class FilterStage:
    def __init__(s, p): s.p = tuple(F(x) for x in p); s.sh = [Euro() for _ in range(MAX)]; s.e = [Euro() for _ in range(8 + 6)]
    def apply(s, f):
        for i in range(MAX): f.shapes[i] = s.sh[i].filter(f.shapes[i], s.p)
        e = s.e
        f.L[3] = e[0].filter(f.L[3], s.p); f.L[2] = e[1].filter(f.L[2], s.p)
        f.L[0] = e[2].filter(f.L[0], s.p);  f.L[1] = e[3].filter(f.L[1], s.p)
        f.R[3] = e[4].filter(f.R[3], s.p); f.R[2] = e[5].filter(f.R[2], s.p)
        f.R[0] = e[6].filter(f.R[0], s.p);  f.R[1] = e[7].filter(f.R[1], s.p)
        for k in range(6): f.head[k] = e[8 + k].filter(f.head[k], s.p)

# ---------------- Calibration.cs --------------------------------------------------------
POINTS, SDELTA, DT = 64, F(0.15), F(100) / F(1000)
def linq_max(a):
    # .NET 8+: NaN is ordered below all values; only all-NaN returns NaN.
    vals = [x for x in a if not np.isnan(x)]
    if not vals: return a[-1]
    m = vals[0]
    for x in vals:
        if x > m: m = x
    return m

class CalParam:
    def __init__(s, mx=0.0, progress=0.0):
        s.ri = 0; s.fi = 0; s.finished = False; s.data = [F(0)] * POINTS
        s.progress = F(progress); s.cur = F(0); s.max = F(mx)
    def update(s, v, continuous, dT):
        sat = False
        diff = np.abs(v - s.cur)
        if np.isnan(s.cur) or diff >= SDELTA * dT:
            if s.fi < POINTS:
                s.fi += 1; s.progress = F(s.fi) / F(POINTS)
            elif not s.finished:
                s.finished = True; sat = True
            s.data[s.ri] = v
            if (not s.finished) or (s.finished and continuous):
                s.ri = (s.ri + 1) % POINTS
                if F(s.fi) >= F(0.1) * F(POINTS):
                    m = linq_max(s.data)
                    if m > s.max: s.max = m
        factor = SDELTA * dT
        s.cur = np.floor(v / factor) * factor
        return sat
    def calc(s, v, k):
        if np.isnan(v) or s.max == 0: return v
        conf = k * s.progress
        adj = conf * (v / s.max) + (F(1) - conf) * v
        if np.isnan(adj) or np.isinf(adj): return v
        return adj

class CalStage:
    def __init__(s, continuous, blend, init=None):
        s.cont, s.blend = continuous, F(blend)
        s.p = [CalParam(*(init[i] if init else (0.0, 0.0))) for i in range(MAX)]
    def apply(s, f):
        sat = []
        for i in range(MAX):
            if s.p[i].update(f.shapes[i], s.cont, DT): sat.append(i)
            f.shapes[i] = s.p[i].calc(f.shapes[i], s.blend)
        s.last_sat = sat
    def state(s): return [p.max for p in s.p] + [p.progress for p in s.p]

# ---------------- ParameterAdjustment.cs --------------------------------------------------
class AdjStage:
    def __init__(s, ranges): s.r = [(F(a), F(b)) for a, b in ranges]
    @staticmethod
    def rng(v, r): return (v - r[0]) / (r[1] - r[0])
    def apply(s, f):
        for idx, g in SHAPE_MAP: f.shapes[idx] = s.rng(f.shapes[idx], s.r[g])
        for k in range(6): f.head[k] = s.rng(f.head[k], s.r[NG + k])

# ---------------- Correctors.cs -----------------------------------------------------------
def cs_min(a, b):
    if np.isnan(a) or np.isnan(b): return F(np.nan)
    if a == b: return a if np.signbit(a) else b      # Math.Min(-0f, 0f) == -0f
    return a if a < b else b
def cs_clamp(v, lo, hi):
    if v < lo: return F(lo)
    if v > hi: return F(hi)
    return v

class CorrStage:
    def __init__(s, mouth, lip, blend, sym): s.mouth, s.lip, s.b, s.sym = mouth, lip, F(blend), sym
    def bp(s, cur, infl): return cs_clamp(cur * (F(1) - s.b * F(0.5)) + infl * (s.b * F(0.5)), F(0), F(1))
    def pair(s, l, r):
        l = s.bp(l, r); r = s.bp(r, l); return l, r
    def apply(s, f):
        sh = f.shapes; g = lambda n: IDX[n]
        if s.mouth: sh[g("MouthClosed")] = cs_min(sh[g("MouthClosed")], sh[g("JawOpen")])
        if s.lip:
            for a, b in (("LipSuckLowerLeft", "MouthLowerDownLeft"), ("LipSuckLowerRight", "MouthLowerDownRight"),
                         ("LipSuckUpperLeft", "MouthUpperUpLeft"), ("LipSuckUpperRight", "MouthUpperUpRight")):
                sh[g(a)] = sh[g(a)] * (F(1) - sh[g(b)])
        if s.b > 0:
            f.L[3], f.R[3] = s.pair(f.L[3], f.R[3])
            def sp(l, r):
                sh[g(l)], sh[g(r)] = s.pair(sh[g(l)], sh[g(r)])
            sp("EyeWideLeft", "EyeWideRight"); sp("EyeSquintLeft", "EyeSquintRight")
            f.L[2], f.R[2] = s.pair(f.L[2], f.R[2])
            for n in ("BrowPinch", "BrowLowerer", "BrowInnerUp", "BrowOuterUp"): sp(n + "Left", n + "Right")
        if s.sym:
            y = (f.R[1] + f.L[1]) / F(2); f.R[1] = y; f.L[1] = y

# ---------------- Frame generation ---------------------------------------------------------
SPECIAL = [np.nan, np.inf, -np.inf, -0.0, 0.0, 1e-45, 1e-38, 3.4e38, -3.4e38, 0.5, 1.0, 2.0, -1.0, 0.1499999, 0.15, 0.015, 0.0150001]
def gen_frames(rng, n, kind):
    cur = rng.uniform(0, 1, FLAT).astype(np.float32)
    for t in range(n):
        if kind == "walk":
            cur = np.clip(cur + rng.normal(0, 0.05, FLAT), -0.2, 1.2).astype(np.float32)
        elif kind == "jitter":
            cur = (0.5 + rng.normal(0, 0.2, FLAT)).astype(np.float32)
        elif kind == "ramp":
            cur = np.full(FLAT, (t % 120) / 100.0, np.float32) * rng.uniform(0.5, 1.5, FLAT).astype(np.float32)
        elif kind == "uniform":
            cur = rng.uniform(-0.5, 1.5, FLAT).astype(np.float32)
        elif kind == "calstep":   # sparse big moves so Calibration keeps accepting samples
            cur = (rng.randint(0, 40, FLAT) * 0.02 + (t % 3) * 0.2).astype(np.float32)
        if kind == "nanburst":    # consecutive NaN on some channels puts NaN into the calibration window
            cur = (rng.randint(0, 40, FLAT) * 0.02 + (t % 3) * 0.2).astype(np.float32)
            if 20 <= t < 120 or 150 <= t < 160: cur[:10] = np.nan
            if 30 <= t < 40: cur[10:14] = -0.0
        if kind == "negzero":     # exact zeros of both signs and boundary values
            pool = np.array([-0.0, 0.0, 0.3, 1.0, -1.0, 0.5, np.nan], np.float32)
            cur = pool[rng.randint(0, len(pool), FLAT)]
        v = cur.copy()
        if kind not in ("clean", "nanburst", "negzero") and t % 7 == 3:       # inject specials into a few random channels
            for k in rng.randint(0, FLAT, 4): v[k] = np.float32(SPECIAL[rng.randint(0, len(SPECIAL))])
        yield v

# ---------------- Scenario table ----------------------------------------------------------
def scenarios():
    rs = np.random.RandomState
    rrange = lambda r: [(float(r.uniform(-0.3, 0.3)), float(r.uniform(0.5, 1.5))) for _ in range(NG + 6)]
    S = []
    S.append(("filter_default_walk", ["filter"], dict(filter=(1, 0.5, 0.1)), "walk", 1))
    S.append(("filter_default_jitter", ["filter"], dict(filter=(1, 0.5, 0.1)), "jitter", 2))
    S.append(("filter_tuned", ["filter"], dict(filter=(0.37, 1.3, 0.8)), "walk", 3))
    S.append(("filter_degenerate", ["filter"], dict(filter=(0.0, 0.0, 0.0)), "uniform", 4))
    S.append(("filter_negative", ["filter"], dict(filter=(-1.0, -0.5, -0.1)), "uniform", 5))
    S.append(("cal_blend1", ["cal"], dict(cal=(False, 1.0)), "calstep", 6))
    S.append(("cal_blend_half_continuous", ["cal"], dict(cal=(True, 0.5)), "calstep", 7))
    S.append(("cal_walk_noisy", ["cal"], dict(cal=(False, 1.0)), "walk", 8))
    S.append(("cal_ramp_continuous", ["cal"], dict(cal=(True, 1.0)), "ramp", 9))
    S.append(("cal_restored_state", ["cal"], dict(cal=(False, 1.0), cal_init=True), "calstep", 10))
    S.append(("adjust_default", ["adjust"], dict(adjust="default"), "uniform", 11))
    S.append(("adjust_random_ranges", ["adjust"], dict(adjust=rrange(rs(12))), "uniform", 12))
    S.append(("adjust_degenerate", ["adjust"], dict(adjust=[(0.5, 0.5)] * (NG + 6)), "uniform", 13))
    for i, (m, l, b, sy) in enumerate([(1, 1, 0.0, 0), (1, 1, 0.3, 1), (0, 0, 1.0, 0), (1, 0, 0.7, 1), (0, 1, 1.5, 0)]):
        S.append((f"correctors_{i}", ["corr"], dict(corr=(m, l, b, sy)), "uniform", 20 + i))
    S.append(("cal_nan_burst", ["cal"], dict(cal=(False, 1.0)), "nanburst", 40))
    S.append(("cal_nan_burst_continuous", ["cal"], dict(cal=(True, 1.0)), "nanburst", 41))
    S.append(("correctors_negzero", ["corr"], dict(corr=(1, 1, 0.6, 1)), "negzero", 42))
    S.append(("correctors_negzero_noblend", ["corr"], dict(corr=(1, 1, 0.0, 0)), "negzero", 43))
    S.append(("filter_negzero", ["filter"], dict(filter=(1, 0.5, 0.1)), "negzero", 44))
    S.append(("adjust_negzero", ["adjust"], dict(adjust="default"), "negzero", 45))
    S.append(("pipeline_full", ["cal", "adjust", "filter", "corr"],
              dict(cal=(False, 1.0), adjust=rrange(rs(31)), filter=(1, 0.5, 0.1), corr=(1, 1, 0.4, 1)), "walk", 31))
    S.append(("pipeline_full_continuous", ["cal", "adjust", "corr", "filter"],
              dict(cal=(True, 0.8), adjust="default", filter=(2, 0.1, 0.5), corr=(1, 1, 1.0, 0)), "calstep", 32))
    return S

def main():
    N = 240
    out = open("tests/data/golden.txt", "w")
    for name, stages, cfg, kind, seed in scenarios():
        rng = np.random.RandomState(seed)
        cal_init = None
        if cfg.get("cal_init"):
            r2 = np.random.RandomState(99)
            cal_init = [(float(np.float32(r2.uniform(0, 1.2))), float(np.float32(r2.uniform(0, 1)))) for _ in range(MAX)]
        st = {}
        if "filter" in cfg: st["filter"] = FilterStage(cfg["filter"])
        if "cal" in cfg: st["cal"] = CalStage(cfg["cal"][0], cfg["cal"][1], cal_init)
        if "adjust" in cfg:
            a = cfg["adjust"]; st["adjust"] = AdjStage(DEFAULTS if a == "default" else a)
        if "corr" in cfg: st["corr"] = CorrStage(*cfg["corr"])
        out.write(f"S {name}\nO {' '.join(stages)}\n")
        if "filter" in cfg: out.write("CF " + " ".join(bits(x) for x in cfg["filter"]) + "\n")
        if "cal" in cfg: out.write(f"CC {int(cfg['cal'][0])} {bits(cfg['cal'][1])}\n")
        if cal_init: out.write("CI " + " ".join(bits(m) for m, _ in cal_init) + " " + " ".join(bits(p) for _, p in cal_init) + "\n")
        if "adjust" in cfg: out.write("CA " + " ".join(bits(x) for r in st["adjust"].r for x in r) + "\n")
        if "corr" in cfg:
            m, l, b, sy = cfg["corr"]; out.write(f"CR {m} {l} {bits(b)} {sy}\n")
        for v in gen_frames(rng, N, kind):
            f = Frame(v)
            out.write("I " + " ".join(bits(x) for x in f.flat()) + "\n")
            sat = []
            for s in stages:
                st[s].apply(f)
                if s == "cal": sat = st[s].last_sat
            out.write("X " + " ".join(bits(x) for x in f.flat()) + "\n")
            if "cal" in st:
                out.write("K " + (",".join(map(str, sat)) or "-") + " " + " ".join(bits(x) for x in st["cal"].state()) + "\n")
        out.write("E\n")
    print("ok")
main()

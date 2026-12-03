//! Replays tests/data/golden.txt (recorded by tools/gen_golden.py) through the Rust library
//! and through the C ABI, and compares every output float bit for bit (any NaN equals any NaN).

use std::fs;
use vrcft_mutation::adjust::{self, AdjustConfig};
use vrcft_mutation::calibration::Calibration;
use vrcft_mutation::correctors::{self, CorrectorsConfig};
use vrcft_mutation::ffi::*;
use vrcft_mutation::filter::{EuroBank, FilterParams};
use vrcft_mutation::{Eye, Head, SHAPE_COUNT, SHAPES_LEN};

const FLAT: usize = SHAPES_LEN + 14;

fn f(h: &str) -> f32 {
    f32::from_bits(u32::from_str_radix(h, 16).unwrap())
}
fn floats<'a>(it: impl Iterator<Item = &'a str>) -> Vec<f32> {
    it.map(f).collect()
}
fn same(a: f32, b: f32) -> bool {
    a.to_bits() == b.to_bits() || (a.is_nan() && b.is_nan())
}

struct Frame {
    shapes: [f32; SHAPES_LEN],
    l: Eye,
    r: Eye,
    head: Head,
}
impl Frame {
    fn from(v: &[f32]) -> Self {
        assert_eq!(v.len(), FLAT);
        let mut shapes = [0.0; SHAPES_LEN];
        shapes.copy_from_slice(&v[..SHAPES_LEN]);
        let e = |o: usize| Eye {
            gaze_x: v[o],
            gaze_y: v[o + 1],
            pupil_mm: v[o + 2],
            openness: v[o + 3],
        };
        let h = SHAPES_LEN + 8;
        Frame {
            shapes,
            l: e(SHAPES_LEN),
            r: e(SHAPES_LEN + 4),
            head: Head {
                yaw: v[h],
                pitch: v[h + 1],
                roll: v[h + 2],
                pos_x: v[h + 3],
                pos_y: v[h + 4],
                pos_z: v[h + 5],
            },
        }
    }
    fn flat(&self) -> Vec<f32> {
        let mut v = self.shapes.to_vec();
        for e in [&self.l, &self.r] {
            v.extend([e.gaze_x, e.gaze_y, e.pupil_mm, e.openness]);
        }
        let h = &self.head;
        v.extend([h.yaw, h.pitch, h.roll, h.pos_x, h.pos_y, h.pos_z]);
        v
    }
}

type GoldenFrame = (Vec<f32>, Vec<f32>, Option<(Vec<usize>, Vec<f32>)>);

#[derive(Default)]
struct Scenario {
    name: String,
    order: Vec<String>,
    cf: Option<FilterParams>,
    cc: Option<(bool, f32)>,
    ci: Option<(Vec<f32>, Vec<f32>)>,
    ca: Option<AdjustConfig>,
    cr: Option<CorrectorsConfig>,
    frames: Vec<GoldenFrame>,
}

fn parse() -> Vec<Scenario> {
    let text = fs::read_to_string(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests/data/golden.txt"
    ))
    .unwrap();
    let mut out = vec![];
    let mut s = Scenario::default();
    let (mut input, mut expect) = (vec![], vec![]);
    for line in text.lines() {
        let mut t = line.split(' ');
        match t.next().unwrap() {
            "S" => {
                s = Scenario {
                    name: t.next().unwrap().into(),
                    ..Default::default()
                }
            }
            "O" => s.order = t.map(String::from).collect(),
            "CF" => {
                let v = floats(t);
                s.cf = Some(FilterParams {
                    min_cutoff: v[0],
                    beta: v[1],
                    d_cutoff: v[2],
                });
            }
            "CC" => s.cc = Some((t.next().unwrap() == "1", f(t.next().unwrap()))),
            "CI" => {
                let v = floats(t);
                s.ci = Some((v[..SHAPE_COUNT].to_vec(), v[SHAPE_COUNT..].to_vec()));
            }
            "CA" => {
                let v = floats(t);
                let mut c = AdjustConfig::default();
                for (i, r) in c.ranges.iter_mut().enumerate() {
                    *r = [v[2 * i], v[2 * i + 1]];
                }
                s.ca = Some(c);
            }
            "CR" => {
                let a: Vec<&str> = t.collect();
                s.cr = Some(CorrectorsConfig {
                    mouth_closed_fix: a[0].parse().unwrap(),
                    lip_suck_fix: a[1].parse().unwrap(),
                    eye_look_symmetrize: a[3].parse().unwrap(),
                    _pad: 0,
                    eye_lid_blend: f(a[2]),
                });
            }
            "I" => input = floats(t),
            "X" => expect = floats(t),
            "K" => {
                let sat = t.next().unwrap();
                let sat: Vec<usize> = if sat == "-" {
                    vec![]
                } else {
                    sat.split(',').map(|x| x.parse().unwrap()).collect()
                };
                s.frames
                    .push((input.clone(), expect.clone(), Some((sat, floats(t)))));
            }
            "E" => out.push(std::mem::take(&mut s)),
            _ => unreachable!(),
        }
        // frames without a K line (no calibration stage)
        if line.starts_with('X') && !s.order.iter().any(|o| o == "cal") {
            s.frames.push((input.clone(), expect.clone(), None));
        }
    }
    out
}

fn check(name: &str, via: &str, t: usize, got: &[f32], want: &[f32]) {
    for i in 0..want.len() {
        assert!(
            same(got[i], want[i]),
            "{name} [{via}] frame {t} channel {i}: got {:#010x} ({}) want {:#010x} ({})",
            got[i].to_bits(),
            got[i],
            want[i].to_bits(),
            want[i]
        );
    }
}

#[test]
fn library_matches_golden() {
    let all = parse();
    assert!(all.len() >= 26);
    let mut frames = 0;
    for s in &all {
        let mut bank = EuroBank::default();
        let mut cal = Calibration::default();
        if let Some((m, p)) = &s.ci {
            cal.set_state(m, p);
        }
        for (t, (input, want, k)) in s.frames.iter().enumerate() {
            let mut fr = Frame::from(input);
            let mut sat = vec![0u8; SHAPE_COUNT];
            for stage in &s.order {
                match stage.as_str() {
                    "filter" => bank.process(
                        &s.cf.unwrap(),
                        &mut fr.shapes,
                        &mut fr.l,
                        &mut fr.r,
                        &mut fr.head,
                    ),
                    "cal" => {
                        let (c, b) = s.cc.unwrap();
                        cal.process(c, b, &mut fr.shapes, Some(&mut sat));
                    }
                    "adjust" => {
                        adjust::process(s.ca.as_ref().unwrap(), &mut fr.shapes, &mut fr.head)
                    }
                    "corr" => correctors::process(
                        s.cr.as_ref().unwrap(),
                        &mut fr.shapes,
                        &mut fr.l,
                        &mut fr.r,
                    ),
                    _ => unreachable!(),
                }
            }
            check(&s.name, "lib", t, &fr.flat(), want);
            if let Some((wsat, wstate)) = k {
                let got_sat: Vec<usize> = (0..SHAPE_COUNT).filter(|&i| sat[i] == 1).collect();
                assert_eq!(&got_sat, wsat, "{} frame {t}: saturation events", s.name);
                let (mut m, mut p) = (vec![0.0; SHAPE_COUNT], vec![0.0; SHAPE_COUNT]);
                cal.get_state(&mut m, &mut p);
                m.extend(p);
                check(&s.name, "lib-state", t, &m, wstate);
            }
            frames += 1;
        }
    }
    println!("{} scenarios, {frames} frames bit-identical", all.len());
}

#[test]
fn c_abi_matches_golden() {
    for s in &parse() {
        // SAFETY: every pointer below is a live local of the exact type and length the ABI documents.
        unsafe {
            let fh = vrcft_filter_new();
            let ch = vrcft_calibration_new();
            if let Some((m, p)) = &s.ci {
                let (mut m, mut p) = (m.clone(), p.clone());
                assert_eq!(
                    vrcft_calibration_set_state(ch, m.as_mut_ptr(), p.as_mut_ptr(), SHAPE_COUNT),
                    0
                );
            }
            for (t, (input, want, k)) in s.frames.iter().enumerate() {
                let mut fr = Frame::from(input);
                let mut sat = vec![0u8; SHAPE_COUNT];
                for stage in &s.order {
                    let n = SHAPES_LEN;
                    let rc = match stage.as_str() {
                        "filter" => {
                            let p = s.cf.unwrap();
                            vrcft_filter_process(
                                fh,
                                p.min_cutoff,
                                p.beta,
                                p.d_cutoff,
                                fr.shapes.as_mut_ptr(),
                                n,
                                &mut fr.l,
                                &mut fr.r,
                                &mut fr.head,
                            )
                        }
                        "cal" => {
                            let (c, b) = s.cc.unwrap();
                            vrcft_calibration_process(
                                ch,
                                c as u8,
                                b,
                                fr.shapes.as_mut_ptr(),
                                n,
                                sat.as_mut_ptr(),
                            )
                        }
                        "adjust" => vrcft_adjust_process(
                            s.ca.as_ref().unwrap(),
                            fr.shapes.as_mut_ptr(),
                            n,
                            &mut fr.head,
                        ),
                        "corr" => vrcft_correctors_process(
                            s.cr.as_ref().unwrap(),
                            fr.shapes.as_mut_ptr(),
                            n,
                            &mut fr.l,
                            &mut fr.r,
                        ),
                        _ => unreachable!(),
                    };
                    assert_eq!(rc, 0);
                }
                check(&s.name, "ffi", t, &fr.flat(), want);
                if let Some((wsat, wstate)) = k {
                    let got_sat: Vec<usize> = (0..SHAPE_COUNT).filter(|&i| sat[i] == 1).collect();
                    assert_eq!(&got_sat, wsat);
                    let (mut m, mut p) = (vec![0.0f32; SHAPE_COUNT], vec![0.0f32; SHAPE_COUNT]);
                    assert_eq!(
                        vrcft_calibration_get_state(
                            ch,
                            m.as_mut_ptr(),
                            p.as_mut_ptr(),
                            SHAPE_COUNT
                        ),
                        0
                    );
                    m.extend(p);
                    check(&s.name, "ffi-state", t, &m, wstate);
                }
            }
            vrcft_filter_free(fh);
            vrcft_calibration_free(ch);
        }
    }
}

#[test]
fn ffi_rejects_bad_arguments() {
    // SAFETY: null and short-length arguments are exactly what is being tested; nothing is dereferenced.
    unsafe {
        let mut shapes = [0.0f32; SHAPES_LEN];
        let (mut l, mut r, mut h) = (Eye::default(), Eye::default(), Head::default());
        let fh = vrcft_filter_new();
        assert_eq!(
            vrcft_filter_process(
                std::ptr::null_mut(),
                1.0,
                0.5,
                0.1,
                shapes.as_mut_ptr(),
                SHAPES_LEN,
                &mut l,
                &mut r,
                &mut h
            ),
            1
        );
        assert_eq!(
            vrcft_filter_process(
                fh,
                1.0,
                0.5,
                0.1,
                std::ptr::null_mut(),
                SHAPES_LEN,
                &mut l,
                &mut r,
                &mut h
            ),
            1
        );
        assert_eq!(
            vrcft_filter_process(
                fh,
                1.0,
                0.5,
                0.1,
                shapes.as_mut_ptr(),
                SHAPES_LEN - 1,
                &mut l,
                &mut r,
                &mut h
            ),
            2
        );
        assert_eq!(
            vrcft_filter_process(
                fh,
                1.0,
                0.5,
                0.1,
                shapes.as_mut_ptr(),
                SHAPES_LEN,
                std::ptr::null_mut(),
                &mut r,
                &mut h
            ),
            1
        );
        vrcft_filter_free(fh);
        vrcft_filter_free(std::ptr::null_mut());
        assert_eq!(vrcft_abi_version(), 1);
        assert_eq!(vrcft_shape_count() as usize, SHAPE_COUNT);
        assert_eq!(vrcft_adjust_config_len() as usize, (27 + 6) * 2);
    }
}

//! `cargo run --release --example bench`: ns per frame of the whole Rust pipeline through the C ABI.
use std::hint::black_box;
use std::time::Instant;
use vrcft_mutation::adjust::AdjustConfig;
use vrcft_mutation::correctors::CorrectorsConfig;
use vrcft_mutation::ffi::*;
use vrcft_mutation::{Eye, Head, SHAPES_LEN};

fn main() {
    const FRAMES: usize = 2_000_000;
    let (adj, corr) = (
        AdjustConfig::default(),
        CorrectorsConfig {
            eye_lid_blend: 0.3,
            ..Default::default()
        },
    );
    let mut shapes = [0.0f32; SHAPES_LEN];
    let (mut l, mut r, mut h) = (Eye::default(), Eye::default(), Head::default());
    let mut x = 0x2545F491u32;
    // SAFETY: all pointers are live locals with the documented lengths.
    unsafe {
        let (fh, ch) = (vrcft_filter_new(), vrcft_calibration_new());
        let t = Instant::now();
        for _ in 0..FRAMES {
            for s in shapes.iter_mut() {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                *s = (x >> 8) as f32 / 16777216.0;
            }
            assert_eq!(
                vrcft_calibration_process(
                    ch,
                    0,
                    1.0,
                    shapes.as_mut_ptr(),
                    SHAPES_LEN,
                    std::ptr::null_mut()
                ),
                0
            );
            assert_eq!(
                vrcft_adjust_process(&adj, shapes.as_mut_ptr(), SHAPES_LEN, &mut h),
                0
            );
            assert_eq!(
                vrcft_filter_process(
                    fh,
                    1.0,
                    0.5,
                    0.1,
                    shapes.as_mut_ptr(),
                    SHAPES_LEN,
                    &mut l,
                    &mut r,
                    &mut h
                ),
                0
            );
            assert_eq!(
                vrcft_correctors_process(&corr, shapes.as_mut_ptr(), SHAPES_LEN, &mut l, &mut r),
                0
            );
            black_box(&shapes);
        }
        let el = t.elapsed();
        println!(
            "full pipeline (incl. RNG fill of 89 floats): {:.0} ns/frame, {:.1} M frames/s",
            el.as_nanos() as f64 / FRAMES as f64,
            FRAMES as f64 / el.as_secs_f64() / 1e6
        );
        vrcft_filter_free(fh);
        vrcft_calibration_free(ch);
    }
}

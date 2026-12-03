//! Per-frame mutation pipeline of VRCFaceTracking, ported from
//! `VRCFaceTracking.Core/Params/Data/Mutation/*.cs`.
//!
//! Every function keeps the C# behaviour bit for bit: single precision (`f32`) with the same
//! operation order, no fused multiply-add, and the .NET rules for `Math.Min`, `Math.Clamp`
//! and `Enumerable.Max` on NaN. Known bugs of the original are kept on purpose.

pub mod adjust;
pub mod calibration;
pub mod correctors;
pub mod ffi;
pub mod filter;
pub mod osc_filter;
pub mod passthrough;
pub mod tables;

pub use tables::{SHAPE_COUNT, SHAPES_LEN};

/// One eye. Same layout as C# `UnifiedSingleEyeData` (`Vector2 Gaze; float PupilDiameter_MM; float Openness`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Eye {
    pub gaze_x: f32,
    pub gaze_y: f32,
    pub pupil_mm: f32,
    pub openness: f32,
}

/// Same layout as C# `UnifiedHeadData`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Head {
    pub yaw: f32,
    pub pitch: f32,
    pub roll: f32,
    pub pos_x: f32,
    pub pos_y: f32,
    pub pos_z: f32,
}

/// `Math.Min(float, float)`: NaN if either side is NaN, and `-0` is smaller than `+0`.
#[inline]
pub(crate) fn cs_min(a: f32, b: f32) -> f32 {
    if a < b {
        a
    } else if a == b {
        if a.is_sign_negative() { a } else { b }
    } else if a.is_nan() {
        a
    } else {
        b
    }
}

/// `Math.Clamp(float, float, float)` with `min <= max`: NaN passes through.
#[inline]
pub(crate) fn cs_clamp(v: f32, lo: f32, hi: f32) -> f32 {
    if v < lo {
        lo
    } else if v > hi {
        hi
    } else {
        v
    }
}

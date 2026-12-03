//! `Correctors.cs`: brings module data in line with the Unified Expressions rules.

use crate::tables::ue;
use crate::{Eye, cs_clamp, cs_min};

/// Same fields as the C# properties; `u8` flags so the struct is plain C data.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct CorrectorsConfig {
    pub mouth_closed_fix: u8,
    pub lip_suck_fix: u8,
    pub eye_look_symmetrize: u8,
    pub _pad: u8,
    pub eye_lid_blend: f32,
}

impl Default for CorrectorsConfig {
    fn default() -> Self {
        Self {
            mouth_closed_fix: 1,
            lip_suck_fix: 1,
            eye_look_symmetrize: 0,
            _pad: 0,
            eye_lid_blend: 0.0,
        }
    }
}

fn blend_param(cur: f32, influencer: f32, b: f32) -> f32 {
    cs_clamp(
        cur * (1.0f32 - b * 0.5f32) + influencer * (b * 0.5f32),
        0.0,
        1.0,
    )
}

/// Left is blended first and the right side then sees the already blended left value.
fn blend_pair(l: &mut f32, r: &mut f32, b: f32) {
    *l = blend_param(*l, *r, b);
    *r = blend_param(*r, *l, b);
}

fn blend_shapes(shapes: &mut [f32], l: usize, r: usize, b: f32) {
    let (mut lv, mut rv) = (shapes[l], shapes[r]);
    blend_pair(&mut lv, &mut rv, b);
    shapes[l] = lv;
    shapes[r] = rv;
}

pub fn process(cfg: &CorrectorsConfig, shapes: &mut [f32], left: &mut Eye, right: &mut Eye) {
    if cfg.mouth_closed_fix != 0 {
        shapes[ue::MouthClosed] = cs_min(shapes[ue::MouthClosed], shapes[ue::JawOpen]);
    }
    if cfg.lip_suck_fix != 0 {
        shapes[ue::LipSuckLowerLeft] *= 1.0f32 - shapes[ue::MouthLowerDownLeft];
        shapes[ue::LipSuckLowerRight] *= 1.0f32 - shapes[ue::MouthLowerDownRight];
        shapes[ue::LipSuckUpperLeft] *= 1.0f32 - shapes[ue::MouthUpperUpLeft];
        shapes[ue::LipSuckUpperRight] *= 1.0f32 - shapes[ue::MouthUpperUpRight];
    }
    let b = cfg.eye_lid_blend;
    if b > 0.0 {
        blend_pair(&mut left.openness, &mut right.openness, b);
        blend_shapes(shapes, ue::EyeWideLeft, ue::EyeWideRight, b);
        blend_shapes(shapes, ue::EyeSquintLeft, ue::EyeSquintRight, b);
        blend_pair(&mut left.pupil_mm, &mut right.pupil_mm, b);
        blend_shapes(shapes, ue::BrowPinchLeft, ue::BrowPinchRight, b);
        blend_shapes(shapes, ue::BrowLowererLeft, ue::BrowLowererRight, b);
        blend_shapes(shapes, ue::BrowInnerUpLeft, ue::BrowInnerUpRight, b);
        blend_shapes(shapes, ue::BrowOuterUpLeft, ue::BrowOuterUpRight, b);
    }
    if cfg.eye_look_symmetrize != 0 {
        let combined_y = (right.gaze_y + left.gaze_y) / 2.0f32;
        right.gaze_y = combined_y;
        left.gaze_y = combined_y;
    }
}

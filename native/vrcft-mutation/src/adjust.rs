//! `ParameterAdjustment.cs`: remaps every shape and head value from a user range to 0..1.

use crate::Head;
use crate::tables::{ADJUST_DEFAULTS, ADJUST_SHAPES, SHAPE_GROUPS};

/// `(floor, ceil)` of the 27 shape groups followed by the 6 head groups, in the field
/// order of the C# class. `#[repr(C)]` so C# can fill it as `float[66]`.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct AdjustConfig {
    pub ranges: [[f32; 2]; SHAPE_GROUPS + 6],
}

impl Default for AdjustConfig {
    fn default() -> Self {
        let mut ranges = [[0.0; 2]; SHAPE_GROUPS + 6];
        for (r, d) in ranges.iter_mut().zip(ADJUST_DEFAULTS) {
            *r = [d.0, d.1];
        }
        Self { ranges }
    }
}

#[inline]
fn range(v: f32, r: [f32; 2]) -> f32 {
    (v - r[0]) / (r[1] - r[0])
}

pub fn process(cfg: &AdjustConfig, shapes: &mut [f32], head: &mut Head) {
    for &(idx, group) in ADJUST_SHAPES.iter() {
        let s = &mut shapes[idx as usize];
        *s = range(*s, cfg.ranges[group as usize]);
    }
    let h = SHAPE_GROUPS;
    head.yaw = range(head.yaw, cfg.ranges[h]);
    head.pitch = range(head.pitch, cfg.ranges[h + 1]);
    head.roll = range(head.roll, cfg.ranges[h + 2]);
    head.pos_x = range(head.pos_x, cfg.ranges[h + 3]);
    head.pos_y = range(head.pos_y, cfg.ranges[h + 4]);
    head.pos_z = range(head.pos_z, cfg.ranges[h + 5]);
}

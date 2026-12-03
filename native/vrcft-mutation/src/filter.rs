//! `Filter.cs`: One Euro filter on every shape, both eyes and the head pose, at a fixed 10 Hz.

use crate::tables::SHAPE_COUNT;
use crate::{Eye, Head};

const HZ: f32 = 10.0;
const PI: f32 = std::f32::consts::PI;
/// 88 shapes + 2x(openness, pupil, gaze x, gaze y) + 6 head values.
pub const CHANNELS: usize = SHAPE_COUNT + 8 + 6;

/// The three static tuning values of C# `Filter`.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FilterParams {
    pub min_cutoff: f32,
    pub beta: f32,
    pub d_cutoff: f32,
}

impl Default for FilterParams {
    fn default() -> Self {
        Self {
            min_cutoff: 1.0,
            beta: 0.5,
            d_cutoff: 0.1,
        }
    }
}

#[inline]
fn alpha(cutoff: f32) -> f32 {
    let tau = 1.0f32 / ((2.0f32 * PI) * cutoff);
    let te = 1.0f32 / HZ;
    1.0f32 / (1.0f32 + tau / te)
}

/// State of all 102 `EuroFilter` instances. Both arrays start at 0 like the C# fields.
pub struct EuroBank {
    x_prev: [f32; CHANNELS],
    dx_prev: [f32; CHANNELS],
}

impl Default for EuroBank {
    fn default() -> Self {
        Self {
            x_prev: [0.0; CHANNELS],
            dx_prev: [0.0; CHANNELS],
        }
    }
}

impl EuroBank {
    pub fn reset(&mut self) {
        *self = Self::default();
    }

    /// Filters `x` in place. Channels are independent, so the loop has no cross-lane
    /// dependency and the compiler is free to vectorize it without changing any result bit.
    fn run(&mut self, p: &FilterParams, x: &mut [f32; CHANNELS]) {
        let a_d = alpha(p.d_cutoff);
        let one_minus_ad = 1.0f32 - a_d;
        for (i, slot) in x.iter_mut().enumerate() {
            let v = *slot;
            let xp = self.x_prev[i];
            let dxp = self.dx_prev[i];
            let dx = (v - xp) * HZ;
            let edx = a_d * dx + one_minus_ad * dxp;
            let cutoff = p.min_cutoff + p.beta * edx.abs();
            let a = alpha(cutoff);
            let hat = a * v + (1.0f32 - a) * xp;
            let nan = v.is_nan();
            // NaN in: output 0 and state untouched (C# returns early).
            *slot = if nan { 0.0 } else { hat };
            self.dx_prev[i] = if nan { dxp } else { edx };
            self.x_prev[i] = if nan { xp } else { hat };
        }
    }

    /// `Filter.MutateData`. `shapes` is the whole `Shapes` array; only the first
    /// `SHAPE_COUNT` entries are filtered (the trailing one is left alone, as in C#).
    pub fn process(
        &mut self,
        p: &FilterParams,
        shapes: &mut [f32],
        left: &mut Eye,
        right: &mut Eye,
        head: &mut Head,
    ) {
        let mut buf = [0.0f32; CHANNELS];
        buf[..SHAPE_COUNT].copy_from_slice(&shapes[..SHAPE_COUNT]);
        let o = SHAPE_COUNT;
        buf[o..o + 4].copy_from_slice(&[left.openness, left.pupil_mm, left.gaze_x, left.gaze_y]);
        buf[o + 4..o + 8].copy_from_slice(&[
            right.openness,
            right.pupil_mm,
            right.gaze_x,
            right.gaze_y,
        ]);
        buf[o + 8..o + 14].copy_from_slice(&[
            head.yaw, head.pitch, head.roll, head.pos_x, head.pos_y, head.pos_z,
        ]);

        self.run(p, &mut buf);

        shapes[..SHAPE_COUNT].copy_from_slice(&buf[..SHAPE_COUNT]);
        (left.openness, left.pupil_mm, left.gaze_x, left.gaze_y) =
            (buf[o], buf[o + 1], buf[o + 2], buf[o + 3]);
        (right.openness, right.pupil_mm, right.gaze_x, right.gaze_y) =
            (buf[o + 4], buf[o + 5], buf[o + 6], buf[o + 7]);
        (head.yaw, head.pitch, head.roll) = (buf[o + 8], buf[o + 9], buf[o + 10]);
        (head.pos_x, head.pos_y, head.pos_z) = (buf[o + 11], buf[o + 12], buf[o + 13]);
    }
}

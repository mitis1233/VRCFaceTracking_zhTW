//! `Calibration.cs`: tracks a rolling window of peaks per shape and rescales by the peak seen.

use crate::tables::SHAPE_COUNT;

/// `Calibration.points` (a DEBUG-only tunable in C#, but the arrays are sized from it once).
pub const POINTS: usize = 64;
/// `Calibration.sDelta`.
const S_DELTA: f32 = 0.15;
/// `dT` that `Calibration.MutateData` passes: `100f / 1000f`.
pub const DT: f32 = 100.0f32 / 1000.0f32;

/// `Enumerable.Max(float[])` on .NET 8+: NaN sorts below everything, so it is only
/// returned when every element is NaN. Ties keep the first element (matters for +-0).
fn linq_max(v: &[f32; POINTS]) -> f32 {
    let Some(start) = v.iter().position(|x| !x.is_nan()) else {
        return v[POINTS - 1];
    };
    let mut m = v[start];
    for &x in &v[start..] {
        if x > m {
            m = x;
        }
    }
    m
}

/// One `CalibrationParameter`.
#[derive(Clone)]
pub struct Param {
    rolling_index: usize,
    fixed_index: usize,
    finished: bool,
    data: [f32; POINTS],
    pub progress: f32,
    current_step: f32,
    pub max: f32,
}

impl Default for Param {
    fn default() -> Self {
        Self {
            rolling_index: 0,
            fixed_index: 0,
            finished: false,
            data: [0.0; POINTS],
            progress: 0.0,
            current_step: 0.0,
            max: 0.0,
        }
    }
}

impl Param {
    /// `UpdateCalibration`. Returns `true` on the call that saturates the window
    /// (where C# writes its debug log line).
    pub fn update(&mut self, value: f32, continuous: bool, dt: f32) -> bool {
        let mut saturated = false;
        let difference = (value - self.current_step).abs();
        if self.current_step.is_nan() || difference >= S_DELTA * dt {
            if self.fixed_index < POINTS {
                self.fixed_index += 1;
                self.progress = self.fixed_index as f32 / POINTS as f32;
            } else if !self.finished {
                self.finished = true;
                saturated = true;
            }
            self.data[self.rolling_index] = value;
            if !self.finished || continuous {
                self.rolling_index = (self.rolling_index + 1) % POINTS;
                self.calculate_stats();
            }
        }
        self.current_step = (value / (S_DELTA * dt)).floor() * (S_DELTA * dt);
        saturated
    }

    fn calculate_stats(&mut self) {
        if self.fixed_index as f32 >= 0.1f32 * POINTS as f32 {
            let m = linq_max(&self.data);
            if m > self.max {
                self.max = m;
            }
        }
    }

    /// `CalculateParameter`.
    pub fn calculate(&self, value: f32, k: f32) -> f32 {
        if value.is_nan() || self.max == 0.0 {
            return value;
        }
        let confidence = k * self.progress;
        let adjusted = confidence * (value / self.max) + (1.0f32 - confidence) * value;
        if adjusted.is_nan() || adjusted.is_infinite() {
            return value;
        }
        adjusted
    }
}

/// `CalibrationData` for all shapes.
pub struct Calibration {
    shapes: Vec<Param>,
}

impl Default for Calibration {
    fn default() -> Self {
        Self {
            shapes: vec![Param::default(); SHAPE_COUNT],
        }
    }
}

impl Calibration {
    /// `ClearData`.
    pub fn clear(&mut self) {
        *self = Self::default();
    }

    /// What Newtonsoft restores from LocalSettings: only the public `max` and `progress`
    /// fields survive a restart, the window itself starts empty.
    pub fn set_state(&mut self, max: &[f32], progress: &[f32]) {
        for (i, s) in self.shapes.iter_mut().enumerate() {
            *s = Param {
                max: max[i],
                progress: progress[i],
                ..Param::default()
            };
        }
    }

    pub fn get_state(&self, max: &mut [f32], progress: &mut [f32]) {
        for (i, s) in self.shapes.iter().enumerate() {
            max[i] = s.max;
            progress[i] = s.progress;
        }
    }

    /// `Calibration.MutateData`: `shapes` is the whole `Shapes` array; `saturated[i]` is
    /// set to 1 for shapes whose window filled up in this frame (never cleared here).
    pub fn process(
        &mut self,
        continuous: bool,
        blend: f32,
        shapes: &mut [f32],
        saturated: Option<&mut [u8]>,
    ) {
        let mut sat = saturated;
        for i in 0..SHAPE_COUNT {
            let s = &mut self.shapes[i];
            let was = s.update(shapes[i], continuous, DT);
            if was {
                if let Some(out) = sat.as_deref_mut() {
                    out[i] = 1;
                }
            }
            shapes[i] = s.calculate(shapes[i], blend);
        }
    }
}

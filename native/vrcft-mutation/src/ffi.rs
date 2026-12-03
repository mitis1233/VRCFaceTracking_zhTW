//! C ABI for P/Invoke. Conventions:
//! * every call returns `0` on success, `1` for a null pointer, `2` for a wrong array length,
//!   `3` if Rust panicked (caught here; the C# side then switches back to its managed code);
//! * `shapes` is `UnifiedTrackingData.Shapes` (`float`-sized structs) and `shapes_len` must be `SHAPES_LEN`;
//! * handles come from `*_new` and must be released once with `*_free`;
//! * stateful handles lock an internal mutex, so a UI-thread `clear` cannot race a frame update.
#![allow(clippy::missing_safety_doc)]

use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{Mutex, MutexGuard};

use crate::adjust::{self, AdjustConfig};
use crate::calibration::Calibration;
use crate::correctors::{self, CorrectorsConfig};
use crate::filter::{EuroBank, FilterParams};
use crate::tables::{SHAPE_COUNT, SHAPES_LEN};
use crate::{Eye, Head};

pub const ABI_VERSION: u32 = 1;
const OK: i32 = 0;
const ERR_NULL: i32 = 1;
const ERR_LEN: i32 = 2;
const ERR_PANIC: i32 = 3;

fn guard<R>(f: impl FnOnce() -> R) -> Result<R, i32> {
    catch_unwind(AssertUnwindSafe(f)).map_err(|_| ERR_PANIC)
}

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|p| p.into_inner())
}

fn code(r: Result<i32, i32>) -> i32 {
    r.unwrap_or_else(|e| e)
}

/// # Safety
/// `p` must be null or valid for `len` elements.
unsafe fn slice_mut<'a, T>(p: *mut T, len: usize, want: usize) -> Result<&'a mut [T], i32> {
    if p.is_null() {
        Err(ERR_NULL)
    } else if len != want {
        Err(ERR_LEN)
    } else {
        // SAFETY: non-null, and the caller promised `len` valid elements.
        Ok(unsafe { std::slice::from_raw_parts_mut(p, len) })
    }
}

/// # Safety
/// `p` must be null or point to a valid `T`.
unsafe fn one_mut<'a, T>(p: *mut T) -> Result<&'a mut T, i32> {
    // SAFETY: caller contract.
    unsafe { p.as_mut() }.ok_or(ERR_NULL)
}

#[unsafe(no_mangle)]
pub extern "C" fn vrcft_abi_version() -> u32 {
    ABI_VERSION
}

/// `(int)UnifiedExpressions.Max`; C# refuses to load the library if this differs from its enum.
#[unsafe(no_mangle)]
pub extern "C" fn vrcft_shape_count() -> u32 {
    SHAPE_COUNT as u32
}

/// Number of floats in `AdjustConfig`.
#[unsafe(no_mangle)]
pub extern "C" fn vrcft_adjust_config_len() -> u32 {
    (std::mem::size_of::<AdjustConfig>() / 4) as u32
}

// ---- Filter -------------------------------------------------------------------------------

pub struct FilterHandle(Mutex<EuroBank>);

#[unsafe(no_mangle)]
pub extern "C" fn vrcft_filter_new() -> *mut FilterHandle {
    Box::into_raw(Box::new(FilterHandle(Mutex::new(EuroBank::default()))))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_filter_free(h: *mut FilterHandle) {
    if !h.is_null() {
        // SAFETY: created by `vrcft_filter_new`, freed once.
        drop(unsafe { Box::from_raw(h) });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_filter_reset(h: *mut FilterHandle) -> i32 {
    // SAFETY: caller contract.
    match unsafe { h.as_ref() } {
        Some(h) => code(guard(|| {
            lock(&h.0).reset();
            OK
        })),
        None => ERR_NULL,
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_filter_process(
    h: *mut FilterHandle,
    min_cutoff: f32,
    beta: f32,
    d_cutoff: f32,
    shapes: *mut f32,
    shapes_len: usize,
    left: *mut Eye,
    right: *mut Eye,
    head: *mut Head,
) -> i32 {
    // SAFETY: caller contract for every pointer below.
    let r = (|| unsafe {
        let h = h.as_ref().ok_or(ERR_NULL)?;
        let shapes = slice_mut(shapes, shapes_len, SHAPES_LEN)?;
        let (l, r, hd) = (one_mut(left)?, one_mut(right)?, one_mut(head)?);
        guard(|| {
            let p = FilterParams {
                min_cutoff,
                beta,
                d_cutoff,
            };
            lock(&h.0).process(&p, shapes, l, r, hd);
            OK
        })
    })();
    code(r)
}

// ---- Calibration --------------------------------------------------------------------------

pub struct CalibrationHandle(Mutex<Calibration>);

#[unsafe(no_mangle)]
pub extern "C" fn vrcft_calibration_new() -> *mut CalibrationHandle {
    Box::into_raw(Box::new(CalibrationHandle(Mutex::new(
        Calibration::default(),
    ))))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_calibration_free(h: *mut CalibrationHandle) {
    if !h.is_null() {
        // SAFETY: created by `vrcft_calibration_new`, freed once.
        drop(unsafe { Box::from_raw(h) });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_calibration_clear(h: *mut CalibrationHandle) -> i32 {
    // SAFETY: caller contract.
    match unsafe { h.as_ref() } {
        Some(h) => code(guard(|| {
            lock(&h.0).clear();
            OK
        })),
        None => ERR_NULL,
    }
}

/// `max` and `progress` are `SHAPE_COUNT` floats each.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_calibration_set_state(
    h: *mut CalibrationHandle,
    max: *mut f32,
    progress: *mut f32,
    len: usize,
) -> i32 {
    // SAFETY: caller contract.
    let r = (|| unsafe {
        let h = h.as_ref().ok_or(ERR_NULL)?;
        let (m, p) = (
            slice_mut(max, len, SHAPE_COUNT)?,
            slice_mut(progress, len, SHAPE_COUNT)?,
        );
        guard(|| {
            lock(&h.0).set_state(m, p);
            OK
        })
    })();
    code(r)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_calibration_get_state(
    h: *mut CalibrationHandle,
    max: *mut f32,
    progress: *mut f32,
    len: usize,
) -> i32 {
    // SAFETY: caller contract.
    let r = (|| unsafe {
        let h = h.as_ref().ok_or(ERR_NULL)?;
        let (m, p) = (
            slice_mut(max, len, SHAPE_COUNT)?,
            slice_mut(progress, len, SHAPE_COUNT)?,
        );
        guard(|| {
            lock(&h.0).get_state(m, p);
            OK
        })
    })();
    code(r)
}

/// `saturated` may be null; otherwise `SHAPE_COUNT` bytes that are set to 1 for shapes whose
/// window filled in this frame. The caller zeroes it before the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_calibration_process(
    h: *mut CalibrationHandle,
    continuous: u8,
    blend: f32,
    shapes: *mut f32,
    shapes_len: usize,
    saturated: *mut u8,
) -> i32 {
    // SAFETY: caller contract.
    let r = (|| unsafe {
        let h = h.as_ref().ok_or(ERR_NULL)?;
        let shapes = slice_mut(shapes, shapes_len, SHAPES_LEN)?;
        let sat = if saturated.is_null() {
            None
        } else {
            Some(slice_mut(saturated, SHAPE_COUNT, SHAPE_COUNT)?)
        };
        guard(|| {
            lock(&h.0).process(continuous != 0, blend, shapes, sat);
            OK
        })
    })();
    code(r)
}

// ---- Stateless stages ---------------------------------------------------------------------

/// `cfg` points at `vrcft_adjust_config_len()` floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_adjust_process(
    cfg: *const AdjustConfig,
    shapes: *mut f32,
    shapes_len: usize,
    head: *mut Head,
) -> i32 {
    // SAFETY: caller contract.
    let r = (|| unsafe {
        let cfg = cfg.as_ref().ok_or(ERR_NULL)?;
        let shapes = slice_mut(shapes, shapes_len, SHAPES_LEN)?;
        let head = one_mut(head)?;
        guard(|| {
            adjust::process(cfg, shapes, head);
            OK
        })
    })();
    code(r)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vrcft_correctors_process(
    cfg: *const CorrectorsConfig,
    shapes: *mut f32,
    shapes_len: usize,
    left: *mut Eye,
    right: *mut Eye,
) -> i32 {
    // SAFETY: caller contract.
    let r = (|| unsafe {
        let cfg = cfg.as_ref().ok_or(ERR_NULL)?;
        let shapes = slice_mut(shapes, shapes_len, SHAPES_LEN)?;
        let (l, r) = (one_mut(left)?, one_mut(right)?);
        guard(|| {
            correctors::process(cfg, shapes, l, r);
            OK
        })
    })();
    code(r)
}

//! Keeping count of what is alive, so a test can tell that a program freed
//! everything it made.
//!
//! Every object the runtime allocates counts as alive until it is freed.
//! `main` calls [`fors_check_leaks`] last, after releasing its top-level
//! variables, and when the environment variable `FORS_CHECK_LEAKS` is set,
//! anything still alive is an error: a reference the compiled code never
//! gave up.

use std::alloc::{Layout, alloc_zeroed, dealloc, handle_alloc_error};
use std::sync::atomic::{AtomicI64, Ordering};

/// Objects allocated and not freed yet. A program runs on one thread, so
/// the atomic only makes the static safe to share, and Relaxed is enough.
static ALIVE: AtomicI64 = AtomicI64::new(0);

/// Counts an object just allocated.
pub(crate) fn allocated() {
    ALIVE.fetch_add(1, Ordering::Relaxed);
}

/// Counts an object just freed.
pub(crate) fn freed() {
    ALIVE.fetch_sub(1, Ordering::Relaxed);
}

/// When `FORS_CHECK_LEAKS` is set and objects are still alive, says how many
/// on stderr and ends the program with exit code 1; otherwise does nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_check_leaks() {
    if std::env::var_os("FORS_CHECK_LEAKS").is_none() {
        return;
    }

    let alive = ALIVE.load(Ordering::Relaxed);
    if alive != 0 {
        let objects = if alive == 1 {
            "object was"
        } else {
            "objects were"
        };
        eprintln!("fors: {alive} {objects} never freed");
        std::process::exit(1);
    }
}

/// The block of a struct or an enum value of `size` bytes.
fn object_layout(size: i64) -> Layout {
    Layout::from_size_align(size as usize, 8).expect("an object fits in memory")
}

/// A new block of `size` zero bytes for a struct or an enum value, which
/// the compiled code fills in: its first 8 bytes are its reference count,
/// set to 1 there.
#[unsafe(no_mangle)]
pub extern "C" fn fors_alloc(size: i64) -> *mut u8 {
    let layout = object_layout(size);
    // SAFETY: an object always holds its count, so the size isn't zero
    let block = unsafe { alloc_zeroed(layout) };
    if block.is_null() {
        handle_alloc_error(layout);
    }

    allocated();
    block
}

/// Frees a block from [`fors_alloc`], once the compiled code has released
/// what it held.
///
/// # Safety
///
/// `block` must come from [`fors_alloc`] with the same `size`, and may not
/// be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_free(block: *mut u8, size: i64) {
    // SAFETY: the caller guarantees a block allocated with this layout
    unsafe { dealloc(block, object_layout(size)) }
    freed();
}

/// Takes another reference to a struct or enum value: its count is its
/// first 8 bytes. Nothing for null, or for a constant, whose count is -1.
///
/// # Safety
///
/// `object` must be null or point to a live object.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_object_retain(object: *mut i64) {
    // SAFETY: the caller guarantees a live object, or null
    unsafe {
        if !object.is_null() && *object != -1 {
            *object += 1;
        }
    }
}

/// Gives up a reference to a struct or enum value, and says whether it was
/// the last, when the compiled code releases what it holds and frees it
/// with [`fors_free`]. False for null and constants.
///
/// # Safety
///
/// `object` must be null or point to a live object, and the reference
/// given up may not be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_object_release(object: *mut i64) -> bool {
    // SAFETY: the caller guarantees a live object, or null
    unsafe {
        if object.is_null() || *object == -1 {
            return false;
        }

        *object -= 1;
        *object == 0
    }
}

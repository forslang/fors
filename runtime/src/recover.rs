//! Containing a runtime error, for `std.panics.recover`. While a recover is
//! active, [`crate::errors::fors_fail`] keeps the error and sets
//! [`fors_failing`] instead of ending the program. The compiled code (in a
//! program that uses recover) checks the flag after each call that can
//! fail; when it is set, the function releases what it owns and returns, and
//! so on up to the recover's call, which takes the error with
//! [`fors_recover_leave`] and clears the flag.

use std::sync::Mutex;
use std::sync::atomic::{AtomicI64, AtomicU8, Ordering};

use crate::text::Text;

/// 1 from a runtime error inside a recover until the recover takes it. The
/// compiled code reads it as an `i8`.
#[allow(non_upper_case_globals)]
#[unsafe(no_mangle)]
pub static fors_failing: AtomicU8 = AtomicU8::new(0);

/// How many recovers are running, one inside another.
static DEPTH: AtomicI64 = AtomicI64::new(0);

/// The error a recover will take: its message, file, line and column.
static PANIC: Mutex<Option<(String, String, i64, i64)>> = Mutex::new(None);

/// Whether a runtime error now is contained by a recover rather than
/// ending the program.
pub fn recovering() -> bool {
    DEPTH.load(Ordering::Relaxed) > 0
}

/// Keeps a runtime error for the recover around it, and sets the flag.
pub fn keep(message: &str, file: &str, line: i64, column: i64) {
    if let Ok(mut kept) = PANIC.lock() {
        *kept = Some((message.to_owned(), file.to_owned(), line, column));
    }
    fors_failing.store(1, Ordering::Relaxed);
}

/// A recover starts running its work.
#[unsafe(no_mangle)]
pub extern "C" fn fors_recover_enter() {
    DEPTH.fetch_add(1, Ordering::Relaxed);
}

/// A recover's work has returned: whether it stopped with a runtime error,
/// whose message and file (new texts), line and column are then written
/// out, and the flag cleared.
///
/// # Safety
///
/// Each pointer must be valid for writing.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_recover_leave(
    message: *mut *mut Text,
    file: *mut *mut Text,
    line: *mut i64,
    column: *mut i64,
) -> bool {
    DEPTH.fetch_sub(1, Ordering::Relaxed);
    if fors_failing.swap(0, Ordering::Relaxed) == 0 {
        return false;
    }

    let (text, name, at_line, at_column) = PANIC
        .lock()
        .ok()
        .and_then(|mut kept| kept.take())
        .unwrap_or_default();
    // an assert_eq's values, kept for a test's report, belong to this error
    crate::test::forget_assertion();
    // SAFETY: the caller guarantees writable pointers
    unsafe {
        *message = crate::text::make(text.as_bytes());
        *file = crate::text::make(name.as_bytes());
        *line = at_line;
        *column = at_column;
    }
    true
}

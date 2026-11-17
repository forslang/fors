//! Keeping count of what is alive, so a test can tell that a program freed
//! everything it made.
//!
//! Every object the runtime allocates counts as alive until it is freed.
//! `main` calls [`fors_check_leaks`] last, after releasing its top-level
//! variables, and when the environment variable `FORS_CHECK_LEAKS` is set,
//! anything still alive is an error: a reference the compiled code never
//! gave up.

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

//! The tasks module on WebAssembly, where a program has one thread and no
//! coroutines: there are no tasks, so this keeps only what runtime errors
//! and `std.panics.recover` need, a recover's depth and the failure kept
//! for it. `std.tasks` itself isn't available there (the compiler says so).

use std::cell::{Cell, RefCell};

unsafe extern "C" {
    fn fors_locals_set_failing(value: u8);
    fn fors_locals_failing() -> u8;
}

const FAILING: u8 = 1;

/// Why the code stopped, kept for what contains it.
pub enum Failure {
    /// A runtime error: its message, file (its number and name), place, and
    /// a failed `assert_eq`'s values when it was one.
    Error {
        message: String,
        file: i64,
        name: String,
        line: i64,
        column: i64,
        end_line: i64,
        end_column: i64,
        assertion: Option<(String, String)>,
    },
    /// Never made here: there are no tasks to cancel.
    Cancelled,
}

thread_local! {
    static DEPTH: Cell<usize> = const { Cell::new(0) };
    static KEPT: RefCell<Option<Failure>> = const { RefCell::new(None) };
}

/// Whether a runtime error now is contained by a recover.
pub fn recovering() -> bool {
    DEPTH.with(Cell::get) > 0
}

/// Keeps a failure for the recover containing it, and sets the flag.
pub fn keep(failure: Failure) {
    KEPT.with(|kept| *kept.borrow_mut() = Some(failure));
    // SAFETY: the compiled program defines it
    unsafe { fors_locals_set_failing(FAILING) }
}

/// A recover starts running its work.
pub fn recover_enter() {
    DEPTH.with(|depth| depth.set(depth.get() + 1));
}

/// A recover's work has returned: the runtime error it stopped with, which
/// clears the flag.
pub fn recover_leave() -> Option<Failure> {
    DEPTH.with(|depth| depth.set(depth.get() - 1));
    // SAFETY: the compiled program defines both
    unsafe {
        if fors_locals_failing() != FAILING {
            return None;
        }

        fors_locals_set_failing(0);
    }

    KEPT.with(|kept| kept.borrow_mut().take())
}

/// Nothing to wait for: no worker holds a task.
pub fn settle() {}

/// Nothing frozen: no task ever started.
pub fn drop_frozen() {}

/// Work that waits on the world outside: here simply done.
pub fn outside<T>(work: impl FnOnce() -> T) -> T {
    work()
}

/// Waiting would stop the whole page, which has one thread, so it is a
/// runtime error.
pub fn sleep(_wait: std::time::Duration) {
    crate::host::fail_here(
        "a program can't wait (sleep) in WebAssembly, where it would stop the page",
    );
}

//! Containing a runtime error, for `std.panics.recover`. While a recover is
//! active, [`crate::errors::fors_fail`] keeps the error and sets the error
//! flag (a thread-local of the compiled program's, see [`crate::tasks`])
//! instead of ending the program. The compiled code (in a program that uses
//! recover or runs tasks) checks the flag after each call that can fail;
//! when it is set, the function releases what it owns and returns, and so
//! on up to the recover's call, which takes the error with
//! [`fors_recover_leave`] and clears the flag. A task's cancellation goes
//! through a recover: it isn't an error the program can contain.

use crate::tasks::{self, Failure};
use crate::text::Text;

/// A recover starts running its work.
#[unsafe(no_mangle)]
pub extern "C" fn fors_recover_enter() {
    tasks::recover_enter();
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
    let Some(Failure::Error {
        message: text,
        name,
        line: at_line,
        column: at_column,
        ..
    }) = tasks::recover_leave()
    else {
        return false;
    };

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

//! Runtime errors: the source file's name, kept for the errors, and
//! `fors_fail`, which reports one in the VM's format and ends the program.

use std::sync::OnceLock;

/// The source file's name, given once by `main`.
static FILE: OnceLock<String> = OnceLock::new();

/// UTF-8 bytes the compiled code passes as a pointer and a length (a file's
/// name, an error's message), as text.
///
/// # Safety
///
/// `start` must be non-null and point to `length` bytes that can be read and
/// that don't change while the result is used, all in one allocation, with
/// `length` no larger than `isize::MAX`. The compiled code passes constants
/// that live as long as the program.
///
/// # Panics
///
/// If the bytes aren't valid UTF-8, which the compiler never gives; with
/// `panic = "abort"` the process stops.
unsafe fn utf8<'a>(start: *const u8, length: usize) -> &'a str {
    // SAFETY: the caller guarantees what # Safety above asks
    let slice = unsafe { std::slice::from_raw_parts(start, length) };
    std::str::from_utf8(slice).expect("the compiler gives UTF-8")
}

/// Keeps the source file's name, as UTF-8 bytes, for [`fors_fail`]. `main`
/// calls it first; a second call changes nothing.
///
/// # Safety
///
/// As for `utf8` above: `file` points to `length` bytes of UTF-8 that can be
/// read.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_set_file(file: *const u8, length: usize) {
    // SAFETY: the caller guarantees what # Safety above asks
    let name = unsafe { utf8(file, length) };
    let _ = FILE.set(name.to_owned());
}

/// Writes a runtime error to stderr in the VM's format,
/// `file:line:col: error: message` (or to the report `fors run` asked for,
/// see the test module), and ends the program with exit code 1. Everything
/// printed before it is on stdout already, since `print` ends every line and
/// stdout is line-buffered.
///
/// # Safety
///
/// As for `utf8` above: `message` points to `length` bytes of UTF-8 that can
/// be read.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_fail(message: *const u8, length: usize, line: i64, column: i64) -> ! {
    // SAFETY: the caller guarantees what # Safety above asks
    let message = unsafe { utf8(message, length) };
    let file = FILE.get().map_or("<missing>", String::as_str);
    if crate::test::running() {
        crate::test::report_failure(message, line, column);
    } else if !crate::test::report_error(message, line, column) {
        eprintln!("{file}:{line}:{column}: error: {message}");
    }
    std::process::exit(1)
}

/// As [`fors_fail`], with a message the program made: a text (a
/// `std.system.fail` call's).
///
/// # Safety
///
/// `message` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_fail_text(
    message: *const crate::text::Text,
    line: i64,
    column: i64,
) -> ! {
    // SAFETY: the caller guarantees a live text, whose bytes are UTF-8
    unsafe {
        let bytes = crate::text::bytes(message);
        fors_fail(bytes.as_ptr(), bytes.len(), line, column)
    }
}

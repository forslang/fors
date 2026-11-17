//! `print`: each value and `\n` to stdout. Rust's stdout is line-buffered,
//! even when piped, so everything printed is written by the time a line
//! ends, and nothing is left behind when `fors_fail` exits.

use std::io::Write;

use crate::list::{self, List};
use crate::text::{Text, bytes};

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_int(value: i64) {
    println!("{value}")
}

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_bool(value: bool) {
    println!("{value}")
}

/// Writes the text's bytes as they are, then `\n`.
///
/// # Safety
///
/// `text` must point to a valid text (see [`crate::text`]).
///
/// # Panics
///
/// If stdout can't be written to; with `panic = "abort"` the process stops.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_print_text(text: *const Text) {
    // SAFETY: the caller guarantees a valid text
    let content = unsafe { bytes(text) };
    let mut out = std::io::stdout().lock();
    out.write_all(content)
        .and_then(|()| out.write_all(b"\n"))
        .expect("stdout can be written to");
}

/// Writes a list as the VM's `print` does, `[1, "a"]`, then `\n`.
///
/// # Safety
///
/// `list` must point to a live list (see [`crate::list`]).
///
/// # Panics
///
/// If stdout can't be written to; with `panic = "abort"` the process stops.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_print_list(list: *const List) {
    let mut line = Vec::new();
    // SAFETY: the caller guarantees a live list
    unsafe { list::write(list, &mut line) };
    line.push(b'\n');
    std::io::stdout()
        .lock()
        .write_all(&line)
        .expect("stdout can be written to");
}

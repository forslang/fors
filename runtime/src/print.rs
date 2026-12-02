//! `print`: each value and `\n` to stdout. Rust's stdout is line-buffered,
//! even when piped, so everything printed is written by the time a line
//! ends, and nothing is left behind when `fors_fail` exits.

use std::io::Write;

use crate::text::{Text, bytes};

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_int(value: i64) {
    crate::host::write_to(1, format!("{value}\n").as_bytes());
}

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_bool(value: bool) {
    crate::host::write_to(1, if value { b"true\n" } else { b"false\n" });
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
    if cfg!(target_family = "wasm") {
        let mut line = Vec::with_capacity(content.len() + 1);
        line.extend_from_slice(content);
        line.push(b'\n');
        crate::host::write_to(1, &line);
        return;
    }

    let mut out = std::io::stdout().lock();
    out.write_all(content)
        .and_then(|()| out.write_all(b"\n"))
        .expect("stdout can be written to");
}

/// `write`: the text's bytes as they are, without a line break, written out
/// at once, since a program may end with no line break after them.
///
/// # Safety
///
/// `text` must point to a valid text (see [`crate::text`]).
///
/// # Panics
///
/// If stdout can't be written to; with `panic = "abort"` the process stops.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_out(text: *const Text) {
    // SAFETY: the caller guarantees a valid text
    let content = unsafe { bytes(text) };
    if cfg!(target_family = "wasm") {
        crate::host::write_to(1, content);
        return;
    }

    let mut out = std::io::stdout().lock();
    out.write_all(content)
        .and_then(|()| out.flush())
        .expect("stdout can be written to");
}

/// `dbg`'s line: the text and a line break, to stderr.
///
/// # Safety
///
/// `text` must point to a valid text (see [`crate::text`]).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_print_error(text: *const Text) {
    // SAFETY: the caller guarantees a valid text
    let content = unsafe { bytes(text) };
    if cfg!(target_family = "wasm") {
        let mut line = Vec::with_capacity(content.len() + 1);
        line.extend_from_slice(content);
        line.push(b'\n');
        crate::host::write_to(2, &line);
        return;
    }

    let mut out = crate::test::error_output();
    let _ = out.write_all(content).and_then(|()| out.write_all(b"\n"));
}

/// `exit`: ends the program with the code, after writing out what was
/// printed.
#[unsafe(no_mangle)]
pub extern "C" fn fors_exit(code: i64) -> ! {
    let _ = std::io::stdout().flush();
    crate::test::report_exit(code);
    crate::host::exit_with(code as i32)
}

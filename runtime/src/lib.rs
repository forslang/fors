//! Fors's runtime library: what a Fors program compiled through LLVM calls
//! into. The compiler (`fors build --llvm`) writes the program as LLVM IR,
//! which defines `main`; clang links it with this crate's static library.
//!
//! The boundary, the functions the compiled code calls (each must be
//! `extern "C"` and keep its name, which in the 2024 edition is written
//! `#[unsafe(no_mangle)]`):
//!
//! - `fors_print_int(value: i64)`: writes the number and `\n` to stdout, as
//!   `print` does.
//! - `fors_print_bool(value: bool)`: writes `true` or `false` and `\n`.
//! - `fors_set_file(file: *const u8, length: usize)`: the source file's
//!   name, as UTF-8 bytes; `main` calls it first, and the runtime keeps it
//!   for the errors.
//! - `fors_fail(message: *const u8, length: usize, line: i64, column: i64) -> !`:
//!   writes a runtime error to stderr in the VM's format,
//!   `file:line:col: error: message`, and ends the program with exit code 1.
//!
//! Build with `cargo build --release`; the library is
//! `target/release/libfors_runtime.a`. What clang must link besides it:
//! `cargo rustc --release -- --print native-static-libs`.

use std::sync::OnceLock;

static FILE: OnceLock<String> = OnceLock::new();

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_int(value: i64) {
    println!("{}", value)
}

#[unsafe(no_mangle)]
pub extern "C" fn fors_print_bool(value: bool) {
    println!("{}", value)
}

/// # Safety
///
/// `file` must be non-null and point to `length` bytes that can be read and
/// that don't change while the function runs, all in one allocation, with
/// `length` no larger than `isize::MAX`. The compiled code passes a constant
/// that lives as long as the program.
///
/// # Panics
///
/// If the bytes aren't valid UTF-8, which the compiler never gives; with
/// `panic = "abort"` the process stops.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_set_file(file: *const u8, length: usize) {
    // SAFETY: the caller guarantees what # Safety above asks
    let slice = unsafe { std::slice::from_raw_parts(file, length) };
    let file_name = std::str::from_utf8(slice)
        .expect("the compiler gives the file's name as UTF-8")
        .to_string();
    let _ = FILE.set(file_name);
}

/// # Safety
///
/// `message` must be non-null and point to `length` bytes that can be read
/// and that don't change while the function runs, all in one allocation,
/// with `length` no larger than `isize::MAX`. The compiled code passes a
/// constant that lives as long as the program.
///
/// # Panics
///
/// If the bytes aren't valid UTF-8, which the compiler never gives; with
/// `panic = "abort"` the process stops.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_fail(message: *const u8, length: usize, line: i64, column: i64) -> ! {
    // SAFETY: the caller guarantees what # Safety above asks
    let slice = unsafe { std::slice::from_raw_parts(message, length) };
    let out = std::str::from_utf8(slice).expect("the compiler's messages are UTF-8");
    eprintln!(
        "{}:{}:{}: error: {}",
        FILE.get().map_or("<missing>", |v| v),
        line,
        column,
        out
    );
    std::process::exit(1)
}

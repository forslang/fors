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

#[unsafe(no_mangle)]
fn fors_print_int(value: i64) {
    println!("{}", value)
}

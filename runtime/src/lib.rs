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
//! - `fors_fail(…) -> !`: writes a runtime error to stderr in the VM's
//!   format, `file:line:col: error: message`, and ends the program with
//!   exit code 1. The message comes as a pointer to UTF-8 bytes and a
//!   length, the line and column as `i64`s; how the file's name gets here
//!   is still to decide.
//!
//! Build with `cargo build --release`; the library is
//! `target/release/libfors_runtime.a`. What clang must link besides it:
//! `cargo rustc --release -- --print native-static-libs`.

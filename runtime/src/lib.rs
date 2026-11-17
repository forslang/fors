//! Fors's runtime library: what a Fors program compiled through LLVM calls
//! into. The compiler (`fors build --experimental-llvm`) writes the program
//! as LLVM IR, which defines `main`; clang links it with this crate's static
//! library.
//!
//! The boundary, the functions the compiled code calls (each must be
//! `extern "C"` and keep its name, which in the 2024 edition is written
//! `#[unsafe(no_mangle)]`):
//!
//! - [`errors`]: `fors_set_file` (the source file's name, which `main` gives
//!   first) and `fors_fail` (a runtime error, ending the program).
//! - [`print`]: `fors_print_int`, `fors_print_bool`, `fors_print_text` and
//!   `fors_print_list`, each writing its value and `\n` to stdout, as
//!   `print` does.
//! - [`text`]: what text is at the boundary, `fors_text_retain` and
//!   `fors_text_release` (reference counting), and `fors_text_concat`,
//!   `fors_text_from_int`, `fors_text_from_bool`, `fors_text_equal` and
//!   `fors_text_length`.
//! - [`list`]: what a list is at the boundary, `fors_list_retain` and
//!   `fors_list_release`, and `fors_list_new`, `fors_list_concat`,
//!   `fors_list_push_value`, `fors_list_push_pointer`, `fors_list_equal`
//!   and `fors_text_from_list`.
//! - [`memory`]: `fors_check_leaks`, which `main` calls last, to check
//!   (when `FORS_CHECK_LEAKS` is set) that everything made was freed.
//!
//! Build with `cargo build --release`; the library is
//! `target/release/libfors_runtime.a` (`fors_runtime.lib` on Windows). What
//! clang must link besides it:
//! `cargo rustc --release -- --print native-static-libs`.

pub mod errors;
pub mod list;
pub mod memory;
pub mod print;
pub mod text;

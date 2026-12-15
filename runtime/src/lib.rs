//! Fors's runtime library: what a Fors program compiled through LLVM calls
//! into. The compiler (`fors build`) writes the program
//! as LLVM IR, which defines `main`; clang links it with this crate's static
//! library.
//!
//! The boundary, the functions the compiled code calls (each must be
//! `extern "C"` and keep its name, which in the 2024 edition is written
//! `#[unsafe(no_mangle)]`):
//!
//! - [`errors`]: `fors_set_file` (the source file's name, which `main` gives
//!   first) and `fors_fail` (a runtime error, ending the program).
//! - [`recover`]: `fors_recover_enter` and `fors_recover_leave`, with which
//!   `std.panics.recover` contains a runtime error (the error flag is a
//!   thread-local of the compiled program's).
//! - [`tasks`]: `std.tasks`' scopes, tasks and channels: tasks as
//!   coroutines on worker threads, waiting, cancelling and deadlocks, and
//!   `handle` values.
//! - [`print`]: `fors_print_int`, `fors_print_bool` and `fors_print_text`,
//!   each writing its value and `\n` to stdout, as `print` does.
//! - [`binary`]: bytes, which have text's block: made from a list of ints,
//!   sliced, read as text, a list or hex, searched and written.
//! - [`builder`]: building text a piece at a time, for `print`, `string`
//!   and interpolation, and writing values as the VM shows them.
//! - [`text`]: what text is at the boundary, `fors_text_retain` and
//!   `fors_text_release` (reference counting), and `fors_text_concat`,
//!   `fors_text_equal`, `fors_text_compare` and `fors_text_length`.
//! - [`strings`]: the natives of `std.strings` (`chars`, `split`, `trim`,
//!   `join`, …) and parsing numbers out of text.
//! - [`system`]: `std.system`'s files, console, environment, arguments
//!   and clock, and `std.project.path`.
//! - [`net`]: `std.system`'s TCP primitives and percent-decoding, which
//!   `std.http` is written over.
//! - [`debug`]: `fors_debug_show` and `fors_debug_item`, which a debugger
//!   calls to show a value as Fors prints it and to find a map's items.
//! - [`desc`]: what a container knows about its items, which the compiler
//!   writes once per type.
//! - [`list`]: what a list is at the boundary, its reference counting, and
//!   making, joining, growing, comparing and writing lists.
//! - [`tree`]: maps and sets, their items kept in order in sorted chunks,
//!   so finding, adding and removing a key is O(log n) rather than O(n).
//! - [`test`]: running one of a file's tests (`fors_test_index`,
//!   `fors_test_passed`, `fors_test_assertion`) and reporting how it went.
//! - [`stack`]: `fors_run_main`, which the compiled `main` calls to run
//!   the program on a big stack, setting the stack limit the compiled code
//!   checks before each call.
//! - [`memory`]: blocks for structs and enum values (`fors_alloc`,
//!   `fors_free` and their reference counts), and `fors_check_leaks`, which
//!   `main` calls last, to check (when `FORS_CHECK_LEAKS` is set) that
//!   everything made was freed.
//!
//! Build with `cargo build --release`; the library is
//! `target/release/libfors_runtime.a` (`fors_runtime.lib` on Windows). What
//! clang must link besides it:
//! `cargo rustc --release -- --print native-static-libs`.

pub mod binary;
pub mod builder;
#[cfg(not(target_family = "wasm"))]
pub mod crypto;
pub mod debug;
pub mod desc;
pub mod errors;
pub mod host;
#[cfg(target_family = "wasm")]
pub mod js;
pub mod list;
pub mod memory;
#[cfg(not(target_family = "wasm"))]
pub mod net;
pub mod print;
pub mod recover;
#[cfg(not(target_family = "wasm"))]
pub mod sqlite;
pub mod stack;
#[cfg(not(target_family = "wasm"))]
pub mod stop;
pub mod strings;
pub mod system;
#[cfg_attr(target_family = "wasm", path = "single.rs")]
pub mod tasks;
pub mod test;
pub mod text;
pub mod tree;
pub mod tz;

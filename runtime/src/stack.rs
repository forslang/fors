//! Running the program on a stack of its own, and the limit the compiled
//! code checks before each call.
//!
//! A program runs on a thread with a stack of [`STACK_SIZE`], as the VM's
//! CLI runs the VM on a big one, so values many thousands of levels deep (a
//! long linked list) can be compared, printed and freed by the compiler's
//! recursive functions. Before a call of the program's functions, the
//! compiled code compares where its own frame is with its stack's limit (a
//! thread-local of the compiled program's, which a task has one of too)
//! and reports `stack overflow` at the call rather than crash, as the VM
//! does when its stack is full.

unsafe extern "C" {
    fn fors_locals_set_stack_limit(value: i64);
}

/// The size of the program's stack.
pub const STACK_SIZE: usize = 256 * 1024 * 1024;

/// What is left below the limit, for the frames of the call that finds it
/// passed, the runtime's own functions, and the compiler's helpers.
#[cfg_attr(target_family = "wasm", allow(dead_code))]
const MARGIN: usize = 4 * 1024 * 1024;

/// The program's `main`, as the compiler writes it.
pub type Main = extern "C" fn(i32, *const *const std::ffi::c_char) -> i32;

/// Runs `body` with `argc` and `argv` on a thread with a stack of
/// [`STACK_SIZE`], giving back its exit code. The real `main`, which the
/// compiler writes, only calls this.
///
/// # Safety
///
/// `argv` must hold `argc` C strings, which live as long as the program.
///
/// # Panics
///
/// When the thread can't be started.
#[cfg(not(target_family = "wasm"))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_run_main(
    body: Main,
    argc: i32,
    argv: *const *const std::ffi::c_char,
) -> i32 {
    crate::memory::start();
    #[cfg(unix)]
    crate::stop::install();
    // raw pointers aren't Send; the strings outlive the thread, which is
    // joined before this returns
    let arguments = argv as usize;
    std::thread::Builder::new()
        .stack_size(STACK_SIZE)
        .spawn(move || {
            let marker = 0u8;
            let top = std::ptr::from_ref(&marker) as usize;
            let limit = top.saturating_sub(STACK_SIZE - MARGIN);
            // the lowest address a frame of the program may start at (the
            // stack grows down)
            // SAFETY: the compiled program defines it
            unsafe { fors_locals_set_stack_limit(limit as i64) };
            body(argc, arguments as *const *const std::ffi::c_char)
        })
        .expect("the program's thread can be started")
        .join()
        .unwrap_or(1)
}

/// On WebAssembly the program's stack is the module's own: the linker puts
/// it first in memory, [`WASM_STACK_SIZE`] bytes growing down to address 0,
/// so the limit is the margin above 0, and there is no thread to start.
#[cfg(target_family = "wasm")]
pub const WASM_STACK_SIZE: usize = 32 * 1024 * 1024;

/// Runs `body` on the module's own stack.
///
/// # Safety
///
/// As above.
#[cfg(target_family = "wasm")]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_run_main(
    body: Main,
    argc: i32,
    argv: *const *const std::ffi::c_char,
) -> i32 {
    crate::memory::start();
    // SAFETY: the compiled program defines it
    unsafe { fors_locals_set_stack_limit((WASM_STACK_SIZE / 8) as i64) };
    body(argc, argv)
}

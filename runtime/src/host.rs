//! What a program needs from where it runs: writing its output, ending,
//! and the clock. A native program has an operating system for these; on
//! WebAssembly the page (or Node) gives them, as functions the loader
//! (`fors build --target wasm` writes it next to the .wasm) passes in as
//! the module `fors`.

#[cfg(target_family = "wasm")]
#[link(wasm_import_module = "fors")]
unsafe extern "C" {
    /// Writes bytes to the program's output (stream 1) or its errors (2).
    fn write(stream: i32, bytes: *const u8, length: usize);
    /// Ends the program with the exit code; never returns.
    fn exit(code: i32) -> !;
    /// Nanoseconds since 1970, UTC, as a float (JavaScript's numbers).
    fn now() -> f64;
    /// Nanoseconds from some fixed moment, for measuring.
    fn monotonic() -> f64;
    /// The local time's offset from UTC now, in seconds.
    fn utc_offset() -> f64;
}

/// Writes to the program's output (stream 1) or its errors (2).
pub fn write_to(stream: i32, bytes: &[u8]) {
    #[cfg(target_family = "wasm")]
    // SAFETY: the loader reads `length` bytes from the pointer, now
    unsafe {
        write(stream, bytes.as_ptr(), bytes.len());
    }

    #[cfg(not(target_family = "wasm"))]
    {
        use std::io::Write;
        let _ = if stream == 2 {
            std::io::stderr().lock().write_all(bytes)
        } else {
            std::io::stdout().lock().write_all(bytes)
        };
    }
}

/// Ends the program with the exit code, after writing out what was printed.
pub fn exit_with(code: i32) -> ! {
    crate::debug::ending(&format!("it would end the program, with exit code {code}"));
    #[cfg(target_family = "wasm")]
    // SAFETY: the loader's exit never returns
    unsafe {
        exit(code)
    }

    #[cfg(not(target_family = "wasm"))]
    {
        use std::io::Write;
        let _ = std::io::stdout().flush();
        std::process::exit(code)
    }
}

/// Nanoseconds since 1970, UTC.
#[cfg(target_family = "wasm")]
pub fn clock_nanoseconds() -> i64 {
    // SAFETY: the loader gives it
    unsafe { now() as i64 }
}

/// Nanoseconds from some fixed moment.
#[cfg(target_family = "wasm")]
pub fn monotonic_nanoseconds() -> i64 {
    // SAFETY: the loader gives it
    unsafe { monotonic() as i64 }
}

/// The local time's offset from UTC, in seconds.
#[cfg(target_family = "wasm")]
pub fn utc_offset_seconds() -> i64 {
    // SAFETY: the loader gives it
    unsafe { utc_offset() as i64 }
}

/// A runtime error the runtime raises itself, at the program's last call
/// into the standard library.
pub fn fail_here(message: &str) {
    // SAFETY: the message is UTF-8 that can be read
    unsafe {
        crate::errors::fors_fail(message.as_ptr(), message.len() as i64, 0, 0, 0, 0, 0);
    }
}

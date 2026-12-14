//! Stopping on SIGTERM (what `docker stop` and service managers send) and
//! SIGINT (Ctrl+C).
//!
//! A program that isn't serving ends at once, with exit code 128 plus the
//! signal's number, as a shell reports a program a signal ended. This is
//! also why the handlers are installed at all: the first process of a
//! container (PID 1) gets no default action for these signals, so without
//! them `docker stop` waited its ten seconds and killed it.
//!
//! A program that is serving (it has a listener open) stops gracefully
//! instead: [`fors_sys_stopping`] says so from then on, the listeners'
//! waiting accepts fail with the kind `stopping`, and the connections they
//! accepted have their reading side shut, so a connection waiting for its
//! next request ends while one in the middle of a request finishes it
//! (std.http answers it with `connection: close`). `http.serve` then
//! returns and the program ends as it would. A second signal, or
//! [`DRAIN`] passing, still ends it at once.
//!
//! A signal handler may do little, so it only writes the signal's number
//! to a pipe; a thread of its own reads it and does the rest.

use std::sync::atomic::{AtomicBool, AtomicI32, Ordering};
use std::time::Duration;

/// Whether a stop signal arrived while the program was serving.
static STOPPING: AtomicBool = AtomicBool::new(false);

/// How long a serving program has to finish its requests after a stop
/// signal before it ends anyway.
pub const DRAIN: Duration = Duration::from_secs(10);

/// `stopping`: whether a stop signal arrived while the program was serving,
/// so it should finish what it is doing and take nothing new.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_stopping() -> bool {
    STOPPING.load(Ordering::Acquire)
}

#[cfg(unix)]
unsafe extern "C" {
    fn pipe(fds: *mut i32) -> i32;
    fn write(fd: i32, buffer: *const std::ffi::c_void, count: usize) -> isize;
    fn signal(signal: i32, handler: usize) -> usize;
    fn _exit(code: i32) -> !;
}

/// SIGINT and SIGTERM; their numbers are the same on Linux and macOS.
#[cfg(unix)]
const SIGNALS: [i32; 2] = [2, 15];

/// Whether a stop signal has arrived already.
#[cfg(unix)]
static SIGNALED: AtomicBool = AtomicBool::new(false);

/// The pipe's writing end, which the handler writes to.
#[cfg(unix)]
static PIPE: AtomicI32 = AtomicI32::new(-1);

/// The handler: the first signal goes to the stopping thread, a second
/// ends the program at once. Only async-signal-safe calls.
#[cfg(unix)]
extern "C" fn on_signal(number: i32) {
    let fd = PIPE.load(Ordering::Relaxed);
    if SIGNALED.swap(true, Ordering::SeqCst) || fd < 0 {
        // SAFETY: _exit only ends the process
        unsafe { _exit(128 + number) }
    }
    let byte = u8::try_from(number).unwrap_or(15);
    // SAFETY: fd is the pipe's writing end, byte one byte to write
    unsafe { write(fd, (&raw const byte).cast(), 1) };
}

/// Installs the handlers and starts the thread acting on them, once, at
/// the start of the program.
#[cfg(unix)]
pub fn install() {
    use std::io::Read;
    use std::os::fd::FromRawFd;

    let mut fds = [-1i32; 2];
    // SAFETY: fds has room for the two ends
    if unsafe { pipe(fds.as_mut_ptr()) } != 0 {
        return;
    }
    // SAFETY: the reading end is ours alone from here
    let mut reading = unsafe { std::fs::File::from_raw_fd(fds[0]) };
    PIPE.store(fds[1], Ordering::Relaxed);
    let started = std::thread::Builder::new()
        .name("fors-stop".into())
        .spawn(move || {
            let mut byte = [0u8; 1];
            if reading.read_exact(&mut byte).is_err() {
                return;
            }
            stop(i32::from(byte[0]));
        });
    if started.is_err() {
        return;
    }
    for number in SIGNALS {
        // SAFETY: on_signal is an async-signal-safe handler of the right shape
        unsafe { signal(number, on_signal as *const () as usize) };
    }
}

/// What a stop signal does, on the stopping thread.
#[cfg(unix)]
fn stop(number: i32) -> ! {
    if crate::net::serving() {
        STOPPING.store(true, Ordering::Release);
        crate::net::stop();
        std::thread::sleep(DRAIN);
    }
    std::process::exit(128 + number)
}

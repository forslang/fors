//! Running one of a file's tests: `fors test` builds
//! an executable holding every test and runs it once per test, with the
//! test's number as its argument and `FORS_TEST_REPORT` naming a file. At
//! the end the runtime writes there what happened: the test passed, failed
//! (where, why, and a failed `assert_eq`'s two values), or called `exit`.
//! No report means the process stopped some other way (a crash).
//!
//! While a test runs, what would go to stderr (`dbg`, `eprint`) goes to
//! stdout instead, so its output keeps its order, as the VM keeps it.
//!
//! The report: a line saying what happened (`passed`, `failed` or `exit`),
//! then for `failed` the line, column, message, expected, actual, file (a
//! module's, when the error isn't in the program's own file), and the line
//! and column the error's place ends at, and
//! for `exit` the code, each as its length in bytes on a line and then its
//! bytes and a line break (a length of -1 for a value there isn't).
//!
//! `fors run` asks for the same report of a runtime error, with
//! `FORS_ERROR_REPORT` naming the file, so it can show the error in a frame
//! around its source as the VM's errors are shown.

use std::io::Write;
use std::sync::{Mutex, OnceLock};

use crate::text::{self, Text};

/// The report's path, when a test is being run.
fn report() -> Option<&'static str> {
    static REPORT: OnceLock<Option<String>> = OnceLock::new();
    REPORT
        .get_or_init(|| {
            std::env::var("FORS_TEST_REPORT")
                .ok()
                .filter(|path| !path.is_empty())
        })
        .as_deref()
}

/// Whether a test is being run, so stderr's writes go to stdout.
pub fn running() -> bool {
    report().is_some()
}

/// The values of a failed `assert_eq`, kept until the failure is reported.
static ASSERTION: Mutex<Option<(String, String)>> = Mutex::new(None);

fn write_report(kind: &str, fields: &[Option<&str>]) {
    if let Some(path) = report() {
        write_report_at(path, kind, fields);
    }
}

fn write_report_at(path: &str, kind: &str, fields: &[Option<&str>]) {
    let _ = std::io::stdout().flush();
    let mut content = format!("{kind}\n");
    for field in fields {
        match field {
            Some(value) => content.push_str(&format!("{}\n{value}\n", value.len())),
            None => content.push_str("-1\n"),
        }
    }

    let _ = std::fs::write(path, content);
}

/// Where a runtime error is: its line and column, where its place ends,
/// and its file when it is a module's rather than the program's own.
pub struct Place<'a> {
    pub file: Option<&'a str>,
    pub line: i64,
    pub column: i64,
    pub end_line: i64,
    pub end_column: i64,
}

/// Reports a failure (a runtime error), with the values of a failed
/// `assert_eq` just before it.
pub fn report_failure(message: &str, place: &Place) {
    if let Some(path) = report() {
        write_failure(path, message, place);
    }
}

/// The error report's path, when `fors run` asked for one.
fn error_report() -> Option<String> {
    std::env::var("FORS_ERROR_REPORT")
        .ok()
        .filter(|path| !path.is_empty())
}

/// Reports a runtime error of a run to the error report, when there is
/// one; false when there isn't, and the error is for stderr.
pub fn report_error(message: &str, place: &Place) -> bool {
    match error_report() {
        Some(path) => {
            write_failure(&path, message, place);
            true
        }
        None => false,
    }
}

fn write_failure(path: &str, message: &str, place: &Place) {
    let assertion = ASSERTION.lock().ok().and_then(|mut kept| kept.take());
    let (expected, actual) = match &assertion {
        Some((expected, actual)) => (Some(expected.as_str()), Some(actual.as_str())),
        None => (None, None),
    };
    let (line, column) = (place.line.to_string(), place.column.to_string());
    let (end_line, end_column) = (place.end_line.to_string(), place.end_column.to_string());
    write_report_at(
        path,
        "failed",
        &[
            Some(&line),
            Some(&column),
            Some(message),
            expected,
            actual,
            place.file,
            Some(&end_line),
            Some(&end_column),
        ],
    );
}

/// Reports a call to `exit`.
pub fn report_exit(code: i64) {
    write_report("exit", &[Some(&code.to_string())]);
}

/// The test to run: the number given as the program's first argument, -1
/// without one.
///
/// # Safety
///
/// `argv` must hold `argc` C strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_test_index(argc: i32, argv: *const *const std::ffi::c_char) -> i64 {
    if argc < 2 {
        return -1;
    }

    // SAFETY: the caller guarantees argc strings
    let argument = unsafe { std::ffi::CStr::from_ptr(*argv.add(1)) };
    argument
        .to_str()
        .ok()
        .and_then(|text| text.parse().ok())
        .unwrap_or(-1)
}

/// The test ran to its end.
#[unsafe(no_mangle)]
pub extern "C" fn fors_test_passed() {
    write_report("passed", &[]);
}

/// A failed `assert_eq`'s values, as the VM shows them (text quoted), kept
/// for the failure that follows.
///
/// # Safety
///
/// Both must point to live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_test_assertion(expected: *const Text, actual: *const Text) {
    // SAFETY: the caller guarantees live texts, whose bytes are UTF-8
    let (expected, actual) = unsafe {
        (
            String::from_utf8_lossy(text::bytes(expected)).into_owned(),
            String::from_utf8_lossy(text::bytes(actual)).into_owned(),
        )
    };
    if let Ok(mut kept) = ASSERTION.lock() {
        *kept = Some((expected, actual));
    }
}

/// Takes a failed `assert_eq`'s values, for a failure on its way to a
/// recover, a scope or a task's start.
pub fn take_assertion() -> Option<(String, String)> {
    ASSERTION.lock().ok().and_then(|mut kept| kept.take())
}

/// Puts an `assert_eq`'s values back, for a failure about to be reported.
pub fn put_assertion(assertion: Option<(String, String)>) {
    if let Ok(mut kept) = ASSERTION.lock() {
        *kept = assertion;
    }
}

/// Drops an `assert_eq`'s values when a recover has contained its failure.
pub fn forget_assertion() {
    if let Ok(mut kept) = ASSERTION.lock() {
        *kept = None;
    }
}

/// Where stderr's writes go: stdout while a test runs.
pub fn error_output() -> Box<dyn Write> {
    if running() {
        Box::new(std::io::stdout().lock())
    } else {
        Box::new(std::io::stderr().lock())
    }
}

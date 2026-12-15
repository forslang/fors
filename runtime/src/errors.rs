//! Runtime errors: the source files' names, kept for the errors, and
//! `fors_fail`, which reports one in the VM's format and ends the program,
//! or inside a `std.panics.recover` keeps it for the recover and returns.

use std::sync::OnceLock;

/// The source file's name, given once by `main`.
static FILE: OnceLock<String> = OnceLock::new();

/// The names of the files runtime errors can be in, by number: the
/// program's own file first, then its modules'.
static FILES: OnceLock<Vec<String>> = OnceLock::new();

/// A file's name as the compiled code gives it: a pointer and a length.
#[repr(C)]
pub struct FileName {
    start: *const u8,
    length: i64,
}

/// UTF-8 bytes the compiled code passes as a pointer and a length (a file's
/// name, an error's message), as text.
///
/// # Safety
///
/// `start` must be non-null and point to `length` bytes that can be read and
/// that don't change while the result is used, all in one allocation, with
/// `length` no larger than `isize::MAX`. The compiled code passes constants
/// that live as long as the program.
///
/// # Panics
///
/// If the bytes aren't valid UTF-8, which the compiler never gives; with
/// `panic = "abort"` the process stops.
unsafe fn utf8<'a>(start: *const u8, length: usize) -> &'a str {
    // SAFETY: the caller guarantees what # Safety above asks
    let slice = unsafe { std::slice::from_raw_parts(start, length) };
    std::str::from_utf8(slice).expect("the compiler gives UTF-8")
}

/// Keeps the source file's name, as UTF-8 bytes, for [`fors_fail`]. `main`
/// calls it first; a second call changes nothing.
///
/// # Safety
///
/// As for `utf8` above: `file` points to `length` bytes of UTF-8 that can be
/// read.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_set_file(file: *const u8, length: i64) {
    // SAFETY: the caller guarantees what # Safety above asks
    let name = unsafe { utf8(file, length as usize) };
    let _ = FILE.set(name.to_owned());
}

/// Keeps the files' names, which [`fors_fail`] is given the numbers of.
/// `main` calls it after [`fors_set_file`]; a second call changes nothing.
///
/// # Safety
///
/// `files` must point to `count` file names, each as for `utf8` above.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_set_files(files: *const FileName, count: i64) {
    let mut names = Vec::new();
    for index in 0..count.max(0) as usize {
        // SAFETY: the caller guarantees count names, each valid UTF-8
        let name = unsafe {
            let entry = &*files.add(index);
            utf8(entry.start, entry.length as usize)
        };
        names.push(name.to_owned());
    }
    let _ = FILES.set(names);
}

/// The name of file number `file`: the program's own for 0 or one there
/// isn't.
pub fn file_name(file: i64) -> &'static str {
    let own = FILE.get().map_or("<missing>", String::as_str);
    match (FILES.get(), usize::try_from(file)) {
        (Some(names), Ok(index)) if index > 0 && index < names.len() => &names[index],
        _ => own,
    }
}

/// Fails again with a runtime error `std.panics.recover` caught, at the
/// place it gave: the file by its name (as `file_name` gives it), its line
/// and column.
///
/// # Safety
///
/// `message` and `file` must be live texts, whose references this gives up.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_resume(
    message: *const crate::text::Text,
    file: *const crate::text::Text,
    line: i64,
    column: i64,
) {
    // SAFETY: the caller guarantees a live text, whose bytes are UTF-8
    let name = unsafe { std::str::from_utf8(crate::text::bytes(file)).unwrap_or("") };
    let number = FILES
        .get()
        .and_then(|names| names.iter().position(|n| n == name))
        .map_or(0, |index| index as i64);
    // SAFETY: as above; fors_fail_text gives the message's reference up
    unsafe {
        crate::text::fors_text_release(file.cast_mut());
        fors_fail_text(message, number, line, column, line, column);
    }
}

/// Writes a runtime error to stderr in the VM's format,
/// `file:line:col: error: message` (or to the report `fors run` asked for,
/// see the test module), and ends the program with exit code 1. Everything
/// printed before it is on stdout already, since `print` ends every line and
/// stdout is line-buffered. Inside a recover it keeps the error for the
/// recover and returns instead (see the recover module).
///
/// # Safety
///
/// As for `utf8` above: `message` points to `length` bytes of UTF-8 that can
/// be read.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_fail(
    message: *const u8,
    length: i64,
    file: i64,
    line: i64,
    column: i64,
    end_line: i64,
    end_column: i64,
) {
    // SAFETY: the caller guarantees what # Safety above asks
    let message = unsafe { utf8(message, length as usize) };
    // a debugger's call stops here, even inside the paused code's recover
    crate::debug::ending(message);
    let name = file_name(file);
    if crate::tasks::recovering() {
        crate::tasks::keep(crate::tasks::Failure::Error {
            message: message.to_owned(),
            file,
            name: name.to_owned(),
            line,
            column,
            end_line,
            end_column,
            assertion: crate::test::take_assertion(),
        });
        return;
    }

    report_and_exit(message, file, line, column, end_line, end_column)
}

/// Reports a runtime error, as [`fors_fail`] does outside anything that
/// contains one, and ends the program.
pub fn report_and_exit(
    message: &str,
    file: i64,
    line: i64,
    column: i64,
    end_line: i64,
    end_column: i64,
) -> ! {
    let name = file_name(file);
    // the program's own file is the one the report is about already
    let other = (file > 0 && name != file_name(0)).then_some(name);
    let place = crate::test::Place {
        file: other,
        line,
        column,
        end_line,
        end_column,
    };
    if crate::test::running() {
        crate::test::report_failure(message, &place);
    } else if !crate::test::report_error(message, &place) {
        crate::host::write_to(
            2,
            format!("{name}:{line}:{column}: error: {message}\n").as_bytes(),
        );
    }
    crate::host::exit_with(1)
}

/// As [`fors_fail`], with a message the program made: a text (a
/// `std.system.fail` call's), whose reference it is given; inside a
/// recover, where it returns, it releases it.
///
/// # Safety
///
/// `message` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_fail_text(
    message: *const crate::text::Text,
    file: i64,
    line: i64,
    column: i64,
    end_line: i64,
    end_column: i64,
) {
    // SAFETY: the caller guarantees a live text, whose bytes are UTF-8, and
    // gives its reference up
    unsafe {
        let bytes = crate::text::bytes(message);
        fors_fail(
            bytes.as_ptr(),
            bytes.len() as i64,
            file,
            line,
            column,
            end_line,
            end_column,
        );
        crate::text::fors_text_release(message.cast_mut());
    }
}

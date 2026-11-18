//! `std.system`'s operating system primitives: files, the console, the
//! environment, the program's arguments and the clock, which the standard
//! library's friendly functions (std.io.files, std.io.console, std.env,
//! std.time) are written in Fors on top of.
//!
//! A primitive that can fail gives its error the VM's way, as a kind and a
//! detail (`not_found` and the path, …), written through two out pointers
//! as new texts; they stay null when it worked. The compiled code makes the
//! `Result` from them.

use std::sync::OnceLock;

use crate::desc::Desc;
use crate::list::{self, List};
use crate::text::{self, Text};

/// The program's arguments, after its own name.
static ARGUMENTS: OnceLock<Vec<String>> = OnceLock::new();

/// Keeps the program's arguments, which `main` gets.
///
/// # Safety
///
/// `argv` must hold `argc` C strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_set_arguments(argc: i32, argv: *const *const std::ffi::c_char) {
    let mut arguments = Vec::new();
    for index in 1..argc.max(0) as usize {
        // SAFETY: the caller guarantees argc strings
        let argument = unsafe { std::ffi::CStr::from_ptr(*argv.add(index)) };
        arguments.push(argument.to_string_lossy().into_owned());
    }
    let _ = ARGUMENTS.set(arguments);
}

/// A text's content as a string.
///
/// # Safety
///
/// `text` must point to a live text.
unsafe fn string<'a>(text: *const Text) -> &'a str {
    // SAFETY: the caller guarantees a live text, whose bytes are UTF-8
    unsafe { std::str::from_utf8_unchecked(text::bytes(text)) }
}

/// Writes an error's kind and detail.
///
/// # Safety
///
/// Both pointers must be writable.
unsafe fn fail(kind: *mut *mut Text, detail: *mut *mut Text, what: &str, about: &str) {
    // SAFETY: the caller guarantees both
    unsafe {
        *kind = text::make(what.as_bytes());
        *detail = text::make(about.as_bytes());
    }
}

/// An I/O error as the VM's kinds: `not_found` and `not_allowed` with the
/// path, anything else `other` with what went wrong.
///
/// # Safety
///
/// As [`fail`].
unsafe fn io_failure(
    kind: *mut *mut Text,
    detail: *mut *mut Text,
    error: &std::io::Error,
    path: &str,
) {
    use std::io::ErrorKind;
    // SAFETY: the caller guarantees both
    unsafe {
        match error.kind() {
            ErrorKind::NotFound => fail(kind, detail, "not_found", path),
            ErrorKind::PermissionDenied => fail(kind, detail, "not_allowed", path),
            _ => fail(kind, detail, "other", &error.to_string()),
        }
    }
}

/// `read_text`: the file's text, a byte order mark at its start left out.
///
/// # Safety
///
/// `path` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_read_text(
    path: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut Text {
    // SAFETY: the caller guarantees all three
    unsafe {
        let path = string(path);
        if std::path::Path::new(path).is_dir() {
            fail(kind, detail, "is_a_directory", path);
            return std::ptr::null_mut();
        }

        match std::fs::read(path) {
            Ok(bytes) => {
                let content = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes);
                text::make(String::from_utf8_lossy(content).as_bytes())
            }
            Err(error) => {
                io_failure(kind, detail, &error, path);
                std::ptr::null_mut()
            }
        }
    }
}

/// `write_text`: writes (or with `append`, adds) the text to the file.
///
/// # Safety
///
/// `path` and `content` must point to live texts; `kind` and `detail` be
/// writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_write_text(
    path: *const Text,
    content: *const Text,
    append: bool,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) {
    use std::io::Write;
    // SAFETY: the caller guarantees all of them
    unsafe {
        let path = string(path);
        if std::path::Path::new(path).is_dir() {
            fail(kind, detail, "is_a_directory", path);
            return;
        }

        let written = std::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .append(append)
            .truncate(!append)
            .open(path)
            .and_then(|mut file| file.write_all(text::bytes(content)));
        if let Err(error) = written {
            io_failure(kind, detail, &error, path);
        }
    }
}

/// `path_kind`: `file`, `directory` or `none`.
///
/// # Safety
///
/// `path` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_path_kind(path: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let path = std::path::Path::new(unsafe { string(path) });
    let kind: &[u8] = if path.is_file() {
        b"file"
    } else if path.is_dir() {
        b"directory"
    } else {
        b"none"
    };
    text::make(kind)
}

/// `list_directory`: the names in a folder, in text order.
///
/// # Safety
///
/// `path` must point to a live text, `desc` describe texts, and `kind` and
/// `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_list_directory(
    path: *const Text,
    desc: *const Desc,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut List {
    // SAFETY: the caller guarantees all of them
    unsafe {
        let path = string(path);
        if std::path::Path::new(path).is_file() {
            fail(kind, detail, "not_a_directory", path);
            return std::ptr::null_mut();
        }

        match std::fs::read_dir(path) {
            Ok(entries) => {
                let mut names: Vec<String> = entries
                    .filter_map(Result::ok)
                    .map(|entry| entry.file_name().to_string_lossy().into_owned())
                    .collect();
                names.sort();
                let made: Vec<*mut Text> = names
                    .iter()
                    .map(|name| text::make(name.as_bytes()))
                    .collect();
                list::from_values(desc, &made)
            }
            Err(error) => {
                io_failure(kind, detail, &error, path);
                std::ptr::null_mut()
            }
        }
    }
}

/// `create_directory` (which 0), `remove_path` (1), `move_path` (2) and
/// `copy_file` (3), with the VM's checks: a folder is created with the
/// folders above it, only an empty folder is removed, and moving or copying
/// never replaces anything.
///
/// # Safety
///
/// `path` (and for 2 and 3, `to`) must point to live texts; `kind` and
/// `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_change(
    which: i64,
    path: *const Text,
    to: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) {
    use std::path::Path;
    // SAFETY: the caller guarantees all of them
    unsafe {
        let from = string(path);
        let result = match which {
            0 if Path::new(from).is_file() => return fail(kind, detail, "already_exists", from),
            0 => std::fs::create_dir_all(from),
            1 if Path::new(from).is_file() => std::fs::remove_file(from),
            1 if Path::new(from).is_dir() => {
                if std::fs::read_dir(from)
                    .map(|mut entries| entries.next().is_some())
                    .unwrap_or(false)
                {
                    return fail(kind, detail, "other", "the folder isn't empty");
                }
                std::fs::remove_dir(from)
            }
            1 => return fail(kind, detail, "not_found", from),
            _ => {
                let to = string(to);
                if !Path::new(from).exists() {
                    return fail(kind, detail, "not_found", from);
                }
                if which == 3 && Path::new(from).is_dir() {
                    return fail(kind, detail, "is_a_directory", from);
                }
                if Path::new(to).exists() {
                    return fail(kind, detail, "already_exists", to);
                }
                if which == 2 {
                    std::fs::rename(from, to)
                } else {
                    std::fs::copy(from, to).map(|_| ())
                }
            }
        };
        if let Err(error) = result {
            io_failure(kind, detail, &error, from);
        }
    }
}

/// `environment`: an environment variable, or null when it isn't set.
///
/// # Safety
///
/// `name` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_environment(name: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    std::env::var(unsafe { string(name) })
        .map_or(std::ptr::null_mut(), |value| text::make(value.as_bytes()))
}

/// `arguments`: the program's arguments, after its own name.
///
/// # Safety
///
/// `desc` must describe texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_arguments(desc: *const Desc) -> *mut List {
    let arguments = ARGUMENTS.get().map(Vec::as_slice).unwrap_or(&[]);
    let made: Vec<*mut Text> = arguments
        .iter()
        .map(|argument| text::make(argument.as_bytes()))
        .collect();
    // SAFETY: the descriptor is of texts
    unsafe { list::from_values(desc, &made) }
}

/// `read_line`: a line of stdin without its line break, or null at the
/// end, after writing out what was printed.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_read_line() -> *mut Text {
    use std::io::{BufRead, Write};
    let _ = std::io::stdout().flush();
    let mut line = String::new();
    match std::io::stdin().lock().read_line(&mut line) {
        Ok(0) | Err(_) => std::ptr::null_mut(),
        Ok(_) => {
            let trimmed = line.strip_suffix('\n').unwrap_or(&line);
            let trimmed = trimmed.strip_suffix('\r').unwrap_or(trimmed);
            text::make(trimmed.as_bytes())
        }
    }
}

/// `read_all`: the rest of stdin.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_read_all() -> *mut Text {
    use std::io::{Read, Write};
    let _ = std::io::stdout().flush();
    let mut all = String::new();
    let _ = std::io::stdin().read_to_string(&mut all);
    text::make(all.as_bytes())
}

/// `write_error`: the text to stderr, as it is.
///
/// # Safety
///
/// `content` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_write_error(content: *const Text) {
    use std::io::Write;
    let _ = std::io::stdout().flush();
    // SAFETY: the caller guarantees a live text
    let _ = std::io::stderr().write_all(unsafe { text::bytes(content) });
}

/// `clock_nanoseconds` (which 0): nanoseconds since 1970, UTC; and
/// `monotonic_nanoseconds` (1): a clock for measuring, from an arbitrary
/// start.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_clock(which: i64) -> i64 {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    if which == 1 {
        let start = START.get_or_init(std::time::Instant::now);
        return start.elapsed().as_nanos() as i64;
    }

    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |since| since.as_nanos() as i64)
}

/// `sleep_nanoseconds`: waits, at least a millisecond for any time above
/// zero, as the VM does.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sleep(nanoseconds: i64) {
    let milliseconds = nanoseconds / 1_000_000 + i64::from(nanoseconds % 1_000_000 > 0);
    std::thread::sleep(std::time::Duration::from_millis(milliseconds.max(0) as u64));
}

/// `std.project.path`: the path from the project's folder (or the current
/// one, for null), `..` resolved; an absolute path as it is.
///
/// # Safety
///
/// `relative` must point to a live text, and `folder` be null or point to
/// one.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_project_path(
    relative: *const Text,
    folder: *const Text,
) -> *mut Text {
    use std::path::{Component, PathBuf};
    // SAFETY: the caller guarantees both
    let (relative, folder) = unsafe {
        (
            string(relative),
            if folder.is_null() {
                None
            } else {
                Some(string(folder))
            },
        )
    };
    let base = folder.map_or_else(
        || std::env::current_dir().unwrap_or_default(),
        PathBuf::from,
    );
    let joined = base.join(relative.replace('/', std::path::MAIN_SEPARATOR_STR));
    let mut normal = PathBuf::new();
    for component in joined.components() {
        match component {
            Component::ParentDir => {
                normal.pop();
            }
            Component::CurDir => {}
            other => normal.push(other),
        }
    }
    text::make(normal.to_string_lossy().as_bytes())
}

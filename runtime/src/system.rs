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
pub(crate) unsafe fn string<'a>(text: *const Text) -> &'a str {
    // SAFETY: the caller guarantees a live text, whose bytes are UTF-8
    unsafe { std::str::from_utf8_unchecked(text::bytes(text)) }
}

/// Writes an error's kind and detail.
///
/// # Safety
///
/// Both pointers must be writable.
pub(crate) unsafe fn fail(kind: *mut *mut Text, detail: *mut *mut Text, what: &str, about: &str) {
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

/// `read_bytes`: the file's bytes, as they are.
///
/// # Safety
///
/// `path` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_read_bytes(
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
            Ok(bytes) => text::make(&bytes),
            Err(error) => {
                io_failure(kind, detail, &error, path);
                std::ptr::null_mut()
            }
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

/// How much `read_lines_at` reads at a time, as the VM does.
const BLOCK_SIZE: usize = 64 * 1024;

/// `read_lines_at`: the lines of a block of the file from a byte position,
/// about 64 KB cut after its last `\n` (a line longer than that is read on
/// to its break or the end), split as `lines` splits text; a byte order
/// mark at the file's start is left out. Writes where the next block
/// starts to `next`, -1 at the end.
///
/// # Safety
///
/// `path` must point to a live text, `desc` describe texts, and `next`,
/// `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_read_lines_at(
    path: *const Text,
    offset: i64,
    desc: *const Desc,
    next: *mut i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut List {
    use std::io::{Read, Seek, SeekFrom};
    // SAFETY: the caller guarantees all of them
    unsafe {
        let path = string(path);
        *next = -1;
        if std::path::Path::new(path).is_dir() {
            fail(kind, detail, "is_a_directory", path);
            return std::ptr::null_mut();
        }

        let read = (|| -> std::io::Result<(Vec<u8>, usize, i64)> {
            let mut file = std::fs::File::open(path)?;
            let length = file.metadata()?.len() as i64;
            if offset < 0 || offset >= length {
                return Ok((Vec::new(), 0, -1));
            }

            file.seek(SeekFrom::Start(offset as u64))?;
            let mut bytes = Vec::new();
            let mut chunk = vec![0u8; BLOCK_SIZE];
            let mut cut = None;
            let mut at_end = false;
            while cut.is_none() {
                let read = file.read(&mut chunk)?;
                if read == 0 {
                    at_end = true;
                    break;
                }

                if let Some(last) = chunk[..read].iter().rposition(|&byte| byte == b'\n') {
                    cut = Some(bytes.len() + last + 1);
                }

                bytes.extend_from_slice(&chunk[..read]);
            }

            let used = cut.filter(|_| !at_end).unwrap_or(bytes.len());
            let after = offset + used as i64;
            Ok((
                bytes,
                used,
                if at_end || after >= length { -1 } else { after },
            ))
        })();
        match read {
            Ok((bytes, used, after)) => {
                let block = &bytes[..used];
                let content = if offset == 0 {
                    block.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(block)
                } else {
                    block
                };
                let content = text::make(String::from_utf8_lossy(content).as_bytes());
                let lines = crate::strings::fors_text_lines(content, desc);
                text::fors_text_release(content);
                *next = after;
                lines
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
    // read on a helper thread when a task asks, so its worker goes on
    let line = crate::tasks::outside(|| {
        let mut line = String::new();
        match std::io::stdin().lock().read_line(&mut line) {
            Ok(0) | Err(_) => None,
            Ok(_) => Some(line),
        }
    });
    match line {
        None => std::ptr::null_mut(),
        Some(line) => {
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
    let all = crate::tasks::outside(|| {
        let mut all = String::new();
        let _ = std::io::stdin().read_to_string(&mut all);
        all
    });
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
    let _ = crate::test::error_output().write_all(unsafe { text::bytes(content) });
}

/// `clock_nanoseconds` (which 0): nanoseconds since 1970, UTC; and
/// `monotonic_nanoseconds` (1): a clock for measuring, from an arbitrary
/// start.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_clock(which: i64) -> i64 {
    clock(which)
}

#[cfg(target_family = "wasm")]
fn clock(which: i64) -> i64 {
    if which == 1 {
        crate::host::monotonic_nanoseconds()
    } else {
        crate::host::clock_nanoseconds()
    }
}

#[cfg(not(target_family = "wasm"))]
fn clock(which: i64) -> i64 {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    if which == 1 {
        let start = START.get_or_init(std::time::Instant::now);
        return start.elapsed().as_nanos() as i64;
    }

    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |since| since.as_nanos() as i64)
}

/// The C library's broken-down time: nine ints, then on glibc the offset
/// and the zone's name, which the extra room holds.
#[repr(C)]
#[cfg(not(target_family = "wasm"))]
struct Tm {
    fields: [i32; 9],
    rest: [u64; 4],
}

#[cfg(not(target_family = "wasm"))]
unsafe extern "C" {
    #[cfg(not(windows))]
    fn localtime_r(time: *const i64, result: *mut Tm) -> *mut Tm;
    #[cfg(not(windows))]
    fn timegm(tm: *mut Tm) -> i64;
    #[cfg(windows)]
    fn _localtime64_s(result: *mut Tm, time: *const i64) -> i32;
    #[cfg(windows)]
    fn _mkgmtime64(tm: *mut Tm) -> i64;
}

/// `utc_offset_seconds`: how far the machine's local time is ahead of UTC
/// now, in seconds (negative west of Greenwich): the local time read back
/// as if it were UTC, minus now. 0 when the C library can't tell.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_utc_offset() -> i64 {
    utc_offset()
}

#[cfg(target_family = "wasm")]
fn utc_offset() -> i64 {
    crate::host::utc_offset_seconds()
}

#[cfg(not(target_family = "wasm"))]
fn utc_offset() -> i64 {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |since| since.as_secs() as i64);
    let mut tm = Tm {
        fields: [0; 9],
        rest: [0; 4],
    };
    // SAFETY: both point to live values of the layout the C library uses
    #[cfg(not(windows))]
    let local = unsafe {
        if localtime_r(&now, &mut tm).is_null() {
            return 0;
        }

        timegm(&mut tm)
    };
    // SAFETY: as above
    #[cfg(windows)]
    let local = unsafe {
        if _localtime64_s(&mut tm, &now) != 0 {
            return 0;
        }

        _mkgmtime64(&mut tm)
    };
    if local == -1 { 0 } else { local - now }
}

/// `sleep_nanoseconds`: waits, at least a millisecond for any time above
/// zero, as the VM does.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sleep(nanoseconds: i64) {
    let milliseconds = nanoseconds / 1_000_000 + i64::from(nanoseconds % 1_000_000 > 0);
    crate::tasks::sleep(std::time::Duration::from_millis(milliseconds.max(0) as u64));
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

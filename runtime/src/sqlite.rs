//! SQLite, for `std.sqlite` (`std.system`'s `sqlite_*` primitives): SQLite's
//! own small C API, compiled into the runtime (`libsqlite3-sys` with its
//! `bundled` feature), with connections and statements as numbers that
//! never leave the standard library. A connection is opened serialized
//! (`SQLITE_OPEN_FULLMUTEX`), so tasks sharing one take turns. Errors are a
//! kind and a message: `cant_open`, `constraint`, `busy`, `invalid` (SQL
//! that can't be prepared) or `other`.

use crate::system::{fail, string};
use crate::text::{self, Text};
use libsqlite3_sys as ffi;
use std::collections::HashMap;
use std::ffi::{CStr, CString, c_int};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{LazyLock, Mutex, MutexGuard};

struct Connection(*mut ffi::sqlite3);

struct Statement {
    handle: *mut ffi::sqlite3_stmt,
    connection: i64,
}

// SAFETY: a connection is opened serialized, so SQLite takes its own lock
// around every call on it and its statements; the maps only hand the
// pointers out
unsafe impl Send for Connection {}
// SAFETY: as for Connection
unsafe impl Send for Statement {}

static CONNECTIONS: LazyLock<Mutex<HashMap<i64, Connection>>> = LazyLock::new(Default::default);
static STATEMENTS: LazyLock<Mutex<HashMap<i64, Statement>>> = LazyLock::new(Default::default);
static NEXT: AtomicI64 = AtomicI64::new(1);

fn connections() -> MutexGuard<'static, HashMap<i64, Connection>> {
    CONNECTIONS
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn statements() -> MutexGuard<'static, HashMap<i64, Statement>> {
    STATEMENTS
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The connection numbered `id`, or null when it is closed.
fn connection(id: i64) -> *mut ffi::sqlite3 {
    connections()
        .get(&id)
        .map_or(std::ptr::null_mut(), |connection| connection.0)
}

/// The statement numbered `id`, or null when it is finished.
fn statement(id: i64) -> *mut ffi::sqlite3_stmt {
    statements()
        .get(&id)
        .map_or(std::ptr::null_mut(), |statement| statement.handle)
}

/// SQLite's message for the connection's last failure.
///
/// # Safety
///
/// `db` must be an open connection.
unsafe fn message(db: *mut ffi::sqlite3) -> String {
    // SAFETY: the caller guarantees an open connection; SQLite gives a
    // NUL-terminated message
    unsafe { CStr::from_ptr(ffi::sqlite3_errmsg(db)) }
        .to_string_lossy()
        .into_owned()
}

/// Writes the failure of `code` on the connection as a kind and message.
///
/// # Safety
///
/// `db` must be an open connection; `kind` and `detail` writable.
unsafe fn failure(
    db: *mut ffi::sqlite3,
    code: c_int,
    prepare: bool,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) {
    let what = match code & 0xff {
        ffi::SQLITE_CONSTRAINT => "constraint",
        ffi::SQLITE_BUSY | ffi::SQLITE_LOCKED => "busy",
        ffi::SQLITE_CANTOPEN => "cant_open",
        ffi::SQLITE_ERROR if prepare => "invalid",
        _ => "other",
    };
    // SAFETY: the caller guarantees all three
    unsafe { fail(kind, detail, what, &message(db)) }
}

/// `sqlite_open`: the database file, made when it isn't there (`:memory:`
/// for one in memory only); its number, 0 when it failed.
///
/// # Safety
///
/// `path` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_sqlite_open(
    path: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> i64 {
    // SAFETY: the caller guarantees all three
    unsafe {
        let Ok(path) = CString::new(string(path)) else {
            fail(kind, detail, "cant_open", "a path can't hold a NUL");
            return 0;
        };
        let mut db = std::ptr::null_mut();
        let flags =
            ffi::SQLITE_OPEN_READWRITE | ffi::SQLITE_OPEN_CREATE | ffi::SQLITE_OPEN_FULLMUTEX;
        let code = ffi::sqlite3_open_v2(path.as_ptr(), &mut db, flags, std::ptr::null());
        if code != ffi::SQLITE_OK {
            let about = if db.is_null() {
                CStr::from_ptr(ffi::sqlite3_errstr(code))
                    .to_string_lossy()
                    .into_owned()
            } else {
                message(db)
            };
            ffi::sqlite3_close(db);
            fail(kind, detail, "cant_open", &about);
            return 0;
        }
        let id = NEXT.fetch_add(1, Ordering::Relaxed);
        connections().insert(id, Connection(db));
        id
    }
}

/// `sqlite_close`: closes the connection and any statement still open on
/// it; closing it again does nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_close(id: i64) {
    let Some(connection) = connections().remove(&id) else {
        return;
    };
    let mut open = statements();
    let finished: Vec<i64> = open
        .iter()
        .filter(|(_, statement)| statement.connection == id)
        .map(|(number, _)| *number)
        .collect();
    for number in finished {
        if let Some(statement) = open.remove(&number) {
            // SAFETY: a statement prepared on this connection, finalized once
            unsafe { ffi::sqlite3_finalize(statement.handle) };
        }
    }
    // SAFETY: an open connection, closed once
    unsafe { ffi::sqlite3_close(connection.0) };
}

/// `sqlite_exec`: runs SQL that may hold several statements.
///
/// # Safety
///
/// `sql` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_sqlite_exec(
    id: i64,
    sql: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) {
    let db = connection(id);
    // SAFETY: the caller guarantees all three
    unsafe {
        if db.is_null() {
            fail(kind, detail, "other", "this database is closed");
            return;
        }
        let Ok(sql) = CString::new(string(sql)) else {
            fail(kind, detail, "invalid", "SQL can't hold a NUL");
            return;
        };
        let code = ffi::sqlite3_exec(
            db,
            sql.as_ptr(),
            None,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        );
        if code != ffi::SQLITE_OK {
            failure(db, code, true, kind, detail);
        }
    }
}

/// `sqlite_prepare`: one statement, its number (0 when it failed).
///
/// # Safety
///
/// `sql` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_sqlite_prepare(
    id: i64,
    sql: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> i64 {
    let db = connection(id);
    // SAFETY: the caller guarantees all three
    unsafe {
        if db.is_null() {
            fail(kind, detail, "other", "this database is closed");
            return 0;
        }
        let sql = text::bytes(sql);
        let Ok(length) = c_int::try_from(sql.len()) else {
            fail(kind, detail, "invalid", "the SQL is too long");
            return 0;
        };
        let mut handle = std::ptr::null_mut();
        let code = ffi::sqlite3_prepare_v2(
            db,
            sql.as_ptr().cast(),
            length,
            &mut handle,
            std::ptr::null_mut(),
        );
        if code != ffi::SQLITE_OK {
            ffi::sqlite3_finalize(handle);
            failure(db, code, true, kind, detail);
            return 0;
        }
        if handle.is_null() {
            fail(kind, detail, "invalid", "the SQL holds no statement");
            return 0;
        }
        let number = NEXT.fetch_add(1, Ordering::Relaxed);
        statements().insert(
            number,
            Statement {
                handle,
                connection: id,
            },
        );
        number
    }
}

/// `sqlite_parameter_count`: how many `?` the statement has.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_parameter_count(id: i64) -> i64 {
    // SAFETY: a live statement or null, which SQLite answers with 0
    i64::from(unsafe { ffi::sqlite3_bind_parameter_count(statement(id)) })
}

fn place(at: i64) -> c_int {
    c_int::try_from(at).unwrap_or(0)
}

/// `sqlite_bind_null`: binds NULL at the place, counting from 1.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_bind_null(id: i64, at: i64) {
    // SAFETY: a live statement or null, which SQLite refuses
    unsafe { ffi::sqlite3_bind_null(statement(id), place(at)) };
}

/// `sqlite_bind_int`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_bind_int(id: i64, at: i64, value: i64) {
    // SAFETY: as for bind_null
    unsafe { ffi::sqlite3_bind_int64(statement(id), place(at), value) };
}

/// `sqlite_bind_float`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_bind_float(id: i64, at: i64, value: f64) {
    // SAFETY: as for bind_null
    unsafe { ffi::sqlite3_bind_double(statement(id), place(at), value) };
}

/// `sqlite_bind_text` and `sqlite_bind_bytes`: SQLite copies the bytes.
///
/// # Safety
///
/// `value` must point to a live text (or bytes).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_sqlite_bind_bytes(
    id: i64,
    at: i64,
    value: *const Text,
    is_text: bool,
) {
    // SAFETY: the caller guarantees a live block; a slice's pointer is never
    // null, so empty bytes bind as empty rather than as NULL
    unsafe {
        let content = text::bytes(value);
        let length = content.len() as u64;
        if is_text {
            ffi::sqlite3_bind_text64(
                statement(id),
                place(at),
                content.as_ptr().cast(),
                length,
                ffi::SQLITE_TRANSIENT(),
                ffi::SQLITE_UTF8 as u8,
            );
        } else {
            ffi::sqlite3_bind_blob64(
                statement(id),
                place(at),
                content.as_ptr().cast(),
                length,
                ffi::SQLITE_TRANSIENT(),
            );
        }
    }
}

/// `sqlite_step`: true when there is a row to read, false once the
/// statement is done.
///
/// # Safety
///
/// `kind` and `detail` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_sqlite_step(
    id: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> bool {
    let (handle, db) = match statements().get(&id) {
        Some(found) => (found.handle, connection(found.connection)),
        None => (std::ptr::null_mut(), std::ptr::null_mut()),
    };
    // SAFETY: the caller guarantees both pointers; the statement and its
    // connection are live when found
    unsafe {
        if handle.is_null() || db.is_null() {
            fail(kind, detail, "other", "this statement is finished");
            return false;
        }
        match ffi::sqlite3_step(handle) {
            ffi::SQLITE_ROW => true,
            ffi::SQLITE_DONE => false,
            code => {
                failure(db, code, false, kind, detail);
                false
            }
        }
    }
}

/// `sqlite_column_count`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_count(id: i64) -> i64 {
    // SAFETY: a live statement or null, which SQLite answers with 0
    i64::from(unsafe { ffi::sqlite3_column_count(statement(id)) })
}

/// `sqlite_column_name`: the column's name, counting from 0, as a new text.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_name(id: i64, at: i64) -> *mut Text {
    // SAFETY: a live statement; SQLite gives a NUL-terminated name, or null
    // for a column that isn't there
    unsafe {
        let name = ffi::sqlite3_column_name(statement(id), place(at));
        text::make(if name.is_null() {
            &[]
        } else {
            CStr::from_ptr(name).to_bytes()
        })
    }
}

/// `sqlite_column_kind`: 1 an int, 2 a float, 3 text, 4 bytes, 5 null.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_kind(id: i64, at: i64) -> i64 {
    // SAFETY: a live statement on a row
    i64::from(unsafe { ffi::sqlite3_column_type(statement(id), place(at)) })
}

/// `sqlite_column_int`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_int(id: i64, at: i64) -> i64 {
    // SAFETY: as for column_kind
    unsafe { ffi::sqlite3_column_int64(statement(id), place(at)) }
}

/// `sqlite_column_float`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_float(id: i64, at: i64) -> f64 {
    // SAFETY: as for column_kind
    unsafe { ffi::sqlite3_column_double(statement(id), place(at)) }
}

/// `sqlite_column_text` and `sqlite_column_bytes`: the column's bytes as a
/// new text (or bytes, the same block).
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_column_bytes(id: i64, at: i64, is_text: bool) -> *mut Text {
    let handle = statement(id);
    // SAFETY: a live statement on a row; the pointer is read before its
    // length, as SQLite asks, and is valid until the next step
    unsafe {
        let start: *const u8 = if is_text {
            ffi::sqlite3_column_text(handle, place(at))
        } else {
            ffi::sqlite3_column_blob(handle, place(at)).cast()
        };
        let length = usize::try_from(ffi::sqlite3_column_bytes(handle, place(at))).unwrap_or(0);
        text::make(if start.is_null() || length == 0 {
            &[]
        } else {
            std::slice::from_raw_parts(start, length)
        })
    }
}

/// `sqlite_finalize`: finishes the statement; finishing it again does
/// nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_finalize(id: i64) {
    if let Some(statement) = statements().remove(&id) {
        // SAFETY: a live statement, finalized once
        unsafe { ffi::sqlite3_finalize(statement.handle) };
    }
}

/// `sqlite_changes`: the rows the last insert, update or delete changed.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_changes(id: i64) -> i64 {
    let db = connection(id);
    if db.is_null() {
        return 0;
    }
    // SAFETY: an open connection
    unsafe { ffi::sqlite3_changes64(db) }
}

/// `sqlite_last_id`: the last row inserted's id.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_sqlite_last_id(id: i64) -> i64 {
    let db = connection(id);
    if db.is_null() {
        return 0;
    }
    // SAFETY: an open connection
    unsafe { ffi::sqlite3_last_insert_rowid(db) }
}

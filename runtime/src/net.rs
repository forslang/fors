//! `std.system`'s TCP primitives, which `std.http` is written over in Fors,
//! as the VM's `Sockets` gives them: listeners and connections are numbers
//! that never leave the standard library, a connection keeps what it read
//! past a delimiter for the next read, and each one a server accepts waits
//! at most ten seconds for the other side, so a client that stops sending
//! can't hold up a server that handles one request at a time; one the
//! client opens waits thirty. A client's connection may be TLS (rustls, with
//! Mozilla's root certificates), read and written as any other. A failure
//! is a kind (`in_use`, `not_allowed`, `not_found`, `refused`, `timed_out`,
//! `tls`, `too_large` or `other`) and a detail, written through two out
//! pointers as for the file primitives.

use std::collections::HashMap;
use std::io::{ErrorKind, Read, Write};
use std::net::{TcpListener, TcpStream, ToSocketAddrs};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Arc, LazyLock, Mutex};
use std::time::Duration;

use rustls::pki_types::ServerName;
use rustls::{ClientConfig, ClientConnection, RootCertStore, StreamOwned};

use crate::system::{fail, string};
use crate::text::{self, Text};

const TIMEOUT: Duration = Duration::from_secs(10);

const CLIENT_TIMEOUT: Duration = Duration::from_secs(30);

/// What a connection reads and writes through: the socket, or TLS over it.
trait Stream: Read + Write + Send {}

impl<T: Read + Write + Send> Stream for T {}

struct Connection {
    stream: Box<dyn Stream>,
    /// The socket itself, to shut down when closing.
    socket: TcpStream,
    buffer: Vec<u8>,
}

impl Connection {
    fn new(stream: Box<dyn Stream>, socket: TcpStream) -> Connection {
        Connection {
            stream,
            socket,
            buffer: Vec::new(),
        }
    }
}

/// How a client's TLS connections check the server: Mozilla's root
/// certificates, ring's cryptography.
static CLIENT_CONFIG: LazyLock<Arc<ClientConfig>> = LazyLock::new(|| {
    let roots = RootCertStore {
        roots: webpki_roots::TLS_SERVER_ROOTS.to_vec(),
    };
    let config =
        ClientConfig::builder_with_provider(Arc::new(rustls::crypto::ring::default_provider()))
            .with_safe_default_protocol_versions()
            .expect("ring supports the default protocol versions")
            .with_root_certificates(roots)
            .with_no_client_auth();
    Arc::new(config)
});

static LISTENERS: LazyLock<Mutex<HashMap<i64, TcpListener>>> = LazyLock::new(Mutex::default);

static CONNECTIONS: LazyLock<Mutex<HashMap<i64, Connection>>> = LazyLock::new(Mutex::default);

static NEXT: AtomicI64 = AtomicI64::new(1);

/// An I/O error as the kinds above.
///
/// # Safety
///
/// Both pointers must be writable.
unsafe fn io_failure(kind: *mut *mut Text, detail: *mut *mut Text, error: &std::io::Error) {
    let what = match error.kind() {
        ErrorKind::AddrInUse => "in_use",
        ErrorKind::PermissionDenied => "not_allowed",
        ErrorKind::ConnectionRefused => "refused",
        ErrorKind::TimedOut | ErrorKind::WouldBlock => "timed_out",
        _ => "other",
    };
    // SAFETY: the caller guarantees both
    unsafe { fail(kind, detail, what, &error.to_string()) }
}

/// `tcp_listen`: a listener on the host and port, its number (0 when it
/// failed).
///
/// # Safety
///
/// `host` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_listen(
    host: *const Text,
    port: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> i64 {
    // SAFETY: the caller guarantees all three
    unsafe {
        let Ok(port) = u16::try_from(port) else {
            fail(kind, detail, "other", &format!("{port} is not a port"));
            return 0;
        };
        let address = (string(host), port)
            .to_socket_addrs()
            .map(|mut all| all.next());
        let listened = match address {
            Ok(Some(address)) => TcpListener::bind(address),
            Ok(None) => Err(std::io::Error::new(ErrorKind::NotFound, "no such host")),
            Err(error) => Err(error),
        };
        match listened {
            Ok(listener) => {
                let id = NEXT.fetch_add(1, Ordering::Relaxed);
                LISTENERS.lock().expect("not poisoned").insert(id, listener);
                id
            }
            Err(error) => {
                io_failure(kind, detail, &error);
                0
            }
        }
    }
}

/// `tcp_port`: the port the listener listens on.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_port(listener: i64) -> i64 {
    LISTENERS
        .lock()
        .expect("not poisoned")
        .get(&listener)
        .and_then(|listener| listener.local_addr().ok())
        .map_or(0, |address| i64::from(address.port()))
}

/// `tcp_accept`: the next connection to the listener, its number (0 when
/// it failed).
///
/// # Safety
///
/// `kind` and `detail` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_accept(
    listener: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> i64 {
    // the listener is cloned so the lock isn't held while waiting
    let found = LISTENERS
        .lock()
        .expect("not poisoned")
        .get(&listener)
        .map(TcpListener::try_clone);
    let accepted = match found {
        Some(Ok(listener)) => listener.accept().map(|(stream, _)| stream),
        Some(Err(error)) => Err(error),
        None => Err(std::io::Error::other("no such listener")),
    };
    let accepted = accepted.and_then(|stream| {
        stream.set_read_timeout(Some(TIMEOUT))?;
        stream.set_write_timeout(Some(TIMEOUT))?;
        stream.set_nodelay(true)?;
        let socket = stream.try_clone()?;
        Ok(Connection::new(Box::new(stream), socket))
    });
    match accepted {
        Ok(connection) => keep(connection),
        Err(error) => {
            // SAFETY: the caller guarantees both
            unsafe { io_failure(kind, detail, &error) };
            0
        }
    }
}

/// Keeps a connection, giving its number.
fn keep(connection: Connection) -> i64 {
    let id = NEXT.fetch_add(1, Ordering::Relaxed);
    CONNECTIONS
        .lock()
        .expect("not poisoned")
        .insert(id, connection);
    id
}

/// A client's socket to the host and port, trying each address it names,
/// or the kind and detail of why not.
fn connect(host: &str, port: i64) -> Result<TcpStream, (&'static str, String)> {
    let Ok(port) = u16::try_from(port) else {
        return Err(("other", format!("{port} is not a port")));
    };
    let Ok(addresses) = (host, port).to_socket_addrs() else {
        return Err(("not_found", host.to_owned()));
    };
    let mut last = None;
    for address in addresses {
        match TcpStream::connect_timeout(&address, CLIENT_TIMEOUT) {
            Ok(stream) => {
                let ready = stream
                    .set_read_timeout(Some(CLIENT_TIMEOUT))
                    .and_then(|()| stream.set_write_timeout(Some(CLIENT_TIMEOUT)))
                    .and_then(|()| stream.set_nodelay(true));
                return match ready {
                    Ok(()) => Ok(stream),
                    Err(error) => Err(("other", error.to_string())),
                };
            }
            Err(error) => last = Some(error),
        }
    }
    Err(match last {
        Some(error) if error.kind() == ErrorKind::ConnectionRefused => {
            ("refused", error.to_string())
        }
        Some(error) if matches!(error.kind(), ErrorKind::TimedOut | ErrorKind::WouldBlock) => {
            ("timed_out", error.to_string())
        }
        Some(error) => ("other", error.to_string()),
        None => ("not_found", host.to_owned()),
    })
}

/// A client's connection, TLS when `secure`, its handshake done before it
/// is kept, so a certificate that isn't trusted fails here.
fn open(host: &str, port: i64, secure: bool) -> Result<i64, (&'static str, String)> {
    let socket = connect(host, port)?;
    let shut = socket
        .try_clone()
        .map_err(|error| ("other", error.to_string()))?;
    if !secure {
        return Ok(keep(Connection::new(Box::new(socket), shut)));
    }
    let name = ServerName::try_from(host.to_owned()).map_err(|error| ("tls", error.to_string()))?;
    let client = ClientConnection::new(CLIENT_CONFIG.clone(), name)
        .map_err(|error| ("tls", error.to_string()))?;
    let mut tls = StreamOwned::new(client, socket);
    while tls.conn.is_handshaking() {
        tls.conn
            .complete_io(&mut tls.sock)
            .map_err(|error| ("tls", error.to_string()))?;
    }
    Ok(keep(Connection::new(Box::new(tls), shut)))
}

/// `tcp_connect` (`secure` false) and `tls_connect` (true): a connection to
/// the host and port, its number (0 when it failed).
///
/// # Safety
///
/// `host` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_connect(
    host: *const Text,
    port: i64,
    secure: bool,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> i64 {
    // SAFETY: the caller guarantees all three
    unsafe {
        match open(string(host), port, secure) {
            Ok(id) => id,
            Err((what, about)) => {
                fail(kind, detail, what, &about);
                0
            }
        }
    }
}

/// Reads more into the connection's buffer: false when it has ended (a TLS
/// server closing without saying so ends it too, as browsers take it).
fn receive(connection: &mut Connection) -> std::io::Result<bool> {
    let mut chunk = [0u8; 8192];
    let read = match connection.stream.read(&mut chunk) {
        Err(error) if error.kind() == ErrorKind::UnexpectedEof => 0,
        other => other?,
    };
    connection.buffer.extend_from_slice(&chunk[..read]);
    Ok(read > 0)
}

/// The first `count` bytes of the buffer as a new text (bytes that aren't
/// UTF-8 as U+FFFD), taken out of it.
fn take(connection: &mut Connection, count: usize) -> *mut Text {
    let taken: Vec<u8> = connection.buffer.drain(..count).collect();
    text::make(String::from_utf8_lossy(&taken).as_bytes())
}

/// Runs `read` on the connection, or fails when there is none.
///
/// # Safety
///
/// `kind` and `detail` must be writable.
unsafe fn with_connection(
    connection: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
    read: impl FnOnce(&mut Connection) -> std::io::Result<Result<*mut Text, String>>,
) -> *mut Text {
    let mut connections = CONNECTIONS.lock().expect("not poisoned");
    let result = match connections.get_mut(&connection) {
        Some(found) => read(found),
        None => Err(std::io::Error::other("this connection is closed")),
    };
    // SAFETY: the caller guarantees both
    unsafe {
        match result {
            Ok(Ok(text)) => text,
            Ok(Err(message)) => {
                fail(kind, detail, "too_large", &message);
                std::ptr::null_mut()
            }
            Err(error) => {
                io_failure(kind, detail, &error);
                std::ptr::null_mut()
            }
        }
    }
}

/// `tcp_read_until`: what the connection sends up to and including the
/// delimiter, null when it ends first (or failed, with `kind` set).
///
/// # Safety
///
/// `delimiter` must point to a live text; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_read_until(
    connection: i64,
    delimiter: *const Text,
    limit: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let delimiter = unsafe { text::bytes(delimiter) }.to_vec();
    let limit = usize::try_from(limit).unwrap_or(0);
    // SAFETY: the caller guarantees both
    unsafe {
        with_connection(connection, kind, detail, |found| {
            let mut searched = 0;
            loop {
                let window = &found.buffer[searched..];
                if let Some(at) = window
                    .windows(delimiter.len().max(1))
                    .position(|part| part == delimiter.as_slice())
                {
                    return Ok(Ok(take(found, searched + at + delimiter.len())));
                }
                if found.buffer.len() >= limit {
                    return Ok(Err(format!("more than {limit} bytes before the end")));
                }
                searched = found
                    .buffer
                    .len()
                    .saturating_sub(delimiter.len().saturating_sub(1));
                if !receive(found)? {
                    return Ok(Ok(std::ptr::null_mut()));
                }
            }
        })
    }
}

/// `tcp_read_exact`: exactly `count` bytes the connection sends, as they are
/// (bytes have text's layout), null when it ends first (or failed, with
/// `kind` set).
///
/// # Safety
///
/// `kind` and `detail` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_read_exact(
    connection: i64,
    count: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut Text {
    let count = usize::try_from(count).unwrap_or(0);
    // SAFETY: the caller guarantees both
    unsafe {
        with_connection(connection, kind, detail, |found| {
            while found.buffer.len() < count {
                if !receive(found)? {
                    return Ok(Ok(std::ptr::null_mut()));
                }
            }
            let taken: Vec<u8> = found.buffer.drain(..count).collect();
            Ok(Ok(text::make(&taken)))
        })
    }
}

/// `tcp_read_all`: everything the connection sends until it ends.
///
/// # Safety
///
/// `kind` and `detail` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_read_all(
    connection: i64,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) -> *mut Text {
    // SAFETY: the caller guarantees both
    unsafe {
        with_connection(connection, kind, detail, |found| {
            while receive(found)? {}
            let taken = std::mem::take(&mut found.buffer);
            Ok(Ok(text::make(&taken)))
        })
    }
}

/// `tcp_write`: sends the bytes.
///
/// # Safety
///
/// `content` must point to live bytes; `kind` and `detail` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_write(
    connection: i64,
    content: *const Text,
    kind: *mut *mut Text,
    detail: *mut *mut Text,
) {
    // SAFETY: the caller guarantees a live text and both pointers
    unsafe {
        let bytes = text::bytes(content);
        with_connection(connection, kind, detail, |found| {
            found.stream.write_all(bytes)?;
            found.stream.flush()?;
            Ok(Ok(std::ptr::null_mut()))
        });
    }
}

/// `tcp_close`: closes the connection; again, or one there isn't, does
/// nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_close(connection: i64) {
    if let Some(found) = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .remove(&connection)
    {
        let _ = found.socket.shutdown(std::net::Shutdown::Both);
    }
}

/// `percent_decode`: each `%XX` as the byte it names, read as UTF-8; null
/// when a `%` isn't followed by two hex digits or the bytes aren't UTF-8.
///
/// # Safety
///
/// `content` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_percent_decode(content: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let plain = unsafe { text::bytes(content) };
    let mut bytes = Vec::with_capacity(plain.len());
    let mut at = 0;
    while at < plain.len() {
        if plain[at] != b'%' {
            bytes.push(plain[at]);
            at += 1;
            continue;
        }
        let digits = plain.get(at + 1..at + 3).and_then(|pair| {
            std::str::from_utf8(pair)
                .ok()
                .filter(|pair| pair.bytes().all(|b| b.is_ascii_hexdigit()))
                .and_then(|pair| u8::from_str_radix(pair, 16).ok())
        });
        match digits {
            Some(byte) => bytes.push(byte),
            None => return std::ptr::null_mut(),
        }
        at += 3;
    }
    match String::from_utf8(bytes) {
        Ok(decoded) => text::make(decoded.as_bytes()),
        Err(_) => std::ptr::null_mut(),
    }
}

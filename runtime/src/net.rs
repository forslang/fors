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
//!
//! Sockets never block a thread: they are non-blocking (mio), and one
//! poller thread watches them all; a read, write, accept or connect that
//! would block waits for the poller instead (see the tasks module), so a
//! task waiting on a socket lets its worker run other tasks, and is
//! cancelled there. TLS (rustls) reads and writes through the same
//! waiting socket.

use std::collections::HashMap;
use std::io::{ErrorKind, Read, Write};
use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicI64, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, LazyLock, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

use mio::net::{TcpListener, TcpStream};
use mio::{Events, Interest, Poll, Registry, Token};
use rustls::pki_types::ServerName;
use rustls::{ClientConfig, ClientConnection, RootCertStore, StreamOwned};

use crate::system::{fail, string};
use crate::tasks::{IoSource, IoWait};
use crate::text::{self, Text};

const TIMEOUT: Duration = Duration::from_secs(10);

const CLIENT_TIMEOUT: Duration = Duration::from_secs(30);

// The poller

struct Poller {
    registry: Registry,
    sources: Mutex<HashMap<usize, Weak<IoSource>>>,
    next: AtomicUsize,
}

fn poller() -> &'static Poller {
    static POLLER: OnceLock<Poller> = OnceLock::new();
    POLLER.get_or_init(|| {
        let poll = Poll::new().expect("the system's poller can be made");
        let registry = poll.registry().try_clone().expect("a poller can be shared");
        std::thread::Builder::new()
            .name("fors poller".into())
            .spawn(move || run_poller(poll))
            .expect("the poller's thread can be started");
        Poller {
            registry,
            sources: Mutex::new(HashMap::new()),
            next: AtomicUsize::new(1),
        }
    })
}

fn run_poller(mut poll: Poll) {
    let mut events = Events::with_capacity(256);
    loop {
        if let Err(error) = poll.poll(&mut events, None) {
            if error.kind() == ErrorKind::Interrupted {
                continue;
            }
            panic!("the system's poller failed: {error}");
        }
        for event in &events {
            let source = poller()
                .sources
                .lock()
                .expect("not poisoned")
                .get(&event.token().0)
                .and_then(Weak::upgrade);
            if let Some(source) = source {
                let gone = event.is_error() || event.is_read_closed() || event.is_write_closed();
                source.ready(event.is_readable() || gone, event.is_writable() || gone);
            }
        }
    }
}

/// Watches a socket, giving what tasks wait on it through and its token.
fn watch(socket: &mut impl mio::event::Source) -> std::io::Result<(Arc<IoSource>, Token)> {
    let poller = poller();
    let token = Token(poller.next.fetch_add(1, Ordering::Relaxed));
    let source = IoSource::new();
    poller
        .sources
        .lock()
        .expect("not poisoned")
        .insert(token.0, Arc::downgrade(&source));
    poller
        .registry
        .register(socket, token, Interest::READABLE | Interest::WRITABLE)?;
    Ok((source, token))
}

fn unwatch(socket: &mut impl mio::event::Source, token: Token) {
    let poller = poller();
    let _ = poller.registry.deregister(socket);
    poller
        .sources
        .lock()
        .expect("not poisoned")
        .remove(&token.0);
}

/// Runs `attempt` until it doesn't block, waiting on the socket between
/// tries; until `deadline` at most.
fn retry<T>(
    source: &IoSource,
    writable: bool,
    deadline: Option<Instant>,
    mut attempt: impl FnMut() -> std::io::Result<T>,
) -> std::io::Result<T> {
    loop {
        let seen = source.seen(writable);
        match attempt() {
            Err(error) if error.kind() == ErrorKind::WouldBlock => {}
            Err(error) if error.kind() == ErrorKind::Interrupted => continue,
            other => return other,
        }
        match crate::tasks::wait_io(source, writable, seen, deadline) {
            IoWait::Ready => {}
            IoWait::TimedOut => return Err(std::io::Error::new(ErrorKind::TimedOut, "timed out")),
            IoWait::Cancelled => return Err(std::io::Error::other("the task was cancelled")),
        }
    }
}

// Sockets

/// A connection's socket: reading and writing it wait (up to its timeout)
/// rather than block.
struct Socket {
    stream: TcpStream,
    source: Arc<IoSource>,
    token: Token,
    /// How long a read or write waits, in milliseconds; 0 for no limit.
    timeout: AtomicU64,
}

impl Socket {
    fn new(mut stream: TcpStream, timeout: Duration) -> std::io::Result<Socket> {
        let (source, token) = watch(&mut stream)?;
        let _ = stream.set_nodelay(true);
        Ok(Socket {
            stream,
            source,
            token,
            timeout: AtomicU64::new(u64::try_from(timeout.as_millis()).unwrap_or(u64::MAX)),
        })
    }

    fn deadline(&self) -> Option<Instant> {
        match self.timeout.load(Ordering::Relaxed) {
            0 => None,
            millis => Some(Instant::now() + Duration::from_millis(millis)),
        }
    }
}

impl Drop for Socket {
    fn drop(&mut self) {
        unwatch(&mut self.stream, self.token);
    }
}

/// Reads and writes a shared socket, waiting as above: what a connection
/// (TLS over it, or the socket itself) reads and writes through.
#[derive(Clone)]
struct Waiting(Arc<Socket>);

impl Read for Waiting {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        let socket = &self.0;
        retry(&socket.source, false, socket.deadline(), || {
            (&socket.stream).read(buffer)
        })
    }
}

impl Write for Waiting {
    fn write(&mut self, buffer: &[u8]) -> std::io::Result<usize> {
        let socket = &self.0;
        retry(&socket.source, true, socket.deadline(), || {
            (&socket.stream).write(buffer)
        })
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

/// What a connection reads and writes through: the socket, or TLS over it.
trait Stream: Read + Write + Send {}

impl<T: Read + Write + Send> Stream for T {}

struct Connection {
    stream: Box<dyn Stream>,
    /// The socket itself, to shut down when closing.
    socket: Arc<Socket>,
    buffer: Vec<u8>,
}

impl Connection {
    fn new(stream: Box<dyn Stream>, socket: Arc<Socket>) -> Connection {
        Connection {
            stream,
            socket,
            buffer: Vec::new(),
        }
    }
}

struct Listener {
    socket: TcpListener,
    source: Arc<IoSource>,
    token: Token,
}

impl Drop for Listener {
    fn drop(&mut self) {
        unwatch(&mut self.socket, self.token);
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

static LISTENERS: LazyLock<Mutex<HashMap<i64, Arc<Listener>>>> = LazyLock::new(Mutex::default);

/// Each connection behind a lock of its own, so one task waiting on its
/// connection doesn't hold up the others.
static CONNECTIONS: LazyLock<Mutex<HashMap<i64, Arc<Mutex<Connection>>>>> =
    LazyLock::new(Mutex::default);

/// Plain connections' sockets, to write through without taking the
/// connection's own lock, which a task waiting to read from it holds: so
/// one task can send on a connection while another waits for what comes in.
static WRITERS: LazyLock<Mutex<HashMap<i64, Arc<Mutex<Waiting>>>>> = LazyLock::new(Mutex::default);

/// The connections a listener accepted, by number, with their sockets: what
/// a stop shuts the reading side of (see crate::stop).
static SERVED: LazyLock<Mutex<HashMap<i64, Arc<Socket>>>> = LazyLock::new(Mutex::default);

/// Whether the program is serving: it has a listener open.
pub(crate) fn serving() -> bool {
    !LISTENERS.lock().expect("not poisoned").is_empty()
}

/// Stops serving (after crate::stop says the program is stopping): accepts
/// waiting on the listeners go on and find it is, and the connections they
/// accepted can't be read any more, so one waiting for its next request
/// ends; one in the middle of a request has read it and still writes its
/// answer.
pub(crate) fn stop() {
    let listeners: Vec<Arc<Listener>> = LISTENERS
        .lock()
        .expect("not poisoned")
        .values()
        .cloned()
        .collect();
    for listener in listeners {
        listener.source.ready(true, false);
    }
    let served: Vec<Arc<Socket>> = SERVED
        .lock()
        .expect("not poisoned")
        .values()
        .cloned()
        .collect();
    for socket in served {
        shut_reading(&socket);
    }
}

/// Shuts the socket's reading side, and wakes a read waiting on it.
fn shut_reading(socket: &Socket) {
    let _ = socket.stream.shutdown(std::net::Shutdown::Read);
    socket.source.ready(true, false);
}

/// The error an accept gives once the program is stopping.
fn stopping_error() -> std::io::Error {
    std::io::Error::other("the program is stopping")
}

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

/// The addresses a host and port name, looked up without blocking a
/// worker.
fn addresses(host: &str, port: u16) -> std::io::Result<Vec<SocketAddr>> {
    let host = host.to_owned();
    crate::tasks::outside(move || {
        (host.as_str(), port)
            .to_socket_addrs()
            .map(Iterator::collect)
    })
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
        let listened = match addresses(string(host), port).map(|all| all.into_iter().next()) {
            Ok(Some(address)) => TcpListener::bind(address),
            Ok(None) => Err(std::io::Error::new(ErrorKind::NotFound, "no such host")),
            Err(error) => Err(error),
        };
        let watched = listened.and_then(|mut socket| {
            let (source, token) = watch(&mut socket)?;
            Ok(Listener {
                socket,
                source,
                token,
            })
        });
        match watched {
            Ok(listener) => {
                let id = NEXT.fetch_add(1, Ordering::Relaxed);
                LISTENERS
                    .lock()
                    .expect("not poisoned")
                    .insert(id, Arc::new(listener));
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
        .and_then(|listener| listener.socket.local_addr().ok())
        .map_or(0, |address| i64::from(address.port()))
}

/// `tcp_peer`: the address of the connection's other end (`203.0.113.7`,
/// `2001:db8::1`; an IPv4 address mapped into IPv6 written as IPv4), empty
/// when it isn't known.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_peer(connection: i64) -> *mut Text {
    let served = SERVED.lock().expect("not poisoned").get(&connection).cloned();
    let socket = served.or_else(|| {
        CONNECTIONS
            .lock()
            .expect("not poisoned")
            .get(&connection)
            .cloned()
            .map(|found| found.lock().expect("not poisoned").socket.clone())
    });
    let address = socket
        .and_then(|socket| socket.stream.peer_addr().ok())
        .map(|address| address.ip().to_canonical().to_string())
        .unwrap_or_default();
    text::make(address.as_bytes())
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
    let found = LISTENERS
        .lock()
        .expect("not poisoned")
        .get(&listener)
        .cloned();
    let stopping = crate::stop::fors_sys_stopping;
    let accepted = match found {
        Some(_) if stopping() => Err(stopping_error()),
        Some(listener) => retry(&listener.source, false, None, || {
            if stopping() {
                return Err(stopping_error());
            }
            listener.socket.accept()
        })
        .map(|(stream, _)| stream),
        None => Err(std::io::Error::other("no such listener")),
    };
    let accepted = accepted.and_then(|stream| {
        let socket = Arc::new(Socket::new(stream, TIMEOUT)?);
        Ok(Connection::new(Box::new(Waiting(socket.clone())), socket))
    });
    match accepted {
        Ok(connection) => {
            let socket = connection.socket.clone();
            let id = keep(connection, true);
            SERVED
                .lock()
                .expect("not poisoned")
                .insert(id, socket.clone());
            // a stop that came while this one was being accepted
            if stopping() {
                shut_reading(&socket);
            }
            id
        }
        Err(_) if stopping() => {
            // SAFETY: the caller guarantees both
            unsafe { fail(kind, detail, "stopping", "the program is stopping") };
            0
        }
        Err(error) => {
            // SAFETY: the caller guarantees both
            unsafe { io_failure(kind, detail, &error) };
            0
        }
    }
}

/// Keeps a connection, giving its number; a `plain` one (not TLS) can also
/// be written to while it is being read.
fn keep(connection: Connection, plain: bool) -> i64 {
    let id = NEXT.fetch_add(1, Ordering::Relaxed);
    if plain {
        WRITERS
            .lock()
            .expect("not poisoned")
            .insert(id, Arc::new(Mutex::new(Waiting(connection.socket.clone()))));
    }
    CONNECTIONS
        .lock()
        .expect("not poisoned")
        .insert(id, Arc::new(Mutex::new(connection)));
    id
}

/// Connects to one address, waiting (up to the client's timeout) for it.
fn connect_to(address: SocketAddr) -> std::io::Result<Arc<Socket>> {
    let stream = TcpStream::connect(address)?;
    let socket = Arc::new(Socket::new(stream, CLIENT_TIMEOUT)?);
    let deadline = Some(Instant::now() + CLIENT_TIMEOUT);
    retry(&socket.source, true, deadline, || {
        // Nothing is known until the socket is first writable (connected,
        // or failed): on Windows a connection still being made already
        // has its peer's address, so `peer_addr` alone would take it as made.
        if socket.source.seen(true) == 0 {
            return Err(std::io::Error::from(ErrorKind::WouldBlock));
        }
        if let Some(error) = socket.stream.take_error()? {
            return Err(error);
        }
        match socket.stream.peer_addr() {
            Ok(_) => Ok(()),
            Err(error) if error.kind() == ErrorKind::NotConnected => {
                Err(std::io::Error::from(ErrorKind::WouldBlock))
            }
            Err(error) => Err(error),
        }
    })?;
    Ok(socket)
}

/// A client's socket to the host and port, trying each address it names,
/// or the kind and detail of why not.
fn connect(host: &str, port: i64) -> Result<Arc<Socket>, (&'static str, String)> {
    let Ok(port) = u16::try_from(port) else {
        return Err(("other", format!("{port} is not a port")));
    };
    let Ok(addresses) = addresses(host, port) else {
        return Err(("not_found", host.to_owned()));
    };
    let mut last = None;
    for address in addresses {
        match connect_to(address) {
            Ok(socket) => return Ok(socket),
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
    if !secure {
        return Ok(keep(
            Connection::new(Box::new(Waiting(socket.clone())), socket),
            true,
        ));
    }
    let name = ServerName::try_from(host.to_owned()).map_err(|error| ("tls", error.to_string()))?;
    let client = ClientConnection::new(CLIENT_CONFIG.clone(), name)
        .map_err(|error| ("tls", error.to_string()))?;
    let mut tls = StreamOwned::new(client, Waiting(socket.clone()));
    while tls.conn.is_handshaking() {
        tls.conn
            .complete_io(&mut tls.sock)
            .map_err(|error| ("tls", error.to_string()))?;
    }
    Ok(keep(Connection::new(Box::new(tls), socket), false))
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
    let found = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .get(&connection)
        .cloned();
    let result = match found {
        Some(found) => read(&mut found.lock().expect("not poisoned")),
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
        let writer = WRITERS
            .lock()
            .expect("not poisoned")
            .get(&connection)
            .cloned();
        if let Some(writer) = writer {
            let mut writer = writer.lock().expect("not poisoned");
            if let Err(error) = writer.write_all(bytes) {
                io_failure(kind, detail, &error);
            }
            return;
        }
        with_connection(connection, kind, detail, |found| {
            found.stream.write_all(bytes)?;
            found.stream.flush()?;
            Ok(Ok(std::ptr::null_mut()))
        });
    }
}

/// `tcp_close`: closes the connection, or a listener; again, or one there
/// isn't, does nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_close(connection: i64) {
    if LISTENERS
        .lock()
        .expect("not poisoned")
        .remove(&connection)
        .is_some()
    {
        return;
    }

    WRITERS.lock().expect("not poisoned").remove(&connection);
    SERVED.lock().expect("not poisoned").remove(&connection);
    let found = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .remove(&connection);
    if let Some(found) = found {
        let _ = found
            .lock()
            .expect("not poisoned")
            .socket
            .stream
            .shutdown(std::net::Shutdown::Both);
    }
}

/// `tcp_pending`: whether reading the connection would return without
/// waiting: bytes are buffered or have arrived, or the other side has
/// closed it. A TLS connection's bytes still being decrypted aren't seen.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_pending(connection: i64) -> bool {
    let found = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .get(&connection)
        .cloned();
    let Some(found) = found else {
        return true;
    };
    let connection = found.lock().expect("not poisoned");
    if !connection.buffer.is_empty() {
        return true;
    }
    let mut probe = [0u8; 1];
    !matches!(connection.socket.stream.peek(&mut probe), Err(error) if error.kind() == ErrorKind::WouldBlock)
}

/// `tcp_set_timeout`: how long the connection's reads and writes wait from
/// now on, in milliseconds, 0 for no limit; one there isn't is left alone.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tcp_set_timeout(connection: i64, milliseconds: i64) {
    let found = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .get(&connection)
        .cloned();
    if let Some(found) = found {
        let millis = u64::try_from(milliseconds).unwrap_or(0);
        found
            .lock()
            .expect("not poisoned")
            .socket
            .timeout
            .store(millis, Ordering::Relaxed);
    }
}

/// Idle client connections by key (`https://host:port`), oldest first, with
/// when each was parked.
type Parked = HashMap<Vec<u8>, Vec<(i64, Instant)>>;

static PARKED: LazyLock<Mutex<Parked>> = LazyLock::new(Mutex::default);

const MAX_PARKED: usize = 8;

const PARKED_FOR: Duration = Duration::from_secs(30);

/// Whether an idle connection can take a request: nothing left unread, and
/// its socket neither closed by the other side nor holding anything sent.
fn is_quiet(connection: i64) -> bool {
    let found = CONNECTIONS
        .lock()
        .expect("not poisoned")
        .get(&connection)
        .cloned();
    let Some(found) = found else {
        return false;
    };
    let connection = found.lock().expect("not poisoned");
    if !connection.buffer.is_empty() {
        return false;
    }
    let mut probe = [0u8; 1];
    matches!(connection.socket.stream.peek(&mut probe), Err(error) if error.kind() == ErrorKind::WouldBlock)
}

/// `tcp_park`: leaves a client's connection open and idle under the key for
/// `tcp_unpark`; one holding unread bytes is closed instead, and so are the
/// oldest past eight for one key.
///
/// # Safety
///
/// `key` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_park(connection: i64, key: *const Text) {
    // SAFETY: the caller guarantees a live text
    let key = unsafe { text::bytes(key) }.to_vec();
    if !is_quiet(connection) {
        fors_sys_tcp_close(connection);
        return;
    }
    let mut parked = PARKED.lock().expect("not poisoned");
    let waiting = parked.entry(key).or_default();
    waiting.push((connection, Instant::now()));
    while waiting.len() > MAX_PARKED {
        let (oldest, _) = waiting.remove(0);
        fors_sys_tcp_close(oldest);
    }
}

/// `tcp_unpark`: the most recently parked connection under the key that is
/// still open and quiet, or 0 for none; the others are closed on the way.
///
/// # Safety
///
/// `key` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tcp_unpark(key: *const Text) -> i64 {
    // SAFETY: the caller guarantees a live text
    let key = unsafe { text::bytes(key) };
    let mut parked = PARKED.lock().expect("not poisoned");
    let Some(waiting) = parked.get_mut(key) else {
        return 0;
    };
    while let Some((connection, since)) = waiting.pop() {
        if since.elapsed() <= PARKED_FOR && is_quiet(connection) {
            return connection;
        }
        fors_sys_tcp_close(connection);
    }
    0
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

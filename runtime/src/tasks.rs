//! Tasks natively: `std.tasks`' scopes, tasks and channels.
//!
//! The program's own thread runs its main task (the root). Each task
//! started with `spawn` is a coroutine with a stack of its own
//! ([`TASK_STACK`], reserved rather than committed), run by one of a few
//! worker threads, one per core, so tasks run in parallel. A task stays on
//! the worker it started on: the compiled code keeps a few values of its
//! own in thread-locals (where it called into the standard library, its
//! stack's limit, the error flag), and LLVM may reuse a thread-local's
//! address across a call, which would be wrong if the task came back on
//! another thread. A worker saves those values when a task waits and puts
//! them back when it goes on ([`fors_locals_save`] and [`fors_locals_restore`],
//! which the compiled program defines).
//!
//! Tasks share nothing that changes: the compiler copies what a task is
//! started with and every message sent, and freezes the program's immutable
//! globals (makes them constants, whose counts nothing changes) before the
//! main task starts one, so reference counts stay plain integers.
//!
//! A task waits (for a task, a message, a scope's end, a timer) by
//! suspending its coroutine; the main task blocks its thread instead. All
//! the waiting state (who waits for what, a scope's live tasks, a channel's
//! messages) is kept under one lock, [`SCHED`], along with two counts that
//! find a deadlock: the tasks not waiting, and the things outside the
//! program (timers, work on a helper thread) that will wake one.
//!
//! A runtime error in a task fails only that task: the task is compiled
//! like code inside a `std.panics.recover`, its functions checking the
//! error flag after each call and returning, so the error reaches the
//! task's start, which keeps it. The first failure in a scope cancels its
//! other tasks and is what the scope ends with, raised in the task that ran
//! the scope. A cancelled task stops at its next waiting point the same
//! way, with the flag set for a cancellation, which no recover stops.

use std::cell::{Cell, RefCell, UnsafeCell};
use std::collections::{BinaryHeap, HashMap, VecDeque};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, OnceLock};
use std::time::{Duration, Instant};

use corosensei::stack::{DefaultStack, Stack};
use corosensei::{Coroutine, CoroutineResult, Yielder};

use crate::builder::Builder;

unsafe extern "C" {
    /// The compiled program's thread-locals, copied out to a buffer of
    /// [`LOCALS`] values.
    fn fors_locals_save(buffer: *mut i64);
    /// Puts thread-locals saved with [`fors_locals_save`] back.
    fn fors_locals_restore(buffer: *const i64);
    fn fors_locals_set_failing(value: u8);
    fn fors_locals_failing() -> u8;
}

/// How many values [`fors_locals_save`] writes: where the program called
/// into the standard library (line, column, end line, end column, file),
/// the stack's limit and the error flag.
const LOCALS: usize = 7;

/// A task's stack, reserved (only what it uses is ever committed).
const TASK_STACK: usize = 64 * 1024 * 1024;

/// What is left below a task's stack limit for the call finding it passed,
/// the runtime's own functions and the compiler's helpers.
const TASK_MARGIN: usize = 1024 * 1024;

/// The flag's values: 1 for a runtime error, 2 for a cancellation.
const FAILING: u8 = 1;
const CANCELLED: u8 = 2;

/// Whether the error flag is set (for either reason).
pub fn failing() -> bool {
    // SAFETY: the compiled program defines it
    unsafe { fors_locals_failing() != 0 }
}

fn set_failing(value: u8) {
    // SAFETY: the compiled program defines it
    unsafe { fors_locals_set_failing(value) }
}

/// Where the program last called into the standard library, which is where
/// a runtime error the runtime raises itself (a deadlock, a closed channel)
/// is reported: (file, line, column, end line, end column).
fn library_call() -> (i64, i64, i64, i64, i64) {
    let mut buffer = [0i64; LOCALS];
    // SAFETY: the buffer has room for LOCALS values
    unsafe { fors_locals_save(buffer.as_mut_ptr()) };
    (buffer[4], buffer[0], buffer[1], buffer[2], buffer[3])
}

// Failures

/// How a task (or a scope, or a recover's work) failed.
#[derive(Clone, Debug)]
pub enum Failure {
    /// A runtime error: its message, file (its number and name), place, and
    /// a failed `assert_eq`'s values when it was one.
    Error {
        message: String,
        file: i64,
        name: String,
        line: i64,
        column: i64,
        end_line: i64,
        end_column: i64,
        assertion: Option<(String, String)>,
    },
    /// The task was cancelled.
    Cancelled,
}

impl Failure {
    /// A runtime error at the program's last call into the standard
    /// library.
    fn here(message: &str) -> Failure {
        let (file, line, column, end_line, end_column) = library_call();
        Failure::Error {
            message: message.to_owned(),
            file,
            name: crate::errors::file_name(file).to_owned(),
            line,
            column,
            end_line,
            end_column,
            assertion: None,
        }
    }
}

// The lock

/// The scheduler's state under its lock.
pub struct Sched {
    /// Tasks not waiting: running, or in line to run (the main task
    /// counts).
    active: usize,
    /// Timers and helper threads that will wake a task.
    outside: usize,
}

static SCHED: Mutex<Sched> = Mutex::new(Sched {
    active: 1,
    outside: 0,
});

fn lock() -> MutexGuard<'static, Sched> {
    SCHED
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// Data only touched under [`SCHED`]'s lock: the guard is the key.
pub struct Guarded<T>(UnsafeCell<T>);

// SAFETY: every access goes through `get`, which takes the lock's guard
unsafe impl<T: Send> Sync for Guarded<T> {}

impl<T> Guarded<T> {
    const fn new(value: T) -> Self {
        Guarded(UnsafeCell::new(value))
    }

    /// The data, while the lock is held. A caller never holds two of these
    /// for one object at once.
    #[allow(clippy::mut_from_ref)]
    fn get<'a>(&'a self, _held: &'a MutexGuard<'static, Sched>) -> &'a mut T {
        // SAFETY: the lock is held, and callers keep one borrow per object
        unsafe { &mut *self.0.get() }
    }
}

// Tasks

/// What only the task itself touches.
struct Own {
    /// Recovers running inside it.
    depth: Cell<i64>,
    /// Scopes whose code it is running.
    scopes: Cell<i64>,
    /// The failure on its way to a recover, a scope or the task's start.
    kept: RefCell<Option<Failure>>,
    /// Its coroutine's yielder, while it runs.
    yielder: Cell<*const Yielder<(), ()>>,
}

struct TaskState {
    done: bool,
    result: Option<Slot>,
    failure: Option<Failure>,
    waiters: Vec<Arc<Task>>,
    /// The scopes whose code it is running, the innermost last.
    scopes: Vec<Arc<Scope>>,
}

/// A task: the main one (`root`) or one started in a scope.
pub struct Task {
    root: bool,
    /// The worker it runs on (unused for the main task).
    worker: usize,
    scope: Option<Arc<Scope>>,
    cancel: AtomicBool,
    /// Waiting to be woken (changed under the lock).
    parked: AtomicBool,
    /// The main task blocks on it while it waits.
    wakeup: Condvar,
    own: Own,
    /// Its thread-locals while it isn't running (only its worker touches
    /// them).
    locals: UnsafeCell<[i64; LOCALS]>,
    state: Guarded<TaskState>,
}

// SAFETY: `own` and `locals` are touched only by the task itself or the one
// worker running it, never by two threads at once; `state` only under the
// lock; the rest is atomic or immutable
unsafe impl Sync for Task {}
// SAFETY: as above
unsafe impl Send for Task {}

impl Task {
    fn new(root: bool, worker: usize, scope: Option<Arc<Scope>>) -> Task {
        Task {
            root,
            worker,
            scope,
            cancel: AtomicBool::new(false),
            parked: AtomicBool::new(false),
            wakeup: Condvar::new(),
            own: Own {
                depth: Cell::new(0),
                scopes: Cell::new(0),
                kept: RefCell::new(None),
                yielder: Cell::new(std::ptr::null()),
            },
            locals: UnsafeCell::new([0; LOCALS]),
            state: Guarded::new(TaskState {
                done: false,
                result: None,
                failure: None,
                waiters: Vec::new(),
                scopes: Vec::new(),
            }),
        }
    }
}

/// A task's value once it has ended: a block of its type's size, and the
/// function releasing what the value holds.
struct Slot {
    data: *mut u8,
    size: usize,
    release: unsafe extern "C" fn(*mut u8),
}

// SAFETY: once a task has ended nothing but the slot holds its value
unsafe impl Send for Slot {}

impl Drop for Slot {
    fn drop(&mut self) {
        // SAFETY: the slot holds a value of its type, and came from
        // fors_alloc with its size
        unsafe {
            (self.release)(self.data);
            crate::memory::fors_free(self.data, self.size as i64);
        }
    }
}

thread_local! {
    /// The task a worker is running; null on the program's own thread.
    static CURRENT: Cell<*const Task> = const { Cell::new(std::ptr::null()) };
}

/// The program's main task.
fn root() -> &'static Arc<Task> {
    static ROOT: OnceLock<Arc<Task>> = OnceLock::new();
    ROOT.get_or_init(|| Arc::new(Task::new(true, usize::MAX, None)))
}

/// The task running the code that calls this.
fn current() -> Arc<Task> {
    let task = CURRENT.with(Cell::get);
    if task.is_null() {
        root().clone()
    } else {
        // SAFETY: a worker sets it to a task it holds while that task runs
        unsafe {
            Arc::increment_strong_count(task);
            Arc::from_raw(task)
        }
    }
}

/// Whether a runtime error now is contained (by a recover, a scope, or the
/// task's start) rather than ending the program.
pub fn recovering() -> bool {
    let me = current();
    !me.root || me.own.depth.get() > 0 || me.own.scopes.get() > 0
}

/// Keeps a failure for what contains it, and sets the flag.
pub fn keep(failure: Failure) {
    let me = current();
    let flag = if matches!(failure, Failure::Cancelled) {
        CANCELLED
    } else {
        FAILING
    };
    *me.own.kept.borrow_mut() = Some(failure);
    set_failing(flag);
}

/// Takes the failure the flag says is on its way, clearing the flag.
fn take() -> Option<Failure> {
    if !failing() {
        return None;
    }

    set_failing(0);
    current().own.kept.borrow_mut().take()
}

/// A failure the runtime raises itself (or passes on from a task): kept
/// when something contains it, else reported, ending the program.
fn raise(failure: Failure) {
    if recovering() {
        keep(failure);
        return;
    }

    match failure {
        Failure::Error {
            message,
            file,
            line,
            column,
            end_line,
            end_column,
            assertion,
            ..
        } => {
            crate::test::put_assertion(assertion);
            crate::errors::report_and_exit(&message, file, line, column, end_line, end_column)
        }
        // the main task is never cancelled
        Failure::Cancelled => std::process::exit(1),
    }
}

// Recovers

/// A recover starts running its work.
pub fn recover_enter() {
    let me = current();
    me.own.depth.set(me.own.depth.get() + 1);
}

/// A recover's work has returned: the runtime error it stopped with, which
/// clears the flag. A cancellation isn't one: it goes on through the
/// recover, the flag still set.
pub fn recover_leave() -> Option<Failure> {
    let me = current();
    me.own.depth.set(me.own.depth.get() - 1);
    // SAFETY: the compiled program defines it
    if unsafe { fors_locals_failing() } != FAILING {
        return None;
    }

    set_failing(0);
    me.own.kept.borrow_mut().take()
}

// Scopes

struct ScopeState {
    live: usize,
    children: Vec<Arc<Task>>,
    failure: Option<Failure>,
    ended: bool,
}

/// A scope: the tasks started in it end before it does.
pub struct Scope {
    owner: Arc<Task>,
    /// The owner's scope this one is inside, cancelled with it.
    outer: Option<Arc<Scope>>,
    cancel: AtomicBool,
    state: Guarded<ScopeState>,
}

fn task_stopped(task: &Task) -> bool {
    task.cancel.load(Ordering::Relaxed) || task.scope.as_deref().is_some_and(scope_stopped)
}

fn scope_stopped(scope: &Scope) -> bool {
    scope.cancel.load(Ordering::Relaxed)
        || scope.outer.as_deref().is_some_and(scope_stopped)
        || task_stopped(&scope.owner)
}

/// Whether the task should stop at a waiting point: it, or a scope around
/// the code it runs, was cancelled.
fn stopping(task: &Task, held: &MutexGuard<'static, Sched>) -> bool {
    task_stopped(task)
        || task
            .state
            .get(held)
            .scopes
            .last()
            .is_some_and(|scope| scope_stopped(scope))
}

/// Wakes the task if it waits, so it sees it was cancelled, and every task
/// under it.
fn wake_tree(task: &Arc<Task>, held: &mut MutexGuard<'static, Sched>) {
    wake(task, held);
    let scopes = task.state.get(held).scopes.clone();
    for scope in scopes {
        wake_scope(&scope, held);
    }
}

fn wake_scope(scope: &Arc<Scope>, held: &mut MutexGuard<'static, Sched>) {
    wake(&scope.owner, held);
    let children = scope.state.get(held).children.clone();
    for child in children {
        wake_tree(&child, held);
    }
}

fn cancel_scope(scope: &Arc<Scope>, held: &mut MutexGuard<'static, Sched>) {
    scope.cancel.store(true, Ordering::Relaxed);
    wake_scope(scope, held);
}

// Waiting

enum Stop {
    Cancelled,
    Deadlock,
}

/// Wakes a waiting task: back in its worker's line, or the main task's
/// thread unblocked.
fn wake(task: &Arc<Task>, held: &mut MutexGuard<'static, Sched>) {
    if !task.parked.swap(false, Ordering::Relaxed) {
        return;
    }

    held.active += 1;
    if task.root && deterministic() {
        workers()[0].push(Work::Root);
    } else if task.root {
        task.wakeup.notify_one();
    } else {
        workers()[task.worker].push(Work::Resume(task.clone()));
    }
}

/// Waits until `ready` (asked under the lock, where it also puts the task
/// where whatever it waits for will wake it) says so. A cancelled task
/// stops waiting when `cancellable`; every task waiting with nothing
/// outside to wake one is a deadlock.
fn wait_until(
    me: &Arc<Task>,
    cancellable: bool,
    mut ready: impl FnMut(&mut MutexGuard<'static, Sched>) -> bool,
) -> Result<(), Stop> {
    loop {
        let mut held = lock();
        if ready(&mut held) {
            return Ok(());
        }

        if cancellable && stopping(me, &held) {
            return Err(Stop::Cancelled);
        }

        if held.active == 1 && held.outside == 0 {
            return Err(Stop::Deadlock);
        }

        me.parked.store(true, Ordering::Relaxed);
        held.active -= 1;
        if me.root && deterministic() {
            drop(held);
            drive_until_woken(me);
        } else if me.root {
            let _unparked = me
                .wakeup
                .wait_while(held, |_| me.parked.load(Ordering::Relaxed))
                .unwrap_or_else(|poisoned| poisoned.into_inner());
        } else {
            drop(held);
            let yielder = me.own.yielder.get();
            // SAFETY: a task's yielder lives as long as its coroutine, which
            // runs this code
            unsafe { (*yielder).suspend(()) };
        }
    }
}

const DEADLOCK: &str = "every task is waiting for another, so none can go on (a deadlock)";

fn stopped(stop: Stop) -> Failure {
    match stop {
        Stop::Cancelled => Failure::Cancelled,
        Stop::Deadlock => Failure::here(DEADLOCK),
    }
}

/// Runs `work`, which blocks outside the program (the console, a socket, a
/// name to look up), on a thread of its own while the task waits, so the
/// worker goes on with other tasks; the main task just runs it.
pub fn outside<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static) -> T {
    let me = current();
    if me.root {
        return work();
    }

    let result: Arc<Mutex<Option<T>>> = Arc::new(Mutex::new(None));
    lock().outside += 1;
    let (task, kept) = (me.clone(), result.clone());
    std::thread::spawn(move || {
        let value = work();
        let mut held = lock();
        *kept.lock().unwrap_or_else(|p| p.into_inner()) = Some(value);
        held.outside -= 1;
        wake(&task, &mut held);
    });
    // not cancellable: the work goes on regardless
    let _ = wait_until(&me, false, |_| {
        result.lock().unwrap_or_else(|p| p.into_inner()).is_some()
    });
    let value = result.lock().unwrap_or_else(|p| p.into_inner()).take();
    value.expect("the helper thread gives a value")
}

// Timers

struct TimerEntry {
    /// The task to wake; let go once the timer fires or is stopped, so a
    /// stopped timer waiting in the heap for its time doesn't keep a
    /// finished task (and what it held) alive.
    task: Mutex<Option<Arc<Task>>>,
    /// Fired or stopped: the count of things outside is down by one then.
    done: AtomicBool,
    fired: AtomicBool,
}

struct Due(Instant, Arc<TimerEntry>);

impl PartialEq for Due {
    fn eq(&self, other: &Self) -> bool {
        self.0 == other.0
    }
}

impl Eq for Due {}

impl PartialOrd for Due {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for Due {
    // the earliest first, as BinaryHeap gives its largest
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        other.0.cmp(&self.0)
    }
}

struct Timers {
    heap: Mutex<BinaryHeap<Due>>,
    changed: Condvar,
    /// Timers stopped before their time, still in the heap: once they are
    /// most of it, it is pruned. A server stops one for every read that
    /// doesn't time out.
    stopped: AtomicUsize,
}

fn timers() -> &'static Timers {
    static TIMERS: OnceLock<Timers> = OnceLock::new();
    TIMERS.get_or_init(|| {
        std::thread::spawn(run_timers);
        Timers {
            heap: Mutex::new(BinaryHeap::new()),
            changed: Condvar::new(),
            stopped: AtomicUsize::new(0),
        }
    })
}

fn run_timers() {
    let timers = timers();
    let mut heap = timers.heap.lock().unwrap_or_else(|p| p.into_inner());
    loop {
        let now = Instant::now();
        while heap.peek().is_some_and(|due| due.0 <= now) {
            let Some(Due(_, entry)) = heap.pop() else {
                break;
            };
            if !entry.done.swap(true, Ordering::Relaxed) {
                let task = entry.task.lock().unwrap_or_else(|p| p.into_inner()).take();
                let mut held = lock();
                held.outside -= 1;
                entry.fired.store(true, Ordering::Relaxed);
                if let Some(task) = task {
                    wake(&task, &mut held);
                }
            } else {
                // one stopped before its time
                let _ = timers
                    .stopped
                    .try_update(Ordering::Relaxed, Ordering::Relaxed, |n| n.checked_sub(1));
            }
        }

        heap = match heap.peek() {
            Some(due) => {
                let wait = due.0.saturating_duration_since(Instant::now());
                timers
                    .changed
                    .wait_timeout(heap, wait)
                    .unwrap_or_else(|p| p.into_inner())
                    .0
            }
            None => timers.changed.wait(heap).unwrap_or_else(|p| p.into_inner()),
        };
    }
}

/// Wakes the task after `wait`.
fn start_timer(task: &Arc<Task>, wait: Duration) -> Arc<TimerEntry> {
    let entry = Arc::new(TimerEntry {
        task: Mutex::new(Some(task.clone())),
        done: AtomicBool::new(false),
        fired: AtomicBool::new(false),
    });
    lock().outside += 1;
    let timers = timers();
    timers
        .heap
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .push(Due(Instant::now() + wait, entry.clone()));
    timers.changed.notify_one();
    entry
}

fn stop_timer(entry: &TimerEntry) {
    if entry.done.swap(true, Ordering::Relaxed) {
        return;
    }

    entry.task.lock().unwrap_or_else(|p| p.into_inner()).take();
    lock().outside -= 1;
    let timers = timers();
    let stopped = timers.stopped.fetch_add(1, Ordering::Relaxed) + 1;
    if stopped >= 1024 {
        let mut heap = timers.heap.lock().unwrap_or_else(|p| p.into_inner());
        if stopped * 2 > heap.len() {
            heap.retain(|due| !due.1.done.load(Ordering::Relaxed));
            timers.stopped.store(0, Ordering::Relaxed);
        }
    }
}

/// `sleep_nanoseconds`: a waiting point, where other tasks go on and a
/// cancelled task stops (the flag set).
pub fn sleep(wait: Duration) {
    let me = current();
    let entry = start_timer(&me, wait);
    let waited = wait_until(&me, true, |_| entry.fired.load(Ordering::Relaxed));
    stop_timer(&entry);
    if let Err(stop) = waited {
        raise(stopped(stop));
    }
}

// Workers

enum Work {
    /// A new task, with its closure and the function running it.
    Start(Arc<Task>, usize, unsafe extern "C" fn(*mut u8)),
    Resume(Arc<Task>),
    /// The main task's turn (see `deterministic`).
    Root,
}

struct Worker {
    queue: Mutex<VecDeque<Work>>,
    ready: Condvar,
}

impl Worker {
    fn push(&self, work: Work) {
        self.queue
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .push_back(work);
        self.ready.notify_one();
    }
}

/// While `fors test` runs a test, tasks take turns with the main task as
/// they do on the VM: the main task runs until it waits, and then runs the
/// tasks in line itself, on its own thread, one at a time, until its turn
/// comes again. So a test's output comes in the same order on every run,
/// and in the VM's.
fn deterministic() -> bool {
    crate::test::running()
}

/// How many workers run tasks: one per core (none of their own threads
/// when deterministic: the main task runs the one queue).
fn worker_count() -> usize {
    if deterministic() {
        1
    } else {
        std::thread::available_parallelism().map_or(4, |n| n.get())
    }
}

fn workers() -> &'static Vec<Arc<Worker>> {
    static WORKERS: OnceLock<Vec<Arc<Worker>>> = OnceLock::new();
    WORKERS.get_or_init(|| {
        (0..worker_count())
            .map(|_| {
                let worker = Arc::new(Worker {
                    queue: Mutex::new(VecDeque::new()),
                    ready: Condvar::new(),
                });
                if !deterministic() {
                    let running = worker.clone();
                    std::thread::Builder::new()
                        .name("fors worker".into())
                        .spawn(move || run_worker(&running))
                        .expect("a worker thread can be started");
                }
                worker
            })
            .collect()
    })
}

type TaskCoroutine = Coroutine<(), (), (), DefaultStack>;

fn run_worker(worker: &Worker) {
    let mut coroutines: HashMap<usize, TaskCoroutine> = HashMap::new();
    loop {
        run_one(worker.pop(), &mut coroutines);
    }
}

impl Worker {
    /// The next work, waiting for some.
    fn pop(&self) -> Work {
        let mut queue = self.queue.lock().unwrap_or_else(|p| p.into_inner());
        loop {
            if let Some(work) = queue.pop_front() {
                return work;
            }
            queue = self.ready.wait(queue).unwrap_or_else(|p| p.into_inner());
        }
    }
}

thread_local! {
    /// The tasks' coroutines the main task runs itself (deterministic).
    static DRIVEN: RefCell<HashMap<usize, TaskCoroutine>> = RefCell::new(HashMap::new());
}

/// The main task, waiting while deterministic: runs the tasks in line
/// until its own turn comes, its thread-locals put aside meanwhile.
fn drive_until_woken(root: &Arc<Task>) {
    // SAFETY: the main task's own locals, on its own thread
    unsafe { fors_locals_save((*root.locals.get()).as_mut_ptr()) };
    loop {
        match workers()[0].pop() {
            Work::Root => break,
            work => DRIVEN.with(|coroutines| run_one(work, &mut coroutines.borrow_mut())),
        }
    }
    // SAFETY: as above
    unsafe { fors_locals_restore((*root.locals.get()).as_ptr()) };
}

/// Starts or goes on with a task's coroutine until it waits or ends.
fn run_one(work: Work, coroutines: &mut HashMap<usize, TaskCoroutine>) {
    let task = match work {
        Work::Start(task, closure, entry) => {
            let stack = DefaultStack::new(TASK_STACK).expect("a task's stack can be reserved");
            let limit = stack.limit().get() + TASK_MARGIN;
            // SAFETY: the task hasn't started, so nothing else uses its
            // locals
            unsafe { (*task.locals.get())[5] = limit as i64 };
            let running = task.clone();
            let coroutine = Coroutine::with_stack(stack, move |yielder: &Yielder<(), ()>, ()| {
                running.own.yielder.set(yielder);
                run_task(&running, closure, entry);
            });
            coroutines.insert(Arc::as_ptr(&task) as usize, coroutine);
            task
        }
        Work::Resume(task) => task,
        Work::Root => return,
    };

    let key = Arc::as_ptr(&task) as usize;
    let Some(coroutine) = coroutines.get_mut(&key) else {
        return;
    };
    CURRENT.with(|current| current.set(Arc::as_ptr(&task)));
    // SAFETY: only the thread running the task touches its locals
    unsafe { fors_locals_restore((*task.locals.get()).as_ptr()) };
    let result = coroutine.resume(());
    // SAFETY: as above
    unsafe { fors_locals_save((*task.locals.get()).as_mut_ptr()) };
    CURRENT.with(|current| current.set(std::ptr::null()));
    if let CoroutineResult::Return(()) = result {
        coroutines.remove(&key);
        drop(task);
        RUNNING.fetch_sub(1, Ordering::AcqRel);
    }
}

/// Task coroutines started and not yet gone (with what they hold).
static RUNNING: AtomicUsize = AtomicUsize::new(0);

/// Waits (a little while at most) until every task's coroutine is gone, so
/// the leak check doesn't count what a worker is still letting go of after
/// the task ended.
pub fn settle() {
    let deadline = Instant::now() + Duration::from_secs(5);
    while RUNNING.load(Ordering::Acquire) > 0 && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(1));
    }
}

/// A task's whole run: its work, then what it ended with, which wakes who
/// waits for it, and fails its scope when it failed.
fn run_task(task: &Arc<Task>, closure: usize, entry: unsafe extern "C" fn(*mut u8)) {
    // SAFETY: the compiled code gave a closure and the function that runs
    // it; the closure is the task's own
    unsafe { entry(closure as *mut u8) };
    let failure = take();
    let scope = task.scope.clone().expect("a started task has a scope");
    let mut held = lock();
    let state = task.state.get(&held);
    state.done = true;
    state.failure = failure.clone();
    let waiters = std::mem::take(&mut state.waiters);
    let scope_state = scope.state.get(&held);
    scope_state.live -= 1;
    scope_state
        .children
        .retain(|child| !Arc::ptr_eq(child, task));
    let fails_scope =
        matches!(failure, Some(Failure::Error { .. })) && scope_state.failure.is_none();
    if fails_scope {
        scope_state.failure = failure;
    }

    held.active -= 1;
    for waiter in &waiters {
        wake(waiter, &mut held);
    }
    wake(&scope.owner, &mut held);
    if fails_scope {
        cancel_scope(&scope, &mut held);
    }
}

// Handles

/// What a `handle` value refers to.
pub enum Target {
    Task(Arc<Task>),
    Scope(Arc<Scope>),
    Channel(Arc<Channel>),
}

/// A `handle`: shared between tasks, so its count is atomic.
pub struct Handle {
    count: AtomicI64,
    target: Target,
}

fn handle(target: Target) -> *mut Handle {
    Box::into_raw(Box::new(Handle {
        count: AtomicI64::new(1),
        target,
    }))
}

/// # Safety
///
/// `handle` must point to a live handle.
unsafe fn target<'a>(handle: *const Handle) -> &'a Target {
    // SAFETY: the caller guarantees a live handle
    unsafe { &(*handle).target }
}

/// Takes another reference to a handle.
///
/// # Safety
///
/// `handle` must be null or point to a live handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_handle_retain(handle: *mut Handle) {
    if !handle.is_null() {
        // SAFETY: the caller guarantees a live handle
        unsafe { (*handle).count.fetch_add(1, Ordering::Relaxed) };
    }
}

/// Gives up a reference to a handle, freeing it with the last.
///
/// # Safety
///
/// `handle` must be null or point to a live handle, whose reference isn't
/// used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_handle_release(handle: *mut Handle) {
    if handle.is_null() {
        return;
    }

    // SAFETY: the caller guarantees a live handle; the last reference frees
    // it
    unsafe {
        if (*handle).count.fetch_sub(1, Ordering::AcqRel) == 1 {
            drop(Box::from_raw(handle));
        }
    }
}

/// A handle for another task: the same handle, another reference to it
/// (`freeze` false); freezing one changes nothing in it, since it is shared
/// already, but the frozen value holding it will never let it go, so it is
/// remembered for [`drop_frozen`].
///
/// # Safety
///
/// `handle` must be null or point to a live handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_handle_share(handle: *mut Handle, freeze: bool) -> *mut Handle {
    if !freeze {
        // SAFETY: the caller guarantees a live handle (or null)
        unsafe { fors_handle_retain(handle) };
    } else if !handle.is_null() {
        let mut frozen = FROZEN
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !frozen.contains(&(handle as usize)) {
            frozen.push(handle as usize);
        }
    }
    handle
}

/// The handles frozen globals hold, which are never released.
static FROZEN: Mutex<Vec<usize>> = Mutex::new(Vec::new());

/// Gives up what the handles frozen globals hold (a channel's unread
/// messages, a task's value) once the program has ended, so the leak check
/// finds nothing left: the globals are constants that are never released,
/// so neither are their handles. The handles themselves stay, as the
/// globals do.
pub fn drop_frozen() {
    let frozen = std::mem::take(
        &mut *FROZEN
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner()),
    );
    let mut dropped: Vec<Message> = Vec::new();
    let mut results: Vec<Slot> = Vec::new();
    {
        let held = lock();
        for handle in frozen {
            // SAFETY: a frozen handle is never released, so it is live
            match unsafe { target(handle as *const Handle) } {
                Target::Channel(channel) => {
                    dropped.extend(channel.state.get(&held).messages.drain(..))
                }
                Target::Task(task) => results.extend(task.state.get(&held).result.take()),
                Target::Scope(_) => {}
            }
        }
    }
    // released outside the lock: a value's release function may need it
    drop(dropped);
    drop(results);
}

/// Writes a handle as the VM shows one: `<task>`, `<scope>` or `<channel>`.
///
/// # Safety
///
/// `builder` must be a live builder, `handle` a live handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_handle_write(builder: *mut Builder, handle: *const Handle) {
    // SAFETY: the caller guarantees a live handle
    let shown: &[u8] = match unsafe { target(handle) } {
        Target::Task(_) => b"<task>",
        Target::Scope(_) => b"<scope>",
        Target::Channel(_) => b"<channel>",
    };
    // SAFETY: the caller guarantees a live builder
    unsafe { crate::builder::fors_write_bytes(builder, shown.as_ptr(), shown.len() as i64) };
}

// Scopes, natively

/// The function freezing the program's immutable globals, which `main`
/// gives when the program runs tasks.
static FREEZER: OnceLock<extern "C" fn()> = OnceLock::new();

/// Keeps the function freezing the program's immutable globals.
#[unsafe(no_mangle)]
pub extern "C" fn fors_set_freezer(freeze: extern "C" fn()) {
    let _ = FREEZER.set(freeze);
}

/// A new scope for the current task's code to start tasks in.
#[unsafe(no_mangle)]
pub extern "C" fn fors_scope_enter() -> *mut Handle {
    let me = current();
    let held = lock();
    let state = me.state.get(&held);
    let scope = Arc::new(Scope {
        owner: me.clone(),
        outer: state.scopes.last().cloned(),
        cancel: AtomicBool::new(false),
        state: Guarded::new(ScopeState {
            live: 0,
            children: Vec::new(),
            failure: None,
            ended: false,
        }),
    });
    state.scopes.push(scope.clone());
    drop(held);
    me.own.scopes.set(me.own.scopes.get() + 1);
    handle(Target::Scope(scope))
}

/// The scope's code has returned (or stopped with the flag set): its
/// failure cancels the scope's tasks, which are waited for, and the
/// scope's first failure is raised. Gives the handle's reference up.
///
/// # Safety
///
/// `scope` must be a handle from [`fors_scope_enter`] of the current task.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_scope_leave(scope: *mut Handle) {
    // SAFETY: the caller guarantees a scope's handle
    let Target::Scope(scope_ref) = (unsafe { target(scope) }) else {
        unreachable!("a scope's handle")
    };
    let scope_arc = scope_ref.clone();
    let me = current();
    let body = take();
    {
        let mut held = lock();
        if let Some(failure @ Failure::Error { .. }) = &body {
            let state = scope_arc.state.get(&held);
            if state.failure.is_none() {
                state.failure = Some(failure.clone());
            }
        }
        if body.is_some() {
            cancel_scope(&scope_arc, &mut held);
        }
    }

    // Waiting for its tasks can find every task waiting; they are then
    // cancelled, and that is what the scope fails with.
    loop {
        match wait_until(&me, false, |held| scope_arc.state.get(held).live == 0) {
            Ok(()) => break,
            Err(_) => {
                let mut held = lock();
                let state = scope_arc.state.get(&held);
                if state.failure.is_none() {
                    state.failure = Some(Failure::here(DEADLOCK));
                }
                cancel_scope(&scope_arc, &mut held);
            }
        }
    }

    let failure = {
        let held = lock();
        let state = scope_arc.state.get(&held);
        state.ended = true;
        let failure = state.failure.take();
        me.state.get(&held).scopes.pop();
        failure
    };
    me.own.scopes.set(me.own.scopes.get() - 1);
    // SAFETY: the caller gives its reference up
    unsafe { fors_handle_release(scope) };

    if let Some(failure) = failure {
        raise(failure);
    } else if let Some(Failure::Cancelled) = body {
        raise(Failure::Cancelled);
    }
}

/// Starts a task in the scope: `entry` runs `closure` (the task's own copy,
/// which `entry` gives up) and keeps its value with [`fors_task_result`].
/// Null when the scope has ended (an error raised).
///
/// # Safety
///
/// `scope` must be a scope's handle, `closure` a closure `entry` runs.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_task_spawn(
    scope: *const Handle,
    closure: *mut u8,
    entry: unsafe extern "C" fn(*mut u8),
) -> *mut Handle {
    // SAFETY: the caller guarantees a scope's handle
    let Target::Scope(scope) = (unsafe { target(scope) }) else {
        unreachable!("a scope's handle")
    };
    let me = current();
    if me.root {
        // the main task's immutable globals become constants, which tasks
        // read without touching their counts
        if let Some(freeze) = FREEZER.get() {
            freeze();
        }
    }

    static NEXT: AtomicUsize = AtomicUsize::new(0);
    let worker = NEXT.fetch_add(1, Ordering::Relaxed) % workers().len();
    let child = Arc::new(Task::new(false, worker, Some(scope.clone())));
    {
        let mut held = lock();
        let state = scope.state.get(&held);
        if state.ended {
            drop(held);
            raise(Failure::here(
                "this scope has ended, so it can't start a task",
            ));
            return std::ptr::null_mut();
        }
        state.live += 1;
        state.children.push(child.clone());
        held.active += 1;
    }
    crate::memory::tasks_started();
    RUNNING.fetch_add(1, Ordering::AcqRel);
    workers()[worker].push(Work::Start(child.clone(), closure as usize, entry));
    handle(Target::Task(child))
}

/// Where the task's work keeps the value it gives: a block of `size` bytes,
/// `release` releasing what the value holds once the task is freed.
#[unsafe(no_mangle)]
pub extern "C" fn fors_task_result(size: i64, release: unsafe extern "C" fn(*mut u8)) -> *mut u8 {
    let me = current();
    let data = crate::memory::fors_alloc(size.max(8));
    let held = lock();
    me.state.get(&held).result = Some(Slot {
        data,
        size: size.max(8) as usize,
        release,
    });
    data
}

/// Waits for the task to end and gives where its value is (the compiled
/// code copies it); null when it failed or was cancelled, or this task was
/// (the failure raised).
///
/// # Safety
///
/// `task` must be a task's handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_task_wait(task: *const Handle) -> *const u8 {
    // SAFETY: the caller guarantees a task's handle
    let Target::Task(other) = (unsafe { target(task) }) else {
        unreachable!("a task's handle")
    };
    let me = current();
    let waited = wait_until(&me, true, |held| {
        if other.state.get(held).done {
            return true;
        }
        other.state.get(held).waiters.push(me.clone());
        false
    });
    if let Err(stop) = waited {
        raise(stopped(stop));
        return std::ptr::null();
    }

    let held = lock();
    let state = other.state.get(&held);
    match (&state.failure, &state.result) {
        (Some(failure), _) => {
            let failure = failure.clone();
            drop(held);
            raise(failure);
            std::ptr::null()
        }
        (None, Some(slot)) => slot.data,
        (None, None) => std::ptr::null(),
    }
}

/// Waits for the task to end, at most `nanoseconds`: whether it did. The
/// flag is set when this task was cancelled meanwhile.
///
/// # Safety
///
/// `task` must be a task's handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_task_wait_for(task: *const Handle, nanoseconds: i64) -> bool {
    // SAFETY: the caller guarantees a task's handle
    let Target::Task(other) = (unsafe { target(task) }) else {
        unreachable!("a task's handle")
    };
    let me = current();
    let entry = start_timer(&me, Duration::from_nanos(nanoseconds.max(0) as u64));
    let waited = wait_until(&me, true, |held| {
        if other.state.get(held).done || entry.fired.load(Ordering::Relaxed) {
            return true;
        }
        other.state.get(held).waiters.push(me.clone());
        false
    });
    stop_timer(&entry);
    if let Err(stop) = waited {
        raise(stopped(stop));
        return false;
    }

    let held = lock();
    other.state.get(&held).done
}

/// Cancels the task: it stops at its next waiting point.
///
/// # Safety
///
/// `task` must be a task's handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_task_cancel(task: *const Handle) {
    // SAFETY: the caller guarantees a task's handle
    let Target::Task(other) = (unsafe { target(task) }) else {
        unreachable!("a task's handle")
    };
    let mut held = lock();
    if !other.state.get(&held).done {
        other.cancel.store(true, Ordering::Relaxed);
        wake_tree(other, &mut held);
    }
}

// Channels

struct Message {
    data: *mut u8,
    size: usize,
    release: unsafe extern "C" fn(*mut u8),
}

// SAFETY: a message's value belongs to the channel until it is received
unsafe impl Send for Message {}

impl Drop for Message {
    fn drop(&mut self) {
        if self.data.is_null() {
            return;
        }
        // SAFETY: the message holds a value of its type, in a block from
        // fors_alloc of its size
        unsafe {
            (self.release)(self.data);
            crate::memory::fors_free(self.data, self.size as i64);
        }
    }
}

struct ChannelState {
    messages: VecDeque<Message>,
    closed: bool,
    /// At most this many messages (0 for no limit): sending waits while full.
    capacity: usize,
    /// Tasks waiting to receive, or for any of several channels.
    receivers: Vec<Arc<Task>>,
    /// Tasks waiting for room to send.
    senders: Vec<Arc<Task>>,
}

impl ChannelState {
    fn full(&self) -> bool {
        self.capacity > 0 && self.messages.len() >= self.capacity
    }

    /// The next message, with the senders waiting for the room it makes
    /// (for the caller to wake).
    fn take(&mut self) -> (Option<Message>, Vec<Arc<Task>>) {
        match self.messages.pop_front() {
            Some(message) => (Some(message), std::mem::take(&mut self.senders)),
            None => (None, Vec::new()),
        }
    }
}

/// A channel: messages sent and not yet received, in order.
pub struct Channel {
    state: Guarded<ChannelState>,
}

/// A new channel, one handle for both its ends, holding at most `capacity`
/// messages (0 for no limit).
#[unsafe(no_mangle)]
pub extern "C" fn fors_channel_new(capacity: i64) -> *mut Handle {
    handle(Target::Channel(Arc::new(Channel {
        state: Guarded::new(ChannelState {
            messages: VecDeque::new(),
            closed: false,
            capacity: capacity.max(0) as usize,
            receivers: Vec::new(),
            senders: Vec::new(),
        }),
    })))
}

/// # Safety
///
/// `channel` must be a channel's handle.
unsafe fn channel<'a>(channel: *const Handle) -> &'a Arc<Channel> {
    // SAFETY: the caller guarantees a channel's handle
    match unsafe { target(channel) } {
        Target::Channel(channel) => channel,
        _ => unreachable!("a channel's handle"),
    }
}

/// Sends a message: `data` is a block of `size` bytes from fors_alloc
/// holding the value (a copy made for the receiver), which the channel
/// takes over. Sending on a closed channel is an error (raised).
///
/// # Safety
///
/// `channel` must be a channel's handle, `data` a block as above.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_channel_send(
    channel: *const Handle,
    data: *mut u8,
    size: i64,
    release: unsafe extern "C" fn(*mut u8),
) {
    // SAFETY: the caller guarantees a channel's handle
    let channel = unsafe { self::channel(channel) };
    let message = Message {
        data,
        size: size as usize,
        release,
    };
    // a full bounded channel: wait for room (or for it to close)
    let me = current();
    let waited = wait_until(&me, true, |held| {
        let state = channel.state.get(held);
        if !state.full() || state.closed {
            return true;
        }
        state.senders.push(me.clone());
        false
    });
    if let Err(stop) = waited {
        drop(message);
        raise(stopped(stop));
        return;
    }

    let mut held = lock();
    let state = channel.state.get(&held);
    if state.closed {
        drop(held);
        drop(message);
        raise(Failure::here("can't send on a closed channel"));
        return;
    }
    state.messages.push_back(message);
    let receivers = std::mem::take(&mut state.receivers);
    for receiver in &receivers {
        wake(receiver, &mut held);
    }
}

/// Waits for the next message, giving its block (the receiver's to free)
/// and writing its size; null once the channel is closed and empty, or
/// when this task was cancelled (the flag set).
///
/// # Safety
///
/// `channel` must be a channel's handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_channel_receive(channel: *const Handle) -> *mut u8 {
    // SAFETY: the caller guarantees a channel's handle
    let channel = unsafe { self::channel(channel) };
    let me = current();
    let waited = wait_until(&me, true, |held| {
        let state = channel.state.get(held);
        if !state.messages.is_empty() || state.closed {
            return true;
        }
        state.receivers.push(me.clone());
        false
    });
    if let Err(stop) = waited {
        raise(stopped(stop));
        return std::ptr::null_mut();
    }

    let mut held = lock();
    let (message, senders) = channel.state.get(&held).take();
    for sender in &senders {
        wake(sender, &mut held);
    }
    match message {
        Some(mut message) => std::mem::replace(&mut message.data, std::ptr::null_mut()),
        None => std::ptr::null_mut(),
    }
}

/// The next message without waiting: its block (the receiver's to free),
/// with `got` set to 0; or null, with `got` 1 while the channel is open and
/// empty and 2 once it is closed and empty.
///
/// # Safety
///
/// `channel` must be a channel's handle and `got` writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_channel_try_receive(
    channel: *const Handle,
    got: *mut i64,
) -> *mut u8 {
    // SAFETY: the caller guarantees a channel's handle
    let channel = unsafe { self::channel(channel) };
    let mut held = lock();
    let state = channel.state.get(&held);
    let closed = state.closed;
    let (message, senders) = state.take();
    for sender in &senders {
        wake(sender, &mut held);
    }
    let (data, outcome) = match message {
        Some(mut message) => (
            std::mem::replace(&mut message.data, std::ptr::null_mut()),
            0,
        ),
        None => (std::ptr::null_mut(), if closed { 2 } else { 1 }),
    };
    // SAFETY: the caller guarantees `got` is writable
    unsafe { *got = outcome };
    data
}

/// Waits until one of the `count` channels at `channels` has a message or is
/// closed, or `nanoseconds` pass (negative: no limit); a waiting point.
///
/// # Safety
///
/// `channels` must point at `count` channels' handles.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_channel_wait_any(
    channels: *const *const Handle,
    count: i64,
    nanoseconds: i64,
) {
    let channels: Vec<&Arc<Channel>> = (0..count.max(0) as usize)
        // SAFETY: the caller guarantees `count` channels' handles there
        .map(|i| unsafe { self::channel(*channels.add(i)) })
        .collect();
    let me = current();
    let timer =
        (nanoseconds >= 0).then(|| start_timer(&me, Duration::from_nanos(nanoseconds as u64)));
    let waited = wait_until(&me, true, |held| {
        if timer
            .as_ref()
            .is_some_and(|t| t.fired.load(Ordering::Relaxed))
        {
            return true;
        }
        if channels.iter().any(|c| {
            let state = c.state.get(held);
            !state.messages.is_empty() || state.closed
        }) {
            return true;
        }
        for channel in &channels {
            channel.state.get(held).receivers.push(me.clone());
        }
        false
    });
    if let Some(entry) = &timer {
        stop_timer(entry);
    }
    // the channels that didn't wake this task still list it
    {
        let held = lock();
        for channel in &channels {
            channel
                .state
                .get(&held)
                .receivers
                .retain(|t| !Arc::ptr_eq(t, &me));
        }
    }
    if let Err(stop) = waited {
        raise(stopped(stop));
    }
}

/// Closes the channel: receivers stop once the messages sent are read.
///
/// # Safety
///
/// `channel` must be a channel's handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_channel_close(channel: *const Handle) {
    // SAFETY: the caller guarantees a channel's handle
    let channel = unsafe { self::channel(channel) };
    let mut held = lock();
    let state = channel.state.get(&held);
    state.closed = true;
    let receivers = std::mem::take(&mut state.receivers);
    let senders = std::mem::take(&mut state.senders);
    for task in receivers.iter().chain(&senders) {
        wake(task, &mut held);
    }
}

// Waiting on sockets (see the net module, which polls them)

struct IoState {
    /// How often the socket became readable, and writable, as the poller
    /// saw it: a task compares these before and after trying, so a change
    /// between its try and its wait isn't lost.
    readable: u64,
    writable: u64,
    waiters: Vec<Arc<Task>>,
}

/// A socket tasks wait on.
pub struct IoSource {
    state: Guarded<IoState>,
}

impl IoSource {
    pub fn new() -> Arc<IoSource> {
        Arc::new(IoSource {
            state: Guarded::new(IoState {
                readable: 0,
                writable: 0,
                waiters: Vec::new(),
            }),
        })
    }

    /// How often the socket has become readable (or writable) so far.
    pub fn seen(&self, writable: bool) -> u64 {
        let held = lock();
        let state = self.state.get(&held);
        if writable {
            state.writable
        } else {
            state.readable
        }
    }

    /// The poller saw the socket become readable or writable: who waits
    /// on it goes on.
    pub fn ready(&self, readable: bool, writable: bool) {
        let mut held = lock();
        let state = self.state.get(&held);
        if readable {
            state.readable += 1;
        }
        if writable {
            state.writable += 1;
        }
        let waiters = std::mem::take(&mut state.waiters);
        for waiter in &waiters {
            wake(waiter, &mut held);
        }
    }
}

/// How waiting on a socket ended.
pub enum IoWait {
    Ready,
    TimedOut,
    /// The task was cancelled; the flag is set.
    Cancelled,
}

/// Waits until the socket changes from `seen` (readable, or writable),
/// until `deadline`, or until the task is cancelled. Something outside the
/// program will wake it, so it is never a deadlock.
pub fn wait_io(source: &IoSource, writable: bool, seen: u64, deadline: Option<Instant>) -> IoWait {
    let me = current();
    let timer = deadline.map(|at| start_timer(&me, at.saturating_duration_since(Instant::now())));
    let fired = |timer: &Option<Arc<TimerEntry>>| {
        timer
            .as_ref()
            .is_some_and(|entry| entry.fired.load(Ordering::Relaxed))
    };
    lock().outside += 1;
    let mut changed = false;
    let waited = wait_until(&me, true, |held| {
        let state = source.state.get(held);
        let now = if writable {
            state.writable
        } else {
            state.readable
        };
        if now != seen {
            changed = true;
            return true;
        }
        if fired(&timer) {
            return true;
        }
        state.waiters.push(me.clone());
        false
    });
    lock().outside -= 1;
    if let Some(entry) = &timer {
        stop_timer(entry);
    }
    match waited {
        Err(Stop::Cancelled) => {
            raise(Failure::Cancelled);
            IoWait::Cancelled
        }
        Err(Stop::Deadlock) => IoWait::TimedOut,
        Ok(()) if changed => IoWait::Ready,
        Ok(()) => IoWait::TimedOut,
    }
}

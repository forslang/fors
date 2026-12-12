//! Keeping count of what is alive, so a test can tell that a program freed
//! everything it made.
//!
//! Every object the runtime allocates counts as alive until it is freed.
//! `main` calls [`fors_check_leaks`] last, after releasing its top-level
//! variables, and when the environment variable `FORS_CHECK_LEAKS` is set,
//! anything still alive is an error: a reference the compiled code never
//! gave up.
//!
//! Small blocks (structs, enum values, closures, short texts) come from a
//! pool of free blocks per size, see [`allocate`].

use std::alloc::{Layout, alloc, alloc_zeroed, dealloc, handle_alloc_error};
use std::cell::Cell;
use std::ptr::null_mut;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};

/// Objects allocated and not freed yet, counted in shards: tasks allocate
/// on several threads at once, and one shared counter would have every
/// thread writing the same cache line on every allocation. Each thread
/// counts in its own shard (an object freed on another thread than it was
/// made on makes one shard go up and another down), and the leak check adds
/// them up. Until a task starts, every count goes to the first shard.
#[repr(align(64))]
struct Shard(AtomicI64);

const SHARDS: usize = 64;
static ALIVE: [Shard; SHARDS] = [const { Shard(AtomicI64::new(0)) }; SHARDS];
static NEXT_SHARD: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

thread_local! {
    static SHARD: usize = NEXT_SHARD.fetch_add(1, Ordering::Relaxed) % SHARDS;
}

fn shard() -> &'static AtomicI64 {
    // before any task starts, the program's thread is the only one
    if SHARED.load(Ordering::Relaxed) {
        &ALIVE[SHARD.with(|shard| *shard)].0
    } else {
        &ALIVE[0].0
    }
}

/// Counts an object just allocated, when the leak check will look.
pub(crate) fn allocated() {
    if CHECK_LEAKS.load(Ordering::Relaxed) {
        shard().fetch_add(1, Ordering::Relaxed);
    }
}

/// Counts an object just freed, when the leak check will look.
pub(crate) fn freed() {
    if CHECK_LEAKS.load(Ordering::Relaxed) {
        shard().fetch_sub(1, Ordering::Relaxed);
    }
}

/// Turns the leak check on when `FORS_CHECK_LEAKS` is set; called before
/// the program makes anything, so every object is counted.
pub(crate) fn start() {
    if std::env::var_os("FORS_CHECK_LEAKS").is_some() {
        CHECK_LEAKS.store(true, Ordering::Relaxed);
    }
}

/// When `FORS_CHECK_LEAKS` is set and objects are still alive, says how many
/// on stderr and ends the program with exit code 1; otherwise does nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_check_leaks() {
    if !CHECK_LEAKS.load(Ordering::Relaxed) {
        return;
    }

    crate::tasks::settle();
    crate::tasks::drop_frozen();
    let alive: i64 = ALIVE
        .iter()
        .map(|shard| shard.0.load(Ordering::Relaxed))
        .sum();
    if alive != 0 {
        let objects = if alive == 1 {
            "object was"
        } else {
            "objects were"
        };
        crate::host::write_to(
            2,
            format!("fors: {alive} {objects} never freed\n").as_bytes(),
        );
        crate::host::exit_with(1);
    }
}

/// Whether to count objects and check for leaks at the end: set from
/// `FORS_CHECK_LEAKS` ([`start`]), or by WebAssembly's loader, which has
/// no environment, with [`fors_set_check_leaks`]. Without it nothing is
/// counted, which spares every allocation an atomic write.
static CHECK_LEAKS: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// Asks [`fors_check_leaks`] to check, from a loader with no environment.
#[unsafe(no_mangle)]
pub extern "C" fn fors_set_check_leaks() {
    CHECK_LEAKS.store(true, Ordering::Relaxed);
}

/// Small blocks are kept when freed, in a list per size (in steps of
/// [`STEP`] bytes, up to [`CLASSES`] steps), and given out again before
/// the system allocator is asked: a program makes and drops many structs,
/// enum values and short texts, and a free list is far cheaper than the
/// system's allocator. A freed block's first 8 bytes point to the next
/// free block of its size. Each thread has lists of its own. Without tasks
/// the program's thread is the only one, and its lists never hold more
/// than it once had in use. With tasks a block made on one thread (a
/// connection's task, by the thread that accepts) is often freed on
/// another, so once a task has started a list keeps at most [`KEPT`] bytes
/// of a class and gives the rest back to the system, or the freeing
/// thread's lists would grow for as long as the program runs.
const STEP: usize = 16;
const CLASSES: usize = 16;
const KEPT: usize = 256 * 1024;

/// Whether a task has started: from then on, lists are capped.
static SHARED: AtomicBool = AtomicBool::new(false);

/// Called when the first task starts.
#[cfg_attr(target_family = "wasm", allow(dead_code))]
pub(crate) fn tasks_started() {
    SHARED.store(true, Ordering::Relaxed);
}

/// A thread's free lists: each class's first free block, and how many.
struct Pool {
    free: [Cell<*mut u8>; CLASSES],
    count: [Cell<usize>; CLASSES],
}

thread_local! {
    static POOL: Pool = const {
        Pool {
            free: [const { Cell::new(null_mut()) }; CLASSES],
            count: [const { Cell::new(0) }; CLASSES],
        }
    };
}

/// The size class of a block of `size` bytes, when it is pooled: 1 for up
/// to 16 bytes, 2 for up to 32, and so on.
fn class(size: usize) -> Option<usize> {
    let class = size.div_ceil(STEP).max(1);
    (class <= CLASSES).then_some(class)
}

/// The layout a block of `size` bytes is allocated with: a whole size
/// class for a pooled one, so any block of the class can serve it.
fn block_layout(size: usize) -> Layout {
    let bytes = class(size).map_or(size, |class| class * STEP);
    Layout::from_size_align(bytes.max(1), 8).expect("a block fits in memory")
}

/// A block of at least `size` bytes, aligned to 8, from the pool when one of
/// its size is free, else from the system; its bytes zero when `zeroed`.
pub(crate) fn allocate(size: usize, zeroed: bool) -> *mut u8 {
    if let Some(class) = class(size) {
        let reused = POOL.with(|pool| {
            let head = pool.free[class - 1].get();
            if !head.is_null() {
                // SAFETY: a free block holds the next one's address first
                pool.free[class - 1].set(unsafe { head.cast::<*mut u8>().read() });
                pool.count[class - 1].set(pool.count[class - 1].get() - 1);
            }
            head
        });
        if !reused.is_null() {
            if zeroed {
                // SAFETY: the block has room for its whole size class
                unsafe { reused.write_bytes(0, class * STEP) };
            }
            return reused;
        }
    }

    let layout = block_layout(size);
    // SAFETY: the layout is never zero-sized
    let block = unsafe {
        if zeroed {
            alloc_zeroed(layout)
        } else {
            alloc(layout)
        }
    };
    if block.is_null() {
        handle_alloc_error(layout);
    }

    block
}

/// Gives a block from [`allocate`] back: to the pool when it is small,
/// else to the system.
///
/// # Safety
///
/// `block` must come from [`allocate`] with the same `size`, and may not
/// be used again.
pub(crate) unsafe fn release_block(block: *mut u8, size: usize) {
    let kept = class(size).is_some_and(|class| {
        POOL.with(|pool| {
            let kept = pool.count[class - 1].get();
            if kept * class * STEP >= KEPT && SHARED.load(Ordering::Relaxed) {
                return false;
            }
            // SAFETY: the block has room for an address, and is unused now
            unsafe { block.cast::<*mut u8>().write(pool.free[class - 1].get()) };
            pool.free[class - 1].set(block);
            pool.count[class - 1].set(kept + 1);
            true
        })
    });
    if !kept {
        // SAFETY: the caller guarantees a block allocated with this layout
        unsafe { dealloc(block, block_layout(size)) };
    }
}

/// A new block of `size` zero bytes for a struct or an enum value, which
/// the compiled code fills in: its first 8 bytes are its reference count,
/// set to 1 there.
#[unsafe(no_mangle)]
pub extern "C" fn fors_alloc(size: i64) -> *mut u8 {
    let block = allocate(size as usize, true);
    allocated();
    block
}

/// Frees a block from [`fors_alloc`], once the compiled code has released
/// what it held.
///
/// # Safety
///
/// `block` must come from [`fors_alloc`] with the same `size`, and may not
/// be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_free(block: *mut u8, size: i64) {
    // SAFETY: the caller guarantees a block from fors_alloc of this size
    unsafe { release_block(block, size as usize) }
    freed();
}

/// Takes another reference to a struct or enum value: its count is its
/// first 8 bytes. Nothing for null, or for a constant, whose count is -1.
///
/// # Safety
///
/// `object` must be null or point to a live object.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_object_retain(object: *mut i64) {
    // SAFETY: the caller guarantees a live object, or null
    unsafe {
        if !object.is_null() && *object != -1 {
            *object += 1;
        }
    }
}

/// Gives up a reference to a struct or enum value, and says whether it was
/// the last, when the compiled code releases what it holds and frees it
/// with [`fors_free`]. False for null and constants.
///
/// # Safety
///
/// `object` must be null or point to a live object, and the reference
/// given up may not be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_object_release(object: *mut i64) -> bool {
    // SAFETY: the caller guarantees a live object, or null
    unsafe {
        if object.is_null() || *object == -1 {
            return false;
        }

        *object -= 1;
        *object == 0
    }
}

/// Makes a struct, enum value or function value a constant (see the tasks
/// module): its count -1, so nothing changes or frees it again, and it no
/// longer counts as alive for the leak check.
///
/// # Safety
///
/// `object` must point to a live object.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_object_freeze(object: *mut i64) {
    // SAFETY: the caller guarantees a live object
    unsafe {
        if *object != -1 {
            *object = -1;
            freed();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{CLASSES, KEPT, POOL, STEP, allocate, release_block, tasks_started};

    fn kept(class: usize) -> usize {
        POOL.with(|pool| pool.count[class - 1].get())
    }

    // Blocks made on one thread and freed on another (what a server's
    // tasks do) stop piling up on the freeing thread once tasks run: its
    // list keeps KEPT bytes of a class, and gives the rest to the system.
    #[test]
    fn a_thread_freeing_others_blocks_keeps_a_bounded_list() {
        tasks_started();
        let size = 48;
        let class = size / STEP;
        let made: Vec<usize> = std::thread::spawn(move || {
            (0..20_000).map(|_| allocate(size, true) as usize).collect()
        })
        .join()
        .expect("the thread making them ends");
        std::thread::spawn(move || {
            for block in made {
                // SAFETY: each block came from allocate with this size
                unsafe { release_block(block as *mut u8, size) };
            }
            assert_eq!(kept(class), KEPT.div_ceil(class * STEP));
            // the list still serves blocks first
            let again = allocate(size, true);
            assert_eq!(kept(class), KEPT.div_ceil(class * STEP) - 1);
            // SAFETY: as above
            unsafe { release_block(again, size) };
        })
        .join()
        .expect("the freeing thread ends");
        assert!(CLASSES * STEP >= size);
    }
}

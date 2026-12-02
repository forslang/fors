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
use std::sync::atomic::{AtomicI64, Ordering};

/// Objects allocated and not freed yet. A program runs on one thread, so
/// the atomic only makes the static safe to share, and Relaxed is enough.
static ALIVE: AtomicI64 = AtomicI64::new(0);

/// Counts an object just allocated.
pub(crate) fn allocated() {
    ALIVE.fetch_add(1, Ordering::Relaxed);
}

/// Counts an object just freed.
pub(crate) fn freed() {
    ALIVE.fetch_sub(1, Ordering::Relaxed);
}

/// When `FORS_CHECK_LEAKS` is set and objects are still alive, says how many
/// on stderr and ends the program with exit code 1; otherwise does nothing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_check_leaks() {
    if std::env::var_os("FORS_CHECK_LEAKS").is_none() && !CHECK_LEAKS.load(Ordering::Relaxed) {
        return;
    }

    crate::tasks::settle();
    crate::tasks::drop_frozen();
    let alive = ALIVE.load(Ordering::Relaxed);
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

/// Whether to check for leaks without `FORS_CHECK_LEAKS`: WebAssembly has
/// no environment, so its loader asks with [`fors_set_check_leaks`].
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
/// free block of its size. The lists belong to the thread the program runs
/// on (see the stack module), the only one that allocates.
const STEP: usize = 16;
const CLASSES: usize = 16;

thread_local! {
    static FREE: [Cell<*mut u8>; CLASSES] = const { [const { Cell::new(null_mut()) }; CLASSES] };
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
        let reused = FREE.with(|free| {
            let head = free[class - 1].get();
            if !head.is_null() {
                // SAFETY: a free block holds the next one's address first
                free[class - 1].set(unsafe { head.cast::<*mut u8>().read() });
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
    match class(size) {
        Some(class) => FREE.with(|free| {
            // SAFETY: the block has room for an address, and is unused now
            unsafe { block.cast::<*mut u8>().write(free[class - 1].get()) };
            free[class - 1].set(block);
        }),
        // SAFETY: the caller guarantees a block allocated with this layout
        None => unsafe { dealloc(block, block_layout(size)) },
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

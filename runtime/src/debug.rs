//! What a debugger asks a paused program: a value as Fors shows it, where
//! a map's or a set's items are, and a call of one of its functions.
//!
//! A debug build describes each variable's type to the debugger along
//! with its type's [`Desc`] (see the compiler's `LlvmEmitter.Debug`), and
//! the debugger's script for Fors values (`editors/vscode/lldb/fors_lldb.py`)
//! calls [`fors_debug_show`] in the paused program with the descriptor and
//! the variable's address, reading the text it gives back.

use crate::builder::{self, fors_builder_finish, fors_builder_limited};
use crate::desc::Desc;
use crate::text::fors_text_release;
use crate::tree::{self, Tree};
use std::cell::{Cell, RefCell};

thread_local! {
    /// The last value shown on this thread, ending in a zero byte, kept
    /// until the next for the debugger to read.
    static SHOWN: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };

    /// Whether this thread is running a debugger's call (see
    /// [`fors_debug_call`]).
    static CALLING: Cell<bool> = const { Cell::new(false) };

    /// Why the debugger's last call on this thread stopped, ending in a zero
    /// byte, or empty.
    static FAILURE: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

/// A function's entry for a debugger (see the compiler's
/// `LlvmEmitter.DebugEntries`): the arguments' slots, and the result's.
pub type Entry = unsafe extern "C" fn(*mut u8, *mut u8);

/// Runs a debugger's call of one of the program's functions, through its
/// entry, in the paused program. A runtime error or anything else that
/// would end the program ([`ending`]) ends the call instead: its reason is
/// kept for [`fors_debug_call_end`] and the call aborts, which the debugger
/// undoes, leaving the program as it was paused.
///
/// # Safety
///
/// `entry` must be a function's entry, and `args` and `result` what it
/// takes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_debug_call(entry: Entry, args: *mut u8, result: *mut u8) {
    FAILURE.with(|failure| failure.borrow_mut().clear());
    CALLING.set(true);
    // SAFETY: the caller guarantees the entry and what it takes
    unsafe { entry(args, result) };
    CALLING.set(false);
}

/// After a debugger's call that didn't return: why it stopped (a C string
/// that stays until the next call), or null when it didn't say (it ran too
/// long and the debugger stopped it). The thread is no longer in the call.
#[unsafe(no_mangle)]
pub extern "C" fn fors_debug_call_end() -> *const u8 {
    CALLING.set(false);
    FAILURE.with(|failure| {
        let failure = failure.borrow();
        if failure.is_empty() {
            std::ptr::null()
        } else {
            failure.as_ptr()
        }
    })
}

/// What would end the program, inside a debugger's call: keeps the reason
/// and aborts the call. Outside one, nothing.
pub fn ending(reason: &str) {
    if !CALLING.get() {
        return;
    }

    CALLING.set(false);
    FAILURE.with(|failure| {
        let mut failure = failure.borrow_mut();
        failure.clear();
        failure.extend_from_slice(reason.as_bytes());
        failure.push(0);
    });
    std::process::abort()
}

/// The value at `slot` written as it shows inside a list (texts quoted),
/// cut after about `limit` bytes, as a C string that stays until the next
/// call on this thread.
///
/// # Safety
///
/// `desc` must be a type's descriptor and `slot` the address of a value of
/// that type.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_debug_show(desc: *const Desc, slot: *const u8, limit: i64) -> *const u8 {
    let made = fors_builder_limited(limit);
    // SAFETY: the caller guarantees the value's type and address
    unsafe { ((*desc).write)(made, slot) };
    // SAFETY: made above, not finished yet
    let written = unsafe { builder::bytes(made) }.clone();
    // SAFETY: as above; the text it gives is released at once
    unsafe { fors_text_release(fors_builder_finish(made)) };
    SHOWN.with(|shown| {
        let mut shown = shown.borrow_mut();
        shown.clear();
        shown.extend_from_slice(&written);
        shown.push(0);
        shown.as_ptr()
    })
}

/// The address of a map's or a set's item at `index` in order (a map's is
/// its `(key, value)` entry), or null past the last: their items are kept
/// in chunks the debugger can't read itself.
///
/// # Safety
///
/// `tree` must point to a live map or set.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_debug_item(tree: *const Tree, index: i64) -> *const u8 {
    if index < 0 {
        return std::ptr::null();
    }
    // SAFETY: the caller guarantees a live tree
    unsafe { tree::item_at(tree, index as usize) }
}

//! Lists, and what the compiled code does with them.
//!
//! A list is a pointer to one block of memory: a [`List`] header (its
//! reference count, its length and the kind of its items), followed right
//! after by its items, 8 bytes each: an int as it is, a bool as 0 or 1, a
//! text or a list as its pointer. The compiled code reads the length and the
//! items itself, at the same places (`%list` in its IR), and writes the
//! items of a list it has just made with [`fors_list_new`].
//!
//! A list holds a reference to each text or list in it, given up when the
//! list is freed. The functions here borrow their arguments, as the text
//! ones do, so an item they put in a new list is retained; a list they
//! return is new, with the count 1.

use std::alloc::{Layout, alloc_zeroed, dealloc, handle_alloc_error};
use std::io::Write;
use std::mem::{align_of, size_of};
use std::ptr::copy_nonoverlapping;

use crate::memory;
use crate::text::{self, Text};

/// A list's header; its items follow it in the same block.
#[repr(C)]
pub struct List {
    /// References to the list.
    count: i64,
    /// How many items follow the header.
    length: i64,
    /// What the items are: [`INT`], [`BOOL`], [`TEXT`] or [`LIST`].
    tag: i64,
}

/// Ints, and the items of an empty list, which has none.
const INT: i64 = 0;
const BOOL: i64 = 1;
const TEXT: i64 = 2;
const LIST: i64 = 3;

/// Where a list's items start, counted from the header.
const HEADER: usize = size_of::<List>();

/// The size of an item.
const ITEM: usize = size_of::<i64>();

/// Whether items of this kind are held by reference count.
fn counted(tag: i64) -> bool {
    tag == TEXT || tag == LIST
}

/// The block of a list of `length` items.
///
/// # Panics
///
/// If the list would be larger than memory allows; with `panic = "abort"`
/// the process stops.
fn layout(length: usize) -> Layout {
    length
        .checked_mul(ITEM)
        .and_then(|items| items.checked_add(HEADER))
        .and_then(|size| Layout::from_size_align(size, align_of::<List>()).ok())
        .expect("a list fits in memory")
}

/// A new list of `length` items, all 0 for now, its count 1.
fn make(tag: i64, length: usize) -> *mut List {
    let layout = layout(length);
    // SAFETY: the layout is never zero-sized, since it holds the header
    let block = unsafe { alloc_zeroed(layout) };
    if block.is_null() {
        handle_alloc_error(layout);
    }

    let list = block.cast::<List>();
    // SAFETY: the block was just allocated with room for the header,
    // aligned for it
    unsafe {
        list.write(List {
            count: 1,
            length: length as i64,
            tag,
        });
    }

    memory::allocated();
    list
}

/// The address of a list's item.
///
/// # Safety
///
/// `list` must point to a live list with more than `index` items.
unsafe fn slot(list: *const List, index: usize) -> *mut i64 {
    // SAFETY: the caller guarantees the item is inside the list's block
    unsafe {
        list.cast::<u8>()
            .cast_mut()
            .add(HEADER + index * ITEM)
            .cast::<i64>()
    }
}

/// The length of a list.
///
/// # Safety
///
/// `list` must point to a live list.
unsafe fn length(list: *const List) -> usize {
    // SAFETY: the caller guarantees a live list
    unsafe { (*list).length as usize }
}

/// Takes another reference to the text or list in an item.
///
/// # Safety
///
/// `slot` must be an item of a live list whose items are `tag`.
unsafe fn retain_item(slot: *const i64, tag: i64) {
    // SAFETY: an item of a counted kind holds a live text's or list's pointer
    unsafe {
        match tag {
            TEXT => text::fors_text_retain(slot.cast::<*mut Text>().read()),
            LIST => fors_list_retain(slot.cast::<*mut List>().read()),
            _ => {}
        }
    }
}

/// Gives up the reference an item holds to its text or list.
///
/// # Safety
///
/// As [`retain_item`], and the item may not be used again.
unsafe fn release_item(slot: *const i64, tag: i64) {
    // SAFETY: an item of a counted kind holds a reference of its own
    unsafe {
        match tag {
            TEXT => text::fors_text_release(slot.cast::<*mut Text>().read()),
            LIST => fors_list_release(slot.cast::<*mut List>().read()),
            _ => {}
        }
    }
}

/// A new list of `length` items whose kind is `tag`, all 0, its count 1.
/// The compiled code then writes every item, handing each one's reference
/// to the list.
#[unsafe(no_mangle)]
pub extern "C" fn fors_list_new(tag: i64, length: i64) -> *mut List {
    make(
        tag,
        usize::try_from(length).expect("a list's length isn't negative"),
    )
}

/// Takes another reference to a list. Nothing for null.
///
/// # Safety
///
/// `list` must be null or point to a live list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_retain(list: *mut List) {
    // SAFETY: the caller guarantees a live list, or null
    unsafe {
        if !list.is_null() {
            (*list).count += 1;
        }
    }
}

/// Gives up a reference to a list, freeing it, and giving up what its items
/// hold, when it was the last. Nothing for null.
///
/// # Safety
///
/// `list` must be null or point to a live list, and the caller must hold the
/// reference it gives up: after this, it may not use the list again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_release(list: *mut List) {
    // SAFETY: the caller guarantees a live list, or null, and a reference to
    // give up; the block was allocated by `make` with this layout
    unsafe {
        if list.is_null() {
            return;
        }

        (*list).count -= 1;
        if (*list).count != 0 {
            return;
        }

        let items = length(list);
        let tag = (*list).tag;
        if counted(tag) {
            for index in 0..items {
                release_item(slot(list, index), tag);
            }
        }

        dealloc(list.cast::<u8>(), layout(items));
        memory::freed();
    }
}

/// A new list of `parts`' items, one list after the other, of kind `tag`,
/// each item it holds retained.
///
/// # Safety
///
/// Every part must point to a live list whose items are `tag`, or none.
unsafe fn joined(parts: &[*const List], tag: i64, extra: usize) -> *mut List {
    // SAFETY: the caller guarantees live lists
    unsafe {
        let total = parts
            .iter()
            .try_fold(extra, |sum, &part| sum.checked_add(length(part)))
            .expect("a list fits in memory");
        let list = make(tag, total);
        let mut at = 0;
        for &part in parts {
            let count = length(part);
            copy_nonoverlapping(slot(part, 0), slot(list, at), count);
            at += count;
        }

        if counted(tag) {
            for index in 0..at {
                retain_item(slot(list, index), tag);
            }
        }

        list
    }
}

/// `a ++ b`: a new list of `a`'s items then `b`'s, of kind `tag` (the
/// compiler's; one of them may be an empty list made with another).
///
/// # Safety
///
/// `a` and `b` must point to live lists whose items are `tag`, or none.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_concat(a: *const List, b: *const List, tag: i64) -> *mut List {
    // SAFETY: the caller guarantees two live lists
    unsafe { joined(&[a, b], tag, 0) }
}

/// `xs >> push(x)` for an int or bool item: a new list of `list`'s items and
/// `item`.
///
/// # Safety
///
/// `list` must point to a live list whose items are `tag`, or none.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_push_value(list: *const List, item: i64, tag: i64) -> *mut List {
    // SAFETY: the caller guarantees a live list; the new one has room for
    // one more item after the copied ones
    unsafe {
        let pushed = joined(&[list], tag, 1);
        slot(pushed, length(list)).write(item);
        pushed
    }
}

/// `xs >> push(x)` for a text or list item: a new list of `list`'s items and
/// `item`, retained.
///
/// # Safety
///
/// `list` must point to a live list whose items are `tag`, or none, and
/// `item` to a live text or list as `tag` says.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_push_pointer(
    list: *const List,
    item: *mut u8,
    tag: i64,
) -> *mut List {
    // SAFETY: as fors_list_push_value, and the item is live
    unsafe {
        let pushed = joined(&[list], tag, 1);
        let at = slot(pushed, length(list));
        at.cast::<*mut u8>().write(item);
        retain_item(at, tag);
        pushed
    }
}

/// `a == b`: the same items in the same order, compared by what they are
/// (texts by their bytes, lists item by item).
///
/// # Safety
///
/// `a` and `b` must point to live lists of items of one kind, or none.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_equal(a: *const List, b: *const List) -> bool {
    // SAFETY: the caller guarantees two live lists
    unsafe {
        if std::ptr::eq(a, b) {
            return true;
        }

        let items = length(a);
        if items != length(b) {
            return false;
        }

        let tag = (*a).tag;
        (0..items).all(|index| {
            let (left, right) = (slot(a, index), slot(b, index));
            match tag {
                TEXT => text::fors_text_equal(
                    left.cast::<*const Text>().read(),
                    right.cast::<*const Text>().read(),
                ),
                LIST => fors_list_equal(
                    left.cast::<*const List>().read(),
                    right.cast::<*const List>().read(),
                ),
                _ => left.read() == right.read(),
            }
        })
    }
}

/// A list as `print` shows it, as the VM's does: `[1, 2]`, its texts quoted
/// with `\`, `"`, line breaks, tabs and `{` escaped (`["a\n"]`), so what is
/// printed reads back as code.
///
/// # Safety
///
/// `list` must point to a live list.
pub(crate) unsafe fn write(list: *const List, out: &mut Vec<u8>) {
    // SAFETY: the caller guarantees a live list, whose items are its tag's
    unsafe {
        let tag = (*list).tag;
        out.push(b'[');
        for index in 0..length(list) {
            if index > 0 {
                out.extend_from_slice(b", ");
            }

            let item = slot(list, index);
            match tag {
                BOOL => out.extend_from_slice(if item.read() != 0 { b"true" } else { b"false" }),
                TEXT => quote(text::bytes(item.cast::<*const Text>().read()), out),
                LIST => write(item.cast::<*const List>().read(), out),
                INT => write!(out, "{}", item.read()).expect("a Vec can be written to"),
                _ => unreachable!("the compiler only makes lists of the four kinds"),
            }
        }

        out.push(b']');
    }
}

/// A text inside a list: in quotes, escaped as the VM escapes it. The bytes
/// escaped are plain ASCII, which never appears inside another UTF-8
/// character, so the text can be walked byte by byte.
fn quote(text: &[u8], out: &mut Vec<u8>) {
    out.push(b'"');
    for &byte in text {
        match byte {
            b'\\' => out.extend_from_slice(b"\\\\"),
            b'"' => out.extend_from_slice(b"\\\""),
            b'\n' => out.extend_from_slice(b"\\n"),
            b'\r' => out.extend_from_slice(b"\\r"),
            b'\t' => out.extend_from_slice(b"\\t"),
            b'{' => out.extend_from_slice(b"\\{"),
            _ => out.push(byte),
        }
    }

    out.push(b'"');
}

/// A list as text, as `string` shows it (see [`write`]).
///
/// # Safety
///
/// `list` must point to a live list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_from_list(list: *const List) -> *mut Text {
    let mut out = Vec::new();
    // SAFETY: the caller guarantees a live list
    unsafe { write(list, &mut out) };
    text::make(&out)
}

//! Lists, and what the compiled code does with them.
//!
//! A list is a pointer to one block of memory: a [`List`] header (its
//! reference count, its length, how many items it has room for, and the
//! [`Desc`] of its items), followed by its items, each `desc.size` bytes,
//! one after the other. The compiled code reads the length and the items
//! itself, at the same places (`%list` in its IR), and writes the items of a
//! list it has just made with [`fors_list_new`].
//!
//! A list holds a reference to whatever its items hold, given up when the
//! list is freed. The functions here borrow their arguments, as the text
//! ones do, so an item they copy into a new list is retained; a list they
//! return is new, with the count 1. [`fors_list_append`] is the exception:
//! it takes over both the list and the item, for a list being built.

use std::alloc::{Layout, alloc_zeroed, dealloc, handle_alloc_error, realloc};
use std::mem::{align_of, size_of};
use std::ptr::copy_nonoverlapping;

use crate::builder::{self, Builder};
use crate::desc::Desc;
use crate::memory;

/// A list's header; its items follow it in the same block.
#[repr(C)]
pub struct List {
    /// References to the list.
    pub(crate) count: i64,
    /// How many items follow the header.
    pub(crate) length: i64,
    /// How many items the block has room for.
    capacity: i64,
    /// What the items are.
    pub(crate) desc: *const Desc,
}

/// Where a list's items start, counted from the header.
const HEADER: usize = size_of::<List>();

/// The block of a list with room for `capacity` items of `size` bytes.
///
/// # Panics
///
/// If the list would be larger than memory allows; with `panic = "abort"`
/// the process stops.
fn layout(capacity: usize, size: usize) -> Layout {
    capacity
        .checked_mul(size)
        .and_then(|items| items.checked_add(HEADER))
        .and_then(|bytes| Layout::from_size_align(bytes, align_of::<List>()).ok())
        .expect("a list fits in memory")
}

/// A new list of `length` items, all zero bytes for now, its count 1.
pub(crate) fn make(desc: *const Desc, length: usize) -> *mut List {
    // SAFETY: the compiled code passes a descriptor that lives as long as
    // the program
    let size = unsafe { (*desc).size() };
    let layout = layout(length, size);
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
            capacity: length as i64,
            desc,
        });
    }

    memory::allocated();
    list
}

/// The address of a list's item.
///
/// # Safety
///
/// `list` must point to a live list with room for more than `index` items.
pub(crate) unsafe fn slot(list: *const List, index: usize) -> *mut u8 {
    // SAFETY: the caller guarantees the item is inside the list's block
    unsafe {
        let size = (*(*list).desc).size();
        list.cast::<u8>().cast_mut().add(HEADER + index * size)
    }
}

/// The length of a list.
///
/// # Safety
///
/// `list` must point to a live list.
pub(crate) unsafe fn length(list: *const List) -> usize {
    // SAFETY: the caller guarantees a live list
    unsafe { (*list).length as usize }
}

/// The descriptor of a list's items.
///
/// # Safety
///
/// `list` must point to a live list.
unsafe fn desc<'a>(list: *const List) -> &'a Desc {
    // SAFETY: the caller guarantees a live list, whose descriptor lives as
    // long as the program
    unsafe { &*(*list).desc }
}

/// A new list of `length` items described by `desc`, all zero bytes, its
/// count 1. The compiled code then writes every item, handing each one's
/// references to the list.
///
/// # Safety
///
/// `desc` must point to a descriptor that lives as long as the program.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_new(desc: *const Desc, length: i64) -> *mut List {
    make(desc, length as usize)
}

/// A new list of a range's ints, from `start` up to `end` (not included):
/// a range given where a list is wanted. `desc` describes ints.
///
/// # Safety
///
/// `desc` must point to the descriptor of ints, which lives as long as the
/// program.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_of_range(desc: *const Desc, start: i64, end: i64) -> *mut List {
    let count = if end > start {
        end.wrapping_sub(start) as u64
    } else {
        0
    };
    let count = usize::try_from(count).expect("a list fits in memory");
    let list = make(desc, count);
    for i in 0..count {
        // SAFETY: the list was made with room for `count` ints
        unsafe {
            slot(list, i)
                .cast::<i64>()
                .write_unaligned(start.wrapping_add(i as i64))
        }
    }

    list
}

/// Takes another reference to a list. Nothing for null.
///
/// # Safety
///
/// `list` must be null or point to a live list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_retain(list: *mut List) {
    // SAFETY: the caller guarantees a live list; a constant's count (-1, a
    // list frozen for tasks) is left alone
    unsafe {
        if list.is_null() || (*list).count == -1 {
            return;
        }

        (*list).count += 1
    }
}

/// Gives up a reference to a list; the last one releases its items and
/// frees it. Nothing for null.
///
/// # Safety
///
/// `list` must be null or point to a live list, and the reference given up
/// may not be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_release(list: *mut List) {
    // SAFETY: the caller guarantees a live list; once the count reaches 0
    // nothing else refers to it, so its items and block can go; a
    // constant's (-1) is never freed
    unsafe {
        if list.is_null() || (*list).count == -1 {
            return;
        }

        (*list).count -= 1;
        if (*list).count > 0 {
            return;
        }

        let desc = desc(list);
        for index in 0..length(list) {
            (desc.release)(slot(list, index));
        }

        let layout = layout((*list).capacity as usize, desc.size());
        dealloc(list.cast::<u8>(), layout);
    }

    memory::freed();
}

/// A new list of the items of each part, one after the other, then
/// `extra` zeroed items, described by `desc`, each copied item retained.
///
/// # Safety
///
/// Each part must point to a live list whose items `desc` describes.
pub(crate) unsafe fn joined(parts: &[*const List], desc: *const Desc, extra: usize) -> *mut List {
    // SAFETY: the caller guarantees live lists of these items
    unsafe {
        let total = parts.iter().map(|&part| length(part)).sum::<usize>() + extra;
        let list = make(desc, total);
        let size = (*desc).size();
        let mut at = 0;
        for &part in parts {
            let count = length(part);
            if count > 0 {
                copy_nonoverlapping(slot(part, 0), slot(list, at), count * size);
            }
            at += count;
        }

        for index in 0..at {
            ((*desc).retain)(slot(list, index));
        }

        list
    }
}

/// `a ++ b`: a new list of a's items, then b's.
///
/// # Safety
///
/// `a` and `b` must point to live lists whose items `desc` describes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_concat(
    a: *const List,
    b: *const List,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller guarantees both lists
    unsafe { joined(&[a, b], desc, 0) }
}

/// `a ++ b` with `a` taken over: `b`'s items (retained) added at the end of
/// `a` in place when nothing else refers to it, growing it as `push` does;
/// otherwise a new list, `a`'s reference given up.
///
/// # Safety
///
/// `a` and `b` must point to live lists whose items `desc` describes, the
/// caller giving up its reference to `a`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_concat_owned(
    a: *mut List,
    b: *const List,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller guarantees both lists and hands `a` over
    unsafe {
        if (*a).count != 1 || (*a).desc != desc || std::ptr::eq(a, b) {
            let joined = joined(&[a, b], desc, 0);
            fors_list_release(a);
            return joined;
        }

        let size = (*desc).size();
        let extra = length(b);
        let mut list = a;
        for index in 0..extra {
            list = with_room(list);
            let item = slot(list, length(list));
            copy_nonoverlapping(slot(b.cast_mut(), index), item, size);
            ((*desc).retain)(item);
            (*list).length += 1;
        }
        list
    }
}

/// `xs >> push(x)`: a new list of the list's items and then the item at
/// `item`, which is retained.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, and
/// `item` to a value of that type.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_push(
    list: *const List,
    item: *const u8,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller guarantees the list and the item
    unsafe {
        let pushed = joined(&[list], desc, 1);
        let last = slot(pushed, length(pushed) - 1);
        copy_nonoverlapping(item, last, (*desc).size());
        ((*desc).retain)(last);
        pushed
    }
}

/// Adds the item at `item` to the end of a list being built, taking over
/// the list (whose count must be 1) and the item's references, and gives
/// the list, which may have moved.
///
/// # Safety
///
/// `list` must point to a live list that nothing else refers to, and
/// `item` to a value of its items' type, which may not be released after.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_append(list: *mut List, item: *const u8) -> *mut List {
    // SAFETY: the caller hands over the list and the item
    unsafe {
        let size = desc(list).size();
        let list = with_room(list);
        copy_nonoverlapping(item, slot(list, length(list)), size);
        (*list).length += 1;
        list
    }
}

/// The list with room for one more item: itself, or grown (moved) when it
/// is full.
///
/// # Safety
///
/// `list` must point to a live list that nothing else refers to.
unsafe fn with_room(list: *mut List) -> *mut List {
    // SAFETY: the caller hands over the list
    unsafe {
        if (*list).length < (*list).capacity {
            return list;
        }

        let size = desc(list).size();
        let old = layout((*list).capacity as usize, size);
        let capacity = ((*list).capacity as usize * 2).max(4);
        let new = layout(capacity, size);
        let block = realloc(list.cast::<u8>(), old, new.size());
        if block.is_null() {
            handle_alloc_error(new);
        }

        let list = block.cast::<List>();
        (*list).capacity = capacity as i64;
        list
    }
}

/// The list itself when nothing else refers to it, so that it can be
/// changed in place; otherwise a copy of it, the reference taken over
/// given up.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up.
unsafe fn unique(list: *mut List, desc: *const Desc) -> *mut List {
    // SAFETY: the caller hands over the list
    unsafe {
        if (*list).count == 1 && (*list).desc == desc {
            return list;
        }

        let copy = joined(&[list], desc, 0);
        fors_list_release(list);
        copy
    }
}

/// `std.system.list_insert`: the list (taken over) with the item at `item`
/// (whose references it takes over) put in before item `index`, which may
/// be the list's length; changed in place when nothing else refers to it.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up, and `item` to a value of that type, which
/// may not be released after.
///
/// # Panics
///
/// If `index` is outside 0 to the list's length.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_insert_owned(
    list: *mut List,
    index: i64,
    item: *const u8,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller hands over the list and the item
    unsafe {
        assert!(
            index >= 0 && index <= (*list).length,
            "an insert inside the list"
        );
        let index = index as usize;
        let size = (*desc).size();
        let list = with_room(unique(list, desc));
        let after = length(list) - index;
        std::ptr::copy(slot(list, index), slot(list, index + 1), after * size);
        copy_nonoverlapping(item, slot(list, index), size);
        (*list).length += 1;
        list
    }
}

/// `std.system.list_replace`: the list (taken over) with item `index`
/// replaced by the item at `item` (whose references it takes over); changed
/// in place when nothing else refers to it.
///
/// # Safety
///
/// As [`fors_list_insert_owned`].
///
/// # Panics
///
/// If `index` is outside the list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_replace_owned(
    list: *mut List,
    index: i64,
    item: *const u8,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller hands over the list and the item
    unsafe {
        assert!(index >= 0 && index < (*list).length, "an item of the list");
        let index = index as usize;
        let list = unique(list, desc);
        ((*desc).release)(slot(list, index));
        copy_nonoverlapping(item, slot(list, index), (*desc).size());
        list
    }
}

/// `std.system.list_remove_at`: the list (taken over) without item
/// `index`; changed in place when nothing else refers to it.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up.
///
/// # Panics
///
/// If `index` is outside the list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_remove_owned(
    list: *mut List,
    index: i64,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller hands over the list
    unsafe {
        assert!(index >= 0 && index < (*list).length, "an item of the list");
        let index = index as usize;
        let size = (*desc).size();
        let list = unique(list, desc);
        ((*desc).release)(slot(list, index));
        let after = length(list) - index - 1;
        std::ptr::copy(slot(list, index + 1), slot(list, index), after * size);
        (*list).length -= 1;
        list
    }
}

/// `std.lists.sort`: the list (taken over) in the order its items'
/// `compare` gives, sorted in place when nothing else refers to it. The sort
/// is a stable merge sort over the items' indices, asking `compare(right,
/// left)` as the standard library's merge sort did; the items' bytes are
/// then moved once into their places, so no reference changes hands.
/// Written by hand rather than with `sort_by`, which may stop the program
/// when a `compare` written in Fors isn't a total order.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_sort_owned(list: *mut List, desc: *const Desc) -> *mut List {
    // SAFETY: the caller hands over the list
    unsafe {
        let list = unique(list, desc);
        let count = length(list);
        if count < 2 {
            return list;
        }

        let compare = (*desc).compare;
        let mut order: Vec<usize> = (0..count).collect();
        let mut merged = vec![0; count];
        let mut width = 1;
        while width < count {
            let mut start = 0;
            while start < count {
                let middle = (start + width).min(count);
                let end = (start + 2 * width).min(count);
                let (mut left, mut right) = (start, middle);
                for place in merged.iter_mut().take(end).skip(start) {
                    let take_right = left == middle
                        || right < end
                            && compare(slot(list, order[right]), slot(list, order[left])) < 0;
                    if take_right {
                        *place = order[right];
                        right += 1;
                    } else {
                        *place = order[left];
                        left += 1;
                    }
                }

                start = end;
            }

            std::mem::swap(&mut order, &mut merged);
            width *= 2;
        }

        let size = (*desc).size();
        let mut items = vec![0u8; count * size];
        for (place, &index) in order.iter().enumerate() {
            copy_nonoverlapping(
                slot(list, index),
                items.as_mut_ptr().add(place * size),
                size,
            );
        }
        copy_nonoverlapping(items.as_ptr(), slot(list, 0), count * size);
        list
    }
}

/// `std.system.map_find` and `set_find`: where `key` is among a list kept
/// in order (a map's entries, whose key starts each entry, or a set's
/// items), found by a binary search through `compare` (the key type's order
/// for keys, taking the addresses of an entry and of the key): its index,
/// or when it isn't there, minus one minus the index it would go at. The
/// list and the key are only read.
///
/// # Safety
///
/// `list` must point to a live list kept in `compare`'s order, `key` to a
/// value of its key type, and `compare` read a key at each address.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_search(
    list: *const List,
    key: *const u8,
    compare: unsafe extern "C" fn(*const u8, *const u8) -> i64,
) -> i64 {
    // SAFETY: the caller guarantees a live list in order and a key
    unsafe {
        let mut low = 0i64;
        let mut high = (*list).length - 1;
        while low <= high {
            let middle = low + (high - low) / 2;
            let order = compare(slot(list, middle as usize), key);
            if order == 0 {
                return middle;
            }

            if order < 0 {
                low = middle + 1;
            } else {
                high = middle - 1;
            }
        }

        -low - 1
    }
}

/// Whether two lists have equal items, in the same order.
///
/// # Safety
///
/// `a` and `b` must point to live lists of the same type of item.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_equal(a: *const List, b: *const List) -> bool {
    // SAFETY: the caller guarantees both lists
    unsafe {
        if length(a) != length(b) {
            return false;
        }

        let desc = desc(a);
        (0..length(a)).all(|index| (desc.equal)(slot(a, index), slot(b, index)))
    }
}

/// The order of two lists, item by item, a shorter list first when one
/// starts the other: -1, 0 or 1.
///
/// # Safety
///
/// As [`fors_list_equal`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_compare(a: *const List, b: *const List) -> i64 {
    // SAFETY: the caller guarantees both lists
    unsafe {
        let desc = desc(a);
        for index in 0..length(a).min(length(b)) {
            let order = (desc.compare)(slot(a, index), slot(b, index));
            if order != 0 {
                return order;
            }
        }

        (length(a).cmp(&length(b))) as i64
    }
}

/// Writes a list as the VM shows it: `[1, "a"]`, each item as its type
/// writes one inside a list.
///
/// # Safety
///
/// `builder` must be a live builder and `list` a live list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_write(builder: *mut Builder, list: *const List) {
    // SAFETY: the caller guarantees both
    unsafe {
        let desc = desc(list);
        builder::fors_write_bytes(builder, b"[".as_ptr(), 1);
        for index in 0..length(list) {
            if builder::fors_builder_full(builder) {
                return;
            }

            if index > 0 {
                builder::fors_write_bytes(builder, b", ".as_ptr(), 2);
            }
            (desc.write)(builder, slot(list, index));
        }
        builder::fors_write_bytes(builder, b"]".as_ptr(), 1);
    }
}

/// `xs >> slice(start..end)`: a new list of the items from `start` up to
/// `end` (not included), each retained; positions past the end are taken as
/// the end, and an end before the start gives an empty list.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, and
/// `start` must not be negative.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_slice(
    list: *const List,
    start: i64,
    end: i64,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller guarantees a live list
    unsafe {
        let total = length(list);
        let start = (start.max(0) as usize).min(total);
        let end = (end.max(0) as usize).clamp(start, total);
        let sliced = make(desc, end - start);
        if end > start {
            copy_nonoverlapping(
                slot(list, start),
                slot(sliced, 0),
                (end - start) * (*desc).size(),
            );
        }

        for index in 0..end - start {
            ((*desc).retain)(slot(sliced, index));
        }

        sliced
    }
}

/// `slice` on a list: the list (taken over) cut to the items from `start`
/// up to `end` (clamped as `fors_list_slice` clamps them). When nothing else
/// refers to it, it is cut in place: the items left out are released and
/// the rest moved to the front, so `rest >> slice(0..n - 1)` is O(1);
/// otherwise the items are copied and the reference taken over given up.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_slice_owned(
    list: *mut List,
    start: i64,
    end: i64,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller hands over a live list
    unsafe {
        if (*list).count != 1 || (*list).desc != desc {
            let sliced = fors_list_slice(list, start, end, desc);
            fors_list_release(list);
            return sliced;
        }

        let total = length(list);
        let start = (start.max(0) as usize).min(total);
        let end = (end.max(0) as usize).clamp(start, total);
        for index in (0..start).chain(end..total) {
            ((*desc).release)(slot(list, index));
        }

        if start > 0 {
            std::ptr::copy(
                slot(list, start),
                slot(list, 0),
                (end - start) * (*desc).size(),
            );
        }

        (*list).length = (end - start) as i64;
        list
    }
}

/// `xs >> push(x) => xs`: the list (taken over) with the item at `item`
/// added, which is retained. When nothing else refers to the list, it grows
/// in place; otherwise it is copied, and the reference taken over given up.
///
/// # Safety
///
/// `list` must point to a live list whose items `desc` describes, whose
/// reference the caller gives up, and `item` to a value of that type.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_push_owned(
    list: *mut List,
    item: *const u8,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller hands over the list's reference and guarantees the
    // item
    unsafe {
        if (*list).count != 1 || (*list).desc != desc {
            let pushed = fors_list_push(list, item, desc);
            fors_list_release(list);
            return pushed;
        }

        let grown = fors_list_append(list, item);
        ((*desc).retain)(slot(grown, length(grown) - 1));
        grown
    }
}

/// A new list holding `values`, each written as it is: for items held by
/// value (an int as an `i64`, a text as its pointer), whose references the
/// list takes over.
///
/// # Safety
///
/// `desc` must describe items held exactly as `T`.
pub(crate) unsafe fn from_values<T: Copy>(desc: *const Desc, values: &[T]) -> *mut List {
    let made = make(desc, values.len());
    // SAFETY: the list has room for the values, each of the item's size
    unsafe {
        for (index, &value) in values.iter().enumerate() {
            slot(made, index).cast::<T>().write_unaligned(value);
        }
    }
    made
}

/// A list's items as values of `T`.
///
/// # Safety
///
/// `list` must point to a live list whose items are held exactly as `T`.
pub(crate) unsafe fn values<'a, T>(list: *const List) -> &'a [T] {
    // SAFETY: the caller guarantees the items' layout; items start 8-byte
    // aligned after the header
    unsafe {
        let count = length(list);
        if count == 0 {
            return &[];
        }
        std::slice::from_raw_parts(slot(list, 0).cast::<T>(), count)
    }
}

/// A list for another task (`freeze` false): a new list with a copy of each
/// item; or the list made a constant (`freeze` true), its items too, given
/// back as it is. A constant (or null) is given back as it is either way.
///
/// # Safety
///
/// `list` must be null or point to a live list.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_list_share(list: *mut List, freeze: bool) -> *mut List {
    // SAFETY: the caller guarantees a live list (or null)
    unsafe {
        if list.is_null() || (*list).count == -1 {
            return list;
        }

        let desc = (*list).desc;
        let size = (*desc).size();
        let count = length(list);
        if freeze {
            (*list).count = -1;
            memory::freed();
            for index in 0..count {
                let item = slot(list, index);
                ((*desc).share)(item, item, true);
            }
            return list;
        }

        let copy = make(desc, count);
        for index in 0..count {
            ((*desc).share)(slot(copy, index), slot(list, index), false);
        }
        let _ = size;
        copy
    }
}

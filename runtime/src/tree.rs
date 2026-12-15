//! Maps and sets, and what the compiled code does with them.
//!
//! A map's entries (each a `(key, value)` tuple, the key first) and a set's
//! items are kept in key order in a [`Tree`]: a header (its reference
//! count, how many items it holds, its chunks and the [`Desc`] of its
//! items) and a directory of chunks, each a list of at most [`MAX`] items in
//! order, every item of a chunk before every item of the next. A find is a
//! binary search over the chunks' last items, then one inside a chunk; an
//! insert or a removal moves at most one chunk's items, and a chunk grown
//! past `MAX` is split in two, so changing a map is O(log n + MAX) rather
//! than O(n), as it is for a sorted list (Python's `sortedcontainers` keeps
//! its sorted lists this way).
//!
//! The count and the length sit where a list's do, so the compiled code
//! reads a map's or a set's length as it reads a list's. Keys are compared
//! through a function the compiler writes per key type (the key type's key
//! order), taking the address of an item, whose key starts it, and of a key.
//!
//! Functions ending in `_owned` take the tree over and change it in place
//! when nothing else refers to it (otherwise they change a copy and give the
//! reference taken over up), as the list functions of that name do; the
//! others only read their arguments.

use std::alloc::{Layout, alloc, dealloc, handle_alloc_error};
use std::ptr::copy_nonoverlapping;

use crate::builder::{self, Builder};
use crate::desc::Desc;
use crate::list::{self, List};
use crate::memory;

/// The most items a chunk holds before it is split in two.
pub const MAX: usize = 256;

/// A map's or a set's header.
#[repr(C)]
pub struct Tree {
    /// References to the tree (-1 for a constant).
    count: i64,
    /// How many items it holds, across its chunks.
    length: i64,
    /// Its chunks, in order, none of them empty.
    chunks: *mut Vec<*mut List>,
    /// What the items are.
    desc: *const Desc,
}

/// The order of an item (its key starts it) and a key: -1, 0 or 1.
type KeyCompare = unsafe extern "C" fn(*const u8, *const u8) -> i64;

/// A new empty tree of items described by `desc`, its count 1.
fn make(desc: *const Desc) -> *mut Tree {
    let layout = Layout::new::<Tree>();
    // SAFETY: the layout isn't zero-sized
    let block = unsafe { alloc(layout) }.cast::<Tree>();
    if block.is_null() {
        handle_alloc_error(layout);
    }

    // SAFETY: the block was just allocated for a tree
    unsafe {
        block.write(Tree {
            count: 1,
            length: 0,
            chunks: Box::into_raw(Box::new(Vec::new())),
            desc,
        });
    }

    memory::allocated();
    block
}

/// A tree's chunks.
///
/// # Safety
///
/// `tree` must point to a live tree, and the chunks not be in use elsewhere
/// while the result is.
unsafe fn chunks<'a>(tree: *const Tree) -> &'a mut Vec<*mut List> {
    // SAFETY: the caller guarantees a live tree
    unsafe { &mut *(*tree).chunks }
}

/// Each item's address, in order.
///
/// # Safety
///
/// `tree` must point to a live tree, unchanged while the items are read.
unsafe fn items(tree: *const Tree) -> impl Iterator<Item = *mut u8> {
    // SAFETY: the caller guarantees a live tree
    unsafe {
        chunks(tree)
            .iter()
            .flat_map(|&chunk| (0..list::length(chunk)).map(move |index| list::slot(chunk, index)))
    }
}

/// The address of the item at `index` in order, or null past the last,
/// for a debugger showing a map's or a set's items.
///
/// # Safety
///
/// `tree` must point to a live tree.
pub(crate) unsafe fn item_at(tree: *const Tree, index: usize) -> *const u8 {
    let mut index = index;
    // SAFETY: the caller guarantees a live tree
    for &chunk in unsafe { chunks(tree) }.iter() {
        // SAFETY: a tree's chunks are live lists
        let length = unsafe { list::length(chunk) };
        if index < length {
            // SAFETY: within the chunk
            return unsafe { list::slot(chunk, index) };
        }
        index -= length;
    }
    std::ptr::null()
}

/// Where `key` is, or would go: the chunk, the place in it, and whether an
/// item with that key is there. In an empty tree, chunk 0 at 0.
///
/// # Safety
///
/// `tree` must point to a live tree kept in `compare`'s order, and `key` to
/// a key `compare` takes.
unsafe fn locate(tree: *const Tree, key: *const u8, compare: KeyCompare) -> (usize, usize, bool) {
    // SAFETY: the caller guarantees the tree and the key
    unsafe {
        let all = chunks(tree);
        if all.is_empty() {
            return (0, 0, false);
        }

        // the first chunk whose last item isn't before the key, or the last
        // chunk when the key comes after every item
        let (mut low, mut high) = (0, all.len());
        while low < high {
            let middle = low + (high - low) / 2;
            let chunk = all[middle];
            if compare(list::slot(chunk, list::length(chunk) - 1), key) < 0 {
                low = middle + 1;
            } else {
                high = middle;
            }
        }

        let at = low.min(all.len() - 1);
        let found = list::fors_list_search(all[at], key, compare);
        if found >= 0 {
            (at, found as usize, true)
        } else {
            (at, (-found - 1) as usize, false)
        }
    }
}

/// The tree itself when nothing else refers to it; otherwise a copy (its
/// items retained), the reference taken over given up.
///
/// # Safety
///
/// `tree` must point to a live tree, whose reference the caller gives up.
unsafe fn unique(tree: *mut Tree) -> *mut Tree {
    // SAFETY: the caller hands over a live tree
    unsafe {
        if (*tree).count == 1 {
            return tree;
        }

        let copy = copied(tree);
        fors_tree_release(tree);
        copy
    }
}

/// A new tree with the same items, each retained.
///
/// # Safety
///
/// `tree` must point to a live tree.
unsafe fn copied(tree: *const Tree) -> *mut Tree {
    // SAFETY: the caller guarantees a live tree
    unsafe {
        let desc = (*tree).desc;
        let copy = make(desc);
        for &chunk in chunks(tree).iter() {
            chunks(copy).push(list::joined(&[chunk], desc, 0));
        }

        (*copy).length = (*tree).length;
        copy
    }
}

/// Puts the item at `item` (whose references the tree takes over) into
/// chunk `at` before its item `place`, splitting the chunk when it grows past
/// [`MAX`].
///
/// # Safety
///
/// `tree` must point to a live tree nothing else refers to, and `at` and
/// `place` be where the item belongs (as [`locate`] gives them).
unsafe fn insert(tree: *mut Tree, at: usize, place: usize, item: *const u8) {
    // SAFETY: the caller guarantees the tree and the place
    unsafe {
        let desc = (*tree).desc;
        let all = chunks(tree);
        if all.is_empty() {
            all.push(list::make(desc, 0));
        }

        all[at] = list::fors_list_insert_owned(all[at], place as i64, item, desc);
        (*tree).length += 1;
        let chunk = all[at];
        let size = list::length(chunk);
        if size > MAX {
            let half = size / 2;
            let second = list::make(desc, size - half);
            copy_nonoverlapping(
                list::slot(chunk, half),
                list::slot(second, 0),
                (size - half) * (*desc).size(),
            );
            (*chunk).length = half as i64;
            all.insert(at + 1, second);
        }
    }
}

/// A new empty map or set of items described by `desc`.
///
/// # Safety
///
/// `desc` must point to a descriptor that lives as long as the program.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_new(desc: *const Desc) -> *mut Tree {
    make(desc)
}

/// Takes another reference to a tree. Nothing for null or a constant.
///
/// # Safety
///
/// `tree` must be null or point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_retain(tree: *mut Tree) {
    // SAFETY: the caller guarantees a live tree
    unsafe {
        if tree.is_null() || (*tree).count == -1 {
            return;
        }

        (*tree).count += 1;
    }
}

/// Gives up a reference to a tree; the last one frees it, its chunks and
/// what its items hold. Nothing for null or a constant.
///
/// # Safety
///
/// `tree` must be null or point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_release(tree: *mut Tree) {
    // SAFETY: the caller guarantees a live tree; once the count reaches 0
    // nothing else refers to it
    unsafe {
        if tree.is_null() || (*tree).count == -1 {
            return;
        }

        (*tree).count -= 1;
        if (*tree).count > 0 {
            return;
        }

        let all = Box::from_raw((*tree).chunks);
        for &chunk in all.iter() {
            list::fors_list_release(chunk);
        }

        drop(all);
        dealloc(tree.cast::<u8>(), Layout::new::<Tree>());
    }

    memory::freed();
}

/// The address of the item whose key is `key`, or null when there is none.
/// The item stays the tree's.
///
/// # Safety
///
/// `tree` must point to a live tree kept in `compare`'s order, and `key` to
/// a key `compare` takes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_find(
    tree: *const Tree,
    key: *const u8,
    compare: KeyCompare,
) -> *mut u8 {
    // SAFETY: the caller guarantees the tree and the key
    unsafe {
        let (at, place, found) = locate(tree, key, compare);
        if found {
            list::slot(chunks(tree)[at], place)
        } else {
            std::ptr::null_mut()
        }
    }
}

/// `m >> set(k, v)` (with the entry `(k, v)` at `item`) and a set's `push`:
/// the tree (taken over) with the item put in its place. An item with the
/// same key already there is replaced when `replace` is true (a map), and
/// otherwise kept, the new one released (a set). The tree takes over the
/// item's references.
///
/// # Safety
///
/// `tree` must point to a live tree kept in `compare`'s order, whose
/// reference the caller gives up, and `item` to an item of its type, whose
/// key `compare` takes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_set_owned(
    tree: *mut Tree,
    item: *const u8,
    compare: KeyCompare,
    replace: bool,
) -> *mut Tree {
    // SAFETY: the caller hands over the tree and the item
    unsafe {
        let desc = (*tree).desc;
        let (at, place, found) = locate(tree, item, compare);
        if found && !replace {
            ((*desc).release)(item.cast_mut());
            return tree;
        }

        let tree = unique(tree);
        if found {
            let slot = list::slot(chunks(tree)[at], place);
            ((*desc).release)(slot);
            copy_nonoverlapping(item, slot, (*desc).size());
        } else {
            insert(tree, at, place, item);
        }

        tree
    }
}

/// `remove`: the tree (taken over) without the item whose key is `key`, or
/// as it is when there is none.
///
/// # Safety
///
/// As [`fors_tree_find`], and the caller gives up its reference to `tree`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_remove_owned(
    tree: *mut Tree,
    key: *const u8,
    compare: KeyCompare,
) -> *mut Tree {
    // SAFETY: the caller hands over the tree
    unsafe {
        let (at, place, found) = locate(tree, key, compare);
        if !found {
            return tree;
        }

        // a copy has the same chunks, so the place is the same in it
        let tree = unique(tree);
        let desc = (*tree).desc;
        let all = chunks(tree);
        all[at] = list::fors_list_remove_owned(all[at], place as i64, desc);
        (*tree).length -= 1;
        if list::length(all[at]) == 0 {
            list::fors_list_release(all.remove(at));
        }

        tree
    }
}

/// The address of the first item, or null for an empty tree.
///
/// # Safety
///
/// `tree` must point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_first(tree: *const Tree) -> *mut u8 {
    // SAFETY: the caller guarantees a live tree, whose chunks aren't empty
    unsafe {
        match chunks(tree).first() {
            Some(&chunk) => list::slot(chunk, 0),
            None => std::ptr::null_mut(),
        }
    }
}

/// The address of the last item, or null for an empty tree.
///
/// # Safety
///
/// `tree` must point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_last(tree: *const Tree) -> *mut u8 {
    // SAFETY: the caller guarantees a live tree, whose chunks aren't empty
    unsafe {
        match chunks(tree).last() {
            Some(&chunk) => list::slot(chunk, list::length(chunk) - 1),
            None => std::ptr::null_mut(),
        }
    }
}

/// The items as a new list, in order, each retained: a map's entries, a
/// set's items.
///
/// # Safety
///
/// `tree` must point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_to_list(tree: *const Tree) -> *mut List {
    // SAFETY: the caller guarantees a live tree
    unsafe {
        let parts: Vec<*const List> = chunks(tree)
            .iter()
            .map(|&chunk| chunk.cast_const())
            .collect();
        list::joined(&parts, (*tree).desc, 0)
    }
}

/// A tree of the list's items (taken over), which are in key order, each
/// key once: a map or a set made again from its items.
///
/// # Safety
///
/// `items` must point to a live list in key order, whose reference the
/// caller gives up.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_from_sorted_owned(items: *mut List) -> *mut Tree {
    // SAFETY: the caller hands over a live list
    unsafe {
        let desc = (*items).desc;
        // a list something else holds (or a constant) is copied, so its
        // items can be moved out
        let items = if (*items).count == 1 {
            items
        } else {
            let copy = list::joined(&[items], desc, 0);
            list::fors_list_release(items);
            copy
        };

        let tree = make(desc);
        let total = list::length(items);
        let size = (*desc).size();
        let mut start = 0;
        while start < total {
            let count = (total - start).min(MAX / 2);
            let chunk = list::make(desc, count);
            copy_nonoverlapping(list::slot(items, start), list::slot(chunk, 0), count * size);
            chunks(tree).push(chunk);
            start += count;
        }

        (*tree).length = total as i64;
        // the items moved, so the list goes without releasing them
        (*items).length = 0;
        list::fors_list_release(items);
        tree
    }
}

/// `Set(items)`: a tree of the list's items, each once, retained.
///
/// # Safety
///
/// `items` must point to a live list whose items `desc` describes, and
/// `compare` take their keys.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_from_list(
    items: *const List,
    desc: *const Desc,
    compare: KeyCompare,
) -> *mut Tree {
    // SAFETY: the caller guarantees the list
    unsafe {
        let tree = make(desc);
        for index in 0..list::length(items) {
            add_copy(tree, list::slot(items, index), compare);
        }

        tree
    }
}

/// Adds a retained copy of the item at `item` unless one with its key is
/// there.
///
/// # Safety
///
/// `tree` must point to a live tree nothing else refers to, and `item` to
/// an item of its type.
unsafe fn add_copy(tree: *mut Tree, item: *const u8, compare: KeyCompare) {
    // SAFETY: the caller guarantees the tree and the item
    unsafe {
        let (at, place, found) = locate(tree, item, compare);
        if found {
            return;
        }

        let desc = (*tree).desc;
        let mut copy = vec![0u8; (*desc).size()];
        copy_nonoverlapping(item, copy.as_mut_ptr(), copy.len());
        ((*desc).retain)(copy.as_mut_ptr());
        insert(tree, at, place, copy.as_ptr());
    }
}

/// `sets.union`: a new set of the items of both.
///
/// # Safety
///
/// `a` and `b` must point to live trees of one item type kept in
/// `compare`'s order.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_union(
    a: *const Tree,
    b: *const Tree,
    compare: KeyCompare,
) -> *mut Tree {
    // SAFETY: the caller guarantees both trees
    unsafe {
        let union = copied(a);
        for item in items(b) {
            add_copy(union, item, compare);
        }

        union
    }
}

/// `sets.intersection` (`keep` true) and `sets.difference` (false): a new
/// set of a's items that b has, or doesn't.
///
/// # Safety
///
/// As [`fors_tree_union`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_filter(
    a: *const Tree,
    b: *const Tree,
    compare: KeyCompare,
    keep: bool,
) -> *mut Tree {
    // SAFETY: the caller guarantees both trees
    unsafe {
        let kept = make((*a).desc);
        for item in items(a) {
            if !fors_tree_find(b, item, compare).is_null() == keep {
                add_copy(kept, item, compare);
            }
        }

        kept
    }
}

/// `sets.is_subset`: whether b has every item of a.
///
/// # Safety
///
/// As [`fors_tree_union`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_is_subset(
    a: *const Tree,
    b: *const Tree,
    compare: KeyCompare,
) -> bool {
    // SAFETY: the caller guarantees both trees
    unsafe { items(a).all(|item| !fors_tree_find(b, item, compare).is_null()) }
}

/// Whether two trees have equal items, in the same order.
///
/// # Safety
///
/// `a` and `b` must point to live trees of the same type of item.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_equal(a: *const Tree, b: *const Tree) -> bool {
    // SAFETY: the caller guarantees both trees
    unsafe {
        if (*a).length != (*b).length {
            return false;
        }

        let desc = &*(*a).desc;
        items(a).zip(items(b)).all(|(x, y)| (desc.equal)(x, y))
    }
}

/// The order of two trees, item by item, the one with fewer items first
/// when one starts the other: -1, 0 or 1, as for lists.
///
/// # Safety
///
/// As [`fors_tree_equal`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_compare(a: *const Tree, b: *const Tree) -> i64 {
    // SAFETY: the caller guarantees both trees
    unsafe {
        let desc = &*(*a).desc;
        for (x, y) in items(a).zip(items(b)) {
            let order = (desc.compare)(x, y);
            if order != 0 {
                return order;
            }
        }

        (*a).length.cmp(&(*b).length) as i64
    }
}

/// Writes the items as a list shows them: `[1, "a"]` (a set's `Set(…)` is
/// written around it by the compiled code).
///
/// # Safety
///
/// `builder` must be a live builder and `tree` a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_write(builder: *mut Builder, tree: *const Tree) {
    // SAFETY: the caller guarantees both
    unsafe {
        let desc = &*(*tree).desc;
        builder::fors_write_bytes(builder, b"[".as_ptr(), 1);
        for (index, item) in items(tree).enumerate() {
            if builder::fors_builder_full(builder) {
                return;
            }

            if index > 0 {
                builder::fors_write_bytes(builder, b", ".as_ptr(), 2);
            }
            (desc.write)(builder, item);
        }
        builder::fors_write_bytes(builder, b"]".as_ptr(), 1);
    }
}

/// With `freeze` false, a copy of the tree for another task, each item
/// shared; with `freeze` true, the tree made a constant in place, as lists
/// are (see the tasks module).
///
/// # Safety
///
/// `tree` must be null or point to a live tree.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_tree_share(tree: *mut Tree, freeze: bool) -> *mut Tree {
    // SAFETY: the caller guarantees a live tree (or null)
    unsafe {
        if tree.is_null() || (*tree).count == -1 {
            return tree;
        }

        if freeze {
            (*tree).count = -1;
            memory::freed();
            for &chunk in chunks(tree).iter() {
                list::fors_list_share(chunk, true);
            }
            return tree;
        }

        let copy = make((*tree).desc);
        for &chunk in chunks(tree).iter() {
            chunks(copy).push(list::fors_list_share(chunk, false));
        }

        (*copy).length = (*tree).length;
        copy
    }
}

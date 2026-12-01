//! Text, and what the compiled code does with it.
//!
//! A text is a pointer to one block of memory: a [`Text`] header (its
//! reference count and its length in bytes), followed right after by its
//! UTF-8 bytes. A literal is a constant of the same shape in the executable,
//! whose count is -1: it is never changed or freed. Any other text is made
//! here, with the count 1.
//!
//! Texts are reference counted: the compiled code calls
//! [`fors_text_retain`] for each reference it takes and
//! [`fors_text_release`] for each it gives up, and the last release frees
//! the text. The other functions here borrow their arguments, never keeping
//! or freeing them, and a text they return is new, with the count 1.

use std::alloc::Layout;
use std::mem::{align_of, size_of};
use std::ptr::copy_nonoverlapping;

use crate::memory;

/// A text's header; its UTF-8 bytes follow it in the same block.
#[repr(C)]
pub struct Text {
    /// References to the text, or -1 for a literal, which is never freed.
    count: i64,
    /// The length of the bytes after the header.
    length: i64,
}

/// Where a text's bytes start, counted from the header.
const HEADER: usize = size_of::<Text>();

/// The count of a literal, which retaining and releasing leave alone.
const LITERAL: i64 = -1;

/// The block of a text of `length` bytes: its header and bytes, rounded up
/// to a size class (see [`block_size`]).
///
/// # Panics
///
/// If the text would be larger than memory allows; with `panic = "abort"`
/// the process stops.
fn layout(length: usize) -> Layout {
    Layout::from_size_align(block_size(length), align_of::<Text>()).expect("a text fits in memory")
}

/// The size of the block holding a text of `length` bytes: the header and
/// the bytes, rounded up to 16 bytes up to 256 (the pool's sizes, see
/// `memory::allocate`), and above that to a quarter of the power of two
/// below it, so a block is at most a quarter larger than it needs to be.
/// A text's block size is always worked out from its length this way, so
/// a text whose length grows within its block's size class still fits the
/// block, which is what lets [`fors_text_append_owned`] add to a text in
/// place; and the classes grow geometrically, so appending a byte at a time
/// copies each byte a few times at most.
fn block_size(length: usize) -> usize {
    let size = HEADER.checked_add(length).expect("a text fits in memory");
    if size <= 256 {
        return size.div_ceil(16) * 16;
    }
    let step = (1usize << (usize::BITS - 1 - (size - 1).leading_zeros())) / 4;
    size.div_ceil(step) * step
}

/// The bytes of a text.
///
/// # Safety
///
/// `text` must point to a header followed by `length` bytes of UTF-8 in the
/// same block, which don't change while the slice is used: a literal from
/// the compiled code, or a text made by [`make`].
pub(crate) unsafe fn bytes<'a>(text: *const Text) -> &'a [u8] {
    // SAFETY: the caller guarantees the header and the bytes after it
    unsafe {
        let length = (*text).length as usize;
        std::slice::from_raw_parts(text.cast::<u8>().add(HEADER), length)
    }
}

/// A text the runtime shares rather than makes: a header and up to one byte,
/// in a static whose count is that of a literal, so retaining and releasing
/// leave it alone and it is never written to.
#[repr(C)]
struct Shared {
    header: Text,
    byte: [u8; 8],
}

/// `""`.
static EMPTY: Shared = Shared {
    header: Text {
        count: LITERAL,
        length: 0,
    },
    byte: [0; 8],
};

/// Each one-byte text, an ASCII character: `chars` and `split` make many,
/// which would otherwise each be a block of their own (the VM shares them
/// too).
static ASCII: [Shared; 128] = {
    let mut table = [const {
        Shared {
            header: Text {
                count: LITERAL,
                length: 1,
            },
            byte: [0; 8],
        }
    }; 128];
    let mut byte = 0;
    while byte < 128 {
        table[byte].byte[0] = byte as u8;
        byte += 1;
    }
    table
};

/// The shared text holding `content`, when there is one.
fn shared(content: &[u8]) -> Option<*mut Text> {
    let found = match content {
        [] => &EMPTY,
        [byte] if *byte < 128 => &ASCII[*byte as usize],
        _ => return None,
    };
    // never written through: its count is a literal's
    Some(std::ptr::from_ref(found).cast::<Text>().cast_mut())
}

/// A new text holding a copy of `content`, its count 1 (or a shared one for
/// `""` and an ASCII character, see [`Shared`]).
pub(crate) fn make(content: &[u8]) -> *mut Text {
    make_joined(&[content])
}

/// A new text with the count 1, holding a copy of each part, one after the
/// other. The parts are copied straight into the text's block, with nothing
/// in between.
///
/// # Panics
///
/// If the text would be larger than memory allows; with `panic = "abort"`
/// the process stops.
fn make_joined(parts: &[&[u8]]) -> *mut Text {
    let length = parts
        .iter()
        .try_fold(0usize, |total, part| total.checked_add(part.len()))
        .expect("a text fits in memory");
    if length <= 1 {
        let mut byte = [0u8; 1];
        for part in parts {
            byte[..part.len()].copy_from_slice(part);
        }
        if let Some(text) = shared(&byte[..length]) {
            return text;
        }
    }

    // a small text comes from the pool (see memory::allocate)
    let block = memory::allocate(layout(length).size(), false);
    let text = block.cast::<Text>();
    // SAFETY: the block was just allocated with room for the header and all
    // the parts' bytes, aligned for the header, and no part can overlap it
    unsafe {
        text.write(Text {
            count: 1,
            length: length as i64,
        });
        let mut at = block.add(HEADER);
        for part in parts {
            copy_nonoverlapping(part.as_ptr(), at, part.len());
            at = at.add(part.len());
        }
    }

    memory::allocated();
    text
}

/// Takes another reference to a text. Nothing for a literal or null.
///
/// # Safety
///
/// `text` must be null or point to a valid text (see [`bytes`]) that is
/// still alive.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_retain(text: *mut Text) {
    // SAFETY: the caller guarantees a live text, or null
    unsafe {
        if text.is_null() || (*text).count == LITERAL {
            return;
        }

        (*text).count += 1;
    }
}

/// Gives up a reference to a text, freeing it when it was the last.
/// Nothing for a literal or null.
///
/// # Safety
///
/// `text` must be null or point to a valid text (see [`bytes`]) that is
/// still alive, and the caller must hold the reference it gives up: after
/// this, it may not use the text again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_release(text: *mut Text) {
    // SAFETY: the caller guarantees a live text, or null, and a reference
    // to give up; the block was allocated by `make` with this layout
    unsafe {
        if text.is_null() || (*text).count == LITERAL {
            return;
        }

        (*text).count -= 1;
        if (*text).count == 0 {
            let length = (*text).length as usize;
            memory::release_block(text.cast::<u8>(), layout(length).size());
            memory::freed();
        }
    }
}

/// `a ++ b` with `a` taken over: `b`'s bytes added after `a`'s in `a`'s own
/// block when nothing else refers to `a` and its block's size class has
/// room (see [`block_size`]); otherwise a new text, `a`'s reference given
/// up. Bytes use the same block, so this serves `bytes ++ bytes` too.
///
/// # Safety
///
/// `a` and `b` must point to valid texts (see [`bytes`]), the caller giving
/// up its reference to `a`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_append_owned(a: *mut Text, b: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees both texts and hands `a` over
    unsafe {
        let length = (*a).length as usize;
        let extra = (*b).length as usize;
        if (*a).count == 1
            && !std::ptr::eq(a, b)
            && block_size(length + extra) == block_size(length)
        {
            let end = a.cast::<u8>().add(HEADER + length);
            copy_nonoverlapping(b.cast::<u8>().add(HEADER), end, extra);
            (*a).length = (length + extra) as i64;
            return a;
        }

        let joined = make_joined(&[bytes(a), bytes(b)]);
        fors_text_release(a);
        joined
    }
}

/// `a ++ b`: a new text of `a`'s bytes then `b`'s.
///
/// # Safety
///
/// `a` and `b` must point to valid texts (see [`bytes`]).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_concat(a: *const Text, b: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees two valid texts
    let (left, right) = unsafe { (bytes(a), bytes(b)) };
    make_joined(&[left, right])
}

/// `a == b`: whether the two texts hold the same bytes.
///
/// # Safety
///
/// `a` and `b` must point to valid texts (see [`bytes`]).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_equal(a: *const Text, b: *const Text) -> bool {
    // SAFETY: the caller guarantees two valid texts
    std::ptr::eq(a, b) || unsafe { bytes(a) == bytes(b) }
}

/// `length`: the text's characters, counted in code points as the VM's
/// `length` does, so `"👋"` is 1. Every byte of UTF-8 that doesn't continue
/// a character (`10xxxxxx`) starts one.
///
/// # Safety
///
/// `text` must point to a valid text (see [`bytes`]).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_length(text: *const Text) -> i64 {
    // SAFETY: the caller guarantees a valid text
    let content = unsafe { bytes(text) };
    content.iter().filter(|&&byte| byte & 0xC0 != 0x80).count() as i64
}

/// The order of two texts, by code point (UTF-8's byte order is the code
/// points' order, as the VM's `TextOrder` is): -1, 0 or 1.
///
/// # Safety
///
/// `a` and `b` must point to valid texts (see [`bytes`]).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_compare(a: *const Text, b: *const Text) -> i64 {
    // SAFETY: the caller guarantees two valid texts
    unsafe { bytes(a).cmp(bytes(b)) as i64 }
}

/// A text (or bytes) for another task (`freeze` false): a new block with
/// the same bytes; or the text made a constant (`freeze` true), given back
/// as it is. A constant (or null) is given back as it is either way.
///
/// # Safety
///
/// `text` must be null or point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_share(text: *mut Text, freeze: bool) -> *mut Text {
    // SAFETY: the caller guarantees a live text (or null)
    unsafe {
        if text.is_null() || (*text).count == LITERAL {
            return text;
        }

        if freeze {
            (*text).count = LITERAL;
            crate::memory::freed();
            return text;
        }

        make(bytes(text))
    }
}

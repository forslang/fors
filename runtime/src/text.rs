//! Text, and what the compiled code does with it.
//!
//! A text is a pointer to one block of memory: a [`Text`] header (its
//! reference count and its length in bytes), followed right after by its
//! UTF-8 bytes. A literal is a constant of the same shape in the executable,
//! whose count is -1: it is never changed or freed. Any other text is made
//! here, with the count 1.
//!
//! These functions borrow their arguments and never free them. Nothing is
//! freed yet: reference counting (`fors_retain`, `fors_release`) is the
//! experiment's next step, and the count is there for it.

use std::alloc::{Layout, alloc, handle_alloc_error};
use std::mem::{align_of, size_of};
use std::ptr::copy_nonoverlapping;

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

/// A new text holding a copy of `content`, its count 1.
///
/// # Panics
///
/// If the text would be larger than memory allows; with `panic = "abort"`
/// the process stops.
fn make(content: &[u8]) -> *mut Text {
    let layout = Layout::from_size_align(HEADER + content.len(), align_of::<Text>())
        .expect("a text fits in memory");
    // SAFETY: the layout is never zero-sized, since it holds the header
    let block = unsafe { alloc(layout) };
    if block.is_null() {
        handle_alloc_error(layout);
    }

    let text = block.cast::<Text>();
    // SAFETY: the block was just allocated with room for the header and the
    // bytes, aligned for the header, and `content` can't overlap it
    unsafe {
        text.write(Text {
            count: 1,
            length: content.len() as i64,
        });
        copy_nonoverlapping(content.as_ptr(), block.add(HEADER), content.len());
    }

    text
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
    let mut joined = Vec::with_capacity(left.len() + right.len());
    joined.extend_from_slice(left);
    joined.extend_from_slice(right);
    make(&joined)
}

/// An int as text, as `string` shows it: `-5`, `42`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_text_from_int(value: i64) -> *mut Text {
    make(value.to_string().as_bytes())
}

/// A bool as text: `true` or `false`.
#[unsafe(no_mangle)]
pub extern "C" fn fors_text_from_bool(value: bool) -> *mut Text {
    make(if value { b"true" } else { b"false" })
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

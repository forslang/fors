//! `std.js` on WebAssembly: text crossing between the program and the page.
//! Text goes over as bytes in a buffer the runtime keeps
//! ([`fors_js_buffer`]): the page writes into it and makes a text of it
//! ([`fors_js_text`]), since the runtime shares the blocks of short texts
//! and nothing may write into a text itself; the page reads a text the
//! program gives it from its block (its length at offset 8, its bytes at
//! 16) and releases it ([`fors_js_text_release`]).

use std::cell::RefCell;

use crate::text::{self, Text};

#[link(wasm_import_module = "fors")]
unsafe extern "C" {
    /// Calls the page's function named by the first bytes with the
    /// second, and gives the length of its answer, which it wrote into
    /// the buffer.
    fn js_call(name: *const u8, name_length: u32, text: *const u8, text_length: u32) -> u32;
}

thread_local! {
    static BUFFER: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

/// The buffer, with room for `length` bytes, for the page to write into.
#[unsafe(no_mangle)]
pub extern "C" fn fors_js_buffer(length: u32) -> *mut u8 {
    BUFFER.with(|buffer| {
        let mut buffer = buffer.borrow_mut();
        buffer.resize(length as usize, 0);
        buffer.as_mut_ptr()
    })
}

/// A new text of the buffer's first `length` bytes.
#[unsafe(no_mangle)]
pub extern "C" fn fors_js_text(length: u32) -> *mut Text {
    BUFFER.with(|buffer| text::make(&buffer.borrow()[..length as usize]))
}

/// Gives up the page's reference to a text the program gave it.
///
/// # Safety
///
/// `text` must be a live text whose reference the page holds.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_js_text_release(text: *mut Text) {
    // SAFETY: the caller guarantees a live text it holds a reference to
    unsafe { text::fors_text_release(text) }
}

/// `std.js.call`: the page's function, with the text; its answer as a new
/// text.
///
/// # Safety
///
/// Both must be live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_js_call(name: *const Text, content: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees live texts
    let (name, content) = unsafe { (text::bytes(name), text::bytes(content)) };
    // SAFETY: the loader reads the bytes during the call and writes its
    // answer into the buffer
    let length = unsafe {
        js_call(
            name.as_ptr(),
            name.len() as u32,
            content.as_ptr(),
            content.len() as u32,
        )
    };
    fors_js_text(length)
}

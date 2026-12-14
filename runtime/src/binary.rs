//! Bytes, for `std.binary` and the prelude's `bytes`, `get` and `slice`.
//! Bytes have text's block (a count, a length, then the bytes), so text's
//! retain, release, concat, equal and compare serve them too, and
//! `"hé" >> bytes` is the text's own block.

use crate::builder::{self, Builder};
use crate::desc::Desc;
use crate::list::{self, List};
use crate::text::{self, Text};

/// `bytes(items)`: a list of ints as bytes, or null with `bad` set to the
/// first that isn't from 0 to 255.
///
/// # Safety
///
/// `items` must point to a live list of ints; `bad` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_from_list(items: *const List, bad: *mut i64) -> *mut Text {
    // SAFETY: the caller guarantees a list of ints and a writable `bad`
    unsafe {
        let numbers = list::values::<i64>(items);
        let mut data = Vec::with_capacity(numbers.len());
        for &number in numbers {
            match u8::try_from(number) {
                Ok(byte) => data.push(byte),
                Err(_) => {
                    *bad = number;
                    return std::ptr::null_mut();
                }
            }
        }
        text::make(&data)
    }
}

/// `slice`: the bytes from `start` to `end`, both cut to the bytes, as new
/// bytes.
///
/// # Safety
///
/// `data` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_slice(data: *const Text, start: i64, end: i64) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let data = unsafe { text::bytes(data) };
    let start = usize::try_from(start).unwrap_or(0).min(data.len());
    let end = usize::try_from(end).unwrap_or(0).clamp(start, data.len());
    text::make(&data[start..end])
}

/// `binary.to_text`: the bytes as text, or null with `at` set to where they
/// stop being UTF-8.
///
/// # Safety
///
/// `data` must point to live bytes; `at` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_to_text(data: *const Text, at: *mut i64) -> *mut Text {
    // SAFETY: the caller guarantees live bytes and a writable `at`
    unsafe {
        let data = text::bytes(data);
        match std::str::from_utf8(data) {
            Ok(valid) => text::make(valid.as_bytes()),
            Err(error) => {
                *at = error.valid_up_to() as i64;
                std::ptr::null_mut()
            }
        }
    }
}

/// `binary.to_list`: the bytes as a list of ints.
///
/// # Safety
///
/// `data` must point to live bytes, and `desc` describe ints.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_to_list(data: *const Text, desc: *const Desc) -> *mut List {
    // SAFETY: the caller guarantees live bytes and an int's descriptor
    unsafe {
        let numbers: Vec<i64> = text::bytes(data).iter().map(|&b| i64::from(b)).collect();
        list::from_values(desc, &numbers)
    }
}

/// `binary.to_hex`: two lowercase hex digits a byte.
///
/// # Safety
///
/// `data` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_to_hex(data: *const Text) -> *mut Text {
    use std::fmt::Write;
    // SAFETY: the caller guarantees live bytes
    let data = unsafe { text::bytes(data) };
    let mut hex = String::with_capacity(data.len() * 2);
    for byte in data {
        let _ = write!(hex, "{byte:02x}");
    }
    text::make(hex.as_bytes())
}

/// `binary.from_hex`: the bytes hex names, two digits a byte, or null for
/// anything else.
///
/// # Safety
///
/// `hex` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_from_hex(hex: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let hex = unsafe { text::bytes(hex) };
    if hex.len() % 2 != 0 || !hex.iter().all(u8::is_ascii_hexdigit) {
        return std::ptr::null_mut();
    }
    let data: Vec<u8> = hex
        .chunks(2)
        .map(|pair| {
            let digits = std::str::from_utf8(pair).expect("hex digits are ASCII");
            u8::from_str_radix(digits, 16).expect("two hex digits")
        })
        .collect();
    text::make(&data)
}

/// `binary.index_of`: where `part` first starts, or -1.
///
/// # Safety
///
/// Both must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_index_of(data: *const Text, part: *const Text) -> i64 {
    // SAFETY: the caller guarantees live bytes
    let (data, part) = unsafe { (text::bytes(data), text::bytes(part)) };
    if part.is_empty() {
        return 0;
    }
    data.windows(part.len())
        .position(|window| window == part)
        .map_or(-1, |at| at as i64)
}

/// `binary.starts_with` (`end` false) and `binary.ends_with` (`end` true).
///
/// # Safety
///
/// Both must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_has_end(
    data: *const Text,
    part: *const Text,
    end: bool,
) -> bool {
    // SAFETY: the caller guarantees live bytes
    let (data, part) = unsafe { (text::bytes(data), text::bytes(part)) };
    if end {
        data.ends_with(part)
    } else {
        data.starts_with(part)
    }
}

/// Writes the bytes as they print, `bytes([104, 105])`.
///
/// # Safety
///
/// `builder` must be a live builder and `data` point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_byte_list(builder: *mut Builder, data: *const Text) {
    use std::io::Write;
    // SAFETY: the caller guarantees both
    unsafe {
        let limit = builder::limit(builder);
        let out = builder::bytes(builder);
        out.extend_from_slice(b"bytes([");
        for (index, byte) in text::bytes(data).iter().enumerate() {
            if out.len() > limit {
                return;
            }

            if index > 0 {
                out.extend_from_slice(b", ");
            }
            let _ = write!(out, "{byte}");
        }
        out.extend_from_slice(b"])");
    }
}

const STANDARD: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const URL: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

/// The bytes as base64: the standard alphabet with padding, or the URL one
/// (`url`) without.
fn encode(data: &[u8], url: bool) -> Vec<u8> {
    let alphabet = if url { URL } else { STANDARD };
    let mut out = Vec::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let bits = chunk
            .iter()
            .enumerate()
            .fold(0u32, |all, (i, &b)| all | u32::from(b) << (16 - 8 * i));
        let digits = chunk.len() + 1;
        for i in 0..4 {
            if i < digits {
                out.push(alphabet[(bits >> (18 - 6 * i) & 63) as usize]);
            } else if !url {
                out.push(b'=');
            }
        }
    }
    out
}

/// `binary.to_base64` (`url` false) and `binary.to_base64url` (true).
///
/// # Safety
///
/// `data` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_to_base64(data: *const Text, url: bool) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let data = unsafe { text::bytes(data) };
    text::make(&encode(data, url))
}

/// `binary.from_base64` and `binary.from_base64url`: the bytes the text
/// names, with or without padding, or null for anything else, a form
/// writing wouldn't give (bits left over after the last byte) included.
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_bytes_from_base64(text: *const Text, url: bool) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let text = unsafe { text::bytes(text) };
    let digits = text
        .iter()
        .rposition(|&c| c != b'=')
        .map_or(0, |last| last + 1);
    let unpadded = &text[..digits];
    let padding = text.len() - digits;
    if padding > 2 || (padding > 0 && text.len() % 4 != 0) || digits % 4 == 1 {
        return std::ptr::null_mut();
    }
    let alphabet = if url { URL } else { STANDARD };
    let mut data = Vec::with_capacity(digits / 4 * 3 + 2);
    let mut bits = 0u32;
    let mut count = 0;
    for &c in unpadded {
        let Some(value) = alphabet.iter().position(|&a| a == c) else {
            return std::ptr::null_mut();
        };
        bits = bits << 6 | value as u32;
        count += 6;
        if count >= 8 {
            count -= 8;
            data.push((bits >> count) as u8);
            bits &= (1 << count) - 1;
        }
    }
    // only the form writing gives: no bits left over after the last byte
    if bits != 0 {
        return std::ptr::null_mut();
    }
    text::make(&data)
}

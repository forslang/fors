//! Building text a piece at a time: how `print`, `string` and
//! interpolation turn values into text.
//!
//! The compiled code makes a builder with [`fors_builder_new`], writes each
//! piece (a constant, a text, a number, or a value through its type's write
//! function), and ends with [`fors_builder_finish`], which gives a new text
//! and keeps the builder for the next one. Values are written as the VM shows them: an int as
//! its digits, a float as the shortest text that reads back as it (`1.0`,
//! `1e21`), and a text inside a list or a struct in quotes, escaped.

use crate::text::{self, Text};
use std::cell::RefCell;

/// The bytes written so far, and how many are wanted: past that, what
/// writes a list, a set or a long text stops early, as a trace line shows
/// only a value's start.
pub struct Builder {
    bytes: Vec<u8>,
    limit: usize,
}

/// Builders finished and kept for the next one, their buffers' room with
/// them: a program builds a text for every interpolation, `string` and
/// `print`, and making a builder and growing its buffer each time costs
/// more than writing into one already there. A few are kept (an
/// interpolation can hold others while its parts are worked out), and none
/// with a buffer grown large.
const SPARES: usize = 16;
const KEPT_ROOM: usize = 64 * 1024;

thread_local! {
    static SPARE: RefCell<Vec<*mut Builder>> = const { RefCell::new(Vec::new()) };
}

/// A new, empty builder (one kept from before, when there is one).
#[unsafe(no_mangle)]
pub extern "C" fn fors_builder_new() -> *mut Builder {
    SPARE
        .with(|spare| spare.borrow_mut().pop())
        .unwrap_or_else(|| {
            Box::into_raw(Box::new(Builder {
                bytes: Vec::new(),
                limit: usize::MAX,
            }))
        })
}

/// A new builder for only the start of what is written: once it holds more
/// than `limit` bytes, lists, sets, bytes and quoted texts stop writing.
#[unsafe(no_mangle)]
pub extern "C" fn fors_builder_limited(limit: i64) -> *mut Builder {
    let builder = fors_builder_new();
    // SAFETY: just made, and the caller's alone
    unsafe { (*builder).limit = limit.max(0) as usize };
    builder
}

/// Whether the builder holds more than it was made for, so that what
/// writes a list or a map can stop.
///
/// # Safety
///
/// `builder` as in [`bytes`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_builder_full(builder: *const Builder) -> bool {
    // SAFETY: the caller guarantees a live builder
    unsafe { (*builder).bytes.len() > (*builder).limit }
}

/// The text written, as a new text with the count 1; the builder is kept
/// for the next one, or freed.
///
/// # Safety
///
/// `builder` must come from [`fors_builder_new`] and not be used again.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_builder_finish(builder: *mut Builder) -> *mut Text {
    // SAFETY: the caller hands over a builder made by fors_builder_new
    let made = text::make(unsafe { &(*builder).bytes });
    // SAFETY: the builder is the caller's no more
    unsafe {
        (*builder).bytes.clear();
        (*builder).limit = usize::MAX;
    }
    let kept = SPARE.with(|spare| {
        let mut spare = spare.borrow_mut();
        // SAFETY: as above
        let room = unsafe { (*builder).bytes.capacity() };
        if spare.len() < SPARES && room <= KEPT_ROOM {
            spare.push(builder);
            true
        } else {
            false
        }
    });
    if !kept {
        // SAFETY: made by Box::into_raw in fors_builder_new, used no more
        drop(unsafe { Box::from_raw(builder) });
    }

    made
}

/// The builder behind a pointer from the compiled code.
///
/// # Safety
///
/// `builder` must come from [`fors_builder_new`] and not be finished yet.
pub(crate) unsafe fn bytes<'a>(builder: *mut Builder) -> &'a mut Vec<u8> {
    // SAFETY: the caller guarantees a live builder
    unsafe { &mut (*builder).bytes }
}

/// How many bytes the builder was made for (see [`fors_builder_limited`]).
///
/// # Safety
///
/// `builder` as in [`bytes`].
pub(crate) unsafe fn limit(builder: *const Builder) -> usize {
    // SAFETY: the caller guarantees a live builder
    unsafe { (*builder).limit }
}

/// Writes `length` bytes of UTF-8 (a constant piece, such as `", "`).
///
/// # Safety
///
/// `builder` as in [`bytes`]; `start` must point to `length` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_bytes(builder: *mut Builder, start: *const u8, length: i64) {
    // SAFETY: the caller guarantees both
    unsafe {
        let piece = std::slice::from_raw_parts(start, length as usize);
        bytes(builder).extend_from_slice(piece);
    }
}

/// Writes a text as it is.
///
/// # Safety
///
/// `builder` as in [`bytes`]; `text` must be a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_text(builder: *mut Builder, text: *const Text) {
    // SAFETY: the caller guarantees both
    unsafe { bytes(builder).extend_from_slice(text::bytes(text)) }
}

/// Writes a text in quotes, escaped as the VM escapes it inside a list:
/// `\`, `"`, line breaks, tabs and `{`, so what is printed reads back as
/// code. The bytes escaped are plain ASCII, which never appears inside
/// another UTF-8 character.
///
/// # Safety
///
/// As [`fors_write_text`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_quoted(builder: *mut Builder, text: *const Text) {
    // SAFETY: the caller guarantees both
    unsafe { quote(text::bytes(text), bytes(builder), limit(builder)) }
}

/// Stops before a character once `out` holds more than `limit` bytes
/// (without the closing quote: the rest is cut anyway).
fn quote(text: &[u8], out: &mut Vec<u8>, limit: usize) {
    out.push(b'"');
    for &byte in text {
        // a character starts here (not a UTF-8 continuation byte)
        if byte & 0xC0 != 0x80 && out.len() > limit {
            return;
        }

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

/// Writes an int's digits.
///
/// # Safety
///
/// `builder` as in [`bytes`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_int(builder: *mut Builder, value: i64) {
    use std::io::Write;
    // SAFETY: the caller guarantees a live builder
    let out = unsafe { bytes(builder) };
    let _ = write!(out, "{value}");
}

/// Writes `true` or `false`.
///
/// # Safety
///
/// `builder` as in [`bytes`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_bool(builder: *mut Builder, value: bool) {
    // SAFETY: the caller guarantees a live builder
    let out = unsafe { bytes(builder) };
    out.extend_from_slice(if value { b"true" } else { b"false" });
}

/// Writes a float as the VM shows it.
///
/// # Safety
///
/// `builder` as in [`bytes`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_write_float(builder: *mut Builder, value: f64) {
    // SAFETY: the caller guarantees a live builder
    let out = unsafe { bytes(builder) };
    out.extend_from_slice(format_float(value).as_bytes());
}

/// A float as the VM's `Floats.Format` writes it: the shortest digits that
/// read back as the same number, with a point or an exponent always there
/// (`1.0`, `0.30000000000000004`), the exponent from 1e17 up and below
/// 1e-4 (`1e21`, `1.5e-7`), and `inf`, `-inf` and `nan`.
pub(crate) fn format_float(value: f64) -> String {
    if value.is_nan() {
        return "nan".into();
    }

    if value.is_infinite() {
        return if value > 0.0 { "inf" } else { "-inf" }.into();
    }

    // `{:e}` gives the shortest digits, `d.ddde±x`
    let scientific = format!("{value:e}");
    let (mantissa, exponent) = scientific.split_once('e').expect("{:e} has an exponent");
    let exponent: i32 = exponent.parse().expect("an exponent is a number");
    if !(-5 < exponent && exponent < 17) {
        return format!("{mantissa}e{exponent}");
    }

    let negative = mantissa.starts_with('-');
    let digits: String = mantissa.chars().filter(char::is_ascii_digit).collect();
    // the point goes after exponent + 1 digits
    let point = exponent + 1;
    let mut text = String::new();
    if negative {
        text.push('-');
    }

    if point <= 0 {
        text.push_str("0.");
        text.extend(std::iter::repeat_n('0', (-point) as usize));
        text.push_str(&digits);
    } else if point as usize >= digits.len() {
        text.push_str(&digits);
        text.extend(std::iter::repeat_n('0', point as usize - digits.len()));
        text.push_str(".0");
    } else {
        text.push_str(&digits[..point as usize]);
        text.push('.');
        text.push_str(&digits[point as usize..]);
    }

    text
}

#[cfg(test)]
mod tests {
    use super::format_float;

    #[test]
    fn floats_read_as_the_vm_writes_them() {
        let cases = [
            (1e14, "100000000000000.0"),
            (1e16, "10000000000000000.0"),
            (1e17, "1e17"),
            (1.5e21, "1.5e21"),
            (0.0001, "0.0001"),
            (1e-5, "1e-5"),
            (1.25e-5, "1.25e-5"),
            (0.000123, "0.000123"),
            (0.1 + 0.2, "0.30000000000000004"),
            (-0.0, "-0.0"),
            (100.0, "100.0"),
            (12345678901234567.0, "12345678901234568.0"),
            (1.7976931348623157e308, "1.7976931348623157e308"),
            (5e-324, "5e-324"),
            (-2.5, "-2.5"),
            (f64::NAN, "nan"),
            (f64::NEG_INFINITY, "-inf"),
        ];
        for (value, expected) in cases {
            assert_eq!(format_float(value), expected, "{value:e}");
        }
    }
}

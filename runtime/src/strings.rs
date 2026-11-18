//! What is done to text beyond joining and comparing it: the natives of
//! `std.strings`, and parsing numbers out of text. Like the text functions,
//! these borrow their arguments; a text or a list they return is new, with
//! the count 1. Positions and lengths count code points, as the VM's do.
//!
//! A list of texts or ints they return is described by the descriptor the
//! compiled code passes (`desc`), since the compiler writes the descriptors.
//! Errors (an empty separator, a text that isn't a number) are the compiled
//! code's to report: these functions only say that something failed.

use crate::desc::Desc;
use crate::list::{self, List};
use crate::text::{self, Text};

/// A text's bytes as UTF-8. Texts are always valid UTF-8, since every text
/// is made from Rust strings or source literals.
///
/// # Safety
///
/// `text` must point to a live text.
unsafe fn str_of<'a>(text: *const Text) -> &'a str {
    // SAFETY: the caller guarantees a live text, and texts are UTF-8
    unsafe { std::str::from_utf8_unchecked(text::bytes(text)) }
}

/// A list of new texts, one per piece.
fn texts<'a>(desc: *const Desc, pieces: impl Iterator<Item = &'a str>) -> *mut List {
    let made: Vec<*mut Text> = pieces.map(|piece| text::make(piece.as_bytes())).collect();
    // SAFETY: the descriptor is of texts, held as pointers
    unsafe { list::from_values(desc, &made) }
}

/// `chars`: a text per code point.
///
/// # Safety
///
/// `text` must point to a live text and `desc` describe texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_chars(text: *const Text, desc: *const Desc) -> *mut List {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    texts(
        desc,
        content
            .char_indices()
            .map(|(at, c)| &content[at..at + c.len_utf8()]),
    )
}

/// `lines`: the text split at `\n`, `\r\n` and a lone `\r`, without an
/// empty last line after a final line break; nothing for `""`.
///
/// # Safety
///
/// As [`fors_text_chars`].
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_lines(text: *const Text, desc: *const Desc) -> *mut List {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let mut lines = Vec::new();
    let mut start = 0;
    let bytes = content.as_bytes();
    let mut at = 0;
    while at < bytes.len() {
        match bytes[at] {
            b'\n' => {
                lines.push(&content[start..at]);
                start = at + 1;
            }
            b'\r' => {
                lines.push(&content[start..at]);
                if at + 1 < bytes.len() && bytes[at + 1] == b'\n' {
                    at += 1;
                }
                start = at + 1;
            }
            _ => {}
        }
        at += 1;
    }

    if start < bytes.len() {
        lines.push(&content[start..]);
    }

    texts(desc, lines.into_iter())
}

/// `split`: the text cut at every separator (which isn't empty), keeping
/// empty pieces.
///
/// # Safety
///
/// `text` and `separator` must point to live texts and `desc` describe
/// texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_split(
    text: *const Text,
    separator: *const Text,
    desc: *const Desc,
) -> *mut List {
    // SAFETY: the caller guarantees both texts
    let (content, separator) = unsafe { (str_of(text), str_of(separator)) };
    texts(desc, content.split(separator))
}

/// `words`' and `trim`'s whitespace: what .NET's `char.IsWhiteSpace` and
/// Unicode's White_Space agree on.
fn is_space(c: char) -> bool {
    c.is_whitespace()
}

/// `trim`, `trim_start` (which 1) and `trim_end` (which 2): the text
/// without whitespace at those ends.
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_trim(text: *const Text, which: i64) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let trimmed = match which {
        1 => content.trim_start_matches(is_space),
        2 => content.trim_end_matches(is_space),
        _ => content.trim_matches(is_space),
    };
    text::make(trimmed.as_bytes())
}

/// `starts_with` (which 0), `ends_with` (1) and `contains` (2), comparing
/// bytes, as the VM's ordinal comparison does.
///
/// # Safety
///
/// `text` and `part` must point to live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_has(text: *const Text, part: *const Text, which: i64) -> bool {
    // SAFETY: the caller guarantees both texts
    let (content, part) = unsafe { (str_of(text), str_of(part)) };
    match which {
        0 => content.starts_with(part),
        1 => content.ends_with(part),
        _ => content.contains(part),
    }
}

/// `join`: the texts of a list with the separator between them.
///
/// # Safety
///
/// `items` must point to a live list of texts and `separator` to a live
/// text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_join(items: *const List, separator: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a list of texts and a text
    unsafe {
        let separator = text::bytes(separator);
        let mut joined = Vec::new();
        for (index, &item) in list::values::<*const Text>(items).iter().enumerate() {
            if index > 0 {
                joined.extend_from_slice(separator);
            }
            joined.extend_from_slice(text::bytes(item));
        }
        text::make(&joined)
    }
}

/// `replace`: every `old` (which isn't empty) replaced by `new`; the text
/// itself, with another reference, when it holds no `old`.
///
/// # Safety
///
/// All three must point to live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_replace(
    text: *const Text,
    old: *const Text,
    new: *const Text,
) -> *mut Text {
    // SAFETY: the caller guarantees the texts
    let (content, old, new) = unsafe { (str_of(text), str_of(old), str_of(new)) };
    if !content.contains(old) {
        let same = text.cast_mut();
        // SAFETY: a live text, which the caller gets another reference to
        unsafe { text::fors_text_retain(same) };
        return same;
    }

    text::make(content.replace(old, new).as_bytes())
}

/// `upper` (which 0) and `lower` (1), a code point at a time and only
/// where it maps to one code point, as .NET's invariant culture does (so
/// `ß` stays).
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_case(text: *const Text, which: i64) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let changed: String = content
        .chars()
        .map(|c| {
            let mut mapped = if which == 0 {
                c.to_uppercase().collect::<Vec<_>>()
            } else {
                c.to_lowercase().collect::<Vec<_>>()
            };
            if mapped.len() == 1 {
                mapped.remove(0)
            } else {
                c
            }
        })
        .collect();
    text::make(changed.as_bytes())
}

/// `index_of`: where `part` first starts, in code points, or -1.
///
/// # Safety
///
/// `text` and `part` must point to live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_index_of(text: *const Text, part: *const Text) -> i64 {
    // SAFETY: the caller guarantees both texts
    let (content, part) = unsafe { (str_of(text), str_of(part)) };
    content
        .find(part)
        .map_or(-1, |at| content[..at].chars().count() as i64)
}

/// `count`: how many times `part` (which isn't empty) is in the text,
/// without overlaps.
///
/// # Safety
///
/// `text` and `part` must point to live texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_count(text: *const Text, part: *const Text) -> i64 {
    // SAFETY: the caller guarantees both texts
    let (content, part) = unsafe { (str_of(text), str_of(part)) };
    content.matches(part).count() as i64
}

/// `ints`: every run of the digits 0 to 9, negative when a `-` comes right
/// before it. A number past 64 bits stops it: `failed` is set to a new text
/// of that number, and an empty list given.
///
/// # Safety
///
/// `text` must point to a live text, `desc` describe ints and `failed` be
/// writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_ints(
    text: *const Text,
    desc: *const Desc,
    failed: *mut *mut Text,
) -> *mut List {
    // SAFETY: the caller guarantees a live text
    let bytes = unsafe { text::bytes(text) };
    let mut numbers: Vec<i64> = Vec::new();
    let mut at = 0;
    while at < bytes.len() {
        if !bytes[at].is_ascii_digit() {
            at += 1;
            continue;
        }

        let start = at;
        while at < bytes.len() && bytes[at].is_ascii_digit() {
            at += 1;
        }

        let negative = start > 0 && bytes[start - 1] == b'-';
        let digits = std::str::from_utf8(&bytes[start..at]).expect("digits are ASCII");
        let written = if negative {
            format!("-{digits}")
        } else {
            digits.to_owned()
        };
        match written.parse::<i64>() {
            Ok(number) => numbers.push(number),
            Err(_) => {
                // SAFETY: the caller guarantees a writable pointer
                unsafe { *failed = text::make(written.as_bytes()) };
                // SAFETY: the descriptor is of ints
                return unsafe { list::from_values::<i64>(desc, &[]) };
            }
        }
    }

    // SAFETY: the descriptor is of ints, held as i64s
    unsafe { list::from_values(desc, &numbers) }
}

/// `is_digit` (which 0, ASCII digits only), `is_letter` (1) and `is_space`
/// (2): whether every character is one, false for `""`.
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_is(text: *const Text, which: i64) -> bool {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    !content.is_empty()
        && content.chars().all(|c| match which {
            0 => c.is_ascii_digit(),
            1 => c.is_alphabetic(),
            _ => is_space(c),
        })
}

/// `code`: the code point of a one-character text, or -1 for any other.
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_code(text: *const Text) -> i64 {
    // SAFETY: the caller guarantees a live text
    let mut chars = unsafe { str_of(text) }.chars();
    match (chars.next(), chars.next()) {
        (Some(c), None) => c as i64,
        _ => -1,
    }
}

/// `from_code`: the character with that code point, or null for a number
/// that isn't one.
#[unsafe(no_mangle)]
pub extern "C" fn fors_text_from_code(code: i64) -> *mut Text {
    u32::try_from(code)
        .ok()
        .and_then(char::from_u32)
        .map_or(std::ptr::null_mut(), |c| {
            text::make(c.encode_utf8(&mut [0; 4]).as_bytes())
        })
}

/// `slice` on text: the code points from `start` (not negative) up to
/// `end`, past the end taken as the end.
///
/// # Safety
///
/// `text` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_slice(text: *const Text, start: i64, end: i64) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let start = start.max(0) as usize;
    let end = end.max(0) as usize;
    let sliced: String = content
        .chars()
        .skip(start)
        .take(end.saturating_sub(start))
        .collect();
    text::make(sliced.as_bytes())
}

/// Parses an int as `int` does: an optional sign, then ASCII digits and
/// nothing else, fitting 64 bits. False when it isn't one.
///
/// # Safety
///
/// `text` must point to a live text and `number` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_parse_int(text: *const Text, number: *mut i64) -> bool {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let digits = content.strip_prefix(['+', '-']).unwrap_or(content);
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return false;
    }

    match content.strip_prefix('+').unwrap_or(content).parse::<i64>() {
        Ok(parsed) => {
            // SAFETY: the caller guarantees a writable number
            unsafe { *number = parsed };
            true
        }
        Err(_) => false,
    }
}

/// Parses a float as `float` does: an optional sign, then `inf`, `nan` or
/// digits with an optional fraction (digits after the point) and exponent.
/// False when it isn't one, or when its digits are too large for a float.
///
/// # Safety
///
/// `text` must point to a live text and `number` be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_text_parse_float(text: *const Text, number: *mut f64) -> bool {
    // SAFETY: the caller guarantees a live text
    let content = unsafe { str_of(text) };
    let unsigned = content.strip_prefix(['+', '-']).unwrap_or(content);
    let valid = unsigned == "inf" || unsigned == "nan" || {
        let bytes = unsigned.as_bytes();
        let mut at = 0;
        let digits = |at: &mut usize| {
            let start = *at;
            while *at < bytes.len() && bytes[*at].is_ascii_digit() {
                *at += 1;
            }
            *at > start
        };
        let mut ok = digits(&mut at);
        if ok && at < bytes.len() && bytes[at] == b'.' {
            at += 1;
            ok = digits(&mut at);
        }
        if ok && at < bytes.len() && (bytes[at] == b'e' || bytes[at] == b'E') {
            at += 1;
            if at < bytes.len() && (bytes[at] == b'+' || bytes[at] == b'-') {
                at += 1;
            }
            ok = digits(&mut at);
        }
        ok && at == bytes.len()
    };
    if !valid {
        return false;
    }

    match content.strip_prefix('+').unwrap_or(content).parse::<f64>() {
        // digits too large for a float are refused, as on the VM; only
        // the words inf and nan give those
        Ok(parsed) if !parsed.is_finite() && unsigned != "inf" && unsigned != "nan" => false,
        Ok(parsed) => {
            // SAFETY: the caller guarantees a writable number
            unsafe { *number = parsed };
            true
        }
        Err(_) => false,
    }
}

/// `std.floats.format`: the number with exactly `decimals` digits after the
/// point (0 to 100, which the compiled code checks), rounded from its exact
/// value with a tie going to the even digit, as .NET's "F" format does on
/// the VM; `inf`, `-inf` and `nan` as they print.
#[unsafe(no_mangle)]
pub extern "C" fn fors_float_format(value: f64, decimals: i64) -> *mut Text {
    let shown = if value.is_nan() {
        "nan".to_string()
    } else if value.is_infinite() {
        if value > 0.0 { "inf" } else { "-inf" }.to_string()
    } else {
        format!("{value:.0$}", decimals.clamp(0, 100) as usize)
    };
    text::make(shown.as_bytes())
}

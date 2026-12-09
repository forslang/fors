//! Cryptography, for `std.system`'s `crypto_` primitives, which `std.crypto`
//! is written over in Fors: SHA-256 and SHA-512, HMAC, PBKDF2 and the
//! system's random bytes from ring, and Argon2id from RustCrypto. `std.crypto`
//! checks every argument first, so these take what they are given as valid.
//! Each borrows its arguments and gives new bytes (text's block).

use ring::{digest, hmac, pbkdf2, rand::SecureRandom};
use std::num::NonZeroU32;

use crate::text::{self, Text};

/// `crypto_sha256`: the data's SHA-256 digest.
///
/// # Safety
///
/// `data` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_sha256(data: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let data = unsafe { text::bytes(data) };
    text::make(digest::digest(&digest::SHA256, data).as_ref())
}

/// `crypto_sha512`: the data's SHA-512 digest.
///
/// # Safety
///
/// `data` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_sha512(data: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let data = unsafe { text::bytes(data) };
    text::make(digest::digest(&digest::SHA512, data).as_ref())
}

/// `crypto_hmac_sha256` (`wide` false) and `crypto_hmac_sha512` (true): the
/// data signed with the key.
///
/// # Safety
///
/// `data` and `key` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_hmac(
    data: *const Text,
    key: *const Text,
    wide: bool,
) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let (data, key) = unsafe { (text::bytes(data), text::bytes(key)) };
    let algorithm = if wide {
        hmac::HMAC_SHA512
    } else {
        hmac::HMAC_SHA256
    };
    let key = hmac::Key::new(algorithm, key);
    text::make(hmac::sign(&key, data).as_ref())
}

/// `crypto_random_bytes`: `count` bytes from the operating system's secure
/// random source.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_crypto_random_bytes(count: i64) -> *mut Text {
    let mut data = vec![0u8; usize::try_from(count).unwrap_or(0)];
    ring::rand::SystemRandom::new()
        .fill(&mut data)
        .expect("the operating system gives random bytes");
    text::make(&data)
}

/// `crypto_equal`: whether the bytes are the same, taking as long wherever
/// they differ. Different lengths are never the same.
///
/// # Safety
///
/// `left` and `right` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_equal(left: *const Text, right: *const Text) -> bool {
    // SAFETY: the caller guarantees live bytes
    let (left, right) = unsafe { (text::bytes(left), text::bytes(right)) };
    if left.len() != right.len() {
        return false;
    }
    let difference = left
        .iter()
        .zip(right)
        .fold(0u8, |all, (a, b)| all | (a ^ b));
    std::hint::black_box(difference) == 0
}

/// `crypto_pbkdf2_sha256`: `length` bytes from the password and salt over
/// `iterations` rounds.
///
/// # Safety
///
/// `password` and `salt` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_pbkdf2_sha256(
    password: *const Text,
    salt: *const Text,
    iterations: i64,
    length: i64,
) -> *mut Text {
    // SAFETY: the caller guarantees live bytes
    let (password, salt) = unsafe { (text::bytes(password), text::bytes(salt)) };
    let rounds = u32::try_from(iterations)
        .ok()
        .and_then(NonZeroU32::new)
        .expect("std.crypto checks the iterations");
    let mut out = vec![0u8; usize::try_from(length).unwrap_or(0)];
    pbkdf2::derive(pbkdf2::PBKDF2_HMAC_SHA256, rounds, salt, password, &mut out);
    text::make(&out)
}

/// `crypto_argon2id`: `length` bytes from the password and salt by Argon2id,
/// version 0x13, with `memory` KiB, `iterations` passes and `parallelism`
/// lanes.
///
/// # Safety
///
/// `password` and `salt` must point to live bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_argon2id(
    password: *const Text,
    salt: *const Text,
    memory: i64,
    iterations: i64,
    parallelism: i64,
    length: i64,
) -> *mut Text {
    use argon2::{Algorithm, Argon2, Params, Version};
    // SAFETY: the caller guarantees live bytes
    let (password, salt) = unsafe { (text::bytes(password), text::bytes(salt)) };
    let number = |n: i64| u32::try_from(n).expect("std.crypto checks Argon2's settings");
    let length = usize::try_from(length).expect("std.crypto checks the length");
    let params = Params::new(
        number(memory),
        number(iterations),
        number(parallelism),
        Some(length),
    )
    .expect("std.crypto checks Argon2's settings");
    let mut out = vec![0u8; length];
    Argon2::new(Algorithm::Argon2id, Version::V0x13, params)
        .hash_password_into(password, salt, &mut out)
        .expect("std.crypto checks Argon2's settings");
    text::make(&out)
}

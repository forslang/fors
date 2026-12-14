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

// Signatures: ES256 (ECDSA over P-256 with SHA-256, the signature as r and
// s side by side, as JWS writes it), EdDSA (Ed25519) and RS256 (RSA PKCS #1
// v1.5 with SHA-256, checking only). Keys are raw: an ES256 public key is
// its uncompressed point (0x04, x, y), its secret the scalar d; an Ed25519
// public key is its 32 bytes, its secret the 32-byte seed; an RSA public key
// is its modulus and exponent, big-endian.

/// The algorithm a name names.
#[derive(Clone, Copy, PartialEq)]
enum Algorithm {
    Es256,
    EdDsa,
    Rs256,
}

/// # Safety
///
/// `name` must point to a live text.
unsafe fn algorithm(name: *const Text) -> Option<Algorithm> {
    // SAFETY: the caller guarantees a live text
    match unsafe { text::bytes(name) } {
        b"ES256" => Some(Algorithm::Es256),
        b"EdDSA" => Some(Algorithm::EdDsa),
        b"RS256" => Some(Algorithm::Rs256),
        _ => None,
    }
}

/// `crypto_generate`: a new key pair, its secret then its public key in one
/// (32 and 65 bytes for ES256, 32 and 32 for EdDSA); empty for another
/// algorithm.
///
/// # Safety
///
/// `name` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_generate(name: *const Text) -> *mut Text {
    use ring::signature::{ECDSA_P256_SHA256_FIXED_SIGNING, EcdsaKeyPair, Ed25519KeyPair, KeyPair};
    let random = ring::rand::SystemRandom::new();
    // SAFETY: the caller guarantees a live text
    let pair = match unsafe { algorithm(name) } {
        Some(Algorithm::Es256) => {
            let pkcs8 = EcdsaKeyPair::generate_pkcs8(&ECDSA_P256_SHA256_FIXED_SIGNING, &random)
                .expect("a P-256 key can be made");
            let pair =
                EcdsaKeyPair::from_pkcs8(&ECDSA_P256_SHA256_FIXED_SIGNING, pkcs8.as_ref(), &random)
                    .expect("the key just made reads back");
            // ring's PKCS #8 holds the ECPrivateKey: version 1, then the
            // 32-byte scalar as an octet string
            let bytes = pkcs8.as_ref();
            let marker = [0x02, 0x01, 0x01, 0x04, 0x20];
            let at = bytes
                .windows(marker.len())
                .position(|w| w == marker)
                .expect("ring's PKCS #8 holds the scalar")
                + marker.len();
            [&bytes[at..at + 32], pair.public_key().as_ref()].concat()
        }
        Some(Algorithm::EdDsa) => {
            let mut seed = [0u8; 32];
            random
                .fill(&mut seed)
                .expect("the operating system gives random bytes");
            let pair = Ed25519KeyPair::from_seed_unchecked(&seed).expect("any 32 bytes are a seed");
            [&seed[..], pair.public_key().as_ref()].concat()
        }
        _ => Vec::new(),
    };
    text::make(&pair)
}

/// `crypto_sign`: the data's signature with the key pair; empty when the
/// key isn't one of the algorithm (or the algorithm can't sign here).
///
/// # Safety
///
/// Every argument must point to a live text or bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_sign(
    name: *const Text,
    secret: *const Text,
    public: *const Text,
    data: *const Text,
) -> *mut Text {
    use ring::signature::{ECDSA_P256_SHA256_FIXED_SIGNING, EcdsaKeyPair, Ed25519KeyPair};
    // SAFETY: the caller guarantees live texts
    let (secret, public, data) =
        unsafe { (text::bytes(secret), text::bytes(public), text::bytes(data)) };
    let random = ring::rand::SystemRandom::new();
    // SAFETY: the caller guarantees a live text
    let signature = match unsafe { algorithm(name) } {
        Some(Algorithm::Es256) => EcdsaKeyPair::from_private_key_and_public_key(
            &ECDSA_P256_SHA256_FIXED_SIGNING,
            secret,
            public,
            &random,
        )
        .ok()
        .and_then(|pair| pair.sign(&random, data).ok())
        .map(|signature| signature.as_ref().to_vec()),
        Some(Algorithm::EdDsa) => Ed25519KeyPair::from_seed_and_public_key(secret, public)
            .ok()
            .map(|pair| pair.sign(data).as_ref().to_vec()),
        _ => None,
    };
    text::make(&signature.unwrap_or_default())
}

/// `crypto_verify`: whether the signature is the data's, made with the
/// private half of the public key (`exponent` is RSA's; empty otherwise).
/// A key or signature that isn't one is false.
///
/// # Safety
///
/// Every argument must point to a live text or bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_crypto_verify(
    name: *const Text,
    key: *const Text,
    exponent: *const Text,
    data: *const Text,
    signature: *const Text,
) -> bool {
    use ring::signature::{
        ECDSA_P256_SHA256_FIXED, ED25519, RSA_PKCS1_2048_8192_SHA256, RsaPublicKeyComponents,
        UnparsedPublicKey,
    };
    // SAFETY: the caller guarantees live texts
    let (key, exponent, data, signature) = unsafe {
        (
            text::bytes(key),
            text::bytes(exponent),
            text::bytes(data),
            text::bytes(signature),
        )
    };
    // SAFETY: the caller guarantees a live text
    match unsafe { algorithm(name) } {
        Some(Algorithm::Es256) => UnparsedPublicKey::new(&ECDSA_P256_SHA256_FIXED, key)
            .verify(data, signature)
            .is_ok(),
        Some(Algorithm::EdDsa) => UnparsedPublicKey::new(&ED25519, key)
            .verify(data, signature)
            .is_ok(),
        Some(Algorithm::Rs256) => {
            let trimmed = |bytes: &[u8]| -> Vec<u8> {
                let start = bytes.iter().position(|&b| b != 0).unwrap_or(bytes.len());
                bytes[start..].to_vec()
            };
            RsaPublicKeyComponents {
                n: trimmed(key),
                e: trimmed(exponent),
            }
            .verify(&RSA_PKCS1_2048_8192_SHA256, data, signature)
            .is_ok()
        }
        None => false,
    }
}

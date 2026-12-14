---
title: "Hashing and passwords"
description: "std.crypto: digests, signatures with keys and key pairs, secure random bytes and password hashes; std.binary's hex and base64."
---

`std.crypto` holds what programs need to keep data safe: digests, signatures
made with a key, secure random bytes and password hashes. Its functions work on
bytes, so text goes through the prelude's `bytes` first, and `std.binary` writes
what comes out as hex or base64. It isn't available in a WebAssembly build.

## Digests

`sha256` and `sha512` give a digest of any bytes, the same every time for the
same bytes:

```fors
use std.binary
use std.crypto

"abc" >> bytes >> crypto.sha256 >> binary.to_hex >> print
```

```text title="Output"
ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
```

A digest tells whether data changed, but anyone can make one. To show that data
came from someone holding a key, sign it.

## Signing with a key

`hmac_sha256(data, key)` (and `hmac_sha512`) signs data with a secret key. Whoever
holds the key signs the same data again and compares; anyone else can't make a
signature that matches. Compare signatures with `crypto.equal`, never `==`:
`==` stops at the first byte that differs, so how long it takes tells an
attacker how much of a forged signature was right, while `equal` takes as long
wherever the bytes differ.

```fors
use std.binary
use std.crypto

"a secret only the server knows" >> bytes -> key
"user=7" >> bytes -> message
message >> crypto.hmac_sha256(key) -> signature

fn genuine(message: bytes, signature: bytes, key: bytes): bool {
  message >> crypto.hmac_sha256(key) >> crypto.equal(signature)
}

genuine(message, signature, key) >> print
genuine("user=8" >> bytes, signature, key) >> print
```

```text title="Output"
true
false
```

## Signing with a key pair

An HMAC key signs and checks, so whoever checks a signature could also make
one. A key pair splits the two: the private half signs, and the public half,
which can be given to anyone, only checks. That's how a login service signs
tokens that other services check with its published keys.

`crypto.generate_key` makes a key pair for ES256 (ECDSA over P-256) or EdDSA
(Ed25519); `crypto.sign(data, keys)` signs with it and `crypto.verify(data,
signature, public)` checks:

```fors
use std.crypto

crypto.generate_key(crypto.ES256) -> keys
"user=7" >> bytes -> message
message >> crypto.sign(keys) -> signature

message >> crypto.verify(signature, keys.public) >> print
"user=8" >> bytes >> crypto.verify(signature, keys.public) >> print
```

```text title="Output"
true
false
```

RS256 (RSA) signatures can be checked, for keys other services publish, but not
made.

Keys travel as JWKs (RFC 7517), the JSON a JWKS endpoint lists.
`crypto.public_jwk(public)` writes one to publish, `crypto.private_jwk(keys)`
one to keep the key pair (somewhere only the program reads, never published),
and `crypto.public_from_jwk` and `crypto.pair_from_jwk` read them back,
refusing what they can't use with a reason. `crypto.thumbprint(public)` gives
a key's RFC 7638 thumbprint, a stable name that often serves as its `kid`:

```fors
use std.crypto
use std.json

crypto.generate_key(crypto.EdDSA) -> keys
keys.public >> crypto.public_jwk -> published
(published >> crypto.public_from_jwk == Ok(keys.public)) >> print
(keys >> crypto.private_jwk >> crypto.pair_from_jwk == Ok(keys)) >> print
published >> json.field("kty") >> print
```

```text title="Output"
true
true
Text("OKP")
```

## Random bytes

`random_bytes(count)` gives bytes from the operating system's secure random
source, for keys, salts and session ids. Written as base64url they fit in a URL or
a cookie:

```fors fragment
use std.binary
use std.crypto

32 >> crypto.random_bytes >> binary.to_base64url -> session_id
```

## Passwords

Never store a password as it was written. `hash_password` hashes it with
Argon2id and a random salt, giving text to store; `verify_password` checks a
password against it. The same password hashes differently each time, so two users
with one password don't share a hash.

```fors
use std.crypto

crypto.hash_password("correct horse") -> stored
crypto.verify_password("correct horse", stored) >> print
crypto.verify_password("wrong horse", stored) >> print
```

```text title="Output"
true
false
```

The stored text is written as other systems write it,
`$argon2id$v=19$m=19456,t=2,p=1$<salt>$<hash>`, so its settings travel with it.
`verify_password` also reads PBKDF2-SHA256 hashes as passlib
(`$pbkdf2-sha256$…`) and Django (`pbkdf2_sha256$…`) store them, for passwords
moved from another system. When a password has just been verified,
`needs_rehash` says whether its hash was made another way or with older
settings, and so should be made again and stored:

```fors fragment
if crypto.verify_password(given, user.password_hash) {
  if crypto.needs_rehash(user.password_hash) {
    crypto.hash_password(given) -> fresh
    # store `fresh` in place of the old hash
  }
}
```

The algorithms themselves are there too, for working with other formats:
`argon2id(password, salt, settings)` with a `crypto.Argon2` of the memory,
iterations, lanes and length (OWASP's recommendation by default), and
`pbkdf2(password, salt, iterations, length)` with HMAC-SHA256.

## Hex and base64

`std.binary` writes bytes as text and reads them back. Each `from_` function
gives a `Result`, an `Err` for text that isn't what it reads:

| Function | Gives |
|---|---|
| `to_hex`, `from_hex` | two lowercase hex digits a byte |
| `to_base64`, `from_base64` | base64 with `+`, `/` and padding |
| `to_base64url`, `from_base64url` | base64 with `-` and `_`, as URLs and JWTs use it, without padding |

The base64 readers take text with padding or without, but nothing else:

```fors
use std.binary

"hi" >> bytes >> binary.to_base64 >> print
"aGk" >> binary.from_base64 >> print
"aGk!" >> binary.from_base64 >> print
```

```text title="Output"
aGk=
Ok(bytes([104, 105]))
Err("\"aGk!\" isn't base64")
```

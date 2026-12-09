using System.Security.Cryptography;

namespace Fors.Runtime.Natives;

// std.system's cryptography, which std.crypto is written over in Fors: the
// digests, HMAC, the system's secure random bytes, a comparison taking the
// same time wherever bytes differ, and the two password hashes. std.crypto
// checks every argument first, so these take what they are given as valid.
internal static class Crypto
{
  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("crypto_sha256", 1, (_, arguments) => Value.Bytes(SHA256.HashData(arguments[0].AsBytes))),

    Native("crypto_sha512", 1, (_, arguments) => Value.Bytes(SHA512.HashData(arguments[0].AsBytes))),

    // The data first, then the key, as std.crypto takes them.
    Native("crypto_hmac_sha256", 2, (_, arguments) =>
      Value.Bytes(HMACSHA256.HashData(arguments[1].AsBytes, arguments[0].AsBytes))),

    Native("crypto_hmac_sha512", 2, (_, arguments) =>
      Value.Bytes(HMACSHA512.HashData(arguments[1].AsBytes, arguments[0].AsBytes))),

    Native("crypto_random_bytes", 1, (_, arguments) =>
      Value.Bytes(RandomNumberGenerator.GetBytes((int)arguments[0].AsInt))),

    Native("crypto_equal", 2, (_, arguments) =>
      Value.Bool(CryptographicOperations.FixedTimeEquals(arguments[0].AsBytes, arguments[1].AsBytes))),

    // password, salt, iterations, length
    Native("crypto_pbkdf2_sha256", 4, (_, arguments) => Value.Bytes(Rfc2898DeriveBytes.Pbkdf2(
      arguments[0].AsBytes, arguments[1].AsBytes, (int)arguments[2].AsInt, HashAlgorithmName.SHA256,
      (int)arguments[3].AsInt))),

    // password, salt, memory (KiB), iterations, parallelism, length; version 0x13
    Native("crypto_argon2id", 6, (_, arguments) => Value.Bytes(Argon2.Argon2id(arguments[0].AsBytes,
      arguments[1].AsBytes, (int)arguments[2].AsInt, (int)arguments[3].AsInt, (int)arguments[4].AsInt,
      (int)arguments[5].AsInt))),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Modules.System);
}

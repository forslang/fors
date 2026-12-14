using System.Numerics;
using System.Security.Cryptography;

namespace Fors.Runtime.Natives;

// std.system's signatures, which std.crypto is written over: ES256 (ECDSA
// over P-256 with SHA-256, r and s side by side as JWS writes them) and
// RS256 (RSA PKCS #1 v1.5 with SHA-256, checking only) through .NET, and
// EdDSA (Ed25519) by hand, since .NET has none. They answer as the native
// runtime's ring does (runtime/src/crypto.rs): the same key forms, an
// RSA modulus of 2048 to 8192 bits, and false or empty bytes for a key or
// signature that isn't one.
internal static class Signatures
{
  // A new key pair: its secret then its public key in one.
  public static byte[] Generate(string algorithm)
  {
    switch (algorithm)
    {
      case "ES256":
      {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: true);
        return [.. Padded(parameters.D!), 0x04, .. Padded(parameters.Q.X!), .. Padded(parameters.Q.Y!)];
      }
      case "EdDSA":
      {
        var seed = RandomNumberGenerator.GetBytes(32);
        return [.. seed, .. Ed25519.PublicKey(seed)];
      }
      default:
        return [];
    }
  }

  public static byte[] Sign(string algorithm, byte[] secret, byte[] publicKey, byte[] data)
  {
    switch (algorithm)
    {
      case "ES256":
      {
        if (secret.Length != 32 || !IsPoint(publicKey))
        {
          return [];
        }

        try
        {
          using var ecdsa = ECDsa.Create();
          ecdsa.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = secret });
          var derived = ecdsa.ExportParameters(includePrivateParameters: false).Q;
          // the public key must be the secret's, as ring requires
          if (!Padded(derived.X!).AsSpan().SequenceEqual(publicKey.AsSpan(1, 32))
              || !Padded(derived.Y!).AsSpan().SequenceEqual(publicKey.AsSpan(33, 32)))
          {
            return [];
          }

          return ecdsa.SignData(data, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
          return [];
        }
      }
      case "EdDSA":
        return secret.Length == 32 && publicKey.Length == 32
               && Ed25519.PublicKey(secret).AsSpan().SequenceEqual(publicKey)
          ? Ed25519.Sign(secret, publicKey, data)
          : [];
      default:
        return [];
    }
  }

  public static bool Verify(string algorithm, byte[] key, byte[] exponent, byte[] data, byte[] signature)
  {
    try
    {
      switch (algorithm)
      {
        case "ES256":
        {
          if (!IsPoint(key) || signature.Length != 64)
          {
            return false;
          }

          using var ecdsa = ECDsa.Create();
          ecdsa.ImportParameters(new ECParameters
          {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[1..33], Y = key[33..65] },
          });
          return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        case "EdDSA":
          return Ed25519.Verify(key, data, signature);
        case "RS256":
        {
          var modulus = Trimmed(key);
          var publicExponent = Trimmed(exponent);
          var bits = modulus.Length == 0 ? 0 : (modulus.Length - 1) * 8 + (32 - BitOperations.LeadingZeroCount((uint)modulus[0]));
          var e = new BigInteger(publicExponent, isUnsigned: true, isBigEndian: true);
          // ring's limits: a modulus of 2048 to 8192 bits, an odd exponent
          // from 3 below 2^33, a signature as long as the modulus
          if (bits is < 2048 or > 8192 || e < 3 || e >= BigInteger.One << 33 || e.IsEven
              || signature.Length != modulus.Length)
          {
            return false;
          }

          using var rsa = RSA.Create();
          rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = publicExponent });
          return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        default:
          return false;
      }
    }
    catch (CryptographicException)
    {
      return false;
    }
  }

  // An uncompressed P-256 point's form: 0x04, x, y.
  private static bool IsPoint(byte[] key) => key.Length == 65 && key[0] == 0x04;

  // A coordinate or scalar as 32 bytes, as .NET may give one shorter.
  private static byte[] Padded(byte[] value) =>
    value.Length >= 32 ? value[^32..] : [.. new byte[32 - value.Length], .. value];

  private static byte[] Trimmed(byte[] value)
  {
    var start = 0;
    while (start < value.Length && value[start] == 0)
    {
      start++;
    }

    return value[start..];
  }

  // Ed25519 (RFC 8032, section 5.1), over BigInteger: slow next to a native
  // one, but a signature is a few milliseconds. Verifying checks, as
  // BoringSSL (ring) does, that S is below L and that [S]B - [k]A encodes
  // to the signature's R.
  private static class Ed25519
  {
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;

    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");

    private static readonly BigInteger D = Mod(-121665 * Inverse(121666));

    private static readonly BigInteger SqrtMinusOne = BigInteger.ModPow(2, (P - 1) / 4, P);

    private static readonly (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) Base = BasePoint();

    private static BigInteger Mod(BigInteger value) => (value % P + P) % P;

    private static BigInteger Inverse(BigInteger value) => BigInteger.ModPow(Mod(value), P - 2, P);

    private static (BigInteger, BigInteger, BigInteger, BigInteger) BasePoint()
    {
      var y = Mod(4 * Inverse(5));
      var x = RecoverX(y, 0)!.Value;
      return (x, y, 1, Mod(x * y));
    }

    private static BigInteger? RecoverX(BigInteger y, int sign)
    {
      if (y >= P)
      {
        return null;
      }

      var x2 = Mod((y * y - 1) * Inverse(D * y * y + 1));
      if (x2.IsZero)
      {
        return sign == 0 ? BigInteger.Zero : null;
      }

      var x = BigInteger.ModPow(x2, (P + 3) / 8, P);
      if (Mod(x * x - x2) != 0)
      {
        x = Mod(x * SqrtMinusOne);
      }

      if (Mod(x * x - x2) != 0)
      {
        return null;
      }

      if ((int)(x & 1) != sign)
      {
        x = P - x;
      }

      return x;
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger) Add(
      (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) p, (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) q)
    {
      var a = Mod((p.Y - p.X) * (q.Y - q.X));
      var b = Mod((p.Y + p.X) * (q.Y + q.X));
      var c = Mod(2 * p.T * q.T * D);
      var d = Mod(2 * p.Z * q.Z);
      var e = b - a;
      var f = d - c;
      var g = d + c;
      var h = b + a;
      return (Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger) Multiply(BigInteger scalar,
      (BigInteger, BigInteger, BigInteger, BigInteger) point)
    {
      (BigInteger, BigInteger, BigInteger, BigInteger) result = (0, 1, 1, 0);
      while (scalar > 0)
      {
        if (!scalar.IsEven)
        {
          result = Add(result, point);
        }

        point = Add(point, point);
        scalar >>= 1;
      }

      return result;
    }

    private static byte[] Encode((BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) point)
    {
      var inverse = Inverse(point.Z);
      var x = Mod(point.X * inverse);
      var y = Mod(point.Y * inverse);
      var bytes = new byte[32];
      y.TryWriteBytes(bytes, out _, isUnsigned: true, isBigEndian: false);
      bytes[31] |= (byte)((int)(x & 1) << 7);
      return bytes;
    }

    private static (BigInteger, BigInteger, BigInteger, BigInteger)? Decode(ReadOnlySpan<byte> bytes)
    {
      if (bytes.Length != 32)
      {
        return null;
      }

      Span<byte> copy = stackalloc byte[32];
      bytes.CopyTo(copy);
      var sign = copy[31] >> 7;
      copy[31] &= 0x7F;
      var y = new BigInteger(copy, isUnsigned: true, isBigEndian: false);
      return RecoverX(y, sign) is { } x ? (x, y, 1, Mod(x * y)) : null;
    }

    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: false);

    private static (BigInteger Scalar, byte[] Prefix) Expand(byte[] seed)
    {
      var hash = SHA512.HashData(seed);
      var scalar = Number(hash.AsSpan(0, 32));
      scalar &= (BigInteger.One << 254) - 8;
      scalar |= BigInteger.One << 254;
      return (scalar, hash[32..]);
    }

    public static byte[] PublicKey(byte[] seed) => Encode(Multiply(Expand(seed).Scalar, Base));

    public static byte[] Sign(byte[] seed, byte[] publicKey, byte[] data)
    {
      var (scalar, prefix) = Expand(seed);
      var r = Number(SHA512.HashData([.. prefix, .. data])) % L;
      var encodedR = Encode(Multiply(r, Base));
      var k = Number(SHA512.HashData([.. encodedR, .. publicKey, .. data])) % L;
      var s = (r + k * scalar) % L;
      var signature = new byte[64];
      encodedR.CopyTo(signature, 0);
      s.TryWriteBytes(signature.AsSpan(32), out _, isUnsigned: true, isBigEndian: false);
      return signature;
    }

    public static bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
      if (signature.Length != 64 || Decode(publicKey) is not { } a)
      {
        return false;
      }

      var s = Number(signature.AsSpan(32));
      if (s >= L)
      {
        return false;
      }

      var k = Number(SHA512.HashData([.. signature[..32], .. publicKey, .. data])) % L;
      var negated = (Mod(-a.Item1), a.Item2, a.Item3, Mod(-a.Item4));
      var r = Add(Multiply(s, Base), Multiply(k, negated));
      return Encode(r).AsSpan().SequenceEqual(signature.AsSpan(0, 32));
    }
  }
}

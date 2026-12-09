using System.Buffers.Binary;
using System.Numerics;

namespace Fors.Runtime.Natives;

// Argon2id, version 0x13, as RFC 9106 describes it (and the reference
// implementation computes it), with Blake2b from RFC 7693; .NET has neither.
// Written plainly, for correctness: the native runtime uses RustCrypto's.
internal static class Argon2
{
  private const int SyncPoints = 4;
  private const int BlockWords = 128;
  private const int Argon2idType = 2;
  private const int Version = 0x13;

  public static byte[] Argon2id(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int memory, int iterations,
    int lanes, int length)
  {
    // H0, over the settings as given and the password and salt
    var input = new List<byte>();
    foreach (var number in new[] { lanes, length, memory, iterations, Version, Argon2idType })
    {
      AddInt(input, number);
    }

    AddInt(input, password.Length);
    input.AddRange(password.ToArray());
    AddInt(input, salt.Length);
    input.AddRange(salt.ToArray());
    AddInt(input, 0); // no secret
    AddInt(input, 0); // no associated data
    var h0 = Blake2b(input.ToArray(), 64);

    var blocks = Math.Max(memory, 2 * SyncPoints * lanes);
    var segment = blocks / (lanes * SyncPoints);
    var laneLength = segment * SyncPoints;
    blocks = laneLength * lanes;
    var memoryBlocks = new ulong[blocks][];

    var seed = new byte[72];
    h0.CopyTo(seed, 0);
    for (var lane = 0; lane < lanes; lane++)
    {
      for (var i = 0; i < 2; i++)
      {
        BinaryPrimitives.WriteUInt32LittleEndian(seed.AsSpan(64), (uint)i);
        BinaryPrimitives.WriteUInt32LittleEndian(seed.AsSpan(68), (uint)lane);
        memoryBlocks[lane * laneLength + i] = ToWords(LongHash(seed, 1024));
      }
    }

    for (var pass = 0; pass < iterations; pass++)
    {
      for (var slice = 0; slice < SyncPoints; slice++)
      {
        for (var lane = 0; lane < lanes; lane++)
        {
          FillSegment(memoryBlocks, pass, lane, slice, lanes, segment, laneLength, blocks, iterations);
        }
      }
    }

    var final = (ulong[])memoryBlocks[laneLength - 1].Clone();
    for (var lane = 1; lane < lanes; lane++)
    {
      var last = memoryBlocks[lane * laneLength + laneLength - 1];
      for (var w = 0; w < BlockWords; w++)
      {
        final[w] ^= last[w];
      }
    }

    return LongHash(ToBytes(final), length);
  }

  private static void FillSegment(ulong[][] memory, int pass, int lane, int slice, int lanes, int segment,
    int laneLength, int blocks, int iterations)
  {
    var independent = pass == 0 && slice < SyncPoints / 2;
    var addresses = new ulong[BlockWords];
    var addressInput = new ulong[BlockWords];
    var zero = new ulong[BlockWords];
    if (independent)
    {
      addressInput[0] = (ulong)pass;
      addressInput[1] = (ulong)lane;
      addressInput[2] = (ulong)slice;
      addressInput[3] = (ulong)blocks;
      addressInput[4] = (ulong)iterations;
      addressInput[5] = Argon2idType;
    }

    var start = 0;
    if (pass == 0 && slice == 0)
    {
      start = 2;
      if (independent)
      {
        NextAddresses(addresses, addressInput, zero);
      }
    }

    var current = lane * laneLength + slice * segment + start;
    var previous = current % laneLength == 0 ? current + laneLength - 1 : current - 1;
    for (var i = start; i < segment; i++, current++, previous++)
    {
      if (current % laneLength == 1)
      {
        previous = current - 1;
      }

      ulong random;
      if (independent)
      {
        if (i % BlockWords == 0)
        {
          NextAddresses(addresses, addressInput, zero);
        }

        random = addresses[i % BlockWords];
      }
      else
      {
        random = memory[previous][0];
      }

      var referenceLane = pass == 0 && slice == 0 ? lane : (int)((random >> 32) % (ulong)lanes);
      var referenceIndex = IndexAlpha(pass, slice, i, segment, laneLength, random & 0xFFFFFFFF, referenceLane == lane);
      var reference = memory[laneLength * referenceLane + referenceIndex];
      var withXor = pass != 0 ? memory[current] : null;
      memory[current] = FillBlock(memory[previous], reference, withXor);
    }
  }

  private static int IndexAlpha(int pass, int slice, int index, int segment, int laneLength, ulong random,
    bool sameLane)
  {
    long area;
    if (pass == 0)
    {
      area = slice == 0 ? index - 1
        : sameLane ? slice * segment + index - 1
        : slice * segment + (index == 0 ? -1 : 0);
    }
    else
    {
      area = sameLane ? laneLength - segment + index - 1 : laneLength - segment + (index == 0 ? -1 : 0);
    }

    var relative = random * random >> 32;
    relative = (ulong)area - 1 - ((ulong)area * relative >> 32);
    var startPosition = pass != 0 && slice != SyncPoints - 1 ? (slice + 1) * segment : 0;
    return (int)(((ulong)startPosition + relative) % (ulong)laneLength);
  }

  private static void NextAddresses(ulong[] addresses, ulong[] input, ulong[] zero)
  {
    input[6]++;
    var first = FillBlock(zero, input, null);
    var second = FillBlock(zero, first, null);
    second.CopyTo(addresses, 0);
  }

  // G: the compression of two blocks, XORed into the old block on later passes.
  private static ulong[] FillBlock(ulong[] previous, ulong[] reference, ulong[]? old)
  {
    var r = new ulong[BlockWords];
    for (var w = 0; w < BlockWords; w++)
    {
      r[w] = previous[w] ^ reference[w];
    }

    var keep = (ulong[])r.Clone();
    if (old is not null)
    {
      for (var w = 0; w < BlockWords; w++)
      {
        keep[w] ^= old[w];
      }
    }

    for (var i = 0; i < 8; i++)
    {
      Round(r, 16 * i, 16 * i + 1, 16 * i + 2, 16 * i + 3, 16 * i + 4, 16 * i + 5, 16 * i + 6, 16 * i + 7,
        16 * i + 8, 16 * i + 9, 16 * i + 10, 16 * i + 11, 16 * i + 12, 16 * i + 13, 16 * i + 14, 16 * i + 15);
    }

    for (var i = 0; i < 8; i++)
    {
      Round(r, 2 * i, 2 * i + 1, 2 * i + 16, 2 * i + 17, 2 * i + 32, 2 * i + 33, 2 * i + 48, 2 * i + 49,
        2 * i + 64, 2 * i + 65, 2 * i + 80, 2 * i + 81, 2 * i + 96, 2 * i + 97, 2 * i + 112, 2 * i + 113);
    }

    for (var w = 0; w < BlockWords; w++)
    {
      keep[w] ^= r[w];
    }

    return keep;
  }

  private static void Round(ulong[] v, params ReadOnlySpan<int> at)
  {
    Mix(v, at[0], at[4], at[8], at[12]);
    Mix(v, at[1], at[5], at[9], at[13]);
    Mix(v, at[2], at[6], at[10], at[14]);
    Mix(v, at[3], at[7], at[11], at[15]);
    Mix(v, at[0], at[5], at[10], at[15]);
    Mix(v, at[1], at[6], at[11], at[12]);
    Mix(v, at[2], at[7], at[8], at[13]);
    Mix(v, at[3], at[4], at[9], at[14]);
  }

  // Blake2b's G with BlaMka's multiplications.
  private static void Mix(ulong[] v, int a, int b, int c, int d)
  {
    v[a] = BlaMka(v[a], v[b]);
    v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
    v[c] = BlaMka(v[c], v[d]);
    v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
    v[a] = BlaMka(v[a], v[b]);
    v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
    v[c] = BlaMka(v[c], v[d]);
    v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
  }

  private static ulong BlaMka(ulong x, ulong y) => unchecked(x + y + 2 * (x & 0xFFFFFFFF) * (y & 0xFFFFFFFF));

  // H': Blake2b stretched to any length.
  private static byte[] LongHash(byte[] input, int length)
  {
    var prefixed = new byte[4 + input.Length];
    BinaryPrimitives.WriteUInt32LittleEndian(prefixed, (uint)length);
    input.CopyTo(prefixed, 4);
    if (length <= 64)
    {
      return Blake2b(prefixed, length);
    }

    var output = new byte[length];
    var v = Blake2b(prefixed, 64);
    var at = 0;
    while (length - at > 64)
    {
      v.AsSpan(0, 32).CopyTo(output.AsSpan(at));
      at += 32;
      if (length - at > 64)
      {
        v = Blake2b(v, 64);
      }
    }

    Blake2b(v, length - at).CopyTo(output, at);
    return output;
  }

  private static readonly ulong[] Iv =
  [
    0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
    0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179,
  ];

  private static readonly byte[][] Sigma =
  [
    [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
    [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
    [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
    [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
    [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
    [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
    [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
    [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
    [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
    [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
  ];

  // Blake2b without a key (RFC 7693), giving `length` bytes, 1 to 64.
  internal static byte[] Blake2b(ReadOnlySpan<byte> data, int length)
  {
    var h = (ulong[])Iv.Clone();
    h[0] ^= 0x01010000UL ^ (ulong)length;
    var block = new byte[128];
    var counter = (UInt128)0;
    var offset = 0;
    while (data.Length - offset > 128)
    {
      counter += 128;
      Compress(h, data.Slice(offset, 128), counter, last: false);
      offset += 128;
    }

    data[offset..].CopyTo(block);
    counter += (UInt128)(data.Length - offset);
    Compress(h, block, counter, last: true);
    var output = new byte[64];
    for (var i = 0; i < 8; i++)
    {
      BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(8 * i), h[i]);
    }

    return output[..length];
  }

  private static void Compress(ulong[] h, ReadOnlySpan<byte> block, UInt128 counter, bool last)
  {
    var m = new ulong[16];
    for (var i = 0; i < 16; i++)
    {
      m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * i)..]);
    }

    var v = new ulong[16];
    h.CopyTo(v, 0);
    Iv.CopyTo(v, 8);
    v[12] ^= (ulong)counter;
    v[13] ^= (ulong)(counter >> 64);
    if (last)
    {
      v[14] = ~v[14];
    }

    for (var round = 0; round < 12; round++)
    {
      var s = Sigma[round % 10];
      G(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
      G(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
      G(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
      G(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
      G(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
      G(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
      G(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
      G(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
    }

    for (var i = 0; i < 8; i++)
    {
      h[i] ^= v[i] ^ v[i + 8];
    }
  }

  private static void G(ulong[] v, int a, int b, int c, int d, ulong x, ulong y)
  {
    unchecked
    {
      v[a] = v[a] + v[b] + x;
      v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
      v[c] = v[c] + v[d];
      v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
      v[a] = v[a] + v[b] + y;
      v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
      v[c] = v[c] + v[d];
      v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
    }
  }

  private static void AddInt(List<byte> bytes, int number)
  {
    Span<byte> four = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)number);
    bytes.AddRange(four.ToArray());
  }

  private static ulong[] ToWords(byte[] bytes)
  {
    var words = new ulong[BlockWords];
    for (var w = 0; w < BlockWords; w++)
    {
      words[w] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8 * w));
    }

    return words;
  }

  private static byte[] ToBytes(ulong[] words)
  {
    var bytes = new byte[8 * words.Length];
    for (var w = 0; w < words.Length; w++)
    {
      BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8 * w), words[w]);
    }

    return bytes;
  }
}

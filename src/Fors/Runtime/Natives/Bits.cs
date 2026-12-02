using System.Numerics;

namespace Fors.Runtime.Natives;

// std.bits: an int's 64 bits in two's complement.
internal static class Bits
{
  private const string Module = Modules.Bits;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Binary("and", (a, b) => a & b),
    Binary("or", (a, b) => a | b),
    Binary("xor", (a, b) => a ^ b),
    Native("not", 1, (_, arguments) => Value.Int(~arguments[0].AsInt)),
    Shift("shift_left", (number, by) => number << by),
    Shift("shift_right", (number, by) => (long)((ulong)number >> by)),
    Shift("shift_right_signed", (number, by) => number >> by),
    Native("count_ones", 1, (_, arguments) => Value.Int(BitOperations.PopCount((ulong)arguments[0].AsInt))),
  ];

  private static NativeFunctionObject Binary(string name, Func<long, long, long> function) =>
    Native(name, 2, (_, arguments) => Value.Int(function(arguments[0].AsInt, arguments[1].AsInt)));

  // A shift by 0 to 63 places; C# would take any other count modulo 64,
  // and LLVM leaves it undefined, so it is an error instead.
  private static NativeFunctionObject Shift(string name, Func<long, int, long> function) =>
    Native(name, 2, (_, arguments) =>
    {
      var by = arguments[1].AsInt;
      return by is >= 0 and <= 63
        ? Value.Int(function(arguments[0].AsInt, (int)by))
        : throw new RuntimeError(ShiftError(by));
    });

  internal static string ShiftError(long by) => $"can't shift by {by} places (from 0 to 63)";

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}

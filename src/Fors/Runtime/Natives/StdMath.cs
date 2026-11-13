namespace Fors.Runtime.Natives;

// std.math's natives; the rest of the module is written in Fors.
internal static class StdMath
{
  private const string Module = Modules.Math;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("sum_range", 1, (_, arguments) =>
    {
      var range = arguments[0].AsRange;
      if (range.End <= range.Start)
      {
        return Value.Int(0);
      }

      // In 128 bits, so only a sum that doesn't fit an int is an overflow.
      var count = (Int128)range.End - range.Start;
      var sum = count * ((Int128)range.Start + range.End - 1) / 2;
      return Value.Int(checked((long)sum));
    }),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}

namespace Fors.Runtime.Natives;

internal static class StdMath
{
  private const string Module = Modules.Math;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("abs", 1, (_, arguments) => Value.Int(Math.Abs(arguments[0].AsInt))),

    Native("min", 2, (_, arguments) => Value.Int(Math.Min(arguments[0].AsInt, arguments[1].AsInt))),

    Native("max", 2, (_, arguments) => Value.Int(Math.Max(arguments[0].AsInt, arguments[1].AsInt))),

    Native("clamp", 3, (_, arguments) =>
    {
      var value = arguments[0].AsInt;
      var low = arguments[1].AsInt;
      var high = arguments[2].AsInt;
      if (low > high)
      {
        throw new RuntimeError($"low ({low}) is greater than high ({high})");
      }

      return Value.Int(Math.Clamp(value, low, high));
    })
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}

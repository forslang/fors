namespace Fors.Runtime.Natives;

internal static class StdMath
{
  private const string Module = Modules.Math;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("abs", 1, (_, arguments) => Value.Int(Math.Abs(arguments[0].AsInt))),
    Native("min", 2, (_, arguments) => Value.Int(Math.Min(arguments[0].AsInt, arguments[1].AsInt))),
    Native("max", 2, (_, arguments) => Value.Int(Math.Max(arguments[0].AsInt, arguments[1].AsInt)))
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}

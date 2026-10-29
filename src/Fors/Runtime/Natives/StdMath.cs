namespace Fors.Runtime.Natives;

internal static class StdMath
{
  private const string Module = Modules.Math;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("abs", 1, (_, arguments) => Value.Int(Math.Abs(arguments[0].AsInt)))
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}

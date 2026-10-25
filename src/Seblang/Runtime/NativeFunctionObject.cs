namespace Seblang.Runtime;

internal sealed class NativeFunctionObject(string name, int arity, NativeBody implementation)
{
  public string Name { get; } = name;

  public int Arity { get; } = arity;

  public NativeBody Implementation { get; } = implementation;
}

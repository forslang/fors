namespace Fors.Runtime;

internal sealed class NativeFunctionObject(string name, int arity, NativeBody implementation, string? module = null)
{
  public string Name { get; } = name;

  public int Arity { get; } = arity;

  public NativeBody Implementation { get; } = implementation;

  public string? Module { get; } = module;

  public string FullPath => Module is null ? Name : $"{Module}.{Name}";
}

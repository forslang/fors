using Seblang.Bytecode;

namespace Seblang.Runtime;

internal sealed class FunctionObject(string name, int arity, Chunk chunk)
{
  public string Name { get; } = name;

  public int Arity { get; } = arity;

  public Chunk Chunk { get; } = chunk;
}

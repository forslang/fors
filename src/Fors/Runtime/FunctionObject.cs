using Fors.Bytecode;

namespace Fors.Runtime;

internal sealed class FunctionObject(string name, int arity, Chunk chunk)
{
  public string Name { get; } = name;

  public int Arity { get; } = arity;

  public Chunk Chunk { get; } = chunk;

  // The values a lambda copied from around it when it was created, read with
  // GetCapture. Empty for a function in a chunk's constants: captures only
  // exist at runtime, so they are never written to a file.
  public IReadOnlyList<Value> Captures { get; private init; } = [];

  // The same function with its captured values: a new object, so two
  // lambdas created from one expression are two different functions.
  public FunctionObject WithCaptures(Value[] captures) => new(Name, Arity, Chunk) { Captures = captures };
}

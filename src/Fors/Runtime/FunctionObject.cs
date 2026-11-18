using Fors.Bytecode;

namespace Fors.Runtime;

internal sealed class FunctionObject
{
  public FunctionObject(string name, int arity, Chunk chunk)
  {
    Name = name;
    Arity = arity;
    Chunk = chunk;
    if (chunk.Debug is { Name: "" } debug)
    {
      debug.Name = name;
    }
  }

  public string Name { get; }

  public int Arity { get; }

  public Chunk Chunk { get; }

  // The values a lambda copied from around it when it was created, read with
  // GetCapture. Empty for a function in a chunk's constants: captures only
  // exist at runtime, so they are never written to a file.
  public IReadOnlyList<Value> Captures { get; private init; } = [];

  // The same function with its captured values: a new object, so two
  // lambdas created from one expression are two different functions.
  public FunctionObject WithCaptures(Value[] captures) => new(Name, Arity, Chunk) { Captures = captures };

  // Fills in a copied value left open when the function was made: a local
  // function made before another of its group, that it calls.
  public void SetCapture(int index, Value value)
  {
    if (Captures is not Value[] captures || (uint)index >= (uint)captures.Length)
    {
      throw new System.Diagnostics.UnreachableException($"capture {index} of {Captures.Count}");
    }

    captures[index] = value;
  }
}

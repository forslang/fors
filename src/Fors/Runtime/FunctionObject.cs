using Fors.Bytecode;

namespace Fors.Runtime;

internal sealed class FunctionObject
{
  public FunctionObject(string name, int arity, Chunk chunk) : this(name, new Code(chunk, arity))
  {
    if (chunk.Debug is { Name: "" } debug)
    {
      debug.Name = name;
    }
  }

  private FunctionObject(string name, Code code)
  {
    Name = name;
    _code = code;
  }

  // Its code, shared with the closures made from it, so a hot reload
  // reaches them too.
  private sealed class Code(Chunk chunk, int arity)
  {
    public Chunk Chunk = chunk;
    public int Arity = arity;
    public object? Origin;
    public IReadOnlyList<string> CaptureNames = [];
  }

  // What it was compiled from (a FunctionDeclaration or LambdaExpression),
  // and for a lambda the names of the values it copies, in order: for a
  // value worked out while compiling to be made again in the program.
  internal object? Origin
  {
    get => _code.Origin;
    set => _code.Origin = value;
  }

  internal IReadOnlyList<string> CaptureNames
  {
    get => _code.CaptureNames;
    set => _code.CaptureNames = value;
  }

  private readonly Code _code;

  public string Name { get; }

  public int Arity => _code.Arity;

  public Chunk Chunk => _code.Chunk;

  // Hot reload: the function, and every closure made from it, runs the
  // newer one's code from its next call on; calls running finish on the
  // old code. Only done while no Fors code runs.
  public void Replace(FunctionObject newer)
  {
    _code.Chunk = newer.Chunk;
    _code.Arity = newer.Arity;
  }

  // The values a lambda copied from around it when it was created, read with
  // GetCapture. Empty for a function in a chunk's constants: captures only
  // exist at runtime, so they are never written to a file.
  public IReadOnlyList<Value> Captures { get; private init; } = [];

  // The same function with its captured values: a new object, so two
  // lambdas created from one expression are two different functions.
  public FunctionObject WithCaptures(Value[] captures) => new(Name, _code) { Captures = captures };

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

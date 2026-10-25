using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

// Helpers for chunks built by hand. The VM puts the built-ins in the first
// global slots before running, so a chunk has to leave room for them: the
// slot after the built-ins is a scratch slot for printing, and a test's own
// globals start after that.
internal static class HandBuilt
{
  private static readonly Span Nowhere = new(new Position(0, 1, 1), new Position(1, 1, 2));

  private static readonly int PrintSlot = Builtins.Functions.ToList().FindIndex(f => f.Name == "print");

  private static readonly int ScratchSlot = Builtins.Functions.Count;

  // The first global slot a test may use for a variable of its own.
  public static readonly int FirstGlobal = Builtins.Functions.Count + 1;

  public static Chunk NewChunk(int globals = 0) => new() { GlobalCount = FirstGlobal + globals };

  // Prints the value on top of the stack as a statement. A call needs the
  // function below its argument, so the value is parked in the scratch slot
  // while print is pushed, then fetched back as the argument; the none that
  // print returns is popped.
  public static void PrintTop(Chunk chunk)
  {
    chunk.Add(OpCode.SetGlobal, Nowhere, ScratchSlot);
    chunk.Add(OpCode.GetGlobal, Nowhere, PrintSlot);
    chunk.Add(OpCode.GetGlobal, Nowhere, ScratchSlot);
    chunk.Add(OpCode.Call, Nowhere, 1);
    chunk.Add(OpCode.Pop, Nowhere);
  }

  // Prints a constant as a statement: print, the value, the call, and Pop.
  public static void PrintConstant(Chunk chunk, Value value)
  {
    chunk.Add(OpCode.GetGlobal, Nowhere, PrintSlot);
    chunk.Add(OpCode.Constant, Nowhere, chunk.AddConstant(value));
    chunk.Add(OpCode.Call, Nowhere, 1);
    chunk.Add(OpCode.Pop, Nowhere);
  }
}

using System.Diagnostics;
using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

// A local is a stack slot: GetLocal pushes a copy of it and SetLocal pops
// into it. The compiler doesn't emit them until blocks have locals, so
// these chunks are built by hand, as in VirtualMachinePopUnderTests.
public class VirtualMachineLocalTests
{
  private static Span At(int line, int column) =>
    new(new Position(column - 1, line, column), new Position(column, line, column + 1));

  private static (string Output, Diagnostic? Error) Run(Chunk chunk)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = new VirtualMachine(chunk, output).Run();
    return (output.ToString(), error);
  }

  private static void Constant(Chunk chunk, Value value) =>
    chunk.Add(OpCode.Constant, At(1, 1), chunk.AddConstant(value));

  private static void PrintStatement(Chunk chunk) => HandBuilt.PrintTop(chunk);

  [Fact]
  public void GetLocal_PushesTheSlotsValue()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(7));
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("7\n", null), Run(chunk));
  }

  // The slot keeps its value: reading it twice gives it twice.
  [Fact]
  public void GetLocal_PushesACopyAndLeavesTheSlot()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(4));
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    chunk.Add(OpCode.Multiply, At(1, 1));
    PrintStatement(chunk);
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("16\n4\n", null), Run(chunk));
  }

  // The slot is a position on the whole stack, not a count of locals: in
  // 10 + { 1 -> a, 2 -> b, b } the 10 is slot 0, so b is slot 2.
  [Fact]
  public void GetLocal_ReadsALocalAboveOtherValues()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(10));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.GetLocal, At(1, 1), 2);
    PrintStatement(chunk);
    chunk.Add(OpCode.GetLocal, At(1, 1), 1);
    PrintStatement(chunk);

    Assert.Equal(("2\n1\n", null), Run(chunk));
  }

  // { 0 -> mut a, 5 => a, a }: the 5 is popped into a's slot.
  [Fact]
  public void SetLocal_OverwritesTheSlot()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(0));
    Constant(chunk, Value.Int(5));
    chunk.Add(OpCode.SetLocal, At(1, 1), 0);
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("5\n", null), Run(chunk));
  }

  // After the SetLocal only the local is left, so the second Pop
  // underflows.
  [Fact]
  public void SetLocal_PopsTheValue()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(0));
    Constant(chunk, Value.Int(5));
    chunk.Add(OpCode.SetLocal, At(1, 1), 0);
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));

    Assert.Throws<UnreachableException>(() => Run(chunk));
  }

  // Value is a struct, so a copy pushed before the SetLocal keeps the old
  // value, as with globals.
  [Fact]
  public void CopyTakenBeforeASetLocal_KeepsTheOldValue()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.SetLocal, At(1, 1), 0);
    PrintStatement(chunk);
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("1\n2\n", null), Run(chunk));
  }

  // { 0 -> mut n, while n < 3 { n + 1 => n }, n } with n in slot 0: the
  // loop changes the local in place.
  [Fact]
  public void SetLocal_InALoop_CountsUp()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(0));
    var start = chunk.Count;
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.Less, At(1, 1));
    var exit = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Add, At(1, 1));
    chunk.Add(OpCode.SetLocal, At(1, 1), 0);
    chunk.Add(OpCode.Jump, At(1, 1), start);
    chunk.Patch(exit, chunk.Count);
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("3\n", null), Run(chunk));
  }

  // What the compiler will emit for 10 + { 1 -> a, 2 -> b, a + b } >> print:
  // the binds emit nothing (the values stay where they are), the block's
  // value goes on top, and PopUnder 2 drops a and b beneath it.
  [Fact]
  public void WholeBlockWithLocals_ByHand()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(10));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.GetLocal, At(1, 1), 1);
    chunk.Add(OpCode.GetLocal, At(1, 1), 2);
    chunk.Add(OpCode.Add, At(1, 1));
    chunk.Add(OpCode.PopUnder, At(1, 1), 2);
    chunk.Add(OpCode.Add, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("13\n", null), Run(chunk));
  }

  // A runtime error with a local's value points at the instruction that
  // fails, not at the GetLocal.
  [Fact]
  public void TypeErrorWithALocal_PointsAtTheOperation()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("a"));
    chunk.Add(OpCode.GetLocal, At(1, 1), 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Add, At(2, 3));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal(At(2, 3), error.Span);
  }
}

using System.Diagnostics;
using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

// The compiler doesn't emit PopUnder until blocks have locals, so these
// chunks are built by hand and run on the VM directly, as in
// VirtualMachineJumpTests.
public class VirtualMachinePopUnderTests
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

  // 10 + { 1 -> a, 2 -> b, a + b } just before the block ends: 10, a, b
  // and the block's value 3. PopUnder 2 leaves 10 and 3.
  [Fact]
  public void PopUnder_KeepsTheTopAndDropsTheValuesBeneathIt()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(10));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.PopUnder, At(1, 1), 2);
    chunk.Add(OpCode.Add, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("13\n", null), Run(chunk));
  }

  // Subtract shows the order: 5 - 3, not 3 - 5.
  [Fact]
  public void PopUnder_KeepsTheValuesBelowTheDroppedOnesInOrder()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(5));
    Constant(chunk, Value.Int(100));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.PopUnder, At(1, 1), 1);
    chunk.Add(OpCode.Subtract, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("2\n", null), Run(chunk));
  }

  [Fact]
  public void PopUnderZero_ChangesNothing()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.PopUnder, At(1, 1), 0);
    chunk.Add(OpCode.Subtract, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("-1\n", null), Run(chunk));
  }

  [Fact]
  public void PopUnder_KeepsAStringValue()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("a"));
    Constant(chunk, Value.String("b"));
    Constant(chunk, Value.String("c"));
    chunk.Add(OpCode.PopUnder, At(1, 1), 2);
    PrintStatement(chunk);

    Assert.Equal(("c\n", null), Run(chunk));
  }

  // After PopUnder 2 on three values exactly one is left, so the second Pop
  // underflows.
  [Fact]
  public void PopUnder_LeavesExactlyOneValueOfThem()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.PopUnder, At(1, 1), 2);
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));

    var exception = Assert.Throws<UnreachableException>(() => Run(chunk));

    Assert.Equal("stack underflow", exception.Message);
  }

  // Dropping more values than there are can only be a compiler bug.
  [Theory]
  [InlineData(0, 0)]
  [InlineData(1, 1)]
  [InlineData(2, 5)]
  public void PopUnderMoreThanTheStackHolds_IsAStackUnderflow(int values, int count)
  {
    var chunk = HandBuilt.NewChunk();
    for (var i = 0; i < values; i++)
    {
      Constant(chunk, Value.Int(i));
    }

    chunk.Add(OpCode.PopUnder, At(1, 1), count);

    var exception = Assert.Throws<UnreachableException>(() => Run(chunk));

    Assert.Equal("stack underflow", exception.Message);
  }

  // A loop that leaves three values and drops two each round, then pops the
  // last: 1000 rounds would overflow the 256 slots if PopUnder dropped too
  // few.
  [Fact]
  public void PopUnderInALoop_DoesNotGrowTheStack()
  {
    var chunk = HandBuilt.NewChunk(1);
    Constant(chunk, Value.Int(1000));
    chunk.Add(OpCode.SetGlobal, At(1, 1), HandBuilt.FirstGlobal);
    var start = chunk.Count;
    chunk.Add(OpCode.GetGlobal, At(1, 1), HandBuilt.FirstGlobal);
    Constant(chunk, Value.Int(0));
    chunk.Add(OpCode.Greater, At(1, 1));
    var exit = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.PopUnder, At(1, 1), 2);
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Add(OpCode.GetGlobal, At(1, 1), HandBuilt.FirstGlobal);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Subtract, At(1, 1));
    chunk.Add(OpCode.SetGlobal, At(1, 1), HandBuilt.FirstGlobal);
    chunk.Add(OpCode.Jump, At(1, 1), start);
    chunk.Patch(exit, chunk.Count);
    chunk.Add(OpCode.GetGlobal, At(1, 1), HandBuilt.FirstGlobal);
    PrintStatement(chunk);

    Assert.Equal(("0\n", null), Run(chunk));
  }
}

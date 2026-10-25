using System.Diagnostics;
using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

// MakeList by hand, as in VirtualMachinePopUnderTests: the compiler's use
// of it is covered by VirtualMachineTests.
public class VirtualMachineListTests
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

  // The last element is on top, so it is popped first; the list still
  // comes out in the order the elements were pushed.
  [Fact]
  public void MakeList_KeepsThePushOrder()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.MakeList, At(1, 1), 3);
    PrintStatement(chunk);

    Assert.Equal(("[1, 2, 3]\n", null), Run(chunk));
  }

  [Fact]
  public void MakeListZero_PushesAnEmptyList()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.MakeList, At(1, 1), 0);
    PrintStatement(chunk);

    Assert.Equal(("[]\n", null), Run(chunk));
  }

  // Only the top n values go into the list; the 10 below stays, so the
  // Concat afterwards sees it.
  [Fact]
  public void MakeList_TakesOnlyTheTopValues()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("a"));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.MakeList, At(1, 1), 2);
    chunk.Add(OpCode.Pop, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("a\n", null), Run(chunk));
  }

  [Fact]
  public void MakeList_CanCollectLists()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.MakeList, At(1, 1), 1);
    chunk.Add(OpCode.MakeList, At(1, 1), 0);
    chunk.Add(OpCode.MakeList, At(1, 1), 2);
    PrintStatement(chunk);

    Assert.Equal(("[[1], []]\n", null), Run(chunk));
  }

  [Fact]
  public void MakeListOfMoreThanTheStackHolds_IsAStackUnderflow()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.MakeList, At(1, 1), 2);

    var exception = Assert.Throws<UnreachableException>(() => Run(chunk));

    Assert.Equal("stack underflow", exception.Message);
  }

  [Fact]
  public void ConcatOfAListAndAnInt_PointsAtTheConcat()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.MakeList, At(1, 1), 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Concat, At(3, 4));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("expected list, found int", error.Message);
    Assert.Equal(At(3, 4), error.Span);
  }
}

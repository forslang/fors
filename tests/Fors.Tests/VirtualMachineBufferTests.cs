using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Tests;

// The opcodes a collecting for loop is built from, by hand, as in
// VirtualMachineListTests: NewBuffer, Append and FinishList build the result,
// Length and GetItem walk the list being iterated.
public class VirtualMachineBufferTests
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

  private static void AppendConstant(Chunk chunk, Value value, int slot)
  {
    Constant(chunk, value);
    chunk.Add(OpCode.Append, At(1, 1), slot);
  }

  private static void List(Chunk chunk, params int[] items)
  {
    foreach (var item in items)
    {
      Constant(chunk, Value.Int(item));
    }

    chunk.Add(OpCode.MakeList, At(1, 1), items.Length);
  }

  [Fact]
  public void EmptyBuffer_FinishesAsAnEmptyList()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[]\n", null), Run(chunk));
  }

  [Fact]
  public void Append_KeepsTheOrderOfTheAppends()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    AppendConstant(chunk, Value.Int(2), 0);
    AppendConstant(chunk, Value.Int(3), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[1, 2, 3]\n", null), Run(chunk));
  }

  // A round whose body is none adds nothing to the for's result.
  [Fact]
  public void Append_SkipsNone()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    AppendConstant(chunk, Value.None, 0);
    AppendConstant(chunk, Value.Int(2), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[1, 2]\n", null), Run(chunk));
  }

  [Fact]
  public void Append_OfOnlyNone_GivesAnEmptyList()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.None, 0);
    AppendConstant(chunk, Value.None, 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[]\n", null), Run(chunk));
  }

  [Fact]
  public void Append_CanCollectStringsAndLists()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.String("a"), 0);
    List(chunk, 1, 2);
    chunk.Add(OpCode.Append, At(1, 1), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[\"a\", [1, 2]]\n", null), Run(chunk));
  }

  // The buffer sits in a slot below the loop's other values, as in a for:
  // Append pops only the appended value and leaves the rest of the stack.
  [Fact]
  public void Append_ReachesABufferBelowOtherValues()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    Constant(chunk, Value.Int(10));
    AppendConstant(chunk, Value.Int(1), 0);
    PrintStatement(chunk);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("10\n[1]\n", null), Run(chunk));
  }

  [Fact]
  public void Append_UsesTheSlotNotTheTopOfTheStack()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("below"));
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 1);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);
    PrintStatement(chunk);

    Assert.Equal(("[1]\nbelow\n", null), Run(chunk));
  }

  // Nested for loops each have their own buffer.
  [Fact]
  public void TwoBuffers_AreIndependent()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    AppendConstant(chunk, Value.Int(2), 1);
    AppendConstant(chunk, Value.Int(3), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[2]\n[1, 3]\n", null), Run(chunk));
  }

  // FinishList leaves an ordinary list, which equals one made by MakeList.
  [Fact]
  public void FinishedList_EqualsAListLiteral()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    AppendConstant(chunk, Value.Int(2), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    List(chunk, 1, 2);
    chunk.Add(OpCode.Equal, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("true\n", null), Run(chunk));
  }

  [Fact]
  public void FinishedList_CanBeConcatenated()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    List(chunk, 2);
    chunk.Add(OpCode.Concat, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[1, 2]\n", null), Run(chunk));
  }

  [Theory]
  [InlineData(new int[0], "0")]
  [InlineData(new[] { 7 }, "1")]
  [InlineData(new[] { 1, 2, 3 }, "3")]
  public void Length_GivesTheNumberOfItems(int[] items, string expected)
  {
    var chunk = HandBuilt.NewChunk();
    List(chunk, items);
    chunk.Add(OpCode.Length, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(($"{expected}\n", null), Run(chunk));
  }

  [Fact]
  public void Length_OfAFinishedBuffer_CountsOnlyTheAppendedItems()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    AppendConstant(chunk, Value.None, 0);
    AppendConstant(chunk, Value.Int(2), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    chunk.Add(OpCode.Length, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("2\n", null), Run(chunk));
  }

  // The list is pushed first and the index on top, as GetLocal L, GetLocal I
  // will leave them in a for.
  [Theory]
  [InlineData(0, "10")]
  [InlineData(1, "20")]
  [InlineData(2, "30")]
  public void GetItem_TakesTheIndexFromTheTop(int index, string expected)
  {
    var chunk = HandBuilt.NewChunk();
    List(chunk, 10, 20, 30);
    Constant(chunk, Value.Int(index));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(($"{expected}\n", null), Run(chunk));
  }

  [Fact]
  public void GetItem_PopsBothOperands()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("below"));
    List(chunk, 10, 20);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);
    PrintStatement(chunk);

    Assert.Equal(("20\nbelow\n", null), Run(chunk));
  }

  [Fact]
  public void GetItem_OfANestedList_GivesTheInnerList()
  {
    var chunk = HandBuilt.NewChunk();
    List(chunk, 1);
    List(chunk, 2, 3);
    chunk.Add(OpCode.MakeList, At(1, 1), 2);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("[2, 3]\n", null), Run(chunk));
  }

  [Fact]
  public void LengthOfAnInt_PointsAtTheLength()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(5));
    chunk.Add(OpCode.Length, At(2, 3));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("expected list or range, found int", error.Message);
    Assert.Equal(At(2, 3), error.Span);
  }

  [Fact]
  public void LengthOfAString_IsAnError()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("abc"));
    chunk.Add(OpCode.Length, At(1, 1));

    Assert.Equal("expected list or range, found string", Run(chunk).Error?.Message);
  }

  [Fact]
  public void GetItemWithAStringIndex_PointsAtTheGetItem()
  {
    var chunk = HandBuilt.NewChunk();
    List(chunk, 1, 2);
    Constant(chunk, Value.String("0"));
    chunk.Add(OpCode.GetItem, At(4, 2));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal(At(4, 2), error.Span);
  }

  [Fact]
  public void GetItemOfAnInt_IsAnError()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(5));
    Constant(chunk, Value.Int(0));
    chunk.Add(OpCode.GetItem, At(1, 1));

    Assert.Equal("expected list or range, found int", Run(chunk).Error?.Message);
  }

  // A runtime error stops the program, but what was printed before stays.
  [Fact]
  public void ErrorAfterABufferIsFinished_KeepsTheEarlierOutput()
  {
    var chunk = HandBuilt.NewChunk();
    chunk.Add(OpCode.NewBuffer, At(1, 1));
    AppendConstant(chunk, Value.Int(1), 0);
    chunk.Add(OpCode.FinishList, At(1, 1));
    PrintStatement(chunk);
    Constant(chunk, Value.Int(5));
    chunk.Add(OpCode.Length, At(2, 1));

    var (output, error) = Run(chunk);

    Assert.Equal("[1]\n", output);
    Assert.Equal("expected list or range, found int", error?.Message);
  }

  private static void Range(Chunk chunk, long start, long end, bool inclusive = false)
  {
    Constant(chunk, Value.Int(start));
    Constant(chunk, Value.Int(end));
    chunk.Add(OpCode.MakeRange, At(1, 1), inclusive ? 1 : 0);
  }

  // The end is on top, so it is popped first; the range still has the
  // start that was pushed first.
  [Fact]
  public void MakeRange_TakesTheStartFromBelowTheEnd()
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, 1, 4);
    PrintStatement(chunk);

    Assert.Equal(("1..4\n", null), Run(chunk));
  }

  // An inclusive range is stored with an exclusive end.
  [Fact]
  public void InclusiveMakeRange_AddsOneToTheEnd()
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, 1, 3, inclusive: true);
    PrintStatement(chunk);

    Assert.Equal(("1..4\n", null), Run(chunk));
  }

  [Fact]
  public void InclusiveRangeToTheLargestInt_IsAnOverflowAtTheMakeRange()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.Int(long.MaxValue));
    chunk.Add(OpCode.MakeRange, At(3, 5), 1);

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("integer overflow", error.Message);
    Assert.Equal(At(3, 5), error.Span);
  }

  [Fact]
  public void ExclusiveRangeToTheLargestInt_IsFine()
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, 0, int.MaxValue);
    PrintStatement(chunk);

    Assert.Equal(($"0..{int.MaxValue}\n", null), Run(chunk));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void MakeRangeWithANonIntEnd_IsAnError(bool inclusive)
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.String("3"));
    chunk.Add(OpCode.MakeRange, At(1, 1), inclusive ? 1 : 0);

    Assert.Equal("expected int, found string", Run(chunk).Error?.Message);
  }

  [Fact]
  public void MakeRangeWithANonIntStart_IsAnError()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.Bool(true));
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.MakeRange, At(1, 1));

    Assert.Equal("expected int, found bool", Run(chunk).Error?.Message);
  }

  [Theory]
  [InlineData(1, 4, "3")]
  [InlineData(0, 0, "0")]
  [InlineData(-3, 2, "5")]
  [InlineData(5, 1, "0")]
  [InlineData(0, int.MaxValue, "2147483647")]
  public void LengthOfARange_IsHowManyNumbersItHolds(int start, int end, string expected)
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, start, end);
    chunk.Add(OpCode.Length, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(($"{expected}\n", null), Run(chunk));
  }

  // More numbers than an int can count is an error, not a wrapped (and so
  // possibly empty) length.
  [Fact]
  public void LengthOfAHugeRange_IsAnOverflowAtTheLength()
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, -9_000_000_000_000_000_000, 9_000_000_000_000_000_000);
    chunk.Add(OpCode.Length, At(2, 7));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("integer overflow", error.Message);
    Assert.Equal(At(2, 7), error.Span);
  }

  [Theory]
  [InlineData(0, "10")]
  [InlineData(1, "11")]
  [InlineData(4, "14")]
  public void GetItemOfARange_CountsFromItsStart(int index, string expected)
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, 10, 15);
    Constant(chunk, Value.Int(index));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(($"{expected}\n", null), Run(chunk));
  }

  [Fact]
  public void GetItemOfANegativeRange_GivesNegativeNumbers()
  {
    var chunk = HandBuilt.NewChunk();
    Range(chunk, -3, 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);

    Assert.Equal(("-2\n", null), Run(chunk));
  }

  [Fact]
  public void GetItemOfARange_PopsBothOperands()
  {
    var chunk = HandBuilt.NewChunk();
    Constant(chunk, Value.String("below"));
    Range(chunk, 0, 3);
    Constant(chunk, Value.Int(2));
    chunk.Add(OpCode.GetItem, At(1, 1));
    PrintStatement(chunk);
    PrintStatement(chunk);

    Assert.Equal(("2\nbelow\n", null), Run(chunk));
  }
}

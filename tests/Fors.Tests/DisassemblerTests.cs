using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Tests;

// Chunks are built by hand here, since there is no compiler yet. Lines are
// compared with trailing spaces trimmed, so the tests check the content and
// column layout rather than the padding after the last column.
public class DisassemblerTests
{
  private static Span At(int line, int column) =>
    new(new Position(column - 1, line, column), new Position(column, line, column + 1));

  private static string[] Lines(Chunk chunk) =>
    [.. Disassembler.Disassemble(chunk).Split('\n').SkipLast(1).Select(line => line.TrimEnd())];

  private static void AddConstant(Chunk chunk, Value value, Span span) =>
    chunk.Add(OpCode.Constant, span, chunk.AddConstant(value));

  [Fact]
  public void EmptyChunk_GivesEmptyText()
  {
    Assert.Equal("", Disassembler.Disassemble(new Chunk()));
  }

  [Fact]
  public void EachInstruction_IsOneLineEndingInANewline()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Add(OpCode.Pop, At(2, 1));

    var text = Disassembler.Disassemble(chunk);

    Assert.EndsWith("\n", text);
    Assert.Equal(2, text.Count(c => c == '\n'));
  }

  [Fact]
  public void Line_ShowsIndexPositionAndOpcode()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Negate, At(3, 12));

    Assert.Equal(["0000  3:12    Negate"], Lines(chunk));
  }

  [Fact]
  public void Constant_ShowsItsPoolIndexAndValue()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Int(5), At(1, 1));

    Assert.Equal(["0000  1:1     Constant        0    (5)"], Lines(chunk));
  }

  [Fact]
  public void InstructionWithoutOperand_ShowsNoOperand()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Add, At(1, 3));

    Assert.Equal(["0000  1:3     Add"], Lines(chunk));
  }

  // The instruction index and the constant's pool index are different
  // numbers: here the second constant is instruction 2 but pool entry 1.
  [Fact]
  public void Constant_UsesThePoolIndexNotTheInstructionIndex()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Int(1), At(1, 2));
    chunk.Add(OpCode.Negate, At(1, 1));
    AddConstant(chunk, Value.Int(2), At(1, 6));

    Assert.Equal("0002  1:6     Constant        1    (2)", Lines(chunk)[2]);
  }

  // The arithmetic the compiler produces for 1 + 2 * 3, followed by a Pop.
  [Fact]
  public void WholeExpression_ListsInstructionsInOrder()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Int(1), At(1, 1));
    AddConstant(chunk, Value.Int(2), At(1, 5));
    AddConstant(chunk, Value.Int(3), At(1, 9));
    chunk.Add(OpCode.Multiply, At(1, 5));
    chunk.Add(OpCode.Add, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));

    Assert.Equal(
      [
        "0000  1:1     Constant        0    (1)",
        "0001  1:5     Constant        1    (2)",
        "0002  1:9     Constant        2    (3)",
        "0003  1:5     Multiply",
        "0004  1:1     Add",
        "0005  1:1     Pop"
      ],
      Lines(chunk));
  }

  [Fact]
  public void IndexGrowsPastFourDigitsWithoutBreaking()
  {
    var chunk = new Chunk();
    for (var i = 0; i < 10001; i++)
    {
      chunk.Add(OpCode.Pop, At(1, 1));
    }

    Assert.StartsWith("10000 ", Lines(chunk)[10000]);
  }

  [Theory]
  [InlineData(true, "(true)")]
  [InlineData(false, "(false)")]
  public void BoolConstant_ShowsItsValue(bool value, string expected)
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Bool(value), At(1, 1));

    Assert.EndsWith(expected, Lines(chunk)[0]);
  }

  // Strings are quoted in the listing only, so the string "5" and the number
  // 5 look different; Value.ToString itself stays unquoted for print.
  [Theory]
  [InlineData("Fizz", "(\"Fizz\")")]
  [InlineData("", "(\"\")")]
  [InlineData("5", "(\"5\")")]
  [InlineData("a\nb", "(\"a\\nb\")")]
  [InlineData("say \"hi\"", "(\"say \\\"hi\\\"\")")]
  [InlineData("\t\r\\", "(\"\\t\\r\\\\\")")]
  public void StringConstant_IsQuoted(string text, string expected)
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.String(text), At(1, 1));

    Assert.EndsWith(expected, Lines(chunk)[0]);
  }

  // A line break in a string constant is escaped, so it can't split the
  // listing into an extra line.
  [Fact]
  public void StringConstantWithALineBreak_StaysOnOneLine()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.String("a\nb"), At(1, 1));
    AddConstant(chunk, Value.Int(1), At(2, 1));

    Assert.Equal(2, Lines(chunk).Length);
  }

  [Fact]
  public void StringAndNumber_LookDifferent()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.String("5"), At(1, 1));
    AddConstant(chunk, Value.Int(5), At(1, 5));

    var lines = Lines(chunk);

    Assert.EndsWith("(\"5\")", lines[0]);
    Assert.EndsWith("(5)", lines[1]);
  }

  [Theory]
  [InlineData(nameof(OpCode.SetGlobal))]
  [InlineData(nameof(OpCode.GetGlobal))]
  [InlineData(nameof(OpCode.SetLocal))]
  [InlineData(nameof(OpCode.GetLocal))]
  [InlineData(nameof(OpCode.Append))]
  public void SlotOperand_IsShownAsASlot(string op)
  {
    var chunk = new Chunk();
    chunk.Add(Enum.Parse<OpCode>(op), At(2, 1), 7);

    Assert.Equal([$"0000  2:1     {op,-16}slot 7"], Lines(chunk));
  }

  [Theory]
  [InlineData(nameof(OpCode.NewBuffer))]
  [InlineData(nameof(OpCode.FinishList))]
  [InlineData(nameof(OpCode.Length))]
  [InlineData(nameof(OpCode.GetItem))]
  public void BufferAndListOpcodes_WithoutAnOperand_ShowOnlyTheirName(string op)
  {
    var chunk = new Chunk();
    chunk.Add(Enum.Parse<OpCode>(op), At(1, 1));

    Assert.Equal([$"0000  1:1     {op}"], Lines(chunk));
  }

  // A count gets a word in front, so it can't be mistaken for a slot, and
  // isn't padded like a jump target.
  [Theory]
  [InlineData(2, "drop 2")]
  [InlineData(0, "drop 0")]
  [InlineData(12, "drop 12")]
  public void PopUnder_ShowsHowManyValuesItDrops(int count, string shown)
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.PopUnder, At(1, 1), count);

    Assert.Equal([$"0000  1:1     PopUnder        {shown}"], Lines(chunk));
  }

  [Theory]
  [InlineData(3, "size 3")]
  [InlineData(0, "size 0")]
  [InlineData(12, "size 12")]
  public void MakeList_ShowsItsSize(int count, string shown)
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.MakeList, At(1, 1), count);

    Assert.Equal([$"0000  1:1     MakeList        {shown}"], Lines(chunk));
  }

  [Theory]
  [InlineData(1, "inclusive")]
  [InlineData(0, "exclusive")]
  public void MakeRange_ShowsWhetherItIsInclusive(int operand, string shown)
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.MakeRange, At(1, 1), operand);

    Assert.Equal([$"0000  1:1     MakeRange       {shown}"], Lines(chunk));
  }

  [Fact]
  public void NoneConstant_ShowsNone()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.None, At(1, 1));

    Assert.EndsWith("(none)", Lines(chunk)[0]);
  }

  [Theory]
  [InlineData(nameof(OpCode.Jump))]
  [InlineData(nameof(OpCode.JumpIfFalse))]
  [InlineData(nameof(OpCode.ForNext))]
  public void Jump_ShowsItsTarget(string op)
  {
    var chunk = new Chunk();
    chunk.Add(Enum.Parse<OpCode>(op), At(1, 1), 7);

    Assert.Equal([$"0000  1:1     {op,-16}goto 0007"], Lines(chunk));
  }

  // The target is padded like the index column, so it can be matched
  // against the left edge of the listing.
  [Fact]
  public void JumpTarget_UsesTheSameFormatAsTheIndex()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, At(1, 1));
    chunk.Add(OpCode.Pop, At(2, 1));
    chunk.Add(OpCode.Pop, At(3, 1));
    chunk.Patch(jump, 2);

    var lines = Lines(chunk);

    Assert.EndsWith("goto 0002", lines[0]);
    Assert.StartsWith("0002 ", lines[2]);
  }

  // A jump to Count (the end of the program) points past the last line.
  [Fact]
  public void JumpToTheEnd_ShowsTheIndexAfterTheLastInstruction()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 5));
    chunk.Patch(jump, chunk.Count);

    Assert.EndsWith("goto 0002", Lines(chunk)[0]);
  }

  [Fact]
  public void JumpTarget_GrowsPastFourDigits()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Jump, At(1, 1), 12345);

    Assert.EndsWith("goto 12345", Lines(chunk)[0]);
  }

  // What the compiler will produce for if x { 1 } else { 2 }, with x in
  // global slot 0.
  [Fact]
  public void IfElse_ListsBothJumps()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.GetGlobal, At(1, 4));
    var toElse = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    AddConstant(chunk, Value.Int(1), At(1, 8));
    var toEnd = chunk.Add(OpCode.Jump, At(1, 1));
    chunk.Patch(toElse, chunk.Count);
    AddConstant(chunk, Value.Int(2), At(1, 19));
    chunk.Patch(toEnd, chunk.Count);

    Assert.Equal(
      [
        "0000  1:4     GetGlobal       slot 0",
        "0001  1:1     JumpIfFalse     goto 0004",
        "0002  1:8     Constant        0    (1)",
        "0003  1:1     Jump            goto 0005",
        "0004  1:19    Constant        1    (2)"
      ],
      Lines(chunk));
  }

  [Theory]
  [InlineData(0, "args 0")]
  [InlineData(1, "args 1")]
  [InlineData(3, "args 3")]
  public void Call_ShowsHowManyArgumentsItPasses(int count, string shown)
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Call, At(1, 1), count);

    Assert.Equal([$"0000  1:1     Call            {shown}"], Lines(chunk));
  }

  [Fact]
  public void Return_ShowsNoOperand()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Return, At(2, 5));

    Assert.Equal(["0000  2:5     Return"], Lines(chunk));
  }

  // Each function in the constant pool is listed after the chunk, under a
  // heading with its name, with its own instruction indices and constants.
  [Fact]
  public void FunctionConstant_IsListedAfterTheChunk()
  {
    var body = new Chunk();
    AddConstant(body, Value.Int(2), At(1, 10));
    body.Add(OpCode.Return, At(1, 8));
    var chunk = new Chunk();
    AddConstant(chunk, Value.Function(new FunctionObject("two", 0, body)), At(1, 1));
    chunk.Add(OpCode.SetGlobal, At(1, 1), 0);

    Assert.Equal(
      [
        "0000  1:1     Constant        0    (<fn two>)",
        "0001  1:1     SetGlobal       slot 0",
        "== two ==",
        "0000  1:10    Constant        0    (2)",
        "0001  1:8     Return"
      ],
      Lines(chunk));
  }

  [Fact]
  public void SeveralFunctions_AreListedInTheOrderOfTheirConstants()
  {
    var chunk = new Chunk();
    foreach (var name in new[] { "first", "second" })
    {
      var body = new Chunk();
      body.Add(OpCode.Return, At(1, 1));
      AddConstant(chunk, Value.Function(new FunctionObject(name, 0, body)), At(1, 1));
    }

    Assert.Equal(["== first ==", "== second =="], Lines(chunk).Where(line => line.StartsWith("==")));
  }

  // A function whose chunk holds a function lists that one too, after its
  // own instructions.
  [Fact]
  public void FunctionInsideAFunction_IsListedAfterItsOwnInstructions()
  {
    var inner = new Chunk();
    inner.Add(OpCode.Return, At(1, 1));
    var outer = new Chunk();
    AddConstant(outer, Value.Function(new FunctionObject("inner", 0, inner)), At(1, 1));
    outer.Add(OpCode.Return, At(1, 1));
    var chunk = new Chunk();
    AddConstant(chunk, Value.Function(new FunctionObject("outer", 0, outer)), At(1, 1));

    Assert.Equal(
      ["Constant", "== outer ==", "Constant", "Return", "== inner ==", "Return"],
      Lines(chunk).Select(line => line.StartsWith("==") ? line : line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2]));
  }

  // Every line ends in "\n", the heading too, so the listing looks the same
  // on every system.
  [Fact]
  public void FunctionHeading_EndsInANewlineLikeEveryLine()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Function(new FunctionObject("f", 0, new Chunk())), At(1, 1));

    Assert.DoesNotContain("\r", Disassembler.Disassemble(chunk));
  }

  [Fact]
  public void FunctionWithAnEmptyChunk_IsListedAsItsHeadingAlone()
  {
    var chunk = new Chunk();
    AddConstant(chunk, Value.Function(new FunctionObject("empty", 0, new Chunk())), At(1, 1));

    Assert.Equal(["0000  1:1     Constant        0    (<fn empty>)", "== empty =="], Lines(chunk));
  }
}

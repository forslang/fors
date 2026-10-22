using Seblang.Bytecode;
using Seblang.Compiling;

namespace Seblang.Tests;

// Each instruction is shown as its opcode, and a Constant also with the
// value it pushes, so the tests read like the stack machine runs:
// "Constant 1", "Constant 2", "Add", "Pop".
public class CompilerTests
{
  private static (Chunk Chunk, Diagnostic[] Diagnostics) CompileWithDiagnostics(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    var chunk = new Compiler(parsed.Program, diagnostics).Compile();
    return (chunk, [.. diagnostics]);
  }

  private static Chunk Compile(string source)
  {
    var (chunk, diagnostics) = CompileWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return chunk;
  }

  private static string[] Code(string source)
  {
    var chunk = Compile(source);
    return [.. chunk.Instructions.Select(i => Show(chunk, i))];
  }

  private static string Show(Chunk chunk, Instruction instruction)
  {
    if (instruction.Op != OpCode.Constant)
    {
      return instruction.Op.ToString();
    }

    var value = chunk.Constants[instruction.Operand];
    return value.IsString ? $"Constant \"{value}\"" : $"Constant {value}";
  }

  private static Diagnostic CompileError(string source) =>
    Assert.Single(CompileWithDiagnostics(source).Diagnostics);

  [Fact]
  public void EmptyProgram_GivesAnEmptyChunk()
  {
    Assert.Empty(Code(""));
  }

  [Theory]
  [InlineData("5", "Constant 5")]
  [InlineData("0", "Constant 0")]
  [InlineData("\"Fizz\"", "Constant \"Fizz\"")]
  [InlineData("\"\"", "Constant \"\"")]
  [InlineData("true", "Constant true")]
  [InlineData("false", "Constant false")]
  public void Literal_PushesItsValueAndTheStatementPopsIt(string source, string constant)
  {
    Assert.Equal([constant, "Pop"], Code(source));
  }

  [Fact]
  public void Literal_StoresItsValueInTheConstantPool()
  {
    var chunk = Compile("7");

    Assert.Equal(Runtime.Value.Int(7), Assert.Single(chunk.Constants));
    Assert.Equal(0, chunk.Instructions[0].Operand);
  }

  [Theory]
  [InlineData("-5", "Negate")]
  [InlineData("!true", "Not")]
  public void Unary_CompilesItsOperandFirst(string source, string op)
  {
    Assert.Equal(3, Code(source).Length);
    Assert.Equal(op, Code(source)[1]);
  }

  // Left before right: the VM pops the right operand first, so swapping
  // them would turn 10 - 4 into 4 - 10.
  [Theory]
  [InlineData("10 - 4", "Subtract")]
  [InlineData("10 / 4", "Divide")]
  [InlineData("10 % 4", "Remainder")]
  public void Binary_CompilesLeftThenRightThenTheOperator(string source, string op)
  {
    Assert.Equal(["Constant 10", "Constant 4", op, "Pop"], Code(source));
  }

  [Theory]
  [InlineData("1 + 2", "Add")]
  [InlineData("1 - 2", "Subtract")]
  [InlineData("1 * 2", "Multiply")]
  [InlineData("1 / 2", "Divide")]
  [InlineData("1 % 2", "Remainder")]
  [InlineData("1 ++ 2", "Concat")]
  [InlineData("1 == 2", "Equal")]
  [InlineData("1 != 2", "NotEqual")]
  [InlineData("1 < 2", "Less")]
  [InlineData("1 > 2", "Greater")]
  [InlineData("1 <= 2", "LessEqual")]
  [InlineData("1 >= 2", "GreaterEqual")]
  public void EachBinaryOperator_HasItsOwnOpcode(string source, string op)
  {
    Assert.Equal(["Constant 1", "Constant 2", op, "Pop"], Code(source));
  }

  // The tree already has the precedence, so the instructions come out in
  // postfix order: operands first, the operator last.
  [Fact]
  public void NestedExpression_FollowsTheTree()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Constant 3", "Multiply", "Add", "Pop"],
      Code("1 + 2 * 3"));
  }

  [Fact]
  public void Parentheses_AddNoInstructionOfTheirOwn()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Add", "Constant 3", "Multiply", "Pop"],
      Code("(1 + 2) * 3"));
  }

  [Fact]
  public void NestedParentheses_AreSeeThrough()
  {
    Assert.Equal(["Constant 5", "Pop"], Code("((5))"));
  }

  [Fact]
  public void MinusOfParenthesized_NegatesTheWholeGroup()
  {
    Assert.Equal(["Constant 1", "Constant 2", "Add", "Negate", "Pop"], Code("-(1 + 2)"));
  }

  [Theory]
  [InlineData("print(1 + 2 * 3)")]
  [InlineData("1 + 2 * 3 >> print")]
  public void Print_CompilesItsArgumentThenPrint(string source)
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Constant 3", "Multiply", "Add", "Print", "Pop"],
      Code(source));
  }

  [Fact]
  public void PrintOfConcat_PrintsTheJoinedString()
  {
    Assert.Equal(
      ["Constant \"a\"", "Constant \"b\"", "Concat", "Print", "Pop"],
      Code("\"a\" ++ \"b\" >> print"));
  }

  [Fact]
  public void EachStatement_EndsWithPop()
  {
    Assert.Equal(
      ["Constant 1", "Print", "Pop", "Constant 2", "Pop"],
      Code("1 >> print\n2"));
  }

  [Fact]
  public void EachInstruction_HasASpan()
  {
    var chunk = Compile("1 + 2 >> print\n3");

    Assert.Equal(chunk.Instructions.Count, chunk.Spans.Count);
  }

  // Each instruction points at the node it came from, so a runtime error in
  // an operator can underline the whole operation.
  [Fact]
  public void Spans_CoverTheNodeEachInstructionCameFrom()
  {
    const string source = "1 + 2 * 3 >> print";
    var chunk = Compile(source);

    string[] covered = [.. chunk.Spans.Select(s => source[s.Start.Index..s.End.Index])];

    Assert.Equal(
      ["1", "2", "3", "2 * 3", "1 + 2 * 3", "1 + 2 * 3 >> print", "1 + 2 * 3 >> print"],
      covered);
  }

  [Theory]
  [InlineData("a && b", "'&&'")]
  [InlineData("a || b", "'||'")]
  public void AndAndOr_AreNotSupportedYet(string source, string expectedInMessage)
  {
    Assert.Contains(expectedInMessage, CompileError(source).Message);
  }

  // The check comes before the operands, so nothing is emitted for them.
  [Fact]
  public void AndAndOr_EmitNoOperandInstructions()
  {
    var (chunk, _) = CompileWithDiagnostics("1 && 2");

    Assert.DoesNotContain(chunk.Instructions, i => i.Op == OpCode.Constant);
  }

  [Theory]
  [InlineData("x", "'Name'")]
  [InlineData("[1, 2]", "'ListLiteral'")]
  [InlineData("[\"a\": 1]", "'MapLiteral'")]
  [InlineData("1..3", "'Range'")]
  [InlineData("{ 1 }", "'Block'")]
  [InlineData("if true { 1 }", "'If'")]
  [InlineData("foo(1)", "'Call'")]
  [InlineData("print()", "'Call'")]
  [InlineData("print(1, 2)", "'Call'")]
  [InlineData("1 -> x", "'Bind'")]
  [InlineData("1 -> mut x", "'Bind'")]
  [InlineData("while true {}", "'While'")]
  public void UnsupportedNode_IsReportedByName(string source, string expectedInMessage)
  {
    var error = CompileError(source);

    Assert.Contains(expectedInMessage, error.Message);
    Assert.Contains("not supported yet", error.Message.Replace("isn't", "is not"));
  }

  [Fact]
  public void Function_IsNotSupportedYet()
  {
    var error = CompileError("fn f() {}\n1");

    Assert.Contains("functions", error.Message);
    Assert.Equal((1, 1), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Fact]
  public void UnsupportedNode_IsReportedWhereItStands()
  {
    var error = CompileError("1 + x");

    Assert.Equal((1, 5), (error.Span.Start.Line, error.Span.Start.Column));
  }
}

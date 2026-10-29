using Fors.Compiling;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Tests;

// v >> then x { … }, the twin of for: it names the piped value itself and
// gives the block's value. The parser builds a ThenExpression after >>, and
// the compiler leaves the value on the stack as the local x, compiles the
// body and drops x with PopUnder 1, so no new opcode is needed.
public class ThenTests
{
  private static readonly int BuiltinCount = Builtins.Functions.Count;

  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) ParseWithDiagnostics(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

  private static string Parse(string source)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return tree;
  }

  private static Expression ParseExpression(string source)
  {
    var result = Pipeline.Parse(source);
    Assert.Empty(result.Diagnostics);
    return Assert.IsType<ExpressionStatement>(Assert.Single(result.Program.Statements)).Expression;
  }

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static Diagnostic[] CompileErrors(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new Compiler(parsed.Program, diagnostics).Compile();
    return [.. diagnostics];
  }

  // The instructions as in CompilerTests: a built-in by its name, a local
  // with its slot, PopUnder and Call with their counts.
  private static string[] Code(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    var chunk = new Compiler(parsed.Program, diagnostics).Compile();
    Assert.Empty(diagnostics);

    return
    [
      .. chunk.Instructions.Select(i => i.Op switch
      {
        Fors.Bytecode.OpCode.Constant => $"Constant {chunk.Constants[i.Operand]}",
        Fors.Bytecode.OpCode.GetGlobal or Fors.Bytecode.OpCode.SetGlobal => i.Operand < BuiltinCount
          ? $"{i.Op} {Builtins.Functions[i.Operand].Name}"
          : $"{i.Op} {i.Operand - BuiltinCount}",
        Fors.Bytecode.OpCode.GetLocal or Fors.Bytecode.OpCode.SetLocal or Fors.Bytecode.OpCode.PopUnder
          or Fors.Bytecode.OpCode.Call => $"{i.Op} {i.Operand}",
        _ => i.Op.ToString(),
      }),
    ];
  }

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  // Parsing

  // Printed like for: the keyword, the name, the value, the body.
  [Theory]
  [InlineData("5 >> then n { n * n + 1 }", "(then n 5 (block (+ (* n n) 1)))")]
  [InlineData("x >> then y {}", "(then y x (block))")]
  [InlineData("xs >> length >> then n { n }", "(then n (call length xs) (block n))")]
  [InlineData("5 >> then n { n } >> print", "(call print (then n 5 (block n)))")]
  [InlineData("5 >> then n { n } -> m", "(-> (then n 5 (block n)) m)")]
  [InlineData("2 >> then a { a } >> then b { b }", "(then b (then a 2 (block a)) (block b))")]
  [InlineData("xs >> then x { x } >> for y { y }", "(for y (then x xs (block x)) (block y))")]
  [InlineData("xs >> for x { x >> then y { y } }", "(for x xs (block (then y x (block y))))")]
  [InlineData("a + 1..=n >> then r { r }", "(then r (..= (+ a 1) n) (block r))")]
  public void PipeIntoThen_ParsesNameValueAndBody(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("x\n  >> then y {\n    y\n  }", "(then y x (block y))")]
  [InlineData("5 >> then n {\n  n * 2 -> m\n  m\n}", "(then n 5 (block (-> (* n 2) m) m))")]
  public void MultiLineThen_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("xs >> then { 1 }", 1, 12)]
  [InlineData("xs >> then 5 { 1 }", 1, 12)]
  public void ThenWithoutAName_IsReportedOnce(string source, int line, int column)
  {
    var error = Assert.Single(ParseWithDiagnostics(source).Diagnostics);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal("expected an identifier after 'then'", error.Message);
  }

  [Fact]
  public void ThenWithoutAName_StillBuildsTheNode()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("xs >> then { 1 }");

    Assert.Single(diagnostics);
    Assert.Equal("(then <missing> xs (block 1))", tree);
  }

  [Fact]
  public void ThenWithoutItsBrace_GetsAnEmptyBodyAndTheNextLineIsKept()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("xs >> then x\ny");

    Assert.Contains("'{'", Assert.Single(diagnostics).Message);
    Assert.Equal("(then x xs (block))\ny", tree);
  }

  // A then without a pipe gets a hint, like for, underlining the keyword;
  // the rest of its line is skipped without a second error.
  [Theory]
  [InlineData("then n { n }\ny", "(error)\ny")]
  [InlineData("then", "(error)")]
  [InlineData("then n { n } -> x\ny", "(error)\ny")]
  public void ThenWithoutAPipe_IsReportedWithAHint(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("`then` follows a pipe: write `x >> then n { ... }`", error.Message);
    Assert.Equal("then", Covered(source, error.Span));
    Assert.Equal(expected, tree);
  }

  // The hint is in ParsePrimary, so it applies wherever an expression is
  // expected, not only at the start of a line.
  [Theory]
  [InlineData("f(then)", "(call f (error))")]
  [InlineData("[then]", "(list (error))")]
  [InlineData("1 + then", "(+ 1 (error))")]
  public void ThenWhereAnExpressionIsExpected_GetsTheHint(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Contains(">> then", Assert.Single(diagnostics).Message);
    Assert.Equal(expected, tree);
  }

  // Without the >>, the value parses on its own and then is left over, so
  // the error is the general one at then.
  [Fact]
  public void ThenWithoutItsPipe_IsLeftOverAtThen()
  {
    const string source = "5 then n { n }";
    var error = Assert.Single(ParseWithDiagnostics(source).Diagnostics);

    Assert.Equal("expected end of line", error.Message);
    Assert.Equal("then", Covered(source, error.Span));
  }

  // then is a keyword, so it can't be a name any more.
  [Theory]
  [InlineData("5 -> then", "expected identifier after '->'")]
  [InlineData("fn then() {}", null)]
  [InlineData("then >> print", null)]
  public void Then_IsAKeyword(string source, string? message)
  {
    var error = Assert.Single(ParseWithDiagnostics(source).Diagnostics);

    if (message is not null)
    {
      Assert.Equal(message, error.Message);
    }
  }

  // Spans

  [Theory]
  [InlineData("5 >> then n { n }")]
  [InlineData("xs >> length >> then n {\n  n\n}")]
  [InlineData("x\n  >> then y {\n    y\n  }")]
  public void Then_CoversItsWholeSource(string source)
  {
    Assert.Equal(source, Covered(source, ParseExpression(source).Span));
  }

  [Fact]
  public void Then_PartsKeepTheirOwnSpans()
  {
    const string source = "a + 1..=n >> then r { r }";
    var then = Assert.IsType<ThenExpression>(ParseExpression(source));

    Assert.Equal("a + 1..=n", Covered(source, then.Value.Span));
    Assert.Equal("{ r }", Covered(source, then.Body.Span));
  }

  [Fact]
  public void PipeAfterThen_InnerThenCoversOnlyItsOwnPipe()
  {
    const string source = "x >> then y { y } >> print";
    var call = Assert.IsType<CallExpression>(ParseExpression(source));

    Assert.Equal("x >> then y { y }", Covered(source, Assert.Single(call.Arguments).Span));
  }

  // Compiling

  // The value stays where it was pushed and becomes the local: no
  // instruction binds it, and PopUnder 1 drops it under the body's value.
  [Fact]
  public void Then_IsTheValueTheBodyAndPopUnderOne()
  {
    Assert.Equal(["Constant 5", "GetLocal 0", "GetLocal 0", "Multiply", "PopUnder 1", "Pop"],
      Code("5 >> then n { n * n }"));
  }

  // Under a pending callee the value gets the next slot.
  [Fact]
  public void ThenAsAnArgument_GetsTheSlotAboveTheCallee()
  {
    Assert.Equal(["GetGlobal print", "Constant 5", "GetLocal 1", "PopUnder 1", "Call 1", "Pop"],
      Code("5 >> then n { n } >> print"));
  }

  // A bind in the body is the block's own local, dropped by the block's
  // PopUnder before the then drops its name.
  [Fact]
  public void LocalsInTheBody_AreDroppedByTheBlockFirst()
  {
    Assert.Equal(["Constant 5", "GetLocal 0", "GetLocal 1", "PopUnder 1", "PopUnder 1", "Pop"],
      Code("5 >> then n { n -> m\nm }"));
  }

  [Fact]
  public void NestedThens_GetSlotsAboveEachOther()
  {
    Assert.Equal(
      ["Constant 2", "Constant 3", "GetLocal 0", "GetLocal 1", "Add", "PopUnder 1", "PopUnder 1", "Pop"],
      Code("2 >> then a { 3 >> then b { a + b } }"));
  }

  [Fact]
  public void PopUnder_HasTheThensSpan()
  {
    const string source = "1 -> x\nx >> then n { n }";
    var listing = Pipeline.Compile(source).Disassembly.Split('\n');

    Assert.Contains(listing, line => line.Contains("2:1") && line.Contains("PopUnder"));
  }

  [Theory]
  [InlineData("5 >> then n { n }\nn")]
  [InlineData("5 >> then n { n } >> then m { n }")]
  [InlineData("{ 5 >> then n { n }\nn }")]
  [InlineData("n >> then n { n }")]
  public void Name_IsOnlyVisibleInTheBody(string source)
  {
    Assert.Equal("'n' is not defined", Assert.Single(CompileErrors(source)).Message);
  }

  [Fact]
  public void Name_IsNotMutable()
  {
    Assert.Equal("'n' is not mutable", Assert.Single(CompileErrors("5 >> then n { n + 1 => n }")).Message);
  }

  [Fact]
  public void Name_ShadowsAGlobalUntilTheThenEnds()
  {
    var code = Code("1 -> n\n2 >> then n { n }\nn");

    Assert.Contains("GetLocal 0", code);
    Assert.Equal(["GetGlobal 0", "Pop"], code[^2..]);
  }

  // Running

  [Theory]
  [InlineData("5 >> then n { n * n + 1 } >> print", "26")]
  [InlineData("\"  hello  \" >> std.strings.trim >> then word { word ++ \" \" ++ word } >> print", "hello hello")]
  [InlineData("[3, 1, 2] >> then xs { [xs >> length, xs >> get(0)] } >> print", "[3, 3]")]
  [InlineData("[\"a\": 1] >> then m { m >> set(\"b\", 2) } >> print", "[\"a\": 1, \"b\": 2]")]
  [InlineData("(1..4) >> then r { r >> length } >> print", "3")]
  [InlineData("none >> then n { n == none } >> print", "true")]
  [InlineData("5 >> then n {} >> print", "none")]
  [InlineData("2 >> then a { a + 1 } >> then b { b * 10 } >> print", "30")]
  [InlineData("2 >> then a { 3 >> then b { a * 10 + b } } >> print", "23")]
  [InlineData("1..=3 >> for i { i >> then sq { sq * sq } } >> print", "[1, 4, 9]")]
  [InlineData("[1, 2] >> then xs { xs >> for x { x * 10 } } >> print", "[10, 20]")]
  public void Then_GivesTheBodysValue(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void Result_CanBeBound()
  {
    Assert.Equal("10\n", Run("5 >> then n { n * 2 } -> x\nx >> print"));
  }

  [Fact]
  public void Value_IsEvaluatedOnce()
  {
    Assert.Equal("x\n[none, none]\n", Run("\"x\" >> print >> then n { [n, n] } >> print"));
  }

  [Fact]
  public void Name_ShadowsAnOuterNameOnlyInTheBody()
  {
    Assert.Equal("20\n1\n", Run("1 -> n\nn + 1 >> then n { n * 10 } >> print\nn >> print"));
  }

  // then is an inline block, not a function: the body reads the locals
  // around it and can assign outer mut variables.
  [Fact]
  public void Body_ReadsOuterLocals()
  {
    Assert.Equal("15\n", Run("{ 10 -> base\n5 >> then n { base + n } } >> print"));
  }

  [Fact]
  public void Body_AssignsOuterMutVariables()
  {
    Assert.Equal("5\n", Run("0 -> mut total\n5 >> then n { total + n => total }\ntotal >> print"));
    Assert.Equal("3\n", Run("{ 1 -> mut count\n2 >> then n { count + n => count }\ncount } >> print"));
  }

  [Fact]
  public void Then_WorksInsideFunctions()
  {
    Assert.Equal("9\n5\n", Run("""
      fn square_next(x: int): int { x + 1 >> then y { y * y } }
      fn add(a: int, b: int): int { a >> then x { x + b } }
      square_next(2) >> print
      add(2, 3) >> print
      """));
  }

  [Fact]
  public void Then_CallsFunctions()
  {
    Assert.Equal("8\n", Run("fn double(n: int): int { n * 2 }\n4 >> then n { n >> double } >> print"));
  }

  // break and continue inside the body belong to the loop around the then,
  // and leave its hidden value behind like any other local.
  [Fact]
  public void Continue_InsideThen_SkipsTheLoopsItem()
  {
    Assert.Equal("[1, 3, 5]\n", Run("1..=5 >> for i { i >> then n { if n % 2 == 0 { continue }\nn } } >> print"));
  }

  [Fact]
  public void Break_InsideThen_StopsTheLoop()
  {
    Assert.Equal("[1, 4, 9]\n", Run("1..=10 >> for i { i >> then n { if n > 3 { break }\nn * n } } >> print"));
  }

  [Fact]
  public void BreakWithAValue_InsideThen_AddsItAndStops()
  {
    Assert.Equal("[1, 4, 9, 16]\n",
      Run("1..=10 >> for i { i * i >> then sq { if sq > 10 { break sq }\nsq } } >> print"));
  }

  [Fact]
  public void Break_InsideThen_StopsAWhile()
  {
    Assert.Equal("3\n", Run("0 -> mut i\nwhile true { i >> then n { if n == 3 { break }\nn + 1 => i } }\ni >> print"));
  }

  [Fact]
  public void ThensInALongLoop_KeepTheStackBalanced()
  {
    Assert.Equal("100000\n", Run("0 -> mut i\nwhile i < 100000 { i + 1 >> then n { n } => i }\ni >> print"));
  }

  [Fact]
  public void ErrorInTheBody_PointsAtTheBody()
  {
    const string source = "\"a\" >> then s { s + 1 }";
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal("s + 1", Covered(source, error.Span));
  }

  [Fact]
  public void UseBeforeBind_IsFoundThroughThen()
  {
    var error = Assert.Single(CompileErrors("fn f(): int { limit }\n5 >> then n { f() }\n1 -> limit"));

    Assert.Equal("'f' uses 'limit', which is bound on line 3", error.Message);
  }

  [Fact]
  public void Then_RunsFromABuiltFile()
  {
    const string source = "2 >> then a { 3 >> then b { a * 10 + b } } >> print";
    var built = Pipeline.Build(source, "then.fors");
    Assert.Empty(built.Diagnostics);

    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes!, output);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal("23\n", output.ToString());
  }
}

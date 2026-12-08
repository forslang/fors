namespace Fors.Tests;

// The tools for handling an optional where it appears: a jump as the
// fallback (`?? continue`, `?? break`, `?? return x`), an if that binds
// the value when it isn't none (`if xs >> get(0) -> first { … }`), and
// expect, which stops the program with the program's own message.
public class OptionalToolTests
{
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

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  private static string Printed(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    return Fors.Syntax.Printer.Print(parsed.Program).Trim();
  }

  // A jump as the fallback

  // A jump has no value when the flow goes on after it: `>>`, `?>>`, `??`
  // and closing brackets can't start one.
  [Theory]
  [InlineData("fn f() { a ?? return >> g ?? return -> x }", "(?? (call g (?? a (return))) (return))")]
  [InlineData("fn f() { a ?? return ?>> g -> x }", "(?>> (?? a (return)) (call g _))")]
  [InlineData("fn f() { a ?? return ?? b -> x }", "(?? (?? a (return)) b)")]
  [InlineData("fn f() { g(a ?? return, 1) }", "(call g (?? a (return)) 1)")]
  [InlineData("fn f() { (a ?? return) }", "(paren (?? a (return)))")]
  [InlineData("fn f() { [a ?? return] }", "(list (?? a (return)))")]
  [InlineData("[1] >> for n { [a ?? continue, n] }", "(list (?? a (continue)) n)")]
  [InlineData("fn f(): int { a ?? return 1 >> g }", "(?? a (return (call g 1)))")]
  public void AJumpFollowedByTheFlow_HasNoValue(string source, string printed)
  {
    Assert.Contains(printed, Printed(source));
  }

  [Theory]
  [InlineData("42", "42\n")]
  [InlineData("abc", "")]
  [InlineData("", "")]
  public void ALineReadAndParsed_GivesUpOnEitherFailure(string input, string output)
  {
    const string source = """
      use std.io.console
      fn f() {
        console.read_line() ?? return >> parse_int ?? return -> amount
        amount >> print
      }
      f()
      """;
    var written = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(source, written, input: new StringReader(input)));
    Assert.Equal(output, written.ToString());
  }


  [Theory]
  [InlineData("a ?? continue", "(?? a (continue))")]
  [InlineData("a ?? break", "(?? a (break))")]
  [InlineData("a ?? break 0", "(?? a (break 0))")]
  [InlineData("a ?? return", "(?? a (return))")]
  [InlineData("a ?? return 0 -> x", "(-> (?? a (return 0)) x)")]
  public void AJumpAfterAFallback_Parses(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Fact]
  public void FallbackContinue_SkipsTheItem()
  {
    const string source = """
      [3, 1, 4] -> row
      0..(row >> length) >> for k {
        row >> get(k + 1) ?? continue -> next
        next - (row >> get(k) ?? 0)
      } >> print
      """;

    Assert.Equal("[-2, 3]\n", Run(source));
  }

  [Fact]
  public void FallbackBreak_StopsTheLoop()
  {
    Assert.Equal("[1, 2]\n", Run("[1, 2, none, 4] >> for x { x ?? break } >> print"));
  }

  [Fact]
  public void FallbackReturn_LeavesTheFunction()
  {
    const string source = """
      fn first_word(text: string): string {
        text >> std.strings.words >> get(0) ?? return "(empty)" -> word
        "first: {word}"
      }
      "hello there" >> first_word >> print
      "   " >> first_word >> print
      """;

    Assert.Equal("first: hello\n(empty)\n", Run(source));
  }

  // A jump never finishes, so what it falls back from has the plain type.
  [Theory]
  [InlineData("fn f(xs: [int]): int {\n  xs >> get(0) ?? return 0 -> x\n  x\n}", "int")]
  [InlineData("[[1]] >> for row {\n  row >> get(0) ?? continue -> x\n  x\n}", "int")]
  public void AJumpFallback_GivesThePlainType(string source, string type)
  {
    Assert.Empty(Pipeline.Compile(source).Diagnostics);
    Assert.Equal(type, TypeOf(source, "x"));
  }

  [Theory]
  [InlineData("none -> a: int?\na ?? continue", "'continue' must be inside a loop", "continue")]
  [InlineData("none -> a: int?\na ?? return 1", "'return' must be inside a function", "return 1")]
  [InlineData("fn f(a: int?): int { a ?? return \"x\" }", "expected int, found string", "\"x\"")]
  public void AJumpFallback_FollowsTheJumpsRules(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  // An if that binds

  [Theory]
  [InlineData("if a -> v { v }", "(if (-> a v) (block v))")]
  [InlineData("if xs >> get(0) -> v { v } else { 0 }", "(if (-> (call get xs 0) v) (block v) (block 0))")]
  [InlineData("if a -> v { v } else b -> w { w } else { 0 }",
    "(if (-> a v) (block v) (if (-> b w) (block w) (block 0)))")]
  public void ABindingIf_Parses(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Fact]
  public void ABindingIf_RunsItsBranches()
  {
    const string source = """
      ["a": 1] -> counts
      if counts >> get("a") -> n { "a is {n + 1}" } else { "no a" } >> print
      if counts >> get("z") -> n { "z is {n}" } else { "no z" } >> print
      """;

    Assert.Equal("a is 2\nno z\n", Run(source));
  }

  [Fact]
  public void ABindingIf_WorksInElseChainsAndLoops()
  {
    const string source = """
      fn describe(xs: [int]): string {
        if xs >> get(0) -> first { "starts with {first}" }
        else xs >> length == 0 { "empty" }
        else { "?" }
      }
      [7, 8] >> describe >> print
      [] >> describe >> print
      [1, 2, 3] >> for i { if [2: "two"] >> get(i) -> w { w } else { continue } } >> print
      """;

    Assert.Equal("starts with 7\nempty\n[\"two\"]\n", Run(source));
  }

  // The name is the plain value, only in the then-branch; without an else
  // the if is optional, as any if without an else.
  [Fact]
  public void TheBoundName_IsPlainAndOnlyInTheThenBranch()
  {
    const string source = "[1] -> xs\nif xs >> get(0) -> first { first + 1 } -> next";

    Assert.Empty(Pipeline.Compile(source).Diagnostics);
    Assert.Equal("int", TypeOf(source, "first"));
    Assert.Equal("int?", TypeOf(source, "next"));
    Assert.Equal(("'first' is not defined", "first"),
      Error("[1] -> xs\nif xs >> get(0) -> first { 1 } else { first }"));
  }

  [Fact]
  public void ABindingIfOnAPlainValue_IsAWarning()
  {
    var warning = Assert.Single(Pipeline.Compile("if 5 -> n { n } -> _x").Warnings);

    Assert.Equal("the value is never none, so the else-branch never runs", warning.Message);
  }

  [Fact]
  public void AnUnusedBoundName_IsAWarning()
  {
    Assert.Contains(Pipeline.Compile("none -> a: int?\nif a -> v { 1 } -> _x").Warnings,
      w => w.Message == "'v' is never used");
  }

  // Many rounds of binding and dropping keep the stack balanced.
  [Fact]
  public void ABindingIf_KeepsTheStackBalanced()
  {
    const string source = """
      0 -> mut total
      0..10000 >> for i {
        if [0: 1] >> get(i % 2) -> v { v + total => total } else { total => total }
      }
      total >> print
      """;

    Assert.Equal("5000\n", Run(source));
  }

  // expect

  [Fact]
  public void Expect_GivesThePlainValue()
  {
    const string source = "[4] -> xs\nxs >> get(0) >> expect(\"no first\") -> first";

    Assert.Empty(Pipeline.Compile(source).Diagnostics);
    Assert.Equal("int", TypeOf(source, "first"));
    Assert.Equal("5\n", Run(source + "\nfirst + 1 >> print"));
  }

  [Fact]
  public void Expect_StopsWithTheMessageWhenNone()
  {
    const string source = "\"before\" >> print\n[] >> get(0) >> expect(\"the input is empty\") >> print";
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal("before\n", output);
    Assert.Equal("the input is empty", error.Message);
    Assert.Equal("[] >> get(0) >> expect(\"the input is empty\")",
      source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // A Result: its Ok's value, or the message with the Err's error after it.
  [Fact]
  public void Expect_OnAResult_GivesTheOksValue_OrStopsWithTheError()
  {
    const string source = "\"12\" >> parse_int >> expect(\"not a number\") -> n";
    Assert.Equal("int", TypeOf(source, "n"));
    Assert.Equal("13\n", Run(source + "\nn + 1 >> print"));

    var (output, diagnostics) = RunWithDiagnostics("\"x\" >> parse_int >> expect(\"not a number\") >> print");
    Assert.Equal("", output);
    Assert.Equal("not a number: can't convert \"x\" to int", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Expect_NeedsAStringMessage()
  {
    var error = Assert.Single(Pipeline.Compile("5 -> a: int?\na >> expect(1) -> _b").Diagnostics);

    Assert.Equal("expected string, found int", error.Message);
  }

  // Nothing pins down what a bare none would have been.
  [Fact]
  public void ExpectOnNone_IsUnknown()
  {
    Assert.Empty(Pipeline.Compile("(none >> expect(\"x\")) + 1").Diagnostics);
  }
}

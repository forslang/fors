using Fors.Syntax;

namespace Fors.Tests;

// `x?`, Rust's `?`: on a Result, an Ok gives its value and an Err is
// returned from the function at once; on an optional, a value is kept and
// none is returned. The function must return a Result whose errors fit (or
// an optional), and it is an error outside a function. In a pipe, `?`
// belongs to the whole stage: `tokens >> parse(0)? -> p`.
public class TryTests
{
  private const string Half = """
    fn half(n: int): Result[int, string] {
      if n % 2 != 0 { return Err("{n} is odd") }
      Ok(n / 2)
    }

    """;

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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Message, string Covered)[] Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => (d.MessageWithHint, Covered(source, d.Span)))];

  private static string Parsed(string source) => Printer.Print(Pipeline.Parse(source).Program);

  [Theory]
  [InlineData("f(1)? -> a", "(-> (? (call f 1)) a)")]
  [InlineData("x? -> a", "(-> (? x) a)")]
  [InlineData("x >> f(1)? -> a", "(-> (? (call f x 1)) a)")]
  [InlineData("x >> f? >> g -> a", "(-> (call g (? (call f x))) a)")]
  [InlineData("-x? -> a", "(-> (- (? x)) a)")]
  [InlineData("x? ?? 0 -> a", "(-> (?? (? x) 0) a)")]
  [InlineData("x ?>> f? -> a", "(-> (? (?>> x (call f _))) a)")]
  [InlineData("x.y?.z -> a", "(-> (. (? (. x y)) z) a)")]
  [InlineData("x >> for i { i }? -> a", "(-> (? (for i x (block i))) a)")]
  public void APostfixQuestionMark_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parsed(source));
  }

  [Fact]
  public void AQuestionMarkSpansItsOperand()
  {
    const string source = "x >> f(1)? -> a";
    var bind = Assert.IsType<BindStatement>(Assert.Single(Pipeline.Parse(source).Program.Statements));

    Assert.Equal("x >> f(1)?", Covered(source, bind.Value.Span));
  }

  [Fact]
  public void AnOk_GivesItsValue_AndAnErr_IsReturnedAtOnce()
  {
    const string source = Half + """
      fn quarter(n: int): Result[int, string] {
        n >> half? -> h
        "halved {n}" >> print
        h >> half
      }

      [8, 6, 3] >> for n { n >> quarter } >> print
      """;

    Assert.Equal("halved 8\nhalved 6\n[Ok(2), Err(\"3 is odd\"), Err(\"3 is odd\")]\n", Run(source));
  }

  [Fact]
  public void AnErrInsideALoop_LeavesTheWholeFunction()
  {
    const string source = Half + """
      fn sum_halves(xs: [int]): Result[int, string] {
        0 -> mut total
        xs >> for x { total + half(x)? => total }
        Ok(total)
      }

      [2, 4] >> sum_halves >> print
      [2, 3, 4] >> sum_halves >> print
      """;

    Assert.Equal("Ok(3)\nErr(\"3 is odd\")\n", Run(source));
  }

  [Fact]
  public void OnAnOptional_NoneIsReturned()
  {
    const string source = """
      fn first_doubled(xs: [int]): int? {
        xs >> get(0)? -> x
        x * 2
      }

      fn says_none(xs: [int]) {
        xs >> get(0)? -> x
        "found {x}" >> print
      }

      [[5], []] >> for xs { xs >> first_doubled ?? -1 } >> print
      [] >> says_none
      [7] >> says_none
      """;

    Assert.Equal("[10, -1]\nfound 7\n", Run(source));
  }

  [Fact]
  public void AQuestionMarksType_IsWhatIsInside()
  {
    var analysis = Pipeline.Analyze(Half + """
      fn f(xs: [string]): Result[int, string] {
        xs >> get(0)? -> text
        text >> parse_int? -> n
        Ok(n)
      }
      fn g(xs: [string]): string? { xs >> get(0)? -> s
        s }
      """);

    Assert.Equal("string", analysis.Symbols.Last(s => s.Name == "s").Type);
    Assert.Equal("int", analysis.Symbols.Last(s => s.Name == "n").Type);
  }

  [Fact]
  public void InALambda_TheEarlyReturnCountsTowardsItsType()
  {
    const string source = """
      fn(t: string) { Ok((t >> parse_int?) + 1) } -> plus_one
      ["4", "x"] >> for t { t >> plus_one } >> print
      fn(xs: [int]) { (xs >> get(0)?) * 2 } -> doubled
      [[3], []] >> for xs { xs >> doubled ?? 0 } >> print
      """;

    Assert.Equal("[Ok(5), Err(\"can't convert \\\"x\\\" to int\")]\n[6, 0]\n", Run(source));
    var analysis = Pipeline.Analyze(source);
    Assert.Equal("fn(string): Result[int, string]", analysis.Symbols.First(s => s.Name == "plus_one").Type);
    Assert.Equal("fn([int]): int?", analysis.Symbols.First(s => s.Name == "doubled").Type);
  }

  [Theory]
  [InlineData("fn f(): int { \"1\" >> parse_int? }",
    "'?' passes an Err on, so the function must return a Result, not int", "?")]
  [InlineData("fn f(): Result[int, int] {\n  \"1\" >> parse_int? -> x\n  Ok(x)\n}",
    "'?' passes on an Err of string, but the function's errors are int", "?")]
  [InlineData("fn f(): int { [1] >> get(0)? }",
    "'?' passes none on, so the function must return an optional, not int", "?")]
  [InlineData("fn f(): Result[int, string] { Ok(5?) }", "'?' needs a Result or an optional, found int", "?")]
  [InlineData("fn f() { \"1\" >> parse_int? -> x\n x >> print }",
    "'?' passes an Err on, so the function must return a Result, not none", "?")]
  public void AQuestionMarkThatCantPassItsFailureOn_IsAnError(string function, string message, string covered)
  {
    Assert.Contains((message, covered), Errors(function + "\nf -> g"));
  }

  [Theory]
  [InlineData("\"1\" >> parse_int? -> n\nn >> print")]
  [InlineData("[1] >> for i { (\"1\" >> parse_int?) + i } >> print")]
  public void AQuestionMarkOutsideAFunction_IsAnError(string source)
  {
    Assert.Contains(("'?' must be inside a function (it returns a failure from the function it is in)",
      "\"1\" >> parse_int?"), Errors(source));
  }

  [Fact]
  public void ANoneReturningFunction_MayPassNoneOn()
  {
    Assert.Empty(Errors("fn f(xs: [int]) { xs >> get(0)? -> x\n x >> print }\n[1] >> f"));
  }

  [Fact]
  public void AnUnknownValue_IsLeftAlone()
  {
    Assert.Empty(Errors("fn f(): int {\n  none -> mut v\n  v?\n}\nf -> g"));
  }

  [Fact]
  public void AQuestionMarkRunsFromABuiltFile()
  {
    const string source = Half + """
      fn quarter(n: int): Result[int, string] { half(n)? >> half }
      fn first(xs: [int]): int? { (xs >> get(0)?) + 1 }
      [8, 3] >> for n { n >> quarter } >> print
      [[1], []] >> for xs { xs >> first ?? 0 } >> print
      """;
    var built = Pipeline.Build(source, "try.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal(Run(source), output.ToString());
  }
}

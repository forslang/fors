using Fors.Checking;

namespace Fors.Tests;

// Lambdas may leave out their types: a parameter's comes from where the
// lambda is used (a call's argument, a variable it is assigned to, a
// function's return type, or the arguments of a call on the spot), and the
// return type from the body and its returns. With nothing to go on, a
// left-out parameter type is an error.
public class LambdaInferenceTests
{
  private const string Lists = "use std.lists\n";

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

  private static Diagnostic[] Check(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new TypeChecker(parsed.Program, Pipeline.NativeDeclarations, diagnostics).Check();
    return [.. diagnostics];
  }

  private static void AssertError(string source, string message, string covered)
  {
    var error = Assert.Single(Check(source));

    Assert.Equal((message, covered), (error.Message, source[error.Span.Start.Index..error.Span.End.Index]));
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  // Parsing

  [Theory]
  [InlineData("fn(x) { x }", "(lambda ((x _)) _ (block x))")]
  [InlineData("fn(a, b: int) { a }", "(lambda ((a _) (b int)) _ (block a))")]
  [InlineData("fn(x): int { x }", "(lambda ((x _)) int (block x))")]
  public void ALambda_MayLeaveOutItsTypes(string source, string expected)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(expected, Fors.Syntax.Printer.Print(parsed.Program).Trim());
  }

  [Theory]
  [InlineData("fn f(x) { x }")]
  [InlineData("native fn f(x): int")]
  public void ADeclaration_StillNeedsItsParameterTypes(string source)
  {
    Assert.Equal("expected ':' after parameter name", Assert.Single(Pipeline.Parse(source).Diagnostics).Message);
  }

  // The return type

  [Theory]
  [InlineData("fn(x: int) { x * 2 } -> f", "fn(int): int")]
  [InlineData("fn(s: string) { s >> length > 0 } -> f", "fn(string): bool")]
  [InlineData("fn(s: string) { s >> print } -> f", "fn(string): none")]
  [InlineData("fn(x: int) { x -> y } -> f", "fn(int): none")]
  [InlineData("fn(x: int) { return x } -> f", "fn(int): int")]
  [InlineData("fn(x: int) { if x < 0 { return \"neg\" }\n\"pos\" } -> f", "fn(int): string")]
  [InlineData("fn(x: int): none { x } -> f", "fn(int): none")]
  [InlineData("fn() { [] } -> f", "fn(): [unknown]")]
  public void TheReturnType_ComesFromTheBody(string source, string type)
  {
    Assert.Empty(Check(source));
    Assert.Equal(type, TypeOf(source, "f"));
  }

  // At runtime too: a lambda without a return type gives its body's value.
  [Fact]
  public void ALambdaWithoutAReturnType_GivesItsBodysValue()
  {
    Assert.Equal("[2, 4]\n", Run(Lists + "[1, 2] >> lists.map(fn(x: int) { x * 2 }) >> print"));
  }

  [Theory]
  [InlineData("fn(x: int) { if x < 0 { return 1 }\n\"a\" } -> f", "expected int, found string", "\"a\"")]
  [InlineData("fn(x: int) { if x < 0 { return 1 }\nreturn \"a\" } -> f", "expected int, found string", "\"a\"")]
  [InlineData("(fn(x: int) { x * 2 }(1)) ++ \"a\"", "expected string, list or bytes, found int", "(fn(x: int) { x * 2 }(1))")]
  public void TheBodyAndItsReturns_MustAgree(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Parameter types from a call

  [Theory]
  [InlineData("[1, 2, 3] >> lists.map(fn(x) { x * 2 })", "[2, 4, 6]")]
  [InlineData("[\"a\", \"bb\"] >> lists.map(fn(s) { s >> length }) >> lists.sum", "3")]
  [InlineData("[1, 2, 3, 4] >> lists.filter(fn(x) { x % 2 == 0 })", "[2, 4]")]
  [InlineData("[1, 2] >> lists.all(fn(x) { x > 0 })", "true")]
  [InlineData("[1, 2] >> lists.any(fn(x) { x > 5 })", "false")]
  [InlineData("[[1], [2, 3]] >> lists.map(fn(row) { row >> lists.map(fn(x) { x * 10 }) })", "[[10], [20, 30]]")]
  public void AParameter_GetsItsTypeFromTheCall(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{Lists}{expression} >> print"));
  }

  [Fact]
  public void AnInferredLambda_GivesTheCallItsType()
  {
    AssertError(Lists + "([1] >> lists.map(fn(x) { x * 2 })) ++ [\"a\"]", "expected [int], found [string]", "[\"a\"]");
    Assert.Equal("int", TypeOf(Lists + "[1] >> lists.map(fn(x) { x * 2 })", "x"));
    Assert.Equal("string", TypeOf(Lists + "[\"a\"] >> lists.filter(fn(w) { w == \"a\" })", "w"));
  }

  [Theory]
  [InlineData("fn twice(run: fn(int): int, x: int): int { x >> run >> run }\ntwice(fn(x) { x * 3 }, 2)", "18")]
  [InlineData("fn apply[T, U](x: T, run: fn(T): U): U { x >> run }\n\"abc\" >> apply(fn(s) { s >> length })", "3")]
  [InlineData("fn(x) { x * 2 }(21)", "42")]
  [InlineData("(fn(a, b) { a ++ b })(\"x\", \"y\")", "xy")]
  public void AParameter_GetsItsTypeFromEveryKindOfCall(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{source} >> print"));
  }

  // From a variable it is assigned to, and a function's return type.
  [Fact]
  public void AParameter_GetsItsTypeFromAnAssignment()
  {
    const string source = """
      fn(x: int): int { x } -> mut f
      fn(x) { x * 2 } => f
      f(4) >> print
      """;

    Assert.Equal("8\n", Run(source));
  }

  [Fact]
  public void AParameter_GetsItsTypeFromAReturnType()
  {
    const string source = """
      fn adder(n: int): fn(int): int {
        fn(x) { x + n }
      }
      fn multiplier(n: int): fn(int): int {
        if n == 0 { return fn(x) { 0 } }
        fn(x) { x * n }
      }
      adder(5)(1) >> print
      multiplier(3)(2) >> print
      multiplier(0)(2) >> print
      """;

    Assert.Equal("6\n6\n0\n", Run(source));
  }

  // Errors inside an inferred lambda use the inferred types.
  [Theory]
  [InlineData("[1] >> lists.map(fn(x) { x ++ \"a\" })", "expected string, list or bytes, found int", "x")]
  [InlineData("[\"a\"] >> lists.filter(fn(s) { s + 1 > 0 })", "expected int, found string", "s")]
  [InlineData("[1] >> lists.filter(fn(x) { x * 2 })", "expected fn(int): bool, found fn(int): int",
    "fn(x) { x * 2 }")]
  public void AnInferredLambda_IsChecked(string expression, string message, string covered)
  {
    AssertError(Lists + expression, message, covered);
  }

  // Nothing to go on

  [Theory]
  [InlineData("fn(x) { x } -> f", "x")]
  [InlineData("[fn(x) { x }]", "x")]
  [InlineData("none -> mut g\nfn(x) { x } => g", "x")]
  [InlineData("use std.lists\n[] >> lists.map(fn(x) { x })", "x")]
  [InlineData("none -> mut g\ng(fn(x) { x })", "x")]
  public void WithNothingToGoOn_ALeftOutTypeIsAnError(string source, string name)
  {
    var error = Assert.Single(Check(source));

    Assert.Equal(($"can't infer the type of '{name}'", name), (error.Message, source[error.Span.Start.Index..error.Span.End.Index]));
    Assert.Equal($"write it as '{name}: type'", error.Hint);
  }

  [Fact]
  public void ALambdaWithTheWrongNumberOfParameters_CantBeInferred()
  {
    var errors = Check(Lists + "[1] >> lists.map(fn(a, b) { a })");

    Assert.Contains(errors, e => e.Message == "can't infer the type of 'a'");
    Assert.Contains(errors, e => e.Message == "can't infer the type of 'b'");
  }

  // The editor's type hints see the inferred types.
  [Fact]
  public void TheStageAfterAnInferredMap_HasItsType()
  {
    const string source = "use std.lists\n[1, 2]\n  >> lists.map(fn(x) { x * 2 })\n  >> lists.sum";

    Assert.Contains(Pipeline.Analyze(source).Stages, s => s.Type == "[int]");
  }

  // The type wanted where a generic call stands reaches the lambdas inside
  // its arguments: in a view returning Html[Model], the lambda in
  // `div([on_click(fn(m) { … })])` takes a Model, through the list and the
  // inner call.

  private const string Views = """
    enum Html[M] { Element(parts: [Html[M]]), Text(text: string), Click(message: M), Input(make: fn(string): M) }
    fn div[M](parts: [Html[M]]): Html[M] { Element(parts: parts) }
    fn text[M](t: string): Html[M] { Text(text: t) }
    fn on_click[M](message: M): Html[M] { Click(message: message) }
    fn on_input[M](make: fn(string): M): Html[M] { Input(make: make) }
    fn first[M](h: Html[M]): Html[M] { h >> match { Element(parts) { parts >> get(0) ?? h } _ { h } } }
    struct Form { draft: string = "", count: int = 0 }

    """;

  [Fact]
  public void TheTypeWantedForACall_ReachesALambdaInItsArguments()
  {
    const string source = Views + """
      fn view(count: int): Html[fn(int): int] {
        div([on_click(fn(n) { n + 1 }), text("{count}")])
      }

      view(1) >> first >> match { Click(message) { message(41) >> print } _ {} }
      """;

    Assert.Equal("42\n", Run(source));
  }

  [Fact]
  public void TheTypeWanted_ReachesThroughBranchesAndCallsAsArguments()
  {
    const string source = Views + """
      fn when[M](shown: bool, html: Html[M]): Html[M] { if shown { html } else { Text(text: "") } }

      fn view(model: Form): Html[fn(Form): Form] {
        div([
          when(model.count > 0, div([on_click(fn(m) { m with(count: 0) })])),
          if model.count > 2 { text("many") } else { on_click(fn(m) { m with(count: m.count + 1) }) },
        ])
      }

      view(Form(count: 1)) >> match {
        Element(parts) { parts >> get(1) ?? text("") >> match { Click(message) { message(Form()) >> print } _ {} } }
        _ {}
      }
      """;

    Assert.Equal("Form(draft: \"\", count: 1)\n", Run(source));
  }

  [Fact]
  public void ALambdaReturningALambda_GivesTheInnerOneItsTypes()
  {
    const string source = Views + """
      fn view(model: Form): Html[fn(Form): Form] {
        div([on_input(fn(typed) { fn(m) { m with(draft: typed) } })])
      }

      view(Form()) >> first >> match { Input(make) { make("hi")(Form()) >> print } _ {} }
      """;

    Assert.Equal("Form(draft: \"hi\", count: 0)\n", Run(source));
  }

  [Fact]
  public void ACallsOwnArguments_StillComeBeforeTheTypeWanted()
  {
    // the argument says int, so the int? wanted only wraps the result
    const string source = """
      fn same[T](value: T, change: fn(T): T): T { change(value) }
      same(1, fn(n) { n + 1 }) -> x: int?
      x >> print
      """;

    Assert.Equal("2\n", Run(source));
  }

  [Fact]
  public void BothSidesOfAConcat_TakeTheListTypeWanted()
  {
    const string source = """
      fn steps(): [fn(int): int] { [fn(n) { n + 1 }] ++ [fn(n) { n * 10 }] }
      steps() >> for step { step(4) } >> print
      """;

    Assert.Equal("[5, 40]\n", Run(source));
  }
}

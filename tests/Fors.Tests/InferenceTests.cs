using Fors.Syntax;

namespace Fors.Tests;

// What the checker can't tell where a value is made it infers from how the
// value is used later: an empty list from what is pushed onto it, a
// `none -> mut x` from what is assigned, a generic call from where its value
// goes. The editor's hovers and hints show what was inferred, and the native
// backend compiles with it.
public class InferenceTests
{
  private static IReadOnlyList<Diagnostic> Errors(string source) => Pipeline.Compile(source).Diagnostics;

  // The type hint after a bound name, as the editor shows it.
  private static string HintFor(string source, string name)
  {
    var analysis = Pipeline.Analyze(source);
    var declaration = analysis.Symbols.First(s => s.Name == name && s.Span == s.Definition);
    return analysis.BindHints.Single(h => h.End == declaration.Span.End).Type;
  }

  // The hover's type of a name at its declaration.
  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.First(s => s.Name == name && s.Span == s.Definition).Type;

  [Fact]
  public void AnEmptyList_TakesItsTypeFromWhatIsPushed_AndAnotherTypeIsAnError()
  {
    const string source = """
      [] -> mut xs
      xs >> push(2) => xs
      xs >> push("hello") => xs
      """;

    var error = Assert.Single(Errors(source));

    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal("\"hello\"", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("[] -> mut xs\nxs >> push(2) => xs", "[int]")]
  [InlineData("[] -> mut xs\nxs >> push(2)", "[int]")]
  [InlineData("[] -> mut xs\nxs >> for x { x + 1 } >> print", "[int]")]
  [InlineData("[] -> mut words\n\"a b\" >> std.strings.words => words", "[string]")]
  [InlineData("[:] -> mut ages\nages >> set(\"Sebastian\", 30) => ages", "[string: int]")]
  [InlineData("[] -> mut grid\ngrid >> push([1, 2]) => grid", "[[int]]")]
  [InlineData("[] -> mut seen\nseen >> push((1, \"a\")) => seen", "[(int, string)]")]
  public void ABindsHint_ShowsWhatWasInferredLater(string source, string expected)
  {
    var name = source[(source.IndexOf("mut ", StringComparison.Ordinal) + 4)..].Split('\n')[0];

    Assert.Equal(expected, HintFor(source, name));
    Assert.Empty(Errors(source));
  }

  [Fact]
  public void AMutNone_IsAnOptionalOfWhatIsAssigned()
  {
    const string source = """
      none -> mut best
      [3, 9, 4] >> for n {
        if best == none || n > (best ?? 0) { n => best }
      }
      best >> print
      """;

    Assert.Empty(Errors(source));
    Assert.Equal("int?", TypeOf(source, "best"));
  }

  [Fact]
  public void AnEmptyListPassedOn_TakesTheParametersType()
  {
    const string source = """
      fn total(xs: [int]): int { 0 }
      total([]) >> print
      """;
    var (program, types, _, _) = Pipeline.CheckProgram(source, null);
    var call = (CallExpression)((CallExpression)((ExpressionStatement)program!.Statements[0]).Expression).Arguments[0];

    Assert.Equal("[int]", types![call.Arguments[0]].ToString());
  }

  [Fact]
  public void AGenericCallsType_IsInferredFromWhereItGoes()
  {
    const string source = """
      fn empty[T](): [T] { [] }
      empty() -> mut names
      names >> push("Ada") => names
      names >> push(1) => names
      """;

    Assert.Equal("expected string, found int", Assert.Single(Errors(source)).Message);
    Assert.Equal("[string]", TypeOf(source, "names"));
  }

  // Where two values are joined into one type, an empty list on one side
  // takes the other side's items.
  [Theory]
  [InlineData("[[1], []] -> xs", "[[int]]")]
  [InlineData("[[], [\"a\"]] -> xs", "[[string]]")]
  [InlineData("(if true { [] } else { [1] }) -> xs", "[int]")]
  [InlineData("(if true { [true] } else { [] }) -> xs", "[bool]")]
  [InlineData("[[:], [\"a\": 1]] -> xs", "[[string: int]]")]
  public void AJoin_FillsTheEmptySide(string source, string expected)
  {
    Assert.Empty(Errors(source + "\nxs >> print"));
    Assert.Equal(expected, TypeOf(source + "\nxs >> print", "xs"));
  }

  [Fact]
  public void AnEmptyListInAJoin_IsRecordedWithTheOtherSidesItems()
  {
    const string source = "[[1], []] >> print";
    var (program, types, _, _) = Pipeline.CheckProgram(source, null);
    var list = (ListLiteralExpression)((CallExpression)((ExpressionStatement)program!.Statements[0]).Expression)
      .Arguments[0];

    Assert.Equal("[int]", types![list.Elements[1]].ToString());
  }

  [Fact]
  public void AnEmptyListReturned_TakesTheReturnType()
  {
    const string source = "fn none_yet(): [string] { [] }\nnone_yet() >> print";
    var (program, types, _, _) = Pipeline.CheckProgram(source, null);
    var body = program!.Functions[0].Body;

    Assert.Equal("[string]", types![((ExpressionStatement)body.Statements[0]).Expression].ToString());
  }

  [Fact]
  public void AnEmptyListCompared_TakesTheOtherSidesItems()
  {
    const string source = "[1] -> xs\n(xs == []) >> print";
    var (program, types, _, _) = Pipeline.CheckProgram(source, null);
    var call = (CallExpression)((ExpressionStatement)program!.Statements[1]).Expression;
    var comparison = (BinaryExpression)((ParenthesizedExpression)call.Arguments[0]).Inner;

    Assert.Equal("[int]", types![comparison.Right].ToString());
  }

  // Nothing ever says what the list holds: it stays as free as before.
  [Theory]
  [InlineData("[] -> xs\nxs >> length >> print")]
  [InlineData("[] -> mut xs\nxs >> print")]
  [InlineData("none -> mut best\nbest >> print")]
  public void WhatNothingTells_StaysUnknown(string source)
  {
    Assert.Empty(Errors(source));
  }

  [Fact]
  public void WhatNothingTells_ShowsAsUnknown()
  {
    Assert.Equal("[unknown]", HintFor("[] -> mut xs\nxs >> print", "xs"));
  }

  // A type parameter only a lambda argument can tell, through the type of
  // its own parameter, is inferred from the lambda's body.
  [Fact]
  public void ATypeParameter_ToldByALambdasBody_IsInferred()
  {
    const string source = """
      struct Box[T] { v: T? = none }
      enum Msg { Count(reply: Box[int]) }
      fn ask[T, M](make: fn(Box[T]): M): T? {
        Box(v: none) >> make -> _
        none
      }
      ask(fn(reply) { Count(reply: reply) }) -> seen
      (seen ?? 0) ++ "x" >> print
      """;

    Assert.Equal("int?", TypeOf(source, "seen"));
    Assert.Contains(Errors(source), e => e.Message == "expected string, list or bytes, found int");
  }

  // A generic struct takes a type argument its values leave open from the
  // type wanted where it is made, so a hole in a value is filled by it.
  [Fact]
  public void AGenericStruct_TakesWhatItsValuesLeaveOpenFromTheTypeWanted()
  {
    const string source = """
      struct Box[T] { items: [T], first: T? = none }
      fn empty[T](): Box[T] {
        [] -> items
        Box(items: items)
      }
      Box(items: []) -> b: Box[int]
      b.first >> print
      """;

    Assert.Equal("[T]", TypeOf(source, "items"));
    Assert.Equal("Box[int]", TypeOf(source, "b"));
    Assert.Empty(Errors(source));
    Assert.Contains(Errors(source.Replace("Box(items: []) -> b: Box[int]", "Box(items: [1]) -> b: Box[string]")),
      e => e.Message == "expected Box[string], found Box[int]");
  }

  // A generic call inside a generic function whose type is only told
  // further on, by the function's own return type, takes the function's
  // traits for it once the file is checked.
  [Fact]
  public void ACallsTypeToldLater_UsesTheTraitsOfTheFunctionAroundIt()
  {
    const string source = """
      use std.json
      fn decoded[T: json.Jsonable](text: string): Result[T, string] {
        text >> json.decode >> match {
          Ok(value) { Ok(value) }
          Err(problem) { Err(problem.message) }
        }
      }
      fn through[T: json.Jsonable, M](text: string, done: fn(Result[T, string]): M): M { text >> decoded >> done }
      through("[1, 2]", fn(r: Result[[int], string]) { r }) >> print
      """;
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(source, output));
    Assert.Equal("Ok([1, 2])\n", output.ToString());
  }

  // A lambda where an optional function goes takes its types from it.
  [Fact]
  public void ALambdaWhereAnOptionalFunctionGoes_IsInferred()
  {
    const string source = """
      struct Effect[M] { name: string, done: (fn(string): M)? = none }
      fn after[M](message: M): Effect[M] { Effect(name: "after", done: fn(text) { message }) }
      after(5).done ?>> then done { done("x") } >> print
      none -> mut later: (fn(int): int)?
      fn(n) { n + 1 } => later
      later ?>> then f { f(2) } >> print
      """;
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(source, output));
    Assert.Equal("5\n3\n", output.ToString());
  }

  // A lambda's parameter that is an optional of a type not known yet stays
  // an optional once the type is known: `??` gives what it holds, a name
  // bound from it keeps its `?`, and the fallback is checked against the
  // type when it is known.
  [Fact]
  public void AnOptionalOfATypeNotKnownYet_KeepsItsNone()
  {
    const string source = """
      struct Box[T] { v: T? = none }
      fn hold[T, R](box: Box[T], run: fn(T?): R): R { box.v >> run }
      fn put[T](box: Box[T], v: T): Box[T] { box with(v: v) }
      fn empty[T](): Box[T] { Box(v: none) }
      empty() -> box
      hold(box, fn(job) { job ?? "none" }) -> plain
      hold(box, fn(job) { job >> then j { j } }) -> bound
      box >> put("a") >> print
      """;

    Assert.Empty(Errors(source));
    Assert.Equal("string", TypeOf(source, "plain"));
    Assert.Equal("string?", TypeOf(source, "bound"));
    Assert.Equal("string?", TypeOf(source, "j"));
  }

  [Fact]
  public void AFallbackForATypeNotKnownYet_IsCheckedOnceItIsKnown()
  {
    const string source = """
      struct Box[T] { v: T? = none }
      fn hold[T, R](box: Box[T], run: fn(T?): R): R { box.v >> run }
      fn put[T](box: Box[T], v: T): Box[T] { box with(v: v) }
      fn empty[T](): Box[T] { Box(v: none) }
      empty() -> box
      hold(box, fn(job) { job ?? "none" }) >> print
      box >> put(5) >> print
      """;

    var error = Assert.Single(Errors(source));

    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal("\"none\"", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // Written `unknown`, a value is untyped on purpose, and nothing is
  // inferred for it.
  [Fact]
  public void AnUnknownWrittenOut_IsNeverInferred()
  {
    Assert.Empty(Errors("5 -> mut v: unknown\n\"a\" => v\nv >> print"));
  }

  // The native backend builds with what was inferred, without the type
  // written.
  [Fact]
  public void TheNativeBackend_UsesWhatWasInferred()
  {
    var result = Pipeline.EmitLlvm("[] -> mut xs\n0..3 >> for i { xs >> push(i) => xs }\nxs >> print", "x.fors");

    Assert.Empty(result.Diagnostics);
    Assert.Contains("@fors_list_push(", result.Text);
  }

  [Theory]
  [InlineData("[] -> a\n(a ++ [1]) -> joined", "[int]")]
  [InlineData("[none] >> for t { t ?? continue } -> a\n(a ++ [\"x\"]) -> joined", "[string]")]
  [InlineData("[1] ++ [] -> joined", "[int]")]
  public void JoiningLists_TakesTheItemsEitherSideTells(string source, string expected)
  {
    Assert.Equal(expected, TypeOf(source, "joined"));
    Assert.Empty(Errors(source));
  }
}

using Fors.Syntax;

namespace Fors.Tests;

// List patterns in a match: `[]`, `[a, b]` (exactly as many items), and
// with one `..` at least as many as the patterns around it, `..rest`
// binding the items between as a list: `[first, ..rest]`, `[..init, last]`,
// `["files", ..]`. The match must still cover every list: the lengths up to
// the longest the arms tell apart, and every longer one.
public class ListPatternTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Problems(string source)
  {
    var result = Pipeline.Compile(source);
    return [.. result.Diagnostics, .. result.Warnings];
  }

  private static string[] Messages(string source) => [.. Problems(source).Select(d => d.Message)];

  // Parsing

  [Theory]
  [InlineData("x >> match { [] { 0 } }", "(match x ([] (block 0)))")]
  [InlineData("x >> match { [a, b] { 0 } }", "(match x ([a b] (block 0)))")]
  [InlineData("x >> match { [first, ..rest] { 0 } }", "(match x ([first ..rest] (block 0)))")]
  [InlineData("x >> match { [..init, last] { 0 } }", "(match x ([..init last] (block 0)))")]
  [InlineData("x >> match { [\"files\", .., 1] { 0 } }", "(match x ([\"files\" .. 1] (block 0)))")]
  [InlineData("x >> match { [.._] { 0 } }", "(match x ([..] (block 0)))")]
  [InlineData("x >> match { [[a], (b, _), Some(c),] { 0 } }", "(match x ([[a] (b _) (Some c)] (block 0)))")]
  [InlineData("x >> match {\n  [\n    a,\n    ..rest\n  ] { 0 }\n}", "(match x ([a ..rest] (block 0)))")]
  public void AListPattern_Parses(string source, string expected)
  {
    var result = Pipeline.Parse(source);

    Assert.Empty(result.Diagnostics);
    Assert.Equal(expected, Printer.Print(result.Program));
  }

  [Theory]
  [InlineData("x >> match { [.., ..] { 0 } }", "a list pattern has one '..' at most")]
  [InlineData("x >> match { [..a, b, ..c] { 0 } }", "a list pattern has one '..' at most")]
  [InlineData("x >> match { [..Rest] { 0 } }", "'..Rest' binds the items between as a list, so it takes a name, not a case")]
  [InlineData("x >> match { [a { 0 } }", "expected ']'")]
  [InlineData("[1] -> [a]", "expected identifier after '->'")]
  [InlineData("(1, [2]) -> (a, [b])", "only names, '_' and tuples of them take a tuple apart here; use a match for anything else")]
  public void AWrongListPattern_IsAnError(string source, string message)
  {
    Assert.Contains(message, Pipeline.Parse(source).Diagnostics.Select(d => d.Message));
  }

  // Running

  private const string Describe = """
    fn describe(xs: [int]): string {
      xs >> match {
        [] { "empty" }
        [x] { "one: {x}" }
        [first, ..middle, last] { "{first}..{last} with {middle}" }
      }
    }

    """;

  [Theory]
  [InlineData("[]", "empty")]
  [InlineData("[7]", "one: 7")]
  [InlineData("[1, 2]", "1..2 with []")]
  [InlineData("[1, 2, 3, 4]", "1..4 with [2, 3]")]
  public void AList_TakesTheArmItsLengthAndItemsFit(string list, string expected)
  {
    Assert.Equal(expected + "\n", Run(Describe + list + " >> describe >> print"));
  }

  [Theory]
  [InlineData("[]", "home")]
  [InlineData("[\"users\", \"42\"]", "user 42")]
  [InlineData("[\"users\", \"42\", \"posts\"]", "posts of 42")]
  [InlineData("[\"files\"]", "files []")]
  [InlineData("[\"files\", \"a\", \"b\"]", "files [\"a\", \"b\"]")]
  [InlineData("[\"users\"]", "not found")]
  [InlineData("[\"x\", \"y\", \"z\"]", "ends in z")]
  public void Routes_AreMatchedBySegments(string segments, string expected)
  {
    const string route = """
      fn route(segments: [string]): string {
        segments >> match {
          [] { "home" }
          ["users", id] { "user {id}" }
          ["users", id, "posts"] { "posts of {id}" }
          ["files", ..rest] { "files {rest}" }
          [_, _, last] { "ends in {last}" }
          _ { "not found" }
        }
      }

      """;

    Assert.Equal(expected + "\n", Run(route + segments + " >> route >> print"));
  }

  [Fact]
  public void HeadAndTail_Recurse()
  {
    const string source = """
      fn sum(xs: [int]): int { xs >> match { [] { 0 } [head, ..tail] { head + sum(tail) } } }
      fn last(xs: [int]): int? { xs >> match { [] { none } [.., x] { x } } }
      0..1000 >> for i { i } >> sum >> print
      [4, 5, 6] >> last >> print
      [] >> last >> print
      """;

    Assert.Equal("499500\n6\nnone\n", Run(source));
  }

  [Fact]
  public void Patterns_NestInsideLists_AndListsInsideThem()
  {
    const string source = """
      enum Token { Num(int), Plus }
      fn eval(tokens: [Token]): int {
        tokens >> match {
          [Num(a), Plus, Num(b), ..rest] { a + b + eval(rest) }
          [Num(a), ..rest] { a + eval(rest) }
          _ { 0 }
        }
      }
      [Num(1), Plus, Num(2), Num(10)] >> eval >> print
      ([1, 2], "x") >> match { ([a, ..], s) { "{a}{s}" } _ { "" } } >> print
      [[1, 2], [3]] >> match { [[a, b], [c]] { a + b + c } _ { 0 } } >> print
      """;

    Assert.Equal("13\n1x\n6\n", Run(source));
  }

  [Fact]
  public void AnOptionalList_MatchesNoneAndItsLists()
  {
    const string source = """
      fn f(xs: [int]?): string { xs >> match { none { "none" } [] { "empty" } [a, ..] { "starts {a}" } } }
      none >> f >> print
      [] >> f >> print
      [3, 4] >> f >> print
      """;

    Assert.Equal("none\nempty\nstarts 3\n", Run(source));
  }

  [Fact]
  public void TheRest_IsAListOfTheSameType()
  {
    const string source = """
      fn f(xs: [string]): int { xs >> match { [_, ..rest] { rest >> length } [] { 0 } } }
      ["a", "b", "c"] >> f >> print
      """;

    Assert.Equal("2\n", Run(source));
    Assert.Contains("expected int, found [string]",
      Messages("fn f(xs: [string]): int { xs >> match { [_, ..rest] { rest } [] { 0 } } }"));
  }

  // Checking

  [Theory]
  [InlineData("5 >> match { [a] { a } _ { 0 } } -> _x", "expected int, found a list")]
  [InlineData("[1] >> match { [a, ..a] { 0 } _ { 1 } } -> _x", "'a' is bound twice in this pattern")]
  [InlineData("[1] >> match { [\"a\"] { 0 } _ { 1 } } -> _x", "expected int, found string")]
  public void AListPatternThatDoesntFit_IsAnError(string source, string message)
  {
    Assert.Contains(message, Messages(source));
  }

  [Theory]
  [InlineData("[1] >> match { [] { 0 } [_, ..] { 1 } } -> _x")]
  [InlineData("[1] >> match { [] { 0 } [..] { 1 } } -> _x")]
  [InlineData("[1] >> match { [] { 0 } [a] { a } [a, b, ..] { a + b } } -> _x")]
  [InlineData("[1] >> match { [] { 0 } [.., x] { x } } -> _x")]
  [InlineData("[true] >> match { [] { 0 } [true, ..] { 1 } [false, ..] { 2 } } -> _x")]
  [InlineData("[true] >> match { [] { 0 } [true, ..] { 1 } [.., false] { 2 } [.., true] { 3 } } -> _x")]
  [InlineData("[true] >> match { [] { 0 } [_] { 1 } [true, .., _] { 2 } [false, .., true] { 3 } [_, .., false] { 4 } } -> _x")]
  [InlineData("[1] >> get(0) >> match { none { 0 } n { n } } -> _x")]
  [InlineData("[[1]] >> get(0) >> match { none { 0 } [] { 1 } [_, ..] { 2 } } -> _x")]
  public void AMatchCoveringEveryList_IsFine(string source)
  {
    Assert.Empty(Problems(source));
  }

  [Theory]
  [InlineData("[1] >> match { [] { 0 } } -> _x", "[_, ..]")]
  [InlineData("[1] >> match { [] { 0 } [a] { a } } -> _x", "[_, _, ..]")]
  [InlineData("[1] >> match { [a, ..] { a } } -> _x", "[]")]
  [InlineData("[1] >> match { [_] { 0 } [_, _, _] { 1 } } -> _x", "[], [_, _] and [_, _, _, _, ..]")]
  [InlineData("[true] >> match { [true, ..] { 1 } [.., false] { 2 } } -> _x", "[], [false, true] and [false, _, .., true]")]
  [InlineData("[[1]] >> get(0) >> match { [a] { a } } -> _x", "none, [] and [_, _, ..]")]
  [InlineData("[(true, 1)] >> match { [] { 0 } [(true, _), ..] { 1 } } -> _x", "[(false, _)] and [(false, _), _, ..]")]
  public void AMatchMissingSomeLists_NamesThem(string source, string missing)
  {
    Assert.Contains($"this match doesn't cover {missing}", Messages(source));
  }

  [Theory]
  [InlineData("[1] >> match { [a, ..] { a } [..b, c] { c } [] { 0 } } -> _x", "[..b, c]")]
  [InlineData("[1] >> match { [..] { 0 } [] { 1 } } -> _x", "[]")]
  [InlineData("[1] >> match { [a, b] { a } [_, _] { b } _ { 0 } } -> _x", "[_, _]")]
  public void AnArmTheOnesAboveCover_IsNeverReached(string source, string arm)
  {
    var warning = Assert.Single(Problems(source), d => d.Message.StartsWith("this arm is never reached"));
    Assert.Equal(arm, source[warning.Span.Start.Index..warning.Span.End.Index]);
  }

  // The editor

  [Fact]
  public void TheRestsName_IsALocalWithItsType()
  {
    const string source = "[1, 2] >> match { [_, ..rest] { rest >> length } _ { 0 } } >> print";
    var analysis = Pipeline.Analyze(source);

    Assert.Contains(analysis.Symbols, s => s.Name == "rest" && s.Type == "[int]");
  }

  [Fact]
  public void AListPattern_FormatsAsWritten()
  {
    const string source = "[1] >> match {\n  [] { 0 }\n  [first, ..rest] { first }\n  [.., last] { last }\n} >> print\n";

    Assert.Equal(source, Pipeline.Format(source).Text);
  }
}

using Fors.Syntax;

namespace Fors.Tests;

// Or-patterns in a match: `A | B { … }` is one arm for several patterns,
// tried in order, at the top of an arm or nested inside a case, tuple or
// list. Every alternative binds the same names with the same types. Coverage
// spreads them out, so a match is covered as if each alternative were an arm
// of its own, and an alternative the ones before it already cover is a
// warning.
public class OrPatternTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static string[] Errors(string source) => [.. Pipeline.Compile(source).Diagnostics.Select(d => d.Message)];

  private static string[] Warnings(string source) => [.. Pipeline.Compile(source).Warnings.Select(d => d.Message)];

  // Parsing

  [Theory]
  [InlineData("x >> match { A | B { 0 } }", "(match x ((| A B) (block 0)))")]
  [InlineData("x >> match { 1 | 2 | 3 { 0 } }", "(match x ((| 1 2 3) (block 0)))")]
  [InlineData("x >> match { Some(1 | 2) { 0 } }", "(match x ((Some (| 1 2)) (block 0)))")]
  [InlineData("x >> match { (A | B, [] | [_]) { 0 } }", "(match x (((| A B) (| [] [_])) (block 0)))")]
  [InlineData("x >> match {\n  A |\n  B { 0 }\n}", "(match x ((| A B) (block 0)))")]
  [InlineData("x >> match {\n  A\n  | B\n  | C { 0 }\n}", "(match x ((| A B C) (block 0)))")]
  [InlineData("x >> match { none | -1 { 0 } }", "(match x ((| none -1) (block 0)))")]
  public void AnOrPattern_Parses(string source, string expected)
  {
    var result = Pipeline.Parse(source);

    Assert.Empty(result.Diagnostics);
    Assert.Equal(expected, Printer.Print(result.Program));
  }

  [Fact]
  public void AnOrPatternsSpan_CoversEveryAlternative()
  {
    const string source = "x >> match { A | Bee(_) { 0 } }";
    var match = (MatchExpression)((ExpressionStatement)Pipeline.Parse(source).Program.Statements[0]).Expression;
    var span = match.Arms[0].Pattern.Span;

    Assert.Equal("A | Bee(_)", source[span.Start.Index..span.End.Index]);
  }

  [Theory]
  [InlineData("1 | 2 >> print", "unexpected '|': write '||' for 'or' (a single '|' only separates a match arm's patterns)")]
  [InlineData("(1, 2) -> (a, b) | c", "unexpected '|': write '||' for 'or' (a single '|' only separates a match arm's patterns)")]
  [InlineData("(1, 2) -> (a | b, c)", "only names, '_' and tuples of them take a tuple apart here; use a match for anything else")]
  [InlineData("x >> match { A | { 0 } }", "expected a pattern: a case, a literal, a list, a name or '_'")]
  public void AMisplacedBar_IsAnError(string source, string message)
  {
    Assert.Contains(message, Pipeline.Parse(source).Diagnostics.Select(d => d.Message));
  }

  // Running

  private const string Shapes = """
    enum Shape { Circle(radius: int), Square(side: int), Rect(width: int, height: int), Dot }
    fn size(s: Shape): int {
      s >> match {
        Circle(radius: n) | Square(side: n) { n }
        Rect(width: w, height: h) { w * h }
        Dot { 0 }
      }
    }

    """;

  [Theory]
  [InlineData("Circle(radius: 2)", "2")]
  [InlineData("Square(side: 3)", "3")]
  [InlineData("Rect(width: 4, height: 5)", "20")]
  [InlineData("Dot", "0")]
  public void AName_IsBoundByWhicheverAlternativeFits(string shape, string expected)
  {
    Assert.Equal(expected + "\n", Run(Shapes + shape + " >> size >> print"));
  }

  [Fact]
  public void Alternatives_AreTriedInOrder()
  {
    // both alternatives fit [1, 2]; the first binds n
    const string source = """
      [1, 2] >> match {
        [n, 2] | [1, n] { n }
        _ { 0 }
      } >> print
      """;

    Assert.Equal("1\n", Run(source));
  }

  [Fact]
  public void LiteralAlternatives_AreTheirArmsKeysInTheJumpTable()
  {
    const string source = """
      fn kind(n: int): string {
        n >> match {
          1 | 2 | 3 { "small" }
          4 | 5 { "medium" }
          10 | 20 { "round" }
          _ { "other" }
        }
      }
      [1, 3, 4, 5, 10, 20, 7] >> std.lists.map(kind) >> print
      """;

    Assert.Contains("arms 7", Pipeline.Compile(source).Disassembly);
    Assert.Equal("[\"small\", \"small\", \"medium\", \"medium\", \"round\", \"round\", \"other\"]\n", Run(source));
  }

  [Fact]
  public void CaseAlternatives_BindingDifferentPlaces_AreInTheJumpTableToo()
  {
    // each alternative's key jumps to code taking its own value for the name
    const string source = """
      enum E { A(int), B(string, int), C, D }
      fn n(e: E): int {
        e >> match {
          A(x) | B(_, x) { x }
          C { 0 }
          D { -1 }
        }
      }
      [A(1), B("b", 2), C, D] >> std.lists.map(n) >> print
      """;

    Assert.Contains("arms 4", Pipeline.Compile(source).Disassembly);
    Assert.Equal("[1, 2, 0, -1]\n", Run(source));
  }

  [Fact]
  public void NestedAlternatives_Run()
  {
    const string source = """
      enum Method { Get, Head, Post, Delete }
      fn route(method: Method, path: [string]): string {
        (method, path) >> match {
          (Get | Head, []) { "home" }
          (Get | Head, ["articles", ..] | ["authors", _]) { "app" }
          (Post | Delete, ["articles", id]) { "change {id}" }
          _ { "404" }
        }
      }
      route(Head, []) >> print
      route(Get, ["authors", "ada"]) >> print
      route(Head, ["articles", "a", "b"]) >> print
      route(Delete, ["articles", "7"]) >> print
      route(Post, ["authors", "ada"]) >> print
      """;

    Assert.Equal("home\napp\napp\nchange 7\n404\n", Run(source));
  }

  [Fact]
  public void NoneAmongAlternatives_NarrowsLaterArms()
  {
    const string source = """
      fn word(t: string?): string {
        t >> match {
          none | "" { "empty" }
          w { w ++ "!" }
        }
      }
      [none, "", "a"] >> std.lists.map(word) >> print
      """;

    Assert.Equal("[\"empty\", \"empty\", \"a!\"]\n", Run(source));
  }

  // Checking

  [Fact]
  public void EveryAlternative_BindsTheSameNames()
  {
    const string source = """
      enum E { A(int), B(int), C, D }
      fn f(e: E): int {
        e >> match {
          A(x) | C { 1 }
          D | B(y) { 2 }
          _ { 3 }
        }
      }
      """;

    var errors = Errors(source);
    Assert.Contains("this alternative doesn't bind 'x', which the first one does", errors);
    Assert.Contains("'y' isn't bound by the first alternative", errors);
  }

  [Fact]
  public void ANameOfDifferentTypes_IsAnError()
  {
    const string source = """
      enum E { A(int), B(string) }
      fn f(e: E): int {
        e >> match { A(x) | B(x) { 1 } }
      }
      """;

    var error = Assert.Single(Pipeline.Compile(source).Diagnostics);
    Assert.Equal("'x' is string here, but int in the first alternative", error.Message);
    Assert.Equal("'x' is int here", Assert.Single(error.RelatedLabels).Text);
  }

  [Fact]
  public void ANameBoundTwiceInOneAlternative_IsAnError()
  {
    Assert.Contains("'a' is bound twice in this pattern",
      Errors("(1, 2) >> match { (a, a) | (a, _) { a } }"));
  }

  [Fact]
  public void AlternativesCover_AsArmsWould()
  {
    const string source = """
      enum E { A, B, C }
      fn f(e: E): int { e >> match { A | B { 1 } } }
      """;

    Assert.Contains("this match doesn't cover C", Errors(source));
    Assert.Empty(Errors("enum E { A, B, C }\nfn f(e: E): int { e >> match { A | B { 1 } C { 2 } } }"));
  }

  [Fact]
  public void NestedAlternatives_Cover()
  {
    Assert.Empty(Errors("fn f(p: (bool, bool)): int { p >> match { (true | false, true) { 1 } (_, false) { 2 } } }"));
    Assert.Contains("this match doesn't cover (true, false) and (false, false)",
      Errors("fn f(p: (bool, bool)): int { p >> match { (true | false, true) { 1 } } }"));
  }

  [Fact]
  public void AnAlternativeAlreadyCovered_IsAWarning()
  {
    var warnings = Warnings("fn _f(n: int): int { n >> match { 1 { 0 } 2 | 1 | 3 { 1 } _ { 2 } } }");

    Assert.Equal(["this alternative is never reached: the patterns before it already cover what it matches"],
      warnings);
  }

  [Fact]
  public void AnArmWhoseEveryAlternativeIsCovered_IsReportedAsAnArm()
  {
    var warnings = Warnings("enum E { A, B }\nfn _f(e: E): int { e >> match { A { 0 } B { 1 } A | B { 2 } } }");

    Assert.Equal(["this arm is never reached: the arms above already cover what it matches"], warnings);
  }

  [Fact]
  public void TooManyAlternatives_AreAnError()
  {
    // 2^9 = 512 patterns once spread out
    var tuple = string.Join(", ", Enumerable.Repeat("true | false", 9));
    var source = $"fn f(t: ({string.Join(", ", Enumerable.Repeat("bool", 9))})): int {{ t >> match {{ ({tuple}) {{ 1 }} }} }}";

    Assert.Contains("this pattern stands for more than 256 patterns once its '|'s are spread out", Errors(source));
  }

  // The editor

  [Fact]
  public void AName_InEveryAlternative_IsOneSymbol()
  {
    const string source = """
      enum E { A(int), B(int) }
      fn f(e: E): int { e >> match { A(x) | B(x) { x } } }
      f(A(1)) >> print
      """;

    var symbols = Pipeline.Analyze(source).Symbols.Where(s => s.Name == "x").ToList();

    Assert.Equal(3, symbols.Count);
    Assert.Single(symbols.Select(s => s.Definition).Distinct());
    Assert.Empty(Warnings(source));
  }

  [Fact]
  public void AnOrPattern_Formats()
  {
    const string source = "x >> match {\n  A|B { 0 }\n  C\n  |D { 1 }\n}\n";

    Assert.Equal("x >> match {\n  A | B { 0 }\n  C\n    | D { 1 }\n}\n", Pipeline.Format(source).Text);
  }
}

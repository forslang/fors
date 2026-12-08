using Fors.Syntax;

namespace Fors.Tests;

// A parameter written as a tuple, `fn((id, count)) { … }`, takes the tuple
// apart as it comes in, with names, `_` and tuples of them, as `-> (a, b)`
// does; in a lambda its type may be left out, in a declared function it is
// written, `fn total((a, b): (int, int)): int`.
public class TupleParameterTests
{
  private static string Parsed(string source) => Printer.Print(Pipeline.Parse(source).Program);

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static string[] Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => d.MessageWithHint)];

  private static string[] Warnings(string source) =>
    [.. Pipeline.Compile(source).Warnings.Select(d => d.Message)];

  [Theory]
  [InlineData("fn((a, b)) { a } -> f", "(-> (lambda (((a b) _)) _ (block a)) f)")]
  [InlineData("fn((a, (b, _)): (int, (int, int))): int { a + b } -> f",
    "(-> (lambda (((a (b _)) (int, (int, int)))) int (block (+ a b))) f)")]
  [InlineData("fn f(x: int, (a, b): (int, int)): int { x + a + b }",
    "(fn f ((x int) ((a b) (int, int))) int (block (+ (+ x a) b)))")]
  public void ATupleParameter_ParsesAsWritten(string source, string expected)
  {
    Assert.Equal(expected, Parsed(source));
  }

  [Fact]
  public void ALambda_TakesItsTupleApart_WithTheTypeFromTheCall()
  {
    Assert.Equal("[(\"a\", 3), (\"c\", 2), (\"b\", 1)]\n", Run("""
      use std.lists
      use std.maps
      ["a": 3, "b": 1, "c": 2] >> maps.entries >> lists.sort_by(fn((_, count)) { -count }) >> print
      """));
    Assert.Equal("[\"one=1\", \"two=2\"]\n",
      Run("[(1, \"one\"), (2, \"two\")] >> std.lists.map(fn((n, word)) { \"{word}={n}\" }) >> print"));
  }

  [Fact]
  public void DeclaredFunctions_AndLocalOnes_TakeTuplesApart()
  {
    Assert.Equal("10\n9\n", Run("""
      fn total((a, b): (int, int), (c, (d, _)): (int, (int, string))): int { a + b + c + d }
      total((1, 2), (3, (4, "x"))) >> print
      fn outer(): int {
        fn sum((x, y): (int, int)): int {
          if x == 0 { y } else { sum((x - 1, y + 1)) }
        }
        sum((4, 5))
      }
      outer() >> print
      """));
  }

  [Fact]
  public void GenericFunctions_TakeTuplesApart()
  {
    Assert.Equal("(\"a\", 1)\n", Run("fn swap[A, B]((a, b): (A, B)): (B, A) { (b, a) }\nswap((1, \"a\")) >> print"));
  }

  [Fact]
  public void ALambdaInside_CopiesTheNames()
  {
    Assert.Equal("[11, 12]\n", Run("""
      fn adders((a, _): (int, string)): [fn(int): int] { [fn(n) { n + a }, fn(n) { n + a + 1 }] }
      adders((10, "x")) >> std.lists.map(fn(f) { f(1) }) >> print
      """));
  }

  [Fact]
  public void ATraitsDefault_AndAnImpl_TakeTuplesApart()
  {
    Assert.Equal("3\n7\n", Run("""
      trait Sums {
        fn sum(value: Self, (a, b): (int, int)): int { a + b }
      }
      struct P { x: int }
      impl Sums for P {}
      struct Q { x: int }
      impl Sums for Q {
        fn sum(value: Q, (a, b): (int, int)): int { value.x + a + b }
      }
      P(x: 0) >> sum((1, 2)) >> print
      Q(x: 4) >> sum((1, 2)) >> print
      """));
  }

  [Theory]
  [InlineData("fn((a, b)) { a } -> f", "can't infer the type of '(a, b)' (write it as '(a, b): type')")]
  [InlineData("fn f((a, b): int): int { a }", "expected a tuple of 2 items, found int")]
  [InlineData("fn f((a, b): (int, int, int)): int { a }",
    "this (int, int, int) has 3 items, but the pattern takes apart 2")]
  [InlineData("fn f((a, 1): (int, int)): int { a }",
    "only names, '_' and tuples of them take a tuple apart here; use a match for anything else")]
  [InlineData("native fn f((a, b): (int, int)): int",
    "only a function with a body takes a tuple apart in its parameters; give the parameter a name")]
  [InlineData("trait T { fn f(value: Self, (a, b): (int, int)): int }",
    "only a function with a body takes a tuple apart in its parameters; give the parameter a name")]
  [InlineData("fn f((a, b)): int { a }", "expected ':' after the parameter's tuple")]
  public void Mistakes_AreReported(string source, string message)
  {
    Assert.Contains(message, Errors(source));
  }

  [Fact]
  public void AnUnusedName_Warns_AndUnderscoreLeavesOneOut()
  {
    Assert.Equal(["'b' is never used"], Warnings("fn f((a, b): (int, int)): int { a }\nf((1, 2)) >> print"));
    Assert.Empty(Warnings("fn f((a, _): (int, int)): int { a }\nf((1, 2)) >> print"));
  }

  // The editor sees the names in the pattern, not the hidden parameter.
  [Fact]
  public void TheEditor_SeesTheNames()
  {
    const string source = "fn f((a, b): (int, string)): int { a }\nf((1, \"x\")) >> print";
    var analysis = Pipeline.Analyze(source);

    Assert.DoesNotContain(analysis.Symbols, s => s.Name.StartsWith(ParameterDeclaration.HiddenPrefix));
    Assert.DoesNotContain(analysis.Locals, l => l.Name.StartsWith(ParameterDeclaration.HiddenPrefix));
    Assert.Equal("string", analysis.Symbols.First(s => s.Name == "b").Type);
    Assert.Equal(2, analysis.Symbols.Count(s => s.Name == "a"));
  }

  // A binding if takes the value apart the same way, `if x -> (a, b) { … }`.
  [Fact]
  public void ABindingIf_ParsesItsTupleAsWritten()
  {
    Assert.Equal("(if (-> x (a (b _))) (block a) (block 0))", Parsed("if x -> (a, (b, _)) { a } else { 0 }"));
  }

  [Fact]
  public void ABindingIf_TakesItsTupleApart()
  {
    Assert.Equal("b 5\nempty\nnext 3\n", Run("""
      fn best(xs: [(string, int)]): (string, int)? { xs >> std.lists.max_by(fn((_, n)) { n }) }
      if [("a", 1), ("b", 5)] >> best -> (name, score) { "{name} {score}" >> print } else { "none" >> print }
      if [] >> best -> (name, _) { name >> print } else { "empty" >> print }
      [2: (3, "c")] -> m
      if m >> get(1) -> (n, _) { n >> print } else m >> get(2) -> (n, _) { "next {n}" >> print }
      """));
  }

  [Fact]
  public void ABindingIfsNames_AreOnlyInTheThenBranch()
  {
    Assert.Contains("'a' is not defined", Errors("if (1, 2) -> (a, b) { a + b } else { a } -> x\nx >> print"));
  }

  [Fact]
  public void ABindingIf_NeedsATupleOfTheRightSize()
  {
    Assert.Contains("this (int, int) has 2 items, but the pattern takes apart 3",
      Errors("fn f(p: (int, int)?): int { if p -> (a, b, c) { a } else { 0 } }\nf(none) >> print"));
  }

  [Fact]
  public void ABindingIfsUnusedName_Warns_AndItsHiddenNameDoesnt()
  {
    Assert.Equal(["'b' is never used"],
      Warnings("fn f(p: (int, int)?): int { if p -> (a, b) { a } else { 0 } }\nf(none) >> print"));
  }
}

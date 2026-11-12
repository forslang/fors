using Fors.Syntax;

namespace Fors.Tests;

// Tuples: `(1, "a")`, a fixed number of values side by side, typed
// `(int, string)`; an item read as `pair.0`; taken apart with `-> (a, b)`,
// `=> (a, b)`, `for (k, v)`, `then (a, b)` and in match patterns; and the
// fan-out stage `x >> (f, g)`, which gives each stage the value.
public class TupleTests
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

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  // Parsing.

  [Theory]
  [InlineData("(1, \"a\") -> p", "(-> (tuple 1 \"a\") p)")]
  [InlineData("(1, (2, 3),) -> p", "(-> (tuple 1 (tuple 2 3)) p)")]
  [InlineData("(1) -> p", "(-> (paren 1) p)")]
  [InlineData("p.0 -> x", "(-> (. p 0) x)")]
  [InlineData("p.1.0 -> x", "(-> (. (. p 1) 0) x)")]
  [InlineData("p -> (a, b)", "(-> p (a b))")]
  [InlineData("p -> mut (a, (b, _))", "(-> p mut (a (b _)))")]
  [InlineData("(b, a) => (a, b)", "(=> (tuple b a) (a b))")]
  [InlineData("m >> for (k, v) { v } -> x", "(-> (for (k v) m (block v)) x)")]
  [InlineData("p >> then (a, b) { a } -> x", "(-> (then (a b) p (block a)) x)")]
  [InlineData("p >> match { (0, y) { y } _ { 0 } } -> x", "(-> (match p ((0 y) (block y)) (_ (block 0))) x)")]
  [InlineData("xs >> (min, max) -> (a, b)", "(-> (fan xs (call min _) (call max _)) (a b))")]
  [InlineData("xs >> (f(1), for x { x }) -> t", "(-> (fan xs (call f _ 1) (for x _ (block x))) t)")]
  public void Tuples_Parse(string source, string expected)
  {
    Assert.Equal(expected, Parsed(source));
  }

  [Theory]
  [InlineData("fn f(p: (int, string)): (int, [string]) { p }", "(int, string)")]
  [InlineData("fn f(p: ((int, int), bool)) { }", "((int, int), bool)")]
  [InlineData("fn f(p: (fn(int): int)?) { }", "(fn(int): int)?")]
  [InlineData("fn f(p: (int)) { }", "int")]
  public void TupleTypes_Parse(string source, string type)
  {
    var parameter = Assert.Single(Assert.Single(Pipeline.Parse(source).Program.Functions).Parameters);

    Assert.Equal(type, Printer.Print(parameter.Type));
  }

  [Theory]
  [InlineData("(1,) -> p", "a tuple holds two values or more; '(x)' is just x")]
  [InlineData("fn f(p: (int,)) { }", "a tuple type holds two types or more")]
  [InlineData("p -> (a, Some(b))", "only names, '_' and tuples of them take a tuple apart here; use a match for anything else")]
  [InlineData("p -> (a, 1)", "only names, '_' and tuples of them take a tuple apart here; use a match for anything else")]
  public void ABrokenTuple_IsAnError(string source, string message)
  {
    Assert.Contains(message, Pipeline.Parse(source).Diagnostics.Select(d => d.Message));
  }

  // Types.

  [Theory]
  [InlineData("(1, \"a\") -> p", "p", "(int, string)")]
  [InlineData("(1, \"a\") -> p\np.1 -> s", "s", "string")]
  [InlineData("(1, (true, \"a\")) -> p\np.1.0 -> b", "b", "bool")]
  [InlineData("(1, \"a\") -> (n, s)", "n", "int")]
  [InlineData("(1, \"a\") -> (n, s)", "s", "string")]
  [InlineData("[\"a\": 1] >> std.maps.entries -> e", "e", "[(string, int)]")]
  [InlineData("[\"a\": 1] >> std.maps.entries >> for (k, v) { v } -> vs", "vs", "[int]")]
  [InlineData("[3, 1] >> (std.lists.min, std.lists.max) -> t", "t", "(int?, int?)")]
  [InlineData("[(1, none), (none, \"a\")] -> ps", "ps", "[(int?, string?)]")]
  [InlineData("fn swap[A, B](p: (A, B)): (B, A) { (p.1, p.0) }\n(1, \"a\") >> swap -> q", "q", "(string, int)")]
  public void Tuples_HaveTypes(string source, string name, string type)
  {
    Assert.Equal(type, TypeOf(source, name));
  }

  [Theory]
  [InlineData("(1, 2) -> p\np.2 >> print", "(int, int) has no item 2 (its items are .0, .1)")]
  [InlineData("5 -> n\nn.0 >> print", "int is not a tuple, so it has no item 0")]
  [InlineData("(1, 2, 3) -> (a, b)\na + b >> print", "this (int, int, int) has 3 items, but the pattern takes apart 2")]
  [InlineData("5 -> (a, b)\na + b >> print", "expected a tuple of 2 items, found int")]
  [InlineData("fn f(): (int, string) { (1, 2) }\nf() >> print", "expected (int, string), found (int, int)")]
  [InlineData("(1, \"a\") >> match { (x, 1) { x } _ { 0 } } >> print", "expected string, found int")]
  [InlineData("5 >> match { (x, _) { x } _ { 0 } } >> print", "expected int, found a tuple")]
  [InlineData("[1] >> for (a, b) { a } >> print", "expected a tuple of 2 items, found int")]
  [InlineData("(1, 2) -> mut (a, b)\n(\"x\", 2) => (a, b)\na >> print", "expected int, found string")]
  public void AMisusedTuple_IsAnError(string source, string message)
  {
    Assert.Contains(message, Errors(source));
  }

  [Fact]
  public void AssigningToNamesTakenFromATuple_NeedsMut()
  {
    var error = Assert.Single(Pipeline.Compile("(1, 2) -> (a, b)\n3 => a\nb >> print").Diagnostics);

    Assert.Equal("'a' is not mutable", error.Message);
    Assert.Equal("'a' is taken from a tuple here", Assert.Single(error.RelatedLabels).Text);
    Assert.Equal(["bind the tuple with '-> mut (…)' to change the names taken from it"], error.NoteLines);
    Assert.Empty(error.FixList);
  }

  [Fact]
  public void ALambdaInATuple_IsInferredFromItsType()
  {
    Assert.Equal("6\n", Run("fn apply(p: (fn(int): int, int)): int { p.0(p.1) }\n(fn(x) { x * 2 }, 3) >> apply >> print"));
  }

  // Running.

  [Fact]
  public void Tuples_PrintAsWritten()
  {
    Assert.Equal("(1, \"a\", [true], (none, 2))\n", Run("(1, \"a\", [true], (none, 2)) >> print"));
  }

  [Fact]
  public void Tuples_CompareByTheirItems_AndAreMapKeys()
  {
    const string source = """
      ((1, "a") == (1, "a")) >> print
      ((1, "a") != (1, "b")) >> print
      [(1, 2): "x", (0, 5): "y", (1, 0): "z"] -> grid
      grid >> print
      grid >> get((1, 2)) >> print
      """;

    Assert.Equal("true\ntrue\n[(0, 5): \"y\", (1, 0): \"z\", (1, 2): \"x\"]\nx\n", Run(source));
  }

  [Fact]
  public void Items_AreReadByTheirPlace()
  {
    Assert.Equal("1\na\nfalse\n", Run("(1, (\"a\", false)) -> p\np.0 >> print\np.1.0 >> print\np.1.1 >> print"));
  }

  [Fact]
  public void ABind_TakesATupleApart_AtTheTopLevel_AndInABlock()
  {
    const string source = """
      (1, ("a", true)) -> (n, (s, b))
      "{n} {s} {b}" >> print
      fn f(): int {
        (2, 3) -> (x, _)
        (x, 4) -> (y, z)
        y + z
      }
      f() >> print
      """;

    Assert.Equal("1 a true\n6\n", Run(source));
  }

  [Fact]
  public void AnAssign_ComputesTheWholeTupleFirst()
  {
    const string source = """
      0 -> mut a
      1 -> mut b
      0..10 >> for _ { (b, a + b) => (a, b) }
      a >> print
      fn swap(): string {
        "x" -> mut p
        "y" -> mut q
        (q, p) => (p, q)
        p ++ q
      }
      swap() >> print
      """;

    Assert.Equal("55\nyx\n", Run(source));
  }

  [Fact]
  public void MutNamesTakenFromATuple_CanChange()
  {
    Assert.Equal("11 2\n", Run("(1, 2) -> mut (a, b)\na + 10 => a\n\"{a} {b}\" >> print"));
  }

  [Fact]
  public void AFor_AndAThen_TakeTheirValueApart()
  {
    const string source = """
      ["x": 1, "y": 2] >> std.maps.entries >> for (key, value) { "{key}={value}" } >> print
      [(1, (2, 3)), (4, (5, 6))] >> for (a, (b, c)) { if a > 1 { break a + b + c } else { a } } >> print
      (1, 2) >> then (x, y) { x + y } >> print
      """;

    Assert.Equal("[\"x=1\", \"y=2\"]\n[1, 15]\n3\n", Run(source));
  }

  [Fact]
  public void AForWithATuple_CanContinueAndBreak_WithoutLeavingValuesBehind()
  {
    const string source = """
      0 -> mut total
      0..1000 >> for i { (i, i * 2) } >> for (a, b) {
        if a % 2 == 0 { continue }
        if a > 990 { break }
        a + b + total => total
      }
      total >> print
      """;

    Assert.Equal("735075\n", Run(source));
  }

  [Fact]
  public void AMatch_TakesATupleApart()
  {
    const string source = """
      fn describe(p: (int, int)): string {
        p >> match {
          (0, 0) { "origin" }
          (0, _) { "on the y axis" }
          (x, 0) { "on the x axis at {x}" }
          (x, y) { "at {x}, {y}" }
        }
      }
      [(0, 0), (0, 5), (3, 0), (1, 2)] >> for q { q >> describe } >> print
      Ok((1, "a")) >> match { Ok((n, s)) { "{n}{s}" } Err(_) { "" } } >> print
      """;

    Assert.Equal("[\"origin\", \"on the y axis\", \"on the x axis at 3\", \"at 1, 2\"]\n1a\n", Run(source));
  }

  [Fact]
  public void AMatchWithoutATupleThatFitsAnything_NeedsARestArm()
  {
    Assert.Contains("this match doesn't cover every (int, int) (add a '_ { … }' arm for the rest)",
      Errors("(1, 2) >> match { (0, y) { y } (x, 1) { x } } >> print"));
  }

  [Fact]
  public void AFanOut_GivesEachStageTheValue_ComputedOnce()
  {
    const string source = """
      use std.lists
      fn noisy(): [int] {
        "computed" >> print
        [5, 2, 9]
      }
      noisy() >> (lists.min, lists.max, lists.sum, length, then xs { xs >> length > 2 }) -> (low, high, total, n, many)
      "{low ?? 0} {high ?? 0} {total} {n} {many}" >> print
      """;

    Assert.Equal("computed\n2 9 16 3 true\n", Run(source));
  }

  [Fact]
  public void AFanOutStage_CanTakeThePlaceholder()
  {
    Assert.Equal("(6, 1)\n", Run("fn sub(a: int, b: int): int { a - b }\n3 >> (sub(9, _), sub(_, 2)) >> print"));
  }

  [Fact]
  public void Tuples_RunTheSame_FromABuiltFile()
  {
    const string source = """
      [(1, "a"), (2, "b")] >> for (n, s) { "{s}{n}" } -> xs
      xs >> (length, then ys { ys }) -> (count, items)
      (count, items >> get(0) ?? "") >> print
      0 -> mut a
      1 -> mut b
      (b, a + b) => (a, b)
      (a, b).1 >> print
      """;
    var built = Pipeline.Build(source, "tuples.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal(Run(source), output.ToString());
  }
}

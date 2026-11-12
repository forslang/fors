using Fors.Checking;

namespace Fors.Tests;

// Optional types: `int?` is an int or none. A plain value or none fits it,
// but it doesn't fit a plain int, so the none has to be dealt with: `??`
// gives a fallback, a check such as `if x != none` (or a guard that
// returns) narrows it to the plain type, and `?>>` runs a pipe stage only
// on a value. Binds may say their type: `none -> mut best: int?`.
public class OptionalTypeTests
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

  private static Diagnostic[] Errors(string source) => [.. Pipeline.Compile(source).Diagnostics];

  private static void AssertClean(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    Assert.Empty(Errors(source));
  }

  private static void AssertError(string source, string message, string covered)
  {
    var error = Assert.Single(Errors(source));

    Assert.Equal((message, covered), (error.Message, source[error.Span.Start.Index..error.Span.End.Index]));
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  // Parsing

  [Theory]
  [InlineData("fn f(x: int?) { }", "(fn f ((x int?)) none (block))")]
  [InlineData("fn f(x: [int?]) { }", "(fn f ((x [int?])) none (block))")]
  [InlineData("fn f(x: [int]?) { }", "(fn f ((x [int]?)) none (block))")]
  [InlineData("fn f(x: [string: int?]) { }", "(fn f ((x [string: int?])) none (block))")]
  [InlineData("fn f(x: fn(int): int?) { }", "(fn f ((x fn(int): int?)) none (block))")]
  [InlineData("fn f(x: fn(int)?) { }", "(fn f ((x (fn(int))?)) none (block))")]
  [InlineData("none -> mut best: int?", "(-> none mut best int?)")]
  [InlineData("1 -> x: int", "(-> 1 x int)")]
  [InlineData("a ?? 0", "(?? a 0)")]
  [InlineData("a ?? 0 >> print", "(call print (?? a 0))")]
  [InlineData("xs >> get(0) ?? 0 >> f", "(call f (?? (call get xs 0) 0))")]
  [InlineData("a ?? b ?? c", "(?? (?? a b) c)")]
  [InlineData("a ?? 0 == 1", "(== (?? a 0) 1)")]
  [InlineData("a ?>> f", "(?>> a (call f _))")]
  [InlineData("a ?>> f(1) >> g", "(call g (?>> a (call f _ 1)))")]
  [InlineData("a ?>> then n { n }", "(?>> a (then n _ (block n)))")]
  [InlineData("a ?>> for n { n }", "(?>> a (for n _ (block n)))")]
  [InlineData("a\n  ?>> f\n  ?? 0", "(?? (?>> a (call f _)) 0)")]
  public void OptionalSyntax_Parses(string source, string expected)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(expected, Fors.Syntax.Printer.Print(parsed.Program).Trim());
  }

  // The types

  [Fact]
  public void Optional_IsNormalized()
  {
    Assert.Equal(new OptionalTypeSymbol(TypeSymbol.Int), TypeSymbol.Optional(TypeSymbol.Optional(TypeSymbol.Int)));
    Assert.Equal(TypeSymbol.None, TypeSymbol.Optional(TypeSymbol.None));
    Assert.Equal(TypeSymbol.Unknown, TypeSymbol.Optional(TypeSymbol.Unknown));
    Assert.Equal(TypeSymbol.None, TypeSymbol.Optional(TypeSymbol.Never));
    Assert.Equal("int?", TypeSymbol.Optional(TypeSymbol.Int).ToString());
    Assert.Equal("(fn(int): int)?",
      TypeSymbol.Optional(new FunctionTypeSymbol([TypeSymbol.Int], TypeSymbol.Int)).ToString());
  }

  [Theory]
  [InlineData("1 -> x: int?", true)]
  [InlineData("none -> x: int?", true)]
  [InlineData("[1, none] -> x: [int?]", true)]
  [InlineData("[] -> x: [int]?", true)]
  [InlineData("none -> x: [int]?", true)]
  [InlineData("\"a\" -> x: int?", false)]
  [InlineData("none -> a: int?\na -> b: int", false)]
  [InlineData("[1] -> a: [int?]\na -> b: [int]", false)]
  public void WhatFitsAnOptional(string source, bool fits)
  {
    Assert.Equal(fits, Errors(source).Length == 0);
  }

  [Theory]
  [InlineData("none -> a: int?\na + 1", "expected int, found int?", "a")]
  [InlineData("none -> s: string?\ns >> std.strings.trim", "expected string, found string?", "s")]
  [InlineData("\"a\" -> x: int", "expected int, found string", "\"a\"")]
  [InlineData("if true { 1 } -> n\nn + 1", "expected int, found int?", "n")]
  public void AnOptional_CantStandInForItsType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("if true { 1 } else { none } -> x", "int?")]
  [InlineData("if true { none } else { 1 } -> x", "int?")]
  [InlineData("if true { 1 } -> x", "int?")]
  [InlineData("[1, none, 3] -> x", "[int?]")]
  [InlineData("[none, \"a\"] -> x", "[string?]")]
  [InlineData("[\"k\": 1, \"j\": none] -> x", "[string: int?]")]
  [InlineData("none -> mut x: int?", "int?")]
  [InlineData("none -> mut x", "unknown")]
  public void NoneNextToAValue_MakesItOptional(string source, string type)
  {
    AssertClean(source);
    Assert.Equal(type, TypeOf(source, "x"));
  }

  [Theory]
  [InlineData("none -> a: int?\n(a == none) >> print")]
  [InlineData("none -> a: int?\n(none != a) >> print")]
  [InlineData("none -> a: int?\n(a == 1) >> print")]
  public void AnOptional_ComparesWithNoneAndItsType(string source)
  {
    AssertClean(source);
  }

  // ??

  [Theory]
  [InlineData("none -> a: int?\na ?? 0 -> x", "int")]
  [InlineData("none -> a: int?\nnone -> b: int?\na ?? b -> x", "int?")]
  [InlineData("none -> a: int?\na ?? none -> x", "int?")]
  [InlineData("none -> a: int?\nnone -> b: int?\na ?? b ?? 0 -> x", "int")]
  [InlineData("none ?? \"x\" -> x", "string")]
  public void Fallback_GivesThePlainType(string source, string type)
  {
    AssertClean(source);
    Assert.Equal(type, TypeOf(source, "x"));
  }

  [Fact]
  public void AFallbackOfTheWrongType_IsAnError()
  {
    AssertError("none -> a: int?\na ?? \"x\" -> b", "expected int, found string", "\"x\"");
  }

  [Fact]
  public void AFallbackForAPlainValue_IsAWarning()
  {
    var warning = Assert.Single(Pipeline.Compile("5 ?? 0 -> _b").Warnings);

    Assert.Equal("the fallback is never used: the value is never none", warning.Message);
  }

  [Theory]
  [InlineData("none -> a: int?\na ?? 7 >> print", "7")]
  [InlineData("3 -> a: int?\na ?? 7 >> print", "3")]
  [InlineData("none -> a: int?\nnone -> b: int?\na ?? b ?? 9 >> print", "9")]
  [InlineData("[1, none, 3] >> for x { x ?? 0 } >> print", "[1, 0, 3]")]
  public void Fallback_Runs(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run(source));
  }

  // The fallback only runs when it is needed.
  [Fact]
  public void Fallback_ShortCircuits()
  {
    const string source = """
      fn loud(): int {
        "fallback ran" >> print
        0
      }
      2 -> a: int?
      (a ?? loud()) >> print
      none -> b: int?
      (b ?? loud()) >> print
      """;

    Assert.Equal("2\nfallback ran\n0\n", Run(source));
  }

  // Narrowing

  [Theory]
  [InlineData("fn f(x: int?): int { if x != none { x + 1 } else { 0 } }")]
  [InlineData("fn f(x: int?): int { if none != x { x + 1 } else { 0 } }")]
  [InlineData("fn f(x: int?): int { if x == none { 0 } else { x + 1 } }")]
  [InlineData("fn f(x: int?): int { if !(x == none) { x + 1 } else { 0 } }")]
  [InlineData("fn f(x: int?): int { if (x != none) { x + 1 } else { 0 } }")]
  [InlineData("fn f(a: int?, b: int?): int { if a != none && b != none { a + b } else { 0 } }")]
  [InlineData("fn f(a: int?): bool { a != none && a > 2 }")]
  [InlineData("fn f(a: int?): bool { a == none || a > 2 }")]
  [InlineData("fn f(x: int?): int { if x == none { return 0 }\nx + 1 }")]
  [InlineData("fn f(x: int?): int { if x == none { \"no\" >> todo }\nx + 1 }")]
  [InlineData("fn f(x: int?): int { if x != none { } else { return 0 }\nx + 1 }")]
  [InlineData("fn f(xs: [int?]): [int] { xs >> for x { if x == none { continue }\nx * 2 } }")]
  [InlineData("fn f(x: int?): int { if x == none { return 0 } else { 1 }\nx + 1 }")]
  public void ACheckForNone_NarrowsTheName(string source)
  {
    AssertClean(source);
  }

  [Theory]
  [InlineData("fn f(x: int?): int { if x != none { 0 } else { x + 1 } }", "x")]
  [InlineData("fn f(a: int?, b: int?): int { if a != none || b != none { a + 1 } else { 0 } }", "a")]
  [InlineData("fn f(x: int?): int { if x == none { 0 }\nx + 1 }", "x")]
  [InlineData("fn f(x: int?): int {\n  { if x == none { return 0 } }\n  x + 1\n}", "x")]
  public void WithoutProof_TheNameStaysOptional(string source, string covered)
  {
    AssertError(source, "expected int, found int?", covered);
  }

  [Fact]
  public void HoverSeesTheNarrowedType()
  {
    var symbols = Pipeline.Analyze("fn f(x: int?): int { if x != none { x } else { 0 } }").Symbols
      .Where(s => s.Name == "x").Select(s => s.Type).ToList();

    Assert.Equal(["int?", "int?", "int"], symbols);
  }

  // A narrowed name is still the same variable for the unused-name warning.
  [Fact]
  public void ReadingANarrowedName_CountsAsAUse()
  {
    Assert.Empty(Pipeline.Compile("fn f(x: int?): int { if x != none { x } else { 0 } }\nf(1) >> print").Warnings);
  }

  // A mut variable stays narrowed until it may be none again.
  [Theory]
  [InlineData("fn f(x: int?): int {\n  x -> mut n\n  if n == none { return 0 }\n  n + 1 => n\n  n * 2\n}")]
  [InlineData("fn f(x: int?): int {\n  x -> mut n\n  if n == none { return 0 }\n  while n > 0 { n - 1 => n }\n  n\n}")]
  [InlineData("none -> mut best: int?\n[5, 2] >> for v { if best == none || v > best { v => best } }")]
  public void AMutVariable_StaysNarrowedThroughPlainAssignments(string source)
  {
    AssertClean(source);
  }

  [Theory]
  [InlineData("fn f(x: int?): int {\n  x -> mut n\n  if n == none { return 0 }\n  none => n\n  n + 1\n}", "n")]
  [InlineData("fn f(x: int?): int {\n  x -> mut n\n  if n == none { return 0 }\n  while n > 0 { none => n }\n  1\n}", "n")]
  [InlineData("fn f(x: int?, y: int?): int {\n  x -> mut n\n  if n == none { return 0 }\n  y => n\n  n + 1\n}", "n")]
  public void AMutVariable_AssignedNone_IsOptionalAgain(string source, string covered)
  {
    AssertError(source, "expected int, found int?", covered);
  }

  // A mut global a function assigns could change behind any call.
  [Fact]
  public void AMutGlobalAFunctionAssigns_IsNotNarrowed()
  {
    const string source = "none -> mut shared: int?\nfn reset() { none => shared }\n"
                          + "if shared != none { shared + 1 } else { 0 } -> _s\nreset()";

    AssertError(source, "expected int, found int?", "shared");
  }

  [Fact]
  public void AMutGlobalOnlyTheTopLevelAssigns_IsNarrowed()
  {
    AssertClean("none -> mut best: int?\n4 => best\nif best != none { best + 1 } else { 0 } >> print");
  }

  [Fact]
  public void Narrowing_Runs()
  {
    const string source = """
      fn twice(x: int?): int {
        if x == none { return 0 }
        x * 2
      }
      [4, none] >> for v { twice(v) } >> print
      """;

    Assert.Equal("[8, 0]\n", Run(source));
  }

  // ?>>

  [Theory]
  [InlineData("fn d(n: int): int { n * 2 }\nnone -> a: int?\na ?>> d -> x", "int?")]
  [InlineData("fn d(n: int): string { \"\" }\nnone -> a: int?\na ?>> d -> x", "string?")]
  [InlineData("fn d(n: int): int { n }\nnone -> a: int?\na ?>> d ?? 0 -> x", "int")]
  [InlineData("none -> a: int?\na ?>> then n { n + 1 } -> x", "int?")]
  public void AnOptionalPipe_IsOptional(string source, string type)
  {
    AssertClean(source);
    Assert.Equal(type, TypeOf(source, "x"));
  }

  [Fact]
  public void AnOptionalPipe_PassesThePlainValue()
  {
    AssertError("fn d(n: string): int { 1 }\nnone -> a: int?\na ?>> d", "expected string, found int", "a");
  }

  [Fact]
  public void AnOptionalPipeOnAPlainValue_IsAWarning()
  {
    var warning = Assert.Single(Pipeline.Compile("fn d(n: int): int { n }\n5 ?>> d -> _x").Warnings);

    Assert.Equal("'?>>' is not needed: the value is never none", warning.Message);
  }

  [Theory]
  [InlineData("3 -> a: int?\na ?>> double >> print", "6")]
  [InlineData("none -> a: int?\na ?>> double >> print", "none")]
  [InlineData("3 -> a: int?\na ?>> double ?>> double ?? 0 >> print", "12")]
  [InlineData("none -> a: int?\na ?>> double ?>> double ?? 0 >> print", "0")]
  [InlineData("2 -> a: int?\na ?>> then n { \"n = {n}\" } ?? \"none\" >> print", "n = 2")]
  [InlineData("none -> xs: [int]?\nxs ?>> for x { x } ?? [9] >> print", "[9]")]
  public void AnOptionalPipe_Runs(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"fn double(n: int): int {{ n * 2 }}\n{source}"));
  }

  [Fact]
  public void AnOptionalPipe_SkipsTheStageForNone()
  {
    const string source = """
      fn loud(n: int): int {
        "stage ran" >> print
        n
      }
      none -> a: int?
      a ?>> loud >> print
      """;

    Assert.Equal("none\n", Run(source));
  }

  [Fact]
  public void OptionalCode_RunsFromABuiltFile()
  {
    var built = Pipeline.Build("none -> a: int?\n(a ?? 4) >> print\n3 -> b: int?\nb ?>> std.math.abs >> print",
      "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("4\n3\n", output.ToString());
  }

  [Fact]
  public void TheNewJumps_AreInTheDisassembly()
  {
    var disassembly = Pipeline.Compile("none -> a: int?\na ?? 1 -> b\na ?>> std.math.abs -> c\n[b, c] >> print")
      .Disassembly;

    Assert.Contains("JumpIfNotNone", disassembly);
    Assert.Contains("JumpIfNone", disassembly);
  }

  // Generic functions see through optionals.
  [Fact]
  public void AGenericFunction_InfersThroughAnOptional()
  {
    const string source = "fn or_else[T](x: T?, fallback: T): T { x ?? fallback }\nnone -> a: int?\nor_else(a, 0) -> result";

    AssertClean(source);
    Assert.Equal("int", TypeOf(source, "result"));
  }
}

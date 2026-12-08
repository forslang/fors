using Fors.Cli;

namespace Fors.Tests;

// Warnings: problems that never stop a program. Unused names (faded in the
// editor), a `mut` variable only ever assigned, a bool computed by an
// operator and thrown away, and every todo call. They come from the type
// checker and are reported apart from the errors.
public class WarningTests
{
  private static IReadOnlyList<Diagnostic> Warnings(string source) => Pipeline.Compile(source).Warnings;

  private static string[] Messages(string source) => [.. Warnings(source).Select(w => w.Message)];

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static void AssertWarning(string source, string message, string covered)
  {
    var warning = Assert.Single(Warnings(source));

    Assert.Equal((message, covered), (warning.Message, Covered(source, warning.Span)));
    Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
  }

  // A built-in replaced by a function of the file's own

  [Fact]
  public void AFunctionWithABuiltinsName_IsAWarning()
  {
    AssertWarning("fn get(path: string): string { path }\nget(\"/\") >> print",
      "'get' replaces the built-in get in this file", "get");
  }

  [Fact]
  public void APubFunctionWithABuiltinsName_IsNoWarning()
  {
    Assert.Empty(Warnings("pub fn get(path: string): string { path }\nget(\"/\") >> print"));
  }

  [Fact]
  public void ACallNotFittingTheReplacement_SaysItReplacesTheBuiltin()
  {
    var error = Assert.Single(Pipeline.Compile("fn get(path: string): string { path }\n[\"a\": 1] >> get(\"a\") >> print").Diagnostics);

    Assert.Equal("'get' takes 1 argument, got 2", error.Message);
    Assert.Equal(["'get' here is the file's own function, which replaces the built-in get"], error.Notes);
  }

  // Unused names

  [Theory]
  [InlineData("1 -> x", "'x' is never used", "x")]
  [InlineData("{ 1 -> inner\n2 }", "'inner' is never used", "inner")]
  [InlineData("fn f(n: int): int { 1 }\nf(1) >> print", "'n' is never used", "n")]
  [InlineData("[1] >> for x { 1 } >> print", "'x' is never used", "x")]
  [InlineData("5 >> then n { 1 } >> print", "'n' is never used", "n")]
  [InlineData("[1] >> std.lists.map(fn(x: int): int { 1 }) >> print", "'x' is never used", "x")]
  [InlineData("use std.strings", "'strings' is never used", "strings")]
  [InlineData("use std.strings -> s", "'s' is never used", "s")]
  [InlineData("use std.strings.split", "'split' is never used", "split")]
  [InlineData("use std.strings.{split -> cut}", "'cut' is never used", "cut")]
  public void AnUnusedName_IsAWarning(string source, string message, string covered)
  {
    AssertWarning(source, message, covered);
  }

  [Fact]
  public void AnUnusedName_IsFadedAndSaysHowToSilenceIt()
  {
    var warning = Assert.Single(Warnings("1 -> count"));

    Assert.True(warning.Unnecessary);
    Assert.Equal("write '_count' if that's on purpose", warning.Hint);
  }

  [Theory]
  [InlineData("1 -> x\nx >> print")]
  [InlineData("1 -> limit\nfn f(): int { limit }\nf() >> print")]
  [InlineData("fn f(n: int): int { n }\nf(1) >> print")]
  [InlineData("[1] >> for x { x } >> print")]
  [InlineData("\" a \" >> std.strings.trim -> t >> print")]
  [InlineData("use std.strings\n\"a\" >> strings.trim >> print")]
  [InlineData("use std.strings -> s\n\"a\" >> s.trim >> print")]
  [InlineData("use std.strings.{trim}\n\"a\" >> trim >> print")]
  [InlineData("use std.strings.trim -> clean\n\"a\" >> clean >> print")]
  [InlineData("1 -> x\n\"{x}\" >> print")]
  public void AUsedName_IsNoWarning(string source)
  {
    Assert.Empty(Messages(source));
  }

  // A name starting with `_` is unused on purpose.
  [Theory]
  [InlineData("1 -> _x")]
  [InlineData("fn f(_n: int): int { 1 }\nf(1) >> print")]
  [InlineData("[1, 2] >> for _ { 0 } >> print")]
  [InlineData("fn _helper(): int { 1 }")]
  public void AnUnderscore_IsNoWarning(string source)
  {
    Assert.Empty(Messages(source));
  }

  // Functions: used when the top-level code reaches them, directly or
  // through other functions. Calling itself, or being called only by
  // another unused function, doesn't count.
  [Theory]
  [InlineData("fn helper(): int { 1 }", new[] { "helper" })]
  [InlineData("fn count(n: int): int { if n == 0 { 0 } else { count(n - 1) } }", new[] { "count" })]
  [InlineData("fn a(): int { b() }\nfn b(): int { 1 }", new[] { "a", "b" })]
  [InlineData("fn a(): int { b() }\nfn b(): int { a() }", new[] { "a", "b" })]
  [InlineData("fn a(): int { 1 }\nfn b(): int { 2 }\na() >> print", new[] { "b" })]
  public void AFunctionTheTopLevelCantReach_IsAWarning(string source, string[] names)
  {
    var warnings = Warnings(source);

    Assert.Equal(names.Select(n => $"'{n}' is never used"), warnings.Select(w => w.Message));
    Assert.All(warnings, w => Assert.True(w.Unnecessary));
    Assert.Equal(names, warnings.Select(w => Covered(source, w.Span)));
  }

  [Theory]
  [InlineData("fn a(): int { b() }\nfn b(): int { 1 }\na() >> print")]
  [InlineData("fn double(n: int): int { n * 2 }\n[1] >> std.lists.map(double) >> print")]
  [InlineData("fn double(n: int): int { n * 2 }\ndouble -> f\nf(1) >> print")]
  [InlineData("fn twice(n: int): int { n * 2 }\nfn(): int { twice(1) } -> f\nf() >> print")]
  [InlineData("fn helper(): int { 1 }\nif false { helper() } else { 0 } >> print")]
  [InlineData("fn fact(n: int): int { if n < 2 { 1 } else { n * fact(n - 1) } }\n5 >> fact >> print")]
  [InlineData("fn helper(): int { 1 }\n\"{helper()}\" >> print")]
  public void AFunctionTheTopLevelReaches_IsNoWarning(string source)
  {
    Assert.Empty(Messages(source));
  }

  // A mut variable that is only ever assigned does nothing.
  [Fact]
  public void AMutVariableOnlyAssigned_IsAWarning()
  {
    AssertWarning("0 -> mut total\n5 => total", "'total' is assigned but never read", "total");
  }

  // Reading it in its own update counts as a read (no flow analysis yet).
  [Fact]
  public void AMutVariableReadInItsOwnUpdate_IsNoWarning()
  {
    Assert.Empty(Messages("0 -> mut total\ntotal + 1 => total"));
  }

  // A rebinding's earlier value that nothing reads is unused.
  [Fact]
  public void AnEarlierBindingNothingReads_IsAWarning()
  {
    const string source = "1 -> x\n2 -> x\nx >> print";
    var warning = Assert.Single(Warnings(source));

    Assert.Equal(1, warning.Span.Start.Line);
  }

  // A thrown-away bool

  [Theory]
  [InlineData("1 -> a\na == 2", "a == 2")]
  [InlineData("true -> a\n!a", "!a")]
  [InlineData("1 -> a\n(a < 2)", "(a < 2)")]
  [InlineData("true -> a\n{ a && false\n1 } >> print", "a && false")]
  [InlineData("0 -> mut i\nwhile i < 2 { i + 1 => i\ni == 1 }", "i == 1")]
  [InlineData("fn f(x: int) { x == 1 }\nf(1)", "x == 1")]
  public void ABoolComputedAndDropped_IsAWarning(string source, string covered)
  {
    AssertWarning(source, "this bool is computed and thrown away", covered);
  }

  [Theory]
  [InlineData("fn f(x: int): bool { x == 1 }\nf(1) >> print")]
  [InlineData("1 -> a\n(a == 2) >> print")]
  [InlineData("[1] >> has(1)")]
  [InlineData("1 -> a\n[1] >> for x { x == a } >> print")]
  [InlineData("1 -> a\nif a == 1 { 2 } else { 3 } >> print")]
  public void ABoolThatIsUsedOrComesFromACall_IsNoWarning(string source)
  {
    Assert.Empty(Messages(source));
  }

  // The precedence pitfall gets an explanation.
  [Fact]
  public void AComparisonWithAPipeOnTheRight_IsExplained()
  {
    var warning = Assert.Single(Warnings("2 -> a\n[1] -> xs\na == xs >> length"));

    Assert.Contains("'>>' binds tighter than a comparison", Assert.Single(warning.NoteLines));
  }

  // todo

  [Theory]
  [InlineData("fn _f(): int { \"part 2\" >> todo }", "not implemented yet: part 2", "todo")]
  [InlineData("fn _f(): int { todo(\"parse\") }", "not implemented yet: parse", "todo")]
  [InlineData("fn _f(what: string): int { what >> todo }", "not implemented yet", "todo")]
  public void ATodoCall_IsAWarning(string source, string message, string covered)
  {
    AssertWarning(source, message, covered);
    Assert.False(Assert.Single(Warnings(source)).Unnecessary);
  }

  [Fact]
  public void AProgramsOwnTodo_IsNoWarning()
  {
    // the todo it replaces is warned of, its calls aren't
    Assert.Equal(["'todo' replaces the built-in todo in this file"], Messages("fn todo(x: int): int { x }\ntodo(1) >> print"));
  }

  // Warnings never stop a program

  [Fact]
  public void AProgramWithWarnings_StillRuns()
  {
    var output = new StringWriter { NewLine = "\n" };
    IReadOnlyList<Diagnostic> seen = [];

    var errors = Pipeline.Run("1 -> unused\n\"ran\" >> print", output, warnings: w => seen = w);

    Assert.Empty(errors);
    Assert.Equal("ran\n", output.ToString());
    Assert.Equal("'unused' is never used", Assert.Single(seen).Message);
  }

  [Fact]
  public void WarningsAreNotErrors()
  {
    var compiled = Pipeline.Compile("1 -> unused");

    Assert.Empty(compiled.Diagnostics);
    Assert.NotEmpty(compiled.Disassembly);
  }

  // A file that doesn't compile still gets its warnings next to its errors.
  [Fact]
  public void AFileWithErrors_StillHasItsWarnings()
  {
    var compiled = Pipeline.Compile("1 -> unused\n\"a\" + 1");

    Assert.Single(compiled.Diagnostics);
    Assert.Single(compiled.Warnings);
  }

  [Fact]
  public void TheStandardLibrary_HasNoWarnings()
  {
    foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Std"), "*.fors"))
    {
      Assert.Empty(Pipeline.Compile(File.ReadAllText(file), SourceKind.StandardLibrary).Warnings);
    }
  }

  // The CLI

  [Fact]
  public void AWarning_IsDrawnAsOne()
  {
    var warning = Assert.Single(Warnings("1 -> count"));

    Assert.StartsWith("warning: 'count' is never used\n",
      DiagnosticRenderer.Render(warning, "prog.fors", "1 -> count", color: false));
    Assert.Equal("prog.fors:1:6: warning: 'count' is never used (write '_count' if that's on purpose)\n",
      DiagnosticRenderer.RenderShort(warning, "prog.fors"));
    Assert.Contains("\e[33m", DiagnosticRenderer.Render(warning, "prog.fors", "1 -> count", color: true));
  }
}

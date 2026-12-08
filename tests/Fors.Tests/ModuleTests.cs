namespace Fors.Tests;

// The built-in modules under std and the use declaration, run as whole
// programs. A module native is reached by its full path (std.strings.split)
// or through a use, which adds a name for the whole file; the prelude stays
// visible everywhere without either.
public class ModuleTests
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

  // Exactly one error, with its message and the source text it underlines.
  private static void AssertError(string source, string message, string covered)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.Equal(message, error.MessageWithHint);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static void AssertErrorMessage(string source, string message)
  {
    Assert.Equal(message, Assert.Single(RunWithDiagnostics(source).Diagnostics).MessageWithHint);
  }

  // Full paths

  [Theory]
  [InlineData("\"a,b\" >> std.strings.split(\",\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("std.strings.split(\"a,b\", \",\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("[\"b\": 1, \"a\": 2] >> std.maps.keys >> print", "[\"a\", \"b\"]\n")]
  [InlineData("\" x \" >> std.strings.trim >> std.strings.chars >> print", "[\"x\"]\n")]
  [InlineData("std.strings.trim -> t\n\" x \" >> t >> print", "x\n")]
  [InlineData("std.strings.lines >> print", "<native fn std.strings.lines>\n")]
  public void FullPath_ReachesAModuleNative(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void FullPath_WorksInsideAFunction()
  {
    const string source = """
      fn words_of(s: string): [string] { s >> std.strings.words }
      "a b" >> words_of >> print
      """;

    Assert.Equal("[\"a\", \"b\"]\n", Run(source));
  }

  // The prelude needs neither a path nor a use.
  [Theory]
  [InlineData("[\"a\": 1] >> remove(\"a\") >> print", "[:]\n")]
  [InlineData("[1] >> push(2) >> length >> print", "2\n")]
  [InlineData("[\"a\": 1] >> get_or(\"b\", 0) >> print", "0\n")]
  public void Prelude_IsVisibleEverywhere(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // A module native has no bare name unless a use gives it one.
  [Theory]
  [InlineData("\"a\" >> lines", "'lines' is not defined (did you mean 'std.strings.lines'?)", "lines")]
  [InlineData("[\"a\": 1] >> keys", "'keys' is not defined (did you mean 'std.maps.keys'?)", "keys")]
  [InlineData("\"x\" >> trim_start", "'trim_start' is not defined (did you mean 'std.strings.trim_start'?)", "trim_start")]
  public void ModuleNative_HasNoBareName(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("std.strings >> print", "'std.strings' is a module, not a value", "std.strings")]
  [InlineData("std >> print", "'std' is a module, not a value", "std")]
  [InlineData("\"a\" >> std.strings.splitt(\",\")", "'std.strings' has no member 'splitt' (did you mean 'split'?)", "splitt")]
  [InlineData("\"a\" >> std.strng.split(\",\")", "'std' has no module 'strng' (did you mean 'std.strings'?)", "std.strng.split")]
  [InlineData("\"a\" >> std.lines", "'std' has no module 'lines' (did you mean 'std.io.files.lines' or 'std.strings.lines'?)", "std.lines")]
  [InlineData("1 -> x\nx.y", "int has no fields", "y")]
  [InlineData("print(1).y", "none has no fields", "y")]
  public void BadPath_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A field on a name that isn't defined at all is reported at that name,
  // however long the chain.
  [Theory]
  [InlineData("\"a\" >> strngs.trim", "'strngs' is not defined (did you mean 'string'?)", "strngs")]
  [InlineData("a.b.c", "'a' is not defined", "a")]
  [InlineData("\"a\" >> lines.x", "'lines' is not defined (did you mean 'std.strings.lines'?)", "lines")]
  public void FieldOnAnUndefinedName_IsReportedAtTheName(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A field on something that exists but isn't a struct is a type error.
  [Theory]
  [InlineData("1 -> x\nx.y", "int has no fields")]
  [InlineData("{ 1 -> x\nx.y }", "int has no fields")]
  [InlineData("fn f(p: int): int { p.y }", "int has no fields")]
  [InlineData("[1] >> for x { x.y }", "int has no fields")]
  [InlineData("fn f(): int { 1 }\nf.y", "fn(): int has no fields")]
  [InlineData("print.y", "fn(unknown): none has no fields")]
  public void FieldOnSomethingNotAStruct_IsAnError(string source, string message)
  {
    AssertErrorMessage(source, message);
  }

  // The hint only names a module that really has the member, and always
  // its full std path, never a use alias.
  [Theory]
  [InlineData("\"a\" >> nothing", "'nothing' is not defined")]
  [InlineData("1 >> g", "'g' is not defined")]
  [InlineData("use std.maps -> m\n[\"a\": 1] >> keys", "'keys' is not defined (did you mean 'm.keys'?)")]
  [InlineData("use std.strings\n\"a\" >> words", "'words' is not defined (did you mean 'strings.words'?)")]
  [InlineData("fn f(): int { lines }", "'lines' is not defined (did you mean 'std.strings.lines'?)")]
  [InlineData("1 => trim", "'trim' is not defined")]
  public void UndefinedName_HintsAtTheModuleThatHasIt(string source, string message)
  {
    AssertErrorMessage(source, message);
  }

  // A variable can't be called stdout.x just because std is a module.
  [Fact]
  public void NameStartingWithStd_IsNotAModulePath()
  {
    AssertErrorMessage("1 -> stdout\nstdout.x", "int has no fields");
  }

  // use

  [Theory]
  [InlineData("use std.strings.lines\n\"a\\nb\" >> lines >> print", "[\"a\", \"b\"]\n")]
  [InlineData("use std.strings.lines -> ls\n\"a\\nb\" >> ls >> print", "[\"a\", \"b\"]\n")]
  [InlineData("use std.strings.{split -> cut, chars}\n\"a,b\" >> cut(\",\") >> print\n\"hé\" >> chars >> print",
    "[\"a\", \"b\"]\n[\"h\", \"é\"]\n")]
  [InlineData("use std.strings\n\"a,b\" >> strings.split(\",\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("use std.maps -> m\n[\"x\": 1] >> m.keys >> print", "[\"x\"]\n")]
  [InlineData("use std.maps -> m\n[\"x\": 1] >> std.maps.keys >> print", "[\"x\"]\n")]
  [InlineData("use std.strings.{lines, words}\nuse std.maps.{keys}\n\"a b\" >> words >> print", "[\"a\", \"b\"]\n")]
  [InlineData("use std.strings.trim_start\ntrim_start >> print", "<native fn std.strings.trim_start>\n")]
  public void Use_GivesAName(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void UseList_CanSpanSeveralLines()
  {
    const string source = """
      use std.strings.{
        lines,
        words -> ws
      }
      "a b" >> ws >> print
      """;

    Assert.Equal("[\"a\", \"b\"]\n", Run(source));
  }

  // A use applies to the whole file, wherever it stands at the top level.
  [Fact]
  public void Use_AppliesToTheWholeFile()
  {
    const string source = """
      "a b" >> words >> print
      use std.strings.words
      """;

    Assert.Equal("[\"a\", \"b\"]\n", Run(source));
  }

  [Fact]
  public void UsedName_WorksInsideAFunction()
  {
    const string source = """
      use std.strings.lines
      fn count(s: string): int { s >> lines >> length }
      "a\nb\nc" >> count >> print
      """;

    Assert.Equal("3\n", Run(source));
  }

  // A renamed name replaces the original: only the alias exists.
  [Theory]
  [InlineData("use std.strings.lines -> ls\n\"a\" >> lines", "'lines' is not defined (did you mean 'std.strings.lines'?)")]
  [InlineData("use std.strings.{split -> cut}\n\"a\" >> split(\",\")", "'split' is not defined (did you mean 'std.strings.split'?)")]
  [InlineData("use std.strings -> s\n\"a\" >> strings.trim", "'strings' is not defined ('std.strings' is used as 's' here)")]
  public void RenamedName_ReplacesTheOriginal(string source, string message)
  {
    AssertErrorMessage(source, message);
  }

  // A use may replace a prelude built-in, as a program's own fn may.
  [Fact]
  public void Use_CanReplaceAPreludeBuiltin()
  {
    Assert.Equal("[\"a\", \"b\"]", Run("use std.strings.lines -> print\n\"a\\nb\" >> print >> write"));
  }

  [Theory]
  [InlineData("use strings", "'strings' is not a module", "strings")]
  [InlineData("use std.strng.split", "'std' has no module 'strng' (did you mean 'std.strings'?)", "strng")]
  [InlineData("use std.strings.splitt", "'std.strings' has no member 'splitt' (did you mean 'split'?)", "splitt")]
  [InlineData("use std.strings.{trim, splitt}", "'std.strings' has no member 'splitt' (did you mean 'split'?)", "splitt")]
  [InlineData("use std.strng.{trim}", "'std' has no module 'strng' (did you mean 'std.strings'?)", "strng")]
  public void BadUse_IsAnErrorAtTheName(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Namespaces: std and the standard library's folders (std.time) hold
  // modules but are none, so a path that stops at one, or names something
  // that isn't in it, says so, with the module meant as the hint.
  [Theory]
  [InlineData("use std", "std")]
  [InlineData("use std.time", "std.time")]
  public void ANamespace_IsNoModule(string source, string covered)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    var space = covered;
    var modules = Pipeline.Modules
      .Where(m => m.Path.StartsWith(space + ".", StringComparison.Ordinal) && m.Path.Count(c => c == '.') == space.Count(c => c == '.') + 1)
      .Select(m => m.Path)
      .Where(p => p != "std.system");

    Assert.Equal($"'{space}' is a namespace, not a module", error.Message);
    Assert.Equal($"use one of its modules: {string.Join(", ", modules)}", error.Hint);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // A case of a module's pub enum can be listed by itself, bare, as its
  // enum's name would bring every case in.
  [Fact]
  public void AUseList_BringsInOneCaseOfAnEnum()
  {
    const string source = """
      use std.http.{Get, Post, request}
      fn verb(m: std.http.Method): string {
        m >> match {
          Get { "get" }
          Post { "post" }
          _ { "other" }
        }
      }
      Get >> verb >> print
      Post >> verb >> print
      request(Get, "/x").path >> print
      """;

    Assert.Equal("get\npost\n/x\n", Run(source));
  }

  [Fact]
  public void AnUndefinedNameInAString_HintsAtALiteralBrace()
  {
    AssertError("\"/books/{id}\" >> print", "'id' is not defined (inside a string, {…} is a value; write \\{ for a brace itself)",
      "id");
  }

  // The standard library's own functions name modules by their full paths,
  // so a module's name in the program can't clash with their locals
  // (std.lists.map has `items` and `results`).
  [Theory]
  [InlineData("use std.results\n")]
  [InlineData("use std.math -> items\n")]
  public void AModulesNameInTheProgram_DoesntReachTheStandardLibrary(string use)
  {
    Assert.Equal("[2, 4]\n", RunWithDiagnostics(use + "[1, 2] >> std.lists.map(fn(x) { x * 2 }) >> print").Output);
  }

  [Fact]
  public void AUseList_KeepsACasesName()
  {
    AssertError("use std.http.{Get -> Fetch}\nFetch >> print", "'Get' is a case of Method, which keeps its name (bring it in as 'Get')", "Fetch");
  }

  // A list after a namespace uses each module in it, as lines of their own
  // would; a name in it that is no module there is reported at that name.
  [Fact]
  public void AListAfterANamespace_UsesEachModule()
  {
    const string source = """
      use std.time.{dates, date_times -> dt}
      dates.Date(year: 2026, month: 1, day: 31) >> dates.add_months(1) >> dt.start_of_day >> dt.format >> print
      """;

    Assert.Equal("2026-02-28T00:00:00\n", Run(source));
  }

  [Fact]
  public void AListAfterANamespace_ReportsAModuleThatIsntThere()
  {
    AssertError("use std.time.{dates, timestamp}\ndates.today() -> _t",
      "'std.time' has no module 'timestamp' (did you mean 'std.time.timestamps'?)", "timestamp");
  }

  [Fact]
  public void AListAfterANamespace_WarnsAboutAModuleNeverUsed()
  {
    var warnings = Pipeline.Compile("use std.time.{dates, times}\ndates.today() -> _t").Warnings;

    Assert.Equal("'times' is never used", Assert.Single(warnings).Message);
  }

  [Theory]
  [InlineData("use std.time.timestamp", "'std.time' has no module 'timestamp' (did you mean 'std.time.timestamps'?)", "timestamp")]
  [InlineData("use std.time.timestamp.now", "'std.time' has no module 'timestamp' (did you mean 'std.time.timestamps'?)", "timestamp")]
  [InlineData("use std.time.Date", "'std.time' has no module 'Date' (did you mean 'std.time.dates.Date'?)", "Date")]
  [InlineData("use std.time.now", "'std.time' has no module 'now' (did you mean 'std.time.timestamps.now'?)", "now")]
  [InlineData("use std.io2", "'std' has no module 'io2' (did you mean 'std.io'?)", "io2")]
  [InlineData("std.time.now() >> print", "'std.time' has no module 'now' (did you mean 'std.time.timestamps.now'?)", "std.time.now")]
  public void ANameNotInANamespace_SuggestsTheModuleMeant(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Fact]
  public void ANameLikeNoModule_ListsTheNamespacesModules()
  {
    var error = Assert.Single(RunWithDiagnostics("use std.time.zzz").Diagnostics);

    Assert.Equal("'std.time' has no module 'zzz'", error.Message);
    Assert.StartsWith("its modules are std.time.date_times, std.time.dates,", error.Hint);
  }

  // std.system is only for the standard library, so it is never suggested.
  [Fact]
  public void StdSystem_IsNeverSuggested()
  {
    var error = Assert.Single(RunWithDiagnostics("use std.systm").Diagnostics);

    Assert.DoesNotContain("system", error.Hint);
  }

  [Theory]
  [InlineData("use std.time.timestamp\n1 >> print", "use std.time.timestamps\n1 >> print")]
  [InlineData("use std.time.now\nnow() -> t", "use std.time.timestamps.now\nnow() -> t")]
  [InlineData("use std.strng.{trim}\n\" a \" >> trim >> print", "use std.strings.{trim}\n\" a \" >> trim >> print")]
  public void TheSuggestion_IsAQuickFix(string source, string expected)
  {
    // The names the bad use was to bring in are reported too, until fixed.
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics, d => d.Message.Contains("has no module"));
    var change = Assert.Single(Assert.Single(error.FixList).Changes);

    var text = source[..change.Span.Start.Index] + change.NewText + source[change.Span.End.Index..];

    Assert.Equal(expected, text);
    Assert.Empty(RunWithDiagnostics(text).Diagnostics);
  }

  [Fact]
  public void SeveralBadUses_AreEachReported()
  {
    var (_, diagnostics) = RunWithDiagnostics("use std.strng.x\nuse std.strings.splitt");

    Assert.Equal(2, diagnostics.Count);
  }

  // Clashes: a used name or module can't also be something else.
  [Theory]
  [InlineData("use std.strings.lines\nuse std.maps.keys -> lines")]
  [InlineData("use std.strings.{lines, lines}")]
  [InlineData("use std.strings\nuse std.maps -> strings")]
  [InlineData("use std.strings\nuse std.maps.keys -> strings")]
  [InlineData("use std.maps -> print")]
  public void UseClash_IsAlreadyDefinedAtTheSecondName(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.EndsWith("is already defined", error.Message);
    Assert.Equal(source.Split('\n').Length, error.Span.Start.Line);
  }

  [Theory]
  [InlineData("use std.strings.lines\n1 -> lines", "'lines' is already defined")]
  [InlineData("use std.strings.lines\nfn lines(): int { 1 }", "'lines' is already defined")]
  [InlineData("use std.strings\n\"x\" -> strings", "'strings' is already defined")]
  [InlineData("use std.strings\nfn f(strings: string) { }", "'strings' is already defined")]
  [InlineData("use std.maps -> m\n[1] >> for m { m }", "'m' is already defined")]
  [InlineData("use std.maps -> m\n1 >> then m { m }", "'m' is already defined")]
  [InlineData("use std.maps -> m\n{ 1 -> m }", "'m' is already defined")]
  [InlineData("use std.maps -> m\nfn f() { [:] -> mut m }", "'m' is already defined")]
  [InlineData("use std.strings\nstrings >> print", "'strings' is a module, not a value")]
  public void UsedNameOrModule_ClashesWithOtherNames(string source, string message)
  {
    AssertErrorMessage(source, message);
  }

  // A local may shadow a used function, as locals shadow every global: both
  // the name and a call then mean the local.
  [Fact]
  public void Local_ShadowsAUsedFunction()
  {
    const string source = """
      use std.strings.lines
      { 7 -> lines
        lines >> print }
      """;

    Assert.Equal("7\n", Run(source));
  }
}

namespace Fors.Tests;

// Pipeline.Analyze: what the type checker learned about a file's names,
// at each declaration and use, for the editor.
public class AnalyzeTests
{
  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static SymbolInfo[] SymbolsNamed(string source, string name) =>
    [.. Pipeline.Analyze(source).Symbols.Where(s => s.Name == name)];

  [Fact]
  public void ADeclarationAndItsUses_AreAllFound()
  {
    const string source = "0 -> mut count\ncount + 1 => count\ncount >> print";

    var symbols = SymbolsNamed(source, "count");

    Assert.Equal(4, symbols.Length);
    Assert.All(symbols, s => Assert.Equal("count", Covered(source, s.Span)));
    Assert.All(symbols, s => Assert.Equal(symbols[0].Span, s.Definition));
    Assert.All(symbols, s => Assert.Equal("int", s.Type));
    Assert.All(symbols, s => Assert.True(s.Mutable));
    Assert.All(symbols, s => Assert.Equal(SymbolKind.Variable, s.Kind));
  }

  [Theory]
  [InlineData("fn double(n: int): int { n * 2 }\n5 >> double", "double", SymbolKind.Function, "fn(int): int")]
  [InlineData("fn double(n: int): int { n * 2 }", "n", SymbolKind.Parameter, "int")]
  [InlineData("[\"a\"] >> for w { w }", "w", SymbolKind.Variable, "string")]
  [InlineData("5 >> then n { n }", "n", SymbolKind.Variable, "int")]
  [InlineData("fn(s: string) { s >> print } -> f", "s", SymbolKind.Parameter, "string")]
  public void EachKindOfName_IsFound(string source, string name, SymbolKind kind, string type)
  {
    var symbols = SymbolsNamed(source, name);

    Assert.NotEmpty(symbols);
    Assert.All(symbols, s => Assert.Equal(kind, s.Kind));
    Assert.All(symbols, s => Assert.Equal(type, s.Type));
    Assert.All(symbols, s => Assert.Equal(name, Covered(source, s.Span)));
  }

  // Each use points at the declaration it resolved to, so shadowing is
  // followed: the inner x is a different name from the outer one.
  [Fact]
  public void AShadowingName_PointsAtItsOwnDeclaration()
  {
    const string source = "1 -> x\n{\n  \"a\" -> x\n  x >> print\n}\nx >> print";

    var symbols = SymbolsNamed(source, "x");

    Assert.Equal(4, symbols.Length);
    Assert.Equal((1, "int"), (symbols[0].Definition.Start.Line, symbols[0].Type));
    Assert.Equal((3, "string"), (symbols[1].Definition.Start.Line, symbols[1].Type));
    Assert.Equal((3, "string"), (symbols[2].Definition.Start.Line, symbols[2].Type));
    Assert.Equal((1, "int"), (symbols[3].Definition.Start.Line, symbols[3].Type));
  }

  // Natives are described from the standard library's files instead, and
  // names the checker can't resolve are left out.
  [Fact]
  public void NativesAndUnknownNames_AreNotSymbols()
  {
    Assert.Empty(Pipeline.Analyze("1 >> print\nunknown_name >> std.strings.trim").Symbols);
  }

  [Fact]
  public void AFunctionsDetail_IsItsDeclarationAsWritten()
  {
    const string source = "# Adds.\nfn add(a: int,  b: int): int {\n  a + b\n}";

    var symbol = Assert.Single(SymbolsNamed(source, "add"));

    Assert.Equal("fn add(a: int,  b: int): int", symbol.Detail);
    Assert.Equal("Adds.", symbol.Documentation);
  }

  [Theory]
  [InlineData("5 -> count", "count", "count: int")]
  [InlineData("[] -> mut words", "words", "mut words: [unknown]")]
  [InlineData("fn f(xs: [string]): none { xs >> print }", "xs", "xs: [string]")]
  public void AVariablesDetail_IsItsNameAndType(string source, string name, string detail)
  {
    var symbols = SymbolsNamed(source, name);

    Assert.NotEmpty(symbols);
    Assert.All(symbols, s => Assert.Equal(detail, s.Detail));
  }

  // A file being edited usually has errors; what can be resolved still is.
  [Theory]
  [InlineData("5 -> count\ncount +")]
  [InlineData("5 -> count\nif count {")]
  [InlineData("5 -> count\ncount >> for")]
  [InlineData("5 -> count\nfn f(\ncount")]
  [InlineData("5 -> count\n[count, ")]
  public void AFileWithErrors_IsStillAnalyzed(string source)
  {
    Assert.Contains(Pipeline.Analyze(source).Symbols, s => s.Name == "count" && s.Type == "int");
  }

  // Half-typed declarations have no name yet and give no symbol.
  [Theory]
  [InlineData("5 ->")]
  [InlineData("fn (")]
  [InlineData("[1] >> for {")]
  [InlineData("")]
  public void AMissingName_GivesNoSymbol(string source)
  {
    Assert.DoesNotContain(Pipeline.Analyze(source).Symbols, s => s.Name == "");
  }

  // Stages: the type each pipe stage gives, ending where its text ends, for
  // the editor's type hints.

  private static (string Before, string Type)[] Stages(string source) =>
    [.. Pipeline.Analyze(source).Stages.Select(s => (source[..s.End.Index], s.Type))];

  [Fact]
  public void EachPipeStage_HasItsType()
  {
    const string source = "\"1 2\" >> std.strings.words >> for w { w >> int } >> std.lists.sum";

    var stages = Stages(source);

    Assert.Contains(stages, s => s.Before.EndsWith("words") && s.Type == "[string]");
    Assert.Contains(stages, s => s.Before.EndsWith("w >> int") && s.Type == "int");
    Assert.Contains(stages, s => s.Before.EndsWith("}") && s.Type == "[int]");
    Assert.Contains(stages, s => s.Before == source && s.Type == "int");
    Assert.Equal(4, stages.Length);
  }

  [Theory]
  [InlineData("5 >> then n { n * 2 }", "int")]
  [InlineData("5 >> string", "string")]
  [InlineData("[1] >> push(2)", "[int]")]
  [InlineData("fn double(n: int): int { n * 2 }\n5 >> double", "int")]
  public void EachKindOfStage_IsFound(string source, string type)
  {
    var stage = Assert.Single(Stages(source));

    Assert.Equal(source, stage.Before);
    Assert.Equal(type, stage.Type);
  }

  [Theory]
  [InlineData("print(1)")]
  [InlineData("std.strings.words(\"a\")")]
  [InlineData("x >> unknown_function")]
  [InlineData("1 + 2")]
  public void OtherCallsAndUnknownTypes_AreNoStages(string source)
  {
    Assert.Empty(Stages(source));
  }

  [Fact]
  public void AMidFlowBind_KeepsTheStagesOnBothSides()
  {
    const string source = "5 >> string -> s >> std.strings.chars";

    Assert.Equal([("5 >> string", "string"), (source, "[string]")], Stages(source));
  }

  [Fact]
  public void APipedCall_IsMarkedAsPiped()
  {
    var statements = Pipeline.Parse("x >> f\nx >> f(1)\nf(x)").Program.Statements;

    var calls = statements.Cast<Fors.Syntax.ExpressionStatement>().Select(s => s.Expression)
      .Cast<Fors.Syntax.CallExpression>().ToArray();

    Assert.Equal([true, true, false], calls.Select(c => c.IsPiped));
  }

  // Locals with where they are visible, for completion.
  [Fact]
  public void Locals_AreVisibleFromTheirDeclarationToTheEndOfTheirScope()
  {
    const string source = "fn f(n: int): int {\n  n * 2 -> doubled\n  doubled\n}\n[1] >> for x { x }";
    var locals = Pipeline.Analyze(source).Locals;

    var n = Assert.Single(locals, l => l.Name == "n");
    var doubled = Assert.Single(locals, l => l.Name == "doubled");
    var x = Assert.Single(locals, l => l.Name == "x");

    Assert.Equal((SymbolKind.Parameter, "int"), (n.Kind, n.Type));
    Assert.Equal("{\n  n * 2 -> doubled\n  doubled\n}", Covered(source, n.Visible));
    Assert.Equal("\n  doubled\n}", Covered(source, doubled.Visible));
    Assert.Equal(" { x }", Covered(source, x.Visible));
  }

  [Fact]
  public void TopLevelNames_AreNotLocals()
  {
    Assert.Empty(Pipeline.Analyze("1 -> x\nfn f(): int { 1 }").Locals);
  }

  // The editor compiles a file and describes it from the same check: the
  // description is what Analyze gives, for a file using a module and
  // standard modules, and for one that doesn't parse.
  [Theory]
  [InlineData("use common\nuse std.json\n5 >> common.twice -> ten\nten >> json.encode >> print\n")]
  [InlineData("use common\n5 >> common.twice -> \n")]
  public void CompilingForTheEditor_DescribesTheFileAsAnalyzeDoes(string source)
  {
    var folder = Path.Combine(Path.GetTempPath(), $"fors-describe-{Guid.NewGuid():N}");
    Directory.CreateDirectory(folder);
    try
    {
      File.WriteAllText(Path.Combine(folder, "common.fors"), "# Twice.\npub fn twice(n: int): int { n * 2 }\n");
      var path = Path.Combine(folder, "main.fors");
      File.WriteAllText(path, source);

      var (_, described) = Pipeline.CompileAndAnalyze(source, path: path);
      var analyzed = Pipeline.Analyze(source, path);

      Assert.Equal(analyzed.Symbols, described.Symbols);
      Assert.Equal(analyzed.Locals, described.Locals);
      Assert.Equal(analyzed.Stages, described.Stages);
      Assert.Equal(analyzed.BindHints, described.BindHints);
      Assert.Equal(analyzed.Highlights, described.Highlights);
      Assert.Equal(analyzed.Outline.Select(o => o.Name), described.Outline.Select(o => o.Name));
      Assert.Equal(analyzed.ModuleMembers.Select(m => m.Name), described.ModuleMembers.Select(m => m.Name));
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }
}

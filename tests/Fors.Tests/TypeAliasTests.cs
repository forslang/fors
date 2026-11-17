namespace Fors.Tests;

// Type aliases: `type Grid = [(int, int): string]` gives a type another
// name, and `type Pair[T] = (T, T)` one that takes type arguments. An alias
// is the very type it names, so the two mix freely, and messages show that
// type, not the alias's name. `pub type` passes one to other files.
public sealed class TypeAliasTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-aliases-{Guid.NewGuid():N}");

  public TypeAliasTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static string Runs(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source) => Pipeline.Compile(source).Diagnostics;

  private static Diagnostic Fails(string source) => Assert.Single(Errors(source));

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Writing it

  [Theory]
  [InlineData("type Grid = [(int, int): string]", "(type Grid [(int, int): string])")]
  [InlineData("type Pair[T] = (T, T)", "(type Pair [T] (T, T))")]
  [InlineData("pub type Step = fn(int): int?", "(pub type Step fn(int): int?)")]
  [InlineData("type F =\n  fn(int): int", "(type F fn(int): int)")]
  public void AnAlias_IsParsed(string source, string printed)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(printed, Syntax.Printer.Print(parsed.Program));
  }

  // `type` is a keyword only before a name, so it stays a name elsewhere.
  [Fact]
  public void Type_IsStillAName()
  {
    Assert.Equal("5\n", Runs("5 -> type\ntype >> print"));
    Assert.Equal("2\n", Runs("fn type(n: int): int { n * 2 }\n1 >> type >> print"));
  }

  [Theory]
  [InlineData("fn f() {\n  type A = int\n}", "type aliases can only be declared at the top level", "type")]
  [InlineData("type A int", "expected '=' after the type alias's name", "int")]
  [InlineData("type A =", "expected a type", "")]
  public void AMisshapenAlias_IsAParseError(string source, string message, string covered)
  {
    var error = Pipeline.Parse(source).Diagnostics[0];

    Assert.StartsWith(message, error.Message);
    Assert.Equal(covered, Text(source, error.Span));
  }

  // Using it

  [Fact]
  public void AnAlias_IsTheTypeItNames()
  {
    const string source = """
      struct Pos: Ordered { x: int, y: int }
      type Grid = [Pos: string]
      fn mark(grid: Grid, p: Pos): [Pos: string] { grid >> set(p, "#") }
      [Pos(x: 0, y: 0): "."] -> plain
      plain -> mut g: Grid
      g >> mark(Pos(x: 1, y: 0)) => g
      g >> print
      """;

    Assert.Equal("[Pos(x: 0, y: 0): \".\", Pos(x: 1, y: 0): \"#\"]\n", Runs(source));
  }

  [Fact]
  public void AGenericAlias_TakesItsTypeArguments()
  {
    const string source = """
      type Pair[T] = (T, T)
      type Keyed[K, V] = [K: [V]]
      fn swap[T](pair: Pair[T]): Pair[T] { (pair.1, pair.0) }
      (1, 2) >> swap >> print
      ["a": [1]] -> k: Keyed[string, int]
      k >> print
      """;

    Assert.Equal("(2, 1)\n[\"a\": [1]]\n", Runs(source));
  }

  // Everywhere a type is written: fields, cases, lambdas, other aliases.
  [Fact]
  public void AnAlias_WorksWhereverATypeGoes()
  {
    const string source = """
      type Cells = [int]
      type Board = (Cells, int)
      struct Game { board: Board }
      enum Move { Place(Cells), Pass }
      Game(board: ([1, 2], 3)) -> game
      Place([4]) -> move
      fn(c: Cells): int { c >> length } -> size
      game.board.0 >> size >> print
      move >> match { Place(c) { c >> length } Pass { 0 } } >> print
      """;

    Assert.Equal("2\n1\n", Runs(source));
  }

  // As decided: the type itself, not the alias's name.
  [Theory]
  [InlineData("type Grid = [string: int]\n\"a\" -> g: Grid", "expected [string: int], found string")]
  [InlineData("type Pair[T] = (T, T)\n1 -> p: Pair[int]", "expected (int, int), found int")]
  [InlineData("type Pair[T] = (T, T)\nfn f(p: Pair[string]): int { p }", "expected int, found (string, string)")]
  public void AMessage_ShowsTheTypeItNames(string source, string message)
  {
    Assert.Equal(message, Fails(source).Message);
  }

  [Theory]
  [InlineData("type Pair[T] = (T, T)\n[1] -> p: Pair", "'Pair' takes 1 type argument: Pair[T]", "Pair")]
  [InlineData("type Grid = [int]\n[1] -> g: Grid[int]", "'Grid' takes no type arguments", "Grid[int]")]
  [InlineData("type A = [A]", "the type alias 'A' names itself", "A")]
  [InlineData("type A = [B]\ntype B = (A, int)", "the type alias 'A' names itself", "A")]
  [InlineData("type Grid = [Pos: int]", "unknown type 'Pos'", "Pos")]
  [InlineData("type grid = [int]", "a type's name starts with a capital letter: 'grid'", "grid")]
  [InlineData("type A = int\ntype A = string", "'A' is already defined", "A")]
  [InlineData("struct P { x: int }\ntype P = int", "'P' is already defined", "P")]
  [InlineData("type Box[T: Ordered] = [T]", "a type alias's type parameters take no traits: 'T'", "Ordered")]
  public void AMistake_IsReportedWhereItIs(string source, string message, string covered)
  {
    var error = Errors(source).First(e => e.Message == message);

    // the last occurrence, for a name written twice
    var at = source.LastIndexOf(covered, StringComparison.Ordinal);
    Assert.Equal(at, error.Span.Start.Index);
    Assert.Equal(covered, Text(source, error.Span));
  }

  // An alias names a type, so it can't stand where a value goes.
  [Theory]
  [InlineData("type Grid = [int]\nGrid >> print", "Grid")]
  [InlineData("type Grid = [int]\nfn f(): int { Grid([1]) >> length }\nf() >> print", "Grid")]
  public void AnAliasUsedAsAValue_IsATypeNotAValue(string source, string covered)
  {
    var error = Fails(source);

    Assert.Equal("'Grid' is a type, not a value", error.Message);
    Assert.Equal(covered, Text(source, error.Span));
  }

  [Fact]
  public void AnAliasFromAModule_UsedAsAValue_IsATypeNotAValue()
  {
    Write("common.fors", Common);
    Write("main.fors", "use common\nuse common.Grid\ncommon.Grid >> print\nGrid >> print");

    var (_, errors) = RunFile("main.fors");

    Assert.Equal(["'common.Grid' is a type, not a value", "'Grid' is a type, not a value"],
      errors.Select(e => e.Message));
  }

  [Fact]
  public void AnAliasNamingItself_IsOneError()
  {
    Assert.Single(Errors("type A = [B]\ntype B = (A, int)"));
  }

  [Fact]
  public void AProjectFile_HoldsNoAlias()
  {
    var project = Pipeline.ReadProject("type Name = string\nProject(name: \"demo\")");

    Assert.Equal("a project file holds only a Project(…)", Assert.Single(project.Diagnostics).Message);
  }

  // Across modules

  private string Write(string name, string source)
  {
    var path = Path.Combine(_folder, name);
    File.WriteAllText(path, source);
    return path;
  }

  private (string Output, IReadOnlyList<Diagnostic> Errors) RunFile(string name)
  {
    var path = Path.Combine(_folder, name);
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(File.ReadAllText(path), output, path: path);
    return (output.ToString(), errors);
  }

  private const string Common = """
    pub struct Pos { x: int, y: int }
    pub type Grid = [Pos: string]
    pub type Pair[T] = (T, T)
    type Hidden = int
    pub fn empty(): Grid { [:] }
    """;

  [Fact]
  public void APubAlias_IsUsedFromAnotherFile_ByEveryKindOfUse()
  {
    Write("common.fors", Common);
    Write("main.fors", """
      use common
      use common.{Pair, Grid -> G}
      fn first[T](p: Pair[T]): T { p.0 }
      common.empty() -> g: G
      [:] -> h: common.Grid
      (g >> length) + (h >> length) >> print
      (3, 4) >> first >> print
      """);

    var (output, errors) = RunFile("main.fors");

    Assert.Empty(errors);
    Assert.Equal("0\n3\n", output);
  }

  [Fact]
  public void APrivateAlias_IsPrivate()
  {
    Write("common.fors", Common);
    Write("main.fors", "use common.Hidden\n1 >> print");

    var (_, errors) = RunFile("main.fors");

    Assert.Equal("'Hidden' is private in common", Assert.Single(errors).Message);
  }

  [Fact]
  public void APubUse_PassesAnAliasOn()
  {
    Write("common.fors", Common);
    Write("utils.fors", "pub use common.{Pair}");
    Write("main.fors", "use utils.Pair\n(1, 2) -> p: Pair[int]\np >> print");

    var (output, errors) = RunFile("main.fors");

    Assert.Empty(errors);
    Assert.Equal("(1, 2)\n", output);
  }

  [Fact]
  public void AnAliasUsedOnlyInATypeAnnotation_CountsAsUsed()
  {
    Write("common.fors", Common);
    var path = Write("main.fors", "use common.Grid\n[:] -> g: Grid\ng >> print");

    Assert.Empty(Pipeline.Compile(File.ReadAllText(path), path: path).Warnings);
  }

  // In the editor

  [Fact]
  public void HoverOnAnAlias_ShowsItsDeclaration_AndItsComments()
  {
    const string source = "# Where everything is.\ntype Grid = [string: int]\n[:] -> g: Grid\ng >> print";
    var use = Pipeline.Analyze(source).Symbols.Last(s => s.Name == "Grid");

    Assert.Equal(SymbolKind.TypeAlias, use.Kind);
    Assert.Equal("type Grid = [string: int]", use.Detail);
    Assert.Equal("Where everything is.", use.Documentation);
    Assert.Equal("Grid", Text(source, use.Definition));
  }

  [Fact]
  public void AnAlias_IsInTheOutline_AndHighlightedAsAType()
  {
    const string source = "type Pair[T] = (T, T)\n(1, 2) -> p: Pair[int]\np >> print";
    var analysis = Pipeline.Analyze(source);

    var item = analysis.Outline.First(i => i.Name == "Pair");
    Assert.Equal(SymbolKind.TypeAlias, item.Kind);
    Assert.Equal("[T] = (T, T)", item.Detail);
    Assert.Equal(2, analysis.Highlights.Count(h => h.Kind == HighlightKind.TypeAlias));
  }

  [Fact]
  public void TheFormatter_IndentsATypeOnTheNextLine()
  {
    var formatted = Pipeline.Format("type   Grid=[(int,int):string]\ntype F =\nfn(int): int\n");

    Assert.Equal("type Grid = [(int, int): string]\ntype F =\n  fn(int): int\n", formatted.Text);
  }
}

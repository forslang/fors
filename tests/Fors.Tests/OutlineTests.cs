namespace Fors.Tests;

// AnalysisResult.Outline: a file's top-level names in source order, for
// the editor's outline, each with its whole declaration, its name and a
// short detail.
public class OutlineTests
{
  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static IReadOnlyList<OutlineItem> Outline(string source) => Pipeline.Analyze(source).Outline;

  private static (string Name, SymbolKind Kind, string Detail)[] Shown(IEnumerable<OutlineItem> items) =>
    [.. items.Select(i => (i.Name, i.Kind, i.Detail))];

  [Fact]
  public void TopLevelNames_AreListedInSourceOrder()
  {
    const string source = """
                          10 -> limit
                          fn double(n: int): int { n * 2 }
                          struct Point { x: int, y: int = 0 }
                          enum Shape { Circle(int), Rect(int, int), Empty }
                          0 -> mut count
                          """;

    Assert.Equal(
    [
      ("limit", SymbolKind.Variable, "int"),
      ("double", SymbolKind.Function, "(n: int): int"),
      ("Point", SymbolKind.Struct, ""),
      ("Shape", SymbolKind.Enum, ""),
      ("count", SymbolKind.Variable, "mut int"),
    ], Shown(Outline(source)));
  }

  [Fact]
  public void AStructsFields_AndAnEnumsCases_AreItsChildren()
  {
    const string source = "struct Point { x: int, y: [string] = [] }\nenum Shape { Circle(int), Rect(int, int), Empty }";

    var outline = Outline(source);

    Assert.Equal([("x", SymbolKind.Field, "int"), ("y", SymbolKind.Field, "[string]")], Shown(outline[0].Children));
    Assert.Equal(
      [("Circle", SymbolKind.Case, "(int)"), ("Rect", SymbolKind.Case, "(int, int)"), ("Empty", SymbolKind.Case, "")],
      Shown(outline[1].Children));
  }

  [Fact]
  public void SpansCoverTheDeclaration_AndTheName()
  {
    const string source = "fn double(n: int): int {\n  n * 2\n}\nstruct P { x: int }\n5 -> five";

    var outline = Outline(source);

    Assert.Equal("fn double(n: int): int {\n  n * 2\n}", Covered(source, outline[0].Span));
    Assert.Equal("double", Covered(source, outline[0].NameSpan));
    Assert.Equal("x: int", Covered(source, outline[1].Children[0].Span));
    Assert.Equal("x", Covered(source, outline[1].Children[0].NameSpan));
    Assert.Equal("5 -> five", Covered(source, outline[2].Span));
    Assert.Equal("five", Covered(source, outline[2].NameSpan));
  }

  [Theory]
  [InlineData("fn first[T](xs: [T]): T? { xs >> get(0) }", "[T](xs: [T]): T?")]
  [InlineData("fn shout(s: string) { s >> print }", "(s: string)")]
  [InlineData("pub fn f(\n  a: int,\n  b: int,\n): int { a }", "(a: int, b: int): int")]
  [InlineData("struct Box[T] { value: T }", "[T]")]
  [InlineData("enum Maybe[T] { Some(T), Nothing }", "[T]")]
  [InlineData("none -> mut best", "mut")]
  [InlineData("[1, 2] -> pub items", "[int]")]
  public void TheDetail_SaysWhatTheNameIs(string source, string detail)
  {
    Assert.Equal(detail, Outline(source)[0].Detail);
  }

  [Fact]
  public void EveryBindOfAFlow_IsListed()
  {
    const string source = "\" a,b \" >> std.strings.trim -> clean >> std.strings.split(\",\") -> parts";

    Assert.Equal([("clean", SymbolKind.Variable, "string"), ("parts", SymbolKind.Variable, "[string]")],
      Shown(Outline(source)));
  }

  [Fact]
  public void EachNameOfATupleBind_IsListed()
  {
    const string source = "(1, (\"a\", true)) -> mut (n, (s, _))";

    Assert.Equal([("n", SymbolKind.Variable, "mut int"), ("s", SymbolKind.Variable, "mut string")], Shown(Outline(source)));
  }

  [Fact]
  public void LocalsAndExpressions_AreLeftOut()
  {
    const string source = "fn f(n: int): int {\n  n + 1 -> m\n  m\n}\n5 >> f >> print\n[1] >> for x { x -> y\n y }";

    Assert.Equal([("f", SymbolKind.Function, "(n: int): int")], Shown(Outline(source)));
  }

  [Fact]
  public void AFileWithParseErrors_StillHasAnOutline()
  {
    const string source = "fn f(): int { 1 }\n1 + )\n2 -> two\n-> \nfn (";

    Assert.Equal(["f", "two"], Outline(source).Select(i => i.Name));
  }

  [Fact]
  public void NativesInAStandardLibraryFile_AreFunctions()
  {
    const string source = "# Prints.\nnative fn print[T](value: T): none";

    var item = Assert.Single(Outline(source));

    Assert.Equal(("print", SymbolKind.Function, "[T](value: T): none"), (item.Name, item.Kind, item.Detail));
    Assert.Equal("print", Covered(source, item.NameSpan));
    Assert.Equal("native fn print[T](value: T): none", Covered(source, item.Span));
  }
}

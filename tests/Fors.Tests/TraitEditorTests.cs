namespace Fors.Tests;

// What the editor sees of traits: hover shows a trait's declaration and a
// trait function's signature with the comments above them, go-to-definition
// goes to the trait's function, and traits are highlighted and outlined.
public class TraitEditorTests
{
  private const string Source = """
    # Things that can be shown.
    trait Show {
      # Gives the value as text.
      fn show(value: Self): string
    }
    struct Point { x: int }
    impl Show for Point {
      fn show(p: Point): string { "p" }
    }
    fn all[T: Show](xs: [T]): [string] { xs >> std.lists.map(fn(x) { x >> show }) }
    Point(x: 1) >> show -> text
    """;

  private static SymbolInfo SymbolAt(string marked)
  {
    var at = Source.IndexOf(marked, StringComparison.Ordinal);
    Assert.True(at >= 0, marked);
    return Pipeline.Analyze(Source).Symbols.Last(s => s.Span.Start.Index <= at && at < s.Span.End.Index);
  }

  private static string At(Span span) => Source[span.Start.Index..span.End.Index];

  [Fact]
  public void ATraitsName_ShowsItsDeclarationAndComments()
  {
    var symbol = SymbolAt("Show {");

    Assert.Equal(SymbolKind.Trait, symbol.Kind);
    Assert.Equal("trait Show {\n  # Gives the value as text.\n  fn show(value: Self): string\n}", symbol.Detail);
    Assert.Equal("Things that can be shown.", symbol.Documentation);
  }

  [Fact]
  public void ATraitInAConstraintOrImpl_IsTheTrait()
  {
    Assert.Equal(SymbolKind.Trait, SymbolAt("Show for").Kind);
    Assert.Equal(SymbolKind.Trait, SymbolAt("Show](xs").Kind);
    Assert.Equal("Show", At(SymbolAt("Show](xs").Definition));
  }

  // At a call, the function for this call's type, and the impl it goes to.
  [Fact]
  public void ACallToATraitsFunction_ShowsItForItsType()
  {
    var symbol = SymbolAt("show -> text");

    Assert.Equal("fn show(value: Point): string", symbol.Detail);
    Assert.Equal("Gives the value as text.\n\nFrom `impl Show for Point`.", symbol.Documentation);
    Assert.Equal(Source.IndexOf("show(value", StringComparison.Ordinal), symbol.Definition.Start.Index);
  }

  // Inside a generic function, for its T.
  [Fact]
  public void ACallInAGenericFunction_ShowsItForItsTypeParameter()
  {
    Assert.Equal("fn show(value: T): string", SymbolAt("show }) }").Detail);
  }

  [Fact]
  public void TheFilesTraitsAndTheirFunctions_AreListed()
  {
    var analysis = Pipeline.Analyze(Source);

    Assert.Contains(analysis.Traits, t => t.Name == "Show" && t.Documentation == "Things that can be shown.");
    Assert.Contains(analysis.Traits, t => t.Name == "Ordered");
    Assert.Contains(analysis.TraitFunctions,
      f => f.Name == "show" && f.Detail == "fn show(value: Self): string" && f.Documentation == "Gives the value as text.");
    Assert.Contains(analysis.TraitFunctions, f => f.Name == "zero" && f.Detail == "fn zero(): Self");
  }

  [Fact]
  public void AnImplsFunction_ShowsItsOwnDeclaration()
  {
    Assert.Equal("fn show(p: Point): string", SymbolAt("show(p").Detail);
  }

  [Fact]
  public void Traits_AreHighlightedAsTraits()
  {
    var highlights = Pipeline.Analyze(Source).Highlights.Select(h => (At(h.Span), h.Kind)).ToList();

    Assert.Contains(("Show", HighlightKind.Trait), highlights);
    Assert.Contains(("show", HighlightKind.Function), highlights);
  }

  [Fact]
  public void TraitsAndImpls_AreInTheOutline()
  {
    var outline = Pipeline.Analyze(Source).Outline.Select(i => (i.Name, i.Kind,
      i.Children.Select(c => (c.Name, c.Detail)).ToArray())).ToList();

    Assert.Contains(("Show", SymbolKind.Trait, new[] { ("show", "(value: Self): string") }), outline,
      new OutlineComparer());
    Assert.Contains(("impl Show for Point", SymbolKind.Trait, new[] { ("show", "(p: Point): string") }), outline,
      new OutlineComparer());
  }

  private sealed class OutlineComparer
    : IEqualityComparer<(string Name, SymbolKind Kind, (string, string)[] Children)>
  {
    public bool Equals((string Name, SymbolKind Kind, (string, string)[] Children) x,
      (string Name, SymbolKind Kind, (string, string)[] Children) y) =>
      x.Name == y.Name && x.Kind == y.Kind && x.Children.SequenceEqual(y.Children);

    public int GetHashCode((string Name, SymbolKind Kind, (string, string)[] Children) obj) => obj.Name.GetHashCode();
  }
}

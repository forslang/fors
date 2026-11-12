namespace Fors.Tests;

// AnalysisResult.Highlights: what each name in a file is, for semantic
// highlighting, in source order and without overlaps.
public class HighlightTests
{
  private static (string Text, HighlightKind Kind, HighlightModifiers Modifiers)[] Highlights(string source) =>
  [
    .. Pipeline.Analyze(source).Highlights
      .Select(h => (source[h.Span.Start.Index..h.Span.End.Index], h.Kind, h.Modifiers))
  ];

  private const HighlightModifiers None = HighlightModifiers.None;
  private const HighlightModifiers Declaration = HighlightModifiers.Declaration;
  private const HighlightModifiers Library = HighlightModifiers.Library;
  private const HighlightModifiers Mutable = HighlightModifiers.Mutable;

  [Fact]
  public void TheProgramsOwnNames_AreWhatTheyResolveTo()
  {
    const string source = "fn double(n: int): int { n * 2 }\n0 -> mut count\ncount + 1 => count\n5 >> double -> ten";

    Assert.Equal(
    [
      ("double", HighlightKind.Function, Declaration),
      ("n", HighlightKind.Parameter, Declaration),
      ("n", HighlightKind.Parameter, None),
      ("count", HighlightKind.Variable, Declaration | Mutable),
      ("count", HighlightKind.Variable, Mutable),
      ("count", HighlightKind.Variable, Mutable),
      ("double", HighlightKind.Function, None),
      ("ten", HighlightKind.Variable, Declaration),
    ], Highlights(source));
  }

  [Fact]
  public void AFunctionPassedAsAValue_IsAFunction()
  {
    const string source = "fn twice(n: int): int { n * 2 }\n[1] >> std.lists.map(twice) >> std.lists.map(string) -> x";

    var highlights = Highlights(source);

    Assert.Contains(("twice", HighlightKind.Function, None), highlights);
    Assert.Contains(("string", HighlightKind.Function, Library), highlights);
  }

  [Fact]
  public void Natives_AndStandardFunctions_AreLibraryFunctions()
  {
    const string source = "use std.strings.split\n\"a\" >> split(\",\") >> length >> print\nprint -> p";

    var functions = Highlights(source).Where(h => h.Kind == HighlightKind.Function).ToArray();

    Assert.Equal(["split", "split", "length", "print", "print"], functions.Select(f => f.Text));
    Assert.All(functions, f => Assert.Equal(Library, f.Modifiers));
  }

  [Fact]
  public void ALocalWithABuiltinsName_IsTheLocal()
  {
    const string source = "fn f(length: int): int { length }\n1 >> f -> x";

    Assert.Equal([("length", HighlightKind.Parameter, Declaration), ("length", HighlightKind.Parameter, None)],
      Highlights(source).Where(h => h.Text == "length"));
  }

  [Fact]
  public void ModulesInPaths_AreNamespaces()
  {
    const string source = "use std.strings -> s\n\" a \" >> s.trim >> std.strings.split(\",\") -> parts";

    Assert.Equal(
    [
      ("std", HighlightKind.Namespace, Library),
      ("strings", HighlightKind.Namespace, Library),
      ("s", HighlightKind.Namespace, Declaration | Library),
      ("s", HighlightKind.Namespace, Library),
      ("trim", HighlightKind.Function, Library),
      ("std", HighlightKind.Namespace, Library),
      ("strings", HighlightKind.Namespace, Library),
      ("split", HighlightKind.Function, Library),
      ("parts", HighlightKind.Variable, Declaration),
    ], Highlights(source));
  }

  [Fact]
  public void AModuleOfTheProgramsOwn_IsANamespace()
  {
    var folder = Directory.CreateTempSubdirectory("fors-highlight-").FullName;
    try
    {
      File.WriteAllText(Path.Combine(folder, "common.fors"), "pub fn report(n: int) { n >> print }\npub struct Pos { x: int }");
      var main = Path.Combine(folder, "main.fors");
      const string source =
        "use common\nuse common.{report -> say, Pos}\nfn f(p: common.Pos) { p.x >> common.report }\ncommon.Pos(x: 1) >> f";

      var highlights = Pipeline.Analyze(source, main).Highlights
        .Select(h => (source[h.Span.Start.Index..h.Span.End.Index], h.Kind, h.Modifiers)).ToArray();

      Assert.Equal(5, highlights.Count(h => h == ("common", HighlightKind.Namespace, None)));
      Assert.Equal(2, highlights.Count(h => h == ("report", HighlightKind.Function, None)));
      Assert.Contains(("say", HighlightKind.Function, None), highlights);
      Assert.Equal(3, highlights.Count(h => h == ("Pos", HighlightKind.Struct, None)));
    }
    finally
    {
      Directory.Delete(folder, true);
    }
  }

  [Fact]
  public void AUseList_NamesItsFunctions()
  {
    const string source = "use std.lists.{sum -> total, sort}\n[2, 1] >> sort >> total -> t";

    Assert.Equal(
    [
      ("std", HighlightKind.Namespace, Library),
      ("lists", HighlightKind.Namespace, Library),
      ("sum", HighlightKind.Function, Library),
      ("total", HighlightKind.Function, Declaration | Library),
      ("sort", HighlightKind.Function, Library),
      ("sort", HighlightKind.Function, Library),
      ("total", HighlightKind.Function, Library),
      ("t", HighlightKind.Variable, Declaration),
    ], Highlights(source));
  }

  [Fact]
  public void StructsEnumsAndTheirParts_HaveTheirKinds()
  {
    const string source = """
                          struct Point { x: int }
                          enum Shape { Circle(int), Empty }
                          fn area(s: Shape, p: Point): int {
                            s >> match {
                              Circle(r) { r * p.x }
                              Empty { 0 }
                            }
                          }
                          Circle(2) >> area(Point(x: 3)) -> a
                          """;

    var highlights = Highlights(source);

    Assert.Contains(("Point", HighlightKind.Struct, Declaration), highlights);
    Assert.Contains(("x", HighlightKind.Field, Declaration), highlights);
    Assert.Contains(("Shape", HighlightKind.Enum, Declaration), highlights);
    Assert.Contains(("Circle", HighlightKind.Case, Declaration), highlights);
    Assert.Contains(("Shape", HighlightKind.Enum, None), highlights);
    Assert.Contains(("Point", HighlightKind.Struct, None), highlights);
    Assert.Contains(("Circle", HighlightKind.Case, None), highlights);
    Assert.Contains(("x", HighlightKind.Field, None), highlights);
    Assert.Contains(("r", HighlightKind.Variable, Declaration), highlights);
  }

  [Fact]
  public void ThePreludesResult_IsALibraryEnum()
  {
    const string source = "fn f(r: Result[int, string]): int { r ?? 0 }\nOk(1) >> f -> x";

    var highlights = Highlights(source);

    Assert.Contains(("Result", HighlightKind.Enum, Library), highlights);
    Assert.Contains(("Ok", HighlightKind.Case, Library), highlights);
  }

  [Fact]
  public void HighlightsAreInOrder_OnOneLine_AndNeverOverlap()
  {
    const string source = "use std.strings\nfn f(\n  text: string,\n): [string] {\n  text >> strings.split(\",\")\n}\n\"a,b\" >> f -> parts";

    var highlights = Pipeline.Analyze(source).Highlights;

    Assert.All(highlights, h => Assert.Equal(h.Span.Start.Line, h.Span.End.Line));
    Assert.All(highlights.Zip(highlights.Skip(1)), pair => Assert.True(pair.First.Span.End.Index <= pair.Second.Span.Start.Index));
  }

  [Fact]
  public void AFileWithParseErrors_IsStillHighlighted()
  {
    const string source = "0 -> mut n\n1 + )\nn + 1 => n";

    Assert.Equal(3, Highlights(source).Count(h => h is ("n", HighlightKind.Variable, _)));
  }

  [Fact]
  public void NamesNothingKnows_AreLeftToTheGrammar()
  {
    Assert.Empty(Highlights("undefined_name >> print_it\n1 + 2"));
  }
}

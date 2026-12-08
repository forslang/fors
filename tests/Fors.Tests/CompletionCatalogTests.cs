namespace Fors.Tests;

// Pipeline.Catalog: what completion offers beyond the file's own names,
// every module the file could use (for auto-import), and after a pipe the
// functions taking the piped value first.
public sealed class CompletionCatalogTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-catalog-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Write(string name, string text)
  {
    var path = Path.Combine(_folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
    return path;
  }

  // The source with `|` where the cursor is.
  private CompletionCatalog Catalog(string marked, string file = "main.fors")
  {
    var offset = marked.IndexOf('|');
    var source = marked.Remove(offset, 1);
    return Pipeline.Catalog(source, Write(file, source), offset);
  }

  private static string[] Targets(CompletionCatalog catalog) =>
    [.. catalog.PipeTargets.Select(t => t.Module is null ? t.Name : $"{t.Module}.{t.Name}")];

  [Fact]
  public void AfterAPipe_TheTypeOfThePipedValueIsKnown()
  {
    Assert.Equal("string", Catalog("\"a b\" >> |").PipedType);
    Assert.Equal("[int]", Catalog("[3, 1] >> so|").PipedType);
    Assert.Null(Catalog("5 -> x\nx|").PipedType);
  }

  [Fact]
  public void AfterAPipe_OnlyFunctionsTakingTheValueFirstAreOffered()
  {
    var text = Targets(Catalog("\"a b\" >> |"));
    Assert.Contains("std.strings.trim", text);
    Assert.Contains("std.strings.split", text);
    Assert.Contains("length", text);
    Assert.Contains("print", text);
    Assert.DoesNotContain("std.lists.sort", text);
    Assert.DoesNotContain("std.math.abs", text);

    var list = Targets(Catalog("[3, 1] >> |"));
    Assert.Contains("std.lists.sort", list);
    Assert.Contains("std.lists.sum", list);
    Assert.DoesNotContain("std.strings.trim", list);
  }

  [Fact]
  public void AFunctionTakingAnyValue_IsMarked()
  {
    var targets = Catalog("1 >> |").PipeTargets;
    Assert.True(targets.Single(t => t.Name == "print").TakesAnything);
    Assert.False(targets.Single(t => t is { Module: "std.math", Name: "to_base" }).TakesAnything);
  }

  [Fact]
  public void TheFilesOwnFunctions_AndItsModulesFunctions_AreOffered()
  {
    Write("utils.fors", "pub fn shout(text: string): string { text ++ \"!\" }\nfn hidden(text: string): string { text }\n");
    var targets = Targets(Catalog("fn twice(s: string): string { s ++ s }\n\"a\" >> |"));
    Assert.Contains("twice", targets);
    Assert.Contains("utils.shout", targets);
    Assert.DoesNotContain("utils.hidden", targets);
  }

  [Fact]
  public void AModuleWrittenInFors_IsOfferedForItsTypes()
  {
    var targets = Targets(Catalog("use std.time.dates\ndates.today() >> |"));
    Assert.Contains("std.time.dates.format", targets);
  }

  [Fact]
  public void EveryModuleTheFileCouldUse_ListsItsPubNames()
  {
    Write("utils.fors", "pub fn shout(text: string): string { text ++ \"!\" }\npub struct Pos { x: int }\n");
    Write("shared/text.fors", "pub fn quiet(text: string): string { text }\n");
    var importable = Catalog("|").Importable;

    Assert.Contains(importable, m => m is { Module: "utils", Name: "shout", Kind: SymbolKind.Function });
    Assert.Contains(importable, m => m is { Module: "utils", Name: "Pos", Kind: SymbolKind.Struct });
    Assert.Contains(importable, m => m is { Module: "shared.text", Name: "quiet" });
    Assert.Contains(importable, m => m is { Module: "std.time.dates", Name: "today" });
    Assert.DoesNotContain(importable, m => m.Module == "main");
  }

  [Fact]
  public void AModuleUsedWhole_IsntListedAgain()
  {
    Write("utils.fors", "pub fn shout(text: string): string { text ++ \"!\" }\n");
    Assert.DoesNotContain(Catalog("use utils\n|").Importable, m => m.Module == "utils");
  }

  [Fact]
  public void ATraitsFunction_IsOfferedForTypesImplementingIt()
  {
    const string source = "trait Show { fn show(value: Self): string }\nstruct P { x: int }\n"
      + "impl Show for P { fn show(value: P): string { \"p\" } }\n";
    Assert.Contains("show", Targets(Catalog(source + "P(x: 1) >> |")));
    Assert.DoesNotContain("show", Targets(Catalog(source + "1 >> |")));
  }

  [Fact]
  public void AfterAnOptionalPipe_TheValueWithoutItsNoneIsPiped()
  {
    var catalog = Catalog("[\"a\"] >> get(0) ?>> |");

    Assert.Equal("string", catalog.PipedType);
    Assert.Contains("std.strings.trim", Targets(catalog));
  }
}

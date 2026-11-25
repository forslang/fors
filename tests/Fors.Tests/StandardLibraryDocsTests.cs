using System.Runtime.CompilerServices;

namespace Fors.Tests;

// The docs site's standard library reference is made by `fors doc` from the
// standard library's own doc comments, and committed; this fails when the
// two have drifted apart, so the reference never shows a library that
// isn't there.
public sealed class StandardLibraryDocsTests
{
  private static string RepositoryRoot([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

  private static string ReferenceFolder => Path.Combine(RepositoryRoot(), "docs", "src", "content", "docs", "reference", "std");

  private const string Update = "run `fors doc docs/src/content/docs/reference/std` from the repository to update it";

  [Fact]
  public void TheReference_IsWhatForsDocWrites()
  {
    var pages = Pipeline.StandardLibraryPages();
    Assert.NotEmpty(pages);
    foreach (var page in pages)
    {
      var path = Path.Combine(ReferenceFolder, page.Path);
      Assert.True(File.Exists(path), $"{page.Path} is missing: {Update}");
      Assert.True(page.Content == File.ReadAllText(path).ReplaceLineEndings("\n"),
        $"{page.Path} is out of date: {Update}");
    }

    var made = pages.Select(p => Path.GetFullPath(Path.Combine(ReferenceFolder, p.Path))).ToHashSet();
    var stale = Directory.EnumerateFiles(ReferenceFolder, "*.md", SearchOption.AllDirectories)
      .Where(p => !made.Contains(Path.GetFullPath(p)) && File.ReadAllText(p).Contains(Pipeline.GeneratedMarker))
      .ToList();
    Assert.True(stale.Count == 0, $"{string.Join(", ", stale)} no longer made: {Update}");
  }

  [Fact]
  public void EveryModule_HasAPage_AndTheSystemModuleNone()
  {
    var paths = Pipeline.StandardLibraryPages().Select(p => p.Path).ToList();

    Assert.Contains("index.md", paths);
    Assert.Contains("prelude.md", paths);
    Assert.Contains("strings.md", paths);
    Assert.Contains("time/dates.md", paths);
    Assert.DoesNotContain("system.md", paths);
  }

  [Fact]
  public void APage_ShowsSignaturesAndTheirComments()
  {
    var strings = Pipeline.StandardLibraryPages().Single(p => p.Path == "strings.md").Content;

    Assert.Contains("```fors\nfn split(text: string, separator: string): [string]\n```", strings);
    Assert.Contains("Splits the text at every `separator`, keeping empty items.", strings);
    Assert.Contains("```fors\nuse std.strings\n```", strings);
  }
}

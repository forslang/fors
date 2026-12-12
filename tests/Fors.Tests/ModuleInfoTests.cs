using Fors.Parsing;

namespace Fors.Tests;

// Pipeline.Modules lists the standard library's modules, each with its
// file's header comment as documentation, and the namespaces above them
// (std), which have no file. DocumentationComments.Header finds the header:
// the comments from line 1 down, when a blank line or the end of the file
// follows them.
public class ModuleInfoTests
{
  private static ModuleInfo Module(string path) =>
    Pipeline.Modules.Single(m => m.Path == path);

  private static string Header(string source)
  {
    var result = Pipeline.Parse(source);
    return DocumentationComments.Header(result.Comments, result.Tokens);
  }

  // The list

  [Fact]
  public void Modules_AreStdAndEachModule_InOrder()
  {
    Assert.Equal(
      [
        "std", "std.binary", "std.bits", "std.crypto", "std.env", "std.floats", "std.http", "std.io", "std.io.console", "std.io.files", "std.js", "std.json", "std.lists", "std.log", "std.maps", "std.math", "std.net", "std.panics", "std.paths",
        "std.project", "std.reflect", "std.regex", "std.results", "std.seqs", "std.sets", "std.sqlite", "std.strings", "std.system", "std.tasks",
        "std.time", "std.time.date_times", "std.time.dates", "std.time.durations", "std.time.times", "std.time.timestamps", "std.time.zones",
      ],
      Pipeline.Modules.Select(m => m.Path));
  }

  [Fact]
  public void Modules_AreSortedOrdinally()
  {
    var paths = Pipeline.Modules.Select(m => m.Path).ToList();

    Assert.Equal(paths.Order(StringComparer.Ordinal), paths);
  }

  [Fact]
  public void Modules_HaveDistinctPaths()
  {
    var paths = Pipeline.Modules.Select(m => m.Path).ToList();

    Assert.Equal(paths.Distinct(), paths);
  }

  // Every module a built-in belongs to is listed, and nothing else is a
  // module.
  [Fact]
  public void TheModules_AreTheBuiltinsModules_AndThoseWrittenAsModules()
  {
    // std.time's modules are written as modules (with `pub`): their
    // functions are compiled like a module's of the program's own, not
    // built-ins.
    string[] timeModules =
    [
      "std.crypto", "std.http", "std.io.console", "std.io.files", "std.json", "std.log", "std.net", "std.panics", "std.paths", "std.regex", "std.results", "std.seqs", "std.sqlite", "std.tasks", "std.time.date_times", "std.time.dates", "std.time.durations",
      "std.time.times", "std.time.timestamps", "std.time.zones",
    ];
    var fromBuiltins = Pipeline.Builtins.Select(b => b.Module).OfType<string>().Concat(timeModules).Distinct()
      .Order(StringComparer.Ordinal);
    var listed = Pipeline.Modules.Where(m => !m.IsNamespace).Select(m => m.Path);

    Assert.Equal(fromBuiltins, listed);
  }

  // The prelude has no module name, so nothing can refer to it.
  [Fact]
  public void ThePrelude_IsNotListed()
  {
    Assert.DoesNotContain(Pipeline.Modules, m => m.Path.Contains("prelude"));
    Assert.All(Pipeline.Modules, m => Assert.NotEqual("", m.Path));
  }

  // Every prefix of a module's path is in the list too, so a path can be
  // followed one step at a time from std.
  [Fact]
  public void EveryPrefix_IsListed()
  {
    var paths = Pipeline.Modules.Select(m => m.Path).ToHashSet();

    Assert.All(
      paths,
      path =>
      {
        for (var dot = path.IndexOf('.'); dot >= 0; dot = path.IndexOf('.', dot + 1))
        {
          Assert.Contains(path[..dot], paths);
        }
      });
  }

  [Fact]
  public void Modules_IsLoadedOnce()
  {
    Assert.Same(Pipeline.Modules, Pipeline.Modules);
  }

  // Namespaces and modules

  [Fact]
  public void Std_IsANamespaceWithoutAFile()
  {
    var std = Module("std");

    Assert.True(std.IsNamespace);
    Assert.Equal("", std.Documentation);
    Assert.Null(std.File);
  }

  // A folder is a namespace: Std/time holds std.time's modules.
  [Fact]
  public void StdIoAndTime_AreTheNamespaces()
  {
    Assert.Equal(["std", "std.io", "std.time"], Pipeline.Modules.Where(m => m.IsNamespace).Select(m => m.Path));
  }

  [Fact]
  public void ANestedModulesFile_IsInItsFolder()
  {
    var file = Module("std.time.dates").File!;

    Assert.Equal("dates.fors", Path.GetFileName(file));
    Assert.Equal("time", Path.GetFileName(Path.GetDirectoryName(file)));
  }

  [Theory]
  [InlineData("std.lists", "Sorting, summing and transforming lists.\n\nA range given where a list of ints is wanted is "
    + "the list of its ints:\n`0..6 >> lists.find(fn(k) { k * k > 10 })` is `4`.")]
  [InlineData("std.maps", "Views of a map's keys, values and entries.")]
  [InlineData("std.math", "Arithmetic on numbers: ints, and floats where it says so.")]
  [InlineData("std.strings", "Taking text apart. After `use std.strings`, write `text >> strings.lines`.")]
  public void EachModule_IsDocumentedByItsHeader(string path, string documentation)
  {
    var module = Module(path);

    Assert.False(module.IsNamespace);
    Assert.Equal(documentation, module.Documentation);
  }

  // Headers are sentences on their own: the module's name is shown next to
  // them, so it isn't repeated inside.
  [Fact]
  public void Headers_DontRepeatTheModulesName()
  {
    Assert.All(
      Pipeline.Modules.Where(m => !m.IsNamespace),
      m =>
      {
        Assert.NotEqual("", m.Documentation);
        Assert.DoesNotContain(m.Path + ":", m.Documentation);
        Assert.True(char.IsUpper(m.Documentation[0]), m.Documentation);
      });
  }

  [Theory]
  [InlineData("std.paths", "paths.fors")]
  [InlineData("std.lists", "lists.fors")]
  [InlineData("std.maps", "maps.fors")]
  [InlineData("std.math", "math.fors")]
  [InlineData("std.strings", "strings.fors")]
  public void TheFile_IsTheModulesDeclarationFile(string path, string file)
  {
    var module = Module(path);

    Assert.NotNull(module.File);
    Assert.True(Path.IsPathFullyQualified(module.File), module.File);
    Assert.Equal(file, Path.GetFileName(module.File));
    Assert.Equal("Std", Path.GetFileName(Path.GetDirectoryName(module.File)));
    Assert.True(File.Exists(module.File), module.File);
  }

  // A module's file is the same one its built-ins' declarations point at.
  [Fact]
  public void TheFile_IsTheOneItsBuiltinsAreDeclaredIn()
  {
    Assert.All(
      Pipeline.Builtins.Where(b => b.Module is not null),
      b => Assert.All(b.Declarations, d => Assert.Equal(Module(b.Module!).File, d.File)));
  }

  // DocumentationComments.Header on its own

  [Fact]
  public void OneLine_FollowedByABlankLine_IsTheHeader()
  {
    Assert.Equal("Reading files.", Header("# Reading files.\n\nfn f() {}"));
  }

  [Fact]
  public void SeveralLines_AreJoinedInOrder()
  {
    Assert.Equal("First.\nSecond.\nThird.", Header("# First.\n# Second.\n# Third.\n\nfn f() {}"));
  }

  // A block running straight into code documents that code, not the module.
  [Fact]
  public void ABlockFollowedByCode_IsNoHeader()
  {
    Assert.Equal("", Header("# Gives the distance from zero.\nnative fn abs(number: int): int"));
    Assert.Equal("", Header("# Note.\nx"));
  }

  // So one comment never documents two things.
  [Theory]
  [InlineData("# Mine.\nfn f() {}", "", "Mine.")]
  [InlineData("# Module.\n\n# Mine.\nfn f() {}", "Module.", "Mine.")]
  [InlineData("# Module.\n\nfn f() {}", "Module.", "")]
  public void TheHeaderAndTheFirstDeclaration_NeverShareAComment(string source, string header, string above)
  {
    var line = source.Count(c => c == '\n') + 1;

    Assert.Equal(header, Header(source));
    Assert.Equal(above, DocumentationComments.Above(Pipeline.Parse(source).Comments, line));
  }

  // The end of the file follows the block too: EOF isn't code.
  [Theory]
  [InlineData("# Only a header.")]
  [InlineData("# Only a header.\n")]
  [InlineData("# Only a header.\n\n")]
  [InlineData("# Only a header.\r\n")]
  public void AFileWithOnlyAHeader_HasThatHeader(string source)
  {
    Assert.Equal("Only a header.", Header(source));
  }

  [Fact]
  public void SeveralBlankLines_StillEndTheHeader()
  {
    Assert.Equal("Header.", Header("# Header.\n\n\n\nfn f() {}"));
  }

  // Only the first block counts; later blocks belong to declarations.
  [Fact]
  public void OnlyTheFirstBlock_IsTheHeader()
  {
    Assert.Equal("Header.", Header("# Header.\n\n# Not the header.\n\nfn f() {}"));
  }

  [Theory]
  [InlineData("")]
  [InlineData("fn f() {}")]
  [InlineData("x\n# Later.\n\nfn f() {}")]
  [InlineData("\n# Not on line 1.\n\nfn f() {}")]
  public void NoCommentOnLineOne_IsNoHeader(string source)
  {
    Assert.Equal("", Header(source));
  }

  // A header starts in column 1, as documentation does.
  [Theory]
  [InlineData("  # Indented.\n\nfn f() {}")]
  [InlineData("x  # Trailing.\n\nfn f() {}")]
  public void ACommentNotInColumnOne_IsNoHeader(string source)
  {
    Assert.Equal("", Header(source));
  }

  // A trailing comment on the line after the block is code on that line.
  [Fact]
  public void CodeWithATrailingCommentRightBelow_EndsTheBlockAsCode()
  {
    Assert.Equal("", Header("# Header.\nx  # note\n\nfn f() {}"));
  }

  [Theory]
  [InlineData("# text", "text")]
  [InlineData("#text", "text")]
  [InlineData("#  two spaces", " two spaces")]
  [InlineData("## heading", "# heading")]
  [InlineData("#", "")]
  public void OneSpaceAfterTheMarker_IsRemoved(string comment, string expected)
  {
    Assert.Equal(expected, Header($"{comment}\n\nfn f() {{}}"));
  }

  [Fact]
  public void AnEmptyCommentLine_KeepsItsPlace()
  {
    Assert.Equal("Summary.\n\nMore.", Header("# Summary.\n#\n# More.\n\nfn f() {}"));
  }

  [Fact]
  public void WindowsLineEndings_DontLeakIntoTheHeader()
  {
    Assert.Equal("First.\nSecond.", Header("# First.\r\n# Second.\r\n\r\nfn f() {}"));
  }
}

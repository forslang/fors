using Fors.Parsing;

namespace Fors.Tests;

// Pipeline.Builtins gives each native its declarations from the standard
// library's files: the signature as written (without native), the comment
// lines directly above as documentation, and where the declaration is, for
// hover, completion details and go-to-definition. A native with several
// shapes has one declaration per shape.
public class BuiltinDeclarationTests
{
  private static BuiltinInfo Builtin(string? module, string name) =>
    Pipeline.Builtins.Single(b => b.Module == module && b.Name == name);

  private static BuiltinDeclaration Declaration(string? module, string name) =>
    Assert.Single(Builtin(module, name).Declarations);

  private static string Documentation(string source, int line) =>
    DocumentationComments.Above(Pipeline.Parse(source).Comments, line);

  // Declarations

  [Fact]
  public void EveryBuiltin_HasADeclaration()
  {
    Assert.All(Pipeline.Builtins, b => Assert.NotEmpty(b.Declarations));
  }

  [Fact]
  public void AModuleNative_GetsItsDeclaration()
  {
    var split = Declaration("std.strings", "split");

    Assert.Equal("fn split(text: string, separator: string): [string]", split.Signature);
    Assert.Equal(
      "Splits the text at every `separator`, keeping empty items.\n"
      + "An empty separator is an error; use `chars` to split into characters.",
      split.Documentation);
  }

  [Fact]
  public void APreludeNative_GetsItsDeclaration()
  {
    var print = Declaration(null, "print");

    Assert.Equal("fn print[T](value: T): none", print.Signature);
    Assert.Equal("Writes the value followed by a line break.", print.Documentation);
  }

  // The last declaration of a file, which ends without a line break.
  [Fact]
  public void TheLastDeclarationInAFile_GetsItsDeclaration()
  {
    var mod = Declaration("std.math", "mod");

    Assert.Equal("fn mod(number: int, divisor: int): int", mod.Signature);
    Assert.Equal(
      "The remainder of dividing by `divisor`, never negative, unlike `%`, which\n"
      + "takes the number's sign: `-1 >> math.mod(5)` is 4, for wrapping around a\n"
      + "grid or a clock. A divisor of 0 is an error.",
      mod.Documentation);
  }

  [Fact]
  public void ANativeWithSeveralShapes_GetsOneDeclarationPerShape()
  {
    var get = Builtin(null, "get").Declarations.Select(d => d.Signature);

    Assert.Equal(
      [
        "fn get[T](items: [T], index: int): T?",
        "fn get(numbers: range, index: int): int?",
        "fn get[K, V](entries: [K: V], key: K): V?",
        "fn get(data: bytes, index: int): int?",
      ],
      get);
  }

  [Theory]
  [InlineData(null, "length", 6)]
  [InlineData(null, "get", 4)]
  [InlineData(null, "get_or", 3)]
  [InlineData(null, "has", 4)]
  [InlineData(null, "set", 2)]
  [InlineData(null, "int", 3)]
  [InlineData(null, "print", 1)]
  [InlineData("std.lists", "sum", 1)]
  [InlineData("std.lists", "sort", 1)]
  [InlineData("std.strings", "split", 1)]
  [InlineData("std.math", "abs", 1)]
  [InlineData("std.math", "clamp", 1)]
  public void EachNative_HasItsShapes(string? module, string name, int shapes)
  {
    Assert.Equal(shapes, Builtin(module, name).Declarations.Count);
  }

  // Each shape keeps its own documentation.
  [Fact]
  public void EachShape_HasItsOwnDocumentation()
  {
    var docs = Builtin(null, "int").Declarations.Select(d => d.Documentation);

    Assert.Equal(
      [
        "Parses a whole number such as \"42\", \"-7\" or \"+3\".\n"
        + "Anything else is an error, surrounding spaces included.",
        "Gives the number back unchanged.",
        "Drops the fraction, rounding toward zero: `2.7 >> int` is 2, `-2.7 >> int`\n"
        + "is -2. `nan`, `inf` and numbers too large for an int are an error.",
      ],
      docs);
  }

  // A file's header comment is separated from the first declaration by a
  // blank line, so it isn't part of that declaration's documentation.
  [Theory]
  [InlineData(null, "print", "Writes the value followed by a line break.")]
  [InlineData("std.strings", "chars", "Splits the text into characters, one string each. An emoji stays whole.")]
  [InlineData("std.math", "sum_range",
    "Adds up the numbers in the range without looping over them:\n`(1..=100) >> math.sum_range` is 5050. An empty range gives 0.")]
  public void TheFirstDeclaration_DoesNotGetTheHeader(string? module, string name, string documentation)
  {
    Assert.Equal(documentation, Builtin(module, name).Declarations[0].Documentation);
  }

  [Fact]
  public void Signatures_AreTheDeclarationsWithoutNative()
  {
    Assert.All(
      Pipeline.Builtins.SelectMany(b => b.Declarations),
      d =>
      {
        Assert.StartsWith("fn ", d.Signature);
        Assert.DoesNotContain("native", d.Signature);
      });
  }

  [Fact]
  public void Documentation_HasNoCommentMarkers()
  {
    Assert.All(
      Pipeline.Builtins.SelectMany(b => b.Declarations),
      d =>
      {
        Assert.NotEqual("", d.Documentation);
        Assert.DoesNotContain("\n#", "\n" + d.Documentation);
        Assert.False(d.Documentation.StartsWith(' '), d.Documentation);
      });
  }

  // Locations

  [Theory]
  [InlineData(null, "print", "prelude.fors")]
  [InlineData("std.strings", "split", "strings.fors")]
  [InlineData("std.maps", "keys", "maps.fors")]
  [InlineData("std.system", "read_text", "system.fors")]
  [InlineData("std.lists", "sum", "lists.fors")]
  [InlineData("std.math", "abs", "math.fors")]
  public void TheFile_IsTheModulesDeclarationFile(string? module, string name, string file)
  {
    var declaration = Builtin(module, name).Declarations[0];

    Assert.True(Path.IsPathFullyQualified(declaration.File), declaration.File);
    Assert.Equal(file, Path.GetFileName(declaration.File));
    Assert.Equal("Std", Path.GetFileName(Path.GetDirectoryName(declaration.File)));
    Assert.True(File.Exists(declaration.File), declaration.File);
  }

  // The span covers the declaration in its file, so go-to-definition lands
  // on it.
  [Fact]
  public void TheSpan_CoversTheDeclarationInItsFile()
  {
    Assert.All(
      Pipeline.Builtins.SelectMany(b => b.Declarations),
      d =>
      {
        var source = File.ReadAllText(d.File);
        var covered = source[d.Span.Start.Index..d.Span.End.Index];

        // A function with a body is covered up to the body, without `native`.
        Assert.Equal(d.Signature, covered.StartsWith("native") ? covered["native".Length..].TrimStart() : covered);
      });
  }

  [Fact]
  public void SeveralShapes_SitOnTheirOwnLines()
  {
    var lines = Builtin(null, "get").Declarations.Select(d => d.Span.Start.Line).ToList();

    Assert.Equal(lines.Distinct().Order(), lines);
  }

  // Loading happens once, on first use, and the same list comes back after.
  [Fact]
  public void Builtins_IsLoadedOnce()
  {
    Assert.Same(Pipeline.Builtins, Pipeline.Builtins);
  }

  // DocumentationComments.Above on its own

  [Fact]
  public void NoCommentAbove_GivesNoDocumentation()
  {
    Assert.Equal("", Documentation("x\nfn f() {}", 2));
  }

  [Fact]
  public void TheFirstLine_HasNoDocumentation()
  {
    Assert.Equal("", Documentation("fn f() {}", 1));
  }

  [Fact]
  public void OneComment_IsTheDocumentation()
  {
    Assert.Equal("Does a thing.", Documentation("# Does a thing.\nfn f() {}", 2));
  }

  [Fact]
  public void SeveralComments_AreJoinedInOrder()
  {
    Assert.Equal("First.\nSecond.\nThird.", Documentation("# First.\n# Second.\n# Third.\nfn f() {}", 4));
  }

  [Fact]
  public void ABlankLine_EndsTheDocumentation()
  {
    Assert.Equal("Mine.", Documentation("# Not mine.\n\n# Mine.\nfn f() {}", 4));
  }

  [Fact]
  public void CodeAbove_EndsTheDocumentation()
  {
    Assert.Equal("Mine.", Documentation("# Not mine.\nx\n# Mine.\nfn f() {}", 4));
  }

  // A comment after code on the line above belongs to that code.
  [Fact]
  public void ATrailingCommentAbove_IsNotDocumentation()
  {
    Assert.Equal("", Documentation("1 >> print  # done\nfn f() {}", 2));
  }

  [Fact]
  public void ATrailingComment_EndsTheDocumentation()
  {
    Assert.Equal("", Documentation("# Above.\nx  # note\nfn f() {}", 3));
  }

  // Only one space after the # is removed, so indentation inside a doc
  // (a code example) survives.
  [Theory]
  [InlineData("# text", "text")]
  [InlineData("#text", "text")]
  [InlineData("#  two spaces", " two spaces")]
  [InlineData("#     code", "    code")]
  [InlineData("#", "")]
  [InlineData("# ", "")]
  [InlineData("## heading", "# heading")]
  public void OneSpaceAfterTheMarker_IsRemoved(string comment, string expected)
  {
    Assert.Equal(expected, Documentation($"{comment}\nfn f() {{}}", 2));
  }

  [Fact]
  public void AnEmptyCommentLine_KeepsItsPlace()
  {
    Assert.Equal("Summary.\n\nMore.", Documentation("# Summary.\n#\n# More.\nfn f() {}", 4));
  }

  [Fact]
  public void WindowsLineEndings_DontLeakIntoTheDocumentation()
  {
    Assert.Equal("First.\nSecond.", Documentation("# First.\r\n# Second.\r\nfn f() {}", 3));
  }
}

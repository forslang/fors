using Fors.Bytecode;
using Fors.Compiling;
using Fors.Runtime;

namespace Fors.Tests;

// Map literals end to end: the compiler emits each key and value and then
// MakeMap with the number of entries, reports duplicate literal keys, and
// the VM builds the map, refusing keys that contain a function and
// duplicate computed keys.
public class MapLiteralTests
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

  private static Diagnostic Error(string source) => Assert.Single(RunWithDiagnostics(source).Diagnostics);

  private static Diagnostic[] CompileErrors(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new Compiler(parsed.Program, diagnostics).Compile();
    return [.. diagnostics];
  }

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  [Theory]
  [InlineData("[:] >> print", "[:]")]
  [InlineData("[\"a\": 1] >> print", "[\"a\": 1]")]
  [InlineData("[\"b\": 2, \"a\": 1] >> print", "[\"a\": 1, \"b\": 2]")]
  [InlineData("[3: \"c\", 1: \"a\", 2: \"b\"] >> print", "[1: \"a\", 2: \"b\", 3: \"c\"]")]
  [InlineData("[\"x\": [1, 2], \"y\": []] >> print", "[\"x\": [1, 2], \"y\": []]")]
  [InlineData("[\"outer\": [\"inner\": true]] >> print", "[\"outer\": [\"inner\": true]]")]
  public void MapLiteral_PrintsItsEntriesInKeyOrder(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // Every kind of key that compares by value works, each sorted in its own
  // order. A map's keys are of one kind (a mixed map is a compile error), so
  // the order across kinds is only tested on the comparer, in
  // MapKeyComparerTests.
  [Theory]
  [InlineData("[3: 0, -1: 0, 2: 0]", "[-1: 0, 2: 0, 3: 0]")]
  [InlineData("[\"b\": 0, \"B\": 0, \"a\": 0]", "[\"B\": 0, \"a\": 0, \"b\": 0]")]
  [InlineData("[true: 0, false: 0]", "[false: 0, true: 0]")]
  [InlineData("[none: 0]", "[none: 0]")]
  [InlineData("[(2..3): 0, (1..5): 0, (1..2): 0]", "[1..2: 0, 1..5: 0, 2..3: 0]")]
  [InlineData("[[2]: 0, [1, 5]: 0, [1]: 0]", "[[1]: 0, [1, 5]: 0, [2]: 0]")]
  [InlineData("[[\"k\": 2]: 0, [\"k\": 1]: 0]", "[[\"k\": 1]: 0, [\"k\": 2]: 0]")]
  public void EveryKindOfKey_Works(string literal, string printed)
  {
    Assert.Equal(printed + "\n", Run($"{literal} >> print"));
  }

  [Fact]
  public void KeysAndValues_CanBeAnyExpression()
  {
    var output = Run("""
      3 -> x
      fn twice(n: int): int { n * 2 }
      [x: "x", twice(x): "six", x * 10: "a" ++ "b", { 1 -> y
      y + 100 }: if x > 2 { "big" } else { "small" }] >> print
      """);

    Assert.Equal("[3: \"x\", 6: \"six\", 30: \"ab\", 101: \"big\"]\n", output);
  }

  [Fact]
  public void FunctionValues_AreAllowed()
  {
    Assert.Equal("[\"p\": <native fn print>]\n", Run("[\"p\": print] >> print"));
  }

  // The stack must be exactly as before around a map literal: the values
  // under it, the locals of a block, and the loop's hidden slots.
  [Fact]
  public void MapLiteral_KeepsTheStackBalanced()
  {
    var output = Run("""
      10 + { ["a": 1, "b": 2] >> print
      5 } >> print
      fn f(n: int): int { [n: n] -> m
      n + 1 }
      f(1) >> print
      1..=3 >> for i { [i: i * i] } >> print
      { 7 -> a
      [a: a] -> m
      a } >> print
      """);

    Assert.Equal("[\"a\": 1, \"b\": 2]\n15\n2\n[[1: 1], [2: 4], [3: 9]]\n7\n", output);
  }

  [Fact]
  public void MapsFromLiterals_CompareByContent()
  {
    Assert.Equal("true\nfalse\ntrue\n", Run("""
      (["a": 1, "b": 2] == ["b": 2, "a": 1]) >> print
      (["a": 1] == ["a": 2]) >> print
      ([:] == [:]) >> print
      """));
  }

  [Fact]
  public void MapsFromLiterals_CanBeKeysOfOtherMaps()
  {
    Assert.Equal("[[\"x\": 1]: \"found\"]\n", Run("[[\"x\": 1]: \"found\"] >> print"));
  }

  [Fact]
  public void LoopsBuildingMaps_EachGetTheirOwnMap()
  {
    Assert.Equal("[[0: \"a\"], [0: \"b\"]]\n", Run("[\"a\", \"b\"] >> for s { [0: s] } >> print"));
  }

  [Fact]
  public void MapLiteral_CompilesToKeyValuePairsAndMakeMap()
  {
    var listing = Pipeline.Compile("[\"a\": 1, \"b\": 2] -> m").Disassembly.Split('\n')[..6];

    Assert.Equal(
      ["Constant        0    (\"a\")", "Constant        1    (1)", "Constant        2    (\"b\")",
        "Constant        3    (2)", "MakeMap         size 2"],
      listing[..5].Select(line => line[14..].TrimEnd()));
  }

  [Fact]
  public void EmptyMapLiteral_IsMakeMapOfSizeZero()
  {
    Assert.EndsWith("MakeMap         size 0", Pipeline.Compile("[:] -> m").Disassembly.Split('\n')[0].TrimEnd());
  }

  [Fact]
  public void MakeMap_HasTheLiteralsSpan()
  {
    const string source = "1 -> x\n[\"a\": x] -> m";
    var listing = Pipeline.Compile(source).Disassembly.Split('\n');

    Assert.Contains(listing, line => line.Contains("2:1") && line.Contains("MakeMap"));
  }

  // Literal keys are compared by the compiler, so a duplicate shows up
  // before the program runs, and in the editor, at the second key.
  [Theory]
  [InlineData("[\"a\": 1, \"a\": 2]", "duplicate key \"a\" in map literal", "\"a\"", 9)]
  [InlineData("[1: \"x\", 2: \"y\", 1: \"z\"]", "duplicate key 1 in map literal", "1", 17)]
  [InlineData("[true: 1, true: 2]", "duplicate key true in map literal", "true", 10)]
  [InlineData("[none: 1, none: 2]", "duplicate key none in map literal", "none", 10)]
  [InlineData("[\"a b\": 1, \"a b\": 2]", "duplicate key \"a b\" in map literal", "\"a b\"", 11)]
  [InlineData("[\"say \\\"hi\\\"\": 1, \"say \\\"hi\\\"\": 2]", "duplicate key \"say \\\"hi\\\"\" in map literal",
    "\"say \\\"hi\\\"\"", 18)]
  public void DuplicateLiteralKey_IsACompileErrorAtTheSecondKey(
    string source, string message, string coveredText, int index)
  {
    var error = Assert.Single(CompileErrors(source));

    Assert.Equal(message, error.Message);
    Assert.Equal(coveredText, Covered(source, error.Span));
    Assert.Equal(index, error.Span.Start.Index);
  }

  [Fact]
  public void EveryDuplicateLiteralKey_IsReported()
  {
    var errors = CompileErrors("[1: \"x\", true: 1, 1: \"y\", true: 2, 1: \"z\"]");

    Assert.Equal(
      ["duplicate key 1 in map literal", "duplicate key true in map literal", "duplicate key 1 in map literal"],
      errors.Select(e => e.Message));
  }

  [Fact]
  public void DuplicateLiteralKey_NothingRuns()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"before\" >> print\n[\"a\": 1, \"a\": 2] >> print");

    Assert.Single(diagnostics);
    Assert.Equal("", output);
  }

  // Literals of different kinds are different keys, though they print
  // alike or share a payload.
  [Theory]
  [InlineData("[\"1\": 1, 1: 2]")]
  [InlineData("[0: 1, false: 2, none: 3]")]
  [InlineData("[\"true\": 1, true: 2]")]
  [InlineData("[\"a\": 1, \"A\": 2]")]
  public void LiteralsOfDifferentKindsOrValues_AreNotDuplicates(string source)
  {
    Assert.Empty(CompileErrors(source));
  }

  // A failed TryGetLiteral must not record anything: a computed key used to
  // add none to the set, making a later none look like a duplicate.
  [Theory]
  [InlineData("1 -> x\n[x: 1, none: 2]")]
  [InlineData("1 -> x\n[x: 1, none: 2, x + 1: 3]")]
  [InlineData("[[1]: 1, none: 2]")]
  public void ComputedKeys_AreNotComparedAtCompileTime(string source)
  {
    Assert.Empty(CompileErrors(source));
  }

  // Keys the compiler can't compare are checked when the map is made, at
  // the literal's span, with the same message.
  [Theory]
  [InlineData("\"a\" -> k\n[k: 1, \"a\": 2] >> print", "duplicate key \"a\" in map literal")]
  [InlineData("[[1]: 1, [1]: 2] >> print", "duplicate key [1] in map literal")]
  [InlineData("[-1: 1, -1: 2] >> print", "duplicate key -1 in map literal")]
  [InlineData("[(1..3): 1, (1..=2): 2] >> print", "duplicate key 1..3 in map literal")]
  [InlineData("[[\"k\": 1]: 1, [\"k\": 1]: 2] >> print", "duplicate key [\"k\": 1] in map literal")]
  public void DuplicateComputedKey_IsARuntimeError(string source, string message)
  {
    var error = Error(source);

    Assert.Equal(message, error.Message);
    Assert.StartsWith("[", Covered(source, error.Span));
    Assert.EndsWith("]", Covered(source, error.Span));
  }

  [Fact]
  public void DuplicateComputedKey_StopsAfterWhatWasPrinted()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"before\" >> print\n1 -> x\n[x: 1, 1: 2] >> print");

    Assert.Single(diagnostics);
    Assert.Equal("before\n", output);
  }

  [Theory]
  [InlineData("[print: 1] >> print", "<native fn print>")]
  [InlineData("fn f() {}\n[f: 1] >> print", "<fn f>")]
  [InlineData("[[print]: 1] >> print", "[<native fn print>]")]
  [InlineData("[[[print]]: 1] >> print", "[[<native fn print>]]")]
  [InlineData("[[\"f\": print]: 1] >> print", "[\"f\": <native fn print>]")]
  [InlineData("[[\"m\": [\"f\": print]]: 1] >> print", "[\"m\": [\"f\": <native fn print>]]")]
  public void AKeyContainingAFunction_IsARuntimeError(string source, string shownKey)
  {
    var error = Error(source);

    Assert.StartsWith($"can't use {shownKey} as a map key", error.Message);
  }

  // An inner literal is built before the outer one, so a bad key inside it
  // is reported first, as the key of the inner map.
  [Fact]
  public void ABadKeyInAnInnerLiteral_IsReportedForTheInnerMap()
  {
    Assert.StartsWith("can't use [<native fn print>] as a map key", Error("[[[print]: 1]: 1] >> print").Message);
  }

  // The key check must come before the duplicate check, which compares keys
  // and would otherwise meet a function in the comparer. The function key
  // comes through a variable the checker can't type, since keys of one
  // literal are of one type.
  [Fact]
  public void AFunctionKeyNextToOtherKeys_IsReportedNotCrashed()
  {
    var error = Error("none -> mut k\n[print] => k\n[k: 1, [1]: 2, [2]: 3] >> print");

    Assert.StartsWith("can't use [<native fn print>] as a map key", error.Message);
  }

  [Fact]
  public void MapLiteral_RunsTheSameFromABuiltFile()
  {
    const string source = "[\"b\": [\"y\": [2]], \"a\": [\"x\": []]] >> print\n1 -> k\n[k: 1, 2: 2] >> print";
    var fromSource = new StringWriter { NewLine = "\n" };
    var fromFile = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(source, fromSource));
    var build = Pipeline.Build(source, "maps.fors");
    Assert.Empty(build.Diagnostics);
    var result = Pipeline.RunBytecode(build.Bytes, fromFile);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal(fromSource.ToString(), fromFile.ToString());
  }

  [Fact]
  public void ARuntimeKeyErrorFromABuiltFile_IsTheSame()
  {
    const string source = "\"a\" -> k\n[k: 1, \"a\": 2] >> print";

    var expected = Pipeline.Run(source, new StringWriter());
    var result = Pipeline.RunBytecode(Pipeline.Build(source, "maps.fors").Bytes, new StringWriter());

    Assert.Equal(expected, result.Diagnostics);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(int.MinValue)]
  public void ANegativeMakeMapCount_IsRefusedByTheVerifier(int count)
  {
    var chunk = new Chunk { GlobalCount = Builtins.Functions.Count };
    chunk.Add(OpCode.MakeMap, new Span(new Position(0, 1, 1), new Position(1, 1, 2)), count);

    Assert.Throws<BadFileException>(() => ChunkVerifier.Verify(chunk));
  }
}

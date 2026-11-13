namespace Fors.Tests;

// Sets, a built-in kind of value like maps: Set[T] holds each value at most
// once, in the order of map keys. The prelude's push, remove, has and length
// work on them, as does for; std.sets makes them and combines them.
public class SetTests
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

  private static string[] Lines(string source) => Run("use std.sets\n" + source).TrimEnd('\n').Split('\n');

  private static (string Message, string Covered) Error(string source)
  {
    source = "use std.sets\n" + source;
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze("use std.sets\n" + source).Symbols.Last(s => s.Name == name).Type;

  [Theory]
  [InlineData("[3, 1, 3, 2] >> sets.from_list", "Set([1, 2, 3])")]
  [InlineData("[] >> sets.from_list", "Set([])")]
  [InlineData("[\"b\", \"a\", \"b\"] >> sets.from_list", "Set([\"a\", \"b\"])")]
  [InlineData("[(1, 2), (0, 5), (1, 2)] >> sets.from_list", "Set([(0, 5), (1, 2)])")]
  [InlineData("[[1, 2] >> sets.from_list, [] >> sets.from_list] >> sets.from_list", "Set([Set([]), Set([1, 2])])")]
  public void ASet_HoldsEachValueOnce_InOrder(string expression, string expected)
  {
    Assert.Equal([expected], Lines($"{expression} >> print"));
  }

  [Fact]
  public void ThePreludesFunctions_WorkOnSets()
  {
    const string code = """
      [1, 2] >> sets.from_list -> mut seen
      seen >> push(3) => seen
      seen >> push(3) => seen
      seen >> print
      seen >> length >> print
      (seen >> has(2)) >> print
      (seen >> has(9)) >> print
      seen >> remove(2) >> print
      seen >> remove(9) >> print
      seen >> for n { n * 10 } >> print
      """;

    Assert.Equal(["Set([1, 2, 3])", "3", "true", "false", "Set([1, 3])", "Set([1, 2, 3])", "[10, 20, 30]"],
      Lines(code));
  }

  // Like every value, a set never changes: push and remove give new ones.
  [Fact]
  public void ASet_HasValueSemantics()
  {
    const string code = """
      [1] >> sets.from_list -> a
      a >> push(2) -> b
      b >> remove(1) -> c
      a >> print
      b >> print
      c >> print
      """;

    Assert.Equal(["Set([1])", "Set([1, 2])", "Set([2])"], Lines(code));
  }

  [Fact]
  public void SetsCombine()
  {
    const string code = """
      [1, 2, 3] >> sets.from_list -> a
      [2, 3, 4] >> sets.from_list -> b
      a >> sets.union(b) >> print
      a >> sets.intersection(b) >> print
      a >> sets.difference(b) >> print
      (a >> sets.intersection(b) >> sets.is_subset(a)) >> print
      (a >> sets.is_subset(b)) >> print
      [3, 1] >> sets.from_list >> sets.to_list >> print
      """;

    Assert.Equal(["Set([1, 2, 3, 4])", "Set([2, 3])", "Set([1])", "true", "false", "[1, 3]"], Lines(code));
  }

  [Fact]
  public void Sets_AreEqualByTheirItems_AndCanBeKeysAndOrdered()
  {
    const string code = """
      [1, 2] >> sets.from_list -> a
      [2, 1, 2] >> sets.from_list -> b
      (a == b) >> print
      (a == ([1] >> sets.from_list)) >> print
      [a: "x"] >> get(b) >> print
      ([1] >> sets.from_list < ([2] >> sets.from_list)) >> print
      [[3] >> sets.from_list, a] >> std.lists.sort >> print
      "{a}" >> print
      """;

    Assert.Equal(["true", "false", "x", "true", "[Set([1, 2]), Set([3])]", "Set([1, 2])"], Lines(code));
  }

  // The usual search: a set of the places seen, grown as the search goes.
  [Fact]
  public void ASearch_KeepsTheSeenPlacesInASet()
  {
    const string code = """
      fn reachable(walls: Set[(int, int)], size: int): int {
        [(0, 0)] -> mut todo
        [(0, 0)] >> sets.from_list -> mut seen
        while todo >> length > 0 {
          todo >> last ?? (0, 0) -> (x, y)
          todo >> slice(0..(todo >> length) - 1) => todo
          [(x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)] >> for (nx, ny) {
            if nx >= 0 && ny >= 0 && nx < size && ny < size && !(walls >> has((nx, ny))) && !(seen >> has((nx, ny))) {
              seen >> push((nx, ny)) => seen
              todo >> push((nx, ny)) => todo
            }
          }
        }
        seen >> length
      }
      [(1, 0), (1, 1), (0, 2), (1, 2)] >> sets.from_list >> reachable(3) >> print
      [(1, 1)] >> sets.from_list >> reachable(3) >> print
      """;

    Assert.Equal(["2", "8"], Lines(code));
  }

  [Theory]
  [InlineData("[1] >> sets.from_list -> s", "s", "Set[int]")]
  [InlineData("[1] >> sets.from_list >> sets.to_list -> s", "s", "[int]")]
  [InlineData("[\"a\"] >> sets.from_list >> for w { w } -> s", "s", "[string]")]
  [InlineData("[] >> sets.from_list -> mut s: Set[(int, int)]", "s", "Set[(int, int)]")]
  public void Sets_HaveTypes(string code, string name, string type)
  {
    Assert.Equal(type, TypeOf(code, name));
  }

  [Theory]
  [InlineData("[1] >> sets.from_list >> push(\"a\") -> _s", "expected int, found string", "\"a\"")]
  [InlineData("([1] >> sets.from_list >> has(\"a\")) >> print", "expected int, found string", "\"a\"")]
  [InlineData("[1] >> sets.from_list -> s: [int]", "expected [int], found Set[int]", "[1] >> sets.from_list")]
  [InlineData("[1] -> s: Set[int]", "expected Set[int], found [int]", "[1]")]
  [InlineData("[1] >> sets.from_list -> s: Set[int, int]", "'Set' takes 1 type argument: Set[T]", "Set[int, int]")]
  [InlineData("[1] >> sets.from_list >> sets.union([2]) -> _s", "expected Set[int], found [int]", "[2]")]
  [InlineData("5 >> sets.to_list -> _s", "expected set, found int", "5")]
  public void SetsAreChecked(string code, string message, string covered)
  {
    Assert.Equal((message, covered), Error(code));
  }

  [Fact]
  public void AFunction_CantBeInASet()
  {
    var (_, diagnostics) = RunWithDiagnostics("use std.sets\nfn f(x: int): int { x }\n[f] >> std.sets.from_list -> _s");

    Assert.StartsWith("can't use <fn f> as a map key", Assert.Single(diagnostics).Message);
  }

  // A program's own struct, enum or case named Set is that, not the prelude's
  // Set, as a program's own function replaces a built-in.
  [Theory]
  [InlineData("struct Set { n: int }\nfn f(s: Set): Set { s }\nSet(n: 1) >> f >> print", "Set(n: 1)")]
  [InlineData("enum E { Set(int), Other }\nSet(5) >> print", "Set(5)")]
  [InlineData("enum E { Set(int), Other }\nSet(6) >> match { Set(n) { n } Other { 0 } } >> print", "6")]
  [InlineData("enum E { Set(int), Other }\n[1, 2] >> std.lists.map(Set) >> print", "[Set(1), Set(2)]")]
  [InlineData("enum G { Set, Gone }\nSet >> print", "Set")]
  public void AProgramsOwnSet_IsItsOwn(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(code));
  }

  [Fact]
  public void AProgramsOwnStructNamedSet_IsntAValue()
  {
    var (_, diagnostics) = RunWithDiagnostics("struct Set { n: int }\nSet -> _s");

    Assert.Equal("'Set' is a struct, not a value", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Sets_SurviveABuiltFile()
  {
    var built = Pipeline.Build("use std.sets\n[2, 1, 2] >> sets.from_list >> push(5) >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("Set([1, 2, 5])\n", output.ToString());
  }

  // Set(items) makes one, as string and int convert, so a printed set reads
  // back as the same set.
  [Theory]
  [InlineData("Set([3, 1, 3])", "Set([1, 3])")]
  [InlineData("[(1, 2)] >> Set >> push((0, 0))", "Set([(0, 0), (1, 2)])")]
  [InlineData("Set([Set([1]), Set([])])", "Set([Set([]), Set([1])])")]
  [InlineData("Set([\"b\", \"a\"])", "Set([\"a\", \"b\"])")]
  public void SetOfAList_MakesOne_AndPrintsAsItIsMade(string expression, string expected)
  {
    var printed = Run($"{expression} >> print").TrimEnd('\n');

    Assert.Equal(expected, printed);
    Assert.Equal(printed, Run($"{printed} >> print").TrimEnd('\n'));
  }

  [Fact]
  public void SetOfAList_HasTheItemsType()
  {
    Assert.Equal("Set[string]", TypeOf("Set([\"a\"]) -> s", "s"));
  }
}

namespace Fors.Tests;

// The built-ins for maps (get, get_or, length, has, set, remove, keys,
// values, entries), run as whole programs, and the list and range cases that has
// and set share with them. Maps are values like lists: set and remove return a new
// map and never change the one passed in. Keys are kept in a fixed order,
// so keys, values and entries always come out the same way.
public class MapBuiltinsTests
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

  private static Diagnostic RunError(string source) =>
    Assert.Single(RunWithDiagnostics(source).Diagnostics);

  // Errors from a built-in point at the whole call.
  private static void AssertErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // get

  [Theory]
  [InlineData("[\"a\": 1, \"b\": 2] >> get(\"b\") >> print", "2\n")]
  [InlineData("[0: \"zero\", 1: \"one\"] >> get(0) >> print", "zero\n")]
  [InlineData("[[3, 4]: \"#\"] >> get([3, 4]) >> print", "#\n")]
  [InlineData("[true: 1, false: 0] >> get(false) >> print", "0\n")]
  [InlineData("[none: \"nothing\"] >> get(none) >> print", "nothing\n")]
  [InlineData("[(1..3): \"r\"] >> get(1..3) >> print", "r\n")]
  [InlineData("[[\"k\": 1]: \"m\"] >> get([\"k\": 1]) >> print", "m\n")]
  [InlineData("[\"a\\nb\": 1] >> get(\"a\\nb\") >> print", "1\n")]
  [InlineData("[\"f\": [1, 2]] >> get(\"f\") >> get(1) >> print", "2\n")]
  [InlineData("get([\"a\": 1], \"a\") >> print", "1\n")]
  public void Get_LooksUpAKey(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // A map with int keys is still a map: get looks up the key, it doesn't
  // count positions.
  [Fact]
  public void GetOnIntKeys_IsALookupNotAnIndex()
  {
    Assert.Equal("ten\n", Run("[10: \"ten\", 20: \"twenty\"] >> get(10) >> print"));
  }

  [Theory]
  [InlineData("[\"a\": 1] >> get(\"z\")", "key \"z\" not found")]
  [InlineData("[:] >> get(1)", "key 1 not found")]
  [InlineData("[1: \"a\"] >> get(\"1\")", "key \"1\" not found")]
  [InlineData("[[1, 2]: true] >> get([2, 1])", "key [2, 1] not found")]
  [InlineData("[\"a\": 1] >> get(none)", "key none not found")]
  [InlineData("[\"a\": 1] >> get(\"a\\n\")", "key \"a\\n\" not found")]
  public void GetOfAMissingKey_IsARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  [Theory]
  [InlineData("[\"a\": 1] >> get(print)", "can't use <native fn print> as a map key")]
  [InlineData("[\"a\": 1] >> get([print])", "can't use [<native fn print>] as a map key")]
  public void GetWithAFunctionAsKey_IsARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  // get_or: get without the error. A missing key, or an index outside a
  // list or range, gives the fallback instead.

  [Theory]
  [InlineData("[\"a\": 1] >> get_or(\"a\", 0) >> print", "1\n")]
  [InlineData("[\"a\": 1] >> get_or(\"z\", 0) >> print", "0\n")]
  [InlineData("[:] >> get_or(1, \"nothing\") >> print", "nothing\n")]
  [InlineData("[1: \"a\"] >> get_or(\"1\", \"?\") >> print", "?\n")]
  [InlineData("[[3, 4]: \"#\"] >> get_or([3, 4], \".\") >> print", "#\n")]
  [InlineData("[[3, 4]: \"#\"] >> get_or([4, 3], \".\") >> print", ".\n")]
  [InlineData("[none: 1] >> get_or(none, 0) >> print", "1\n")]
  [InlineData("[:] >> get_or(\"k\", [1, 2]) >> print", "[1, 2]\n")]
  [InlineData("[:] >> get_or(\"k\", print) >> print", "<native fn print>\n")]
  [InlineData("get_or([\"a\": 1], \"a\", 0) >> print", "1\n")]
  public void GetOrOnAMap_GivesTheValueOrTheFallback(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // A stored none is a value like any other: only a missing key falls back.
  [Fact]
  public void GetOrOfAStoredNone_GivesNoneNotTheFallback()
  {
    Assert.Equal("none\n", Run("[\"a\": none] >> get_or(\"a\", 0) >> print"));
  }

  // A function can never be in a map, so asking for one finds nothing.
  [Theory]
  [InlineData("[\"a\": 1] >> get_or(print, 0) >> print")]
  [InlineData("[\"a\": 1] >> get_or([print], 0) >> print")]
  [InlineData("[[1]: 1] >> get_or([print], 0) >> print")]
  [InlineData("[:] >> get_or([\"k\": print], 0) >> print")]
  public void GetOrWithAFunctionAsKey_GivesTheFallback(string source)
  {
    Assert.Equal("0\n", Run(source));
  }

  [Theory]
  [InlineData("[5, 6] >> get_or(0, -1) >> print", "5\n")]
  [InlineData("[5, 6] >> get_or(1, -1) >> print", "6\n")]
  [InlineData("[5, 6] >> get_or(2, -1) >> print", "-1\n")]
  [InlineData("[5, 6] >> get_or(-1, 0) >> print", "0\n")]
  [InlineData("[] >> get_or(0, \"empty\") >> print", "empty\n")]
  [InlineData("[none] >> get_or(0, 1) >> print", "none\n")]
  [InlineData("(10..13) >> get_or(0, 0) >> print", "10\n")]
  [InlineData("(10..13) >> get_or(2, 0) >> print", "12\n")]
  [InlineData("(10..13) >> get_or(3, 0) >> print", "0\n")]
  [InlineData("(10..13) >> get_or(-1, 0) >> print", "0\n")]
  [InlineData("(1..=3) >> get_or(2, 0) >> print", "3\n")]
  [InlineData("(-5..0) >> get_or(0, 0) >> print", "-5\n")]
  [InlineData("(3..3) >> get_or(0, \"x\") >> print", "x\n")]
  [InlineData("(5..1) >> get_or(0, \"x\") >> print", "x\n")]
  public void GetOrOnAListOrRange_GivesTheItemOrTheFallback(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // The counting pattern get_or was made for.
  [Fact]
  public void GetOr_CountsWords()
  {
    const string source = """
      [:] -> mut counts
      "b a c a b a" >> std.strings.words >> for w {
        (counts >> get_or(w, 0)) + 1 -> n
        counts >> set(w, n) => counts
      }
      counts >> print
      """;

    Assert.Equal("[\"a\": 3, \"b\": 2, \"c\": 1]\n", Run(source));
  }

  // Cells outside a grid of rows read as a blank, with no bounds checks.
  [Fact]
  public void GetOr_ReadsAroundTheEdgeOfAGrid()
  {
    const string source = """
      [[".", "#"], ["#", "."]] -> grid
      [[0, 0], [1, 0], [2, 0], [0, -1], [1, 1], [0, 2]] >> for p {
        grid >> get_or(p >> get(1), []) >> get_or(p >> get(0), " ")
      } >> print
      """;

    Assert.Equal("[\".\", \"#\", \" \", \" \", \".\", \" \"]\n", Run(source));
  }

  // Arguments are evaluated before the call, so the fallback is computed
  // even when the key is found.
  [Fact]
  public void GetOr_EvaluatesTheFallbackEvenWhenTheKeyIsFound()
  {
    Assert.Equal("fallback\n1\n", Run("[\"a\": 1] >> get_or(\"a\", \"fallback\" >> print) >> print"));
  }

  [Fact]
  public void GetOr_LeavesTheMapAlone()
  {
    const string source = """
      ["a": 1] -> m
      m >> get_or("z", 0) >> print
      m >> print
      """;

    Assert.Equal("0\n[\"a\": 1]\n", Run(source));
  }

  // Only "not there" falls back; the wrong kind of collection or index is
  // still a mistake in the program.
  [Theory]
  [InlineData("\"abc\" >> get_or(0, \"\")", "expected list, map or range, found string (use 'std.strings.chars' first)")]
  [InlineData("5 >> get_or(0, 0)", "expected list, map or range, found int")]
  [InlineData("none >> get_or(0, 0)", "expected list, map or range, found none")]
  [InlineData("[1, 2] >> get_or(\"a\", 0)", "expected int, found string")]
  [InlineData("(1..3) >> get_or(none, 0)", "expected int, found none")]
  [InlineData("[:] >> get_or(1)", "'get_or' takes 3 arguments, got 2")]
  public void GetOrWithTheWrongArguments_IsARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  // length

  [Theory]
  [InlineData("[:] >> length >> print", "0\n")]
  [InlineData("[\"a\": 1, \"b\": 2] >> length >> print", "2\n")]
  [InlineData("[:] >> set(1, 1) >> set(2, 2) >> length >> print", "2\n")]
  [InlineData("[:] >> set(1, 1) >> set(1, 2) >> length >> print", "1\n")]
  public void Length_CountsTheEntries(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // has

  [Theory]
  [InlineData("[\"a\": 1] >> has(\"a\") >> print", "true\n")]
  [InlineData("[\"a\": 1] >> has(\"b\") >> print", "false\n")]
  [InlineData("[:] >> has(none) >> print", "false\n")]
  [InlineData("[none: 1] >> has(none) >> print", "true\n")]
  [InlineData("[[3, 4]: true] >> has([3, 4]) >> print", "true\n")]
  [InlineData("[1: true] >> has(\"1\") >> print", "false\n")]
  public void HasOnAMap_AsksAboutKeys(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // A function can never be a key, so it is never in a map: has says false
  // instead of reporting an error.
  [Theory]
  [InlineData("[\"a\": 1] >> has(print) >> print")]
  [InlineData("[\"a\": 1] >> has([print]) >> print")]
  [InlineData("[[1]: 1] >> has([print]) >> print")]
  public void HasWithAFunction_IsFalse(string source)
  {
    Assert.Equal("false\n", Run(source));
  }

  // On a list, has asks about items, not indices, compared as == does.
  [Theory]
  [InlineData("[5, 6] >> has(6) >> print", "true\n")]
  [InlineData("[5, 6] >> has(1) >> print", "false\n")]
  [InlineData("[] >> has(none) >> print", "false\n")]
  [InlineData("[none] >> has(none) >> print", "true\n")]
  [InlineData("[1] >> has(\"1\") >> print", "false\n")]
  [InlineData("[[1, 2]] >> has([1, 2]) >> print", "true\n")]
  [InlineData("[[\"a\": 1]] >> has([\"a\": 1]) >> print", "true\n")]
  [InlineData("[print] >> has(print) >> print", "true\n")]
  [InlineData("[print] >> has(write) >> print", "false\n")]
  [InlineData("\"a b\" >> std.strings.words >> has(\"b\") >> print", "true\n")]
  public void HasOnAList_AsksAboutItems(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // On a range, has asks whether a number is among its numbers: from the
  // start up to, but not including, the stored end. Empty and backwards
  // ranges have none, and a value that isn't an int is never in one.
  [Theory]
  [InlineData("(1..5) >> has(1) >> print", "true\n")]
  [InlineData("(1..5) >> has(4) >> print", "true\n")]
  [InlineData("(1..5) >> has(5) >> print", "false\n")]
  [InlineData("(1..5) >> has(0) >> print", "false\n")]
  [InlineData("(1..=5) >> has(5) >> print", "true\n")]
  [InlineData("(1..=5) >> has(6) >> print", "false\n")]
  [InlineData("(-5..0) >> has(-5) >> print", "true\n")]
  [InlineData("(-5..0) >> has(0) >> print", "false\n")]
  [InlineData("(3..3) >> has(3) >> print", "false\n")]
  [InlineData("(5..1) >> has(5) >> print", "false\n")]
  [InlineData("(5..1) >> has(3) >> print", "false\n")]
  [InlineData("(5..1) >> has(1) >> print", "false\n")]
  [InlineData("(0..2147483647) >> has(2147483646) >> print", "true\n")]
  [InlineData("(0..2147483647) >> has(2147483647) >> print", "false\n")]
  [InlineData("(1..5) >> has(\"3\") >> print", "false\n")]
  [InlineData("(1..5) >> has(none) >> print", "false\n")]
  [InlineData("(1..5) >> has(true) >> print", "false\n")]
  [InlineData("(1..5) >> has([3]) >> print", "false\n")]
  [InlineData("(1..5) >> has(2..3) >> print", "false\n")]
  [InlineData("(1..5) >> has(print) >> print", "false\n")]
  [InlineData("has(0..10, 7) >> print", "true\n")]
  public void HasOnARange_AsksAboutItsNumbers(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void HasOnARange_AgreesWithLoopingOverIt()
  {
    const string source = """
      2..6 -> r
      -1..=8 >> for n { (r >> has(n)) == (r >> for i { i } >> has(n)) } >> print
      """;

    Assert.Equal("[true, true, true, true, true, true, true, true, true, true]\n", Run(source));
  }

  // set on a map

  [Theory]
  [InlineData("[:] >> set(\"a\", 1) >> print", "[\"a\": 1]\n")]
  [InlineData("[\"a\": 1] >> set(\"a\", 2) >> print", "[\"a\": 2]\n")]
  [InlineData("[:] >> set(\"b\", 2) >> set(\"a\", 1) >> print", "[\"a\": 1, \"b\": 2]\n")]
  [InlineData("[:] >> set([3, 4], \"#\") >> print", "[[3, 4]: \"#\"]\n")]
  [InlineData("[:] >> set(1, none) >> print", "[1: none]\n")]
  [InlineData("[:] >> set(\"k\", [\"x\": [1]]) >> print", "[\"k\": [\"x\": [1]]]\n")]
  [InlineData("set([:], 1, 2) >> print", "[1: 2]\n")]
  public void SetOnAMap_AddsOrReplacesAnEntry(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // Only keys are restricted: a function can be a value, and calls work on
  // what get returns.
  [Fact]
  public void SetOnAMap_TakesAFunctionAsValue()
  {
    const string source = """
      [:] >> set("say", print) -> actions
      (actions >> get("say"))("hi")
      """;

    Assert.Equal("hi\n", Run(source));
  }

  [Theory]
  [InlineData("[:] >> set(print, 1)", "can't use <native fn print> as a map key")]
  [InlineData("[:] >> set([print], 1)", "can't use [<native fn print>] as a map key")]
  [InlineData("[:] >> set([\"a\": print], 1)", "can't use [\"a\": <native fn print>] as a map key")]
  public void SetWithAFunctionAsKey_IsARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  [Fact]
  public void SetOnAMap_LeavesTheOriginalAlone()
  {
    const string source = """
      ["a": 1] -> mut m
      m -> copy
      m >> set("a", 2) >> set("b", 3) => m
      m >> print
      copy >> print
      """;

    Assert.Equal("[\"a\": 2, \"b\": 3]\n[\"a\": 1]\n", Run(source));
  }

  [Fact]
  public void SetOnAMap_CountsWords()
  {
    const string source = """
      [:] -> mut counts
      "b a c a b a" >> std.strings.words >> for w {
        if counts >> has(w) { counts >> get(w) } else { 0 } -> seen
        counts >> set(w, seen + 1) => counts
      }
      counts >> print
      """;

    Assert.Equal("[\"a\": 3, \"b\": 2, \"c\": 1]\n", Run(source));
  }

  // A sparse grid keyed by [x, y], the shape Advent of Code puzzles use.
  [Fact]
  public void SetOnAMap_BuildsAGrid()
  {
    const string source = """
      "#.\n.#" >> std.strings.lines -> rows
      [:] -> mut walls
      0..(rows >> length) >> for y {
        rows >> get(y) >> std.strings.chars -> row
        0..(row >> length) >> for x {
          if row >> get(x) == "#" { walls >> set([x, y], true) => walls }
        }
      }
      walls >> std.maps.keys >> print
      walls >> has([1, 1]) >> print
      walls >> has([1, 0]) >> print
      """;

    Assert.Equal("[[0, 0], [1, 1]]\ntrue\nfalse\n", Run(source));
  }

  [Fact]
  public void SetOnAMap_ManyEntries()
  {
    const string source = """
      [:] -> mut squares
      0..2000 >> for i { squares >> set(i, i * i) => squares }
      squares >> length >> print
      squares >> get(1999) >> print
      """;

    Assert.Equal("2000\n3996001\n", Run(source));
  }

  // set on a list

  [Theory]
  [InlineData("[1, 2, 3] >> set(1, 9) >> print", "[1, 9, 3]\n")]
  [InlineData("[1, 2, 3] >> set(0, 9) >> print", "[9, 2, 3]\n")]
  [InlineData("[1, 2, 3] >> set(2, 9) >> print", "[1, 2, 9]\n")]
  [InlineData("[1] >> set(0, \"x\") >> print", "[\"x\"]\n")]
  [InlineData("[1, 2] >> set(0, none) >> print", "[none, 2]\n")]
  public void SetOnAList_ReplacesAnItem(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void SetOnAList_LeavesTheOriginalAlone()
  {
    const string source = """
      [1, 2, 3] -> xs
      xs >> set(1, 9) -> ys
      xs >> print
      ys >> print
      """;

    Assert.Equal("[1, 2, 3]\n[1, 9, 3]\n", Run(source));
  }

  // A grid as a list of rows: changing one cell sets the cell in its row
  // and the row in the grid.
  [Fact]
  public void SetOnAList_ChangesACellInAGrid()
  {
    const string source = """
      [[0, 0], [0, 0]] -> mut grid
      grid >> set(1, grid >> get(1) >> set(0, 5)) => grid
      grid >> print
      """;

    Assert.Equal("[[0, 0], [5, 0]]\n", Run(source));
  }

  [Theory]
  [InlineData("[1, 2, 3] >> set(3, 0)", "index 3 is out of range for a list of 3 items")]
  [InlineData("[1] >> set(1, 0)", "index 1 is out of range for a list of 1 item")]
  [InlineData("[] >> set(0, 1)", "index 0 is out of range for a list of 0 items")]
  [InlineData("[1, 2] >> set(-1, 0)", "index -1 is out of range for a list of 2 items")]
  [InlineData("[1] >> set(\"0\", 2)", "expected int, found string")]
  [InlineData("\"abc\" >> set(0, \"x\")", "expected list or map, found string")]
  [InlineData("(1..3) >> set(0, 1)", "expected list or map, found range")]
  [InlineData("none >> set(0, 1)", "expected list or map, found none")]
  [InlineData("[1] >> set(0)", "'set' takes 3 arguments, got 2")]
  public void SetWithTheWrongArguments_IsARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  // remove

  [Theory]
  [InlineData("[\"a\": 1, \"b\": 2] >> remove(\"a\") >> print", "[\"b\": 2]\n")]
  [InlineData("[\"a\": 1] >> remove(\"a\") >> print", "[:]\n")]
  [InlineData("[[3, 4]: true] >> remove([3, 4]) >> print", "[:]\n")]
  public void Remove_TakesTheKeyOut(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // Removing what isn't there gives the same map back, a function included,
  // since it can never be a key.
  [Theory]
  [InlineData("[\"a\": 1] >> remove(\"z\") >> print")]
  [InlineData("[\"a\": 1] >> remove(print) >> print")]
  [InlineData("[\"a\": 1] >> remove([print]) >> print")]
  public void RemoveOfAMissingKey_GivesTheSameMap(string source)
  {
    Assert.Equal("[\"a\": 1]\n", Run(source));
  }

  [Fact]
  public void Remove_LeavesTheOriginalAlone()
  {
    const string source = """
      ["a": 1, "b": 2] -> m
      m >> remove("a") -> smaller
      m >> print
      smaller >> print
      """;

    Assert.Equal("[\"a\": 1, \"b\": 2]\n[\"b\": 2]\n", Run(source));
  }

  // keys, values and entries

  [Theory]
  [InlineData("[\"b\": 1, \"a\": 2] >> std.maps.keys >> print", "[\"a\", \"b\"]\n")]
  [InlineData("[\"b\": 1, \"a\": 2] >> std.maps.values >> print", "[2, 1]\n")]
  [InlineData("[\"b\": 1, \"a\": 2] >> std.maps.entries >> print", "[[\"a\", 2], [\"b\", 1]]\n")]
  [InlineData("[:] >> std.maps.keys >> print", "[]\n")]
  [InlineData("[:] >> std.maps.values >> print", "[]\n")]
  [InlineData("[:] >> std.maps.entries >> print", "[]\n")]
  public void KeysValuesAndEntries_ComeInKeyOrder(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // Keys come in their kind's order, and values follow their keys. A map's
  // keys are of one kind (a mixed map is a compile error); the order across
  // kinds is tested on the comparer, in MapKeyComparerTests.
  [Theory]
  [InlineData("[3: \"c\", 1: \"a\", 2: \"b\"]", "[1, 2, 3]", "[\"a\", \"b\", \"c\"]")]
  [InlineData("[[2]: 1, [1, 5]: 2, [1]: 3]", "[[1], [1, 5], [2]]", "[3, 2, 1]")]
  [InlineData("[(2..3): 1, (1..2): 2]", "[1..2, 2..3]", "[2, 1]")]
  public void Keys_ComeInTheirKindsOrder(string literal, string keys, string values)
  {
    var source = $"{literal} -> m\nm >> std.maps.keys >> print\nm >> std.maps.values >> print";

    Assert.Equal($"{keys}\n{values}\n", Run(source));
  }

  [Fact]
  public void Keys_LoopOverAMap()
  {
    const string source = """
      ["apples": 3, "pears": 1] -> stock
      stock >> std.maps.keys >> for name { name ++ ": " ++ (stock >> get(name) >> string) } >> print
      """;

    Assert.Equal("[\"apples: 3\", \"pears: 1\"]\n", Run(source));
  }

  [Fact]
  public void Entries_LoopOverAMap()
  {
    const string source = """
      ["x": 1, "y": 2] >> std.maps.entries >> for pair { (pair >> get(0)) ++ "=" ++ (pair >> get(1) >> string) } >> print
      """;

    Assert.Equal("[\"x=1\", \"y=2\"]\n", Run(source));
  }

  [Theory]
  [InlineData("5 >> has(1)", "expected list, map or range, found int")]
  [InlineData("\"abc\" >> has(\"a\")", "expected list, map or range, found string")]
  [InlineData("none >> has(none)", "expected list, map or range, found none")]
  [InlineData("[:] >> std.maps.keys(1)", "'std.maps.keys' takes 1 argument, got 2")]
  [InlineData("[:] >> remove", "'remove' takes 2 arguments, got 1")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    AssertErrorAtTheCall(source, message);
  }

  // remove has one shape, so the type checker knows it takes a map and
  // reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("[1] >> remove(0)", "expected [unknown: unknown], found [int]", "[1]")]
  [InlineData("\"a\" >> remove(0)", "expected [unknown: unknown], found string", "\"a\"")]
  public void RemoveOnANonMap_IsACompileError(string source, string message, string covered)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output);
  }

  [Theory]
  [InlineData("get_or")]
  [InlineData("has")]
  [InlineData("set")]
  [InlineData("remove")]
  [InlineData("std.maps.keys")]
  [InlineData("std.maps.values")]
  [InlineData("std.maps.entries")]
  public void EachBuiltin_IsAValue(string fullPath)
  {
    Assert.Equal($"<native fn {fullPath}>\n", Run($"{fullPath} >> print"));
  }

  // These natives have one shape, so the type checker knows what they take
  // and reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("[1] >> std.maps.keys", "expected [unknown: unknown], found [int]", "[1]")]
  [InlineData("\"a\" >> std.maps.values", "expected [unknown: unknown], found string", "\"a\"")]
  [InlineData("none >> std.maps.entries", "expected [unknown: unknown], found none", "none")]
  public void MapViews_WithTheWrongArgumentTypes_AreACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }
}

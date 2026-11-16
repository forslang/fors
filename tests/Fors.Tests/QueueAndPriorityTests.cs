namespace Fors.Tests;

// The two shapes a search needs: a queue, a list taken from the front with
// `lists.drop(1)` (a slice shares its list's storage, so it costs nothing),
// and a priority queue, a set taken from its smallest item with `sets.min`
// and `remove`.
public class QueueAndPriorityTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) RunWithErrors(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  private static string Run(string source)
  {
    var (output, errors) = RunWithErrors(source);
    Assert.Empty(errors);
    return output;
  }

  // Slices share storage but stay separate values.

  // b ends before a's end, so pushing on it copies; a ends where the
  // storage is filled to, so pushing on it writes in place, which b must
  // never see.
  [Fact]
  public void ASliceFromTheMiddle_AndItsList_GrowApart()
  {
    Assert.Equal(
      "[1, 2, 3, 4]\n[2, 3]\n[2, 3, 9]\n[1, 2, 3, 4, 8]\n",
      Run("""
        [1, 2, 3, 4] -> a
        a >> slice(1..3) -> b
        b >> push(9) -> c
        a >> push(8) -> d
        a >> print
        b >> print
        c >> print
        d >> print
        """));
  }

  // b ends where a does, so it grows in place, and a then has to copy.
  [Fact]
  public void ASliceToTheEnd_GrowsInPlace_AndTheListCopies()
  {
    Assert.Equal(
      "[1, 2, 3]\n[2, 3, 4]\n[1, 2, 3, 5]\n[2, 3, 4]\n",
      Run("""
        [1, 2, 3] -> a
        a >> slice(1..3) -> b
        b >> push(4) -> c
        a >> push(5) -> d
        a >> print
        c >> print
        d >> print
        c >> print
        """));
  }

  [Theory]
  [InlineData("xs >> print", "[3, 4, 5]")]
  [InlineData("xs >> length >> print", "3")]
  [InlineData("xs >> get(0) >> print", "3")]
  [InlineData("xs >> get(3) >> print", "none")]
  [InlineData("xs >> last >> print", "5")]
  [InlineData("(xs == [3, 4, 5]) >> print", "true")]
  [InlineData("xs >> for x { x * 10 } >> print", "[30, 40, 50]")]
  [InlineData("[xs: 1] >> get([3, 4, 5]) >> print", "1")]
  [InlineData("xs >> slice(1..9) >> print", "[4, 5]")]
  [InlineData("xs >> slice(1..2) >> slice(0..1) >> print", "[4]")]
  [InlineData("xs >> std.lists.reverse >> print", "[5, 4, 3]")]
  [InlineData("xs >> std.lists.sort >> print", "[3, 4, 5]")]
  [InlineData("(xs ++ xs) >> print", "[3, 4, 5, 3, 4, 5]")]
  [InlineData("xs >> std.lists.drop(3) >> print", "[]")]
  public void ASlice_IsJustItsItems(string use, string expected)
  {
    Assert.Equal(expected + "\n", Run($"[1, 2, 3, 4, 5, 6] >> slice(2..5) -> xs\n{use}"));
  }

  // 100,000 rounds over a queue of about 50,000 items: copying the queue
  // at every drop would be billions of copies.
  [Fact]
  public void AListUsedAsAQueue_TakesFromTheFrontCheaply()
  {
    const string source = """
      0..50000 >> for i { i } -> mut queue
      0 -> mut total
      0 -> mut rounds
      while rounds < 100000 {
        queue >> get(0) ?? break -> next
        queue >> std.lists.drop(1) => queue
        total + next => total
        if rounds % 2 == 0 { queue >> push(rounds) => queue }
        rounds + 1 => rounds
      }
      total >> print
      queue >> length >> print
      """;

    Assert.Equal("3749925000\n0\n", Run(source));
  }

  // A breadth-first search over a grid, the queue a list of positions.
  [Fact]
  public void ABreadthFirstSearch_FindsTheShortestPath()
  {
    const string source = """
      [
        "S.#.....",
        ".##.###.",
        "....#...",
        "###.#.#E",
      ] -> grid
      fn at(grid: [string], x: int, y: int): string {
        grid >> get(y) ?? "" >> std.strings.chars >> get(x) ?? "#"
      }
      [(0, 0)] -> mut queue
      [(0, 0): 0] -> mut steps
      while queue >> length > 0 {
        queue >> get(0) ?? break -> (x, y)
        queue >> std.lists.drop(1) => queue
        steps >> get((x, y)) ?? 0 -> here
        [(x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)] >> for (nx, ny) {
          if at(grid, nx, ny) != "#" && !(steps >> has((nx, ny))) {
            steps >> set((nx, ny), here + 1) => steps
            queue >> push((nx, ny)) => queue
          }
        }
      }
      steps >> get((7, 3)) >> print
      """;

    Assert.Equal("14\n", Run(source));
  }

  // sets.min and sets.max.

  [Theory]
  [InlineData("Set([3, 1, 2])", "1", "3")]
  [InlineData("Set([\"b\", \"a\", \"c\"])", "\"a\"", "\"c\"")]
  [InlineData("Set([2.5, -1.0, 0.0])", "-1.0", "2.5")]
  [InlineData("Set([(2, \"a\"), (1, \"z\"), (1, \"b\")])", "(1, \"b\")", "(2, \"a\")")]
  [InlineData("Set([[2], [1, 5], [1]])", "[1]", "[2]")]
  [InlineData("Set([true, false])", "false", "true")]
  public void MinAndMax_GiveTheEndsOfTheSet(string set, string min, string max)
  {
    Assert.Equal($"[{min}, {max}]\n", Run($"{set} -> s\n[s >> std.sets.min, s >> std.sets.max] >> print"));
  }

  // The set's own order is the one `<` and lists.min use, for every type
  // that is ordered.
  [Theory]
  [InlineData("[\"é\", \"e\", \"z\", \"👋\", \"\\u{e000}\"]")]
  [InlineData("[[1, 2], [1], [0, 9, 9], []]")]
  [InlineData("[(1, [2]), (1, []), (0, [5])]")]
  [InlineData("[Pos(x: 2, y: 1), Pos(x: 1, y: 9), Pos(x: 1, y: 2)]")]
  [InlineData("[Big, Small(3), Small(1)]")]
  public void TheSetsEnds_AreTheListsMinAndMax(string items)
  {
    var declarations = "struct Pos: Ordered { x: int, y: int }\nenum Size: Ordered { Small(int), Big }\n";
    var source = declarations + $"""
      {items.Replace("\\u{e000}", "\uE000")} -> xs
      (Set(xs) >> std.sets.min == xs >> std.lists.min) >> print
      (Set(xs) >> std.sets.max == xs >> std.lists.max) >> print
      """;

    Assert.Equal("true\ntrue\n", Run(source));
  }

  [Theory]
  [InlineData("min")]
  [InlineData("max")]
  public void TheEndsOfAnEmptySet_AreNone(string end)
  {
    Assert.Equal("none\n", Run($"[] >> Set -> s\ns >> push(1) >> remove(1) >> std.sets.{end} >> print"));
  }

  [Fact]
  public void TheEndsOfASetThatIsntOrdered_AreAnError()
  {
    var (_, errors) = RunWithErrors("struct P { x: int }\nSet([P(x: 1)]) >> std.sets.min >> print");

    Assert.Contains(errors, e => e.Message.Contains("isn't ordered"));
  }

  // Dijkstra over a grid of costs, the frontier a set of (cost, position).
  [Fact]
  public void ASetAsAPriorityQueue_FindsTheCheapestPath()
  {
    const string source = """
      use std.sets
      [
        [1, 1, 6, 3, 7],
        [1, 3, 8, 1, 3],
        [2, 1, 3, 6, 5],
        [3, 6, 9, 4, 9],
        [7, 4, 6, 3, 4],
      ] -> grid
      Set([(0, (0, 0))]) -> mut frontier
      [(0, 0): 0] -> mut best
      while true {
        frontier >> sets.min ?? break -> (cost, (x, y))
        frontier >> remove((cost, (x, y))) => frontier
        if (x, y) == (4, 4) { break }
        [(x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)] >> for (nx, ny) {
          grid >> get(ny) ?? [] >> get(nx) ?? continue -> step
          if cost + step < (best >> get((nx, ny)) ?? 1000000) {
            best >> set((nx, ny), cost + step) => best
            frontier >> push((cost + step, (nx, ny))) => frontier
          }
        }
      }
      best >> get((4, 4)) >> print
      """;

    Assert.Equal("24\n", Run(source));
  }
}

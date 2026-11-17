namespace Fors.Tests;

// An order written by hand: `impl Ordered for Card { fn compare(a: Card,
// b: Card): int { … } }`, for a struct or enum of the file without type
// parameters. `<`, sort, min, max and map and set keys use it; keys it
// finds as large are told apart field by field, so they stay different.
public class HandOrderTests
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

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Aces high, the suit deciding between equal ranks.
  private const string Cards = """
    enum Suit: Ordered { Clubs, Diamonds, Hearts, Spades }
    struct Card { rank: int, suit: Suit }
    impl Ordered for Card {
      fn compare(a: Card, b: Card): int {
        compare(high(a.rank), high(b.rank)) -> by_rank
        if by_rank != 0 { by_rank } else { compare(a.suit, b.suit) }
      }
    }
    fn high(rank: int): int { if rank == 1 { 14 } else { rank } }
    [Card(rank: 1, suit: Clubs), Card(rank: 10, suit: Hearts), Card(rank: 10, suit: Clubs), Card(rank: 2, suit: Spades)] -> hand

    """;

  [Theory]
  [InlineData("hand >> std.lists.sort",
    "[Card(rank: 2, suit: Spades), Card(rank: 10, suit: Clubs), Card(rank: 10, suit: Hearts), Card(rank: 1, suit: Clubs)]")]
  [InlineData("hand >> std.lists.max", "Card(rank: 1, suit: Clubs)")]
  [InlineData("hand >> std.lists.min", "Card(rank: 2, suit: Spades)")]
  [InlineData("Card(rank: 1, suit: Clubs) > Card(rank: 13, suit: Spades)", "true")]
  [InlineData("Card(rank: 5, suit: Clubs) <= Card(rank: 5, suit: Clubs)", "true")]
  [InlineData("hand >> Set >> std.sets.min", "Card(rank: 2, suit: Spades)")]
  [InlineData("hand >> Set >> std.sets.max", "Card(rank: 1, suit: Clubs)")]
  [InlineData("hand >> std.lists.sort_by(fn(c) { c }) >> std.lists.first", "Card(rank: 2, suit: Spades)")]
  [InlineData("[(Card(rank: 1, suit: Clubs), 1), (Card(rank: 3, suit: Clubs), 2)] >> std.lists.sort",
    "[(Card(rank: 3, suit: Clubs), 2), (Card(rank: 1, suit: Clubs), 1)]")]
  [InlineData("compare(Card(rank: 2, suit: Clubs), Card(rank: 1, suit: Clubs))", "-1")]
  public void AHandWrittenOrder_IsUsedEverywhere(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run(Cards + "(" + expression + ") >> print"));
  }

  // A set and a map keep keys the order finds as large apart.
  [Fact]
  public void KeysTheOrderFindsAsLarge_StayDifferent()
  {
    const string source = """
      struct Job { priority: int, name: string }
      impl Ordered for Job {
        fn compare(a: Job, b: Job): int { compare(a.priority, b.priority) }
      }
      [Job(priority: 2, name: "b"), Job(priority: 1, name: "z"), Job(priority: 2, name: "a")] -> jobs
      jobs >> Set >> length >> print
      jobs >> Set >> std.sets.to_list >> print
      [Job(priority: 2, name: "b"): 1, Job(priority: 2, name: "a"): 2] >> length >> print
      """;

    Assert.Equal("3\n[Job(priority: 1, name: \"z\"), Job(priority: 2, name: \"a\"), "
                 + "Job(priority: 2, name: \"b\")]\n2\n", Run(source));
  }

  // An enum's order by hand, and a struct deriving Ordered that holds it.
  [Fact]
  public void AnEnumsOrder_ByHand_ReachesWhatHoldsIt()
  {
    const string source = """
      enum Level { Low, High }
      impl Ordered for Level {
        fn compare(a: Level, b: Level): int {
          (a, b) >> match {
            (High, Low) { -1 }
            (Low, High) { 1 }
            _ { 0 }
          }
        }
      }
      struct Task: Ordered { level: Level, id: int }
      [Task(level: Low, id: 1), Task(level: High, id: 2)] >> std.lists.sort >> print
      """;

    Assert.Equal("[Task(level: High, id: 2), Task(level: Low, id: 1)]\n", Run(source));
  }

  [Fact]
  public void AnErrorInCompare_IsReportedWhereItIs()
  {
    const string source = """
      struct P { x: int }
      impl Ordered for P {
        fn compare(a: P, b: P): int { a.x / b.x }
      }
      [P(x: 1), P(x: 0)] >> std.lists.sort >> print
      """;

    var (_, errors) = RunWithErrors(source);

    var error = Assert.Single(errors);
    Assert.Equal("division by zero", error.Message);
    Assert.Equal("a.x / b.x", Text(source, error.Span));
  }

  [Fact]
  public void AHandWrittenOrder_RunsFromABuiltFile()
  {
    var built = Pipeline.Build(Cards + "hand >> std.lists.max >> print", "cards.fors");
    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes!, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("Card(rank: 1, suit: Clubs)\n", output.ToString());
  }

  [Theory]
  [InlineData("struct P { x: int }\nimpl Ordered for P { fn compare(a: P, b: P): bool { true } }",
    "'compare' must be fn(P, P): int here", "compare")]
  [InlineData("struct P { x: int }\nimpl Ordered for P {\n  fn compare(a: P, b: P): int { 0 }\n  fn other(a: P): int { 0 }\n}",
    "'other' is not a function of Ordered", "other")]
  [InlineData("struct P: Ordered { x: int }\nimpl Ordered for P { fn compare(a: P, b: P): int { 0 } }",
    "P already implements Ordered", "Ordered")]
  [InlineData("struct Box[T] { x: T }\nimpl Ordered for Box[int] { fn compare(a: Box[int], b: Box[int]): int { 0 } }",
    "an order can't be written for Box[int], which takes type arguments (yet)", "Box[int]")]
  [InlineData("impl Ordered for int { fn compare(a: int, b: int): int { 0 } }",
    "an order is written for a struct or enum of this file, not int", "int")]
  public void AWrongOrder_IsAnError(string source, string message, string covered)
  {
    var error = Pipeline.Compile(source).Diagnostics.First(e => e.Message == message);

    Assert.Equal(covered, Text(source, error.Span));
  }

  [Fact]
  public void ATypeWithAnOrder_IsOrdered_ForGenericFunctions()
  {
    const string source = """
      struct P { x: int }
      impl Ordered for P { fn compare(a: P, b: P): int { compare(b.x, a.x) } }
      fn smallest[T: Ordered](a: T, b: T): T { if a < b { a } else { b } }
      smallest(P(x: 1), P(x: 2)) >> print
      """;

    Assert.Equal("P(x: 2)\n", Run(source));
  }
}

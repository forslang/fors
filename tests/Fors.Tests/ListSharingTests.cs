using Fors.Runtime;

namespace Fors.Tests;

// push and ++ write into the list's own storage when nothing has been
// added to it yet, so building a list one item at a time is cheap. Lists
// sharing storage must still behave as separate values: these programs add
// to lists in every order that could let one list see another's items.
public class ListSharingTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    Assert.Empty(diagnostics);
    return output.ToString();
  }

  // b is written in place after a's items; c can't be, since b got there
  // first, so it is copied. Neither sees the other's item.
  [Fact]
  public void TwoPushesOnOneList_GiveSeparateLists()
  {
    Assert.Equal(
      "[1, 2]\n[1, 2, 3]\n[1, 2, 4]\n",
      Run("[1, 2] -> a\na >> push(3) -> b\na >> push(4) -> c\na >> print\nb >> print\nc >> print"));
  }

  [Fact]
  public void PushingOnTheOlderList_AfterTheNewerGrewAgain_LeavesBothAlone()
  {
    Assert.Equal(
      "[1, 2, 3]\n[1, 2, 9]\n[1, 2]\n",
      Run("[1] >> push(2) -> a\na >> push(3) -> b\nb >> push(4) -> _c\na >> push(9) -> d\n"
          + "b >> print\nd >> print\na >> print"));
  }

  // A copy taken while a list is being built keeps its items, whichever of
  // the two goes on growing.
  [Fact]
  public void ACopyOfAGrowingList_StaysAsItWas()
  {
    const string source = """
      [] -> mut xs
      0..5 >> for i { xs >> push(i) => xs }
      xs -> copy
      xs >> push(5) => xs
      copy >> push(99) -> other
      xs >> print
      copy >> print
      other >> print
      """;

    Assert.Equal("[0, 1, 2, 3, 4, 5]\n[0, 1, 2, 3, 4]\n[0, 1, 2, 3, 4, 99]\n", Run(source));
  }

  // The storage of a grown list has room after its items; nothing may read
  // it as items of the list.
  [Theory]
  [InlineData("xs >> print", "[1, 2, 3]")]
  [InlineData("xs >> length >> print", "3")]
  [InlineData("xs >> get(3) >> print", "none")]
  [InlineData("xs >> get_or(3, 0) >> print", "0")]
  [InlineData("xs >> last >> print", "3")]
  [InlineData("xs >> slice(1..10) >> print", "[2, 3]")]
  [InlineData("xs >> has(0) >> print", "false")]
  [InlineData("xs >> std.lists.reverse >> print", "[3, 2, 1]")]
  [InlineData("xs >> std.lists.sort >> print", "[1, 2, 3]")]
  [InlineData("xs >> std.lists.sum >> print", "6")]
  [InlineData("xs >> std.lists.min >> print", "1")]
  [InlineData("xs >> for x { x * 10 } >> print", "[10, 20, 30]")]
  [InlineData("xs >> set(0, 7) >> print", "[7, 2, 3]")]
  [InlineData("(xs == [1, 2, 3]) >> print", "true")]
  [InlineData("[xs: \"found\"] >> get([1, 2, 3]) >> print", "found")]
  [InlineData("[[1, 2, 3]: \"found\"] >> get(xs) >> print", "found")]
  public void AGrownList_HasOnlyItsOwnItems(string use, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"[1] >> push(2) >> push(3) -> xs\n{use}"));
  }

  [Fact]
  public void ConcatOnto_TheSameListTwice_GivesSeparateLists()
  {
    Assert.Equal(
      "[1, 2]\n[1, 3, 4]\n[1]\n",
      Run("[1] -> a\na ++ [2] -> b\na ++ [3, 4] -> c\nb >> print\nc >> print\na >> print"));
  }

  [Theory]
  [InlineData("[1, 2] -> xs\nxs ++ xs >> print", "[1, 2, 1, 2]")]
  [InlineData("[1] >> push(2) -> xs\n(xs ++ xs) ++ xs >> print", "[1, 2, 1, 2, 1, 2]")]
  [InlineData("[] ++ [] >> print", "[]")]
  [InlineData("[1] ++ [] >> print", "[1]")]
  [InlineData("[] ++ [1] >> print", "[1]")]
  public void ConcatWithItselfOrNothing_Works(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run(source));
  }

  // A function grows its own copy: the caller's list is the same after
  // every call, and each call's result is its own.
  [Fact]
  public void PushInAFunction_NeverChangesTheCallersList()
  {
    const string source = """
      fn add(xs: [int], x: int): [int] { xs >> push(x) }
      [1] -> a
      a >> add(2) -> b
      a >> add(3) -> c
      b >> add(4) -> d
      a >> print
      b >> print
      c >> print
      d >> print
      """;

    Assert.Equal("[1]\n[1, 2]\n[1, 3]\n[1, 2, 4]\n", Run(source));
  }

  // Lists inside a list are values too: growing one taken out leaves the
  // one inside alone.
  [Fact]
  public void GrowingAListTakenFromAnother_LeavesTheInnerOneAlone()
  {
    Assert.Equal(
      "[[1, 2], [3]]\n[1, 2, 9]\n",
      Run("[[1] >> push(2), [3]] -> rows\nrows >> get(0) ?? [] >> push(9) -> row\nrows >> print\nrow >> print"));
  }

  // Building a big list with push takes time in proportion to its length,
  // not its square: a million items would take minutes if each push copied.
  [Fact]
  public void BuildingAMillionItemsWithPush_IsQuick()
  {
    var started = System.Diagnostics.Stopwatch.StartNew();

    Assert.Equal(
      "1000000\n499999500000\n",
      Run("[] -> mut xs\n0..1000000 >> for i { xs >> push(i) => xs }\nxs >> length >> print\nxs >> std.lists.sum >> print"));
    Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"took {started.Elapsed}");
  }

  [Fact]
  public void Append_LeavesTheListItWasGivenAsItWas()
  {
    var list = Value.List([Value.Int(1)]);

    var first = Value.Append(list, [Value.Int(2)]);
    var second = Value.Append(list, [Value.Int(3), Value.Int(4)]);

    Assert.Equal([Value.Int(1)], list.AsList.ToArray());
    Assert.Equal([Value.Int(1), Value.Int(2)], first.AsList.ToArray());
    Assert.Equal([Value.Int(1), Value.Int(3), Value.Int(4)], second.AsList.ToArray());
  }

  [Fact]
  public void Append_ToSomethingElse_IsARuntimeError()
  {
    Assert.Equal(
      "expected list, found int",
      Assert.Throws<RuntimeError>(() => Value.Append(Value.Int(1), [Value.Int(2)])).Message);
  }
}

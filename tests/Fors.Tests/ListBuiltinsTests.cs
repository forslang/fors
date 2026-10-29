namespace Fors.Tests;

// The built-ins that work on lists, run as whole programs. Lists are
// values: push returns a new list and never changes the one passed in, so
// a program grows a list by assigning the result back with =>.
public class ListBuiltinsTests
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

  [Theory]
  [InlineData("[] >> push(1) >> print", "[1]\n")]
  [InlineData("[1, 2] >> push(3) >> print", "[1, 2, 3]\n")]
  [InlineData("push([1], 2) >> print", "[1, 2]\n")]
  [InlineData("[1] >> push(2) >> push(3) >> print", "[1, 2, 3]\n")]
  [InlineData("[\"a\"] >> push(\"b\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("[1] >> push(none) >> print", "[1, none]\n")]
  [InlineData("[1] >> push(\"two\") >> print", "[1, \"two\"]\n")]
  [InlineData("[] >> push([]) >> print", "[[]]\n")]
  [InlineData("[[1]] >> push([2, 3]) >> print", "[[1], [2, 3]]\n")]
  [InlineData("[] >> push(1..3) >> print", "[1..3]\n")]
  [InlineData("[1, 2] >> push(3) >> length >> print", "3\n")]
  [InlineData("[1, 2] >> push(3) >> get(2) >> print", "3\n")]
  public void Push_AddsTheItemAtTheEnd(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // The list pushed onto never changes, wherever else it is held.
  [Fact]
  public void Push_LeavesTheOriginalListAlone()
  {
    const string source = """
      [1, 2] -> xs
      xs >> push(3) -> ys
      xs >> print
      ys >> print
      """;

    Assert.Equal("[1, 2]\n[1, 2, 3]\n", Run(source));
  }

  [Fact]
  public void PushAndAssign_DoesNotChangeACopy()
  {
    const string source = """
      [1] -> mut xs
      xs -> copy
      xs >> push(2) => xs
      xs >> print
      copy >> print
      """;

    Assert.Equal("[1, 2]\n[1]\n", Run(source));
  }

  // Two pushes onto the same list give two independent lists.
  [Fact]
  public void TwoPushesOntoOneList_AreIndependent()
  {
    const string source = """
      [0] -> base
      base >> push(1) -> a
      base >> push(2) -> b
      a >> print
      b >> print
      base >> print
      """;

    Assert.Equal("[0, 1]\n[0, 2]\n[0]\n", Run(source));
  }

  [Fact]
  public void Push_GrowsAListInAWhileLoop()
  {
    const string source = """
      [] -> mut squares
      1 -> mut i
      while i <= 5 {
        squares >> push(i * i) => squares
        i + 1 => i
      }
      squares >> print
      """;

    Assert.Equal("[1, 4, 9, 16, 25]\n", Run(source));
  }

  // Inside a for, the outer list grows while the for collects its own.
  [Fact]
  public void Push_InsideAFor()
  {
    const string source = """
      [] -> mut evens
      1..=6 >> for n {
        if n % 2 == 0 { evens >> push(n) => evens }
      } -> collected
      evens >> print
      collected >> print
      """;

    Assert.Equal("[2, 4, 6]\n[]\n", Run(source));
  }

  [Fact]
  public void Push_InAFunction()
  {
    const string source = """
      fn twice(xs: [int], x: int): [int] {
        xs >> push(x) >> push(x)
      }
      [1] >> twice(2) >> print
      """;

    Assert.Equal("[1, 2, 2]\n", Run(source));
  }

  [Fact]
  public void Push_ManyItems()
  {
    const string source = """
      [] -> mut xs
      0..2000 >> for i { xs >> push(i) => xs }
      xs >> length >> print
      xs >> get(1999) >> print
      """;

    Assert.Equal("2000\n1999\n", Run(source));
  }

  [Theory]
  [InlineData("(1..3) >> push(4)", "expected list, found range")]
  [InlineData("\"ab\" >> push(\"c\")", "expected list, found string")]
  [InlineData("none >> push(1)", "expected list, found none")]
  [InlineData("5 >> push(1)", "expected list, found int")]
  [InlineData("[1] >> push", "'push' takes 2 arguments, got 1")]
  [InlineData("[1] >> push(2, 3)", "'push' takes 2 arguments, got 3")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Push_IsAValue()
  {
    Assert.Equal("<native fn push>\n", Run("push >> print"));
    Assert.Equal("[1, 2]\n", Run("push -> add\n[1] >> add(2) >> print"));
  }

  // sort takes a list of all ints or all strings and gives a new list in
  // ascending order. Ints compare by number, strings ordinally (by UTF-16
  // code unit), so capitals come before lowercase letters.
  [Theory]
  [InlineData("[3, 1, 2]", "[1, 2, 3]")]
  [InlineData("[1, 2, 3]", "[1, 2, 3]")]
  [InlineData("[5, 4, 3, 2, 1]", "[1, 2, 3, 4, 5]")]
  [InlineData("[2, 1, 2, 1]", "[1, 1, 2, 2]")]
  [InlineData("[7, 7, 7]", "[7, 7, 7]")]
  [InlineData("[0, -1, 1, -10]", "[-10, -1, 0, 1]")]
  [InlineData("[2147483647, -2147483647 - 1, 0]", "[-2147483648, 0, 2147483647]")]
  [InlineData("[\"b\", \"c\", \"a\"]", "[\"a\", \"b\", \"c\"]")]
  [InlineData("[\"b\", \"B\", \"a\", \"A\"]", "[\"A\", \"B\", \"a\", \"b\"]")]
  [InlineData("[\"abc\", \"a\", \"ab\", \"\"]", "[\"\", \"a\", \"ab\", \"abc\"]")]
  [InlineData("[\"10\", \"9\", \"1\"]", "[\"1\", \"10\", \"9\"]")]
  [InlineData("[\"é\", \"z\", \"a\"]", "[\"a\", \"z\", \"é\"]")]
  [InlineData("[\"b\", \"a\"]", "[\"a\", \"b\"]")]
  public void Sort_GivesTheItemsInAscendingOrder(string list, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{list} >> std.lists.sort >> print"));
  }

  // With fewer than two items nothing is compared, so any single item is
  // fine, even one that has no order.
  [Theory]
  [InlineData("[]", "[]")]
  [InlineData("[5]", "[5]")]
  [InlineData("[\"a\"]", "[\"a\"]")]
  [InlineData("[true]", "[true]")]
  [InlineData("[none]", "[none]")]
  [InlineData("[[2, 1]]", "[[2, 1]]")]
  [InlineData("[print]", "[<native fn print>]")]
  public void Sort_GivesShortListsBackAsTheyAre(string list, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{list} >> std.lists.sort >> print"));
  }

  [Fact]
  public void Sort_LeavesTheOriginalListAlone()
  {
    const string source = """
      [3, 1, 2] -> xs
      xs >> std.lists.sort -> sorted
      xs >> print
      sorted >> print
      """;

    Assert.Equal("[3, 1, 2]\n[1, 2, 3]\n", Run(source));
  }

  [Fact]
  public void SortAndAssign_DoesNotChangeACopy()
  {
    const string source = """
      [2, 1] -> mut xs
      xs -> copy
      xs >> std.lists.sort => xs
      xs >> print
      copy >> print
      """;

    Assert.Equal("[1, 2]\n[2, 1]\n", Run(source));
  }

  [Fact]
  public void Sort_WorksWithUse()
  {
    const string source = """
      use std.lists.sort
      [3, 1, 2] >> sort >> print
      """;

    Assert.Equal("[1, 2, 3]\n", Run(source));
  }

  [Fact]
  public void Sort_ResultCanBeUsedLikeAnyList()
  {
    const string source = """
      use std.lists.sort
      [30, 10, 20] >> sort -> xs
      xs >> get(0) >> print
      xs >> length >> print
      xs >> push(5) >> sort >> print
      """;

    Assert.Equal("10\n3\n[5, 10, 20, 30]\n", Run(source));
  }

  // A typical puzzle input: numbers read as text, converted, then sorted.
  [Fact]
  public void Sort_NumbersParsedFromText()
  {
    const string source = """
      "3 10 2 -4" >> std.strings.words >> for w { w >> int } >> std.lists.sort >> print
      """;

    Assert.Equal("[-4, 2, 3, 10]\n", Run(source));
  }

  [Fact]
  public void Sort_ManyItems()
  {
    const string source = """
      0..2000 >> for i { 1999 - i } -> backwards
      backwards >> std.lists.sort -> sorted
      sorted >> get(0) >> print
      sorted >> get(1999) >> print
      (sorted == (0..2000 >> for i { i })) >> print
      """;

    Assert.Equal("0\n1999\ntrue\n", Run(source));
  }

  // Items are checked against the first one before sorting, so the error
  // names the first item that doesn't fit, wherever it is in the list.
  [Theory]
  [InlineData("[1, \"a\"] >> std.lists.sort", "can't compare int with string")]
  [InlineData("[\"a\", 1] >> std.lists.sort", "can't compare string with int")]
  [InlineData("[1, 2, 3, 4, \"a\"] >> std.lists.sort", "can't compare int with string")]
  [InlineData("[3, 2, \"a\", none] >> std.lists.sort", "can't compare int with string")]
  [InlineData("[1, none] >> std.lists.sort", "can't compare int with none")]
  [InlineData("[true, 1] >> std.lists.sort", "can't compare bool with int")]
  [InlineData("[1, [1]] >> std.lists.sort", "can't compare int with list")]
  [InlineData("[true, false] >> std.lists.sort", "can't order bool values")]
  [InlineData("[none, none] >> std.lists.sort", "can't order none values")]
  [InlineData("[[2], [1]] >> std.lists.sort", "can't order list values")]
  [InlineData("[1..2, 0..1] >> std.lists.sort", "can't order range values")]
  [InlineData("[[\"a\": 1], [:]] >> std.lists.sort", "can't order map values")]
  [InlineData("[print, write] >> std.lists.sort", "can't order function values")]
  [InlineData("(1..3) >> std.lists.sort", "expected list, found range")]
  [InlineData("\"cba\" >> std.lists.sort", "expected list, found string")]
  [InlineData("[\"b\": 1] >> std.lists.sort", "expected list, found map")]
  [InlineData("5 >> std.lists.sort", "expected list, found int")]
  [InlineData("none >> std.lists.sort", "expected list, found none")]
  [InlineData("[1] >> std.lists.sort(2)", "'std.lists.sort' takes 1 argument, got 2")]
  [InlineData("std.lists.sort()", "'std.lists.sort' takes 1 argument, got 0")]
  public void Sort_WithTheWrongArguments_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // An error stops the program, but what was printed before it stays.
  [Fact]
  public void Sort_Error_StopsTheProgram()
  {
    const string source = """
      "before" >> print
      [1, "a"] >> std.lists.sort >> print
      "after" >> print
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("before\n", output);
    Assert.Equal("can't compare int with string", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Sort_IsAValue()
  {
    Assert.Equal("<native fn std.lists.sort>\n", Run("std.lists.sort >> print"));
    Assert.Equal("[1, 2]\n", Run("std.lists.sort -> order\n[2, 1] >> order >> print"));
  }
}

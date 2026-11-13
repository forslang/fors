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
  [InlineData("none -> mut v\n[1] => v\nv >> push(none) >> print", "[1, none]\n")]
  [InlineData("none -> mut v\n[1] => v\nv >> push(\"two\") >> print", "[1, \"two\"]\n")]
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
  [InlineData("[1] >> push", "'push' takes 2 arguments, got 1")]
  [InlineData("[1] >> push(2, 3)", "'push' takes 2 arguments, got 3")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // push has one shape, so the type checker knows it takes a list and
  // reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("(1..3) >> push(4)", "expected list, found range", "(1..3)")]
  [InlineData("\"ab\" >> push(\"c\")", "expected list, found string", "\"ab\"")]
  [InlineData("none >> push(1)", "expected list, found none", "none")]
  [InlineData("5 >> push(1)", "expected list, found int", "5")]
  public void PushOnANonList_IsACompileError(string source, string message, string covered)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output);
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
  [InlineData("[9223372036854775807, -9223372036854775807 - 1, 0]", "[-9223372036854775808, 0, 9223372036854775807]")]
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
    // Through a variable the checker can't type, since sort only takes
    // [int] or [string] in typed code.
    Assert.Equal(expected + "\n", Run($"none -> mut v\n{list} => v\nv >> std.lists.sort >> print"));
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
  // A list of mixed kinds is a compile error, so the runtime checks are
  // reached through a list the type checker can't type: a lambda taking
  // unknown values makes an [unknown] of them.
  [Theory]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> std.lists.sort", "can't compare int with string")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(\"a\", 1) >> std.lists.sort", "can't compare string with int")]
  [InlineData("[1, 2, 3] ++ (fn(a: unknown, b: unknown) { [a, b] }(4, \"a\")) >> std.lists.sort", "can't compare int with string")]
  [InlineData("[3, 2] ++ (fn(a: unknown, b: unknown) { [a, b] }(\"a\", none)) >> std.lists.sort", "can't compare int with string")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, none) >> std.lists.sort", "can't compare int with none")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(true, 1) >> std.lists.sort", "can't compare bool with int")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, [1]) >> std.lists.sort", "can't compare int with list")]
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
      fn(a: unknown, b: unknown) { [a, b] }(1, "a") >> std.lists.sort >> print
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

  // min and max take a non-empty list of all ints or all strings, compared
  // as sort compares them. Two values go through a list: [a, b] >> max.
  [Theory]
  [InlineData("[3, 1, 2]", "1", "3")]
  [InlineData("[1, 2, 3]", "1", "3")]
  [InlineData("[3, 2, 1]", "1", "3")]
  [InlineData("[2, 2, 2]", "2", "2")]
  [InlineData("[4, 9]", "4", "9")]
  [InlineData("[9, 4]", "4", "9")]
  [InlineData("[-5, -2, -9]", "-9", "-2")]
  [InlineData("[0, -1, 1]", "-1", "1")]
  [InlineData("[9223372036854775807, -9223372036854775807 - 1, 0]", "-9223372036854775808", "9223372036854775807")]
  [InlineData("[\"b\", \"c\", \"a\"]", "a", "c")]
  [InlineData("[\"b\", \"B\", \"a\", \"A\"]", "A", "b")]
  [InlineData("[\"ab\", \"a\", \"abc\", \"\"]", "", "abc")]
  [InlineData("[\"10\", \"9\", \"1\"]", "1", "9")]
  [InlineData("[\"é\", \"z\", \"a\"]", "a", "é")]
  public void MinAndMax_GiveTheSmallestAndLargestItem(string list, string min, string max)
  {
    Assert.Equal(min + "\n", Run($"{list} >> std.lists.min >> print"));
    Assert.Equal(max + "\n", Run($"{list} >> std.lists.max >> print"));
  }

  // A single item is never compared, so it comes back whatever it is.
  [Theory]
  [InlineData("[5]", "5")]
  [InlineData("[\"a\"]", "a")]
  [InlineData("[true]", "true")]
  [InlineData("[none]", "none")]
  [InlineData("[[2, 1]]", "[2, 1]")]
  public void MinAndMax_OfOneItem_IsThatItem(string list, string expected)
  {
    // Through a variable the checker can't type, since min and max only
    // take [int] or [string] in typed code.
    Assert.Equal(expected + "\n", Run($"none -> mut v\n{list} => v\nv >> std.lists.min >> print"));
    Assert.Equal(expected + "\n", Run($"none -> mut v\n{list} => v\nv >> std.lists.max >> print"));
  }

  // min and max agree with the ends of the sorted list.
  [Fact]
  public void MinAndMax_AgreeWithSort()
  {
    const string source = """
      use std.lists.{sort, min, max}
      [42, -7, 13, 0, 99, -7, 5] -> xs
      xs >> sort -> sorted
      ((xs >> min) == (sorted >> get(0))) >> print
      ((xs >> max) == (sorted >> get(6))) >> print
      """;

    Assert.Equal("true\ntrue\n", Run(source));
  }

  [Fact]
  public void MinAndMax_LeaveTheListAlone()
  {
    const string source = """
      [3, 1, 2] -> xs
      xs >> std.lists.min >> print
      xs >> std.lists.max >> print
      xs >> print
      """;

    Assert.Equal("1\n3\n[3, 1, 2]\n", Run(source));
  }

  [Fact]
  public void MinAndMax_ManyItems()
  {
    const string source = """
      0..2000 >> for i { (i * 7919) % 2000 - 1000 } -> xs
      xs >> std.lists.min >> print
      xs >> std.lists.max >> print
      """;

    Assert.Equal("-1000\n999\n", Run(source));
  }

  // A typical puzzle step: the largest group total.
  [Fact]
  public void Max_OfComputedTotals()
  {
    const string source = """
      use std.lists.{max, sum}
      [[1, 2], [10], [3, 3, 3]] >> for group { group >> sum } >> max >> print
      """;

    Assert.Equal("10\n", Run(source));
  }

  // The walk compares every item with the best so far, which always has
  // the first item's kind, so a mixed list names the first kind first, as
  // sort does. Ranges aren't taken: their bounds are already known.
  [Theory]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> std.lists.min", "can't compare int with string")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> std.lists.max", "can't compare int with string")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(\"a\", 1) >> std.lists.min", "can't compare string with int")]
  [InlineData("[3, 2] ++ (fn(a: unknown, b: unknown) { [a, b] }(1, none)) >> std.lists.min", "can't compare int with none")]
  [InlineData("[1, 2] ++ (fn(a: unknown, b: unknown) { [a, b] }(3, none)) >> std.lists.max", "can't compare int with none")]
  [InlineData("[1, 2] >> std.lists.min(3)", "'std.lists.min' takes 1 argument, got 2")]
  [InlineData("std.lists.max()", "'std.lists.max' takes 1 argument, got 0")]
  public void MinAndMax_WithTheWrongArguments_AreARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void MinAndMax_AreValues()
  {
    Assert.Equal("<native fn std.lists.min>\n", Run("std.lists.min >> print"));
    Assert.Equal("<native fn std.lists.max>\n", Run("std.lists.max >> print"));
    Assert.Equal("1\n", Run("std.lists.min -> smallest\n[2, 1] >> smallest >> print"));
  }

  // sum adds the ints of a list, or the numbers of a range without
  // building a list. Nothing to add gives 0.
  [Theory]
  [InlineData("[]", "0")]
  [InlineData("[5]", "5")]
  [InlineData("[1, 2, 3]", "6")]
  [InlineData("[-1, -2, -3]", "-6")]
  [InlineData("[10, -10]", "0")]
  [InlineData("[9223372036854775807]", "9223372036854775807")]
  [InlineData("[9223372036854775807, -1, 1]", "9223372036854775807")]
  [InlineData("[-9223372036854775807 - 1, 9223372036854775807]", "-1")]
  public void Sum_AddsTheItemsOfAList(string list, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{list} >> std.lists.sum >> print"));
  }

  [Theory]
  [InlineData("1..=3", "6")]
  [InlineData("1..4", "6")]
  [InlineData("1..=100", "5050")]
  [InlineData("0..=100", "5050")]
  [InlineData("5..6", "5")]
  [InlineData("-3..=3", "0")]
  [InlineData("-5..0", "-15")]
  [InlineData("-10..-5", "-40")]
  [InlineData("0..65536", "2147450880")]
  [InlineData("-65535..=0", "-2147450880")]
  [InlineData("9223372036854775806..9223372036854775807", "9223372036854775806")]
  [InlineData("-9223372036854775807 - 1..-9223372036854775807", "-9223372036854775808")]
  [InlineData("-1..2", "0")]
  [InlineData("3..3", "0")]
  [InlineData("5..1", "0")]
  [InlineData("0..-9223372036854775807 - 1", "0")]
  [InlineData("9223372036854775807..-9223372036854775807 - 1", "0")]
  public void Sum_AddsTheNumbersOfARange(string range, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({range}) >> std.lists.sum >> print"));
  }

  // The range is summed with Gauss's formula; it must agree with adding the
  // same numbers one by one, for every start, length and sign.
  [Fact]
  public void Sum_OfARange_AgreesWithSummingItsItems()
  {
    const string source = """
      use std.lists.sum
      0 -> mut checked
      0 -> mut mismatches
      -40..=40 >> for a {
        0..=12 >> for n {
          a..(a + n) -> r
          if (r >> sum) != (r >> for i { i } >> sum) { mismatches + 1 => mismatches }
          checked + 1 => checked
        }
      }
      checked >> print
      mismatches >> print
      """;

    Assert.Equal("1053\n0\n", Run(source));
  }

  [Fact]
  public void Sum_WorksWithUseAndInAPipe()
  {
    const string source = """
      use std.lists.sum
      "4 8 15 16 23 42" >> std.strings.words >> for w { w >> int } >> sum >> print
      1..=10 >> for n { n * n } >> sum >> print
      """;

    Assert.Equal("108\n385\n", Run(source));
  }

  [Fact]
  public void Sum_LeavesTheListAlone()
  {
    Assert.Equal("6\n[1, 2, 3]\n", Run("[1, 2, 3] -> xs\nxs >> std.lists.sum >> print\nxs >> print"));
  }

  // Overflow is the usual runtime error, for lists and ranges alike, even
  // where only the final sum is too big and every step of the range fits.
  [Theory]
  [InlineData("[9223372036854775807, 1] >> std.lists.sum", "integer overflow")]
  [InlineData("[-9223372036854775807 - 1, -1] >> std.lists.sum", "integer overflow")]
  [InlineData("[9223372036854775807, 9223372036854775807, -9223372036854775807] >> std.lists.sum", "integer overflow")]
  [InlineData("(0..10000000000) >> std.lists.sum", "integer overflow")]
  [InlineData("(0..5000000000) >> std.lists.sum", "integer overflow")]
  [InlineData("(-9223372036854775807 - 1..9223372036854775807) >> std.lists.sum", "integer overflow")]
  [InlineData("(-5000000000..0) >> std.lists.sum", "integer overflow")]
  [InlineData("(9223372036854775805..9223372036854775807) >> std.lists.sum", "integer overflow")]
  [InlineData("fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> std.lists.sum", "expected int, found string")]
  [InlineData("[1] ++ (fn(a: unknown, b: unknown) { [a, b] }(2, none)) >> std.lists.sum", "expected int, found none")]
  [InlineData("[1] >> std.lists.sum(2)", "'std.lists.sum' takes 1 argument, got 2")]
  [InlineData("std.lists.sum()", "'std.lists.sum' takes 1 argument, got 0")]
  public void Sum_WithTheWrongArguments_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Sum_IsAValue()
  {
    Assert.Equal("<native fn std.lists.sum>\n", Run("std.lists.sum >> print"));
    Assert.Equal("3\n", Run("std.lists.sum -> total\n[1, 2] >> total >> print"));
  }

  // sort, min, max and sum take [int] or [string] (sum: [int] or range), so the
  // type checker reports any other argument before the program runs.
  [Theory]
  [InlineData("\"cba\" >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found string", "\"cba\"")]
  [InlineData("[1..2, 0..1] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [range]", "[1..2, 0..1]")]
  [InlineData("[print, write] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [fn(unknown): none]", "[print, write]")]
  [InlineData("[none, none] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [none]", "[none, none]")]
  [InlineData("[[\"a\": 1], [:]] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [[string: int]]", "[[\"a\": 1], [:]]")]
  [InlineData("[\"b\": 1] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [string: int]", "[\"b\": 1]")]
  [InlineData("5 >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found int", "5")]
  [InlineData("(1..3) >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found range", "(1..3)")]
  [InlineData("[[2], [1]] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [[int]]", "[[2], [1]]")]
  [InlineData("none >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found none", "none")]
  [InlineData("[true, false] >> std.lists.sort", "expected [int], [string], [float] or [(A, B)], found [bool]", "[true, false]")]
  [InlineData("5 >> std.lists.max", "expected [int], [string] or [float], found int", "5")]
  [InlineData("[print, write] >> std.lists.min", "expected [int], [string] or [float], found [fn(unknown): none]", "[print, write]")]
  [InlineData("[none, none] >> std.lists.max", "expected [int], [string] or [float], found [none]", "[none, none]")]
  [InlineData("(1..3) >> std.lists.max", "expected [int], [string] or [float], found range", "(1..3)")]
  [InlineData("\"abc\" >> std.lists.max", "expected [int], [string] or [float], found string", "\"abc\"")]
  [InlineData("[[1], [2]] >> std.lists.max", "expected [int], [string] or [float], found [[int]]", "[[1], [2]]")]
  [InlineData("(1..3) >> std.lists.min", "expected [int], [string] or [float], found range", "(1..3)")]
  [InlineData("[true, false] >> std.lists.min", "expected [int], [string] or [float], found [bool]", "[true, false]")]
  [InlineData("[\"a\": 1] >> std.lists.min", "expected [int], [string] or [float], found [string: int]", "[\"a\": 1]")]
  [InlineData("5 >> std.lists.sum", "expected [int] or range, found int", "5")]
  [InlineData("[\"a\": 1] >> std.lists.sum", "expected [int] or range, found [string: int]", "[\"a\": 1]")]
  [InlineData("none >> std.lists.sum", "expected [int] or range, found none", "none")]
  [InlineData("[\"a\", \"b\"] >> std.lists.sum", "expected [int] or range, found [string]", "[\"a\", \"b\"]")]
  [InlineData("\"abc\" >> std.lists.sum", "expected [int] or range, found string", "\"abc\"")]
  [InlineData("[[1], [2]] >> std.lists.sum", "expected [int] or range, found [[int]]", "[[1], [2]]")]
  public void ListNatives_OfTheWrongTypes_AreACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }

  // push keeps a list of one kind: the list decides what T is.
  [Theory]
  [InlineData("[1] >> push(\"two\") >> print", "expected int, found string", "\"two\"")]
  [InlineData("[1] >> push(none) >> print", "expected int, found none", "none")]
  public void PushOfAnotherKind_IsACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }

  // The natives' own checks, reached through a variable the checker can't
  // type: kinds that can't be ordered or summed are runtime errors there.
  [Theory]
  [InlineData("[1..2, 0..1]", "std.lists.sort", "can't order range values")]
  [InlineData("[print, write]", "std.lists.sort", "can't order function values")]
  [InlineData("[none, none]", "std.lists.sort", "can't order none values")]
  [InlineData("[[\"a\": 1], [:]]", "std.lists.sort", "can't order map values")]
  [InlineData("[[print], [write]]", "std.lists.sort", "can't order function values")]
  [InlineData("\"cba\"", "std.lists.sort", "expected list, found string")]
  [InlineData("[print, write]", "std.lists.min", "can't order function values")]
  [InlineData("[none, none]", "std.lists.max", "can't order none values")]
  [InlineData("[[\"a\": 1], [:]]", "std.lists.min", "can't order map values")]
  [InlineData("(1..3)", "std.lists.max", "expected list, found range")]
  [InlineData("[\"a\", \"b\"]", "std.lists.sum", "expected int, found string")]
  [InlineData("[[1], [2]]", "std.lists.sum", "expected int, found list")]
  [InlineData("5", "std.lists.sum", "expected list or range, found int")]
  public void ListNatives_OnKindsTheyCantHandle_AreARuntimeError(string value, string call, string message)
  {
    var source = $"none -> mut v\n{value} => v\nv >> {call}";
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal($"v >> {call}", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("[1, 2, 3] >> last >> print", "3\n")]
  [InlineData("[\"a\"] >> last >> print", "a\n")]
  [InlineData("[[1], [2, 3]] >> last >> print", "[2, 3]\n")]
  [InlineData("(1..4) >> last >> print", "3\n")]
  [InlineData("(1..=4) >> last >> print", "4\n")]
  [InlineData("(-5..-2) >> last >> print", "-3\n")]
  [InlineData("(0..1) >> last >> print", "0\n")]
  [InlineData("[1, 2, 3] >> last ?? 0 -> x\nx + 1 >> print", "4\n")]
  [InlineData("[5, 1, 3] >> std.lists.sort >> last >> print", "5\n")]
  public void Last_GivesTheLastItem(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // last agrees with get at the last index, the long way it replaces.
  [Fact]
  public void Last_AgreesWithGetAtTheLastIndex()
  {
    const string source = """
      [4, 8, 15, 16, 23, 42] -> xs
      ((xs >> last) == (xs >> get((xs >> length) - 1))) >> print
      """;

    Assert.Equal("true\n", Run(source));
  }

  // Something empty has no last item: none, not an error.
  [Theory]
  [InlineData("[] >> last")]
  [InlineData("(3..3) >> last")]
  [InlineData("(5..1) >> last")]
  public void Last_OfSomethingEmpty_IsNone(string source)
  {
    Assert.Equal("none\n", Run($"{source} >> print"));
  }

  // The same for min and max of an empty list.
  [Theory]
  [InlineData("[] >> std.lists.min")]
  [InlineData("[] >> std.lists.max")]
  public void MinAndMax_OfAnEmptyList_AreNone(string source)
  {
    Assert.Equal("none\n", Run($"{source} >> print"));
  }

  [Theory]
  [InlineData("5 >> last", "expected list or range, found int", "5")]
  [InlineData("\"abc\" >> last", "expected list or range, found string", "\"abc\"")]
  [InlineData("[\"a\": 1] >> last", "expected list or range, found [string: int]", "[\"a\": 1]")]
  [InlineData("[1] >> last >> std.strings.trim", "expected string, found int?", "[1] >> last")]
  public void Last_OfTheWrongType_IsACompileError(string source, string message, string covered)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output);
  }

  // The native's own checks, reached through a variable the checker can't type.
  [Theory]
  [InlineData("\"abc\"", "expected list or range, found string (use 'std.strings.chars' first)")]
  [InlineData("5", "expected list or range, found int")]
  [InlineData("[\"a\": 1]", "expected list or range, found map")]
  public void Last_OnKindsItCantHandle_IsARuntimeError(string value, string message)
  {
    var source = $"none -> mut v\n{value} => v\nv >> last";

    Assert.Equal(message, RunError(source).Message);
  }

  [Theory]
  [InlineData("[1, 2, 3]", "[3, 2, 1]")]
  [InlineData("[]", "[]")]
  [InlineData("[7]", "[7]")]
  [InlineData("[\"a\", \"b\"]", "[\"b\", \"a\"]")]
  [InlineData("[[1, 2], [3]]", "[[3], [1, 2]]")]
  public void Reverse_GivesTheItemsInTheOppositeOrder(string list, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{list} >> std.lists.reverse >> print"));
  }

  [Fact]
  public void Reverse_LeavesTheOriginalListAlone()
  {
    const string source = """
      use std.lists.reverse
      [1, 2, 3] -> xs
      xs >> reverse -> ys
      xs >> print
      ys >> print
      ys >> reverse >> print
      """;

    Assert.Equal("[1, 2, 3]\n[3, 2, 1]\n[1, 2, 3]\n", Run(source));
  }

  [Fact]
  public void SortThenReverse_SortsFromLargestToSmallest()
  {
    const string source = """
      use std.lists.{sort, reverse}
      [3, 1, 2] >> sort >> reverse >> print
      """;

    Assert.Equal("[3, 2, 1]\n", Run(source));
  }

  [Fact]
  public void Reverse_KeepsTheItemType()
  {
    var (_, diagnostics) = RunWithDiagnostics("[1, 2] >> std.lists.reverse >> get(0) >> std.strings.trim");

    Assert.Equal("expected string, found int?", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("(1..4) >> std.lists.reverse", "expected list, found range", "(1..4)")]
  [InlineData("\"abc\" >> std.lists.reverse", "expected list, found string", "\"abc\"")]
  public void Reverse_OfANonList_IsACompileError(string source, string message, string covered)
  {
    var (_, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Reverse_OfANonListThroughAVariable_IsARuntimeError()
  {
    Assert.Equal(
      "expected list, found range",
      RunError("none -> mut v\n(1..4) => v\nv >> std.lists.reverse").Message);
  }

  [Fact]
  public void SortingPairs_OrdersByTheFirstItemsThenTheSecond()
  {
    Assert.Equal(
      "[(1, \"z\"), (2, \"a\"), (2, \"b\")]",
      Run("[(2, \"b\"), (1, \"z\"), (2, \"a\")] >> std.lists.sort >> print").TrimEnd());
    Assert.Equal("[((1, 1), 9), ((1, 2), 5)]", Run("[((1, 2), 5), ((1, 1), 9)] >> std.lists.sort >> print").TrimEnd());
  }

  // A tuple's items are all checked before sorting, also behind a first
  // item that already decides the order.
  [Fact]
  public void SortingPairsThatCantBeOrdered_IsARuntimeError()
  {
    const string source = "[(1, [\"a\": 1]), (2, [:])] >> std.lists.sort";
    var error = RunError(source);

    Assert.Equal("can't order map values", error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // The order of everything Ordered, reached through a variable the checker
  // can't type: false before true, lists item by item and a shorter one
  // first, structs field by field, enum values by their cases' order and
  // then their values.
  [Theory]
  [InlineData("[true, false, true]", "[false, true, true]")]
  [InlineData("[[2], [1, 5], [1], []]", "[[], [1], [1, 5], [2]]")]
  [InlineData("[P(x: 2, y: 1), P(x: 1, y: 9), P(x: 1, y: 2)]", "[P(x: 1, y: 2), P(x: 1, y: 9), P(x: 2, y: 1)]")]
  [InlineData("[Big(1), Small, Big(0)]", "[Small, Big(0), Big(1)]")]
  public void EveryOrderedKind_Sorts(string value, string expected)
  {
    var source = $"struct P {{ x: int, y: int }}\nenum E {{ Small, Big(int) }}\nnone -> mut v\n{value} => v\n"
                 + "v >> std.lists.sort >> print";

    Assert.Equal($"{expected}\n", Run(source));
  }

  [Fact]
  public void DifferentStructs_CantBeCompared()
  {
    var source = "struct P { x: int }\nstruct Q { x: int }\n"
                 + "fn(a: unknown, b: unknown) { [a, b] }(P(x: 1), Q(x: 1)) >> std.lists.sort";

    Assert.Equal("can't compare P with Q", RunError(source).Message);
  }
}

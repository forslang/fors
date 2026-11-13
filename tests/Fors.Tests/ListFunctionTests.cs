namespace Fors.Tests;

// The std.lists functions written in Fors on top of a few primitives:
// first, enumerate, zip, unzip, windows, chunks, take, drop, take_while,
// drop_while, flatten, flat_map, find, index_of, count, fold, product,
// sort_by, max_by, min_by, group_by, partition, unique, frequencies,
// transpose, repeat and insert.
public class ListFunctionTests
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

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static string Value(string expression) => Run($"use std.lists\n{expression} >> print").TrimEnd('\n');

  [Theory]
  [InlineData("[4, 5] >> lists.first", "4")]
  [InlineData("[] >> lists.first", "none")]
  [InlineData("[\"a\", \"b\"] >> lists.enumerate", "[(0, \"a\"), (1, \"b\")]")]
  [InlineData("[] >> lists.enumerate", "[]")]
  [InlineData("[1, 2, 3] >> lists.zip([\"a\", \"b\"])", "[(1, \"a\"), (2, \"b\")]")]
  [InlineData("[1] >> lists.zip([\"a\", \"b\"])", "[(1, \"a\")]")]
  [InlineData("[(1, \"a\"), (2, \"b\")] >> lists.unzip", "([1, 2], [\"a\", \"b\"])")]
  [InlineData("[1, 2, 3, 4] >> lists.windows(2)", "[[1, 2], [2, 3], [3, 4]]")]
  [InlineData("[1, 2, 3] >> lists.windows(3)", "[[1, 2, 3]]")]
  [InlineData("[1, 2] >> lists.windows(3)", "[]")]
  [InlineData("[1, 2, 3, 4, 5] >> lists.chunks(2)", "[[1, 2], [3, 4], [5]]")]
  [InlineData("[1, 2, 3, 4] >> lists.chunks(2)", "[[1, 2], [3, 4]]")]
  [InlineData("[] >> lists.chunks(3)", "[]")]
  [InlineData("[1, 2, 3] >> lists.take(2)", "[1, 2]")]
  [InlineData("[1, 2, 3] >> lists.take(9)", "[1, 2, 3]")]
  [InlineData("[1, 2, 3] >> lists.take(0)", "[]")]
  [InlineData("[1, 2, 3] >> lists.drop(2)", "[3]")]
  [InlineData("[1, 2, 3] >> lists.drop(9)", "[]")]
  [InlineData("[1, 2, 5, 1] >> lists.take_while(fn(n) { n < 3 })", "[1, 2]")]
  [InlineData("[5, 1] >> lists.take_while(fn(n) { n < 3 })", "[]")]
  [InlineData("[1, 2, 5, 1] >> lists.drop_while(fn(n) { n < 3 })", "[5, 1]")]
  [InlineData("[1, 2] >> lists.drop_while(fn(n) { n < 3 })", "[]")]
  [InlineData("[[1, 2], [], [3]] >> lists.flatten", "[1, 2, 3]")]
  [InlineData("[1, 2] >> lists.flat_map(fn(n) { [n, n * 10] })", "[1, 10, 2, 20]")]
  [InlineData("[1, 2, 3] >> lists.find(fn(n) { n > 1 })", "2")]
  [InlineData("[1, 2, 3] >> lists.find(fn(n) { n > 5 })", "none")]
  [InlineData("[5, 6, 5] >> lists.index_of(5)", "0")]
  [InlineData("[5, 6, 5] >> lists.index_of(6)", "1")]
  [InlineData("[5, 6] >> lists.index_of(7)", "none")]
  [InlineData("[1, 2, 3, 4] >> lists.count(fn(n) { n % 2 == 0 })", "2")]
  [InlineData("[1, 2, 3] >> lists.fold(0, fn(sum, n) { sum + n })", "6")]
  [InlineData("[\"a\", \"b\"] >> lists.fold(\"\", fn(text, s) { text ++ s })", "ab")]
  [InlineData("[1, 2] >> lists.fold([0], fn(acc, n) { acc >> push(n) })", "[0, 1, 2]")]
  [InlineData("[2, 3, 4] >> lists.product", "24")]
  [InlineData("[] >> lists.product", "1")]
  [InlineData("[\"ccc\", \"a\", \"bb\"] >> lists.sort_by(length)", "[\"a\", \"bb\", \"ccc\"]")]
  [InlineData("[(2, 1), (1, 2), (1, 1)] >> lists.sort_by(fn(p) { (p.1, p.0) })", "[(1, 1), (2, 1), (1, 2)]")]
  [InlineData("[\"b\", \"C\", \"a\"] >> lists.sort_by(fn(s) { s })", "[\"C\", \"a\", \"b\"]")]
  [InlineData("[] >> lists.sort_by(length)", "[]")]
  [InlineData("[\"ccc\", \"a\", \"bbb\"] >> lists.max_by(length)", "ccc")]
  [InlineData("[\"bb\", \"a\", \"c\"] >> lists.min_by(length)", "a")]
  [InlineData("[] >> lists.max_by(length)", "none")]
  [InlineData("[] >> lists.min_by(length)", "none")]
  [InlineData("[\"ab\", \"c\", \"de\"] >> lists.group_by(length)", "[1: [\"c\"], 2: [\"ab\", \"de\"]]")]
  [InlineData("[1, 2, 3, 4] >> lists.partition(fn(n) { n % 2 == 0 })", "([2, 4], [1, 3])")]
  [InlineData("[3, 1, 3, 2, 1] >> lists.unique", "[3, 1, 2]")]
  [InlineData("[\"a\", \"b\", \"a\"] >> lists.frequencies", "[\"a\": 2, \"b\": 1]")]
  [InlineData("[[1, 2, 3], [4, 5, 6]] >> lists.transpose", "[[1, 4], [2, 5], [3, 6]]")]
  [InlineData("[[1, 2], [3]] >> lists.transpose", "[[1, 3]]")]
  [InlineData("[] >> lists.transpose", "[]")]
  [InlineData("0 >> lists.repeat(3)", "[0, 0, 0]")]
  [InlineData("0 >> lists.repeat(0)", "[]")]
  [InlineData("[1, 3] >> lists.insert(1, 2)", "[1, 2, 3]")]
  [InlineData("[1, 3] >> lists.insert(0, 0)", "[0, 1, 3]")]
  [InlineData("[1, 3] >> lists.insert(2, 4)", "[1, 3, 4]")]
  public void TheFunctions_GiveTheirResults(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // A for leaves out a none result, so these build their lists with push:
  // a none item is an item like any other.
  [Theory]
  [InlineData("[1, none, 2] >> lists.filter(fn(x: int?) { x != 3 })", "[1, none, 2]")]
  [InlineData("[1, none] >> lists.zip([none, 2])", "[(1, none), (none, 2)]")]
  [InlineData("[(none, 1), (2, none)] >> lists.unzip", "([none, 2], [1, none])")]
  [InlineData("[none, 1] >> lists.take_while(fn(x: int?) { true })", "[none, 1]")]
  [InlineData("[none, 2, 1] >> lists.sort_by(fn(x: int?) { x ?? 0 })", "[none, 1, 2]")]
  [InlineData("[none, 1] >> lists.partition(fn(x: int?) { x == none })", "([none], [1])")]
  [InlineData("[none, none, 1] >> lists.unique", "[none, 1]")]
  [InlineData("[[none, 1], [2, none]] >> lists.transpose", "[[none, 2], [1, none]]")]
  [InlineData("none >> lists.repeat(2)", "[none, none]")]
  [InlineData("[1, none] >> lists.insert(0, none)", "[none, 1, none]")]
  [InlineData("[none, 1] >> lists.index_of(1)", "1")]
  public void NoneItems_AreKept(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // Items with equal keys keep their order.
  [Fact]
  public void SortBy_IsStable()
  {
    Assert.Equal(
      "[\"b\", \"d\", \"a\", \"c\"]",
      Value("[\"a\", \"b\", \"c\", \"d\"] >> lists.sort_by(fn(s) { if s == \"b\" || s == \"d\" { 0 } else { 1 } })"));
  }

  [Fact]
  public void MaxByAndMinBy_GiveTheFirstOfEqualKeys()
  {
    Assert.Equal("ab", Value("[\"a\", \"ab\", \"cd\"] >> lists.max_by(length)"));
    Assert.Equal("ab", Value("[\"ab\", \"cd\", \"abc\"] >> lists.min_by(length)"));
  }

  // find calls check only until it finds an item.
  [Fact]
  public void Find_StopsAtTheFirstMatch()
  {
    Assert.Equal(
      "1\n2\n2\n",
      Run("use std.lists\n[1, 2, 3, 4] >> lists.find(fn(n) { n >> print\nn == 2 }) >> print"));
  }

  [Fact]
  public void Group_KeepsGrowingListsApart()
  {
    Assert.Equal(
      "[0: [0, 2, 4], 1: [1, 3]]\n",
      Run("use std.lists\n0..5 >> for n { n } >> lists.group_by(fn(n) { n % 2 }) >> print"));
  }

  [Theory]
  [InlineData("[1] >> lists.windows(0)", "a window holds at least 1 item, not 0")]
  [InlineData("[1] >> lists.chunks(-1)", "a chunk holds at least 1 item, not -1")]
  [InlineData("[1] >> lists.take(-1)", "can't take -1 items")]
  [InlineData("[1] >> lists.drop(-2)", "can't drop -2 items")]
  [InlineData("1 >> lists.repeat(-1)", "can't repeat something -1 times")]
  [InlineData("[1] >> lists.insert(2, 5)", "can't insert at 2 in a list of length 1")]
  [InlineData("[1] >> lists.insert(-1, 5)", "can't insert at -1 in a list of length 1")]
  public void Mistakes_AreRuntimeErrorsAtTheCall(string expression, string message)
  {
    Assert.Equal((message, expression), Error($"use std.lists\n{expression}"));
  }

  [Theory]
  [InlineData("[1] >> lists.count(fn(n) { \"yes\" })", "expected fn(int): bool, found fn(int): string")]
  [InlineData("[1] >> lists.zip(5)", "expected [unknown], found int")]
  [InlineData("[1] >> lists.take(\"2\")", "expected int, found string")]
  [InlineData("[1] >> lists.index_of(\"1\")", "expected int, found string")]
  [InlineData("[1, 2] >> lists.sort_by(fn(n) { [\"k\": n] })", "[string: int] isn't ordered, which 'sort_by' needs (ints, floats, text, bools, and tuples and lists of them are ordered)")]
  [InlineData("[1, 2] >> lists.max_by(fn(n) { [\"k\": n] })", "[string: int] isn't ordered, which 'max_by' needs (ints, floats, text, bools, and tuples and lists of them are ordered)")]
  public void WrongArguments_AreCompileErrors(string expression, string message)
  {
    Assert.Equal(message, Error($"use std.lists\n{expression}").Message);
  }

  [Fact]
  public void TheResults_HaveTheirTypes()
  {
    Assert.Equal(
      "expected string, found (int, string)",
      Error("use std.lists\n[\"a\"] >> lists.enumerate >> lists.first ?? (0, \"\") -> p\np -> s: string").Message);
  }

  // item and compare are std.system's, for the standard library only.
  [Theory]
  [InlineData("[1] >> std.system.item(0)")]
  [InlineData("std.system.compare(1, 2)")]
  public void ThePrimitives_AreForTheStandardLibraryOnly(string expression)
  {
    Assert.Equal("'std.system' is only for the standard library", Error(expression).Message.Split(" (")[0]);
  }

  // flat_map is map and flatten, so naming it brings both in.
  [Fact]
  public void AFunctionBringsInTheFunctionsItUses()
  {
    var disassembly = Pipeline.Compile("[1] >> std.lists.flat_map(fn(n) { [n] })").Disassembly;

    Assert.Contains("<fn flat_map>", disassembly);
    Assert.Contains("<fn map>", disassembly);
    Assert.Contains("<fn flatten>", disassembly);
    Assert.DoesNotContain("<fn filter>", disassembly);
  }
}

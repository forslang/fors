namespace Fors.Tests;

// A range given where a function wants a list of ints is taken as the list
// of its ints: `0..6 >> std.lists.find(fn(k) { … })`. A function with a
// shape taking a range itself (`get`, `length`, `has`) keeps it a range.
public class RangeAsListTests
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

  [Theory]
  [InlineData("0..6 >> lists.find(fn(k) { k * k > 10 })", "4")]
  [InlineData("0..6 >> lists.find(fn(k) { k > 10 })", "none")]
  [InlineData("1..=10 >> lists.count(fn(n) { n % 3 == 0 })", "3")]
  [InlineData("(1..=4) >> lists.map(fn(n) { n * 2 })", "[2, 4, 6, 8]")]
  [InlineData("(1..=10) >> lists.filter(fn(n) { n % 2 == 0 })", "[2, 4, 6, 8, 10]")]
  [InlineData("0..5 >> lists.any(fn(n) { n == 4 })", "true")]
  [InlineData("0..5 >> lists.all(fn(n) { n < 4 })", "false")]
  [InlineData("1..=100 >> lists.sum", "5050")]
  [InlineData("(0..5) >> lists.reverse", "[4, 3, 2, 1, 0]")]
  [InlineData("(0..5) >> lists.max", "4")]
  [InlineData("(0..5) >> lists.sort", "[0, 1, 2, 3, 4]")]
  [InlineData("(1..4) >> lists.fold(1, fn(product, n) { product * n })", "6")]
  [InlineData("(0..7) >> lists.chunks(3)", "[[0, 1, 2], [3, 4, 5], [6]]")]
  [InlineData("lists.zip([\"a\", \"b\"], 10..20)", "[(\"a\", 10), (\"b\", 11)]")]
  [InlineData("0..3 >> lists.zip([\"a\", \"b\", \"c\"], _)", "[(\"a\", 0), (\"b\", 1), (\"c\", 2)]")]
  [InlineData("(5..1) >> lists.map(fn(n) { n })", "[]")]
  [InlineData("(3..3) >> lists.sum", "0")]
  [InlineData("0..3 >> push(9)", "[0, 1, 2, 9]")]
  [InlineData("(0..3) >> set(1, 7)", "[0, 7, 2]")]
  public void ARange_IsAListOfItsInts(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"use std.lists\n{expression} >> print"));
  }

  // The built-ins with a shape for ranges keep them ranges.
  [Theory]
  [InlineData("(0..5) >> get(2)", "2")]
  [InlineData("(0..5) >> length", "5")]
  [InlineData("(1..5) >> has(5)", "false")]
  [InlineData("(1..5) >> last", "4")]
  [InlineData("[] >> push(1..3)", "[1..3]")]
  [InlineData("[1..3] >> push(4..6)", "[1..3, 4..6]")]
  public void ABuiltInTakingARange_KeepsIt(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void TheProgramsOwnFunctions_AndFunctionValues_TakeRanges()
  {
    Assert.Equal("6\n10\n[0, 1]\n", Run("""
      fn total(xs: [int]): int { xs >> std.lists.sum }
      fn twice[T](xs: [T]): [T] { xs ++ xs }
      total(1..4) >> print
      1..5 -> numbers
      numbers >> total >> print
      fn(xs: [int]): [int] { xs } -> same
      same(0..2) >> print
      """));
    Assert.Equal("[0, 1, 0, 1]\n", Run("fn twice[T](xs: [T]): [T] { xs ++ xs }\n(0..2) >> twice >> print"));
  }

  // Only where an int fits the items.
  [Theory]
  [InlineData("fn f(xs: [string]): int { 0 }\nf(1..3)", "expected [string], found range")]
  [InlineData("fn f(x: int): int { x }\nf(1..3)", "expected int, found range")]
  [InlineData("fn f(xs: [int]?): int { 0 }\nf(1..3)", "expected [int]?, found range")]
  [InlineData("1..3 -> xs: [int]", "expected [int], found range")]
  public void ElseWhere_ARangeIsARange(string source, string message)
  {
    Assert.Contains(message, RunWithDiagnostics(source).Diagnostics.Select(d => d.Message));
  }

  [Fact]
  public void ALoop_ConvertsEachRound()
  {
    Assert.Equal("[0, 1, 3, 6]\n", Run("""
      0..4 >> for n { 0..=n >> std.lists.sum } >> print
      """));
  }
}

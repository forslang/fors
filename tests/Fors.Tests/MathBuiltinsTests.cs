namespace Fors.Tests;

// The built-ins in std.math, run as whole programs.
public class MathBuiltinsTests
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
  [InlineData("5", "5")]
  [InlineData("-5", "5")]
  [InlineData("0", "0")]
  [InlineData("1", "1")]
  [InlineData("-1", "1")]
  [InlineData("2147483647", "2147483647")]
  [InlineData("-2147483647", "2147483647")]
  [InlineData("3 - 10", "7")]
  [InlineData("10 - 3", "7")]
  public void Abs_GivesTheDistanceFromZero(string number, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{number} >> std.math.abs >> print"));
  }

  [Fact]
  public void Abs_CalledDirectlyAndWithUse()
  {
    const string source = """
      std.math.abs(-4) >> print
      use std.math.abs
      -6 >> abs >> print
      """;

    Assert.Equal("4\n6\n", Run(source));
  }

  // A typical puzzle step: the total distance between paired numbers.
  [Fact]
  public void Abs_InAPuzzleStyleSum()
  {
    const string source = """
      use std.math.abs
      use std.lists.{sort, sum}
      [3, 4, 2, 1, 3, 3] >> sort -> left
      [4, 3, 5, 3, 9, 3] >> sort -> right
      0..(left >> length) >> for i { (left >> get(i)) - (right >> get(i)) >> abs } >> sum >> print
      """;

    Assert.Equal("11\n", Run(source));
  }

  [Fact]
  public void Abs_InAFunction()
  {
    const string source = """
      fn distance(a: int, b: int): int {
        a - b >> std.math.abs
      }
      distance(2, 9) >> print
      distance(9, 2) >> print
      """;

    Assert.Equal("7\n7\n", Run(source));
  }

  // The smallest int has no positive counterpart that fits in an int, so
  // abs of it overflows, like negating it with unary minus.
  [Theory]
  [InlineData("(-2147483647 - 1) >> std.math.abs", "integer overflow")]
  [InlineData("\"5\" >> std.math.abs", "expected int, found string")]
  [InlineData("[3, -4] >> std.math.abs", "expected int, found list")]
  [InlineData("(1..3) >> std.math.abs", "expected int, found range")]
  [InlineData("none >> std.math.abs", "expected int, found none")]
  [InlineData("true >> std.math.abs", "expected int, found bool")]
  [InlineData("1 >> std.math.abs(2)", "'std.math.abs' takes 1 argument, got 2")]
  [InlineData("std.math.abs()", "'std.math.abs' takes 1 argument, got 0")]
  public void Abs_WithTheWrongArguments_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Abs_OfTheSmallestInt_FailsLikeNegatingIt()
  {
    Assert.Equal("integer overflow", RunError("-(-2147483647 - 1)").Message);
    Assert.Equal("integer overflow", RunError("(-2147483647 - 1) >> std.math.abs").Message);
  }

  [Fact]
  public void Abs_IsAValue()
  {
    Assert.Equal("<native fn std.math.abs>\n", Run("std.math.abs >> print"));
    Assert.Equal("3\n", Run("std.math.abs -> size\n-3 >> size >> print"));
  }
}

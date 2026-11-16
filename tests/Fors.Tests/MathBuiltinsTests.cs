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
  [InlineData("9223372036854775807", "9223372036854775807")]
  [InlineData("-9223372036854775807", "9223372036854775807")]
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
      0..(left >> length) >> for i { (left >> get(i) ?? 0) - (right >> get(i) ?? 0) >> abs } >> sum >> print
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
  [InlineData("(-9223372036854775807 - 1) >> std.math.abs", "integer overflow")]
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
    Assert.Equal("integer overflow", RunError("-(-9223372036854775807 - 1)").Message);
    Assert.Equal("integer overflow", RunError("(-9223372036854775807 - 1) >> std.math.abs").Message);
  }

  // min and max of two numbers; std.lists has min and max of a list.

  [Theory]
  [InlineData("3, 5", "3", "5")]
  [InlineData("5, 3", "3", "5")]
  [InlineData("4, 4", "4", "4")]
  [InlineData("-2, 1", "-2", "1")]
  [InlineData("0, -7", "-7", "0")]
  [InlineData("9223372036854775807, -9223372036854775807 - 1", "-9223372036854775808", "9223372036854775807")]
  public void MinAndMax_PickOneOfTheTwo(string numbers, string min, string max)
  {
    Assert.Equal($"{min}\n{max}\n", Run($"std.math.min({numbers}) >> print\nstd.math.max({numbers}) >> print"));
  }

  [Fact]
  public void MinAndMax_InAPipe()
  {
    Assert.Equal("0\n10\n", Run("-4 >> std.math.max(0) >> print\n25 >> std.math.min(10) >> print"));
  }

  // Clamping a page number, the case that asked for them.
  [Fact]
  public void MinAndMax_ClampAValue()
  {
    const string source = """
      use std.math.{min, max}
      fn clamp(n: int, low: int, high: int): int { n >> max(low) >> min(high) }
      [-5, 3, 12] >> for n { clamp(n, 0, 10) } >> print
      """;

    Assert.Equal("[0, 3, 10]\n", Run(source));
  }

  // The same name in two modules: each full path is its own function.
  [Fact]
  public void MathMax_AndListsMax_AreDifferentFunctions()
  {
    const string source = """
      std.math.max(3, 8) >> print
      [3, 8, 5] >> std.lists.max >> print
      std.math.max >> print
      std.lists.max >> print
      """;

    Assert.Equal("8\n8\n<fn max>\n<native fn std.lists.max>\n", Run(source));
  }

  [Fact]
  public void BothMaxes_CanBeUsedWithRenames()
  {
    const string source = """
      use std.math.max -> larger
      use std.lists.max -> largest
      larger(2, 9) >> print
      [4, 1, 7] >> largest >> print
      """;

    Assert.Equal("9\n7\n", Run(source));
  }

  [Fact]
  public void UsingBothMaxesUnderOneName_IsAlreadyDefined()
  {
    var error = RunError("use std.math.max\nuse std.lists.max");

    Assert.Equal("'max' is already defined", error.Message);
  }

  // A bare max could mean any of the modules, so the hint names each, in order.
  [Theory]
  [InlineData("max(1, 2)", "max")]
  [InlineData("[1, 2] >> min", "min")]
  public void ABareMinOrMax_SuggestsEveryModule(string source, string name)
  {
    Assert.Equal(
      $"'{name}' is not defined (did you mean 'std.lists.{name}', 'std.math.{name}' or 'std.sets.{name}'?)",
      RunError(source).MessageWithHint);
  }

  [Theory]
  [InlineData("std.math.min(1)", "'std.math.min' takes 2 arguments, got 1")]
  [InlineData("[1, 2] >> std.math.max", "'std.math.max' takes 2 arguments, got 1")]
  public void MinAndMax_WithTheWrongArguments_AreARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // clamp keeps a value between two bounds, the value first so a pipe fills it.

  [Theory]
  [InlineData("5, 0, 10", "5")]
  [InlineData("-3, 0, 10", "0")]
  [InlineData("15, 0, 10", "10")]
  [InlineData("0, 0, 10", "0")]
  [InlineData("10, 0, 10", "10")]
  [InlineData("7, 7, 7", "7")]
  [InlineData("3, 7, 7", "7")]
  [InlineData("-5, -10, -1", "-5")]
  [InlineData("-20, -10, -1", "-10")]
  [InlineData("9223372036854775807, 0, 100", "100")]
  [InlineData("-9223372036854775807 - 1, -9223372036854775807 - 1, 9223372036854775807", "-9223372036854775808")]
  public void Clamp_KeepsTheValueBetweenTheBounds(string arguments, string expected)
  {
    Assert.Equal(expected + "\n", Run($"std.math.clamp({arguments}) >> print"));
  }

  // Clamping a page number, the case that asked for it.
  [Fact]
  public void Clamp_InAPipe()
  {
    const string source = """
      use std.math
      4 -> last_page
      [-2, 0, 3, 9] >> for page { page - 1 >> math.clamp(0, last_page) } >> print
      """;

    Assert.Equal("[0, 0, 2, 4]\n", Run(source));
  }

  [Fact]
  public void Clamp_WithUseAndARename()
  {
    const string source = """
      use std.math.clamp
      use std.math.clamp -> keep_within
      12 >> clamp(1, 9) >> print
      -1 >> keep_within(1, 9) >> print
      """;

    Assert.Equal("9\n1\n", Run(source));
  }

  [Fact]
  public void Clamp_InAFunction()
  {
    const string source = """
      fn percent(n: int): int {
        n >> std.math.clamp(0, 100)
      }
      [-1, 50, 101] >> for n { n >> percent } >> print
      """;

    Assert.Equal("[0, 50, 100]\n", Run(source));
  }

  // Bounds the wrong way round are an error whatever the value, and the
  // message shows them, since they are often computed.
  [Theory]
  [InlineData("std.math.clamp(5, 10, 0)", "low (10) is greater than high (0)")]
  [InlineData("std.math.clamp(20, 10, 0)", "low (10) is greater than high (0)")]
  [InlineData("std.math.clamp(-5, 10, 0)", "low (10) is greater than high (0)")]
  [InlineData("std.math.clamp(0, 1, 0)", "low (1) is greater than high (0)")]
  [InlineData("std.math.clamp(0, -1, -2)", "low (-1) is greater than high (-2)")]
  [InlineData("3 >> std.math.clamp(4, 2)", "low (4) is greater than high (2)")]
  public void Clamp_WithLowAboveHigh_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Clamp_WithLowAboveHigh_StopsTheProgram()
  {
    var (output, diagnostics) = RunWithDiagnostics("1 >> print\nstd.math.clamp(0, 2, 1) >> print\n3 >> print");

    Assert.Equal("1\n", output);
    Assert.Single(diagnostics);
  }

  [Theory]
  [InlineData("std.math.clamp(5, 0)", "'std.math.clamp' takes 3 arguments, got 2")]
  [InlineData("5 >> std.math.clamp(10)", "'std.math.clamp' takes 3 arguments, got 2")]
  [InlineData("std.math.clamp(5, 0, 10, 20)", "'std.math.clamp' takes 3 arguments, got 4")]
  public void Clamp_WithTheWrongArguments_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // A wrong type is reported before the bounds are compared.
  [Fact]
  public void Clamp_ChecksTypesBeforeTheBounds()
  {
    Assert.Equal("expected int, found string", RunError("std.math.clamp(5, \"10\", 0)").Message);
  }

  [Fact]
  public void ABareClamp_SuggestsStdMath()
  {
    Assert.Equal(
      "'clamp' is not defined (did you mean 'std.math.clamp'?)",
      RunError("5 >> clamp(0, 10)").MessageWithHint);
  }

  [Fact]
  public void Clamp_IsAValue()
  {
    Assert.Equal("<fn clamp>\n", Run("std.math.clamp >> print"));
  }

  // abs takes Number's dictionary at each call, so it can only be called;
  // clamp only needs Ordered, which takes none, so it is a value.
  [Fact]
  public void Abs_CanOnlyBeCalled()
  {
    Assert.Equal("'std.math.abs' needs traits for its types, so it can only be called",
      RunError("std.math.abs >> print").Message);
  }

  // These take a number or anything ordered, so the type checker reports
  // anything else at the argument before the program runs.
  [Theory]
  [InlineData("std.math.max(none, none)", "none isn't ordered, which 'max' needs", "none")]
  [InlineData("std.math.max(\"5\", 2)", "expected string, found int", "2")]
  [InlineData("std.math.min(1, [2])", "expected int, found [int]", "[2]")]
  [InlineData("std.math.clamp(5, 0, [10])", "expected int, found [int]", "[10]")]
  [InlineData("std.math.clamp(\"5\", \"0\", 10)", "expected string, found int", "10")]
  [InlineData("(1..3) >> std.math.clamp(1..2, 2..3)", "range isn't ordered, which 'clamp' needs", "(1..3)")]
  [InlineData("std.math.clamp(5, none, 10)", "expected int, found none", "none")]
  [InlineData("\"5\" >> std.math.abs", "string doesn't implement Number, which 'abs' needs", "\"5\"")]
  [InlineData("[3, -4] >> std.math.abs", "[int] doesn't implement Number, which 'abs' needs", "[3, -4]")]
  [InlineData("true >> std.math.abs", "bool doesn't implement Number, which 'abs' needs", "true")]
  [InlineData("none >> std.math.abs", "none doesn't implement Number, which 'abs' needs", "none")]
  [InlineData("(1..3) >> std.math.abs", "range doesn't implement Number, which 'abs' needs", "(1..3)")]
  public void MathNatives_WithTheWrongArgumentTypes_AreACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }
}

namespace Fors.Tests;

// The std.maps and std.math functions added with the library plan, written
// in Fors: from_entries, update, merge, filter and map_values; pow, gcd,
// lcm, sign and mod.
public class MapAndMathFunctionTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Value(string expression)
  {
    var (output, diagnostics) = RunWithDiagnostics($"use std.maps\nuse std.math\n{expression} >> print");
    Assert.Empty(diagnostics);
    return output.TrimEnd('\n');
  }

  private static (string Message, string Covered) Error(string expression)
  {
    var source = $"use std.math\n{expression}";
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("[(\"a\", 1), (\"b\", 2)] >> maps.from_entries", "[\"a\": 1, \"b\": 2]")]
  [InlineData("[(\"a\", 1), (\"a\", 3)] >> maps.from_entries", "[\"a\": 3]")]
  [InlineData("[] >> maps.from_entries", "[:]")]
  [InlineData("[\"a\": 1] >> maps.entries >> maps.from_entries", "[\"a\": 1]")]
  [InlineData("[\"a\": 1] >> maps.update(\"a\", 0, fn(n) { n + 1 })", "[\"a\": 2]")]
  [InlineData("[\"a\": 1] >> maps.update(\"b\", 0, fn(n) { n + 1 })", "[\"a\": 1, \"b\": 1]")]
  [InlineData("[1: [\"x\"]] >> maps.update(1, [], fn(xs) { xs >> push(\"y\") })", "[1: [\"x\", \"y\"]]")]
  [InlineData("[\"a\": 1, \"b\": 2] >> maps.pop(\"a\")", "(1, [\"b\": 2])")]
  [InlineData("[\"a\": 1] >> maps.pop(\"z\")", "(none, [\"a\": 1])")]
  [InlineData("[\"a\": none] >> maps.pop(\"a\")", "(none, [:])")]
  [InlineData("[1: [\"x\"]] >> maps.pop(1) -> (xs, rest)\nrest >> set(1, (xs ?? []) ++ [\"y\"])", "[1: [\"x\", \"y\"]]")]
  [InlineData("[\"a\": 1, \"b\": 2] >> maps.merge([\"b\": 20, \"c\": 30])", "[\"a\": 1, \"b\": 20, \"c\": 30]")]
  [InlineData("[:] >> maps.merge([\"a\": 1])", "[\"a\": 1]")]
  [InlineData("[\"a\": 1, \"b\": 2, \"c\": 3] >> maps.filter(fn(_k, v) { v != 2 })", "[\"a\": 1, \"c\": 3]")]
  [InlineData("[\"a\": 1, \"b\": 2] >> maps.filter(fn(k, _v) { k == \"b\" })", "[\"b\": 2]")]
  [InlineData("[\"a\": 1, \"b\": 2] >> maps.map_values(fn(v) { v * 10 })", "[\"a\": 10, \"b\": 20]")]
  [InlineData("[\"a\": 1] >> maps.map_values(string)", "[\"a\": \"1\"]")]
  [InlineData("[\"a\": none] >> maps.map_values(fn(v: int?) { v })", "[\"a\": none]")]
  [InlineData("2 >> math.pow(10)", "1024")]
  [InlineData("-3 >> math.pow(3)", "-27")]
  [InlineData("5 >> math.pow(0)", "1")]
  [InlineData("0 >> math.pow(0)", "1")]
  [InlineData("2 >> math.pow(62)", "4611686018427387904")]
  [InlineData("-2 >> math.pow(63)", "-9223372036854775808")]
  [InlineData("12 >> math.gcd(18)", "6")]
  [InlineData("12 >> math.gcd(-18)", "6")]
  [InlineData("0 >> math.gcd(5)", "5")]
  [InlineData("0 >> math.gcd(0)", "0")]
  [InlineData("4 >> math.lcm(6)", "12")]
  [InlineData("-4 >> math.lcm(6)", "12")]
  [InlineData("0 >> math.lcm(6)", "0")]
  [InlineData("-7 >> math.sign", "-1")]
  [InlineData("0 >> math.sign", "0")]
  [InlineData("9 >> math.sign", "1")]
  [InlineData("-1 >> math.mod(5)", "4")]
  [InlineData("-10 >> math.mod(5)", "0")]
  [InlineData("7 >> math.mod(5)", "2")]
  [InlineData("7 >> math.mod(-5)", "2")]
  [InlineData("-7 >> math.mod(-5)", "3")]
  public void TheFunctions_GiveTheirResults(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // update and merge give new maps; the ones they were given stay.
  [Fact]
  public void TheMapFunctions_LeaveTheirMapsAlone()
  {
    Assert.Equal(
      "[\"a\": 1]",
      Value("[\"a\": 1] -> m\nm >> maps.update(\"a\", 0, fn(n) { n + 1 }) -> _u\nm >> maps.merge([\"a\": 9]) -> _v\nm"));
  }

  // pow matches multiplying by hand, for every small base and exponent.
  [Fact]
  public void Pow_MatchesRepeatedMultiplication()
  {
    var lines = new List<string>();
    for (var b = -5; b <= 5; b++)
    {
      for (var e = 0; e <= 12; e++)
      {
        lines.Add($"{b} >> math.pow({e}) >> print");
      }
    }

    var (output, diagnostics) = RunWithDiagnostics("use std.math\n" + string.Join("\n", lines));
    Assert.Empty(diagnostics);
    var expected = new List<string>();
    for (var b = -5; b <= 5; b++)
    {
      for (var e = 0; e <= 12; e++)
      {
        expected.Add(((long)Math.Pow(b, e)).ToString(System.Globalization.CultureInfo.InvariantCulture));
      }
    }

    Assert.Equal(expected, output.TrimEnd('\n').Split('\n'));
  }

  [Theory]
  [InlineData("2 >> math.pow(63)", "integer overflow")]
  [InlineData("2 >> math.pow(-1)", "can't raise to a negative power, -1")]
  [InlineData("5 >> math.mod(0)", "division by zero")]
  public void Mistakes_AreRuntimeErrorsAtTheCall(string expression, string message)
  {
    Assert.Equal((message, expression), Error(expression));
  }
}

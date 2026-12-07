namespace Fors.Tests;

// std.math.to_base and parse_base: ints written in, and read from, a base
// from 2 to 36, lowercase letters out, either case in, a sign for negative
// numbers, no prefix.
public class NumberBaseTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Value(string expression)
  {
    var (output, diagnostics) = RunWithDiagnostics($"use std.math\n{expression} >> print");
    Assert.Empty(diagnostics);
    return output.TrimEnd('\n');
  }

  [Theory]
  [InlineData("123 >> math.to_base(8)", "173")]
  [InlineData("255 >> math.to_base(16)", "ff")]
  [InlineData("5 >> math.to_base(2)", "101")]
  [InlineData("35 >> math.to_base(36)", "z")]
  [InlineData("0 >> math.to_base(7)", "0")]
  [InlineData("-10 >> math.to_base(2)", "-1010")]
  [InlineData("9223372036854775807 >> math.to_base(16)", "7fffffffffffffff")]
  [InlineData("-9223372036854775808 >> math.to_base(16)", "-8000000000000000")]
  [InlineData("-9223372036854775808 >> math.to_base(2)",
    "-1000000000000000000000000000000000000000000000000000000000000000")]
  [InlineData("1234 >> math.to_base(10)", "1234")]
  public void ToBase_WritesTheDigits(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  [Theory]
  [InlineData("\"ff\" >> math.parse_base(16)", "Ok(255)")]
  [InlineData("\"FF\" >> math.parse_base(16)", "Ok(255)")]
  [InlineData("\"fF\" >> math.parse_base(16)", "Ok(255)")]
  [InlineData("\"173\" >> math.parse_base(8)", "Ok(123)")]
  [InlineData("\"-1010\" >> math.parse_base(2)", "Ok(-10)")]
  [InlineData("\"+z\" >> math.parse_base(36)", "Ok(35)")]
  [InlineData("\"007\" >> math.parse_base(10)", "Ok(7)")]
  [InlineData("\"7fffffffffffffff\" >> math.parse_base(16)", "Ok(9223372036854775807)")]
  [InlineData("\"-8000000000000000\" >> math.parse_base(16)", "Ok(-9223372036854775808)")]
  [InlineData("\"0xff\" >> math.parse_base(16)", "Err(\"can't read \\\"0xff\\\" as a number in base 16\")")]
  [InlineData("\"8\" >> math.parse_base(8)", "Err(\"can't read \\\"8\\\" as a number in base 8\")")]
  [InlineData("\"\" >> math.parse_base(10)", "Err(\"can't read \\\"\\\" as a number in base 10\")")]
  [InlineData("\"-\" >> math.parse_base(10)", "Err(\"can't read \\\"-\\\" as a number in base 10\")")]
  [InlineData("\" 1\" >> math.parse_base(10)", "Err(\"can't read \\\" 1\\\" as a number in base 10\")")]
  [InlineData("\"1_0\" >> math.parse_base(10)", "Err(\"can't read \\\"1_0\\\" as a number in base 10\")")]
  [InlineData("\"8000000000000000\" >> math.parse_base(16)",
    "Err(\"\\\"8000000000000000\\\" in base 16 doesn't fit in an int\")")]
  [InlineData("\"-8000000000000001\" >> math.parse_base(16)",
    "Err(\"\\\"-8000000000000001\\\" in base 16 doesn't fit in an int\")")]
  public void ParseBase_ReadsTheDigits(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // Every int written in every base reads back as itself.
  [Fact]
  public void Writing_AndReadingBack_GivesTheNumber()
  {
    long[] numbers = [0, 1, -1, 7, 35, 36, -37, 1000, 123456789, long.MaxValue, long.MinValue, long.MinValue + 1];
    var list = string.Join(", ", numbers.Select(n => n == long.MinValue ? "-9223372036854775807 - 1" : $"{n}"));
    var source = $$"""
      use std.math
      [{{list}}] -> numbers
      2..=36 >> for base {
        numbers >> for n { n >> math.to_base(base) >> math.parse_base(base) == Ok(n) }
      } >> std.lists.flatten >> std.lists.all(fn(same) { same }) >> print
      """;
    Assert.Equal("true\n", RunWithDiagnostics(source).Output);
  }

  // Against .NET for the bases it writes.
  [Fact]
  public void ToBase_AgreesWithConvert()
  {
    long[] numbers = [0, 5, 255, 4096, 123456789, long.MaxValue];
    foreach (var number in numbers)
    {
      foreach (var radix in new[] { 2, 8, 16 })
      {
        Assert.Equal(Convert.ToString(number, radix), Value($"{number} >> math.to_base({radix})"));
      }
    }
  }

  [Theory]
  [InlineData("5 >> math.to_base(1)", "a base is from 2 to 36, not 1")]
  [InlineData("5 >> math.to_base(37)", "a base is from 2 to 36, not 37")]
  [InlineData("\"5\" >> math.parse_base(0)", "a base is from 2 to 36, not 0")]
  public void ABaseOutside2To36_IsAnError(string expression, string message)
  {
    var source = $"use std.math\n{expression} >> print";
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    Assert.Equal(message, error.Message);
    Assert.Equal(expression, source[error.Span.Start.Index..error.Span.End.Index]);
  }
}

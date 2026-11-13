namespace Fors.Tests;

// An int is 64 bits: from -9223372036854775808 to 9223372036854775807,
// in literals, arithmetic (still checked for overflow), parsing, ranges,
// collections and built files.
public class Int64Tests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static string RunError(string source)
  {
    var errors = Pipeline.Run(source, new StringWriter());
    return Assert.Single(errors).Message;
  }

  [Theory]
  [InlineData("3000000000 * 3", "9000000000")]
  [InlineData("9223372036854775807", "9223372036854775807")]
  [InlineData("-9223372036854775807 - 1", "-9223372036854775808")]
  [InlineData("4294967296 / 2", "2147483648")]
  [InlineData("10000000000 % 7", "4")]
  [InlineData("[3000000000, 3000000000] >> std.lists.sum", "6000000000")]
  [InlineData("(0..3000000000) >> length", "3000000000")]
  [InlineData("(1..=100000) >> std.math.sum_range", "5000050000")]
  [InlineData("(5000000000..5000000003) >> get(2) ?? 0", "5000000002")]
  [InlineData("\"8000000000\" >> int", "8000000000")]
  [InlineData("\"-8000000000\" >> parse_int ?? 0", "-8000000000")]
  [InlineData("[5000000000: \"big\"] >> get(5000000000) ?? \"\"", "big")]
  [InlineData("std.math.abs(-5000000000)", "5000000000")]
  public void IntsGoPast32Bits(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run($"({expression}) >> print"));
  }

  [Theory]
  [InlineData("9223372036854775807 + 1")]
  [InlineData("-9223372036854775807 - 2")]
  [InlineData("5000000000 * 5000000000")]
  [InlineData("(0..5000000000) >> std.math.sum_range")]
  public void PastSixtyFourBits_IsAnOverflow(string expression)
  {
    Assert.Equal("integer overflow", RunError($"{expression} >> print"));
  }

  [Fact]
  public void ALiteralTooLargeFor64Bits_IsAnError()
  {
    Assert.Contains("number too large, max is 9223372036854775807",
      Pipeline.Parse("9223372036854775808 -> x").Diagnostics.Select(d => d.Message));
  }

  [Fact]
  public void AnIndexPastTheList_IsNone()
  {
    Assert.Equal("none\n[]\n", Run("[1] >> get(5000000000) >> print\n[1] >> slice(5000000000..6000000000) >> print"));
  }

  [Fact]
  public void AnExitCodeMustFitIn32Bits()
  {
    Assert.Equal("an exit code must fit in 32 bits, found 5000000000", RunError("5000000000 >> exit"));
  }

  [Fact]
  public void ABigConstant_SurvivesABuiltFile()
  {
    var built = Pipeline.Build("8000000000 * -1 >> print", "big.fors");
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal("-8000000000\n", output.ToString());
  }
}

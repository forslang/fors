using Fors.Runtime;

namespace Fors.Tests;

// The standard library findings of the audit of 2026-11-13.
public class StandardLibraryAuditTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  private static string Printed(string expression)
  {
    var (output, errors) = Run($"use std.time.times\n{expression} >> print");
    Assert.Empty(errors);
    return output.TrimEnd('\n');
  }

  [Theory]
  [InlineData("[1, 2, 3] >> std.lists.chunks(9223372036854775807)", "[[1, 2, 3]]")]
  [InlineData("[1, 2, 3, 4, 5] >> std.lists.chunks(2)", "[[1, 2], [3, 4], [5]]")]
  [InlineData("[] >> std.lists.chunks(3)", "[]")]
  [InlineData("std.math.gcd(-9223372036854775807 - 1, 2)", "2")]
  [InlineData("std.math.gcd(12, -18)", "6")]
  [InlineData("std.math.gcd(0, 0)", "0")]
  [InlineData("-1 >> std.math.mod(-9223372036854775807 - 1)", "9223372036854775807")]
  [InlineData("(-9223372036854775807 - 1) >> std.math.mod(-1)", "0")]
  [InlineData("-1 >> std.math.mod(5)", "4")]
  [InlineData("-7 >> std.math.mod(-5)", "3")]
  public void ResultsThatFit_DontOverflow(string expression, string expected)
  {
    Assert.Equal(expected, Printed(expression));
  }

  [Theory]
  [InlineData("\"14:30:05.\"")]
  [InlineData("\"+1:+3:+5\"")]
  [InlineData("\"9:30\"")]
  [InlineData("\"14:3x\"")]
  public void ATimeOfDay_WantsTwoDigitsEach(string text)
  {
    Assert.StartsWith("Err(", Printed($"{text} >> times.parse"));
  }

  [Theory]
  [InlineData("\"14:30\"", "Ok(Time(hour: 14, minute: 30, second: 0, nanosecond: 0))")]
  [InlineData("\"14:30:05.25\"", "Ok(Time(hour: 14, minute: 30, second: 5, nanosecond: 250000000))")]
  public void ATimeOfDay_StillParses(string text, string expected)
  {
    Assert.Equal(expected, Printed($"{text} >> times.parse"));
  }

  [Fact]
  public void AnErrorInAStandardModule_PointsAtTheProgramsCall()
  {
    const string source = "use std.time.durations\n1 -> _a\ndurations.days(106752) >> print";

    var error = Assert.Single(Run(source).Errors);

    Assert.Equal(("integer overflow", 3, null), (error.Message, error.Span.Start.Line, error.Span.Start.File));
  }

  [Fact]
  public void AProgram_IsntOfferedStdSystem()
  {
    Assert.Equal("'fail' is not defined", Assert.Single(Run("fail(\"x\")").Errors).MessageWithHint);
  }

  // By code point, as length and chars count: a character past U+FFFF comes
  // after U+FF45, though its UTF-16 units come first.
  [Theory]
  [InlineData("😀", "ｅ", 1)]
  [InlineData("a", "ab", -1)]
  [InlineData("", "a", -1)]
  [InlineData("b", "a", 1)]
  [InlineData("😀", "😀", 0)]
  [InlineData("￿", "😀", -1)]
  public void Text_IsOrderedByCodePoint(string a, string b, int sign)
  {
    Assert.Equal(sign, Math.Sign(TextOrder.Compare(a, b)));
    Assert.Equal(-sign, Math.Sign(TextOrder.Compare(b, a)));
  }

  [Fact]
  public void SortingAndKeys_FollowCodePoints()
  {
    var (output, errors) = Run("""
      ("😀" < "ｅ") >> print
      ["ｅ", "😀", "a"] >> std.lists.sort >> print
      ["😀": 1, "ｅ": 2] >> print
      """);

    Assert.Empty(errors);
    Assert.Equal("false\n[\"a\", \"ｅ\", \"😀\"]\n[\"ｅ\": 2, \"😀\": 1]\n", output);
  }
}

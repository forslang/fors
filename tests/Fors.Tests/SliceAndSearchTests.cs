namespace Fors.Tests;

// std.strings.starts_with, ends_with and contains, which ask about a part
// of a text, and slice in the prelude, which takes the positions a range
// gives out of a string or a list. Positions past the end are left out,
// a negative start is an error.
public class SliceAndSearchTests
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
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // starts_with, ends_with, contains

  [Theory]
  [InlineData("\"three4\" >> std.strings.starts_with(\"three\")", "true")]
  [InlineData("\"three4\" >> std.strings.starts_with(\"four\")", "false")]
  [InlineData("\"ab\" >> std.strings.starts_with(\"abc\")", "false")]
  [InlineData("\"ab\" >> std.strings.starts_with(\"\")", "true")]
  [InlineData("\"\" >> std.strings.starts_with(\"\")", "true")]
  [InlineData("\"Abc\" >> std.strings.starts_with(\"a\")", "false")]
  [InlineData("\"input.txt\" >> std.strings.ends_with(\".txt\")", "true")]
  [InlineData("\"input.txt\" >> std.strings.ends_with(\".fors\")", "false")]
  [InlineData("\"a\" >> std.strings.ends_with(\"ba\")", "false")]
  [InlineData("\"a\" >> std.strings.ends_with(\"\")", "true")]
  [InlineData("\"xtwone3\" >> std.strings.contains(\"one\")", "true")]
  [InlineData("\"xtwone3\" >> std.strings.contains(\"four\")", "false")]
  [InlineData("\"abc\" >> std.strings.contains(\"\")", "true")]
  [InlineData("\"abc\" >> std.strings.contains(\"B\")", "false")]
  [InlineData("\"👋 hi\" >> std.strings.starts_with(\"👋\")", "true")]
  [InlineData("\"straße\" >> std.strings.ends_with(\"ße\")", "true")]
  public void SearchingAText_GivesABool(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  // Ordinal: no culture-specific matching, so "ss" isn't "ß" and a
  // combining accent isn't the precomposed letter.
  [Theory]
  [InlineData("\"straße\" >> std.strings.contains(\"ss\")")]
  [InlineData("\"e\\u0301\" >> std.strings.starts_with(\"é\")")]
  public void Searching_IsOrdinal(string expression)
  {
    if (expression.Contains("\\u"))
    {
      expression = expression.Replace("\\u0301", "́");
    }

    Assert.Equal("false\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void SearchingWorksWithUse()
  {
    const string source = """
      use std.strings.{starts_with, ends_with, contains}
      ["a.fors", "b.txt", "c.fors"] >> for f { if f >> ends_with(".fors") { f } else { continue } } >> print
      "abc" >> starts_with("ab") >> print
      "abc" >> contains("bc") >> print
      """;

    Assert.Equal("[\"a.fors\", \"c.fors\"]\ntrue\ntrue\n", Run(source));
  }

  // has stays about items: a string isn't a collection.
  [Fact]
  public void HasOnAString_IsStillAnError()
  {
    Assert.Equal("expected list, map, range or set, found string", Error("\"abc\" >> has(\"b\")").Message);
  }

  [Theory]
  [InlineData("5 >> std.strings.contains(\"a\")", "expected string, found int", "5")]
  [InlineData("\"a\" >> std.strings.starts_with(1)", "expected string, found int", "1")]
  [InlineData("[\"a\"] >> std.strings.ends_with(\"a\")", "expected string, found [string]", "[\"a\"]")]
  public void SearchingSomethingElse_IsACompileError(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  // slice on strings

  [Theory]
  [InlineData("\"hello\" >> slice(1..3)", "el")]
  [InlineData("\"hello\" >> slice(0..5)", "hello")]
  [InlineData("\"hello\" >> slice(0..=4)", "hello")]
  [InlineData("\"hello\" >> slice(1..=1)", "e")]
  [InlineData("\"hello\" >> slice(2..2)", "")]
  [InlineData("\"hello\" >> slice(4..2)", "")]
  [InlineData("\"ab\" >> slice(1..9)", "b")]
  [InlineData("\"ab\" >> slice(2..9)", "")]
  [InlineData("\"ab\" >> slice(7..9)", "")]
  [InlineData("\"\" >> slice(0..3)", "")]
  [InlineData("\"a👋b\" >> slice(1..2)", "👋")]
  [InlineData("\"👋👋👋\" >> slice(1..9)", "👋👋")]
  [InlineData("\"日本語\" >> slice(0..2)", "日本")]
  [InlineData("slice(\"hello\", 3..5)", "lo")]
  public void SlicingAString_GivesTheCharactersAtThosePositions(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  // It counts what chars and length count, so a slice of the whole length
  // is the text and the pieces join back up.
  [Theory]
  [InlineData("hello")]
  [InlineData("a👋b")]
  [InlineData("étude")]
  [InlineData("")]
  public void SlicingAString_AgreesWithCharsAndLength(string text)
  {
    var source = $$"""
      "{{text}}" -> s
      s >> std.strings.chars -> cs
      ((s >> slice(0..(s >> length))) == s) >> print
      0..(cs >> length) >> for i { ((s >> slice(i..i + 1)) == (cs >> get(i))) } >> print
      ((s >> slice(0..2)) ++ (s >> slice(2..99)) == s) >> print
      """;

    var lines = Run(source).Split('\n');

    Assert.Equal("true", lines[0]);
    Assert.DoesNotContain("false", lines[1]);
    Assert.Equal("true", lines[2]);
  }

  // Day 1 of 2023 checks for a spelled-out digit at each position.
  [Fact]
  public void SlicingAString_FindsAWordAtAPosition()
  {
    const string source = """
      ["one", "two", "three"] -> words
      "xtwone3" -> line
      0..(line >> length) >> for i {
        words >> for w { if (line >> slice(i..i + (w >> length))) == w { w } else { continue } }
      } >> print
      """;

    Assert.Equal("[[], [\"two\"], [], [\"one\"], [], [], []]\n", Run(source));
  }

  // slice on lists

  [Theory]
  [InlineData("[5, 6, 7] >> slice(1..9)", "[6, 7]")]
  [InlineData("[5, 6, 7] >> slice(0..2)", "[5, 6]")]
  [InlineData("[5, 6, 7] >> slice(0..=2)", "[5, 6, 7]")]
  [InlineData("[5, 6, 7] >> slice(1..1)", "[]")]
  [InlineData("[5, 6, 7] >> slice(2..0)", "[]")]
  [InlineData("[5, 6, 7] >> slice(3..5)", "[]")]
  [InlineData("[] >> slice(0..5)", "[]")]
  [InlineData("[\"a\", \"b\"] >> slice(1..2)", "[\"b\"]")]
  [InlineData("[[1], [2, 3]] >> slice(1..2)", "[[2, 3]]")]
  public void SlicingAList_GivesTheItemsAtThosePositions(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void SlicingAList_LeavesItAsItWas()
  {
    Assert.Equal("[2]\n[1, 2, 3]\n", Run("[1, 2, 3] -> xs\nxs >> slice(1..2) >> print\nxs >> print"));
  }

  // Windows of a row, and splitting a list in two.
  [Fact]
  public void SlicingAList_GivesWindowsAndHalves()
  {
    const string source = """
      [1, 2, 3, 4] -> row
      0..(row >> length) - 1 >> for i { row >> slice(i..i + 2) } >> print
      (row >> length) / 2 -> half
      row >> slice(0..half) >> print
      row >> slice(half..(row >> length)) >> print
      """;

    Assert.Equal("[[1, 2], [2, 3], [3, 4]]\n[1, 2]\n[3, 4]\n", Run(source));
  }

  // The type follows the shape: a string gives a string, a list a list of
  // its items.
  [Theory]
  [InlineData("(\"ab\" >> slice(0..1)) + 1", "expected int, found string", "(\"ab\" >> slice(0..1))")]
  [InlineData("([1] >> slice(0..1)) ++ [\"a\"]", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("5 >> slice(0..1)", "expected string, list or bytes, found int", "5")]
  [InlineData("[1: 2] >> slice(0..1)", "expected string, list or bytes, found [int: int]", "[1: 2]")]
  [InlineData("\"ab\" >> slice(0)", "expected range, found int", "0")]
  [InlineData("(1..5) >> slice(0..1)", "expected string, list or bytes, found range", "(1..5)")]
  public void SlicingTheWrongThing_IsACompileError(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  // A negative start is reported where the slice is called.
  [Theory]
  [InlineData("0 -> i\n\"abc\" >> slice(i - 1..i + 1)", "a slice can't start at -1 (positions count from 0)")]
  [InlineData("[1, 2] >> slice(-3..9)", "a slice can't start at -3 (positions count from 0)")]
  [InlineData("[1, 2] >> slice(-1..-5)", "a slice can't start at -1 (positions count from 0)")]
  public void ANegativeStart_IsARuntimeError(string source, string message)
  {
    var (actual, covered) = Error(source);

    Assert.Equal(message, actual);
    Assert.EndsWith("slice(", covered[..(covered.IndexOf("slice(", StringComparison.Ordinal) + 6)]);
  }

  // Values the checker can't type still meet the native's own checks.
  [Theory]
  [InlineData("5 -> mut v: unknown\nv >> slice(0..1)", "expected string, list or bytes, found int")]
  [InlineData("5 -> mut v: unknown\n\"ab\" >> slice(v)", "expected range, found int")]
  [InlineData("5 -> mut v: unknown\nv >> std.strings.contains(\"a\")", "expected string, found int")]
  public void UntypedValues_AreCheckedWhenTheProgramRuns(string source, string message)
  {
    Assert.Equal(message, Error(source).Message);
  }
}

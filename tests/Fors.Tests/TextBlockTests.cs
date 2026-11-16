namespace Fors.Tests;

// `"""` texts over several lines, as Swift's: the content starts on the line
// after the opening `"""`, the closing `"""` stands on a line of its own,
// its indentation is taken off every line, and the line break before it
// isn't part of the text. Escapes and `{…}` work as in ordinary text.
public class TextBlockTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  // The text's lines, printed as a list, so each is quoted and escaped.
  private static string Text(string source)
  {
    var (output, errors) = Run($"{source} >> string >> std.strings.split(\"\\n\") >> print");
    Assert.Empty(errors);
    return output.TrimEnd('\n');
  }

  [Theory]
  [InlineData("\"\"\"\n  a\n  b\n  \"\"\"", "[\"a\", \"b\"]")]
  [InlineData("\"\"\"\na\nb\n\"\"\"", "[\"a\", \"b\"]")]
  [InlineData("\"\"\"\n    a\n      b\n    \"\"\"", "[\"a\", \"  b\"]")]
  [InlineData("\"\"\"\n  a\n\n  b\n  \"\"\"", "[\"a\", \"\", \"b\"]")]
  [InlineData("\"\"\"\n  a\n   \n  b\n  \"\"\"", "[\"a\", \"\", \"b\"]")]
  [InlineData("\"\"\"\n  a\n\n  \"\"\"", "[\"a\", \"\"]")]
  [InlineData("\"\"\"\n\"\"\"", "[\"\"]")]
  [InlineData("\"\"\"   \n  a\n  \"\"\"", "[\"a\"]")]
  public void TheClosingLinesIndentation_ComesOffEveryLine(string text, string lines)
  {
    Assert.Equal(lines, Text(text));
  }

  [Theory]
  [InlineData("\"\"\"\n  a\\tb \\\"c\\\" \\{d\\} \\\\\n  \"\"\"", "[\"a\\tb \\\"c\\\" \\{d} \\\\\"]")]
  [InlineData("\"\"\"\n  one \\\n  two\n  \"\"\"", "[\"one two\"]")]
  [InlineData("\"\"\"\n  \"quoted\" and \"\" too\n  \"\"\"", "[\"\\\"quoted\\\" and \\\"\\\" too\"]")]
  public void EscapesAndQuotes_WorkInside(string text, string lines)
  {
    Assert.Equal(lines, Text(text));
  }

  [Fact]
  public void Interpolation_WorksInside()
  {
    // a printed list escapes `{`, so its texts read back as code
    Assert.Equal("[\"x is 3\", \"\\{} and 6\"]", Text(""""
      { 3 -> x
      """
        x is {x}
        \{} and {x * 2}
        """ }
      """"));
  }

  [Fact]
  public void AWindowsFile_GivesTheSameText()
  {
    Assert.Equal("[\"a\", \"b\"]", Text("\"\"\"\r\n  a\r\n  b\r\n  \"\"\""));
  }

  [Fact]
  public void AText_GoesOnIntoAFlow_AndIntoATest()
  {
    const string source = """"
      fn count(text: string): int { text >> std.strings.lines >> length }
      test "the sample" {
        """
          1abc2
          pqr3stu8vwx
          """ >> count >> assert_eq(2)
      }
      """
        x
        """ -> t
      t >> print
      """";

    var (output, errors) = Run(source);
    var tests = Pipeline.Test(source);

    Assert.Empty(errors);
    Assert.Equal("x\n", output);
    Assert.True(Assert.Single(tests.Tests).Passed);
  }

  [Theory]
  [InlineData("\"\"\"abc\n  x\n  \"\"\" >> print", "a \"\"\" text starts on the line after the \"\"\"", "abc")]
  [InlineData("\"\"\"\n  a\nb\n  \"\"\" >> print", "this line is indented less than the closing \"\"\"", "b")]
  [InlineData("\"\"\"\n  a\n1 >> print", "this \"\"\" text has no closing \"\"\" on a line of its own", null)]
  [InlineData("\"\"\"\n  \\q\n  \"\"\" >> print", "unknown escape sequence '\\q'", "\\q")]
  public void AMisshapenText_IsAnError(string source, string message, string? covered)
  {
    var error = Assert.Single(Pipeline.Parse(source).Diagnostics);

    Assert.Equal(message, error.Message);
    if (covered is not null)
    {
      Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    }
  }

  [Fact]
  public void TheTokensAfterAText_AreOnTheirLines()
  {
    var tokens = Pipeline.Parse("\"\"\"\n  a\n  \"\"\" -> t\nt >> print").Tokens;

    var arrow = tokens.Single(t => t.Kind == Fors.Lexing.TokenKind.Arrow);
    Assert.Equal((3, 7), (arrow.Span.Start.Line, arrow.Span.Start.Column));
  }

  // The formatter writes a text as it stands, and only the spaces around it
  // and its first line's indentation change.
  [Theory]
  [InlineData(
    "fn f(): int {\n      \"\"\"\n    a {1+1}\n     b\n    \"\"\"   >>   print\n  2\n}\n",
    "fn f(): int {\n  \"\"\"\n    a {1 + 1}\n     b\n    \"\"\" >> print\n  2\n}\n")]
  [InlineData(
    "\"\"\"\n  a\n\n\n  b\n  \"\"\" -> t # the text\nt >> print\n",
    "\"\"\"\n  a\n\n\n  b\n  \"\"\" -> t  # the text\nt >> print\n")]
  public void TheFormatter_KeepsATextAsItIs(string source, string expected)
  {
    var formatted = Pipeline.Format(source);

    Assert.Empty(formatted.Diagnostics);
    Assert.Equal(expected, formatted.Text);
  }
}

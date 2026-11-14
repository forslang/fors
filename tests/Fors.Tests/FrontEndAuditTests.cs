using Fors.Lexing;

namespace Fors.Tests;

// The lexer, parser and formatter findings of the audit of 2026-11-13.
public class FrontEndAuditTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  private static string Error(string source) => Assert.Single(Run(source).Errors).Message;

  [Fact]
  public void AFanOutWithOneStage_IsAnError()
  {
    Assert.Equal("a fan-out has two stages or more; '>> (f)' is just '>> f'",
      Error("fn inc(n: int): int { n + 1 }\n5 >> (inc,) >> print"));
  }

  [Fact]
  public void PubOnABindInABlock_IsAnError()
  {
    Assert.Equal("'pub' only goes on a module's top-level names", Error("fn f(): int {\n  1 -> pub x\n  x\n}\nf() >> print"));
  }

  [Fact]
  public void AJumpAsAFallback_CanEndAnInterpolation()
  {
    var (output, errors) = Run("""
      fn f(xs: [int]): string {
        "first: {xs >> get(0) ?? return "none"}"
      }
      fn g(xs: [int]): string? {
        "first: {xs >> get(0) ?? return}"
      }
      [] >> f >> print
      [3] >> f >> print
      [] >> g >> print
      """);

    Assert.Empty(errors);
    Assert.Equal("none\nfirst: 3\nnone\n", output);
  }

  [Fact]
  public void TheSmallestInt_CanBeWritten()
  {
    var (output, errors) = Run("""
      -9223372036854775808 >> print
      (-9223372036854775808 == -9223372036854775807 - 1) >> print
      -9223372036854775808 >> match { -9223372036854775808 { "min" } _ { "other" } } >> print
      """);

    Assert.Empty(errors);
    Assert.Equal("-9223372036854775808\ntrue\nmin\n", output);
  }

  [Theory]
  [InlineData("9223372036854775808 >> print")]
  [InlineData("5 >> match { 9223372036854775808 { 1 } _ { 2 } } >> print")]
  public void OnePastTheLargestInt_WithoutAMinus_IsTooLarge(string source)
  {
    Assert.Equal("number too large, max is 9223372036854775807", Error(source));
  }

  [Theory]
  [InlineData("👋 >> print", "unexpected character '👋'")]
  [InlineData("\"\\👋\" >> print", "unknown escape sequence '\\👋'")]
  public void ACharacterOutsideTheBmp_IsReportedWhole(string source, string message)
  {
    Assert.Equal(message, Error(source));
  }

  [Fact]
  public void DoubleQuestionInAType_IsAnOptional()
  {
    var (output, errors) = Run("fn f(x: int??): int { x ?? 0 }\nf(1) >> print\nf(none) >> print");

    Assert.Empty(errors);
    Assert.Equal("1\n0\n", output);
  }

  [Theory]
  [InlineData("\"a {\n1 >> print")]
  [InlineData("\"a {\"b\n1 >> print")]
  public void AnUnterminatedInterpolation_IsOneError(string source)
  {
    Assert.Equal("unterminated string", Error(source));
  }

  [Fact]
  public void ATupleItem_OnTheLineAfterTheDot_IsAnItem()
  {
    var (output, errors) = Run("((1, 2), 3) -> t\nt.\n0.1 >> print");

    Assert.Empty(errors);
    Assert.Equal("2\n", output);
  }

  // Each is formatted, and the formatter's own check (the same tokens
  // before and after) passes.
  [Theory]
  [InlineData("1 . 5 >> print\n", "1 .5 >> print\n")]
  [InlineData("fn f(x: int?): int? {\n  x? ? -> y\n  none\n}\n", "fn f(x: int?): int? {\n  x? ? -> y\n  none\n}\n")]
  [InlineData("use std.strings.trim\nuse std.lists\n  -> l\n", "use std.strings.trim\nuse std.lists\n  -> l\n")]
  [InlineData("(1\n- 2) >> print\n", "(1\n  - 2) >> print\n")]
  [InlineData("[1,\n-2] >> print\n", "[1,\n  -2] >> print\n")]
  public void TheFormatter_KeepsWhatTheTokensMean(string source, string expected)
  {
    var formatted = Pipeline.Format(source);

    Assert.Empty(formatted.Diagnostics);
    Assert.Equal(expected, formatted.Text);
  }

  [Fact]
  public void TheLexer_ReadsTheTupleItemAfterADotOnTheLineBefore()
  {
    var lexed = new Lexer("t.\n0.1", new DiagnosticBag()).Tokenize();

    Assert.Equal(
      [TokenKind.Identifier, TokenKind.Dot, TokenKind.Newline, TokenKind.Int, TokenKind.Dot, TokenKind.Int, TokenKind.EOF],
      lexed.Tokens.Select(t => t.Kind));
  }
}

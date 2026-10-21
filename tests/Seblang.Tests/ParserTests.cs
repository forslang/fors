using Seblang.Lexing;
using Seblang.Parsing;
using Seblang.Syntax;

namespace Seblang.Tests;

// Parser.Parse() currently reads a single expression. These tests compare
// the printed S-expression, since record equality doesn't compare lists.
public class ParserTests
{
  private static string Parse(string source) =>
    Printer.Print(new Parser(Terminators.Insert(new Lexer(source, new DiagnosticBag()).Tokenize())).Parse());

  private static ParseException ParseError(string source) =>
    Assert.Throws<ParseException>(() => Parse(source));

  [Theory]
  [InlineData("9", "9")]
  [InlineData("\"Fizz\"", "\"Fizz\"")]
  [InlineData("true", "true")]
  [InlineData("false", "false")]
  [InlineData("fizz_buzz", "fizz_buzz")]
  public void Primary_LiteralsAndNames(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("1 + 2 * 3", "(+ 1 (* 2 3))")]
  [InlineData("1 * 2 + 3", "(+ (* 1 2) 3)")]
  [InlineData("10 % 3 * 2 ++ x", "(++ (* (% 10 3) 2) x)")]
  [InlineData("\"a\" ++ \"b\"", "(++ \"a\" \"b\")")]
  [InlineData("a / b - c", "(- (/ a b) c)")]
  public void Arithmetic_MultiplicativeBindsTighterThanAdditive(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("1 - 2 - 3", "(- (- 1 2) 3)")]
  [InlineData("8 / 4 / 2", "(/ (/ 8 4) 2)")]
  [InlineData("a ++ b ++ c", "(++ (++ a b) c)")]
  [InlineData("a && b && c", "(&& (&& a b) c)")]
  [InlineData("a || b || c", "(|| (|| a b) c)")]
  public void BinaryOperators_AreLeftAssociative(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("-2 * 3", "(* (- 2) 3)")]
  [InlineData("2 * -3", "(* 2 (- 3))")]
  [InlineData("!!x", "(! (! x))")]
  [InlineData("- -x", "(- (- x))")]
  [InlineData("-(1 + 2)", "(- (paren (+ 1 2)))")]
  [InlineData("!a || b", "(|| (! a) b)")]
  public void Unary_BindsTighterThanBinary(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("(1 + 2) * 3", "(* (paren (+ 1 2)) 3)")]
  [InlineData("((x))", "(paren (paren x))")]
  [InlineData("(a || b) && c", "(&& (paren (|| a b)) c)")]
  public void Parentheses_GroupAndAreKeptAsANode(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("1..n", "(.. 1 n)")]
  [InlineData("1..=n", "(..= 1 n)")]
  [InlineData("-1..=n", "(..= (- 1) n)")]
  [InlineData("0..n - 1", "(.. 0 (- n 1))")]
  public void Range_BindsLooserThanArithmetic(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("a == b", "(== a b)")]
  [InlineData("a != b", "(!= a b)")]
  [InlineData("a < b", "(< a b)")]
  [InlineData("a > b", "(> a b)")]
  [InlineData("a <= b", "(<= a b)")]
  [InlineData("a >= b", "(>= a b)")]
  [InlineData("a + 1 < b * 2", "(< (+ a 1) (* b 2))")]
  [InlineData("x >= 1..2", "(>= x (.. 1 2))")]
  public void Comparison_BindsLooserThanRangeAndArithmetic(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("a || b && c", "(|| a (&& b c))")]
  [InlineData("a && b || c", "(|| (&& a b) c)")]
  [InlineData("a == b && c != d", "(&& (== a b) (!= c d))")]
  [InlineData("i % 3 == 0 && i % 5 == 0", "(&& (== (% i 3) 0) (== (% i 5) 0))")]
  public void Logical_AndBindsTighterThanOr(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("9\n")]
  [InlineData("9")]
  [InlineData("9 # comment\n\n")]
  public void TrailingTerminator_IsAccepted(string source)
  {
    Assert.Equal("9", Parse(source));
  }

  [Fact]
  public void ExpressionCanContinueOnTheNextLine_AfterAnOperator()
  {
    Assert.Equal("(+ 1 2)", Parse("1 +\n2"));
  }

  [Theory]
  [InlineData("a < b < c", 1, 7)]
  [InlineData("1..2..3", 1, 5)]
  [InlineData("1 + 2 3", 1, 7)]
  [InlineData("a\nb", 2, 1)]
  public void LeftoverTokens_AreReportedWhereTheyStart(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.StartsWith("unexpected", error.Message);
  }

  [Theory]
  [InlineData("", 1, 1)]
  [InlineData("1 +", 1, 4)]
  [InlineData("1 +\n", 2, 1)]
  [InlineData("* 2", 1, 1)]
  [InlineData("1 + )", 1, 5)]
  [InlineData("-", 1, 2)]
  public void MissingOperand_IsAnError(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("expected an expression", error.Message);
  }

  [Fact]
  public void UnclosedParenthesis_IsAnError()
  {
    var error = ParseError("(1 + 2");

    Assert.Equal((1, 7), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("')'", error.Message);
  }
}

using Seblang.Lexing;
using Seblang.Parsing;
using Seblang.Syntax;

namespace Seblang.Tests;

// Parser.Parse() currently reads a single expression. These tests compare
// the printed S-expression, since record equality doesn't compare lists.
public class ParserTests
{
  // Parses source that must be free of errors.
  private static string Parse(string source)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return tree;
  }

  // Lexer and parser share one bag, as in the CLI.
  private static (string Tree, Diagnostic[] Diagnostics) ParseWithDiagnostics(string source)
  {
    var diagnostics = new DiagnosticBag();
    var tokens = Terminators.Insert(new Lexer(source, diagnostics).Tokenize().Tokens);
    var tree = Printer.Print(new Parser(tokens, diagnostics).Parse());
    return (tree, [.. diagnostics]);
  }

  // Parses source that must produce exactly one error.
  private static Diagnostic ParseError(string source) =>
    Assert.Single(ParseWithDiagnostics(source).Diagnostics);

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
  [InlineData("f()", "(call f)")]
  [InlineData("f(x)", "(call f x)")]
  [InlineData("f(1, 2)", "(call f 1 2)")]
  [InlineData("f(1, 2,)", "(call f 1 2)")]
  [InlineData("f(1 + 2, g(x))", "(call f (+ 1 2) (call g x))")]
  [InlineData("f(1)(2)", "(call (call f 1) 2)")]
  [InlineData("f()()()", "(call (call (call f)))")]
  [InlineData("(f)(x)", "(call (paren f) x)")]
  public void Call_ParsesCalleeAndArguments(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("-f(x)", "(- (call f x))")]
  [InlineData("!f()", "(! (call f))")]
  [InlineData("f(x) * 2", "(* (call f x) 2)")]
  [InlineData("a + f(b)..g(c)", "(.. (+ a (call f b)) (call g c))")]
  [InlineData("f(a) == g(b)", "(== (call f a) (call g b))")]
  public void Call_BindsTighterThanUnaryAndBinaryOperators(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("f(\n  1,\n  2,\n)", "(call f 1 2)")]
  [InlineData("f(\n  1,\n  2\n)", "(call f 1 2)")]
  [InlineData("print(\n  \"Hello, \" ++\n  \"world!\"\n)", "(call print (++ \"Hello, \" \"world!\"))")]
  [InlineData("print(\n  \"Hello, \"\n  ++ \"world!\"\n)", "(call print (++ \"Hello, \" \"world!\"))")]
  [InlineData("(1\n+ 2)", "(paren (+ 1 2))")]
  public void MultiLineExpressionInsideParentheses_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("f(1 2)", 1, 5, "')'")]
  [InlineData("f(1", 1, 4, "')'")]
  [InlineData("f(,)", 1, 3, "expected an expression")]
  [InlineData("f(1,", 1, 5, "expected an expression")]
  [InlineData("f(1, , 2)", 1, 6, "expected an expression")]
  public void BrokenArgumentList_IsReportedOnce(string source, int line, int column, string expectedInMessage)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
  }

  [Theory]
  [InlineData("f(1 2)", "(call f 1)")]
  [InlineData("f(1", "(call f 1)")]
  [InlineData("f(,)", "(call f (error))")]
  [InlineData("f(1,", "(call f 1 (error))")]
  [InlineData("f(1, , 2)", "(call f 1 (error) 2)")]
  public void BrokenArgumentList_StillBuildsTheCall(string source, string expected)
  {
    Assert.Equal(expected, ParseWithDiagnostics(source).Tree);
  }

  [Theory]
  [InlineData("a >> f", "(call f a)")]
  [InlineData("a >> f()", "(call f a)")]
  [InlineData("a >> f(b, c)", "(call f a b c)")]
  [InlineData("a >> f >> g(1)", "(call g (call f a) 1)")]
  [InlineData("f(a >> g)", "(call f (call g a))")]
  [InlineData("(a >> f) + 1", "(+ (paren (call f a)) 1)")]
  public void Pipe_IsRewrittenIntoAnOrdinaryCall(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // The piped value goes into the outermost call after >>, as in Elixir.
  [Fact]
  public void Pipe_IntoAChainedCall_FillsTheOutermostCall()
  {
    Assert.Equal("(call (call f 1) a 2)", Parse("a >> f(1)(2)"));
  }

  [Theory]
  [InlineData("1..=10 >> sum", "(call sum (..= 1 10))")]
  [InlineData("a + 1 >> f", "(call f (+ a 1))")]
  [InlineData("-a >> f", "(call f (- a))")]
  [InlineData("out >> length == 0", "(== (call length out) 0)")]
  [InlineData("a >> f && b >> g", "(&& (call f a) (call g b))")]
  [InlineData("(x == y) >> print", "(call print (paren (== x y)))")]
  public void Pipe_BindsBetweenRangeAndComparison(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("a\n  >> f\n  >> g")]
  [InlineData("a\n  # comment\n\n  >> f\n  >> g")]
  public void MultiLinePipe_Parses(string source)
  {
    Assert.Equal("(call g (call f a))", Parse(source));
  }

  [Theory]
  [InlineData("a >> 5", 1, 6)]
  [InlineData("a >> \"s\"", 1, 6)]
  [InlineData("a >> (f)", 1, 6)]
  [InlineData("a >> f >> 1", 1, 11)]
  public void PipeIntoSomethingElse_IsReported(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("after '>>'", error.Message);
  }

  [Theory]
  [InlineData("a >> 5", "(error)")]
  [InlineData("a >> 5 >> f", "(call f (error))")]
  [InlineData("a >> f >> 1", "(error)")]
  [InlineData("a >>", "(error)")]
  public void BrokenPipe_BecomesAnErrorNodeAndTheChainContinues(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void PipeWithNothingAfterIt_IsReportedOnlyAsAMissingExpression()
  {
    Assert.Contains("expected an expression", ParseError("a >>").Message);
  }

  // + binds tighter than >>, so this would mean a >> (f + 1), which isn't a
  // call; the + is left over.
  [Fact]
  public void PipeIntoAnOperatorExpression_LeavesTheOperatorOver()
  {
    var error = ParseError("x >> f + 1");

    Assert.Equal((1, 8), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.StartsWith("unexpected '+'", error.Message);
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

  [Theory]
  [InlineData("", "(error)")]
  [InlineData("1 +", "(+ 1 (error))")]
  [InlineData("* 2", "(* (error) 2)")]
  [InlineData("-", "(- (error))")]
  [InlineData("1 + )", "(+ 1 (error))")]
  public void MissingOperand_BecomesAnErrorNodeAndTheTreeStaysComplete(string source, string expected)
  {
    Assert.Equal(expected, ParseWithDiagnostics(source).Tree);
  }

  [Theory]
  [InlineData("(1 + 2")]
  [InlineData("(1 + 2 3")]
  public void UnclosedParenthesis_IsTreatedAsIfItWereClosed(string source)
  {
    Assert.Equal("(paren (+ 1 2))", ParseWithDiagnostics(source).Tree);
  }

  [Theory]
  [InlineData("1 + * ) 2")]
  [InlineData("(1 + ) )")]
  [InlineData("* / %")]
  public void AfterTheFirstError_FollowOnErrorsAreNotReported(string source)
  {
    Assert.Single(ParseWithDiagnostics(source).Diagnostics);
  }

  // The lexer already reported the bad character, so the parser stays quiet
  // wherever it meets the Error token.
  [Theory]
  [InlineData("1 + @", "(+ 1 (error))")]
  [InlineData("1 @", "1")]
  [InlineData("(1 @", "(paren 1)")]
  public void ErrorToken_IsReportedOnlyByTheLexer(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Contains("'@'", error.Message);
    Assert.Equal(expected, tree);
  }
}

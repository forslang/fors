using Fors.Syntax;

namespace Fors.Tests;

// These tests compare the printed S-expression, since record equality
// doesn't compare lists. A program prints one statement per line, so a
// single expression statement prints as just its expression.
public class ParserTests
{
  // Parses source that must be free of errors.
  private static string Parse(string source)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return tree;
  }

  // Runs the same pipeline as the CLI; diagnostics come sorted by position.
  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) ParseWithDiagnostics(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

  // Parses source that must produce exactly one error.
  private static Diagnostic ParseError(string source) =>
    Assert.Single(ParseWithDiagnostics(source).Diagnostics);

  [Theory]
  [InlineData("9", "9")]
  [InlineData("\"Fizz\"", "\"Fizz\"")]
  [InlineData("true", "true")]
  [InlineData("false", "false")]
  [InlineData("none", "none")]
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

  // a.b is a postfix operator next to calls, binding as tightly and chaining
  // from the left, so module members and later struct fields share it.
  [Theory]
  [InlineData("a.b", "(. a b)")]
  [InlineData("a.b.c", "(. (. a b) c)")]
  [InlineData("strings.split(\",\")", "(call (. strings split) \",\")")]
  [InlineData("f(1).x", "(. (call f 1) x)")]
  [InlineData("m.f(1)(2)", "(call (call (. m f) 1) 2)")]
  [InlineData("a.b(c).d(e)", "(call (. (call (. a b) c) d) e)")]
  [InlineData("(a).b", "(. (paren a) b)")]
  [InlineData("[1].x", "(. (list 1) x)")]
  [InlineData("5.x", "(. 5 x)")]
  public void Field_ParsesTargetAndName(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("-a.b", "(- (. a b))")]
  [InlineData("!a.b", "(! (. a b))")]
  [InlineData("a.b * c.d", "(* (. a b) (. c d))")]
  [InlineData("a.b..c.d", "(.. (. a b) (. c d))")]
  [InlineData("a.b == c", "(== (. a b) c)")]
  public void Field_BindsTighterThanUnaryAndBinaryOperators(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Fact]
  public void Field_InsideParentheses_MaySpanLines()
  {
    Assert.Equal("(paren (. strings split))", Parse("(strings\n.split)"));
  }

  // A dot can't end a statement, so the Terminator pass drops the newline
  // after one and the name may follow on the next line, as after a binary
  // operator.
  [Theory]
  [InlineData("strings.\nsplit", "(. strings split)")]
  [InlineData("x >> strings.\n  lines", "(call (. strings lines) x)")]
  public void DotAtTheEndOfALine_ContinuesOnTheNext(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // Outside brackets the newline after a name ends the statement, so a dot
  // can't start the next line.
  [Fact]
  public void DotAtTheStartOfALine_DoesNotContinueTheStatementAbove()
  {
    var (_, diagnostics) = ParseWithDiagnostics("strings\n.split");

    var error = Assert.Single(diagnostics);
    Assert.Equal((2, 1), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Theory]
  [InlineData("strings.", "(. strings <missing>)", 1, 9)]
  [InlineData("strings.\"a\"", "(. strings <missing>)", 1, 9)]
  [InlineData("strings.then", "(. strings <missing>)", 1, 9)]
  [InlineData("a.(b)", "(call (. a <missing>) b)", 1, 3)]
  public void FieldWithoutAName_IsReportedOnceAndStillBuildsTheNode(
    string source, string expected, int line, int column)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("expected an identifier after '.'", error.Message);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal(expected, tree);
  }

  // A field is a valid pipe target, with or without arguments, so
  // x >> strings.lines reads like x >> lines.
  [Theory]
  [InlineData("x >> strings.lines", "(call (. strings lines) x)")]
  [InlineData("x >> strings.split(\",\")", "(call (. strings split) x \",\")")]
  [InlineData("x >> a.b.c", "(call (. (. a b) c) x)")]
  [InlineData("x >> strings.trim >> strings.split(\",\")", "(call (. strings split) (call (. strings trim) x) \",\")")]
  [InlineData("x\n  >> strings.trim\n  >> strings.lines", "(call (. strings lines) (call (. strings trim) x))")]
  [InlineData("x >> f(1).g", "(call (. (call f 1) g) x)")]
  public void Pipe_IntoAField_IsRewrittenIntoACall(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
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
  // call; the + is left over at the end of the statement.
  [Fact]
  public void PipeIntoAnOperatorExpression_LeavesTheOperatorOver()
  {
    var error = ParseError("x >> f + 1");

    Assert.Equal((1, 8), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("end of line", error.Message);
  }

  [Theory]
  [InlineData("a < b < c", 1, 7)]
  [InlineData("1..2..3", 1, 5)]
  [InlineData("1 + 2 3", 1, 7)]
  [InlineData("a )", 1, 3)]
  public void LeftoverTokensOnALine_AreReportedWhereTheyStart(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("end of line", error.Message);
  }

  [Theory]
  [InlineData("1 +", 1, 4)]
  [InlineData("1 +\n", 1, 4)]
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

  // When the token found is on a later line, something missing is reported
  // right after the last real token rather than where the parser gave up,
  // which may be many lines further down.
  [Theory]
  [InlineData("[] >>\n", 1, 6, "expected an expression")]
  [InlineData("1 +\n\n\n", 1, 4, "expected an expression")]
  [InlineData("1 +\n# a comment\n\n", 1, 4, "expected an expression")]
  [InlineData("(1 +\n)", 1, 5, "expected an expression")]
  [InlineData("fn f(a:\n", 1, 8, "expected a type")]
  [InlineData("fn f(a: int\n", 1, 12, "')'")]
  [InlineData("[1, 2\n\n", 1, 6, "']'")]
  public void MissingOnALaterLine_IsReportedAfterTheLastToken(string source, int line, int column,
    string expectedInMessage)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.True(error.Span.Start == error.Span.End, "the span should be empty");
    Assert.Contains(expectedInMessage, error.Message);
  }

  // On the same line, the token found is still the one underlined.
  [Theory]
  [InlineData("1 + )", 1, 5, ")", "expected an expression")]
  [InlineData("fn f(a: ) {}", 1, 9, ")", "expected a type")]
  [InlineData("[1 2]", 1, 4, "2", "']'")]
  public void MissingOnTheSameLine_UnderlinesTheTokenFound(string source, int line, int column, string found,
    string expectedInMessage)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal(found, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Contains(expectedInMessage, error.Message);
  }

  [Theory]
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

  [Theory]
  [InlineData("")]
  [InlineData("\n\n")]
  [InlineData("# only a comment\n")]
  public void EmptyProgram_HasNoStatementsAndNoErrors(string source)
  {
    Assert.Equal("", Parse(source));
  }

  [Theory]
  [InlineData("a\nb", "a\nb")]
  [InlineData("\n\na\n\n\nb\n\n", "a\nb")]
  [InlineData("f(x)\n1 + 2", "(call f x)\n(+ 1 2)")]
  public void Program_HasOneStatementPerLine(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("1 -> x", "(-> 1 x)")]
  [InlineData("0 -> mut count", "(-> 0 mut count)")]
  [InlineData("count + 1 => count", "(=> (+ count 1) count)")]
  [InlineData("a >> f -> b", "(-> (call f a) b)")]
  [InlineData("a\n  >> f\n  -> b", "(-> (call f a) b)")]
  [InlineData("x\n  => y", "(=> x y)")]
  public void BindAndAssign_PutTheNameAtTheEndOfTheFlow(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("1 ->", 1, 5, "'->'")]
  [InlineData("1 -> 2", 1, 6, "'->'")]
  [InlineData("1 -> mut", 1, 9, "'->'")]
  [InlineData("1 =>", 1, 5, "'=>'")]
  [InlineData("1 -> none", 1, 6, "'->'")]
  [InlineData("1 => none", 1, 6, "'=>'")]
  public void BindOrAssignWithoutAName_IsReported(string source, int line, int column, string expectedInMessage)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
  }

  // After an error, the parser skips to the end of the line and reports
  // errors again from the next statement on.
  [Fact]
  public void ErrorsOnSeparateLines_AreEachReported()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("a b\nc\nd e");

    Assert.Equal([(1, 3), (3, 3)], diagnostics.Select(d => (d.Span.Start.Line, d.Span.Start.Column)));
    Assert.Equal("a\nc\nd", tree);
  }

  // A statement can end cleanly despite an error inside it; the next line
  // must not be skipped.
  [Theory]
  [InlineData("f(,)\ny", "(call f (error))\ny")]
  [InlineData("1 +\n\n)\ny", "(+ 1 (error))\ny")]
  [InlineData("@\ny", "(error)\ny")]
  [InlineData("@ x\ny", "(error)\ny")]
  [InlineData("}\ny", "(error)\ny")]
  [InlineData("a ) )\ny", "a\ny")]
  public void AfterABrokenStatement_TheNextLineIsStillParsed(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void AfterABrokenStatement_ErrorsOnTheNextLineAreReported()
  {
    var (_, diagnostics) = ParseWithDiagnostics("f(,)\ng(,)");

    Assert.Equal([1, 2], diagnostics.Select(d => d.Span.Start.Line));
  }

  [Theory]
  [InlineData("{}", "(block)")]
  [InlineData("{ 1 }", "(block 1)")]
  [InlineData("{ a -> b }", "(block (-> a b))")]
  [InlineData("{\n  a\n  b\n}", "(block a b)")]
  [InlineData("{\n\n  a\n\n}", "(block a)")]
  [InlineData("{\n  a -> b\n  b >> f\n}", "(block (-> a b) (call f b))")]
  [InlineData("{ { 1 } }", "(block (block 1))")]
  public void Block_HoldsItsStatements(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // A bare block is an expression, so it can be used wherever a value can.
  [Theory]
  [InlineData("{ 1 + 2 } -> x", "(-> (block (+ 1 2)) x)")]
  [InlineData("{ a } >> f", "(call f (block a))")]
  [InlineData("-{ 1 }", "(- (block 1))")]
  [InlineData("f({\n  1\n})", "(call f (block 1))")]
  [InlineData("{ 1 }\nx", "(block 1)\nx")]
  public void Block_IsAnExpression(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("{ 1", 1, 4)]
  [InlineData("{\n  1\n", 3, 1)]
  public void UnclosedBlock_IsReported(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("'}'", error.Message);
  }

  // A ) or ] inside a block belongs to something outside it, so it ends the
  // block: the missing } is reported there, once, and the outer construct
  // still gets its closing bracket.
  [Theory]
  [InlineData("f({ 1)", 1, 6, "(call f (block 1))")]
  [InlineData("(1 + { 2)", 1, 9, "(paren (+ 1 (block 2)))")]
  [InlineData("f({\n  1\n)", 3, 1, "(call f (block 1))")]
  [InlineData("[{ 1 ]", 1, 6, "(list (block 1))")]
  [InlineData("[1, { 2 ]", 1, 9, "(list 1 (block 2))")]
  [InlineData("[\"a\": { 1 ]", 1, 11, "(map (\"a\" (block 1)))")]
  public void UnclosedBlockInsideBrackets_IsReportedOnceAtTheClosingBracket(string source, int line, int column,
    string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("'}'", error.Message);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void EmptyUnclosedBlockInsideACall_IsReportedOnce()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("f({)");

    Assert.Contains("'}'", Assert.Single(diagnostics).Message);
    Assert.Equal("(call f (block))", tree);
  }

  // With no ( open around the block, a ) inside it is just a stray token on
  // the line: it is skipped and the block still ends at its own }.
  [Theory]
  [InlineData("{ a ) }\nb", "(block a)\nb")]
  [InlineData("{\n  a )\n  c\n}", "(block a c)")]
  public void StrayParenthesisInsideABlock_DoesNotEndTheBlock(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Contains("end of line", Assert.Single(diagnostics).Message);
    Assert.Equal(expected, tree);
  }

  // a and the block can't stand side by side, so the { is left over; the
  // nested block is skipped as a whole and c still lands in the outer block.
  [Fact]
  public void ExpressionFollowedByABlock_IsReportedAndTheBlockSkipped()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("{\n  a {\n    b\n  }\n  c\n}");

    var error = Assert.Single(diagnostics);
    Assert.Equal((2, 5), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal("(block a c)", tree);
  }

  [Theory]
  [InlineData("{ 1", "(block 1)")]
  [InlineData("{\n  1\n", "(block 1)")]
  [InlineData("{ a b }", "(block a)")]
  [InlineData("{ a } }", "(block a)")]
  [InlineData("{\n  f(,)\n  y\n}", "(block (call f (error)) y)")]
  public void BrokenBlock_IsReportedOnceAndStillBuilt(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void ErrorsOnSeparateLinesInsideABlock_AreEachReported()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("{\n  a b\n  c d\n}");

    Assert.Equal([2, 3], diagnostics.Select(d => d.Span.Start.Line));
    Assert.Equal("(block a c)", tree);
  }

  // The printed form is positional: (if condition then else), and an
  // else-condition chain is a nested if in the else position.
  [Theory]
  [InlineData("if a { 1 }", "(if a (block 1))")]
  [InlineData("if a {}", "(if a (block))")]
  [InlineData("if a { 1 } else { 2 }", "(if a (block 1) (block 2))")]
  [InlineData("if a { 1 } else b { 2 }", "(if a (block 1) (if b (block 2)))")]
  [InlineData("if a { 1 } else b { 2 } else { 3 }", "(if a (block 1) (if b (block 2) (block 3)))")]
  [InlineData("if a { 1 } else b { 2 } else c { 3 } else { 4 }",
    "(if a (block 1) (if b (block 2) (if c (block 3) (block 4))))")]
  [InlineData("if a < b && c { x }", "(if (&& (< a b) c) (block x))")]
  [InlineData("if x >> isEmpty { 1 }", "(if (call isEmpty x) (block 1))")]
  [InlineData("if ({ a }) { b }", "(if (paren (block a)) (block b))")]
  public void If_ParsesConditionAndBranches(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("if a {\n  1\n} else {\n  2\n}", "(if a (block 1) (block 2))")]
  [InlineData("if a {\n  1\n}\nelse b {\n  2\n}\nelse {\n  3\n}", "(if a (block 1) (if b (block 2) (block 3)))")]
  [InlineData("if a { 1 }\nb", "(if a (block 1))\nb")]
  public void MultiLineIf_ElseMayStartALine(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("if a { 1 } else { 2 } -> x", "(-> (if a (block 1) (block 2)) x)")]
  [InlineData("if a { 1 } else { 2 } >> print", "(call print (if a (block 1) (block 2)))")]
  [InlineData("f(if a { 1 } else { 2 })", "(call f (if a (block 1) (block 2)))")]
  [InlineData("{\n  if a {\n    b\n  } else {\n    c\n  } -> a\n  a\n}", "(block (-> (if a (block b) (block c)) a) a)")]
  public void If_IsAnExpression(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // -> ends the statement, so a bind can't sit between a branch and else.
  [Fact]
  public void BindBeforeElse_LeavesTheElseOver()
  {
    var error = ParseError("if a { b } -> x else { c }");

    Assert.Equal((1, 17), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("end of line", error.Message);
  }

  // else if is not a synonym: it is reported with a hint, and the chain is
  // still built as if the if weren't there.
  [Theory]
  [InlineData("if a { 1 } else if b { 2 }", "(if a (block 1) (if b (block 2)))")]
  [InlineData("if a { 1 } else if b { 2 } else { 3 }", "(if a (block 1) (if b (block 2) (block 3)))")]
  public void ElseIf_IsReportedWithAHintAndTheChainStillBuilt(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((1, 17), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("else if", error.Message);
    Assert.Equal(expected, tree);
  }

  // Without its {, the if gets an empty block, and the next line is not
  // swallowed into it.
  [Theory]
  [InlineData("if a\n  1\n", 1, 5, "(if a (block))\n1")]
  [InlineData("if a\n{\n  1\n}", 1, 5, "(if a (block))\n(block 1)")]
  [InlineData("if a { 1 } else\n  2", 2, 4, "(if a (block 1) (if 2 (block)))")]
  public void IfWithoutItsBrace_IsReportedOnceAndTheNextLineKept(string source, int line, int column, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("'{'", error.Message);
    Assert.Equal(expected, tree);
  }

  [Theory]
  [InlineData("if", "(if (error) (block))")]
  [InlineData("if a { 1 } else", "(if a (block 1) (if (error) (block)))")]
  [InlineData("if a { 1", "(if a (block 1))")]
  [InlineData("if a {\n  f(,)\n  y\n}", "(if a (block (call f (error)) y))")]
  public void BrokenIf_IsReportedOnceAndStillBuilt(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  // A condition can't start with {, so the { is the body and the condition
  // is missing. A bare block as a condition needs parentheses.
  [Theory]
  [InlineData("if { 1 }", 1, 4, "'if'", "(if (error) (block 1))")]
  [InlineData("while { 1 }", 1, 7, "'while'", "(while (error) (block 1))")]
  public void MissingCondition_IsReportedAtTheBraceAndTheBodyKept(string source, int line, int column,
    string expectedInMessage, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void MissingCondition_ErrorUnderlinesTheBrace()
  {
    var error = ParseError("if { 1 }");

    Assert.Equal((3, 4), (error.Span.Start.Index, error.Span.End.Index));
  }

  // The else-if error is already reported, so the missing condition after
  // it is silent.
  [Fact]
  public void ElseIfWithoutACondition_ReportsOnlyTheElseIf()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("if a { 1 } else if { 2 }");

    Assert.Contains("else if", Assert.Single(diagnostics).Message);
    Assert.Equal("(if a (block 1) (if (error) (block 2)))", tree);
  }

  // for only exists after a pipe: the piped value is the collection, the
  // name after for is the loop variable.
  [Theory]
  [InlineData("1..=3 >> for i { i * 2 }", "(for i (..= 1 3) (block (* i 2)))")]
  [InlineData("xs >> for x {}", "(for x xs (block))")]
  [InlineData("f(a) >> for x { x }", "(for x (call f a) (block x))")]
  [InlineData("xs >> f >> for x { x }", "(for x (call f xs) (block x))")]
  [InlineData("xs >> for x { x } >> sum", "(call sum (for x xs (block x)))")]
  [InlineData("xs >> for x { x } >> for y { y }", "(for y (for x xs (block x)) (block y))")]
  [InlineData("xs >> for x { x } -> ys", "(-> (for x xs (block x)) ys)")]
  [InlineData("9 >> fizz_buzz >> for s { s >> print }", "(for s (call fizz_buzz 9) (block (call print s)))")]
  public void PipeIntoFor_ParsesCollectionVariableAndBody(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("xs\n  >> for x {\n    x\n  }", "(for x xs (block x))")]
  [InlineData("1..=n >> for i {\n  i -> j\n  j\n}", "(for i (..= 1 n) (block (-> i j) j))")]
  public void MultiLineFor_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("xs >> for { 1 }", 1, 11)]
  [InlineData("xs >> for 5 { 1 }", 1, 11)]
  public void ForWithoutALoopVariable_IsReportedOnce(string source, int line, int column)
  {
    var error = ParseError(source);

    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("'for'", error.Message);
  }

  [Theory]
  [InlineData("xs >> for { 1 }", "(for <missing> xs (block 1))")]
  [InlineData("1 ->", "(-> 1 <missing>)")]
  [InlineData("1 -> mut", "(-> 1 mut <missing>)")]
  [InlineData("1 =>", "(=> 1 <missing>)")]
  [InlineData("fn f(: int) {}", "(fn f ((<missing> int)) none (block))")]
  public void MissingName_StillBuildsTheNode(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void ForWithoutItsBrace_GetsAnEmptyBodyAndTheNextLineIsKept()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("xs >> for x\ny");

    Assert.Contains("'{'", Assert.Single(diagnostics).Message);
    Assert.Equal("(for x xs (block))\ny", tree);
  }

  [Theory]
  [InlineData("for i { i }\ny", "(error)\ny")]
  [InlineData("for", "(error)")]
  public void ForWithoutAPipe_IsReportedWithAHint(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((1, 1), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(">> for", error.Message);
    Assert.Equal(expected, tree);
  }

  [Theory]
  [InlineData("fn f() {}", "(fn f () none (block))")]
  [InlineData("fn f(): int { 1 }", "(fn f () int (block 1))")]
  [InlineData("fn add(a: int, b: int): int { a + b }", "(fn add ((a int) (b int)) int (block (+ a b)))")]
  [InlineData("fn f(a: int,) {}", "(fn f ((a int)) none (block))")]
  [InlineData("fn f(\n  a: int,\n  b: int\n): int {\n  a\n}", "(fn f ((a int) (b int)) int (block a))")]
  public void Function_ParsesNameParametersReturnTypeAndBody(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("int", "int")]
  [InlineData("none", "none")]
  [InlineData("[string]", "[string]")]
  [InlineData("[[int]]", "[[int]]")]
  [InlineData("[string: int]", "[string: int]")]
  [InlineData("[string: [int]]", "[string: [int]]")]
  [InlineData("[[string]: [int: bool]]", "[[string]: [int: bool]]")]
  public void Types_ParseAsNamesListsAndMaps(string type, string expected)
  {
    Assert.Equal($"(fn f ((x {expected})) {expected} (block))", Parse($"fn f(x: {type}): {type} {{}}"));
  }

  // Function types list their parameter types without names; without a
  // return type the function returns none.
  [Theory]
  [InlineData("fn()", "fn()")]
  [InlineData("fn(int)", "fn(int)")]
  [InlineData("fn(int): string", "fn(int): string")]
  [InlineData("fn(int, [string]): bool", "fn(int, [string]): bool")]
  [InlineData("fn(int,)", "fn(int)")]
  [InlineData("fn(fn(int): int): [string]", "fn(fn(int): int): [string]")]
  [InlineData("fn(int): fn(int): int", "fn(int): fn(int): int")]
  [InlineData("[string: fn(int): bool]", "[string: fn(int): bool]")]
  [InlineData("fn(\n  int,\n  string\n): bool", "fn(int, string): bool")]
  public void FunctionTypes_ParseAsWritten(string type, string expected)
  {
    Assert.Equal($"(fn f ((x {expected})) {expected} (block))", Parse($"fn f(x: {type}): {type} {{}}"));
  }

  // The inner function type takes the : as its return type, so this is a
  // list of functions, not a map keyed by functions (which can't be
  // compared anyway). An explicit return type gives the map.
  [Theory]
  [InlineData("[fn(int): int]", "(fn f ((x [fn(int): int])) none (block))")]
  [InlineData("[fn(int): none: int]", "(fn f ((x [fn(int): none: int])) none (block))")]
  public void ColonAfterAFunctionType_IsItsReturnType(string type, string expected)
  {
    Assert.Equal(expected, Parse($"fn f(x: {type}) {{}}"));
  }

  [Fact]
  public void FunctionTypeInAParameter_IsTheTypeOfAFunctionValue()
  {
    Assert.Equal(
      "(fn apply ((f fn(int): int) (x int)) int (block (call f x)))",
      Parse("fn apply(f: fn(int): int, x: int): int { x >> f }"));
  }

  // A program prints its functions first, then its statements, as the
  // interpreter will register every function before running anything.
  [Fact]
  public void Program_KeepsFunctionsApartFromStatements()
  {
    var source = "x\nfn f() {}\ny\nfn g() {}";

    Assert.Equal("(fn f () none (block))\n(fn g () none (block))\nx\ny", Parse(source));
  }

  [Theory]
  [InlineData("fn f(a) {}", "':'")]
  [InlineData("fn f(a:) {}", "expected a type")]
  [InlineData("fn f(a: 5) {}", "expected a type")]
  [InlineData("fn f(): {}", "expected a type")]
  [InlineData("fn f(a: [int) {}", "']'")]
  [InlineData("fn f(a: [int: ) {}", "expected a type")]
  [InlineData("fn f(: int) {}", "parameter name")]
  [InlineData("fn f {}", "'('")]
  [InlineData("fn f(g: fn int) {}", "'(' after 'fn'")]
  [InlineData("fn f(g: fn(int) {}", "')'")]
  [InlineData("fn f(g: fn(int):) {}", "expected a type")]
  [InlineData("fn f(g: fn(5)) {}", "expected a type")]
  public void BrokenFunctionHeader_IsReportedOnce(string source, string expectedInMessage)
  {
    Assert.Contains(expectedInMessage, ParseError(source).Message);
  }

  [Theory]
  [InlineData("fn f(a) {}", "(fn f ((a (error))) none (block))")]
  [InlineData("fn f(): {}", "(fn f () (error) (block))")]
  [InlineData("fn f(g: fn int) {}", "(fn f ((g fn(int))) none (block))")]
  [InlineData("fn f(g: fn(int):) {}", "(fn f ((g fn(int): (error))) none (block))")]
  [InlineData("fn f()\nx", "(fn f () none (block))\nx")]
  [InlineData("fn f() { a b }\nx", "(fn f () none (block a))\nx")]
  public void BrokenFunction_StillBuildsTheDeclaration(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  // Functions are only allowed at the top level. One inside a block is
  // reported, parsed anyway so its body doesn't cause more errors, and
  // dropped.
  [Theory]
  [InlineData("{\n  fn f() { x }\n  y\n}", "(block y)")]
  [InlineData("fn f() {\n  fn g() { a b }\n  y\n}", "(fn f () none (block y))")]
  public void FunctionInsideABlock_IsReportedOnceAndDropped(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Contains("top level", error.Message);
    Assert.Equal((2, 3), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal(expected, tree);
  }

  // use is a top-level declaration: a dotted path, then -> and an alias or,
  // right after a dot, a {…} list of names, each with an optional alias.
  // Which part of the path is the module is left to the compiler.
  [Theory]
  [InlineData("use strings", "(use strings)")]
  [InlineData("use strings.split", "(use strings.split)")]
  [InlineData("use parsing.lexer.tokenize", "(use parsing.lexer.tokenize)")]
  [InlineData("use strings.split -> cut", "(use strings.split -> cut)")]
  [InlineData("use lexer -> lex", "(use lexer -> lex)")]
  [InlineData("use strings.{trim}", "(use strings (trim))")]
  [InlineData("use strings.{trim, split}", "(use strings (trim split))")]
  [InlineData("use strings.{trim, split -> s}", "(use strings (trim (split -> s)))")]
  [InlineData("use strings.{trim -> t, split -> s,}", "(use strings ((trim -> t) (split -> s)))")]
  [InlineData("use strings.{}", "(use strings ())")]
  [InlineData("use std.strings.{trim}", "(use std.strings (trim))")]
  public void Use_ParsesPathAliasAndItems(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // Inside { newlines count, but only a name can end a line there, so the
  // one Terminator possible is before the } when the last item has no
  // trailing comma.
  [Theory]
  [InlineData("use strings.{\n  trim,\n  split\n}\nx", "(use strings (trim split))\nx")]
  [InlineData("use strings.{\n  trim,\n  split,\n}\nx", "(use strings (trim split))\nx")]
  [InlineData("use strings.{trim,\n  split -> s}\nx", "(use strings (trim (split -> s)))\nx")]
  [InlineData("use strings.\n  split", "(use strings.split)")]
  public void MultiLineUse_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // Uses print first, then functions, then statements, wherever they stand.
  [Fact]
  public void Uses_MayStandAnywhereAtTheTopLevel()
  {
    Assert.Equal(
      "(use a.b)\n(use c.d)\n(fn f () none (block))\nx\ny",
      Parse("use a.b\nx\nfn f() {}\nuse c.d\ny"));
  }

  [Theory]
  [InlineData("use", "(use <missing>)", "expected an identifier after 'use'", 1, 4)]
  [InlineData("use 5", "(use <missing>)", "expected an identifier after 'use'", 1, 5)]
  [InlineData("use strings.", "(use strings.<missing>)", "expected an identifier after '.'", 1, 13)]
  [InlineData("use strings.split ->", "(use strings.split -> <missing>)", "expected an identifier after '->'", 1, 21)]
  [InlineData("use strings.{trim", "(use strings (trim))", "expected '}'", 1, 18)]
  [InlineData("use strings.{, x}", "(use strings (<missing> x))", "expected a name in 'use'", 1, 14)]
  [InlineData("use strings.{trim ->}", "(use strings ((trim -> <missing>)))", "expected an identifier after '->'", 1, 21)]
  [InlineData("use strings.{trim\n  split}", "(use strings (trim))", "expected '}'", 2, 3)]
  [InlineData("use strings.{trim} -> x", "(use strings (trim))", "expected end of line", 1, 20)]
  [InlineData("use strings {trim}", "(use strings)", "expected end of line", 1, 13)]
  public void BrokenUse_IsReportedOnceAndStillBuildsTheDeclaration(
    string source, string expected, string message, int line, int column)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal(message, error.Message);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void BrokenUse_DoesNotSwallowTheNextLine()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("use strings.{trim} -> x\nuse maps.keys\ny");

    Assert.Single(diagnostics);
    Assert.Equal("(use strings (trim))\n(use maps.keys)\ny", tree);
  }

  // Like fn, use is only allowed at the top level: one inside a block is
  // reported once, parsed anyway so its mistakes stay silent, and dropped.
  [Theory]
  [InlineData("{\n  use strings.split\n  y\n}", "(block y)")]
  [InlineData("{\n  use strings.{trim, split -> s}\n  y\n}", "(block y)")]
  [InlineData("fn f() {\n  use strings.{trim, }\n  y\n}", "(fn f () none (block y))")]
  [InlineData("if a {\n  use strings.\n  y\n}", "(if a (block))")]
  public void UseInsideABlock_IsReportedOnceAndDropped(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("'use' can only be declared at the top level", error.Message);
    Assert.Equal((2, 3), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Equal(expected, tree);
  }

  // Skipping a broken line steps over a nested block as a whole, so its
  // newlines and its } don't end the outer statement or the outer block.
  [Fact]
  public void RecoveryAfterAnError_SkipsNestedBlocksAsAWhole()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("{\n  a ) {\n    b\n  }\n  c\n}\nd");

    Assert.Single(diagnostics);
    Assert.Equal("(block a c)\nd", tree);
  }

  [Theory]
  [InlineData("while a { 1 }", "(while a (block 1))")]
  [InlineData("while a {}", "(while a (block))")]
  [InlineData("while x < 10 { x + 1 => x }", "(while (< x 10) (block (=> (+ x 1) x)))")]
  [InlineData("while !done && x >> ok { step() }", "(while (&& (! done) (call ok x)) (block (call step)))")]
  [InlineData("while a {\n  1\n  2\n}", "(while a (block 1 2))")]
  [InlineData("while a { while b { 1 } }", "(while a (block (while b (block 1))))")]
  [InlineData("0 -> mut x\nwhile x < 3 { x + 1 => x }\nx", "(-> 0 mut x)\n(while (< x 3) (block (=> (+ x 1) x)))\nx")]
  public void While_ParsesConditionAndBody(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("{\n  while a { b }\n  c\n}", "(block (while a (block b)) c)")]
  [InlineData("fn f() {\n  while a { b }\n}", "(fn f () none (block (while a (block b))))")]
  [InlineData("1..=3 >> for i {\n  while a { b }\n}", "(for i (..= 1 3) (block (while a (block b))))")]
  public void While_CanBeUsedInsideBlocks(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // while is a statement: it has no value to bind or to use in an
  // expression.
  [Theory]
  [InlineData("while a {} -> x", 1, 12, "end of line", "(while a (block))")]
  [InlineData("while a {} >> f", 1, 12, "end of line", "(while a (block))")]
  [InlineData("1 + while a {}", 1, 5, "expected an expression", "(+ 1 (error))")]
  public void While_HasNoValue(string source, int line, int column, string expectedInMessage, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // Without its {, the while gets an empty body, and the next line is not
  // swallowed into it.
  [Theory]
  [InlineData("while a\n  1\n", "(while a (block))\n1")]
  [InlineData("while a\n{\n  1\n}", "(while a (block))\n(block 1)")]
  public void WhileWithoutItsBrace_IsReportedOnceAndTheNextLineKept(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((1, 8), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains("'{'", error.Message);
    Assert.Equal(expected, tree);
  }

  [Theory]
  [InlineData("while", "(while (error) (block))")]
  [InlineData("while a { 1", "(while a (block 1))")]
  [InlineData("while a {\n  f(,)\n  y\n}", "(while a (block (call f (error)) y))")]
  public void BrokenWhile_IsReportedOnceAndStillBuilt(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Single(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Theory]
  [InlineData("xs >> for x { continue }", "(for x xs (block (continue)))")]
  [InlineData("xs >> for x {\n  if x < 0 { continue }\n  x\n}", "(for x xs (block (if (< x 0) (block (continue))) x))")]
  [InlineData("while a { continue }", "(while a (block (continue)))")]
  [InlineData("continue\nx", "(continue)\nx")]
  public void Continue_IsAStatement(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // Whether a continue sits inside a loop is checked by a later stage, not
  // the parser.
  [Theory]
  [InlineData("continue")]
  [InlineData("fn f() { continue }")]
  public void ContinueOutsideALoop_IsNotAParseError(string source)
  {
    Assert.Empty(ParseWithDiagnostics(source).Diagnostics);
  }

  // continue has no value to bind or to use in an expression.
  [Theory]
  [InlineData("continue -> x", 1, 10, "end of line", "(continue)")]
  [InlineData("continue x", 1, 10, "end of line", "(continue)")]
  [InlineData("1 + continue", 1, 5, "expected an expression", "(+ 1 (error))")]
  public void Continue_HasNoValue(string source, int line, int column, string expectedInMessage, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // Plain break stops before the current item; break x adds x as the last
  // item and then stops.
  [Theory]
  [InlineData("xs >> for x { break }", "(for x xs (block (break)))")]
  [InlineData("break x", "(break x)")]
  [InlineData("break x * 2", "(break (* x 2))")]
  [InlineData("break f(x) >> g", "(break (call g (call f x)))")]
  [InlineData("xs >> for x {\n  if x > 10 { break x }\n  continue\n}",
    "(for x xs (block (if (> x 10) (block (break x))) (continue)))")]
  [InlineData("while a { break }", "(while a (block (break)))")]
  [InlineData("f({ break })", "(call f (block (break)))")]
  public void Break_IsAStatementWithAnOptionalValue(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // A newline ends the break, so the next line is never taken as its value.
  [Fact]
  public void BreakAtTheEndOfALine_HasNoValue()
  {
    Assert.Equal("(break)\nx", Parse("break\nx"));
  }

  // break x inside a while, or outside a loop, is checked by a later stage.
  [Theory]
  [InlineData("break")]
  [InlineData("while a { break x }")]
  public void BreakOutsideAFor_IsNotAParseError(string source)
  {
    Assert.Empty(ParseWithDiagnostics(source).Diagnostics);
  }

  // The arrows end a break like a newline does, so a bind after it is a
  // leftover token, as after continue, rather than a missing value.
  [Theory]
  [InlineData("break -> x", 1, 7, "end of line", "(break)")]
  [InlineData("break => x", 1, 7, "end of line", "(break)")]
  [InlineData("break x -> y", 1, 9, "end of line", "(break x)")]
  [InlineData("1 + break", 1, 5, "expected an expression", "(+ 1 (error))")]
  [InlineData("break break", 1, 7, "expected an expression", "(break (error))")]
  public void BrokenBreak_IsReportedOnce(string source, int line, int column, string expectedInMessage, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // Every bracket that opens must be counted as closed again, or a stray )
  // in a later block is taken to close a bracket that is long gone.
  [Theory]
  [InlineData("[1]\n{\n  a )\n  c\n}", "(list 1)\n(block a c)")]
  [InlineData("[]\n{\n  a )\n  c\n}", "(list)\n(block a c)")]
  [InlineData("[:]\n{\n  a )\n  c\n}", "(map)\n(block a c)")]
  [InlineData("[\"a\": 1]\n{\n  a )\n  c\n}", "(map (\"a\" 1))\n(block a c)")]
  [InlineData("(1)\n{\n  a )\n  c\n}", "(paren 1)\n(block a c)")]
  [InlineData("f(1)\n{\n  a )\n  c\n}", "(call f 1)\n(block a c)")]
  public void StrayParenthesisInABlockAfterBrackets_DoesNotEndTheBlock(string source, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    Assert.Contains("end of line", Assert.Single(diagnostics).Message);
    Assert.Equal(expected, tree);
  }

  [Theory]
  [InlineData("[]", "(list)")]
  [InlineData("[1]", "(list 1)")]
  [InlineData("[1, 2, 3]", "(list 1 2 3)")]
  [InlineData("[1, 2,]", "(list 1 2)")]
  [InlineData("[\"a\", x, f(1)]", "(list \"a\" x (call f 1))")]
  [InlineData("[1 + 2, -x, a >> f]", "(list (+ 1 2) (- x) (call f a))")]
  [InlineData("[[1, 2], [3], []]", "(list (list 1 2) (list 3) (list))")]
  [InlineData("[if a { 1 } else { 2 }, { 3 }]", "(list (if a (block 1) (block 2)) (block 3))")]
  public void ListLiteral_ParsesItsElements(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("[1, 2] ++ [3]", "(++ (list 1 2) (list 3))")]
  [InlineData("[1, 2] >> sum", "(call sum (list 1 2))")]
  [InlineData("xs >> f([1])", "(call f xs (list 1))")]
  [InlineData("[] -> mut words", "(-> (list) mut words)")]
  [InlineData("words ++ [\"hi\"] => words", "(=> (++ words (list \"hi\")) words)")]
  [InlineData("[1, 2] >> for x { x }", "(for x (list 1 2) (block x))")]
  public void ListLiteral_IsAnExpression(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // Inside [ newlines don't count, so a list can span lines; the commas are
  // still needed.
  [Theory]
  [InlineData("[\n  1,\n  2\n]", "(list 1 2)")]
  [InlineData("[\n  1,\n  2,\n]", "(list 1 2)")]
  [InlineData("[1,\n 2] >> sum", "(call sum (list 1 2))")]
  [InlineData("[\n  [1, 2],\n  [3]\n]", "(list (list 1 2) (list 3))")]
  public void MultiLineList_Parses(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("[1 2]", 1, 4, "']'", "(list 1)")]
  [InlineData("[\n  1\n  2\n]", 2, 4, "']'", "(list 1)")]
  [InlineData("[1, 2", 1, 6, "']'", "(list 1 2)")]
  [InlineData("[,]", 1, 2, "expected an expression", "(list (error))")]
  [InlineData("[1, , 2]", 1, 5, "expected an expression", "(list 1 (error) 2)")]
  [InlineData("f([1, 2)", 1, 8, "']'", "(call f (list 1 2))")]
  public void BrokenList_IsReportedOnceAndStillBuilt(string source, int line, int column, string expectedInMessage,
    string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // A map is a list of key: value pairs; the first element decides whether
  // [ starts a list or a map. [] is always a list and [:] always a map.
  [Theory]
  [InlineData("[:]", "(map)")]
  [InlineData("[\"a\": 1]", "(map (\"a\" 1))")]
  [InlineData("[\"a\": 1, \"b\": 2]", "(map (\"a\" 1) (\"b\" 2))")]
  [InlineData("[\"a\": 1, \"b\": 2,]", "(map (\"a\" 1) (\"b\" 2))")]
  [InlineData("[k: v]", "(map (k v))")]
  [InlineData("[f(x): y + 1, [1]: [2]]", "(map ((call f x) (+ y 1)) ((list 1) (list 2)))")]
  [InlineData("[\"a\": [\"b\": 1], \"c\": [:]]", "(map (\"a\" (map (\"b\" 1))) (\"c\" (map)))")]
  [InlineData("[[\"a\": 1], [:]]", "(list (map (\"a\" 1)) (map))")]
  public void MapLiteral_ParsesItsEntries(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("[\"a\": 1] >> keys", "(call keys (map (\"a\" 1)))")]
  [InlineData("[:] -> mut counts", "(-> (map) mut counts)")]
  [InlineData("f([\"a\": 1])", "(call f (map (\"a\" 1)))")]
  [InlineData("[\n  \"a\": 1,\n  \"b\": 2\n]", "(map (\"a\" 1) (\"b\" 2))")]
  [InlineData("[\n  \"a\":\n    1\n]", "(map (\"a\" 1))")]
  public void MapLiteral_IsAnExpressionAndMaySpanLines(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // After the first element, a list stays a list and a map stays a map.
  [Theory]
  [InlineData("[\"a\": 1, 2]", 1, 11, "':'", "(map (\"a\" 1) (2 (error)))")]
  [InlineData("[1, \"a\": 2]", 1, 8, "']'", "(list 1 \"a\")")]
  [InlineData("[\"a\" 1]", 1, 6, "']'", "(list \"a\")")]
  [InlineData("[\"a\":]", 1, 6, "expected an expression", "(map (\"a\" (error)))")]
  [InlineData("[\"a\": 1", 1, 8, "']'", "(map (\"a\" 1))")]
  [InlineData("[:", 1, 3, "']'", "(map)")]
  [InlineData("[: 1]", 1, 4, "']'", "(map)")]
  public void BrokenMap_IsReportedOnceAndStillBuilt(string source, int line, int column, string expectedInMessage,
    string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // A lambda is a function without a name, used as an expression.
  [Theory]
  [InlineData("fn() {}", "(lambda () _ (block))")]
  [InlineData("fn(x: int): int { x * 2 }", "(lambda ((x int)) int (block (* x 2)))")]
  [InlineData("fn(a: int, b: [string],) { a }", "(lambda ((a int) (b [string])) _ (block a))")]
  [InlineData("fn(f: fn(int): int): fn(int): int { f }", "(lambda ((f fn(int): int)) fn(int): int (block f))")]
  [InlineData("fn(x: int): int {\n  x -> y\n  y\n}", "(lambda ((x int)) int (block (-> x y) y))")]
  [InlineData("fn(x: int): fn(int): int { fn(y: int): int { x + y } }",
    "(lambda ((x int)) fn(int): int (block (lambda ((y int)) int (block (+ x y)))))")]
  public void Lambda_ParsesParametersReturnTypeAndBody(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("[\"a\", \"b\"] >> foreach(fn(s: string) { \"> \" ++ s >> print })",
    "(call foreach (list \"a\" \"b\") (lambda ((s string)) _ (block (call print (++ \"> \" s)))))")]
  [InlineData("xs >> map(fn(x: int): int { x * 2 })", "(call map xs (lambda ((x int)) int (block (* x 2))))")]
  [InlineData("fn(x: int) { x } >> apply", "(call apply (lambda ((x int)) _ (block x)))")]
  [InlineData("fn(x: int): int { x }(5)", "(call (lambda ((x int)) int (block x)) 5)")]
  [InlineData("[fn() {}, fn() {}]", "(list (lambda () _ (block)) (lambda () _ (block)))")]
  [InlineData("f(fn(x: int) {\n  x >> print\n})", "(call f (lambda ((x int)) _ (block (call print x))))")]
  public void Lambda_IsAnExpression(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // fn followed by a name is a declaration; fn followed by anything else is
  // a lambda, so a local function is a lambda bound with ->, in a block too.
  [Theory]
  [InlineData("fn(x: int): int { x * 2 } -> double", "(-> (lambda ((x int)) int (block (* x 2))) double)")]
  [InlineData("fn(x: int): int {\n  x * 2\n} -> double", "(-> (lambda ((x int)) int (block (* x 2))) double)")]
  [InlineData("{\n  fn(x: int): int { x * 2 } -> double\n  5 >> double\n}",
    "(block (-> (lambda ((x int)) int (block (* x 2))) double) (call double 5))")]
  [InlineData("fn f() {\n  fn(x: int) { x } -> g\n}",
    "(fn f () none (block (-> (lambda ((x int)) _ (block x)) g)))")]
  [InlineData("fn add(a: int, b: int): int { a + b }\nfn(x: int) { x } -> id",
    "(fn add ((a int) (b int)) int (block (+ a b)))\n(-> (lambda ((x int)) _ (block x)) id)")]
  public void LambdaAtTheStartOfALine_IsAnExpressionNotADeclaration(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // A declaration with its name forgotten is a valid lambda that is thrown
  // away; reporting that is left to a later stage.
  [Fact]
  public void DeclarationWithoutAName_IsALambdaStatement()
  {
    Assert.Equal("(lambda () _ (block))", Parse("fn () {}"));
  }

  // Without its (, the parameter list is skipped, but the return type and
  // body are still parsed, so no parameter is made up.
  [Theory]
  [InlineData("fn", 1, 3, "'('", "(lambda () _ (block))")]
  [InlineData("fn 5", 1, 4, "'('", "(lambda () _ (block))")]
  [InlineData("fn f {\n  x\n}", 1, 6, "'('", "(fn f () none (block x))")]
  [InlineData("fn f: int { 1 }", 1, 5, "'('", "(fn f () int (block 1))")]
  [InlineData("fn(x: int { x }", 1, 11, "')'", "(lambda ((x int)) _ (block x))")]
  [InlineData("fn(x: int): { x }", 1, 13, "expected a type", "(lambda ((x int)) (error) (block x))")]
  [InlineData("fn(x: int)\n{ x }", 1, 11, "'{'", "(lambda ((x int)) _ (block))\n(block x)")]
  public void BrokenLambdaOrFunctionHeader_IsReportedOnceAndStillBuilt(string source, int line, int column,
    string expectedInMessage, string expected)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal((line, column), (error.Span.Start.Line, error.Span.Start.Column));
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(expected, tree);
  }

  // none is a literal like true and false, so it can stand wherever a value
  // can.
  [Theory]
  [InlineData("x == none", "(== x none)")]
  [InlineData("none -> x", "(-> none x)")]
  [InlineData("[none, 1]", "(list none 1)")]
  [InlineData("none >> print", "(call print none)")]
  [InlineData("if a { 1 } else { none }", "(if a (block 1) (block none))")]
  public void None_IsAValue(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // As a keyword, none is still accepted where a type is expected.
  [Theory]
  [InlineData("fn f(): none {}", "(fn f () none (block))")]
  [InlineData("fn f(g: fn(int): none) {}", "(fn f ((g fn(int): none)) none (block))")]
  [InlineData("fn f(x: [none]) {}", "(fn f ((x [none])) none (block))")]
  public void None_IsAlsoATypeName(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  // A lone `=` is only meaningful before a struct field's default; anywhere
  // else the parser says what to write instead.
  [Theory]
  [InlineData("x = 5")]
  [InlineData("1 -> x\nx = 2")]
  public void ALoneEquals_SaysWhatToWriteInstead(string source)
  {
    var error = Assert.Single(Pipeline.Parse(source).Diagnostics);

    Assert.Equal("unexpected '='. Use '->' to bind, '=>' to reassign or '==' to compare", error.Message);
    Assert.Equal("=", source[error.Span.Start.Index..error.Span.End.Index]);
  }
}

using Fors.Syntax;

namespace Fors.Tests;

// Spans are checked through the source text they cover, which reads more
// easily than index pairs. One test checks lines and columns directly.
public class ParserSpanTests
{
  // Errors are allowed: the error tests check the spans of made-up nodes.
  private static Statement ParseStatement(string source) =>
    Assert.Single(Pipeline.Parse(source).Program.Statements);

  private static Expression Parse(string source) =>
    Assert.IsType<ExpressionStatement>(ParseStatement(source)).Expression;

  private static FunctionDeclaration ParseFunction(string source) =>
    Assert.Single(Pipeline.Parse(source).Program.Functions);

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  [Theory]
  [InlineData("9")]
  [InlineData("\"Fizz\"")]
  [InlineData("true")]
  [InlineData("fizz_buzz")]
  [InlineData("-x")]
  [InlineData("!!done")]
  [InlineData("1 + 2 * 3")]
  [InlineData("a ++ b")]
  [InlineData("0..n")]
  [InlineData("1..=n")]
  [InlineData("a < b")]
  [InlineData("a && b || c")]
  [InlineData("f()")]
  [InlineData("f(1, 2)")]
  [InlineData("f(1, 2,)")]
  [InlineData("f(x)(y)")]
  [InlineData("a >> f")]
  [InlineData("a >> f(b)")]
  [InlineData("a >> f >> g(1)")]
  [InlineData("a\n  >> f")]
  [InlineData("{}")]
  [InlineData("{ 1 }")]
  [InlineData("{\n  a\n  b\n}")]
  [InlineData("if a { 1 }")]
  [InlineData("if a { 1 } else { 2 }")]
  [InlineData("if a { 1 } else b { 2 } else { 3 }")]
  [InlineData("if a {\n  1\n}\nelse {\n  2\n}")]
  [InlineData("1..=3 >> for i { i }")]
  [InlineData("xs\n  >> for x {\n    x\n  }")]
  [InlineData("[]")]
  [InlineData("[1, 2,]")]
  [InlineData("[\n  1,\n  2\n]")]
  [InlineData("[:]")]
  [InlineData("[\"a\": 1, \"b\": 2,]")]
  [InlineData("none")]
  [InlineData("x == none")]
  [InlineData("a.b")]
  [InlineData("a.b.c")]
  [InlineData("strings.split(\",\")")]
  [InlineData("x >> strings.lines")]
  [InlineData("(strings\n.split)")]
  public void Node_CoversItsWholeSource(string source)
  {
    Assert.Equal(source, Covered(source, Parse(source).Span));
  }

  [Fact]
  public void Node_LeavesOutSurroundingWhitespaceAndComments()
  {
    var source = "  1 + 2  # sum";

    Assert.Equal("1 + 2", Covered(source, Parse(source).Span));
  }

  [Fact]
  public void LeftAssociative_InnerNodeCoversOnlyTheLeftPart()
  {
    var source = "1 - 2 - 3";
    var outer = Assert.IsType<BinaryExpression>(Parse(source));

    Assert.Equal("1 - 2", Covered(source, outer.Left.Span));
  }

  [Fact]
  public void TighterOperator_NodeCoversOnlyItsOperands()
  {
    var source = "1 + 2 * 3";
    var add = Assert.IsType<BinaryExpression>(Parse(source));

    Assert.Equal("2 * 3", Covered(source, add.Right.Span));
  }

  [Fact]
  public void Unary_CoversItsOperatorAndOperand()
  {
    var source = "-a * b";
    var multiply = Assert.IsType<BinaryExpression>(Parse(source));

    Assert.Equal("-a", Covered(source, multiply.Left.Span));
  }

  [Fact]
  public void Range_BoundsCoverTheirWholeOperands()
  {
    var source = "a + 1..=b * 2";
    var range = Assert.IsType<RangeExpression>(Parse(source));

    Assert.Equal("a + 1", Covered(source, range.Start.Span));
    Assert.Equal("b * 2", Covered(source, range.End.Span));
  }

  [Fact]
  public void ChainedCall_InnerCallCoversOnlyItsOwnParentheses()
  {
    var source = "f(1)(2)";
    var outer = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal("f(1)", Covered(source, outer.Callee.Span));
  }

  [Fact]
  public void ChainedField_InnerFieldCoversOnlyItsOwnPart()
  {
    var source = "a.b.c";
    var outer = Assert.IsType<FieldExpression>(Parse(source));

    Assert.Equal("a.b", Covered(source, outer.Target.Span));
  }

  [Fact]
  public void FieldOfACall_TargetCoversTheCall()
  {
    var source = "f(1).x";
    var field = Assert.IsType<FieldExpression>(Parse(source));

    Assert.Equal("f(1)", Covered(source, field.Target.Span));
  }

  [Fact]
  public void CallOfAField_CalleeCoversTheField()
  {
    var source = "strings.split(\",\")";
    var call = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal("strings.split", Covered(source, call.Callee.Span));
  }

  [Fact]
  public void PipeIntoAField_CalleeCoversOnlyTheField()
  {
    var source = "x >> strings.lines";
    var call = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal("strings.lines", Covered(source, call.Callee.Span));
  }

  // A missing name gets an empty span right after the dot, so the node ends
  // there and covers the dot it has.
  [Fact]
  public void FieldWithoutAName_EndsRightAfterTheDot()
  {
    var source = "strings.";
    var statement = Assert.IsType<ExpressionStatement>(Pipeline.Parse(source).Program.Statements[0]);

    Assert.Equal("strings.", Covered(source, statement.Expression.Span));
  }

  private static UseDeclaration ParseUse(string source)
  {
    var result = Pipeline.Parse(source);
    Assert.Empty(result.Diagnostics);
    return Assert.Single(result.Program.Uses);
  }

  [Theory]
  [InlineData("use strings")]
  [InlineData("use strings.split")]
  [InlineData("use strings.split -> cut")]
  [InlineData("use strings.{trim, split -> s}")]
  [InlineData("use strings.{\n  trim,\n  split\n}")]
  public void Use_CoversFromUseToItsEnd(string source)
  {
    Assert.Equal(source, Covered(source, ParseUse(source).Span));
  }

  // Every name keeps its own span, so an error about one of them can
  // underline just that name.
  [Fact]
  public void UseNames_KeepTheirOwnSpans()
  {
    const string source = "use std.strings.split -> cut";
    var use = ParseUse(source);

    Assert.Equal(["std", "strings", "split"], use.Path.Select(name => Covered(source, name.Span)));
    Assert.Equal("cut", Covered(source, use.Alias!.Span));
  }

  [Fact]
  public void UseItems_CoverTheirNameAndAlias()
  {
    const string source = "use strings.{trim, split -> s}";
    var items = ParseUse(source).Items!;

    Assert.Equal(["trim", "split -> s"], items.Select(item => Covered(source, item.Span)));
    Assert.Equal("split", Covered(source, items[1].Name.Span));
    Assert.Equal("s", Covered(source, items[1].Alias!.Span));
  }

  [Fact]
  public void CallArguments_CoverTheirOwnExpressions()
  {
    var source = "f(1 + 2, g(x))";
    var call = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal(["1 + 2", "g(x)"], call.Arguments.Select(a => Covered(source, a.Span)));
  }

  [Fact]
  public void PipeChain_InnerCallCoversOnlyItsOwnPipe()
  {
    var source = "a >> f >> g";
    var outer = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal("a >> f", Covered(source, outer.Arguments[0].Span));
  }

  [Fact]
  public void PipedCall_ArgumentsKeepTheirOwnSpans()
  {
    var source = "a + 1 >> f(b)";
    var call = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal(["a + 1", "b"], call.Arguments.Select(a => Covered(source, a.Span)));
    Assert.Equal("f", Covered(source, call.Callee.Span));
  }

  [Fact]
  public void BrokenPipe_ErrorNodeCoversTheWholePipe()
  {
    var source = "a >> 5";

    Assert.Equal(source, Covered(source, Assert.IsType<ErrorExpression>(Parse(source)).Span));
  }

  [Theory]
  [InlineData("1 + 2 -> x")]
  [InlineData("0 -> mut count")]
  [InlineData("count + 1 => count")]
  [InlineData("a\n  >> f\n  -> b")]
  public void Statement_CoversFromValueToName(string source)
  {
    Assert.Equal(source, Covered(source, ParseStatement(source).Span));
  }

  [Fact]
  public void ExpressionStatement_HasTheSpanOfItsExpression()
  {
    var source = "  f(x)  # call";

    Assert.Equal("f(x)", Covered(source, ParseStatement(source).Span));
  }

  [Fact]
  public void MultiLineExpression_EndsOnTheLastLine()
  {
    var span = Parse("1 +\n  2").Span;

    Assert.Equal(new Position(0, 1, 1), span.Start);
    Assert.Equal(new Position(7, 2, 4), span.End);
  }

  [Fact]
  public void Parenthesized_NodeIncludesTheParenthesesAndInnerDoesNot()
  {
    var source = "( 1 + 2 )";
    var parens = Assert.IsType<ParenthesizedExpression>(Parse(source));

    Assert.Equal(source, Covered(source, parens.Span));
    Assert.Equal("1 + 2", Covered(source, parens.Inner.Span));
  }

  [Fact]
  public void NestedParentheses_EachLevelCoversItsOwnPair()
  {
    var source = "((x))";
    var outer = Assert.IsType<ParenthesizedExpression>(Parse(source));
    var inner = Assert.IsType<ParenthesizedExpression>(outer.Inner);

    Assert.Equal("(x)", Covered(source, inner.Span));
    Assert.Equal("x", Covered(source, inner.Inner.Span));
  }

  [Theory]
  [InlineData("(1 + 2) * 3")]
  [InlineData("3 * (1 + 2)")]
  [InlineData("-(x)")]
  [InlineData("(0)..(n)")]
  public void ParenthesizedOperand_OuterNodeIncludesTheParentheses(string source)
  {
    Assert.Equal(source, Covered(source, Parse(source).Span));
  }

  [Fact]
  public void MissingOperand_ErrorNodeIsEmptyInFrontOfTheTokenFound()
  {
    var add = Assert.IsType<BinaryExpression>(Parse("1 + )"));
    var missing = Assert.IsType<ErrorExpression>(add.Right);

    Assert.Equal(Span.Empty(new Position(4, 1, 5)), missing.Span);
  }

  [Fact]
  public void MissingOperandBeforeALaterLine_ErrorNodeIsEmptyAfterTheLastToken()
  {
    var add = Assert.IsType<BinaryExpression>(Parse("1 +\n\n"));
    var missing = Assert.IsType<ErrorExpression>(add.Right);

    Assert.Equal(Span.Empty(new Position(3, 1, 4)), missing.Span);
  }

  [Fact]
  public void MissingTypeBeforeALaterLine_ErrorNodeIsEmptyAfterTheColon()
  {
    var parameter = Assert.Single(ParseFunction("fn f(a:\n").Parameters);
    var missing = Assert.IsType<ErrorType>(parameter.Type);

    Assert.Equal(Span.Empty(new Position(7, 1, 8)), missing.Span);
  }

  [Fact]
  public void ErrorToken_ErrorNodeCoversIt()
  {
    var source = "1 + @";
    var add = Assert.IsType<BinaryExpression>(Parse(source));

    Assert.Equal("@", Covered(source, Assert.IsType<ErrorExpression>(add.Right).Span));
  }

  // The made-up ')' sits right after the last real token, so the
  // parenthesized node doesn't swallow the stray 3.
  [Theory]
  [InlineData("(1 + 2")]
  [InlineData("(1 + 2 3")]
  public void UnclosedParenthesis_EndsAfterTheLastRealToken(string source)
  {
    Assert.Equal("(1 + 2", Covered(source, Parse(source).Span));
  }

  [Fact]
  public void BlockStatements_KeepTheirOwnSpans()
  {
    var source = "{\n  1 + 2\n  x -> y\n}";
    var block = Assert.IsType<BlockExpression>(Parse(source));

    Assert.Equal(["1 + 2", "x -> y"], block.Statements.Select(s => Covered(source, s.Span)));
  }

  [Fact]
  public void If_PartsKeepTheirOwnSpans()
  {
    var source = "if a < b { 1 } else { 2 }";
    var ifExpression = Assert.IsType<IfExpression>(Parse(source));

    Assert.Equal("a < b", Covered(source, ifExpression.Condition.Span));
    Assert.Equal("{ 1 }", Covered(source, ifExpression.Then.Span));
    Assert.Equal("{ 2 }", Covered(source, ifExpression.Else!.Span));
  }

  // A nested if in an else chain starts at its own condition, without the
  // else that belongs to the outer if.
  [Fact]
  public void ElseChain_NestedIfStartsAtItsCondition()
  {
    var source = "if a { 1 } else b { 2 } else { 3 }";
    var ifExpression = Assert.IsType<IfExpression>(Parse(source));

    Assert.Equal("b { 2 } else { 3 }", Covered(source, ifExpression.Else!.Span));
  }

  [Fact]
  public void ElseIf_NestedIfStartsAtTheStrayIf()
  {
    var source = "if a { 1 } else if b { 2 }";
    var ifExpression = Assert.IsType<IfExpression>(Parse(source));

    Assert.Equal("if b { 2 }", Covered(source, ifExpression.Else!.Span));
  }

  [Fact]
  public void For_PartsKeepTheirOwnSpans()
  {
    var source = "a + 1..=n >> for i { i }";
    var forExpression = Assert.IsType<ForExpression>(Parse(source));

    Assert.Equal("a + 1..=n", Covered(source, forExpression.Iterable.Span));
    Assert.Equal("{ i }", Covered(source, forExpression.Body.Span));
  }

  [Fact]
  public void PipeAfterFor_InnerForCoversOnlyItsOwnPipe()
  {
    var source = "xs >> for x { x } >> sum";
    var call = Assert.IsType<CallExpression>(Parse(source));

    Assert.Equal("xs >> for x { x }", Covered(source, Assert.Single(call.Arguments).Span));
  }

  [Theory]
  [InlineData("fn f() {}")]
  [InlineData("fn add(a: int, b: int): int { a + b }")]
  [InlineData("fn f(\n  a: int\n): [string] {\n  a\n}")]
  public void Function_CoversFromFnToTheEndOfItsBody(string source)
  {
    Assert.Equal(source, Covered(source, ParseFunction(source).Span));
  }

  [Fact]
  public void Function_PartsKeepTheirOwnSpans()
  {
    var source = "fn f(a: int, b: [string: [int]]): [string] { a }";
    var function = ParseFunction(source);

    Assert.Equal(["a: int", "b: [string: [int]]"], function.Parameters.Select(p => Covered(source, p.Span)));
    Assert.Equal(["int", "[string: [int]]"], function.Parameters.Select(p => Covered(source, p.Type.Span)));
    Assert.Equal("[string]", Covered(source, function.ReturnType!.Span));
    Assert.Equal("{ a }", Covered(source, function.Body.Span));
  }

  [Fact]
  public void MapType_InnerTypesKeepTheirOwnSpans()
  {
    var source = "fn f(x: [string: [int]]) {}";
    var map = Assert.IsType<MapType>(Assert.Single(ParseFunction(source).Parameters).Type);

    Assert.Equal("string", Covered(source, map.Key.Span));
    Assert.Equal("[int]", Covered(source, map.Value.Span));
  }

  [Theory]
  [InlineData("fn(int)")]
  [InlineData("fn(int, [string]): bool")]
  [InlineData("fn(fn(int): int): fn(): int")]
  [InlineData("fn(\n  int\n): bool")]
  public void FunctionType_CoversFromFnToItsReturnTypeOrParenthesis(string type)
  {
    var source = $"fn f(x: {type}) {{}}";
    var parameter = Assert.Single(ParseFunction(source).Parameters);

    Assert.Equal(type, Covered(source, parameter.Type.Span));
  }

  [Fact]
  public void FunctionType_PartsKeepTheirOwnSpans()
  {
    var source = "fn f(x: fn(int, [string]): [bool]) {}";
    var type = Assert.IsType<FunctionType>(Assert.Single(ParseFunction(source).Parameters).Type);

    Assert.Equal(["int", "[string]"], type.Parameters.Select(p => Covered(source, p.Span)));
    Assert.Equal("[bool]", Covered(source, type.ReturnType!.Span));
  }

  // A missing type is an empty ErrorType in front of the token found, so
  // the parameter ends right after its colon.
  [Fact]
  public void ParameterWithoutAType_EndsAfterTheColon()
  {
    var source = "fn f(a: ) {}";
    var parameter = Assert.Single(ParseFunction(source).Parameters);

    Assert.IsType<ErrorType>(parameter.Type);
    Assert.Equal("a: ", Covered(source, parameter.Span));
  }

  [Fact]
  public void IfWithoutItsBrace_EndsAfterTheCondition()
  {
    var source = "if a";

    Assert.Equal(source, Covered(source, Parse(source).Span));
  }

  [Fact]
  public void UnclosedBlock_EndsAfterTheLastRealToken()
  {
    var source = "{ 1";

    Assert.Equal(source, Covered(source, Parse(source).Span));
  }

  [Theory]
  [InlineData("f(1")]
  [InlineData("f(1 2)")]
  public void UnclosedCall_EndsAfterTheLastRealToken(string source)
  {
    Assert.Equal("f(1", Covered(source, Parse(source).Span));
  }

  [Theory]
  [InlineData("while a { 1 }")]
  [InlineData("while a < b {\n  x + 1 => x\n}")]
  public void While_CoversFromWhileToTheEndOfItsBody(string source)
  {
    Assert.Equal(source, Covered(source, ParseStatement(source).Span));
  }

  [Fact]
  public void While_PartsKeepTheirOwnSpans()
  {
    var source = "while a < b { 1 }";
    var whileStatement = Assert.IsType<WhileStatement>(ParseStatement(source));

    Assert.Equal("a < b", Covered(source, whileStatement.Condition.Span));
    Assert.Equal("{ 1 }", Covered(source, whileStatement.Body.Span));
  }

  // The made-up condition covers no text, so it doesn't overlap the body.
  [Fact]
  public void IfWithoutACondition_ErrorNodeIsEmptyInFrontOfTheBrace()
  {
    var ifExpression = Assert.IsType<IfExpression>(Parse("if { 1 }"));

    Assert.IsType<ErrorExpression>(ifExpression.Condition);
    Assert.Equal(Span.Empty(new Position(3, 1, 4)), ifExpression.Condition.Span);
  }

  [Fact]
  public void WhileWithoutACondition_ErrorNodeIsEmptyInFrontOfTheBrace()
  {
    var whileStatement = Assert.IsType<WhileStatement>(ParseStatement("while { 1 }"));

    Assert.IsType<ErrorExpression>(whileStatement.Condition);
    Assert.Equal(Span.Empty(new Position(6, 1, 7)), whileStatement.Condition.Span);
  }

  [Fact]
  public void WhileWithoutItsBrace_EndsAfterTheCondition()
  {
    var source = "while a";

    Assert.Equal(source, Covered(source, ParseStatement(source).Span));
  }

  [Fact]
  public void Continue_CoversItsKeyword()
  {
    var source = "  continue  # skip";

    Assert.Equal("continue", Covered(source, Assert.IsType<ContinueStatement>(ParseStatement(source)).Span));
  }

  [Theory]
  [InlineData("  break  # stop", "break")]
  [InlineData("  break x * 2  # stop", "break x * 2")]
  public void Break_CoversItsKeywordAndValue(string source, string expected)
  {
    Assert.Equal(expected, Covered(source, Assert.IsType<BreakStatement>(ParseStatement(source)).Span));
  }

  [Fact]
  public void BreakValue_KeepsItsOwnSpan()
  {
    var source = "break a + 1";
    var breakStatement = Assert.IsType<BreakStatement>(ParseStatement(source));

    Assert.Equal("a + 1", Covered(source, breakStatement.Value!.Span));
  }

  [Fact]
  public void ListElements_KeepTheirOwnSpans()
  {
    var source = "[1 + 2, [x], f(y)]";
    var list = Assert.IsType<ListLiteralExpression>(Parse(source));

    Assert.Equal(["1 + 2", "[x]", "f(y)"], list.Elements.Select(e => Covered(source, e.Span)));
  }

  [Theory]
  [InlineData("[1, 2")]
  [InlineData("[1, 2 3")]
  public void UnclosedList_EndsAfterTheLastRealToken(string source)
  {
    Assert.Equal("[1, 2", Covered(source, Parse(source).Span));
  }

  [Fact]
  public void MapEntries_CoverFromKeyToValue()
  {
    var source = "[\"a\": 1 + 2, f(x): [y]]";
    var map = Assert.IsType<MapLiteralExpression>(Parse(source));

    Assert.Equal(["\"a\": 1 + 2", "f(x): [y]"], map.Entries.Select(e => Covered(source, e.Span)));
    Assert.Equal(["\"a\"", "f(x)"], map.Entries.Select(e => Covered(source, e.Key.Span)));
    Assert.Equal(["1 + 2", "[y]"], map.Entries.Select(e => Covered(source, e.Value.Span)));
  }

  [Theory]
  [InlineData("fn() {}")]
  [InlineData("fn(x: int): int { x * 2 }")]
  [InlineData("fn(x: int) {\n  x\n}")]
  public void Lambda_CoversFromFnToTheEndOfItsBody(string source)
  {
    Assert.Equal(source, Covered(source, Parse(source).Span));
  }

  [Fact]
  public void Lambda_PartsKeepTheirOwnSpans()
  {
    var source = "fn(a: int, b: [string]): fn(int): int { a }";
    var lambda = Assert.IsType<LambdaExpression>(Parse(source));

    Assert.Equal(["a: int", "b: [string]"], lambda.Parameters.Select(p => Covered(source, p.Span)));
    Assert.Equal("fn(int): int", Covered(source, lambda.ReturnType!.Span));
    Assert.Equal("{ a }", Covered(source, lambda.Body.Span));
  }

  [Fact]
  public void BoundLambda_StatementCoversFromFnToTheName()
  {
    var source = "fn(x: int): int { x } -> id";

    Assert.Equal(source, Covered(source, ParseStatement(source).Span));
  }
}

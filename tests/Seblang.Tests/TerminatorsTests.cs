using Seblang.Lexing;

namespace Seblang.Tests;

public class TerminatorsTests
{
  private static TokenKind[] Kinds(string source) =>
    [.. Terminators.Insert(new Lexer(source, new DiagnosticBag()).Tokenize().Tokens).Select(t => t.Kind)];

  [Fact]
  public void EmptySource_ProducesOnlyEof()
  {
    Assert.Equal([TokenKind.EOF], Kinds(""));
  }

  [Fact]
  public void BlankLines_CollapseIntoOneTerminator()
  {
    Assert.Equal(
      [TokenKind.Identifier, TokenKind.Terminator, TokenKind.Identifier, TokenKind.Terminator, TokenKind.EOF],
      Kinds("a\n\n\nb\n"));
  }

  [Fact]
  public void Terminator_IsPlacedAtTheFirstNewlineOfARun()
  {
    var tokens = Terminators.Insert(new Lexer("a\n\nb", new DiagnosticBag()).Tokenize().Tokens);

    Assert.Equal(new Token(TokenKind.Terminator, "\n", null, new(new(1, 1, 2), new(2, 2, 1))), tokens[1]);
  }

  [Fact]
  public void LeadingBlankLines_AreDropped()
  {
    Assert.Equal([TokenKind.Identifier, TokenKind.Terminator, TokenKind.EOF], Kinds("\n\na"));
  }

  [Theory]
  [InlineData("a")]
  [InlineData("a\n")]
  public void LastStatement_EndsWithExactlyOneTerminator(string source)
  {
    Assert.Equal([TokenKind.Identifier, TokenKind.Terminator, TokenKind.EOF], Kinds(source));
  }

  [Theory]
  [InlineData("x")]
  [InlineData("1")]
  [InlineData("\"s\"")]
  [InlineData("true")]
  [InlineData("false")]
  [InlineData("none")]
  [InlineData("continue")]
  [InlineData("break")]
  [InlineData(")")]
  [InlineData("]")]
  [InlineData("}")]
  public void TokenThatEndsAStatement_IsFollowedByATerminator(string first)
  {
    Assert.Equal(TokenKind.Terminator, Kinds(first + "\ny")[1]);
  }

  // An Error token ends its line, so a lexer error can't pull the next line
  // into the broken statement.
  [Theory]
  [InlineData("x @")]
  [InlineData("x &")]
  public void ErrorToken_IsFollowedByATerminator(string first)
  {
    Assert.Equal(TokenKind.Terminator, Kinds(first + "\ny")[2]);
  }

  [Theory]
  [InlineData("{")]
  [InlineData("(")]
  [InlineData("[")]
  [InlineData("+")]
  [InlineData(">>")]
  [InlineData(",")]
  public void TokenThatCannotEndAStatement_ContinuesOnTheNextLine(string first)
  {
    Assert.NotEqual(TokenKind.Terminator, Kinds(first + "\ny")[1]);
  }

  [Theory]
  [InlineData("a\n>> f", nameof(TokenKind.Pipe))]
  [InlineData("a\n-> b", nameof(TokenKind.Arrow))]
  [InlineData("a\n=> b", nameof(TokenKind.FatArrow))]
  [InlineData("}\nelse {}", nameof(TokenKind.Else))]
  public void LineStartingWithContinuationToken_JoinsThePreviousLine(string source, string kind)
  {
    Assert.Equal(Enum.Parse<TokenKind>(kind), Kinds(source)[1]);
  }

  [Fact]
  public void MultiLinePipe_WithCommentAndBlankLines_StaysOneStatement()
  {
    var source = """
                 [1, 2]
                   # double everything

                   >> map(double)
                   >> sum
                   -> total
                 """;

    Assert.Single(Kinds(source), k => k == TokenKind.Terminator);
  }

  [Fact]
  public void ElseChain_OnSeparateLines_HasNoTerminatorsInside()
  {
    var source = """
                 if a { 1 }
                 else b { 2 }
                 else { 3 }
                 """;

    Assert.Equal(TokenKind.Terminator, Kinds(source)[^2]);
    Assert.Single(Kinds(source), k => k == TokenKind.Terminator);
  }

  // Inside ( and [ every newline is dropped, even after a token that could
  // end a statement. Inside { the normal rule applies again.
  [Theory]
  [InlineData("f(\n  a,\n  b\n)")]
  [InlineData("f(\n\n  a\n\n)")]
  [InlineData("(a\n++ b)")]
  [InlineData("[\n  1,\n  2\n]")]
  [InlineData("f([\n  1\n])")]
  public void NewlinesInsideParenthesesAndBrackets_AreDropped(string source)
  {
    Assert.Single(Kinds(source), k => k == TokenKind.Terminator);
    Assert.Equal(TokenKind.Terminator, Kinds(source)[^2]);
  }

  [Fact]
  public void BlockInsideParentheses_UsesTheNormalRuleAgain()
  {
    Assert.Equal(
      [
        TokenKind.Identifier, TokenKind.LeftParen, TokenKind.LeftBrace,
        TokenKind.Identifier, TokenKind.Terminator,
        TokenKind.Identifier, TokenKind.Terminator,
        TokenKind.RightBrace, TokenKind.RightParen, TokenKind.Terminator,
        TokenKind.EOF,
      ],
      Kinds("f({\n  a\n  b\n})"));
  }

  [Fact]
  public void ParenthesesInsideABlock_DropOnlyTheirOwnNewlines()
  {
    Assert.Equal(
      [
        TokenKind.LeftBrace,
        TokenKind.Identifier, TokenKind.LeftParen, TokenKind.Identifier, TokenKind.RightParen, TokenKind.Terminator,
        TokenKind.Identifier, TokenKind.Terminator,
        TokenKind.RightBrace, TokenKind.Terminator,
        TokenKind.EOF,
      ],
      Kinds("{\n  f(\n    a\n  )\n  b\n}"));
  }

  [Fact]
  public void AfterTheClosingParenthesis_NewlinesEndStatementsAgain()
  {
    Assert.Equal(
      [
        TokenKind.Identifier, TokenKind.LeftParen, TokenKind.Identifier, TokenKind.RightParen, TokenKind.Terminator,
        TokenKind.Identifier, TokenKind.Terminator,
        TokenKind.EOF,
      ],
      Kinds("f(\na\n)\nb"));
  }

  // The parser reports unbalanced brackets; this pass only has to survive them.
  [Theory]
  [InlineData(")\na")]
  [InlineData("]]\n}\na")]
  [InlineData("f(]\na")]
  public void UnbalancedBrackets_DoNotCrashAndNewlinesStillCount(string source)
  {
    Assert.Equal([TokenKind.Terminator, TokenKind.Identifier, TokenKind.Terminator, TokenKind.EOF],
      Kinds(source)[^4..]);
  }

  // Known downside of the stack: an unclosed ( drops every later newline, so
  // the rest of the file becomes one statement.
  [Fact]
  public void UnclosedParenthesis_DropsAllLaterNewlines()
  {
    Assert.Equal(
      [
        TokenKind.Identifier, TokenKind.LeftParen,
        TokenKind.Identifier, TokenKind.Identifier, TokenKind.Identifier,
        TokenKind.Terminator, TokenKind.EOF,
      ],
      Kinds("f(a\nb\nc"));
  }
}

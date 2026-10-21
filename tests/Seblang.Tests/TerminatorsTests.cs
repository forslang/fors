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
  [InlineData("continue")]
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
}

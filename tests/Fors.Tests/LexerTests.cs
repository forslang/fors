using Fors.Lexing;

namespace Fors.Tests;

// TokenKind is internal, so it can't appear in a public test method's
// signature. Theories pass kinds by name (nameof) and parse them instead.
public class LexerTests
{
  // Lexes source that must be free of errors.
  private static IReadOnlyList<Token> Lex(string source) => LexWithComments(source).Tokens;

  // Lexes source that must be free of errors, keeping the comment side list.
  private static LexerResult LexWithComments(string source)
  {
    var diagnostics = new DiagnosticBag();
    var result = new Lexer(source, diagnostics).Tokenize();
    Assert.Empty(diagnostics);
    return result;
  }

  private static (IReadOnlyList<Token> Tokens, Diagnostic[] Diagnostics) LexWithDiagnostics(string source)
  {
    var diagnostics = new DiagnosticBag();
    var tokens = new Lexer(source, diagnostics).Tokenize().Tokens;
    return (tokens, [.. diagnostics]);
  }

  private static TokenKind[] Kinds(string source) => [.. Lex(source).Select(t => t.Kind)];

  private static Position At(int index, int line, int column) => new(index, line, column);

  // A span that stays on one line. Spans end just past their last character.
  private static Span SpanAt(int index, int line, int column, int length) =>
    new(At(index, line, column), At(index + length, line, column + length));

  [Fact]
  public void EmptySource_ProducesOnlyEof()
  {
    Assert.Equal([new Token(TokenKind.EOF, "", null, SpanAt(0, 1, 1, 0))], Lex(""));
  }

  [Fact]
  public void Brackets_AreLexedAsOpeningAndClosingPairs()
  {
    Assert.Equal(
      [
        TokenKind.LeftParen, TokenKind.RightParen,
        TokenKind.LeftBracket, TokenKind.RightBracket,
        TokenKind.LeftBrace, TokenKind.RightBrace,
        TokenKind.EOF,
      ],
      Kinds("()[]{}"));
  }

  [Theory]
  [InlineData(">>", nameof(TokenKind.Pipe))]
  [InlineData(">=", nameof(TokenKind.GreaterEqual))]
  [InlineData(">", nameof(TokenKind.Greater))]
  [InlineData("<=", nameof(TokenKind.LessEqual))]
  [InlineData("<", nameof(TokenKind.Less))]
  [InlineData("->", nameof(TokenKind.Arrow))]
  [InlineData("-", nameof(TokenKind.Minus))]
  [InlineData("=>", nameof(TokenKind.FatArrow))]
  [InlineData("==", nameof(TokenKind.EqualEqual))]
  [InlineData("!=", nameof(TokenKind.BangEqual))]
  [InlineData("!", nameof(TokenKind.Bang))]
  [InlineData("&&", nameof(TokenKind.AmpAmp))]
  [InlineData("||", nameof(TokenKind.BarBar))]
  [InlineData("++", nameof(TokenKind.PlusPlus))]
  [InlineData("+", nameof(TokenKind.Plus))]
  [InlineData(".", nameof(TokenKind.Dot))]
  [InlineData("..", nameof(TokenKind.DotDot))]
  [InlineData("..=", nameof(TokenKind.DotDotEqual))]
  [InlineData("*", nameof(TokenKind.Star))]
  [InlineData("/", nameof(TokenKind.Slash))]
  [InlineData("%", nameof(TokenKind.Percent))]
  [InlineData(":", nameof(TokenKind.Colon))]
  [InlineData(",", nameof(TokenKind.Comma))]
  public void Operator_IsLexedAsOneToken(string source, string kind)
  {
    var tokens = Lex(source);

    Assert.Equal([Enum.Parse<TokenKind>(kind), TokenKind.EOF], tokens.Select(t => t.Kind));
    Assert.Equal(source, tokens[0].Text);
  }

  [Fact]
  public void InclusiveRange_AfterNumber_IsNotADecimalPoint()
  {
    Assert.Equal(
      [
        new Token(TokenKind.Int, "1", 1L, SpanAt(0, 1, 1, 1)),
        new Token(TokenKind.DotDotEqual, "..=", null, SpanAt(1, 1, 2, 3)),
        new Token(TokenKind.Identifier, "n", null, SpanAt(4, 1, 5, 1)),
        new Token(TokenKind.EOF, "", null, SpanAt(5, 1, 6, 0)),
      ],
      Lex("1..=n"));
  }

  // A single dot is field access, two make a range; the longest match wins.
  [Theory]
  [InlineData("a.b", new[] { "Identifier", "Dot", "Identifier" })]
  [InlineData("a..b", new[] { "Identifier", "DotDot", "Identifier" })]
  [InlineData("a..=b", new[] { "Identifier", "DotDotEqual", "Identifier" })]
  [InlineData("a...b", new[] { "Identifier", "DotDot", "Dot", "Identifier" })]
  [InlineData("a.b.c", new[] { "Identifier", "Dot", "Identifier", "Dot", "Identifier" })]
  [InlineData("1.5", new[] { "Float" })]
  [InlineData("1.x", new[] { "Int", "Dot", "Identifier" })]
  [InlineData("1..5", new[] { "Int", "DotDot", "Int" })]
  [InlineData("p.0.1", new[] { "Identifier", "Dot", "Int", "Dot", "Int" })]
  [InlineData("f(1).x", new[] { "Identifier", "LeftParen", "Int", "RightParen", "Dot", "Identifier" })]
  public void Dots_AreFieldAccessOrRanges(string source, string[] kinds)
  {
    Assert.Equal([.. kinds.Select(Enum.Parse<TokenKind>), TokenKind.EOF], Kinds(source));
  }

  [Fact]
  public void Dot_HasItsOwnOneCharacterSpan()
  {
    Assert.Equal(
      [
        new Token(TokenKind.Identifier, "strings", null, SpanAt(0, 1, 1, 7)),
        new Token(TokenKind.Dot, ".", null, SpanAt(7, 1, 8, 1)),
        new Token(TokenKind.Identifier, "split", null, SpanAt(8, 1, 9, 5)),
        new Token(TokenKind.EOF, "", null, SpanAt(13, 1, 14, 0)),
      ],
      Lex("strings.split"));
  }

  [Fact]
  public void FirstTokenOnEachLine_IsAtColumnOne()
  {
    Assert.Equal(
      [
        new Token(TokenKind.Identifier, "a", null, SpanAt(0, 1, 1, 1)),
        new Token(TokenKind.Newline, "\n", null, new(At(1, 1, 2), At(2, 2, 1))),
        new Token(TokenKind.Identifier, "b", null, SpanAt(2, 2, 1, 1)),
        new Token(TokenKind.EOF, "", null, SpanAt(3, 2, 2, 0)),
      ],
      Lex("a\nb"));
  }

  [Fact]
  public void WindowsLineEndings_CarriageReturnIsSkipped()
  {
    var tokens = Lex("a\r\nb");

    Assert.Equal([TokenKind.Identifier, TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF],
      tokens.Select(t => t.Kind));
    Assert.Equal(At(3, 2, 1), tokens[2].Span.Start);
  }

  [Fact]
  public void LastToken_WithoutTrailingNewline_IsKept()
  {
    Assert.Equal(
      [
        new Token(TokenKind.Identifier, "ab", null, SpanAt(0, 1, 1, 2)),
        new Token(TokenKind.EOF, "", null, SpanAt(2, 1, 3, 0)),
      ],
      Lex("ab"));
  }

  [Theory]
  [InlineData("fn", nameof(TokenKind.Fn))]
  [InlineData("for", nameof(TokenKind.For))]
  [InlineData("if", nameof(TokenKind.If))]
  [InlineData("else", nameof(TokenKind.Else))]
  [InlineData("while", nameof(TokenKind.While))]
  [InlineData("continue", nameof(TokenKind.Continue))]
  [InlineData("break", nameof(TokenKind.Break))]
  [InlineData("true", nameof(TokenKind.True))]
  [InlineData("false", nameof(TokenKind.False))]
  [InlineData("mut", nameof(TokenKind.Mut))]
  [InlineData("none", nameof(TokenKind.NoneKeyword))]
  [InlineData("then", nameof(TokenKind.Then))]
  [InlineData("use", nameof(TokenKind.Use))]
  [InlineData("user", nameof(TokenKind.Identifier))]
  [InlineData("None", nameof(TokenKind.Identifier))]
  [InlineData("nones", nameof(TokenKind.Identifier))]
  [InlineData("format", nameof(TokenKind.Identifier))]
  [InlineData("fizz_buzz2", nameof(TokenKind.Identifier))]
  [InlineData("_x", nameof(TokenKind.Identifier))]
  [InlineData("int", nameof(TokenKind.Identifier))]
  public void Word_IsKeywordOrIdentifier(string source, string kind)
  {
    var tokens = Lex(source);

    Assert.Equal([Enum.Parse<TokenKind>(kind), TokenKind.EOF], tokens.Select(t => t.Kind));
    Assert.Equal(source, tokens[0].Text);
  }

  [Fact]
  public void LargestInt_IsLexedWithItsValue()
  {
    var token = Lex("9223372036854775807")[0];

    Assert.Equal(TokenKind.Int, token.Kind);
    Assert.Equal(long.MaxValue, token.Value);
  }

  [Fact]
  public void IntTooLarge_IsReportedAndKeptAsIntWithValueZero()
  {
    var (tokens, diagnostics) = LexWithDiagnostics("x 9223372036854775809");

    var error = Assert.Single(diagnostics);
    Assert.Equal(SpanAt(2, 1, 3, 19), error.Span);
    Assert.Contains("too large", error.Message);
    Assert.Equal(new Token(TokenKind.Int, "9223372036854775809", 0L, SpanAt(2, 1, 3, 19)), tokens[1]);
  }

  // One past the largest int is the smallest after a minus, so the lexer
  // reads it as long.MinValue and the parser reports it anywhere else.
  [Fact]
  public void OnePastTheLargestInt_IsReadForTheParserToDecide()
  {
    var (tokens, diagnostics) = LexWithDiagnostics("9223372036854775808");

    Assert.Empty(diagnostics);
    Assert.Equal(long.MinValue, tokens[0].Value);
  }

  [Theory]
  [InlineData("\"Fizz\"", "Fizz")]
  [InlineData("\"\"", "")]
  [InlineData("\"a # not a comment\"", "a # not a comment")]
  public void String_TextKeepsQuotesAndValueDoesNot(string source, string value)
  {
    var token = Lex(source)[0];

    Assert.Equal(TokenKind.String, token.Kind);
    Assert.Equal(source, token.Text);
    Assert.Equal(value, token.Value);
  }

  [Fact]
  public void String_SpanIncludesTheQuotes()
  {
    Assert.Equal(SpanAt(2, 1, 3, 4), Lex("x \"ab\"")[1].Span);
  }

  [Theory]
  [InlineData("\"", "")]
  [InlineData("\"abc", "abc")]
  [InlineData("\"ab\nc", "ab")]
  public void UnterminatedString_IsReportedAndKeptAsStringToTheEndOfTheLine(string source, string value)
  {
    var (tokens, diagnostics) = LexWithDiagnostics(source);
    var span = SpanAt(0, 1, 1, value.Length + 1);

    var error = Assert.Single(diagnostics);
    Assert.Equal(span, error.Span);
    Assert.Contains("unterminated string", error.Message);
    Assert.Equal(new Token(TokenKind.String, "\"" + value, value, span), tokens[0]);
  }

  [Fact]
  public void UnterminatedString_KeepsTheNewlineAfterIt()
  {
    var (tokens, _) = LexWithDiagnostics("\"ab\nc");

    Assert.Equal(
      [TokenKind.String, TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF],
      tokens.Select(t => t.Kind));
  }

  [Fact]
  public void UnterminatedString_WithWindowsLineEnding_StopsBeforeTheCarriageReturn()
  {
    var (tokens, diagnostics) = LexWithDiagnostics("\"abc\r\nx");

    Assert.Equal(SpanAt(0, 1, 1, 4), Assert.Single(diagnostics).Span);
    Assert.Equal(new Token(TokenKind.String, "\"abc", "abc", SpanAt(0, 1, 1, 4)), tokens[0]);
    Assert.Equal([TokenKind.String, TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF],
      tokens.Select(t => t.Kind));
  }

  // Escape sequences become the real characters in the value, while Text
  // and the span keep the source as written.
  [Theory]
  [InlineData("\"a\\nb\"", "a\nb")]
  [InlineData("\"\\t\"", "\t")]
  [InlineData("\"\\r\"", "\r")]
  [InlineData("\"\\\\\"", "\\")]
  [InlineData("\"say \\\"hi\\\"\"", "say \"hi\"")]
  [InlineData("\"\\\"\\\"\"", "\"\"")]
  [InlineData("\"a\\\\\"", "a\\")]
  [InlineData("\"\\\\n\"", "\\n")]
  [InlineData("\"\\n\\n\"", "\n\n")]
  [InlineData("\"\\r\\n\"", "\r\n")]
  [InlineData("\"👋\\t日本\"", "👋\t日本")]
  public void Escape_BecomesTheCharacterInTheValue(string source, string value)
  {
    var token = Lex(source)[0];

    Assert.Equal(TokenKind.String, token.Kind);
    Assert.Equal(value, token.Value);
    Assert.Equal(source, token.Text);
    Assert.Equal(SpanAt(0, 1, 1, source.Length), token.Span);
  }

  [Fact]
  public void EscapedQuote_DoesNotEndTheString()
  {
    Assert.Equal([TokenKind.String, TokenKind.Identifier, TokenKind.EOF], Kinds("\"a\\\"b\" x"));
  }

  // An unknown escape is reported exactly where it is, and the string is
  // still a String token, so lexing goes on after it.
  [Theory]
  [InlineData("\"\\q\"", 1, "unknown escape sequence '\\q'")]
  [InlineData("\"ab\\x\"", 3, "unknown escape sequence '\\x'")]
  [InlineData("\"\\N\"", 1, "unknown escape sequence '\\N'")]
  [InlineData("\"\\ \"", 1, "unknown escape sequence '\\ '")]
  public void BadEscape_IsReportedAtTheEscape(string source, int index, string message)
  {
    var (tokens, diagnostics) = LexWithDiagnostics(source + " y");

    var error = Assert.Single(diagnostics);
    Assert.Equal(message, error.Message);
    Assert.Equal(SpanAt(index, 1, index + 1, 2), error.Span);
    Assert.Equal(new Token(TokenKind.String, source, tokens[0].Value, SpanAt(0, 1, 1, source.Length)), tokens[0]);
    Assert.Equal([TokenKind.String, TokenKind.Identifier, TokenKind.EOF], tokens.Select(t => t.Kind));
  }

  [Fact]
  public void SeveralBadEscapes_AreEachReported()
  {
    var (_, diagnostics) = LexWithDiagnostics("\"\\q ok \\n \\{ \\w\"");

    Assert.Equal([1, 13], diagnostics.Select(d => d.Span.Start.Index));
  }

  // A backslash right before the end of the line or the file escapes
  // nothing: the string is unterminated, and that is the only error.
  [Theory]
  [InlineData("\"abc\\")]
  [InlineData("\"abc\\\nx")]
  [InlineData("\"abc\\\r\nx")]
  [InlineData("\"\\\"")]
  [InlineData("\"\\\"\nx")]
  [InlineData("\"a\\tb")]
  public void BackslashAtTheEnd_LeavesOnlyAnUnterminatedString(string source)
  {
    var (tokens, diagnostics) = LexWithDiagnostics(source);

    Assert.Contains("unterminated string", Assert.Single(diagnostics).Message);
    Assert.Equal(TokenKind.String, tokens[0].Kind);
    Assert.Equal(1, tokens[0].Span.End.Line);
  }

  // The line break after an unterminated string stays a token of its own,
  // escaped backslash or not.
  [Fact]
  public void BackslashAtTheEnd_KeepsTheNewlineAfterIt()
  {
    var (tokens, _) = LexWithDiagnostics("\"abc\\\nx");

    Assert.Equal(
      [TokenKind.String, TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF],
      tokens.Select(t => t.Kind));
  }

  [Fact]
  public void Comment_ProducesNoTokenButKeepsTheNewline()
  {
    Assert.Equal(
      [TokenKind.Identifier, TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF],
      Kinds("a # comment >> \"x\n b"));
  }

  [Fact]
  public void Comment_OnLastLineWithoutNewline_IsSkipped()
  {
    Assert.Equal([TokenKind.Identifier, TokenKind.EOF], Kinds("a # comment"));
  }

  [Fact]
  public void Comment_IsKeptInTheSideListWithHashAndWithoutNewline()
  {
    var comment = Assert.Single(LexWithComments("a # note\nb").Comments);

    Assert.Equal(new Token(TokenKind.Comment, "# note", null, SpanAt(2, 1, 3, 6)), comment);
  }

  [Theory]
  [InlineData("# end", "# end")]
  [InlineData("x # end", "# end")]
  [InlineData("#", "#")]
  [InlineData("#\n", "#")]
  public void Comment_TextRunsToTheEndOfTheLine(string source, string text)
  {
    Assert.Equal(text, Assert.Single(LexWithComments(source).Comments).Text);
  }

  [Fact]
  public void Comments_AreKeptInSourceOrder()
  {
    var result = LexWithComments("# one\nx # two\n\n# three");

    Assert.Equal(["# one", "# two", "# three"], result.Comments.Select(c => c.Text));
    Assert.DoesNotContain(TokenKind.Comment, result.Tokens.Select(t => t.Kind));
  }

  [Fact]
  public void HashInsideAString_IsNotAComment()
  {
    Assert.Empty(LexWithComments("\"a # b\"").Comments);
  }

  [Fact]
  public void Comment_WithWindowsLineEnding_StopsBeforeTheCarriageReturn()
  {
    var result = LexWithComments("# note\r\nx");

    Assert.Equal(SpanAt(0, 1, 1, 6), Assert.Single(result.Comments).Span);
    Assert.Equal([TokenKind.Newline, TokenKind.Identifier, TokenKind.EOF], result.Tokens.Select(t => t.Kind));
  }

  [Fact]
  public void SpacesAndTabs_AreSkipped()
  {
    Assert.Equal([TokenKind.Identifier, TokenKind.Identifier, TokenKind.EOF], Kinds(" \ta \t b\t"));
  }

  [Theory]
  [InlineData("x &", "'&&'")]
  [InlineData("x ~", "'~'")]
  [InlineData("x $", "'$'")]
  public void UnexpectedCharacter_IsReportedWithHintAndBecomesAnErrorToken(string source, string expectedInMessage)
  {
    var (tokens, diagnostics) = LexWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal(SpanAt(2, 1, 3, 1), error.Span);
    Assert.Contains(expectedInMessage, error.Message);
    Assert.Equal(new Token(TokenKind.Error, source[2..], null, SpanAt(2, 1, 3, 1)), tokens[1]);
  }

  [Fact]
  public void ALoneBar_IsAToken()
  {
    var (tokens, diagnostics) = LexWithDiagnostics("A | B || C");

    Assert.Empty(diagnostics);
    Assert.Equal(
      [TokenKind.Identifier, TokenKind.Bar, TokenKind.Identifier, TokenKind.BarBar, TokenKind.Identifier, TokenKind.EOF],
      tokens.Select(t => t.Kind));
  }

  [Fact]
  public void Errors_AreAllReportedAndLexingContinues()
  {
    var (tokens, diagnostics) = LexWithDiagnostics("~ x $\n\"y");

    Assert.Equal([SpanAt(0, 1, 1, 1), SpanAt(4, 1, 5, 1), SpanAt(6, 2, 1, 2)], diagnostics.Select(d => d.Span));
    Assert.Equal(
      [TokenKind.Error, TokenKind.Identifier, TokenKind.Error, TokenKind.Newline, TokenKind.String, TokenKind.EOF],
      tokens.Select(t => t.Kind));
  }
}

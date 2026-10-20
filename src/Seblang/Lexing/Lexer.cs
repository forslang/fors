namespace Seblang.Lexing;

internal class Lexer(string source)
{
  private readonly string _source = source;

  private int _current;

  private int _line = 1;

  private int _column = 1;

  private List<Token> _tokens = [];

  private Position _tokenStart = new(0, 1, 1);

  public IReadOnlyList<Token> Tokenize()
  {
    while (!IsAtEnd)
    {
      _tokenStart = new(_current, _line, _column);
      var c = Advance();
      switch (c)
      {
        case ' ':
        case '\t':
        case '\r':
          break;
        case '\n':
          AddToken(TokenKind.Newline);
          break;
        case '(':
          AddToken(TokenKind.LeftParen);
          break;
        case ')':
          AddToken(TokenKind.RightParen);
          break;
        case '{':
          AddToken(TokenKind.LeftBrace);
          break;
        case '}':
          AddToken(TokenKind.RightBrace);
          break;
        case '[':
          AddToken(TokenKind.LeftBracket);
          break;
        case ']':
          AddToken(TokenKind.RightBracket);
          break;
        case ':':
          AddToken(TokenKind.Colon);
          break;
        case ',':
          AddToken(TokenKind.Comma);
          break;
        case '%':
          AddToken(TokenKind.Percent);
          break;
        case '+':
          AddToken(TokenKind.Plus);
          break;
        case '*':
          AddToken(TokenKind.Star);
          break;
        case '/':
          AddToken(TokenKind.Slash);
          break;
        case '>':
          if (Match('>')) AddToken(TokenKind.Pipe);
          else if (Match('=')) AddToken(TokenKind.GreaterEqual);
          else AddToken(TokenKind.Greater);
          break;
        case '<':
          if (Match('=')) AddToken(TokenKind.LessEqual);
          else AddToken(TokenKind.Less);
          break;
        case '-':
          if (Match('>')) AddToken(TokenKind.Arrow);
          else AddToken(TokenKind.Minus);
          break;
        case '!':
          if (Match('=')) AddToken(TokenKind.BangEqual);
          else AddToken(TokenKind.Bang);
          break;
        case '=':
          if (Match('=')) AddToken(TokenKind.EqualEqual);
          else throw new Exception();
          break;
        case '&':
          if (Match('&')) AddToken(TokenKind.AmpAmp);
          else throw new Exception();
          break;
        case '|':
          if (Match('|')) AddToken(TokenKind.BarBar);
          else throw new Exception();
          break;
        case '.':
          if (Match('.'))
          {
            if (Match('=')) AddToken(TokenKind.DotDotEqual);
            else AddToken(TokenKind.DotDot);
          }
          else throw new LexerException("unexpected character");
          break;


        default:
          throw new LexerException("unexpected character");
      }
    }

    return [.. _tokens];
  }

  private bool IsAtEnd => _current >= _source.Length;

  private char Peek() => IsAtEnd ? '\0' : _source[_current];

  private char PeekNext() => _current + 1 >= _source.Length ? '\0' : _source[_current + 1];

  private void AddToken(TokenKind kind, object? value = null)
  {
    _tokens.Add(new(kind, _source[_tokenStart.Index.._current], value, _tokenStart));
  }

  private char Advance()
  {
    var c = Peek();
    _current++;
    switch (c)
    {
      case '\n':
        _line++;
        _column = 1;
        return c;
      default:
        _column++;
        return c;
    }
  }

  private bool Match(char expected)
  {
    if (IsAtEnd) return false;
    if (Peek() != expected) return false;
    Advance();
    return true;
  }
}

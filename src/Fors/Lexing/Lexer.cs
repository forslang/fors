using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Fors.Lexing;

// file, when given, is stamped into every position, so a module's tokens
// (and the errors and code made from them) know which file they are in.
internal class Lexer(string source, DiagnosticBag diagnostics, string? file = null)
{
  private readonly string _source = source;

  private readonly string? _file = file;

  private readonly DiagnosticBag _diagnostics = diagnostics;

  private int _current;

  private int _line = 1;

  private int _column = 1;

  private readonly List<Token> _tokens = [];

  // For each interpolation the lexer is inside, innermost last, how many
  // braces of its expression are open, so the `}` that ends it is found
  // even with a block inside (`"{if a { 1 } else { 2 }}"`).
  private readonly Stack<int> _interpolations = new();

  private readonly List<Token> _comments = [];

  private Position _tokenStart = new(0, 1, 1) { File = file };

  internal static readonly FrozenDictionary<string, TokenKind> Keywords = new Dictionary<string, TokenKind>()
  {
    { "fn", TokenKind.Fn },
    { "for", TokenKind.For },
    { "if", TokenKind.If },
    { "else", TokenKind.Else },
    { "while", TokenKind.While },
    { "continue", TokenKind.Continue },
    { "break", TokenKind.Break },
    { "return", TokenKind.Return },
    { "true", TokenKind.True },
    { "false", TokenKind.False },
    { "mut", TokenKind.Mut },
    { "none", TokenKind.NoneKeyword },
    { "then", TokenKind.Then },
    { "use", TokenKind.Use },
    { "native", TokenKind.Native },
    { "struct", TokenKind.Struct },
    { "with", TokenKind.With },
    { "pub", TokenKind.Pub },
    { "enum", TokenKind.Enum },
    { "match", TokenKind.Match },
    { "trait", TokenKind.Trait },
    { "impl", TokenKind.Impl }
  }.ToFrozenDictionary();

  public LexerResult Tokenize()
  {
    while (!IsAtEnd)
    {
      _tokenStart = CurrentPosition;
      var c = Advance();
      switch (c)
      {
        case ' ':
        case '\t':
        case '\r':
          break;
        case '#':
          ReadComment();
          break;
        case '\n':
          EndOpenInterpolations();
          AddToken(TokenKind.Newline);
          break;
        case '(':
          AddToken(TokenKind.LeftParen);
          break;
        case ')':
          AddToken(TokenKind.RightParen);
          break;
        case '{':
          if (_interpolations.Count > 0)
          {
            _interpolations.Push(_interpolations.Pop() + 1);
          }

          AddToken(TokenKind.LeftBrace);
          break;
        case '}':
          if (_interpolations.TryPeek(out var open))
          {
            _interpolations.Pop();
            if (open == 0)
            {
              ReadString(continuation: true);
              break;
            }

            _interpolations.Push(open - 1);
          }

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
          if (Match('+')) AddToken(TokenKind.PlusPlus);
          else AddToken(TokenKind.Plus);
          break;
        case '*':
          AddToken(TokenKind.Star);
          break;
        case '/':
          AddToken(TokenKind.Slash);
          break;
        case '?':
          if (Match('?'))
          {
            AddToken(TokenKind.QuestionQuestion);
          }
          else if (Peek() == '>' && _current + 1 < _source.Length && _source[_current + 1] == '>')
          {
            _ = Advance();
            _ = Advance();
            AddToken(TokenKind.QuestionPipe);
          }
          else
          {
            AddToken(TokenKind.Question);
          }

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
          else if (Match('>')) AddToken(TokenKind.FatArrow);
          else AddToken(TokenKind.Equal);
          break;
        case '&':
          if (Match('&')) AddToken(TokenKind.AmpAmp);
          else ReportError("unexpected '&' (did you mean '&&'?)");
          break;
        case '|':
          if (Match('|')) AddToken(TokenKind.BarBar);
          else ReportError("unexpected '|' (did you mean '||'?)");
          break;
        case '.':
          if (Match('.'))
          {
            if (Match('=')) AddToken(TokenKind.DotDotEqual);
            else AddToken(TokenKind.DotDot);
          }
          else AddToken(TokenKind.Dot);

          break;
        case '"':
          ReadString();
          break;
        default:
          if (char.IsAsciiDigit(c))
          {
            ReadNumber();
            break;
          }

          if (char.IsAsciiLetter(c) || c == '_')
          {
            ReadWord();
            break;
          }

          // A character outside the BMP (an emoji) is two UTF-16 units,
          // reported as one.
          if (char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek()))
          {
            var low = Advance();
            ReportError($"unexpected character '{c}{low}'");
            break;
          }

          ReportError($"unexpected character '{c}'");
          break;
      }
    }

    _tokenStart = CurrentPosition;
    EndOpenInterpolations();
    AddToken(TokenKind.EOF);
    return new LexerResult([.. _tokens], [.. _comments]);
  }

  private bool IsAtEnd => _current >= _source.Length;

  private char Peek() => IsAtEnd ? '\0' : _source[_current];

  private Position CurrentPosition => new(_current, _line, _column) { File = _file };

  private void AddToken(TokenKind kind, object? value = null)
  {
    var token = new Token(kind, _source[_tokenStart.Index.._current], value, new(_tokenStart, CurrentPosition));
    (kind == TokenKind.Comment ? _comments : _tokens).Add(token);
  }

  // Reads a string up to its closing quote, or up to a `{` that starts an
  // interpolation; a continuation starts after the `}` that ended one.
  private void ReadString(bool continuation = false)
  {
    var builder = new StringBuilder();
    while (Peek() != '"' && Peek() != '\n' && Peek() != '\r' && !IsAtEnd)
    {
      var escapeStart = CurrentPosition;
      var c = Advance();
      if (c == '{')
      {
        AddToken(continuation ? TokenKind.StringMiddle : TokenKind.StringStart, builder.ToString());
        _interpolations.Push(0);
        return;
      }

      if (c == '\\')
      {
        if (Match('n'))
        {
          builder.Append('\n');
        }
        else if (Match('t'))
        {
          builder.Append('\t');
        }
        else if (Match('\\'))
        {
          builder.Append('\\');
        }
        else if (Match('"'))
        {
          builder.Append('"');
        }
        else if (Match('r'))
        {
          builder.Append('\r');
        }
        else
        {
          if (Peek() == '\n' || Peek() == '\r' || IsAtEnd)
          {
            continue;
          }

          if (Match('{'))
          {
            builder.Append('{');
            continue;
          }

          if (Match('}'))
          {
            builder.Append('}');
            continue;
          }

          var unknown = Advance().ToString();
          if (char.IsHighSurrogate(unknown[0]) && char.IsLowSurrogate(Peek()))
          {
            unknown += Advance();
          }

          _diagnostics.Report($"unknown escape sequence '\\{unknown}'", new Span(escapeStart, CurrentPosition));
        }
      }
      else
      {
        builder.Append(c);
      }
    }

    if (Peek() == '\n' || Peek() == '\r' || IsAtEnd)
    {
      _unterminatedLine = _tokenStart.Line;
      ReportError("unterminated string", continuation ? TokenKind.StringEnd : TokenKind.String,
        _source[(_tokenStart.Index + 1).._current]);
      return;
    }

    // consume the closing "
    _ = Advance();
    AddToken(continuation ? TokenKind.StringEnd : TokenKind.String, builder.ToString());
  }

  // A line break or the end of the file inside an interpolation: strings
  // stay on one line, so each open one is reported once and closed with an
  // empty StringEnd, which keeps the parser from reporting it again.
  // The line of the last string reported as unterminated.
  private int _unterminatedLine = -1;

  private void EndOpenInterpolations()
  {
    if (_interpolations.Count == 0)
    {
      return;
    }

    var at = _tokenStart;
    // A string opened inside the interpolation and left open was reported
    // on this line already.
    if (_unterminatedLine != at.Line)
    {
      _diagnostics.Report("unterminated string", Span.Empty(at));
    }

    while (_interpolations.Count > 0)
    {
      _interpolations.Pop();
      _tokens.Add(new Token(TokenKind.StringEnd, "", "", Span.Empty(at)));
    }
  }

  private void ReadNumber()
  {
    ReadDigits();

    // A float has a fraction, an exponent or both: 1.5, 1e9, 2.5e-3. The
    // point needs a digit after it, so 1..5 stays a range and 1.x a field;
    // right after a dot a number is a tuple's item, so pair.0.1 is two
    // steps rather than pair.(0.1).
    // (A dot can end a line, `t.` then `0.5` on the next, so line breaks
    // are looked past.)
    var afterDot = _tokens.LastOrDefault(t => t.Kind != TokenKind.Newline)?.Kind == TokenKind.Dot;
    var isFloat = false;
    if (!afterDot && Peek() == '.' && char.IsAsciiDigit(PeekAt(1)))
    {
      _ = Advance();
      ReadDigits();
      isFloat = true;
    }

    if (!afterDot && Peek() is 'e' or 'E'
                  && (char.IsAsciiDigit(PeekAt(1)) || (PeekAt(1) is '+' or '-' && char.IsAsciiDigit(PeekAt(2)))))
    {
      _ = Advance();
      if (Peek() is '+' or '-')
      {
        _ = Advance();
      }

      ReadDigits();
      isFloat = true;
    }

    if (isFloat)
    {
      // Floats are 64-bit IEEE doubles; the value is a double, 0 for one
      // too large to be finite.
      var number = double.Parse(_source[_tokenStart.Index.._current], NumberStyles.Float, CultureInfo.InvariantCulture);
      if (double.IsFinite(number))
      {
        AddToken(TokenKind.Float, number);
      }
      else
      {
        ReportError("number too large for a float", TokenKind.Float, 0.0);
      }

      return;
    }

    // Ints are 64 bits; the value is a long, even for a number too large.
    // One past the largest is read as long.MinValue, unreported: after a
    // minus it is the smallest int, and the parser reports it anywhere else.
    if (long.TryParse(_source[_tokenStart.Index.._current], out var val))
    {
      AddToken(TokenKind.Int, val);
    }
    else if (_source[_tokenStart.Index.._current].TrimStart('0') == "9223372036854775808")
    {
      AddToken(TokenKind.Int, long.MinValue);
    }
    else
    {
      ReportError($"number too large, max is {long.MaxValue}", TokenKind.Int, 0L);
    }
  }

  private void ReadDigits()
  {
    while (char.IsAsciiDigit(Peek()))
    {
      _ = Advance();
    }
  }

  private char PeekAt(int offset) =>
    _current + offset < _source.Length ? _source[_current + offset] : '\0';

  private void ReadWord()
  {
    while (char.IsAsciiLetter(Peek()) || char.IsAsciiDigit(Peek()) || Peek() == '_')
    {
      _ = Advance();
    }

    var word = _source[_tokenStart.Index.._current];
    if (Keywords.TryGetValue(word, out var kind))
    {
      AddToken(kind);
    }
    else
    {
      AddToken(TokenKind.Identifier);
    }
  }

  // To the end of the line: a `\n`, or a `\r\n` without the `\r`. A lone
  // `\r` stays in the comment, since lines are counted at `\n` only, so
  // that a second `#` after it isn't a second comment on the same line.
  private void ReadComment()
  {
    while (Peek() != '\n' && !(Peek() == '\r' && _current + 1 < _source.Length && _source[_current + 1] == '\n') && !IsAtEnd)
    {
      _ = Advance();
    }

    AddToken(TokenKind.Comment);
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
    _ = Advance();
    return true;
  }

  private void ReportError(string message, TokenKind kind = TokenKind.Error, object? value = null)
  {
    _diagnostics.Report(message, new(_tokenStart, CurrentPosition));
    AddToken(kind, value);
  }
}

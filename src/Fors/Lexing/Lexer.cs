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

  // For each of those interpolations, the `"""` text it is inside, or null
  // in an ordinary one, so the text goes on in the right way after its `}`.
  private readonly Stack<TextBlock?> _interpolationBlocks = new();

  // A `"""` text: where its content ends (the line break before the closing
  // line), where the closing `"""` starts, and the indentation before it,
  // which every line of the content loses.
  private sealed record TextBlock(int End, int Close, string Indent);

  private readonly List<Token> _comments = [];

  // Where the current token starts, kept as numbers: the lexer starts a
  // token at every character, spaces included, and makes it a Position only
  // for a token or a diagnostic.
  private (int Index, int Line, int Column) _start = (0, 1, 1);

  private Position TokenStart => new(_start.Index, _start.Line, _start.Column) { File = _file };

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
    { "impl", TokenKind.Impl },
    { "comptime", TokenKind.Comptime }
  }.ToFrozenDictionary();

  // Looked up without making a string of each word first.
  private static readonly FrozenDictionary<string, TokenKind>.AlternateLookup<ReadOnlySpan<char>> KeywordsBySpan =
    Keywords.GetAlternateLookup<ReadOnlySpan<char>>();

  public LexerResult Tokenize()
  {
    while (!IsAtEnd)
    {
      _start = (_current, _line, _column);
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
        case '@':
          AddToken(TokenKind.At);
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
              if (_interpolationBlocks.Pop() is { } block)
              {
                ReadTextBlock(block, continuation: true);
              }
              else
              {
                ReadString(continuation: true);
              }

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
          else AddToken(TokenKind.Bar);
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
          if (Peek() == '"' && PeekAt(1) == '"')
          {
            _ = Advance();
            _ = Advance();
            ReadTextBlock();
          }
          else
          {
            ReadString();
          }

          break;
        default:
          if (char.IsAsciiDigit(c))
          {
            ReadNumber();
            break;
          }

          // `r"…"` and `r"""…"""`: raw text, where `\` and `{` are
          // characters like any other
          if (c == 'r' && Peek() == '"')
          {
            _ = Advance();
            if (Peek() == '"' && PeekAt(1) == '"')
            {
              _ = Advance();
              _ = Advance();
              ReadTextBlock(raw: true);
            }
            else
            {
              ReadString(raw: true);
            }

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

    _start = (_current, _line, _column);
    EndOpenInterpolations();
    AddToken(TokenKind.EOF);
    return new LexerResult([.. _tokens], [.. _comments]);
  }

  private bool IsAtEnd => _current >= _source.Length;

  private char Peek() => IsAtEnd ? '\0' : _source[_current];

  private Position CurrentPosition => new(_current, _line, _column) { File = _file };

  private void AddToken(TokenKind kind, object? value = null)
  {
    var token = new Token(kind, _source[_start.Index.._current], value, new(TokenStart, CurrentPosition));
    (kind == TokenKind.Comment ? _comments : _tokens).Add(token);
  }

  // Reads a string up to its closing quote, or up to a `{` that starts an
  // interpolation; a continuation starts after the `}` that ended one. A
  // raw string has neither escapes nor interpolations, so it can't hold a
  // quote.
  private void ReadString(bool continuation = false, bool raw = false)
  {
    var builder = new StringBuilder();
    while (Peek() != '"' && Peek() != '\n' && Peek() != '\r' && !IsAtEnd)
    {
      var escapeStart = CurrentPosition;
      var c = Advance();
      if (raw)
      {
        builder.Append(c);
        continue;
      }

      if (c == '{')
      {
        AddToken(continuation ? TokenKind.StringMiddle : TokenKind.StringStart, builder.ToString());
        _interpolations.Push(0);
        _interpolationBlocks.Push(null);
        return;
      }

      if (c == '\\')
      {
        if (Peek() == '\n' || Peek() == '\r' || IsAtEnd)
        {
          continue;
        }

        ReadEscape(builder, escapeStart);
      }
      else
      {
        builder.Append(c);
      }
    }

    if (Peek() == '\n' || Peek() == '\r' || IsAtEnd)
    {
      _unterminatedLine = _start.Line;
      ReportError("unterminated string", continuation ? TokenKind.StringEnd : TokenKind.String,
        _source[(_start.Index + 1).._current]);
      return;
    }

    // consume the closing "
    _ = Advance();
    AddToken(continuation ? TokenKind.StringEnd : TokenKind.String, builder.ToString());
  }

  // The character after a backslash (already read): what it stands for.
  private void ReadEscape(StringBuilder builder, Position escapeStart)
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
    else if (Match('{'))
    {
      builder.Append('{');
    }
    else if (Match('}'))
    {
      builder.Append('}');
    }
    else
    {
      var unknown = Advance().ToString();
      if (char.IsHighSurrogate(unknown[0]) && char.IsLowSurrogate(Peek()))
      {
        unknown += Advance();
      }

      _diagnostics.Report($"unknown escape sequence '\\{unknown}'", new Span(escapeStart, CurrentPosition));
    }
  }

  // A `"""` text, as Swift's: `"""` ends its line, the content follows on
  // the lines after it, and the closing `"""` stands on a line of its own;
  // the closing line's indentation is taken off every line, so the text can
  // be indented with the code, and the line break before the closing line
  // isn't part of it. Escapes and `{…}` work as in ordinary text; a `\` at
  // the end of a line joins it to the next. Line breaks are `\n`, also in a
  // file written with `\r\n`. A continuation goes on after the `}` of an
  // interpolation, in the middle of a line.
  private void ReadTextBlock(TextBlock? block = null, bool continuation = false, bool raw = false)
  {
    var atLineStart = false;
    if (block is null)
    {
      var lineEnd = _source.IndexOf('\n', _current) is var end and >= 0 ? end : _source.Length;
      if (_source[_current..lineEnd].Trim() != "")
      {
        var start = _current + (_source[_current..lineEnd].Length - _source[_current..lineEnd].TrimStart().Length);
        _diagnostics.Report("a \"\"\" text starts on the line after the \"\"\"",
          new Span(PositionAt(start), PositionAt(lineEnd > 0 && _source[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd)));
      }

      block = FindTextBlockEnd(lineEnd);
      if (block is null)
      {
        while (!IsAtEnd)
        {
          _ = Advance();
        }

        ReportError("this \"\"\" text has no closing \"\"\" on a line of its own", TokenKind.String, "");
        return;
      }

      while (_current <= lineEnd && _current < block.Close)
      {
        _ = Advance();
      }

      atLineStart = true;
    }

    var builder = new StringBuilder();
    while (_current < block.End)
    {
      if (atLineStart)
      {
        atLineStart = false;
        StripIndent(block);
        continue;
      }

      var escapeStart = CurrentPosition;
      var c = Advance();
      if (c == '\r' && Peek() == '\n')
      {
        continue;
      }

      if (c == '\n')
      {
        builder.Append('\n');
        atLineStart = true;
        continue;
      }

      if (raw)
      {
        builder.Append(c);
        continue;
      }

      if (c == '{')
      {
        AddToken(continuation ? TokenKind.StringMiddle : TokenKind.StringStart, builder.ToString());
        _interpolations.Push(0);
        _interpolationBlocks.Push(block);
        return;
      }

      if (c == '\\')
      {
        if (Peek() == '\n' || (Peek() == '\r' && PeekAt(1) == '\n'))
        {
          // joins the line to the next
          _ = Match('\r');
          _ = Advance();
          atLineStart = true;
          continue;
        }

        ReadEscape(builder, escapeStart);
        continue;
      }

      builder.Append(c);
    }

    // past the line break, the closing line's indentation and the `"""`
    while (_current < block.Close + 3)
    {
      _ = Advance();
    }

    AddToken(continuation ? TokenKind.StringEnd : TokenKind.String, builder.ToString());
  }

  // The closing `"""`: the first line after the opening one that holds
  // nothing but indentation before a `"""`.
  private TextBlock? FindTextBlockEnd(int openingLineEnd)
  {
    var lineStart = openingLineEnd + 1;
    while (lineStart <= _source.Length)
    {
      var first = lineStart;
      while (first < _source.Length && _source[first] is ' ' or '\t')
      {
        first++;
      }

      if (_source.AsSpan(first).StartsWith("\"\"\""))
      {
        var end = lineStart - 1;
        if (end > openingLineEnd && _source[end - 1] == '\r')
        {
          end--;
        }

        return new TextBlock(Math.Max(end, openingLineEnd), first, _source[lineStart..first]);
      }

      var next = _source.IndexOf('\n', lineStart);
      if (next < 0)
      {
        return null;
      }

      lineStart = next + 1;
    }

    return null;
  }

  // At the start of a content line: its share of the closing line's
  // indentation is skipped. A line holding only spaces needs none; one
  // indented less is an error, and loses what indentation it has.
  private void StripIndent(TextBlock block)
  {
    var lineEnd = _source.IndexOf('\n', _current) is var end and >= 0 ? end : _source.Length;
    if (_source[_current..lineEnd].Trim() == "")
    {
      while (_current < block.End && Peek() is ' ' or '\t')
      {
        _ = Advance();
      }

      return;
    }

    if (_source.AsSpan(_current).StartsWith(block.Indent))
    {
      for (var i = 0; i < block.Indent.Length; i++)
      {
        _ = Advance();
      }

      return;
    }

    var start = CurrentPosition;
    while (Peek() is ' ' or '\t')
    {
      _ = Advance();
    }

    _diagnostics.Report("this line is indented less than the closing \"\"\"",
      new Span(start, CurrentPosition.Index == start.Index ? PositionAt(_current + 1) : CurrentPosition));
  }

  // The position of a place on the current line or after it, counted from
  // the current one.
  private Position PositionAt(int index)
  {
    var (line, column) = (_line, _column);
    for (var i = _current; i < index; i++)
    {
      if (_source[i] == '\n')
      {
        line++;
        column = 1;
      }
      else
      {
        column++;
      }
    }

    return new Position(index, line, column) { File = _file };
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

    var at = TokenStart;
    // A string opened inside the interpolation and left open was reported
    // on this line already.
    if (_unterminatedLine != at.Line)
    {
      _diagnostics.Report("unterminated string", Span.Empty(at));
    }

    _interpolationBlocks.Clear();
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
      var number = double.Parse(_source[_start.Index.._current], NumberStyles.Float, CultureInfo.InvariantCulture);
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
    if (long.TryParse(_source[_start.Index.._current], out var val))
    {
      AddToken(TokenKind.Int, val);
    }
    else if (_source[_start.Index.._current].TrimStart('0') == "9223372036854775808")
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

    if (KeywordsBySpan.TryGetValue(_source.AsSpan(_start.Index, _current - _start.Index), out var kind))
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
    _diagnostics.Report(message, new(TokenStart, CurrentPosition));
    AddToken(kind, value);
  }
}

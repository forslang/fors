namespace Fors.Lexing;

static internal class Terminators
{
  public static IReadOnlyList<Token> Insert(IReadOnlyList<Token> tokens)
  {
    var result = new List<Token>();
    var stack = new Stack<TokenKind>();
    var i = 0;
    while (i < tokens.Count)
    {
      var t = tokens[i];
      if (t.Kind != TokenKind.Newline)
      {
        if (t.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
        {
          stack.Push(t.Kind);
        }
        else if (t.Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
        {
          stack.TryPop(out _);
        }

        if (t.Kind is TokenKind.EOF && result.Count != 0 && EndsStatement(result[^1].Kind))
        {
          result.Add(t with { Kind = TokenKind.Terminator });
        }

        result.Add(t);
        i++;
        continue;
      }

      var j = i + 1;
      if (stack.TryPeek(out var kind) && kind is TokenKind.LeftParen or TokenKind.LeftBracket)
      {
        i = j;
        continue;
      }

      while (j < tokens.Count && tokens[j].Kind is TokenKind.Newline)
      {
        j++;
      }

      var prev = result.Count > 0 ? result[^1] : null;
      var next = tokens[j];
      if (prev != null && EndsStatement(prev.Kind) && !ContinuesLine(next.Kind))
      {
        result.Add(t with { Kind = TokenKind.Terminator });
      }

      i = j;
    }

    return [.. result];
  }

  private static bool EndsStatement(TokenKind kind)
  {
    return kind switch
    {
      TokenKind.Identifier => true,
      TokenKind.Int => true,
      TokenKind.Float => true,
      TokenKind.String => true,
      TokenKind.StringEnd => true,
      TokenKind.Question => true,
      TokenKind.True => true,
      TokenKind.False => true,
      TokenKind.NoneKeyword => true,
      TokenKind.Continue => true,
      TokenKind.Break => true,
      TokenKind.Return => true,
      TokenKind.RightParen => true,
      TokenKind.RightBracket => true,
      TokenKind.RightBrace => true,
      // `1..`, an endless range, can end a line (so a range's end goes on the
      // line of its `..`)
      TokenKind.DotDot => true,
      TokenKind.Error => true,
      _ => false,
    };
  }

  private static bool ContinuesLine(TokenKind kind)
  {
    return kind switch
    {
      TokenKind.Pipe => true,
      TokenKind.QuestionPipe => true,
      TokenKind.QuestionQuestion => true,
      TokenKind.Arrow => true,
      TokenKind.FatArrow => true,
      TokenKind.Else => true,
      // a match arm's next alternative: `(Get, [])` then `| (Head, [])`
      TokenKind.Bar => true,
      _ => false,
    };
  }
}

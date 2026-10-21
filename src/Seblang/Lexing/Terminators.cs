namespace Seblang.Lexing;

static internal class Terminators
{
  public static IReadOnlyList<Token> Insert(IReadOnlyList<Token> tokens)
  {
    var result = new List<Token>();
    var i = 0;
    while (i < tokens.Count)
    {
      var t = tokens[i];
      if (t.Kind != TokenKind.Newline)
      {
        if (t.Kind is TokenKind.EOF && result.Count != 0 && EndsStatement(result[^1].Kind))
        {
          result.Add(t with { Kind = TokenKind.Terminator });
        }

        result.Add(t);
        i++;
        continue;
      }

      var j = i + 1;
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
      TokenKind.String => true,
      TokenKind.True => true,
      TokenKind.False => true,
      TokenKind.Continue => true,
      TokenKind.RightParen => true,
      TokenKind.RightBracket => true,
      TokenKind.RightBrace => true,
      TokenKind.Error => true,
      _ => false,
    };
  }

  private static bool ContinuesLine(TokenKind kind)
  {
    return kind switch
    {
      TokenKind.Pipe => true,
      TokenKind.Arrow => true,
      TokenKind.FatArrow => true,
      TokenKind.Else => true,
      _ => false,
    };
  }
}

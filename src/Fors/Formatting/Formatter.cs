using System.Text;
using Fors.Lexing;

namespace Fors.Formatting;

// Formats a file from its tokens, as gofmt does: every line break stays
// where it was written (so the newline rule can't give the program another
// meaning), and only what is around the tokens changes: indentation (two
// spaces per open bracket, one more for a line that continues a flow with
// `>>`, `->`, `=>`, `?>>` or `??`, or follows a line ending in `=`), the spaces between tokens on a line,
// blank lines (at most one, none at the start or end of the file or a
// block) and trailing whitespace. Comments come back from the lexer's side
// list; trailing comments on neighbouring lines are aligned. Tokens are
// written with their source text, so strings keep their escapes. The one
// change of order: `use` lines are sorted, since a `use` applies to the
// whole file wherever it stands.
internal sealed class Formatter(string source, IReadOnlyList<Token> tokens, IReadOnlyList<Token> comments)
{
  private const string Indent = "  ";

  // A source line's tokens and its comment, if any; Blank when it has neither.
  // A line inside a `"""` text is Covered: its tokens belong to the line the
  // text starts on.
  private sealed record Line(List<Token> Tokens, Token? Comment)
  {
    public bool Covered { get; init; }

    public bool Blank => !Covered && Tokens.Count == 0 && Comment is null;
  }

  public string Format()
  {
    var lines = SortUses(Lines());
    var indents = Indents(lines);
    var output = new List<(string Code, Token? Comment, int Indent)>();
    // Each open bracket, and for a `{` whether it holds a match's arms.
    var brackets = new Stack<(TokenKind Kind, bool Arms)>();
    Token? lastToken = null;
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      if (line.Covered)
      {
        continue;
      }

      if (line.Blank)
      {
        if (KeepBlank(lines, output, i))
        {
          output.Add(("", null, 0));
        }

        continue;
      }

      // Inside `(` or `[` a line goes on from the one before, so a minus
      // starting it may be binary (`(1` then `- 2)`).
      var open = brackets.TryPeek(out var top) ? top : default;
      var before = brackets.Count > 0 && open.Kind != TokenKind.LeftBrace ? lastToken : null;
      // A `"""` text's token is written as it stands (its content and its
      // closing line's indentation are what the text is); only the spaces
      // around it and the first line's indentation change.
      output.Add((Code(line.Tokens, before, brackets.Count > 0 && open.Arms), line.Comment, indents[i]));
      for (var t = 0; t < line.Tokens.Count; t++)
      {
        var token = line.Tokens[t];
        if (IsOpening(token.Kind))
        {
          brackets.Push((token.Kind, token.Kind == TokenKind.LeftBrace && t > 0 && line.Tokens[t - 1].Kind == TokenKind.Match));
        }
        else if (IsClosing(token.Kind) && brackets.Count > 0)
        {
          brackets.Pop();
        }
      }

      lastToken = line.Tokens.Count > 0 ? line.Tokens[^1] : lastToken;
    }

    while (output.Count > 0 && output[^1] is ("", null, _))
    {
      output.RemoveAt(output.Count - 1);
    }

    var newline = source.Contains("\r\n") ? "\r\n" : "\n";
    var text = new StringBuilder();
    foreach (var line in AlignComments(output))
    {
      text.Append(line.TrimEnd()).Append(newline);
    }

    return text.ToString();
  }

  // The tokens and comments of each source line, in order. Every token lies
  // on one line but a `"""` text's: the lines it reaches into are Covered,
  // and the tokens and comment on them go to the line it starts on.
  private List<Line> Lines()
  {
    var count = source.Count(c => c == '\n') + 1;
    var lines = new List<Line>(count);
    for (var i = 0; i < count; i++)
    {
      lines.Add(new Line([], null));
    }

    var owner = new int[count];
    for (var i = 0; i < count; i++)
    {
      owner[i] = i;
    }

    var (regionStart, regionEnd) = (-1, -1);
    foreach (var token in tokens.Where(t => t.Kind is not (TokenKind.Newline or TokenKind.EOF)))
    {
      var line = token.Span.Start.Line - 1;
      if (line > regionEnd)
      {
        regionStart = line;
      }

      if (token.Span.End.Line - 1 > Math.Max(line, regionEnd))
      {
        regionEnd = token.Span.End.Line - 1;
        for (var covered = regionStart + 1; covered <= regionEnd && covered < count; covered++)
        {
          owner[covered] = regionStart;
          lines[covered] = lines[covered] with { Covered = true };
        }
      }

      lines[owner[line]].Tokens.Add(token);
    }

    foreach (var comment in comments)
    {
      var line = owner[comment.Span.Start.Line - 1];
      lines[line] = lines[line] with { Comment = comment };
    }

    return lines;
  }

  // Each group of `use` lines sorted by what they bring in, as gofmt sorts
  // imports: a group is `use`s on consecutive lines, each on one line, so a
  // blank line, a comment line or code between keeps groups apart. A
  // one-line `{…}` list is sorted too. Alphabetical, ignoring case, so
  // `show` comes before `Token`; a `use` over several lines stays as it is.
  private static List<Line> SortUses(List<Line> lines)
  {
    var result = new List<Line>(lines.Count);
    var group = new List<Line>();
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      if (IsOneLineUse(line.Tokens) && !ContinuesOnNextLine(lines, i))
      {
        group.Add(line with { Tokens = SortedItems(line.Tokens) });
        continue;
      }

      result.AddRange(group.OrderBy(UseKey, StringComparer.OrdinalIgnoreCase).ThenBy(UseKey, StringComparer.Ordinal));
      group.Clear();
      result.Add(line);
    }

    result.AddRange(group.OrderBy(UseKey, StringComparer.OrdinalIgnoreCase).ThenBy(UseKey, StringComparer.Ordinal));
    return result;
  }

  private static string UseKey(Line line) => string.Join(" ", line.Tokens.Skip(1).Select(t => t.Text));

  // A statement goes on when its line ends in something that can't end one
  // (`->`, `.`, `,`) or the next line with code starts with what continues
  // a line (`->`, `=>`, `>>`, `?>>`, `??`), as the newline rule says.
  private static bool ContinuesOnNextLine(List<Line> lines, int index)
  {
    if (lines[index].Tokens is [.., { Kind: TokenKind.Arrow or TokenKind.Dot or TokenKind.Comma }])
    {
      return true;
    }

    for (var i = index + 1; i < lines.Count; i++)
    {
      if (lines[i].Tokens.Count > 0)
      {
        return lines[i].Tokens[0].Kind is TokenKind.Arrow or TokenKind.FatArrow or TokenKind.Pipe
          or TokenKind.QuestionPipe or TokenKind.QuestionQuestion;
      }
    }

    return false;
  }

  // `use` at the start of a line with every bracket it opens closed on it.
  private static bool IsOneLineUse(List<Token> tokens)
  {
    if (tokens is not [{ Kind: TokenKind.Use }, ..])
    {
      return false;
    }

    var depth = 0;
    foreach (var token in tokens)
    {
      depth += IsOpening(token.Kind) ? 1 : IsClosing(token.Kind) ? -1 : 0;
    }

    return depth == 0;
  }

  // The names in a use line's `{…}` sorted, each with its `-> rename`; a
  // trailing comma stays at the end.
  private static List<Token> SortedItems(List<Token> tokens)
  {
    var open = tokens.FindIndex(t => t.Kind == TokenKind.LeftBrace);
    var close = tokens.FindLastIndex(t => t.Kind == TokenKind.RightBrace);
    if (open < 0 || close < open)
    {
      return tokens;
    }

    var items = new List<List<Token>>();
    var commas = new List<Token>();
    var item = new List<Token>();
    foreach (var token in tokens[(open + 1)..close])
    {
      if (token.Kind == TokenKind.Comma)
      {
        commas.Add(token);
        items.Add(item);
        item = [];
      }
      else
      {
        item.Add(token);
      }
    }

    var trailingComma = item.Count == 0 && items.Count > 0;
    if (!trailingComma)
    {
      items.Add(item);
    }

    if (items.Any(i => i.Count == 0))
    {
      return tokens;
    }

    string Key(List<Token> i) => string.Join(" ", i.Select(t => t.Text));
    var sorted = items.OrderBy(Key, StringComparer.OrdinalIgnoreCase).ThenBy(Key, StringComparer.Ordinal).ToList();

    var result = tokens[..(open + 1)];
    for (var i = 0; i < sorted.Count; i++)
    {
      result.AddRange(sorted[i]);
      if (i < commas.Count)
      {
        result.Add(commas[i]);
      }
    }

    result.AddRange(tokens[close..]);
    return result;
  }

  // One blank line where the source had one or more, but none at the start
  // of the file, after a line that opens a bracket or before one that
  // closes it.
  private static bool KeepBlank(List<Line> lines, List<(string Code, Token? Comment, int Indent)> output, int i)
  {
    if (output.Count == 0 || output[^1] is ("", null, _))
    {
      return false;
    }

    var before = output[^1];
    if (before.Comment is null && before.Code.Length > 0 && before.Code[^1] is '{' or '(' or '[')
    {
      return false;
    }

    var next = lines.Skip(i + 1).FirstOrDefault(l => !l.Blank);
    return next is null
           || next.Tokens.Count == 0
           || next.Tokens[0].Kind is not (TokenKind.RightBrace or TokenKind.RightParen or TokenKind.RightBracket);
  }

  // Each line's indentation, from the brackets open at its start: a line is
  // indented one level more than the line that opened the innermost bracket
  // around it, or as much as that line when it starts by closing it; a line
  // that continues a flow gets one level more. A line holding only a comment
  // is indented as the code that follows it.
  private static int[] Indents(List<Line> lines)
  {
    var indents = new int[lines.Count];

    // For each open bracket, the indentation of the line it was opened on,
    // which the lines inside it are indented from.
    var open = new Stack<int>();
    // A line after one ending in `=` (`type F =`) continues it.
    var afterEqual = false;
    // A line after one ending in a binary operator (`a ||`) continues the
    // expression; a bracket it opens counts from the statement's own line,
    // so an `if` whose condition goes over two lines has its body and `}`
    // where they would be on one.
    var afterOperator = false;
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      if (line.Tokens.Count == 0)
      {
        continue;
      }

      var first = line.Tokens[0];
      int indent;
      if (IsClosing(first.Kind) && open.Count > 0)
      {
        indent = open.Peek();
      }
      else
      {
        indent = open.Count > 0 ? open.Peek() + 1 : 0;
        if (ContinuesFlow(first.Kind) || afterEqual || afterOperator)
        {
          indent++;
        }
      }

      indents[i] = indent;
      var opensFrom = afterOperator && !IsClosing(first.Kind) ? indent - 1 : indent;
      afterEqual = line.Tokens[^1].Kind == TokenKind.Equal;
      afterOperator = EndsWithOperator(line.Tokens[^1].Kind);
      // A bracket this line closes that an earlier line opened: what the
      // line opens after it counts from that earlier line, so a pattern or
      // call over two lines, `(A(…),` then `  B(…)) {`, has its block where
      // it would be on one.
      var openedHere = 0;
      foreach (var token in line.Tokens)
      {
        if (IsOpening(token.Kind))
        {
          open.Push(opensFrom);
          openedHere++;
        }
        else if (IsClosing(token.Kind) && open.Count > 0)
        {
          var closed = open.Pop();
          if (openedHere > 0)
          {
            openedHere--;
          }
          else
          {
            opensFrom = closed;
          }
        }
      }
    }

    // Comment lines take the indentation of the next line of code, one
    // level in when that line closes a block, so a comment at the end of a
    // block stays inside it.
    var nextIndent = 0;
    for (var i = lines.Count - 1; i >= 0; i--)
    {
      var line = lines[i];
      if (line.Tokens.Count > 0)
      {
        nextIndent = IsClosing(line.Tokens[0].Kind) ? indents[i] + 1 : indents[i];
      }
      else if (line.Comment is not null)
      {
        indents[i] = nextIndent;
      }
    }

    return indents;
  }

  private static bool IsOpening(TokenKind kind) =>
    kind is TokenKind.LeftBrace or TokenKind.LeftParen or TokenKind.LeftBracket;

  private static bool IsClosing(TokenKind kind) =>
    kind is TokenKind.RightBrace or TokenKind.RightParen or TokenKind.RightBracket;

  // An operator that can't end an expression, so the next line continues it.
  private static bool EndsWithOperator(TokenKind kind) =>
    kind is TokenKind.BarBar or TokenKind.AmpAmp or TokenKind.EqualEqual or TokenKind.BangEqual
      or TokenKind.Less or TokenKind.Greater or TokenKind.LessEqual or TokenKind.GreaterEqual
      or TokenKind.Plus or TokenKind.Minus or TokenKind.Star or TokenKind.Slash or TokenKind.Percent
      or TokenKind.PlusPlus or TokenKind.Bar or TokenKind.Pipe or TokenKind.QuestionPipe
      or TokenKind.QuestionQuestion;

  private static bool ContinuesFlow(TokenKind kind) =>
    kind is TokenKind.Pipe or TokenKind.QuestionPipe or TokenKind.QuestionQuestion or TokenKind.Arrow
      or TokenKind.FatArrow or TokenKind.Bar;

  // A line's tokens with one space or none between each pair. A `use`
  // line's `{…}` list, the `{` right after a dot, has no spaces inside its
  // braces, `use strings.{trim, split}`, unlike a block.
  // before is the last token of the line before, when this one goes on
  // from it.
  // inArms: whether the line starts among a match's arms, where a minus
  // after an arm's `}` starts a negative pattern, `} -1 { … }`.
  private static string Code(List<Token> line, Token? before = null, bool inArms = false)
  {
    var code = new StringBuilder();
    var braces = new Stack<bool>();
    var arms = new Stack<bool>();
    for (var i = 0; i < line.Count; i++)
    {
      var token = line[i];
      var useList = false;
      if (token.Kind == TokenKind.LeftBrace)
      {
        useList = i > 0 && line[i - 1].Kind == TokenKind.Dot;
        braces.Push(useList);
        arms.Push(i > 0 && line[i - 1].Kind == TokenKind.Match);
      }
      else if (token.Kind == TokenKind.RightBrace)
      {
        if (braces.Count > 0)
        {
          useList = braces.Pop();
        }

        if (arms.Count > 0)
        {
          arms.Pop();
        }
        else
        {
          // a bracket opened on a line before: the arms, if any, are in it
          inArms = false;
        }
      }

      // `} -1 {` among a match's arms: the minus is a pattern's sign.
      if (i >= 2 && line[i - 1].Kind == TokenKind.Minus && line[i - 2].Kind == TokenKind.RightBrace
          && (arms.Count > 0 ? arms.Peek() : inArms))
      {
        code.Append(token.Text);
        continue;
      }

      if (i > 0)
      {
        var afterUseList = line[i - 1].Kind == TokenKind.LeftBrace && braces.Count > 0 && braces.Peek()
                           && token.Kind != TokenKind.LeftBrace;
        var space = SpaceBetween(line[i - 1], token, i >= 2 ? line[i - 2] : before)
                    && !afterUseList && !(token.Kind == TokenKind.RightBrace && useList);
        if (space)
        {
          code.Append(' ');
        }
      }

      code.Append(token.Text);
    }

    return code.ToString();
  }

  // Whether a space goes between two tokens on a line; beforeLeft is the
  // token before the left one, which tells a unary minus from a binary one.
  private static bool SpaceBetween(Token left, Token right, Token? beforeLeft)
  {
    switch (left.Kind, right.Kind)
    {
      // Inside a string's interpolation the braces belong to the string.
      case (TokenKind.StringStart or TokenKind.StringMiddle, _):
      case (_, TokenKind.StringMiddle or TokenKind.StringEnd):
        return false;
      // The empty map `[:]`.
      case (TokenKind.LeftBracket, TokenKind.Colon):
      case (TokenKind.Colon, TokenKind.RightBracket) when beforeLeft?.Kind == TokenKind.LeftBracket:
        return false;
      // An attribute's name follows its `@`: `@Range(min: 13)`.
      case (TokenKind.At, _):
        return false;
      // An empty block `{}`.
      case (TokenKind.LeftBrace, TokenKind.RightBrace):
        return false;
      case (TokenKind.LeftBrace, _):
      case (_, TokenKind.RightBrace):
        return true;
      case (TokenKind.LeftParen or TokenKind.LeftBracket, _):
      case (_, TokenKind.RightParen or TokenKind.RightBracket or TokenKind.Comma or TokenKind.Colon):
        return false;
      // `1 . 5` would read as the float 1.5 without the space; after a dot an
      // int is a tuple's item (`pair.0.1`), which keeps none.
      case (TokenKind.Int, TokenKind.Dot) when beforeLeft?.Kind != TokenKind.Dot:
        return true;
      case (TokenKind.Dot, _):
      case (_, TokenKind.Dot):
        return false;
      // `1.. >> f`, `0.. -> s`: an endless range keeps the spaces of the
      // operator after it
      case (TokenKind.DotDot, TokenKind.Pipe or TokenKind.QuestionPipe or TokenKind.QuestionQuestion
        or TokenKind.Arrow or TokenKind.FatArrow):
        return true;
      // `[first, ..rest]`: after a comma, `..` starts a list pattern's rest
      // (no range starts with one)
      case (TokenKind.Comma, TokenKind.DotDot):
        return true;
      case (TokenKind.DotDot or TokenKind.DotDotEqual, _):
      case (_, TokenKind.DotDot or TokenKind.DotDotEqual):
        return false;
      // `x? ?` would read as `??` without the space, and `x? ?>>` as `??` `>>`.
      case (TokenKind.Question, TokenKind.Question or TokenKind.QuestionQuestion or TokenKind.QuestionPipe):
        return true;
      // `int?` and `f(x)?`.
      case (_, TokenKind.Question):
        return false;
      // A call, a lambda's or a function type's parameters, `with(…)`, and
      // type parameters or arguments: `f(x)`, `fn(x)`, `p with(x: 1)`,
      // `Box[T]`, `fn map[T](…)`.
      case (TokenKind.Identifier or TokenKind.RightParen or TokenKind.RightBracket or TokenKind.Fn
        or TokenKind.With or TokenKind.Question, TokenKind.LeftParen):
      case (TokenKind.Identifier or TokenKind.RightParen, TokenKind.LeftBracket):
        return false;
      case (TokenKind.Bang, _):
        return false;
      case (TokenKind.Minus, _) when IsUnary(beforeLeft):
        return false;
      default:
        return true;
    }
  }

  // A minus is unary when nothing that ends a value comes before it.
  private static bool IsUnary(Token? before) =>
    before is null || before.Kind is not (TokenKind.Identifier or TokenKind.Int or TokenKind.Float or TokenKind.String
      or TokenKind.StringEnd or TokenKind.True or TokenKind.False or TokenKind.NoneKeyword
      or TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace or TokenKind.Question);

  // Trailing comments on neighbouring lines start in one column, two
  // spaces after the longest code among them; lines holding only a comment
  // or nothing don't end the run, a line of code without a comment does.
  private static IEnumerable<string> AlignComments(List<(string Code, Token? Comment, int Indent)> lines)
  {
    var widths = new int?[lines.Count];
    var start = 0;
    while (start < lines.Count)
    {
      if (!IsTrailing(lines[start]))
      {
        start++;
        continue;
      }

      var end = start;
      var width = 0;
      for (var i = start; i < lines.Count; i++)
      {
        var line = lines[i];
        if (IsTrailing(line))
        {
          width = Math.Max(width, line.Indent * Indent.Length + line.Code.Length);
          end = i;
        }
        else if (line.Code.Length > 0)
        {
          break;
        }
      }

      for (var i = start; i <= end; i++)
      {
        if (IsTrailing(lines[i]))
        {
          widths[i] = width;
        }
      }

      start = end + 1;
    }

    for (var i = 0; i < lines.Count; i++)
    {
      var (code, comment, indent) = lines[i];
      var prefix = code.Length > 0 || comment is not null ? string.Concat(Enumerable.Repeat(Indent, indent)) : "";
      var text = prefix + code;
      if (comment is not null)
      {
        text = code.Length == 0
          ? prefix + comment.Text.TrimEnd()
          : text.PadRight(widths[i]!.Value) + "  " + comment.Text.TrimEnd();
      }

      yield return text;
    }
  }

  private static bool IsTrailing((string Code, Token? Comment, int Indent) line) =>
    line.Code.Length > 0 && line.Comment is not null;
}

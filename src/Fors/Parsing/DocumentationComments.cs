using Fors.Lexing;

namespace Fors.Parsing;

internal static class DocumentationComments
{
  public static string Above(IReadOnlyList<Token> comments, int line)
  {
    var byLine = comments
      .Where(c => c.Span.Start.Column == 1)
      .GroupBy(c => c.Span.Start.Line)
      .ToDictionary(g => g.Key, g => g.First());

    var lines = new List<string>();
    for (var n = line - 1; byLine.TryGetValue(n, out var comment); n--)
    {
      var text = comment.Text[1..];
      lines.Add(text.StartsWith(' ') ? text[1..] : text);
    }

    lines.Reverse();
    return string.Join('\n', lines);
  }

  // The comments directly above a line that stand alone on their lines,
  // indented or not: the documentation of something inside a declaration,
  // such as an enum's case on a line of its own.
  public static string AboveAlone(IReadOnlyList<Token> comments, IReadOnlyList<Token> tokens, int line)
  {
    var codeLines = tokens
      .Where(t => t.Kind is not (TokenKind.Terminator or TokenKind.Newline or TokenKind.EOF))
      .Select(t => t.Span.Start.Line)
      .ToHashSet();
    var byLine = comments
      .Where(c => !codeLines.Contains(c.Span.Start.Line))
      .GroupBy(c => c.Span.Start.Line)
      .ToDictionary(g => g.Key, g => g.First());

    var lines = new List<string>();
    for (var n = line - 1; byLine.TryGetValue(n, out var comment); n--)
    {
      var text = comment.Text[1..];
      lines.Add(text.StartsWith(' ') ? text[1..] : text);
    }

    lines.Reverse();
    return string.Join('\n', lines);
  }

  public static string Header(IReadOnlyList<Token> comments, IReadOnlyList<Token> tokens)
  {
    var byLine = comments
      .Where(c => c.Span.Start.Column == 1)
      .GroupBy(c => c.Span.Start.Line)
      .ToDictionary(g => g.Key, g => g.First());

    var lines = new List<string>();
    var n = 1;
    while (byLine.TryGetValue(n, out var comment))
    {
      var text = comment.Text[1..];
      lines.Add(text.StartsWith(' ') ? text[1..] : text);
      n++;
    }

    if (lines.Count == 0 || tokens.Any(t => t.Span.Start.Line == n && t.Kind != TokenKind.EOF))
    {
      return string.Empty;
    }

    return string.Join('\n', lines);
  }
}

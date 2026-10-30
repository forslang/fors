using Fors.Lexing;

namespace Fors.Parsing;

internal static class DocumentationComments
{
  public static string Above(IReadOnlyList<Token> comments, int line)
  {
    var byLine = comments
      .Where(c => c.Span.Start.Column == 1)
      .ToDictionary(c => c.Span.Start.Line);

    var lines = new List<string>();
    for (var n = line - 1; byLine.TryGetValue(n, out var comment); n--)
    {
      var text = comment.Text[1..];
      lines.Add(text.StartsWith(' ') ? text[1..] : text);
    }

    lines.Reverse();
    return string.Join('\n', lines);
  }
}

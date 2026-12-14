using System.Runtime.CompilerServices;
using Fors.Lexing;

namespace Fors.Parsing;

internal static class DocumentationComments
{
  // The indexes below, made once per file's comments rather than for every
  // symbol documented: the editor documents each symbol of a file, and
  // building them each time made that grow with symbols times the file's
  // length (two-thirds of a change to a large file). A file's token and
  // comment lists aren't changed once parsed, so they key the indexes.
  private static readonly ConditionalWeakTable<IReadOnlyList<Token>, Dictionary<int, Token>> AtLineStarts = new();

  private static readonly ConditionalWeakTable<IReadOnlyList<Token>, AloneIndex> AloneOnLines = new();

  // The comments standing alone on their lines, for the tokens they were
  // made for (the empty comment list of files without any is shared).
  private sealed record AloneIndex(IReadOnlyList<Token> Tokens, Dictionary<int, Token> ByLine);

  // The first comment starting each line at its first column, by line.
  private static Dictionary<int, Token> AtLineStart(IReadOnlyList<Token> comments) =>
    AtLineStarts.GetValue(comments, all => all
      .Where(c => c.Span.Start.Column == 1)
      .GroupBy(c => c.Span.Start.Line)
      .ToDictionary(g => g.Key, g => g.First()));

  // The first comment of each line with no code on it, by line.
  private static Dictionary<int, Token> Alone(IReadOnlyList<Token> comments, IReadOnlyList<Token> tokens)
  {
    if (AloneOnLines.TryGetValue(comments, out var found) && ReferenceEquals(found.Tokens, tokens))
    {
      return found.ByLine;
    }

    var codeLines = tokens
      .Where(t => t.Kind is not (TokenKind.Terminator or TokenKind.Newline or TokenKind.EOF))
      .Select(t => t.Span.Start.Line)
      .ToHashSet();
    var byLine = comments
      .Where(c => !codeLines.Contains(c.Span.Start.Line))
      .GroupBy(c => c.Span.Start.Line)
      .ToDictionary(g => g.Key, g => g.First());
    AloneOnLines.AddOrUpdate(comments, new AloneIndex(tokens, byLine));
    return byLine;
  }

  public static string Above(IReadOnlyList<Token> comments, int line)
  {
    var byLine = AtLineStart(comments);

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
    var byLine = Alone(comments, tokens);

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
    var byLine = AtLineStart(comments);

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

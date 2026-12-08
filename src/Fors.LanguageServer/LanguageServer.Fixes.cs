using Fors.LanguageServer.Lsp;
using Fors.Syntax;
using Range = Fors.LanguageServer.Lsp.Range;

namespace Fors.LanguageServer;

// Quick fixes: those the compiler and checker attach to what they report,
// turned into edits (a change in another file, such as making a module's
// name pub, goes to that file), and those that need the document's text,
// which only the server has.
internal partial class LanguageServer
{
  private static Dictionary<string, TextEdit[]> FixEdits(DiagnosticFix fix, string uri, string text)
  {
    // in the document's own line endings
    var crlf = text.Contains("\r\n", StringComparison.Ordinal);
    return fix.Changes
      .GroupBy(c => c.Span.Start.File)
      .ToDictionary(
        g => g.Key is { } file ? DiagnosticsMapper.FileUri(file) : uri,
        g => g.Select(c => new TextEdit(ToRange(c.Span),
          crlf ? c.NewText.Replace("\r\n", "\n").Replace("\n", "\r\n") : c.NewText)).ToArray());
  }

  private static IEnumerable<(string Title, Dictionary<string, TextEdit[]> Edits)> ServerFixes(Diagnostic diagnostic,
    string text, ProgramNode program, string uri)
  {
    // `use std.strings` never used: the use goes, or the name from its list
    if (diagnostic.Message.EndsWith("' is never used", StringComparison.Ordinal)
        && program.Uses.FirstOrDefault(u => Within(diagnostic.Span, u.Span)) is { } use
        && RemoveFromUse(use, diagnostic.Span, text) is { } removal)
    {
      yield return ("Remove the unused use", new Dictionary<string, TextEdit[]> { [uri] = [removal] });
    }
  }

  private static bool Within(Span inner, Span outer) =>
    outer.Start.Index <= inner.Start.Index && inner.End.Index <= outer.End.Index;

  // The edit taking a name out of a use: the whole use when it is all the
  // use brings in, its lines with it; otherwise the item and its comma.
  private static TextEdit? RemoveFromUse(UseDeclaration use, Span name, string text)
  {
    if (use.Items is { Count: > 1 } items && items.ToList().FindIndex(i => Within(name, i.Span)) is var at and >= 0)
    {
      var (start, end) = at < items.Count - 1
        ? (items[at].Span.Start.Index, items[at + 1].Span.Start.Index)
        : (items[at - 1].Span.End.Index, items[at].Span.End.Index);
      return new TextEdit(new Range(ToLspPosition(text, start), ToLspPosition(text, end)), "");
    }

    // from the start of its line to the start of the next
    var lineStart = text.LastIndexOf('\n', Math.Max(0, use.Span.Start.Index - 1)) + 1;
    if (text[lineStart..use.Span.Start.Index].Trim().Length > 0)
    {
      return null;
    }

    var newline = text.IndexOf('\n', use.Span.End.Index);
    var lineEnd = newline < 0 ? text.Length : newline + 1;
    return new TextEdit(new Range(ToLspPosition(text, lineStart), ToLspPosition(text, lineEnd)), "");
  }
}

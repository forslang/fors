namespace Fors.LanguageServer.Lsp;

internal static class DiagnosticsMapper
{
  // A file's uri, each part of its path escaped: System.Uri leaves a `%`
  // in a folder's name as it is, which then reads as an escape (`é%41`
  // comes back as `éA`). A Windows drive's colon is escaped too, as VS Code
  // writes it (`file:///c%3A/…`).
  public static string FileUri(string path)
  {
    var full = Path.GetFullPath(path).Replace('\\', '/');
    var parts = full.Split('/').Select(System.Uri.EscapeDataString);
    return "file://" + (full.StartsWith('/') ? "" : "/") + string.Join('/', parts);
  }

  // A file uri's path, or null for any other uri. On Windows, a drive's
  // colon may be escaped (`file:///c%3A/…`, as VS Code and FileUri write
  // it), which System.Uri reads as a folder named `c:` (`/c:/…`), so it is
  // put back first. Elsewhere `/c:` is a folder like any other.
  public static string? FilePath(string uri)
  {
    if (OperatingSystem.IsWindows()
        && uri.Length > 12
        && uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
        && char.IsAsciiLetter(uri[8])
        && uri.AsSpan(9, 3).Equals("%3A", StringComparison.OrdinalIgnoreCase))
    {
      uri = string.Concat(uri.AsSpan(0, 9), ":", uri.AsSpan(12));
    }

    return System.Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : null;
  }

  // The squiggle's text is the message with its hint in parentheses and
  // each note on a line of its own; related places become related
  // information, in the same document or in the module file they are in.
  public static Diagnostic Map(Fors.Diagnostic diagnostic, string uri)
  {
    var message = diagnostic.MessageWithHint;
    foreach (var note in diagnostic.NoteLines)
    {
      message += $"\nnote: {note}";
    }

    DiagnosticRelatedInformation[]? related = diagnostic.RelatedLabels.Count == 0
      ? null
      :
      [
        .. diagnostic.RelatedLabels.Select(l => new DiagnosticRelatedInformation(
          new Location(l.Span.Start.File is { } file ? FileUri(file) : uri, Map(l.Span)), l.Text))
      ];

    var severity = diagnostic.Severity == Fors.DiagnosticSeverity.Warning
      ? DiagnosticSeverity.Warning
      : DiagnosticSeverity.Error;
    int[]? tags = diagnostic.Unnecessary ? [DiagnosticTag.Unnecessary] : null;
    return new Diagnostic(Map(diagnostic.Span), severity, "fors", message, related, tags);
  }

  private static Position Map(Fors.Position position)
  {
    return new Position(position.Line - 1, position.Column - 1);
  }

  private static Range Map(Fors.Span span)
  {
    return new Range(Map(span.Start), Map(span.End));
  }
}

namespace Fors.LanguageServer.Lsp;

internal static class DiagnosticsMapper
{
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
          new Location(l.Span.Start.File is { } file ? new System.Uri(file).AbsoluteUri : uri, Map(l.Span)), l.Text))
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

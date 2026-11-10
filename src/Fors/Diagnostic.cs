namespace Fors;

// An error at Span, with Message as its headline. Hint is a short
// suggestion shown at the span (`did you mean 'std.strings.lines'?`), Related
// points at other places that explain it (`'limit' is bound here`), and Notes
// say more without a place. The CLI draws them as a frame around the source,
// the language server as the squiggle's text and its related information.
public record Diagnostic(
  string Message,
  Span Span,
  string? Hint = null,
  IReadOnlyList<DiagnosticLabel>? Related = null,
  IReadOnlyList<string>? Notes = null)
{
  // The message with the hint after it in parentheses, for places with room
  // for one line: `'lines' is not defined (did you mean 'std.strings.lines'?)`.
  public string MessageWithHint => Hint is null ? Message : $"{Message} ({Hint})";

  public IReadOnlyList<DiagnosticLabel> RelatedLabels => Related ?? [];

  public IReadOnlyList<string> NoteLines => Notes ?? [];
}

// Another place an error is about, with what to say there.
public sealed record DiagnosticLabel(Span Span, string Text);

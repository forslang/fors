namespace Fors;

// A problem at Span, with Message as its headline. Hint is a short
// suggestion shown at the span (`did you mean 'std.strings.lines'?`), Related
// points at other places that explain it (`'limit' is bound here`), and Notes
// say more without a place. An error stops the program; a warning never does.
// Unnecessary marks code that does nothing, such as an unused name, which an
// editor fades. Fixes are edits that solve it, which an editor offers as
// quick fixes. The CLI draws all of it as a frame around the source, the
// language server as the squiggle's text and its related information.
public record Diagnostic(
  string Message,
  Span Span,
  string? Hint = null,
  IReadOnlyList<DiagnosticLabel>? Related = null,
  IReadOnlyList<string>? Notes = null,
  DiagnosticSeverity Severity = DiagnosticSeverity.Error,
  bool Unnecessary = false,
  IReadOnlyList<DiagnosticFix>? Fixes = null)
{
  // The message with the hint after it in parentheses, for places with room
  // for one line: `'lines' is not defined (did you mean 'std.strings.lines'?)`.
  public string MessageWithHint => Hint is null ? Message : $"{Message} ({Hint})";

  public IReadOnlyList<DiagnosticLabel> RelatedLabels => Related ?? [];

  public IReadOnlyList<string> NoteLines => Notes ?? [];

  public IReadOnlyList<DiagnosticFix> FixList => Fixes ?? [];

  // The module file it is in; null for the file being compiled.
  public string? File => Span.Start.File;
}

// An edit that solves a problem, such as `Add 'use std.strings.lines'`: its
// changes, all in the problem's file, together.
public sealed record DiagnosticFix(string Title, IReadOnlyList<TextChange> Changes);

// Replaces the text at Span (empty to insert) with NewText.
public sealed record TextChange(Span Span, string NewText);

// Another place an error is about, with what to say there.
public sealed record DiagnosticLabel(Span Span, string Text);

public enum DiagnosticSeverity
{
  Error,
  Warning,
}

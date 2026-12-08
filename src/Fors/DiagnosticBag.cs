using System.Collections;

namespace Fors;

internal class DiagnosticBag : IEnumerable<Diagnostic>
{
  private readonly List<Diagnostic> _diagnostics = [];

  public void Report(string message, Span span, string? hint = null, IReadOnlyList<DiagnosticLabel>? related = null,
    IReadOnlyList<string>? notes = null, IReadOnlyList<DiagnosticFix>? fixes = null)
  {
    _diagnostics.Add(new(message, span, hint, related is { Count: > 0 } ? related : null,
      notes is { Count: > 0 } ? notes : null, Fixes: fixes is { Count: > 0 } ? fixes : null));
  }

  // A name that isn't there, with the close ones as hints and fixes: "did
  // you mean 'trim'?", Change to 'trim'.
  internal void ReportNear(string message, Span span, string name, IEnumerable<string> candidates,
    string? hint = null, IReadOnlyList<DiagnosticLabel>? related = null)
  {
    var close = Spelling.Close(name, candidates);
    Report(message, span,
      hint ?? (close.Count > 0 ? $"did you mean {string.Join(" or ", close.Select(c => $"'{c}'"))}?" : null),
      related,
      fixes: [.. close.Select(c => new DiagnosticFix($"Change to '{c}'", [new TextChange(span, c)]))]);
  }

  // Where a fix adds a `use` in the file being checked, set by its checker.
  internal (Position Position, string After)? UseInsertion { get; set; }

  internal int Count => _diagnostics.Count;

  // One reported before, in an earlier check (a module used again).
  internal void Add(Diagnostic diagnostic) => _diagnostics.Add(diagnostic);

  // A note on each error reported since `start`.
  internal void NoteFrom(int start, string note)
  {
    for (var i = start; i < _diagnostics.Count; i++)
    {
      if (_diagnostics[i] is { Severity: DiagnosticSeverity.Error } error)
      {
        _diagnostics[i] = error with { Notes = [.. error.Notes ?? [], note] };
      }
    }
  }

  public IEnumerator<Diagnostic> GetEnumerator()
  {
    return _diagnostics.GetEnumerator();
  }

  IEnumerator IEnumerable.GetEnumerator()
  {
    return GetEnumerator();
  }
}

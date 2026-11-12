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

  public IEnumerator<Diagnostic> GetEnumerator()
  {
    return _diagnostics.GetEnumerator();
  }

  IEnumerator IEnumerable.GetEnumerator()
  {
    return GetEnumerator();
  }
}

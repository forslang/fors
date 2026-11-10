using System.Collections;

namespace Fors;

internal class DiagnosticBag : IEnumerable<Diagnostic>
{
  private readonly List<Diagnostic> _diagnostics = [];

  public void Report(string message, Span span, string? hint = null, IReadOnlyList<DiagnosticLabel>? related = null,
    IReadOnlyList<string>? notes = null)
  {
    _diagnostics.Add(new(message, span, hint, related is { Count: > 0 } ? related : null,
      notes is { Count: > 0 } ? notes : null));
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

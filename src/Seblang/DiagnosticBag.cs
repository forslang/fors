using System.Collections;

namespace Seblang;

internal class DiagnosticBag : IEnumerable<Diagnostic>
{
  private readonly List<Diagnostic> _diagnostics = [];

  public void Report(string message, Span span)
  {
    _diagnostics.Add(new(message, span));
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

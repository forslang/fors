namespace Fors;

// A formatted file: its text, or the errors that kept it from being
// formatted (then Text is the source unchanged).
public sealed record FormatResult(string Text, IReadOnlyList<Diagnostic> Diagnostics)
{
  public bool Formatted => Diagnostics.Count == 0;
}

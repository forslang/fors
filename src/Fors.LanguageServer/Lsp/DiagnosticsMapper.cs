namespace Fors.LanguageServer.Lsp;

internal static class DiagnosticsMapper
{
  public static Diagnostic Map(Fors.Diagnostic diagnostic)
  {
    return new Diagnostic(Map(diagnostic.Span), DiagnosticSeverity.Error, "fors", diagnostic.Message);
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

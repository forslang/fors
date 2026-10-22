namespace Seblang.Cli;

public static class DiagnosticsReporter
{
  public static void Report(IReadOnlyList<Diagnostic> diagnostics, string filepath)
  {
    Console.ForegroundColor = ConsoleColor.Red;
    foreach (var d in diagnostics)
    {
      Console.Error.WriteLine($"{filepath}:{d.Span.Start.Line}:{d.Span.Start.Column}: error: {d.Message}");
    }

    Console.ResetColor();
  }
}

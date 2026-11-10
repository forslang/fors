namespace Fors.Cli;

public static class DiagnosticsReporter
{
  // Every diagnostic in a frame around its source (or in the one-line form
  // with `--error-format short`), with a blank line between frames, sorted
  // by position. Colour only when stderr is a terminal.
  public static void Report(IReadOnlyList<Diagnostic> diagnostics, string filepath, string? source,
    ErrorFormat format)
  {
    var color = !Console.IsErrorRedirected;
    var first = true;
    foreach (var diagnostic in diagnostics)
    {
      if (format == ErrorFormat.Short)
      {
        Console.Error.Write(DiagnosticRenderer.RenderShort(diagnostic, filepath));
        continue;
      }

      if (!first)
      {
        Console.Error.Write('\n');
      }

      first = false;
      Console.Error.Write(DiagnosticRenderer.Render(diagnostic, filepath, source, color));
    }
  }
}

public enum ErrorFormat
{
  Frame,
  Short,
}

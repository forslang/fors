namespace Fors.Cli;

public static class DiagnosticsReporter
{
  // The file's own first, then each module's, each by place: sorting by
  // place alone mixes up the files.
  public static IEnumerable<Diagnostic> InOrder(IEnumerable<Diagnostic> diagnostics) =>
    diagnostics.OrderBy(d => d.Span.Start.File is null ? 0 : 1)
      .ThenBy(d => d.Span.Start.File, StringComparer.Ordinal)
      .ThenBy(d => d.Span.Start.Index);

  // Every diagnostic in a frame around its source (or in the one-line form
  // with `--error-format short`), with a blank line between frames, sorted
  // by position. One from a module shows that module's file and source;
  // the others are in the file given. Colour only when stderr is a terminal.
  public static void Report(IReadOnlyList<Diagnostic> diagnostics, string filepath, string? source,
    ErrorFormat format)
  {
    var color = !Console.IsErrorRedirected;
    var fileOf = Files(filepath, source);
    var first = true;
    foreach (var diagnostic in diagnostics)
    {
      var (path, text) = fileOf(diagnostic.File);

      if (format == ErrorFormat.Short)
      {
        Console.Error.Write(DiagnosticRenderer.RenderShort(diagnostic, path));
        continue;
      }

      if (!first)
      {
        Console.Error.Write('\n');
      }

      first = false;
      Console.Error.Write(DiagnosticRenderer.Render(diagnostic, path, text, color, fileOf));
    }
  }

  // Where a diagnostic is shown: a module's path (from the folder fors runs
  // in) and source, each read once; null is the file given.
  public static Func<string?, (string Path, string? Source)> Files(string filepath, string? source)
  {
    var sources = new Dictionary<string, string?>();
    return file => file is null
      ? (filepath, source)
      : (Shown(file), sources.TryGetValue(file, out var cached) ? cached : sources[file] = ReadOrNull(file));
  }

  // A module's path from the folder fors runs in, unless that climbs out.
  private static string Shown(string file)
  {
    var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
    return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative;
  }

  private static string? ReadOrNull(string file)
  {
    try
    {
      return File.ReadAllText(file);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }
}

public enum ErrorFormat
{
  Frame,
  Short,
}

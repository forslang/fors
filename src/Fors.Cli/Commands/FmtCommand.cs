using System.CommandLine;
using System.Text;

namespace Fors.Cli.Commands;

// `fors fmt`: formats .fors files (and fors.project) in place, the files
// and folders given or the current folder, going into folders except
// bin, obj, build and hidden ones. With --check nothing is written; the
// files that would change are listed and the exit code is 1, for CI.
public class FmtCommand : Command
{
  private static readonly HashSet<string> SkippedFolders = ["bin", "obj", BuildCommand.BuildFolder, "node_modules"];

  private readonly Argument<string[]> _paths = new("paths")
  {
    Description = "the files and folders to format (the current folder if left out)",
    Arity = ArgumentArity.ZeroOrMore,
  };

  private readonly Option<bool> _check = new("--check")
  {
    Description = "only list the files that aren't formatted, and fail if there are any",
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  public FmtCommand() : base("fmt", "formats Fors files")
  {
    Add(_paths);
    Add(_check);
    Add(_errorFormat);
    SetAction(Run);
  }

  private int Run(ParseResult result)
  {
    var paths = result.GetValue(_paths) is { Length: > 0 } given ? given : ["."];
    var check = result.GetValue(_check);
    var format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));
    var failed = false;

    foreach (var path in paths)
    {
      if (!File.Exists(path) && !Directory.Exists(path))
      {
        ConsoleWriter.Fail($"'{path}' not found");
        failed = true;
        continue;
      }

      foreach (var file in File.Exists(path) ? [path] : FilesIn(path))
      {
        failed |= !FormatFile(file, check, format);
      }
    }

    return failed ? ExitCode.Failure : ExitCode.Success;
  }

  // The Fors files in a folder and the folders below it, in a fixed order.
  private static IEnumerable<string> FilesIn(string folder)
  {
    foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
    {
      if (file.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase)
          || Path.GetFileName(file) == Pipeline.ProjectFileName)
      {
        yield return file;
      }
    }

    foreach (var child in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
    {
      var name = Path.GetFileName(child);
      if (name.StartsWith('.') || SkippedFolders.Contains(name))
      {
        continue;
      }

      foreach (var file in FilesIn(child))
      {
        yield return file;
      }
    }
  }

  // False when the file couldn't be formatted, or isn't with --check.
  private static bool FormatFile(string file, bool check, ErrorFormat format)
  {
    var shown = ConsoleWriter.FormatPath(file);
    string source;
    bool byteOrderMark;
    try
    {
      var bytes = File.ReadAllBytes(file);
      byteOrderMark = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
      // Strictly: File.ReadAllText would turn bytes that aren't UTF-8 into
      // U+FFFD, which writing the file back would make for good.
      var text = byteOrderMark ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes.AsSpan();
      source = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(text);
    }
    catch (DecoderFallbackException)
    {
      ConsoleWriter.Fail($"'{shown}' isn't UTF-8 text, so it was left as it was");
      return false;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't read '{shown}': {ex.Message}");
      return false;
    }

    var formatted = Pipeline.Format(source);
    if (!formatted.Formatted)
    {
      DiagnosticsReporter.Report(formatted.Diagnostics, shown, source, format);
      return false;
    }

    if (formatted.Text == source)
    {
      return true;
    }

    if (check)
    {
      Console.Out.WriteLine($"not formatted: {shown}");
      return false;
    }

    try
    {
      // A byte order mark the file had stays.
      File.WriteAllText(file, formatted.Text, new UTF8Encoding(byteOrderMark));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't write '{shown}': {ex.Message}");
      return false;
    }

    Console.Out.WriteLine($"formatted {shown}");
    return true;
  }
}

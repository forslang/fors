using System.CommandLine.Parsing;

namespace Fors.Cli;

public static class ConsoleWriter
{
  public static int Fail(string message)
  {
    WriteError(message);
    return ExitCode.Failure;
  }

  public static void WriteParseErrors(IReadOnlyList<string> errors)
  {
    foreach (var error in errors)
    {
      WriteError(error);
    }

    Console.Error.WriteLine("see 'fors --help'");
  }

  public static void WriteBuildSuccess(string source, string output, TimeSpan elapsed)
  {
    var isRedirected = Console.IsOutputRedirected;
    var sourcePath = FormatPath(source);
    var outputPath = FormatPath(output);

    Console.Out.Write("build ");
    Console.ForegroundColor = ConsoleColor.Green;
    Console.Out.Write(isRedirected ? "succeeded" : "\e[1msucceeded\e[22m");
    Console.ResetColor();
    Console.Out.Write($" in {elapsed.TotalSeconds:F2}s: ");
    Console.Out.WriteLine($"{sourcePath} → {outputPath}");
  }

  // `created project demo in demo`, the files that were there already, then
  // how to run it (no `cd` when it is the current folder).
  public static void WriteCreated(string name, string folder, IReadOnlyList<string> kept)
  {
    var isRedirected = Console.IsOutputRedirected;
    var shown = FormatPath(folder);
    Console.ForegroundColor = ConsoleColor.Green;
    Console.Out.Write(isRedirected ? "created" : "\e[1mcreated\e[22m");
    Console.ResetColor();
    Console.Out.WriteLine($" project {name} in {shown}");
    if (kept.Count > 0)
    {
      var files = kept.Count == 1 ? kept[0] : $"{string.Join(", ", kept.Take(kept.Count - 1))} and {kept[^1]}";
      Console.Out.WriteLine($"kept the {files} already there");
    }

    var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))
               == Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
    Console.Out.WriteLine(here ? "run it with: fors run" : $"run it with: cd {shown} && fors run");
  }

  // A status line, its verb green and bold on a terminal: `fetching png
  // 1.2.0 from …`, or with a lead word before it, `packages ready in …`.
  public static void WriteStatus(TextWriter writer, string verb, string rest) => WriteStatus(writer, null, verb, rest);

  public static void WriteStatus(TextWriter writer, string? lead, string verb, string rest)
  {
    var terminal = (writer == Console.Out && !Console.IsOutputRedirected)
                   || (writer == Console.Error && !Console.IsErrorRedirected);
    if (lead is not null)
    {
      writer.Write($"{lead} ");
    }

    if (terminal)
    {
      Console.ForegroundColor = ConsoleColor.Green;
      writer.Write($"\e[1m{verb}\e[22m");
      Console.ResetColor();
    }
    else
    {
      writer.Write(verb);
    }

    writer.WriteLine($" {rest}");
  }

  // A note to stderr, such as why a program runs on the VM.
  public static void WriteNote(string message)
  {
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.Error.Write("note: ");
    Console.ResetColor();
    Console.Error.WriteLine(message);
  }

  private static void WriteError(string message)
  {
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"error: {message}");
    Console.ResetColor();
  }

  internal static string FormatPath(string path)
  {
    if (Path.IsPathFullyQualified(path))
    {
      return path;
    }

    return Path.GetRelativePath(Environment.CurrentDirectory, Path.GetFullPath(path));
  }
}

using System.CommandLine.Parsing;

namespace Fors.Cli;

public static class ConsoleWriter
{
  public static int Fail(string message)
  {
    WriteError(message);
    return ExitCode.Failure;
  }

  public static void WriteParseErrors(IReadOnlyList<ParseError> errors)
  {
    foreach (var error in errors)
    {
      WriteError(error.Message);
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

  // `created project demo in demo`, then how to run it.
  public static void WriteCreated(string name, string folder)
  {
    var isRedirected = Console.IsOutputRedirected;
    var shown = FormatPath(folder);
    Console.ForegroundColor = ConsoleColor.Green;
    Console.Out.Write(isRedirected ? "created" : "\e[1mcreated\e[22m");
    Console.ResetColor();
    Console.Out.WriteLine($" project {name} in {shown}");
    Console.Out.WriteLine($"run it with: cd {shown} && fors run");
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

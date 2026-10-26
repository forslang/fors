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

  private static void WriteError(string message)
  {
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"error: {message}");
    Console.ResetColor();
  }

  private static string FormatPath(string path)
  {
    if (Path.IsPathFullyQualified(path))
    {
      return path;
    }

    return Path.GetRelativePath(Environment.CurrentDirectory, Path.GetFullPath(path));
  }
}

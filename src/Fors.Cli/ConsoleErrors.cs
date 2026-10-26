using System.CommandLine.Parsing;

namespace Fors.Cli;

public static class ConsoleErrors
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

  public static void WriteError(string message)
  {
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"error: {message}");
    Console.ResetColor();
  }
}

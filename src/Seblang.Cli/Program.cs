using Seblang;
using Seblang.Cli;

if (!Options.TryParse(args, out var options, out var error))
{
  return UsageError(error);
}

if (!Source.TryRead(options.File, out var source, out error))
{
  return Fail(error);
}

var result = Pipeline.Parse(source);
switch (options.Kind)
{
  case DumpKind.Ast:
    Dump.Ast(result.Program);
    break;
  case DumpKind.Tokens:
    Dump.Tokens(result.Tokens);
    break;
  case DumpKind.None:
  default:
    break;
}

if (result.Diagnostics.Any())
{
  DiagnosticsReporter.Report(result.Diagnostics, options.File);
  return 1;
}

return 0;

static int UsageError(string message)
{
  WriteError(message);
  Console.Error.WriteLine("usage: seblang <file.sl> [--tokens | --ast]");
  return 2;
}

static int Fail(string message)
{
  WriteError(message);
  return 1;
}

static void WriteError(string message)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"error: {message}");
  Console.ResetColor();
}

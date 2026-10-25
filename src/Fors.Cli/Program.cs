using Fors;
using Fors.Cli;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (!Options.TryParse(args, out var options, out var error))
{
  return UsageError(error);
}

if (!Source.TryRead(options.File, out var source, out error))
{
  return Fail(error);
}

if (options.Kind == DumpKind.None)
{
  var diagnostics = Pipeline.Run(source, Console.Out);
  if (diagnostics.Any())
  {
    DiagnosticsReporter.Report(diagnostics, options.File);
    return 1;
  }

  return 0;
}

if (options.Kind == DumpKind.Bytecode)
{
  var compiled = Pipeline.Compile(source);
  Dump.Bytecode(compiled.Disassembly);
  if (compiled.Diagnostics.Any())
  {
    DiagnosticsReporter.Report(compiled.Diagnostics, options.File);
    return 1;
  }

  return 0;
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
  Console.Error.WriteLine("usage: fors <file.fors> [--tokens | --ast | --bytecode]");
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

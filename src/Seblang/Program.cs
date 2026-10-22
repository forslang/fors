using Seblang;

if (!Options.TryParse(args, out var options, out var error))
{
  Console.Error.WriteLine($"error: {error}");
  Console.Error.WriteLine("usage: seblang <file.sl> [--tokens | --ast]");
  return 2;
}

string source;
try
{
  source = File.ReadAllText(options.File);
}
catch (FileNotFoundException)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"error: file not found: '{options.File}'");
  Console.ResetColor();
  return 1;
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
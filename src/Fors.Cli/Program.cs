using Fors.Cli;
using Fors.Cli.Commands;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var root = new ForsCommand();

var parsed = root.Parse(args);
if (parsed.Errors.Any())
{
  ConsoleWriter.WriteParseErrors(parsed.Errors);
  return ExitCode.Usage;
}

return parsed.Invoke();

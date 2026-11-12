using Fors.Cli;
using Fors.Cli.Commands;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var root = new ForsCommand();

var parsed = root.Parse(args);
var errors = ForsCommand.UsageErrors(parsed);
if (errors.Count > 0)
{
  ConsoleWriter.WriteParseErrors(errors);
  return ExitCode.Usage;
}

return parsed.Invoke();

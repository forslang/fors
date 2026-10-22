using Seblang;

var filepath = args.FirstOrDefault((arg) => !arg.StartsWith("--"));
var tokensFlag = args.Contains("--tokens");
var astFlag = args.Contains("--ast");

if (string.IsNullOrWhiteSpace(filepath) || (tokensFlag && astFlag))
{
  Console.Error.WriteLine("usage: seblang <file.sl> [--tokens | --ast]");
  return 1;
}

string source;
try
{
  source = File.ReadAllText(filepath);
}
catch (FileNotFoundException)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"error: file not found: '{filepath}'");
  Console.ResetColor();
  return 1;
}

var result = Pipeline.Parse(source);
if (tokensFlag)
{
  Dump.Tokens(result.Tokens);
}
if (astFlag)
{
  Dump.Ast(result.Program);
}
if (result.Diagnostics.Any())
{
  DiagnosticsReporter.Report(result.Diagnostics, filepath);
  return 1;
}

return 0;
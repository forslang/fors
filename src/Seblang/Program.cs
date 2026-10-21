using Seblang;
using Seblang.Lexing;
using Seblang.Parsing;
using Seblang.Syntax;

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

var diagnostics = new DiagnosticBag();

var lexer = new Lexer(source, diagnostics);
var lexerResult = lexer.Tokenize();
var tokens = Terminators.Insert(lexerResult.Tokens);
if (tokensFlag)
{
  foreach (var token in tokens)
  {
    var linecol = $"{token.Span.Start.Line}:{token.Span.Start.Column}";
    Console.Out.WriteLine($"{linecol,-8}{token.Kind,-16}{token.Text.Replace("\n", "\\n")}");
  }
}

var parser = new Parser(tokens, diagnostics);
var program = parser.Parse();
if (astFlag)
{
  Console.Out.WriteLine(Printer.Print(program));
}

if (diagnostics.Any())
{
  Console.ForegroundColor = ConsoleColor.Red;
  foreach (var d in diagnostics.OrderBy(d => d.Span.Start.Index))
  {
    Console.Error.WriteLine($"{filepath}:{d.Span.Start.Line}:{d.Span.Start.Column}: error: {d.Message}");
  }
  Console.ResetColor();
  return 1;
}

return 0;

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

IReadOnlyList<Token> tokens;
try
{
  var lexer = new Lexer(source);
  tokens = Terminators.Insert(lexer.Tokenize());
  if (tokensFlag)
  {
    foreach (var token in tokens)
    {
      var linecol = $"{token.Span.Start.Line}:{token.Span.Start.Column}";
      Console.Out.WriteLine($"{linecol,-8}{token.Kind,-16}{token.Text.Replace("\n", "\\n")}");
    }
  }
}
catch (LexerException ex)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"{filepath}:{ex.Position.Line}:{ex.Position.Column}: error: {ex.Message}");
  Console.ResetColor();
  return 1;
}

try
{
  var parser = new Parser(tokens);
  var exp = parser.Parse();
  if (astFlag)
  {
    Console.Out.WriteLine(Printer.Print(exp));
  }
}
catch (ParseException ex)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"{filepath}:{ex.Span.Start.Line}:{ex.Span.Start.Column}: error: {ex.Message}");
  Console.ResetColor();
  return 1;
}


return 0;

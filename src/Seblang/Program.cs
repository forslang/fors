using Seblang.Lexing;

var filepath = args.FirstOrDefault((arg) => !arg.StartsWith("--"));
var tokensFlag = args.Contains("--tokens");

if (string.IsNullOrWhiteSpace(filepath))
{
  Console.Error.WriteLine("usage: seblang <file.sl> [--tokens]");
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
catch (Exception ex)
{
  Console.ForegroundColor = ConsoleColor.Red;
  Console.Error.WriteLine($"error: '{ex.Message}'");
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
      var linecol = $"{token.Position.Line}:{token.Position.Column}";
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

return 0;

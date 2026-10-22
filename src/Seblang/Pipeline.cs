using Seblang.Lexing;
using Seblang.Parsing;

namespace Seblang;

public static class Pipeline
{
  public static ParseResult Parse(string source)
  {
    var diagnostics = new DiagnosticBag();
    var lexer = new Lexer(source, diagnostics);
    var lexerResult = lexer.Tokenize();
    var tokens = Terminators.Insert(lexerResult.Tokens);
    var program = new Parser(tokens, diagnostics).Parse();
    return new ParseResult(tokens,
      lexerResult.Comments,
      program,
      [
        .. diagnostics.OrderBy(d => d.Span.Start.Index)
      ]);
  }
}

using Seblang.Compiling;
using Seblang.Lexing;
using Seblang.Parsing;
using Seblang.Runtime;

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

  public static IReadOnlyList<Diagnostic> Run(string source, TextWriter output)
  {
    var parsed = Parse(source);
    if (parsed.Diagnostics.Any()) return parsed.Diagnostics;
    var diagnostics = new DiagnosticBag();
    var compiler = new Compiler(parsed.Program, diagnostics);
    var chunk = compiler.Compile();
    if (diagnostics.Any()) return [.. diagnostics.OrderBy(d => d.Span.Start.Index)];
    var vm = new VirtualMachine(chunk, output);
    var diagnostic = vm.Run();
    return diagnostic is not null ? [diagnostic] : [];
  }
}

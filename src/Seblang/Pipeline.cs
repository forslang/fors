using Seblang.Bytecode;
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

  public static CompileResult Compile(string source)
  {
    var diagnostics = TryCompile(source, out var chunk);
    var text = chunk is null ? "" : Disassembler.Disassemble(chunk);
    return new CompileResult(text, diagnostics);
  }

  private static IReadOnlyList<Diagnostic> TryCompile(string source, out Chunk? chunk)
  {
    chunk = null;
    var parsed = Parse(source);
    if (parsed.Diagnostics.Any()) return parsed.Diagnostics;
    var diagnostics = new DiagnosticBag();
    var compiler = new Compiler(parsed.Program, diagnostics);
    var compiled = compiler.Compile();
    if (diagnostics.Any()) return [.. diagnostics.OrderBy(d => d.Span.Start.Index)];
    chunk = compiled;
    return [];
  }
}

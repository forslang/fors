using Seblang.Lexing;
using Seblang.Syntax;

namespace Seblang.Cli;

public static class Dump
{
  public static void Tokens(IReadOnlyList<Token> tokens)
  {
    foreach (var token in tokens)
    {
      var linecol = $"{token.Span.Start.Line}:{token.Span.Start.Column}";
      Console.Out.WriteLine($"{linecol,-8}{token.Kind,-16}{token.Text.Replace("\n", "\\n")}");
    }
  }

  public static void Ast(ProgramNode program)
  {
    Console.Out.WriteLine(Printer.Print(program));
  }

  public static void Bytecode(string disassembly)
  {
    Console.Out.Write(disassembly);
  }
}

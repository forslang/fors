using Seblang.Lexing;
using Seblang.Syntax;

namespace Seblang.Parsing;

public record ParseResult(
  IReadOnlyList<Token> Tokens,
  IReadOnlyList<Token> Comments,
  ProgramNode Program,
  IReadOnlyList<Diagnostic> Diagnostics
);

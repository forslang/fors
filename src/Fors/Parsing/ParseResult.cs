using Fors.Lexing;
using Fors.Syntax;

namespace Fors.Parsing;

public record ParseResult(
  IReadOnlyList<Token> Tokens,
  IReadOnlyList<Token> Comments,
  ProgramNode Program,
  IReadOnlyList<Diagnostic> Diagnostics
);

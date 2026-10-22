namespace Seblang.Syntax;

public sealed record ParameterDeclaration(string Name, TypeNode Type, Span Span);

public sealed record FunctionDeclaration(
  string Name,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  BlockExpression Body,
  Span Span);

public sealed record ProgramNode(IReadOnlyList<FunctionDeclaration> Functions, IReadOnlyList<Statement> Statements);

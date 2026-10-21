namespace Seblang.Syntax;

internal sealed record ParameterDeclaration(string Name, TypeNode Type, Position Position);

internal sealed record FunctionDeclaration(string Name, IReadOnlyList<ParameterDeclaration> Parameters, TypeNode? ReturnType, BlockExpression Body, Position Position);

internal sealed record ProgramDeclaration(IReadOnlyList<FunctionDeclaration> Functions, IReadOnlyList<Statement> Statements);

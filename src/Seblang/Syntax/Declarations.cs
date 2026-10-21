namespace Seblang.Syntax;

internal sealed record ParameterDeclaration(string Name, TypeNode Type, Span Span);

internal sealed record FunctionDeclaration(string Name, IReadOnlyList<ParameterDeclaration> Parameters, TypeNode? ReturnType, BlockExpression Body, Span Span);

internal sealed record ProgramNode(IReadOnlyList<FunctionDeclaration> Functions, IReadOnlyList<Statement> Statements);

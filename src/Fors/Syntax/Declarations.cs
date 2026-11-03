namespace Fors.Syntax;

public sealed record ParameterDeclaration(string Name, TypeNode Type, Span Span);

public sealed record TypeParameter(string Name, Span Span);

public sealed record FunctionDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<TypeParameter> TypeParameters,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  BlockExpression Body,
  Span Span);

public sealed record NativeFunctionDeclaration(
  string Name,
  IReadOnlyList<TypeParameter> TypeParameters,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  Span Span);

public sealed record UseName(string Text, Span Span);

public sealed record UseItem(UseName Name, UseName? Alias, Span Span);

public sealed record UseDeclaration(
  IReadOnlyList<UseName> Path,
  UseName? Alias,
  IReadOnlyList<UseItem>? Items,
  Span Span);

public sealed record ProgramNode(
  IReadOnlyList<UseDeclaration> Uses,
  IReadOnlyList<FunctionDeclaration> Functions,
  IReadOnlyList<NativeFunctionDeclaration> NativeFunctions,
  IReadOnlyList<Statement> Statements);

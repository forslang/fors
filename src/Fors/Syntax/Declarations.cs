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
  Span Span)
{
  // `pub fn`: other files that use the module can call it.
  public bool IsPublic { get; init; }
}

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
  IReadOnlyList<Statement> Statements)
{
  public IReadOnlyList<StructDeclaration> Structs { get; init; } = [];

  public IReadOnlyList<EnumDeclaration> Enums { get; init; } = [];
}

// `enum Shape { Circle(int), Rect(int, int) }`: a value that is one of its
// cases, each holding values of its own types (or none: `Red`). Cases are
// separated by commas or line breaks, and used by their bare names.
public sealed record EnumDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<EnumCase> Cases,
  Span Span)
{
  // `enum Result[T, E] { … }`: the names its cases' types may use.
  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];

  // `pub enum`: other files that use the module can use it and its cases.
  public bool IsPublic { get; init; }
}

public sealed record EnumCase(string Name, Span NameSpan, IReadOnlyList<TypeNode> Types, Span Span);

// `struct Point { x: int, y: int = 0 }`: a record of named fields, each
// with a type and maybe a default (a literal, or a list or map of them).
public sealed record StructDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<FieldDeclaration> Fields,
  Span Span)
{
  // `struct LogLine[T] { … }`: the names its fields' types may use.
  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];

  // `pub struct`: other files that use the module can use it.
  public bool IsPublic { get; init; }
}

public sealed record FieldDeclaration(string Name, Span NameSpan, TypeNode Type, Expression? Default, Span Span);

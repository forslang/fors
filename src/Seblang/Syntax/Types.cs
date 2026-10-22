namespace Seblang.Syntax;

internal abstract record TypeNode(Span Span);

internal sealed record NamedType(string Name, Span Span) : TypeNode(Span);

internal sealed record ListType(TypeNode Element, Span Span) : TypeNode(Span);

internal sealed record MapType(TypeNode Key, TypeNode Value, Span Span) : TypeNode(Span);

internal sealed record FunctionType(IReadOnlyList<TypeNode> Parameters, TypeNode? ReturnType, Span Span) : TypeNode(Span);

internal sealed record ErrorType(Span Span) : TypeNode(Span);

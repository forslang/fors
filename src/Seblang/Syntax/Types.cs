namespace Seblang.Syntax;

public abstract record TypeNode(Span Span);

public sealed record NamedType(string Name, Span Span) : TypeNode(Span);

public sealed record ListType(TypeNode Element, Span Span) : TypeNode(Span);

public sealed record MapType(TypeNode Key, TypeNode Value, Span Span) : TypeNode(Span);

public sealed record FunctionType(IReadOnlyList<TypeNode> Parameters, TypeNode? ReturnType, Span Span) : TypeNode(Span);

public sealed record ErrorType(Span Span) : TypeNode(Span);

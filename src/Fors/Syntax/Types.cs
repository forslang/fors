namespace Fors.Syntax;

public abstract record TypeNode(Span Span);

public sealed record NamedType(string Name, Span Span) : TypeNode(Span);

public sealed record ListType(TypeNode Element, Span Span) : TypeNode(Span);

public sealed record MapType(TypeNode Key, TypeNode Value, Span Span) : TypeNode(Span);

public sealed record FunctionType(IReadOnlyList<TypeNode> Parameters, TypeNode? ReturnType, Span Span) : TypeNode(Span);

public sealed record ErrorType(Span Span) : TypeNode(Span);

// `int?`: the inner type or none.
public sealed record OptionalType(TypeNode Inner, Span Span) : TypeNode(Span);

// A type a lambda leaves out (`fn(x) { … }`), for the type checker to work
// out from where the lambda is used; an empty span right after the name.
public sealed record InferredType(Span Span) : TypeNode(Span);

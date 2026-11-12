namespace Fors.Syntax;

public abstract record TypeNode(Span Span);

// Arguments are a generic struct's type arguments: `LogLine[int]`.
public sealed record NamedType(string Name, Span Span, IReadOnlyList<TypeNode>? Arguments = null) : TypeNode(Span);

public sealed record ListType(TypeNode Element, Span Span) : TypeNode(Span);

public sealed record MapType(TypeNode Key, TypeNode Value, Span Span) : TypeNode(Span);

public sealed record FunctionType(IReadOnlyList<TypeNode> Parameters, TypeNode? ReturnType, Span Span) : TypeNode(Span);

public sealed record ErrorType(Span Span) : TypeNode(Span);

// `int?`: the inner type or none.
public sealed record OptionalType(TypeNode Inner, Span Span) : TypeNode(Span);

// A type a lambda leaves out (`fn(x) { … }`), for the type checker to work
// out from where the lambda is used; an empty span right after the name.
public sealed record InferredType(Span Span) : TypeNode(Span);

// `(int, string)`: a tuple of values of these types, two or more.
public sealed record TupleType(IReadOnlyList<TypeNode> Elements, Span Span) : TypeNode(Span);

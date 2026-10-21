namespace Seblang.Syntax;

internal abstract record TypeNode(Position Position);

internal sealed record NamedType(string Name, Position Position) : TypeNode(Position);

internal sealed record ListType(TypeNode Element, Position Position) : TypeNode(Position);

internal sealed record MapType(TypeNode Key, TypeNode Value, Position Position) : TypeNode(Position);

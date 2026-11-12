namespace Fors.Checking;

// A name bound with `->` and no written type, with the type it got, for the
// editor's type hints: NameEnd is where the name ends, ValueEnd where the
// bound value does. Obvious when the value says its type itself (a literal,
// a struct made by name), where a hint would add nothing.
internal sealed record CheckedBind(Position NameEnd, TypeSymbol Type, Position ValueEnd, bool Obvious);

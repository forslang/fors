namespace Fors;

// A name bound without a written type whose type isn't obvious from its
// value, for an editor's type hint after the name (`-> total` and `: int`).
// ValueEnd is where the bound value ends, so a hint for the pipe stage there
// isn't repeated.
public sealed record BindHint(Position End, string Type, Position ValueEnd);

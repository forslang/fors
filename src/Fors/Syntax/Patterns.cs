namespace Fors.Syntax;

// What a match arm's value must look like. Patterns appear in match arms,
// and (only names, `_` and tuples of them) where a tuple is taken apart:
// `-> (a, b)`, `=> (a, b)`, `for (k, v)` and `then (a, b)`; so they are a
// hierarchy of their own, as types are.
public abstract record Pattern(Span Span);

// `_`: any value, bound to nothing.
public sealed record WildcardPattern(Span Span) : Pattern(Span);

// `n`: any value, bound to the name in the arm's body.
public sealed record BindingPattern(string Name, Span Span) : Pattern(Span);

// `0`, `-1`, `"a"`, `true`, `none`: a value equal to the literal.
public sealed record LiteralPattern(Expression Value, Span Span) : Pattern(Span);

// `Circle(r)`, `Red`, `shapes.Circle(_)`: a value of that case, its values
// matching the patterns inside (null for a case written without
// parentheses). Name is the case's name as written, dotted through a module.
public sealed record CasePattern(string Name, Span NameSpan, IReadOnlyList<Pattern>? Arguments, Span Span)
  : Pattern(Span);

// `width: w` inside a case pattern: the case's value of that name, matching
// the pattern. A bare name, `Rect(width)`, is a BindingPattern of that name.
public sealed record NamedPattern(string Name, Span NameSpan, Pattern Pattern, Span Span) : Pattern(Span);

// `(a, _)`, `(0, y)`: a tuple of as many values, each matching its pattern.
public sealed record TuplePattern(IReadOnlyList<Pattern> Elements, Span Span) : Pattern(Span);

// `[]`, `[a, b]`, `[first, ..rest]`, `[..init, last]`, `["files", ..]`: a
// list of exactly as many items as it has patterns, or with a `..` (Rest)
// at least as many as the patterns before and after it, each item matching
// its pattern.
public sealed record ListPattern(IReadOnlyList<Pattern> Prefix, RestPattern? Rest, IReadOnlyList<Pattern> Suffix,
  Span Span) : Pattern(Span);

// `..rest` or `..` in a list pattern: the items between the patterns before
// and after it, bound as a list to Name (null for a bare `..`).
public sealed record RestPattern(string? Name, Span NameSpan, Span Span);

// `Red | Green`, `(Get, []) | (Head, [])`: a value matching any of the
// alternatives, tried in order. Every alternative binds the same names, with
// the same types, so the arm's body sees them whichever one matched.
public sealed record OrPattern(IReadOnlyList<Pattern> Alternatives, Span Span) : Pattern(Span);

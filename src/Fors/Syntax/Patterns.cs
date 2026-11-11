namespace Fors.Syntax;

// What a match arm's value must look like. Patterns only appear in match
// arms, so they are a hierarchy of their own, as types are.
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

namespace Fors.Syntax;

public abstract record Expression(Span Span);

// IsPiped: written as a pipe stage (`a >> f(b)`), which the parser rewrote
// into this call, so the editor can show the type each stage gives.
public sealed record CallExpression(
  Expression Callee,
  IReadOnlyList<Expression> Arguments,
  Span Span,
  bool IsPiped = false)
  : Expression(Span);

public sealed record IntLiteralExpression(long Value, Span Span) : Expression(Span);

public sealed record FloatLiteralExpression(double Value, Span Span) : Expression(Span);

public sealed record StringLiteralExpression(string Value, Span Span) : Expression(Span);

// "a {x} b": text parts (string literals) and expressions, in order; the
// value is each shown as print would show it, joined.
public sealed record InterpolatedStringExpression(IReadOnlyList<Expression> Parts, Span Span) : Expression(Span);

public sealed record BoolLiteralExpression(bool Value, Span Span) : Expression(Span);

public sealed record NoneLiteralExpression(Span Span) : Expression(Span);

public sealed record NameExpression(string Name, Span Span) : Expression(Span);

public sealed record UnaryExpression(UnaryOperator Operator, Expression Operand, Span Span) : Expression(Span);

public sealed record BinaryExpression(BinaryOperator Operator, Expression Left, Expression Right, Span Span)
  : Expression(Span);

public sealed record RangeExpression(Expression Start, Expression End, bool Inclusive, Span Span) : Expression(Span);

// `1..`: the ints from the start on, for ever, as a lazy sequence
// (std.seqs.count_from), since a range must have an end.
public sealed record EndlessRangeExpression(Expression Start, Span Span) : Expression(Span);

public sealed record ListLiteralExpression(IReadOnlyList<Expression> Elements, Span Span) : Expression(Span);

public sealed record MapEntry(Expression Key, Expression Value, Span Span);

public sealed record MapLiteralExpression(IReadOnlyList<MapEntry> Entries, Span Span) : Expression(Span);

// With Bind (`if row >> get(k) -> v { … }`), the condition is an optional
// value rather than a bool: the then-branch runs when it isn't none, with
// the value as Bind, and the else-branch when it is.
public sealed record IfExpression(
  Expression Condition,
  BlockExpression Then,
  Expression? Else,
  Span Span,
  string? Bind = null,
  Span? BindSpan = null) : Expression(Span)
{
  // `if value -> (a, b) { … }`: Bind is then a hidden name, which the
  // then-branch's first statement (a TupleBindStatement marked
  // FromParameter) takes apart.
  public TuplePattern? BindPattern { get; init; }
}

public sealed record ForExpression(
  Expression Iterable,
  string Variable,
  Span VariableSpan,
  BlockExpression Body,
  Span Span)
  : Expression(Span)
{
  // `for (k, v) { … }`: each item taken apart into names instead of one
  // (Variable is then empty and VariableSpan the pattern's).
  public TuplePattern? Pattern { get; init; }
}

// `(1, "a")`: a fixed number of values side by side, two or more.
public sealed record TupleExpression(IReadOnlyList<Expression> Elements, Span Span) : Expression(Span);

// `x >> (f, g)`: the value given to each stage, the results as a tuple. In
// each stage a PipedValueExpression stands for the value, computed once.
public sealed record FanOutExpression(Expression Value, IReadOnlyList<Expression> Stages, Span Span)
  : Expression(Span);

public sealed record BlockExpression(IReadOnlyList<Statement> Statements, Span Span) : Expression(Span);

public sealed record ParenthesizedExpression(Expression Inner, Span Span) : Expression(Span);

public sealed record LambdaExpression(
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  BlockExpression Body,
  Span Span) : Expression(Span);

public sealed record ThenExpression(Expression Value, string Variable, Span VariableSpan, BlockExpression Body, Span Span)
  : Expression(Span)
{
  // `then (a, b) { … }`: the value taken apart into names instead of one.
  public TuplePattern? Pattern { get; init; }
}

public sealed record FieldExpression(Expression Target, string Name, Span Span) : Expression(Span);

// `value ?>> stage`: none when the value is none, otherwise the stage with
// the value where PipedValueExpression stands in it (as the call's first
// argument, a for's list or a then's value).
public sealed record OptionalPipeExpression(Expression Value, Expression Stage, Span Span) : Expression(Span);

// `name: value` among a call's arguments, which creates a struct
// (`Point(x: 1, y: 2)`) or changes fields in a with.
// `..article without(author)` among a struct creation's arguments: the
// fields of another struct value, all but those left out, each going to
// the field of its name.
public sealed record SpreadExpression(Expression Value, IReadOnlyList<UseName> Without, Span Span) : Expression(Span);

public sealed record NamedArgumentExpression(string Name, Span NameSpan, Expression Value, Span Span)
  : Expression(Span);

// `p with(x: 2)` or `p >> with(x: 2)`: a copy of the struct with those
// fields changed.
public sealed record WithExpression(Expression Target, IReadOnlyList<Expression> Arguments, Span Span)
  : Expression(Span);

// `?? continue`, `?? break` or `?? return x`: a jump as a fallback, which
// never finishes, so `row >> get(k) ?? continue` is a plain value.
public sealed record JumpExpression(Statement Jump, Span Span) : Expression(Span);

// `value >> f(1, _)`: a pipe stage whose arguments say where the value goes
// with `_` (also as a named field's value), instead of it going first. The
// value is computed once and stands in for every `_` in the stage.
public sealed record PlaceholderPipeExpression(Expression Value, Expression Stage, Span Span) : Expression(Span);

// Where the value of a `?>>` goes in its stage; its span is the value's.
public sealed record PipedValueExpression(Span Span) : Expression(Span);

public sealed record ErrorExpression(Span Span) : Expression(Span);

// `comptime fib(30)`: worked out while compiling, its value a constant of
// the program (see Pipeline.Comptime).
public sealed record ComptimeExpression(Expression Inner, Span Span) : Expression(Span);

// `x?`: the value inside an Ok (or a value that isn't none), or else the
// Err (or none) returned from the function at once.
public sealed record TryExpression(Expression Operand, Span Span) : Expression(Span);

// `value >> match { pattern { … } … }`: the first arm whose pattern fits the
// value runs, and its block gives the match's value.
// KeywordSpan is the word `match`, where an arm that is missing is reported.
public sealed record MatchExpression(Expression Value, Span KeywordSpan, IReadOnlyList<MatchArm> Arms, Span Span)
  : Expression(Span);

public sealed record MatchArm(Pattern Pattern, BlockExpression Body, Span Span);

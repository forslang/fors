namespace Fors.Syntax;

public abstract record Statement(Span Span);

public sealed record ExpressionStatement(Expression Expression, Span Span) : Statement(Span);

// Type is the annotation after the name (`-> mut best: int?`), if any.
public sealed record BindStatement(
  Expression Value,
  string Name,
  Span NameSpan,
  bool Mutable,
  Span Span,
  TypeNode? Type = null) : Statement(Span)
{
  // `10 -> pub limit`: other files that use the module can read it.
  public bool IsPublic { get; init; }
}

// With Fields (`v => p.pos.x`), a field of the struct in a mut variable
// gets the value: the variable is a copy with that field changed.
public sealed record AssignStatement(
  Expression Value,
  string Name,
  Span NameSpan,
  Span Span,
  IReadOnlyList<(string Name, Span Span)>? Fields = null) : Statement(Span);

public sealed record WhileStatement(Expression Condition, BlockExpression Body, Span Span) : Statement(Span);

public sealed record ContinueStatement(Span Span) : Statement(Span);

public sealed record BreakStatement(Expression? Value, Span Span) : Statement(Span);

public sealed record ReturnStatement(Expression? Value, Span Span) : Statement(Span);

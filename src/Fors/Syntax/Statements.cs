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
  TypeNode? Type = null)
  : Statement(Span);

public sealed record AssignStatement(Expression Value, string Name, Span NameSpan, Span Span) : Statement(Span);

public sealed record WhileStatement(Expression Condition, BlockExpression Body, Span Span) : Statement(Span);

public sealed record ContinueStatement(Span Span) : Statement(Span);

public sealed record BreakStatement(Expression? Value, Span Span) : Statement(Span);

public sealed record ReturnStatement(Expression? Value, Span Span) : Statement(Span);

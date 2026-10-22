namespace Seblang.Syntax;

public abstract record Statement(Span Span);

public sealed record ExpressionStatement(Expression Expression, Span Span) : Statement(Span);

public sealed record BindStatement(Expression Value, string Name, bool Mutable, Span Span) : Statement(Span);

public sealed record AssignStatement(Expression Value, string Name, Span Span) : Statement(Span);

public sealed record WhileStatement(Expression Condition, BlockExpression Body, Span Span) : Statement(Span);

public sealed record ContinueStatement(Span Span) : Statement(Span);

public sealed record BreakStatement(Expression? Value, Span Span) : Statement(Span);

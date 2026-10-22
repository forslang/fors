namespace Seblang.Syntax;

internal abstract record Statement(Span Span);

internal sealed record ExpressionStatement(Expression Expression, Span Span) : Statement(Span);

internal sealed record BindStatement(Expression Value, string Name, bool Mutable, Span Span) : Statement(Span);

internal sealed record AssignStatement(Expression Value, string Name, Span Span) : Statement(Span);

internal sealed record WhileStatement(Expression Condition, BlockExpression Body, Span Span) : Statement(Span);

internal sealed record ContinueStatement(Span Span) : Statement(Span);

internal sealed record BreakStatement(Expression? Value, Span Span) : Statement(Span);

namespace Seblang.Syntax;

internal abstract record Statement(Position Position);

internal sealed record ExpressionStatement(Expression Expression, Position Position) : Statement(Position);

internal sealed record BindStatement(Expression Value, string Name, bool Mutable, Position Position) : Statement(Position);

internal sealed record AssignStatement(Expression Value, string Name, Position Position) : Statement(Position);

internal sealed record WhileStatement(Expression Condition, BlockExpression Body, Position Position) : Statement(Position);

internal sealed record ContinueStatement(Position Position) : Statement(Position);

namespace Seblang.Syntax;

internal abstract record Expression(Position Position);

internal sealed record CallExpression(Expression Callee, IReadOnlyList<Expression> Arguments, Position Position) : Expression(Position);

internal sealed record IntLiteralExpression(int Value, Position Position) : Expression(Position);

internal sealed record StringLiteralExpression(string Value, Position Position) : Expression(Position);

internal sealed record BoolLiteralExpression(bool Value, Position Position) : Expression(Position);

internal sealed record NameExpression(string Name, Position Position) : Expression(Position);

internal sealed record UnaryExpression(UnaryOperator Operator, Expression Operand, Position Position) : Expression(Position);

internal sealed record BinaryExpression(BinaryOperator Operator, Expression Left, Expression Right, Position Position) : Expression(Position);

internal sealed record RangeExpression(Expression Start, Expression End, bool Inclusive, Position Position) : Expression(Position);

internal sealed record ListLiteralExpression(IReadOnlyList<Expression> Elements, Position Position) : Expression(Position);

internal sealed record IfExpression(Expression Condition, BlockExpression Then, Expression? Else, Position Position) : Expression(Position);

internal sealed record ForExpression(Expression Iterable, string Variable, BlockExpression Body, Position Position) : Expression(Position);

internal sealed record BlockExpression(IReadOnlyList<Statement> Statements, Position Position) : Expression(Position);

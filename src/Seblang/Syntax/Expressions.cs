namespace Seblang.Syntax;

internal abstract record Expression(Span Span);

internal sealed record CallExpression(Expression Callee, IReadOnlyList<Expression> Arguments, Span Span) : Expression(Span);

internal sealed record IntLiteralExpression(int Value, Span Span) : Expression(Span);

internal sealed record StringLiteralExpression(string Value, Span Span) : Expression(Span);

internal sealed record BoolLiteralExpression(bool Value, Span Span) : Expression(Span);

internal sealed record NameExpression(string Name, Span Span) : Expression(Span);

internal sealed record UnaryExpression(UnaryOperator Operator, Expression Operand, Span Span) : Expression(Span);

internal sealed record BinaryExpression(BinaryOperator Operator, Expression Left, Expression Right, Span Span) : Expression(Span);

internal sealed record RangeExpression(Expression Start, Expression End, bool Inclusive, Span Span) : Expression(Span);

internal sealed record ListLiteralExpression(IReadOnlyList<Expression> Elements, Span Span) : Expression(Span);

internal sealed record MapEntry(Expression Key, Expression Value, Span Span);

internal sealed record MapLiteralExpression(IReadOnlyList<MapEntry> Entries, Span Span) : Expression(Span);

internal sealed record IfExpression(Expression Condition, BlockExpression Then, Expression? Else, Span Span) : Expression(Span);

internal sealed record ForExpression(Expression Iterable, string Variable, BlockExpression Body, Span Span) : Expression(Span);

internal sealed record BlockExpression(IReadOnlyList<Statement> Statements, Span Span) : Expression(Span);

internal sealed record ParenthesizedExpression(Expression Inner, Span Span) : Expression(Span);

internal sealed record LambdaExpression(IReadOnlyList<ParameterDeclaration> Parameters, TypeNode? ReturnType, BlockExpression Body, Span Span) : Expression(Span);

internal sealed record ErrorExpression(Span Span) : Expression(Span);

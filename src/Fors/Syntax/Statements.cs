namespace Fors.Syntax;

public abstract record Statement(Span Span);

public sealed record ExpressionStatement(Expression Expression, Span Span) : Statement(Span);

// `fn walk(p: Pos): int { … }` inside a block: a function only that block
// sees, from its declaration on; it may call itself, and it copies the
// locals around it that it uses, as a lambda does.
public sealed record LocalFunctionStatement(FunctionDeclaration Function, Span Span) : Statement(Span);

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

// `pair -> (low, high)`, `-> mut (a, b)`: the tuple's items bound to names
// (or `_`, or tuples of names), each a bind of its own.
public sealed record TupleBindStatement(Expression Value, TuplePattern Pattern, bool Mutable, Span Span)
  : Statement(Span)
{
  // Made by the parser for a parameter written as a tuple (see
  // ParameterDeclaration.Pattern) or a binding if's tuple (see
  // IfExpression.BindPattern), so the printer leaves it out.
  public bool FromParameter { get; init; }
}

// `(b, a + b) => (a, b)`: the tuple's items assigned to mut variables, the
// whole value computed first.
public sealed record TupleAssignStatement(Expression Value, TuplePattern Targets, Span Span) : Statement(Span);

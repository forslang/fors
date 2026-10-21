namespace Seblang.Syntax;

internal enum BinaryOperator
{
  Add,
  Subtract,
  Multiply,
  Divide,
  Remainder,
  Concat,
  Equal,
  NotEqual,
  Less,
  Greater,
  LessEqual,
  GreaterEqual,
  And,
  Or,
}

internal static class BinaryOperatorExtensions
{
  extension(BinaryOperator op)
  {
    public string Symbol() => op switch
    {
      BinaryOperator.Add => "+",
      BinaryOperator.Subtract => "-",
      BinaryOperator.Multiply => "*",
      BinaryOperator.Divide => "/",
      BinaryOperator.Equal => "==",
      BinaryOperator.NotEqual => "!=",
      BinaryOperator.And => "&&",
      BinaryOperator.Greater => ">",
      BinaryOperator.GreaterEqual => ">=",
      BinaryOperator.Less => "<",
      BinaryOperator.LessEqual => "<=",
      BinaryOperator.Concat => "++",
      BinaryOperator.Or => "||",
      BinaryOperator.Remainder => "%",
      _ => op.ToString()
    };
  }
}

internal enum UnaryOperator
{
  Negate,
  Not,
}

internal static class UnaryOperatorExtensions
{
  extension(UnaryOperator op)
  {
    public string Symbol() => op switch
    {
      UnaryOperator.Negate => "-",
      UnaryOperator.Not => "!",
      _ => op.ToString()
    };
  }
}

namespace Seblang.Syntax;

public enum BinaryOperator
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

public static class BinaryOperatorExtensions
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

public enum UnaryOperator
{
  Negate,
  Not,
}

public static class UnaryOperatorExtensions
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

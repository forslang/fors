namespace Seblang.Runtime;

internal class RuntimeError : Exception
{
  public RuntimeError() : base()
  {
  }

  public RuntimeError(string? message) : base(message)
  {
  }

  public RuntimeError(string? message, Exception? innerException) : base(message, innerException)
  {
  }
}

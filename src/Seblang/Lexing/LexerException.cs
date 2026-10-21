namespace Seblang.Lexing;

internal class LexerException : Exception
{
  public Position Position { get; }

  public LexerException(string? message, Position position) : base(message)
  {
    Position = position;
  }

  public LexerException(string? message, Position position, Exception? innerException) : base(message, innerException)
  {
    Position = position;
  }
}

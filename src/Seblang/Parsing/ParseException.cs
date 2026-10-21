namespace Seblang.Parsing;

internal class ParseException : Exception
{
  public Position Position { get; }

  public ParseException(string? message, Position position) : base(message)
  {
    Position = position;
  }

  public ParseException(string? message, Position position, Exception? innerException) : base(message, innerException)
  {
    Position = position;
  }
}

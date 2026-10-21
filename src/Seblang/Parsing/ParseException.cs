namespace Seblang.Parsing;

internal class ParseException : Exception
{
  public Span Span { get; }

  public ParseException(string? message, Span span) : base(message)
  {
    Span = span;
  }

  public ParseException(string? message, Span span, Exception? innerException) : base(message, innerException)
  {
    Span = span;
  }
}

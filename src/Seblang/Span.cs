namespace Seblang;

internal record Span(Position Start, Position End)
{
  public static Span Join(Span from, Span to)
  {
    return new(from.Start, to.End);
  }

  public static Span Empty(Position at)
  {
    return new(at, at);
  }
}

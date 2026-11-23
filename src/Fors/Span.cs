namespace Fors;

public record Span(Position Start, Position End)
{
  public static Span Join(Span from, Span to)
  {
    return new(from.Start, to.End);
  }

  public static Span Empty(Position at)
  {
    return new(at, at);
  }

  // The span of code that has no place in the program being run, such as a
  // standard library function's instructions: line 0, which no real span has.
  internal static Span Hidden { get; } = Empty(new Position(0, 0, 0));

  internal bool IsHidden => Start.Line == 0;

  // Written by the compiler for a derive, not by hand (Position.Derived).
  internal bool IsDerived => Start.Derived != 0;
}

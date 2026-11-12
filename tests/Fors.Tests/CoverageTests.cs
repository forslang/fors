namespace Fors.Tests;

// A match must cover every value, checked exactly at any depth (inside
// tuples, cases and optionals), and an arm the ones above already cover is
// never reached. What isn't covered is named as patterns.
public class CoverageTests
{
  private const string Shapes = "enum Shape { Circle(int), Rect(int, int), Empty }\nenum Flag { On, Off }\n";

  private static IReadOnlyList<Diagnostic> Problems(string source)
  {
    var result = Pipeline.Compile(Shapes + source);
    return [.. result.Diagnostics, .. result.Warnings];
  }

  private static string[] Messages(string source) => [.. Problems(source).Select(d => d.Message)];

  [Theory]
  [InlineData("(true, false) >> match { (true, _) { 1 } (false, _) { 2 } } -> _x")]
  [InlineData("(On, Off) >> match { (On, On) { 1 } (On, Off) { 2 } (Off, _) { 3 } } -> _x")]
  [InlineData("Ok(On) >> match { Ok(On) { 1 } Ok(Off) { 2 } Err(_) { 3 } } -> _x")]
  [InlineData("[1] >> get(0) >> match { none { 0 } n { n } } -> _x")]
  [InlineData("[On] >> get(0) >> match { none { 0 } On { 1 } Off { 2 } } -> _x")]
  [InlineData("[(true, On)] >> get(0) >> match { none { 0 } (true, _) { 1 } (false, On) { 2 } (_, Off) { 3 } } -> _x")]
  [InlineData("Circle(1) >> match { Circle(_) { 1 } Rect(0, _) { 2 } Rect(_, _) { 3 } Empty { 4 } } -> _x")]
  public void AMatchCoveringEverything_IsFine(string source)
  {
    Assert.Empty(Problems(source));
  }

  [Theory]
  [InlineData("(true, false) >> match { (true, true) { 1 } (false, _) { 2 } } -> _x", "(true, false)")]
  [InlineData("(On, Off) >> match { (On, _) { 1 } (_, On) { 2 } } -> _x", "(Off, Off)")]
  [InlineData("Ok(On) >> match { Ok(On) { 1 } Err(_) { 3 } } -> _x", "Ok(Off)")]
  [InlineData("Ok(On) >> match { Ok(_) { 1 } } -> _x", "Err(_)")]
  [InlineData("Empty >> match { Empty { 0 } Rect(1, _) { 1 } } -> _x", "Circle(_) and Rect(_, _)")]
  [InlineData("[On] >> get(0) >> match { On { 1 } Off { 2 } } -> _x", "none")]
  [InlineData("[On] >> get(0) >> match { none { 0 } On { 1 } } -> _x", "Off")]
  [InlineData("[1] >> get(0) >> match { 1 { 1 } } -> _x", "none and every int")]
  [InlineData("5 >> match { 1 { 1 } 2 { 2 } } -> _x", "every int")]
  public void AMatchLeavingValuesOut_NamesThem(string source, string missing)
  {
    Assert.Contains($"this match doesn't cover {missing}", Messages(source));
  }

  [Fact]
  public void ARecursiveEnum_IsCheckedToThePatternsDepth()
  {
    const string source = """
      enum Expr { Num(int), Add(Expr, Expr) }
      Num(1) >> match { Num(n) { n } Add(Num(a), _) { a } } -> _x
      Num(1) >> match { Num(n) { n } Add(Num(a), _) { a } Add(Add(_, _), _) { 0 } } -> _y
      """;

    Assert.Equal(["this match doesn't cover Add(Add(_, _), _)"], Messages(source).Where(m => m.Contains("cover")));
  }

  [Theory]
  [InlineData("(true, false) >> match { (true, _) { 1 } (_, false) { 2 } (false, true) { 3 } (true, true) { 4 } } -> _x", "(true, true)")]
  [InlineData("Ok(On) >> match { Ok(_) { 1 } Ok(On) { 2 } Err(_) { 3 } } -> _x", "Ok(On)")]
  [InlineData("5 >> match { 1 { 1 } 1 { 2 } _ { 3 } } -> _x", "1")]
  [InlineData("5 >> match { _ { 1 } n { n } } -> _x", "n")]
  public void AnArmTheOnesAboveCover_IsNeverReached(string source, string arm)
  {
    var warning = Assert.Single(Problems(source), d => d.Message.StartsWith("this arm is never reached", StringComparison.Ordinal));

    var text = Shapes + source;
    Assert.Equal(arm, text[warning.Span.Start.Index..warning.Span.End.Index]);
  }
}

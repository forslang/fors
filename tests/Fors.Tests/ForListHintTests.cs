namespace Fors.Tests;

// A `for` is a list of its rounds' values; where one value was wanted and
// a `for`'s list (or a name bound from one) came, the error says so.
public class ForListHintTests
{
  private static Diagnostic Error(string source) =>
    Assert.Single(Pipeline.Compile(source).Diagnostics);

  private const string Note =
    "take one with '>> get(0)', search with std.lists.find, or change a variable in the loop with '=>'";

  [Theory]
  // a searching loop bound as if it gave the value it found
  [InlineData("0..6 >> for k { if k > 3 { break k } } -> k\nk + 1 >> print", "expected int, found [int]", "k")]
  // pushing into a set inside a for
  [InlineData("Set([1]) -> mut seen\n[2, 3] >> for x { seen >> push(x) } => seen",
    "expected Set[int], found [Set[int]]", "[2, 3] >> for x { seen >> push(x) }")]
  [InlineData("fn f(n: int): int { n }\n0..3 >> for i { i } >> f", "expected int, found [int]", "0..3 >> for i { i }")]
  [InlineData("[1, 2] >> for x { x } -> xs: int", "expected int, found [int]", "[1, 2] >> for x { x }")]
  public void AForsList_WhereOneValueWasWanted_SaysWhy(string source, string message, string covered)
  {
    var error = Error(source);

    Assert.Equal(message, error.Message);
    Assert.Equal("a 'for' gives a list of its rounds' values", error.Hint);
    Assert.Equal([Note], error.NoteLines);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  // a list that isn't from a for
  [InlineData("[1, 2] -> k\nk + 1 >> print")]
  // a for's list where the items don't fit
  [InlineData("[1, 2] >> for x { x } -> xs\nxs ++ \"a\" >> print")]
  // a list where a list was wanted
  [InlineData("fn f(xs: [string]): int { 0 }\n[1] >> for x { x } >> f")]
  public void AnythingElse_GetsNoHint(string source)
  {
    Assert.Null(Error(source).Hint);
  }
}

namespace Fors.Tests;

// The type of a for: the list of its body's values and its `break x`
// values, with none left out, as the for skips it at runtime.
public class ForTypeTests
{
  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  [Theory]
  [InlineData("[1, 2] >> for x { x * 2 } -> r", "[int]")]
  [InlineData("[1, 2] >> for x { if x > 1 { break \"big\" } else { continue } } -> r", "[string]")]
  [InlineData("[1, 2] >> for x { if x > 1 { break x } else { x } } -> r", "[int]")]
  [InlineData("[1, 2] >> for x { if x > 1 { x } } -> r", "[int]")]
  [InlineData("[1, 2] >> for x { if x > 1 { break } else { continue } } -> r", "[unknown]")]
  [InlineData("[1, none] >> for x { x } -> r", "[int]")]
  [InlineData("[1, 2] >> for x { x >> print } -> r", "[unknown]")]
  public void AFor_IsAListOfItsBodyAndBreakValues(string source, string type)
  {
    Assert.Empty(Pipeline.Compile(source).Diagnostics);
    Assert.Equal(type, TypeOf(source, "r"));
  }

  [Fact]
  public void ABreakValueOfAnotherType_IsAnError()
  {
    const string source = "[1, 2] >> for x { if x > 1 { break \"big\" } else { x } } -> _r";
    var error = Assert.Single(Pipeline.Compile(source).Diagnostics);

    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal("\"big\"", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // A break inside a lambda or a while doesn't belong to the for around it.
  [Fact]
  public void ABreakInAnInnerLoop_BelongsToThatLoop()
  {
    const string source = "[1] >> for x {\n  [2] >> for y { break \"inner\" } -> _inner\n  x\n} -> r";

    Assert.Equal("[int]", TypeOf(source, "r"));
  }

  // Day 1's word search: a for that only breaks with a digit.
  [Fact]
  public void AForThatOnlyBreaks_HasTheBreaksType()
  {
    const string source = """
      ["one", "two"] -> words
      0..(words >> length) >> for k {
        if k == 1 { break (k + 1) >> string } else { continue }
      } -> found
      """;

    Assert.Equal("[string]", TypeOf(source, "found"));
  }
}

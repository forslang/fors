namespace Fors.Tests;

// `a..` where a range is wanted (an argument, a bind's type, a field) is a
// range without an end, whose end is the largest int and which prints as
// `3..`; anywhere else `1..` stays the endless sequence.
public class OpenRangeTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  [Theory]
  [InlineData("\"hello\" >> slice(2..)", "llo")]
  [InlineData("\"hello\" >> slice(0..)", "hello")]
  [InlineData("\"hello\" >> slice(5..)", "")]
  [InlineData("\"hello\" >> slice(9..)", "")]
  [InlineData("\"héllo👋\" >> slice(1..)", "éllo👋")]
  [InlineData("[1, 2, 3] >> slice(1..)", "[2, 3]")]
  [InlineData("[1, 2, 3] >> slice(3..)", "[]")]
  [InlineData("slice(\"abc\", 1..)", "bc")]
  public void ASliceFromAPosition_RunsToTheEnd(string expression, string expected) =>
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));

  [Fact]
  public void TheStart_IsAnyIntExpression()
  {
    Assert.Equal("ef\n", Run("fn rest(text: string, at: int): string { text >> slice(at + 1..) }\n"
                             + "\"abcdef\" >> rest(3) >> print"));
  }

  [Fact]
  public void ANegativeStart_IsTheSlicesError()
  {
    var error = Assert.Single(RunWithDiagnostics("\"ab\" >> slice(-1..) >> print").Diagnostics);
    Assert.Equal("a slice can't start at -1 (positions count from 0)", error.Message);
  }

  [Fact]
  public void ARangeWithoutAnEnd_PrintsWithoutOne()
  {
    Assert.Equal("3..\n3.. and 1..4\n", Run("(3..) -> r: range\nr >> print\n\"{r} and {1..=3}\" >> print"));
  }

  [Fact]
  public void ARangeParameter_TakesOne()
  {
    Assert.Equal("ors\n", Run("fn tail(text: string, positions: range): string { text >> slice(positions) }\n"
                              + "tail(\"fors\", 1..) >> print"));
  }

  [Fact]
  public void AReturnAndAField_TakeOne()
  {
    Assert.Equal("2..\n4..\nS(r: 5..)\n", Run("fn from_two(): range { 2.. }\nfn early(): range { return 4.. }\n"
                                              + "struct S { r: range }\nfrom_two() >> print\nearly() >> print\n"
                                              + "S(r: 5..) >> print"));
  }

  [Fact]
  public void ItHoldsEveryIntFromItsStart()
  {
    Assert.Equal("true\nfalse\n", Run("(3..) -> r: range\nr >> has(1000000000) >> print\nr >> has(2) >> print"));
  }

  [Fact]
  public void ALoopOverOne_GoesOnUntilItBreaks()
  {
    Assert.Equal("[5, 6, 7]\n", Run("(5..) -> r: range\nr >> for i { if i > 7 { break } else { i } } >> print"));
  }

  [Fact]
  public void ElsewhereItIsStillASequence()
  {
    Assert.Equal("[1, 2, 3]\n", Run("use std.seqs\n1.. >> seqs.take(3) >> seqs.to_list >> print"));
    Assert.Equal("[4, 5]\n", Run("use std.seqs\n4.. -> s\ns >> seqs.take(2) >> seqs.to_list >> print"));
  }

  [Fact]
  public void ASequence_IsntARange()
  {
    var error = Assert.Single(RunWithDiagnostics("4.. -> s\n\"abcdef\" >> slice(s) >> print").Diagnostics);
    Assert.Equal("expected range, found Seq[int]", error.Message);
  }
}

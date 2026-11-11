namespace Fors.Tests;

// exit(code), a prelude native of the never type: it stops the program at
// once, and the code reaches whoever ran it (the CLI exits with it). Being
// never, it fits wherever a value is expected, so a guard needs no value.
public class ExitTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics, int? Code) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    int? code = null;
    var diagnostics = Pipeline.Run(source, output, exited: c => code = c);
    return (output.ToString(), diagnostics, code);
  }

  [Fact]
  public void Exit_StopsTheProgram_WithItsCode()
  {
    var (output, diagnostics, code) = Run("\"before\" >> print\n3 >> exit\n\"after\" >> print");

    Assert.Equal("before\n", output);
    Assert.Empty(diagnostics);
    Assert.Equal(3, code);
  }

  [Fact]
  public void AProgramThatEnds_HasNoExitCode()
  {
    Assert.Null(Run("1 >> print").Code);
  }

  [Fact]
  public void Exit_StopsFromInsideFunctionsAndLoops()
  {
    const string source = """
      fn check(n: int): int {
        if n > 2 { n >> exit }
        n
      }
      1..10 >> for i { i >> check >> print }
      """;

    var (output, _, code) = Run(source);

    Assert.Equal("1\n2\n", output);
    Assert.Equal(3, code);
  }

  [Fact]
  public void Exit_HasTheNeverType_SoABranchNeedsNoValue()
  {
    const string source = """
      fn next(xs: [int]): int {
        xs >> get(5) -> found
        if found == none { 4 >> exit }
        found + 1
      }
      [1] >> next >> print
      """;

    var (_, diagnostics, code) = Run(source);

    Assert.Empty(diagnostics);
    Assert.Equal(4, code);
  }

  [Fact]
  public void Exit_InAMatchArm_LeavesTheOtherArmsType()
  {
    var analysis = Pipeline.Analyze("\"x\" >> parse_int >> match { Ok(n) { n } Err(_) { 1 >> exit } } -> value");

    Assert.Equal("int", analysis.Symbols.Last(s => s.Name == "value").Type);
  }

  [Fact]
  public void Exit_FromABuiltFile_GivesItsCode()
  {
    var built = Pipeline.Build("7 >> exit", "exit.fors");
    int? code = null;

    Pipeline.RunBytecode(built.Bytes, new StringWriter(), exited: c => code = c);

    Assert.Equal(7, code);
  }
}

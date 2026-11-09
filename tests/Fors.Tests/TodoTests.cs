namespace Fors.Tests;

// todo stops the program at the call, saying what isn't written yet. Its
// return type is never, so it fits wherever a value is expected.
public class TodoTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  [Fact]
  public void Todo_StopsTheProgramWithItsMessage()
  {
    const string source = """
      "before" >> print
      "part 2" >> todo
      "after" >> print
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal("before\n", output);
    Assert.Equal("not implemented yet: part 2", error.Message);
    Assert.Equal("\"part 2\" >> todo", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Todo_CalledDirectly_StopsTheProgram()
  {
    var (_, diagnostics) = RunWithDiagnostics("todo(\"parse\")");

    Assert.Equal("not implemented yet: parse", Assert.Single(diagnostics).Message);
  }

  // A body that is only a todo checks against any return type.
  [Fact]
  public void Todo_FitsAnUnfinishedFunctionBody()
  {
    const string source = """
      fn part2(lines: [string]): int {
        "part 2" >> todo
      }

      ["a"] >> part2 -> answer
      answer + 1 >> print
      """;

    var (_, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("not implemented yet: part 2", Assert.Single(diagnostics).Message);
  }

  // In one branch of an if, the other branch decides the type.
  [Fact]
  public void Todo_FitsOneBranchOfAnIf()
  {
    const string source = """
      fn describe(n: int): string {
        if n > 0 { "positive" } else { "negative numbers" >> todo }
      }

      5 >> describe >> print
      -1 >> describe >> print
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("positive\n", output);
    Assert.Equal("not implemented yet: negative numbers", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Todo_FitsAsAnArgument()
  {
    var (_, diagnostics) = RunWithDiagnostics("1 + (\"later\" >> todo) >> print");

    Assert.Equal("not implemented yet: later", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Todo_TakesAString()
  {
    var (output, diagnostics) = RunWithDiagnostics("5 >> todo");
    var error = Assert.Single(diagnostics);

    Assert.Equal("expected string, found int", error.Message);
    Assert.Equal("", output);
  }

  [Fact]
  public void AFunction_CanDeclareNever()
  {
    const string source = """
      fn fail(message: string): never {
        message >> todo
      }

      fn half(n: int): int {
        if n % 2 == 0 { n / 2 } else { "odd" >> fail }
      }

      4 >> half >> print
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);

    Assert.Empty(diagnostics);
    Assert.Equal("2\n", output);
  }
}

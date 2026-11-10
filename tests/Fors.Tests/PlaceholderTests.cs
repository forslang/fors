namespace Fors.Tests;

// The pipe placeholder: in a pipe stage's call, an argument written `_`
// (or a named field's value `_`) gets the piped value instead of it going
// first. The value is computed once, however many `_` there are.
public class PlaceholderTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static string Printed(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    return Fors.Syntax.Printer.Print(parsed.Program).Trim();
  }

  [Theory]
  [InlineData("x >> f(1, _)", "(>> x (call f 1 _))")]
  [InlineData("x >> f(_, _)", "(>> x (call f _ _))")]
  [InlineData("x >> P(value: _, n: 1)", "(>> x (call P (value: _) (n: 1)))")]
  [InlineData("x >> f(1)", "(call f x 1)")]
  [InlineData("x >> f(1, _) >> g", "(call g (>> x (call f 1 _)))")]
  [InlineData("x ?>> f(1, _)", "(?>> x (>> _ (call f 1 _)))")]
  public void APlaceholder_Parses(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Theory]
  [InlineData("10 >> std.math.clamp(0, _, 20) >> print", "10")]
  [InlineData("\",\" >> std.strings.split(\"a,b,c\", _) >> print", "[\"a\", \"b\", \"c\"]")]
  [InlineData("fn pair(a: int, b: int): [int] { [a, b] }\n3 >> pair(_, _) >> print", "[3, 3]")]
  [InlineData("fn sub(a: int, b: int): int { a - b }\n1 >> sub(10, _) >> print", "9")]
  public void ThePlaceholder_GetsThePipedValue(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run(source));
  }

  [Fact]
  public void ThePlaceholder_FillsAStructField()
  {
    const string source = """
      struct LogLine[T] {
        value: T
        log_level: string = "info"
      }
      fn double(n: int): int { n * 2 }
      fn log(line: LogLine[int]) { "[{line.log_level}] {line.value}" >> print }
      2 >> double >> LogLine(value: _, log_level: "warn") >> log
      """;

    Assert.Equal("[warn] 4\n", Run(source));
  }

  [Fact]
  public void TheValue_IsComputedOnce()
  {
    const string source = """
      fn loud(): int {
        "computed" >> print
        7
      }
      fn pair(a: int, b: int): [int] { [a, b] }
      loud() >> pair(_, _) >> print
      """;

    Assert.Equal("computed\n[7, 7]\n", Run(source));
  }

  [Fact]
  public void ThePlaceholder_IsTypeChecked()
  {
    var error = Assert.Single(Pipeline.Compile("fn f(a: int, b: string): int { a }\n\"x\" >> f(_, \"y\")").Diagnostics);

    Assert.Equal("expected int, found string", error.Message);
  }

  [Fact]
  public void ThePlaceholder_KeepsTheTypeOfTheStage()
  {
    var stage = Pipeline.Analyze("[1, 2]\n  >> std.lists.map(_, fn(n) { n * 2 })\n  >> std.lists.sum").Stages;

    Assert.Contains(stage, s => s.Type == "[int]");
  }

  [Theory]
  [InlineData("fn f(a: int): int { a }\nf(_)", "_")]
  [InlineData("fn f(a: int, b: int): int { a }\n2 >> f(1, _ + 1)", "_")]
  public void AMisplacedPlaceholder_IsExplained(string source, string covered)
  {
    var error = Pipeline.Compile(source).Diagnostics
      .Single(d => d.Message.StartsWith("'_' stands for", StringComparison.Ordinal));

    Assert.Equal("'_' stands for the piped value only as a whole argument of a pipe stage", error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // `_` is still a name to bind: only a pipe stage's argument means the value.
  [Fact]
  public void UnderscoreIsStillAName()
  {
    Assert.Equal("[0, 0]\n", Run("[1, 2] >> for _ { 0 } >> print"));
  }

  [Fact]
  public void APlaceholder_RunsFromABuiltFile()
  {
    var built = Pipeline.Build("1 >> std.math.clamp(5, _, 9) >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("5\n", output.ToString());
  }
}

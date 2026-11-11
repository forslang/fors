namespace Fors.Tests;

// The prelude's `enum Result[T, E] { Ok(T), Err(E) }`, visible in every
// program: taken apart with `>> match`, and an error when thrown away, so a
// failure is never lost without a trace. A program's own Result, or a case
// named Ok or Err, replaces the prelude's, as a program's fn replaces a
// built-in.
public class ResultTests
{
  private const string Parse = """
    fn parse(text: string): Result[int, string] {
      if text == "" { return Err("empty") }
      Ok(text >> int)
    }

    """;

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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Message, string Covered)[] Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => (d.MessageWithHint, Covered(source, d.Span)))];

  [Fact]
  public void Result_NeedsNoDeclaration()
  {
    Assert.Equal("Ok(5)\nErr(\"bad\")\n", Run("Ok(5) >> print\nErr(\"bad\") >> print"));
  }

  [Fact]
  public void AResult_IsTakenApartWithMatch()
  {
    const string source = Parse + """
      ["", "21"] >> for t {
        t >> parse >> match {
          Ok(n) { n * 2 }
          Err(message) { message >> length }
        }
      } >> print
      """;

    Assert.Equal("[5, 42]\n", Run(source));
  }

  [Fact]
  public void AResultsTypes_ComeFromWhereItGoes()
  {
    var analysis = Pipeline.Analyze(Parse + "\"1\" >> parse -> r\nr >> match { Ok(n) { n } Err(e) { 0 } } -> x");

    Assert.Equal("Result[int, string]", analysis.Symbols.Last(s => s.Name == "r").Type);
    Assert.Equal("int", analysis.Symbols.Last(s => s.Name == "n").Type);
    Assert.Equal("string", analysis.Symbols.Last(s => s.Name == "e").Type);
  }

  [Theory]
  [InlineData("\"5\" >> parse", "\"5\" >> parse")]
  [InlineData("Ok(1)", "Ok(1)")]
  [InlineData("fn g() { \"x\" >> parse }", "\"x\" >> parse")]
  [InlineData("fn g(): int {\n  \"x\" >> parse\n  1\n}", "\"x\" >> parse")]
  [InlineData("while false { Err(\"no\") }", "Err(\"no\")")]
  public void AResultThrownAway_IsAnError(string line, string covered)
  {
    var errors = Errors(Parse + line);

    Assert.Contains(errors, e => e.Covered == covered && e.Message.StartsWith("this Result[") && e.Message.EndsWith(
      "is thrown away (handle it with '>> match { … }', or bind it with '-> _' to drop it on purpose)"));
  }

  [Theory]
  [InlineData("\"5\" >> parse -> _")]
  [InlineData("\"5\" >> parse -> r\nr >> print")]
  [InlineData("[\"1\"] >> for t { t >> parse } -> rs\nrs >> print")]
  [InlineData("fn g(): Result[int, string] { \"x\" >> parse }\ng() >> print")]
  public void AResultThatIsUsed_IsFine(string line)
  {
    Assert.Empty(Errors(Parse + line));
  }

  [Fact]
  public void AProgramsOwnResult_ReplacesThePreludes()
  {
    const string source = """
      enum Result { Ok, Failed(string) }
      Ok >> print
      Failed("x") >> print
      Ok
      """;

    Assert.Equal("Ok\nFailed(\"x\")\n", Run(source));
  }

  [Fact]
  public void AProgramsOwnCaseNamedOk_ReplacesThePreludes()
  {
    const string source = """
      enum Answer { Ok, No }
      Ok >> match { Ok { "yes" } No { "no" } } >> print
      Err(1) >> print
      """;

    Assert.Equal("yes\nErr(1)\n", Run(source));
  }

  [Fact]
  public void ABuiltFile_RunsTheResultItUses()
  {
    const string source = Parse + "[\"\", \"2\"] >> for t { t >> parse } >> print";
    var built = Pipeline.Build(source, "results.fors");
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal("[Err(\"empty\"), Ok(2)]\n", output.ToString());
  }
}

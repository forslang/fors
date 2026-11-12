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

  // parse_int: int's twin that gives a Result instead of stopping the program.

  [Theory]
  [InlineData("\"42\"", "Ok(42)")]
  [InlineData("\"-7\"", "Ok(-7)")]
  [InlineData("\"+3\"", "Ok(3)")]
  [InlineData("\"abc\"", "Err(\"can't convert \\\"abc\\\" to int\")")]
  [InlineData("\" 1\"", "Err(\"can't convert \\\" 1\\\" to int\")")]
  [InlineData("\"99999999999999999999\"", "Err(\"can't convert \\\"99999999999999999999\\\" to int\")")]
  public void ParseInt_GivesAResult(string text, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{text} >> parse_int >> print"));
  }

  [Fact]
  public void ParseInt_IsTypedAsAResult()
  {
    Assert.Equal("Result[int, string]",
      Pipeline.Analyze("\"1\" >> parse_int -> r").Symbols.Last(s => s.Name == "r").Type);
    Assert.Contains(Errors("\"1\" >> parse_int"), e => e.Message.StartsWith("this Result[int, string] is thrown away"));
  }

  [Fact]
  public void TheNativesResult_IsThePreludes()
  {
    const string source = """
      "5" >> parse_int >> match { Ok(n) { n } Err(_) { 0 } } >> print
      ("5" >> parse_int == Ok(5)) >> print
      """;

    Assert.Equal("5\ntrue\n", Run(source));
    var prelude = Pipeline.Parse(File.ReadAllText(Path.Combine(Pipeline.StandardLibraryFolder, "prelude.fors")))
      .Program.Enums.Single(e => e.Name == "Result");
    Assert.Equal(["Ok", "Err"], prelude.Cases.Select(c => c.Name));
  }

  // `?>>` on a Result: the stage gets the Ok's value, an Err passes on as it
  // is, and a stage giving a Result itself isn't wrapped again.

  private const string Half = """
    fn half(n: int): Result[int, string] {
      if n % 2 != 0 { return Err("{n} is odd") }
      Ok(n / 2)
    }

    """;

  [Fact]
  public void AnOptionalPipe_MapsOverOk_AndPassesErrOn()
  {
    Assert.Equal("[Ok(\"12\"), Err(\"can't convert \\\"x\\\" to int\")]\n",
      Run("[\"12\", \"x\"] >> for t { t >> parse_int ?>> string } >> print"));
  }

  [Fact]
  public void AStageGivingAResult_IsNotWrappedAgain()
  {
    const string source = Half + "[\"12\", \"x\", \"6\"] >> for t { t >> parse_int ?>> half ?>> half } >> print";

    Assert.Equal("[Ok(3), Err(\"can't convert \\\"x\\\" to int\"), Err(\"3 is odd\")]\n", Run(source));
  }

  [Theory]
  [InlineData("\"1\" >> parse_int ?>> string -> r", "Result[string, string]")]
  [InlineData("\"1\" >> parse_int ?>> half -> r", "Result[int, string]")]
  [InlineData("\"1\" >> parse_int ?>> half ?>> then x { [x] } -> r", "Result[[int], string]")]
  public void AnOptionalPipesType_IsAResult(string line, string type)
  {
    Assert.Equal(type, Pipeline.Analyze(Half + line).Symbols.Last(s => s.Name == "r").Type);
  }

  [Fact]
  public void AnOptionalPipeOverAResult_NeedsNoWarning()
  {
    Assert.Empty(Pipeline.Compile("\"1\" >> parse_int ?>> string -> r\nr >> print").Warnings);
  }

  [Fact]
  public void AStageGivingAnotherError_IsAnError()
  {
    const string source = "fn f(n: int): Result[int, int] { Ok(n) }\n\"1\" >> parse_int ?>> f -> r\nr >> print";

    Assert.Equal([("expected a Result whose error is string, found Result[int, int]", "f")], Errors(source));
  }

  [Fact]
  public void AResultPipe_RunsFromABuiltFile()
  {
    const string source = Half + "[\"8\", \"x\"] >> for t { t >> parse_int ?>> half } >> print";
    var built = Pipeline.Build(source, "pipes.fors");
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal(Run(source), output.ToString());
  }

  // A case holding values is a function that makes one.

  [Fact]
  public void ACase_IsAFunctionValue()
  {
    const string source = """
      use std.lists
      [1, 2] >> lists.map(Ok) >> print
      Err -> fail
      "no" >> fail >> print
      Ok >> print
      (Ok == Ok) >> print
      """;

    Assert.Equal("[Ok(1), Ok(2)]\nErr(\"no\")\n<fn Ok>\ntrue\n", Run(source));
  }

  [Fact]
  public void ACaseAsAFunction_TakesItsTypesFromWhereItIsUsed()
  {
    var analysis = Pipeline.Analyze("use std.lists\n[1, 2] >> lists.map(Ok) -> results");

    Assert.Equal("[Result[int, unknown]]", analysis.Symbols.Last(s => s.Name == "results").Type);
  }

  [Fact]
  public void ACaseAsAFunction_ChecksItsArguments()
  {
    const string source = """
      enum Shape { Rect(int, int) }
      Rect -> make
      make(1) >> print
      """;

    Assert.Equal([("'make' takes 2 arguments, got 1", "make(1)")], Errors(source));
  }

  // `??` on a Result: the Ok's value, or the fallback for an Err, which only
  // runs then; a jump as the fallback leaves the loop or function.

  [Theory]
  [InlineData("\"42\" >> parse_int ?? 0 >> print", "42")]
  [InlineData("\"x\" >> parse_int ?? 0 >> print", "0")]
  [InlineData("\"x\" >> parse_int ?? (\"7\" >> parse_int ?? 0) >> print", "7")]
  [InlineData("[\"1\", \"x\", \"3\"] >> for t { t >> parse_int ?? continue } >> print", "[1, 3]")]
  [InlineData("[\"1\", \"x\", \"3\"] >> for t { t >> parse_int ?? break } >> print", "[1]")]
  public void AFallback_GivesTheOksValueOrTheFallback(string line, string expected)
  {
    Assert.Equal(expected + "\n", Run(line));
  }

  [Fact]
  public void AFallback_RunsOnlyForAnErr()
  {
    const string source = """
      fn noisy(): int {
        "fallback ran" >> print
        0
      }
      "5" >> parse_int ?? noisy() >> print
      "x" >> parse_int ?? noisy() >> print
      """;

    Assert.Equal("5\nfallback ran\n0\n", Run(source));
  }

  [Fact]
  public void AReturnAsTheFallback_LeavesTheFunction()
  {
    const string source = """
      fn doubled(text: string): int {
        text >> parse_int ?? return -1 -> n
        n * 2
      }
      ["4", "x"] >> for t { t >> doubled } >> print
      """;

    Assert.Equal("[8, -1]\n", Run(source));
  }

  [Theory]
  [InlineData("\"1\" >> parse_int ?? 0 -> n", "int")]
  [InlineData("\"1\" >> parse_int ?? none -> n", "int?")]
  [InlineData("\"1\" >> parse_int ?? continue -> n", "int")]
  [InlineData("Ok([1]) ?? [] -> n", "[int]")]
  public void AFallbacksType_IsTheValuesJoinedWithTheFallback(string line, string type)
  {
    var source = line.Contains("continue") ? $"[1] >> for i {{ {line}\n n }} -> xs" : line;

    Assert.Equal(type, Pipeline.Analyze(source).Symbols.Last(s => s.Name == "n").Type);
  }

  [Fact]
  public void AFallbackOfAnotherType_IsAnError()
  {
    Assert.Equal([("expected int, found string", "\"no\"")], Errors("\"5\" >> parse_int ?? \"no\" -> n\nn >> print"));
  }

  [Fact]
  public void AFallbackOverAResult_IsNoWarning_AndKeepsNoResultToThrowAway()
  {
    var compiled = Pipeline.Compile("\"5\" >> parse_int ?? 0 -> n\nn >> print");

    Assert.Empty(compiled.Diagnostics);
    Assert.Empty(compiled.Warnings);
  }

  [Fact]
  public void AResultFallback_RunsFromABuiltFile()
  {
    const string source = "[\"8\", \"x\"] >> for t { t >> parse_int ?? 0 } >> print";
    var built = Pipeline.Build(source, "fallback.fors");
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal("[8, 0]\n", output.ToString());
  }
}

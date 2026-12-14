namespace Fors.Tests;

// `fors run --trace`: every pipe stage writes its position, the stage as
// written and its value to the debug writer as it runs, after the value
// the chain starts from. Positions and labels are padded to the widest in
// the program, so a chain's stages line up; a value reading exactly like
// its label (a literal starting a chain) is shown once. Each program is
// also built natively with the trace, which must write what the VM writes.
public class TraceTests
{
  private static (string Output, string Trace, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(
    string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var trace = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output, trace, trace: true);
    AssertTracedNativelyTheSame(source, output.ToString(), trace.ToString(), diagnostics);
    return (output.ToString(), trace.ToString(), diagnostics);
  }

  // The program built natively with the trace prints what the VM printed,
  // and writes its trace (then the error that stopped it) to stderr.
  private static void AssertTracedNativelyTheSame(string source, string output, string trace,
    IReadOnlyList<Diagnostic> diagnostics)
  {
    var folder = Directory.CreateTempSubdirectory("fors-trace-").FullName;
    try
    {
      var path = Path.Combine(folder, "program.fors");
      File.WriteAllText(path, source);
      var emitted = Pipeline.EmitLlvm(source, path, trace: true);
      Assert.Empty(emitted.Diagnostics);
      if (!LlvmTests.ToolsAreThere())
      {
        return;
      }

      var ir = Path.Combine(folder, "program.ll");
      var executable = Fors.Cli.NativeBuild.ExecutableName(Path.Combine(folder, "program"));
      File.WriteAllText(ir, emitted.Text);
      Assert.True(Fors.Cli.NativeBuild.TryLink(ir, executable, out var error), error);

      using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
      })!;
      var errors = process.StandardError.ReadToEndAsync();
      var printed = process.StandardOutput.ReadToEnd();
      process.WaitForExit();

      var stopped = diagnostics.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
      Assert.Equal((output, trace + string.Concat(stopped)),
        (printed, errors.Result.Replace("\r\n", "\n")));
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  private static (string Output, string Trace) Run(string source)
  {
    var (output, trace, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return (output, trace);
  }

  private static string Traced(string source) => Run(source).Trace;

  [Fact]
  public void AChain_TracesItsStartAndEveryStage_InColumns()
  {
    var (output, trace) = Run("[3, 1, 2] >> std.lists.sort >> std.lists.sum >> print");

    Assert.Equal("6\n", output);
    Assert.Equal(
      """
      1:1   [3, 1, 2]
      1:14  >> std.lists.sort  [1, 2, 3]
      1:32  >> std.lists.sum   6
      1:49  >> print           none

      """, trace);
  }

  [Fact]
  public void WithoutTrace_NothingIsTraced()
  {
    var trace = new StringWriter();
    Pipeline.Run("5 >> string >> print", new StringWriter(), trace);

    Assert.Equal("", trace.ToString());
  }

  [Fact]
  public void TheTrace_GoesToTheDebugWriter_NotTheOutput()
  {
    var (output, trace) = Run("5 >> string >> print");

    Assert.Equal("5\n", output);
    Assert.DoesNotContain("5\n5", trace);
    Assert.Contains(">> print", trace);
  }

  [Fact]
  public void AStartThatIsntALiteral_ShowsItsTextAndValue()
  {
    Assert.Equal(
      """
      2:1  n          4
      2:6  >> string  "4"

      """, Traced("4 -> n\nn >> string -> s"));
  }

  [Fact]
  public void AChainOverSeveralLines_IsTracedLineByLine()
  {
    Assert.Equal(
      """
      1:1  "a b"
      2:6  >> std.strings.words  ["a", "b"]
      3:6  >> length             2

      """, Traced("\"a b\"\n  >> std.strings.words\n  >> length -> n"));
  }

  [Fact]
  public void StageArguments_AreShownAsWritten()
  {
    Assert.Equal(
      """
      1:1   "a,b"
      1:10  >> std.strings.split(",")  ["a", "b"]

      """, Traced("\"a,b\" >> std.strings.split(\",\") -> parts"));
  }

  // A for's body runs before the for has its value, so its stages come
  // first, once per round.
  [Fact]
  public void AForAndAThen_AreStages_AndTheirBodiesAreTracedEachRound()
  {
    Assert.Equal(
      """
      1:1   [1, 2]
      1:19  i          1
      1:24  >> string  "1"
      1:19  i          2
      1:24  >> string  "2"
      1:11  >> for i   ["1", "2"]
      1:36  >> length  2
      1:46  >> then n  4

      """, Traced("[1, 2] >> for i { i >> string } >> length >> then n { n * 2 } -> x"));
  }

  [Fact]
  public void OptionalPipe_IsTracedWithItsOperator_AndASkippedStageShowsNone()
  {
    Assert.Equal(
      """
      1:1   [5]
      1:8   >> get(0)   5
      1:19  ?>> string  "5"
      2:1   []
      2:7   >> get(0)   none
      2:18  ?>> string  none

      """, Traced("[5] >> get(0) ?>> string -> a\n[] >> get(0) ?>> string -> b"));
  }

  [Fact]
  public void AnOptionalFor_IsTracedOnce_WithItsOperator()
  {
    Assert.Equal(
      """
      1:1   [[5]]
      1:10  >> get(0)  [5]
      1:21  ?>> for x  [5]

      """, Traced("[[5]] >> get(0) ?>> for x { x } -> xs"));
  }

  [Fact]
  public void AFallback_IsAStage()
  {
    Assert.Equal(
      """
      1:1   []
      1:7   >> get(0)  none
      1:17  ?? 9       9

      """, Traced("[] >> get(0) ?? 9 -> n"));
  }

  [Fact]
  public void APlaceholderStage_IsTracedWithItsUnderscore()
  {
    Assert.Equal(
      """
      2:1  2
      2:6  >> sub(10, _)  8

      """, Traced("fn sub(a: int, b: int): int { a - b }\n2 >> sub(10, _) -> n"));
  }

  [Fact]
  public void AParenthesizedChain_IsNotTracedTwiceAsAStart()
  {
    Assert.Equal(
      """
      1:2   1
      1:7   >> string  "1"
      1:18  >> length  1

      """, Traced("(1 >> string) >> length -> n"));
  }

  // The function's chain runs inside the call, so it comes before the
  // call's own stage.
  [Fact]
  public void ChainsInsideFunctions_AreTraced()
  {
    Assert.Equal(
      """
      2:1   3
      1:28  n          3
      1:33  >> string  "3"
      1:43  >> then s  "33"
      2:6   >> twice   "33"

      """, Traced("fn twice(n: int): string { n >> string >> then s { s ++ s } }\n3 >> twice -> t"));
  }

  [Fact]
  public void LongValues_AreCutWithAnEllipsis()
  {
    var trace = Traced("0..100 >> for i { i } -> xs");

    var line = trace.Split('\n')[1];
    Assert.EndsWith("…", line);
    Assert.Equal(80, line[line.IndexOf('[')..].Length);
  }

  [Fact]
  public void LongLabels_AreCut()
  {
    var line = Traced("1 >> std.math.clamp(100000000, 200000000 + 300000000 + 400000000) -> n").Split('\n')[1];

    var label = line[line.IndexOf(">>")..line.IndexOf('…')];
    Assert.Equal(">> std.math.clamp(100000000, 200000000 ", label);
    Assert.Equal(40, label.Length + 1);
  }

  [Fact]
  public void AStageOverSeveralLines_IsShownOnOne()
  {
    var trace = Traced("[1] >> std.lists.map(fn(x) {\n  x + 1\n}) -> ys");

    Assert.Contains(">> std.lists.map(fn(x) { x + 1 })  [2]", trace);
  }

  [Fact]
  public void StandardLibraryFunctions_AreNotTracedInside()
  {
    var trace = Traced("[1, 2] >> std.lists.map(fn(x) { x }) -> ys");

    Assert.Equal(2, trace.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
  }

  [Fact]
  public void AStageThatFails_IsNotTraced_AndTheErrorIsReported()
  {
    var (_, trace, diagnostics) = RunWithDiagnostics("[1] >> get(0) >> expect(\"x\") >> then n { n / 0 } -> x");

    Assert.Equal("division by zero", Assert.Single(diagnostics).Message);
    Assert.DoesNotContain("then", trace);
    Assert.Contains("expect", trace);
  }

  [Fact]
  public void Bytecode_ShowsTheTraceInstructions()
  {
    var compiled = Pipeline.Compile("5 >> string -> s", trace: true);

    Assert.Contains("Trace", compiled.Disassembly);
    Assert.Contains("(>> string)", compiled.Disassembly);
    Assert.DoesNotContain("Trace", Pipeline.Compile("5 >> string -> s").Disassembly);
  }

  [Fact]
  public void ATracedProgram_GivesTheSameOutput()
  {
    const string source = "[3, 1, 2] >> for x { x * x } >> std.lists.sort >> for y { y >> print }";
    var plain = new StringWriter { NewLine = "\n" };
    Pipeline.Run(source, plain);

    Assert.Equal(plain.ToString(), Run(source).Output);
  }
}

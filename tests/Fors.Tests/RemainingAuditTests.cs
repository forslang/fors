using Fors.Cli;
using Fors.Cli.Commands;

namespace Fors.Tests;

// The last findings of the audit of 2026-11-13, once checked.
public sealed class RemainingAuditTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public RemainingAuditTests() => Directory.CreateDirectory(_folder);

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  private static string Traced(string source)
  {
    var trace = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, TextWriter.Null, trace, trace: true));
    return trace.ToString();
  }

  // A `_` stage is traced once, with its own operator, and the call inside
  // it doesn't trace its first argument as a chain's start.
  [Fact]
  public void APlaceholderStage_IsTracedOnce()
  {
    var trace = Traced("""
      fn opt(n: int): int? { if n > 0 { n } }
      fn sub(a: int, b: int): int { a - b }
      opt(5) ?>> sub(10, _) -> _a
      5 >> (sub(10, _), sub(_, 1)) -> _b
      """);

    var lines = trace.TrimEnd('\n').Split('\n').Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    Assert.Equal(
      ["3:1 opt(5) 5", "3:12 ?>> sub(10, _) 5", "4:1 5", "4:6 >> (sub(10, _), sub(_, 1)) (5, 4)"],
      lines);
  }

  [Fact]
  public void ANegativePatternAfterAnArm_KeepsItsSign()
  {
    var formatted = Pipeline.Format("5 >> match { 1 { 1 } -1 { 2 } _ { 3 } } >> print\n{ 1 } - 1 >> print\n");

    Assert.Equal("5 >> match { 1 { 1 } -1 { 2 } _ { 3 } } >> print\n{ 1 } - 1 >> print\n", formatted.Text);
  }

  [Fact]
  public void WithoutTheSource_ARelatedPlaceInAModule_NamesItsFile()
  {
    var module = new Position(0, 2, 3) { File = "/x/common.fors" };
    var error = new Diagnostic("bad", new Span(new Position(0, 1, 1), new Position(1, 1, 2)),
      Related: [new DiagnosticLabel(new Span(module, module), "declared here")]);

    var text = DiagnosticRenderer.Render(error, "main.fors", null, color: false, files: f => ("common.fors", null));

    Assert.Contains("common.fors:2:3: declared here", text);
  }

  [Fact]
  public void AProgramsOwnResult_IsToldApartFromTheStandardOne()
  {
    var (_, errors) = Run("use std.time.dates\nenum Result { Good, Bad }\n\"2026-11-12\" >> dates.parse -> _r: Result");

    Assert.Contains(errors, e => e.Message == "expected Result, found std.Result[std.time.dates.Date, string]");
  }

  [Fact]
  public void ADateErrorWithTheSmallestYear_IsAnErr()
  {
    var (output, errors) = Run("use std.time.dates\ndates.new(-9223372036854775807 - 1, 2, 30) >> print");

    Assert.Empty(errors);
    Assert.Equal("Err(\"-9223372036854775808-02-30 is not a date\")\n", output);
  }

  [Fact]
  public void AnErrorBeforeALexerError_IsStillReported()
  {
    var diagnostics = Pipeline.Parse("(1,) $").Diagnostics.Select(d => d.Message);

    Assert.Equal(["a tuple holds two values or more; '(x)' is just x", "unexpected character '$'"], diagnostics);
  }

  [Fact]
  public void AModule_IsFoundOnlyByItsExactName()
  {
    File.WriteAllText(Path.Combine(_folder, "common.fors"), "pub fn f(): int { 1 }\n");
    var main = Path.Combine(_folder, "main.fors");
    const string source = "use Common\nCommon.f() >> print\n";
    File.WriteAllText(main, source);

    var errors = Pipeline.Run(source, TextWriter.Null, path: main);

    Assert.Contains(errors, e => e.Message.Contains("Common"));
  }

  [Fact]
  public void Fmt_RefusesAFileThatIsntFors()
  {
    var path = Path.Combine(_folder, "notes.txt");
    File.WriteAllText(path, "1   >> print\n");
    var result = new ForsCommand().Parse(["fmt", path]);

    Assert.Equal(ExitCode.Failure, result.Invoke());
    Assert.Equal("1   >> print\n", File.ReadAllText(path));
  }

  [Fact]
  public void EachInstantiation_MayHaveItsOwnImpl()
  {
    var (output, errors) = Run("""
      trait Show { fn show(v: Self): string }
      struct Box[T] { v: T }
      impl Show for Box[int] { fn show(b: Box[int]): string { "int {b.v + 1}" } }
      impl Show for Box[string] { fn show(b: Box[string]): string { "text {b.v}" } }
      Box(v: 1) >> show >> print
      Box(v: "s") >> show >> print
      fn all[T: Show](xs: [T]): [string] { xs >> for x { x >> show } }
      [Box(v: 2)] >> all >> print
      """);

    Assert.Empty(errors);
    Assert.Equal("int 2\ntext s\n[\"int 3\"]\n", output);
  }

  [Fact]
  public void TheSameInstantiationTwice_IsStillAnError()
  {
    var (_, errors) = Run("""
      trait Show { fn show(v: Self): string }
      struct Box[T] { v: T }
      impl Show for Box[int] { fn show(_b: Box[int]): string { "a" } }
      impl Show for Box[int] { fn show(_b: Box[int]): string { "b" } }
      """);

    Assert.Equal("Box[int] already implements Show", Assert.Single(errors).Message);
  }
}

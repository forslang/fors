using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fors.Cli;

namespace Fors.Tests;

// A debug build in a native debugger: lldb, with the script for Fors values
// the VS Code extension loads (editors/vscode/lldb/fors_lldb.py), shows
// each variable with its Fors type and as Fors prints it, with its parts
// to expand, a loop's variables only in the loop, and the calls as written.
// Skipped without clang, cargo or lldb, and on Windows, whose debug
// information is CodeView.
public sealed class DebuggerTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-debugger-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Script([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "editors", "vscode", "lldb",
      "fors_lldb.py"));

  private const string Program = """
    struct Point {
      x: int
      y: int
    }

    struct Health {
      status: string
      points: [Point]
    }

    fn total(xs: [int]): int {
      0 -> mut sum
      xs >> for x {
        x * 2 -> doubled
        sum + doubled => sum
      }
      sum
    }

    "hello" -> greeting
    [1, 2, 3] -> numbers
    Health(status: "ok", points: [Point(x: 1, y: 2), Point(x: 3, y: 4)]) -> health
    ["a": 1, "b": 2] -> counts
    (1, "two") -> pair
    std.lists.first(numbers) -> maybe
    [] -> no_words: [string]
    std.lists.first(no_words) -> nothing
    2.5 -> ratio
    [1, 2] >> total -> sum
    [greeting, health.status] >> print
    counts >> print
    [pair.0, maybe ?? 0, sum] >> print
    [nothing ?? "-"] >> print
    ratio >> print
    fn twice[T](x: T): (T, T) {
      (x, x) -> both
      both
    }
    [1, 2] >> std.lists.map(fn(n) { (n >> twice).0 }) >> print
    "a" >> twice >> print
    """;

  // lldb run in batch: the commands, then the program killed.
  private (string Output, bool Ran) Debug(params string[] commands)
  {
    if (OperatingSystem.IsWindows() || !LlvmTests.ToolsAreThere() || !Installed("lldb"))
    {
      return ("", false);
    }

    var source = Path.Combine(_folder, "program.fors");
    File.WriteAllText(source, Program);
    var emitted = Pipeline.EmitLlvm(Program, source, debugInfo: true);
    Assert.Empty(emitted.Diagnostics);
    var ir = Path.Combine(_folder, "program.ll");
    var executable = Path.Combine(_folder, "program");
    File.WriteAllText(ir, emitted.Text);
    // in parts, as a large program is built, so what the debugger shows
    // comes from several compile units
    Assert.True(NativeBuild.TryLink(ir, executable, out var error, NativeConfiguration.Debug, parts: 3), error);

    var start = new ProcessStartInfo("lldb")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      WorkingDirectory = _folder,
    };
    foreach (var argument in (string[])["-b", "-o", $"command script import {Script()}", .. commands
               .SelectMany(c => new[] { "-o", c }), "-o", "kill", executable])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var errors = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (output + errors.Result, true);
  }

  private static bool Installed(string command)
  {
    try
    {
      using var process = Process.Start(new ProcessStartInfo(command, "--version")
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
      })!;
      process.WaitForExit();
      return process.ExitCode == 0;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return false;
    }
  }

  [Fact]
  public void Variables_ShowWithTheirTypes_AsForsPrintsThem()
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 30", "run", "target variable");
    if (!ran)
    {
      return;
    }

    Assert.Contains("(string) greeting = \"hello\"", output);
    Assert.Contains("([int]) numbers = [1, 2, 3]", output);
    Assert.Contains("(Health) health = Health(status: \"ok\", points: [Point(x: 1, y: 2), Point(x: 3, y: 4)])",
      output);
    Assert.Contains("([string: int]) counts = [\"a\": 1, \"b\": 2]", output);
    Assert.Contains("((int, string)) pair = (1, \"two\")", output);
    Assert.Contains("(int?) maybe = 1", output);
    Assert.Contains("(string?) nothing = none", output);
    Assert.Contains("(float) ratio = 2.5", output);
    Assert.Contains("(int) sum = 6", output);
  }

  [Fact]
  public void Values_ExpandIntoTheirParts()
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 30", "run",
      "target variable health counts pair numbers");
    if (!ran)
    {
      return;
    }

    var lines = output.ReplaceLineEndings("\n");
    Assert.Contains("\n  status = \"ok\"\n", lines);
    Assert.Contains("\n    [1] = Point(x: 3, y: 4) {\n      x = 3\n      y = 4\n", lines);
    Assert.Contains("\n  [\"a\"] = 1\n  [\"b\"] = 2\n", lines);
    Assert.Contains("\n  0 = 1\n  1 = \"two\"\n", lines);
    Assert.Contains("\n  [0] = 1\n  [1] = 2\n  [2] = 3\n", lines);
  }

  [Fact]
  public void ALoopsVariables_AreSeenOnlyInTheLoop()
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 15", "breakpoint set -f program.fors -l 17", "run",
      "frame variable", "breakpoint delete 1", "continue", "frame variable");
    if (!ran)
    {
      return;
    }

    var stops = output.Split("stop reason = breakpoint");
    Assert.Equal(3, stops.Length);
    Assert.Contains("(int) x = 1", stops[1]);
    Assert.Contains("(int) doubled = 2", stops[1]);
    Assert.Contains("(int) sum = 0", stops[1]);
    Assert.Contains("(int) sum = 6", stops[2]);
    // the loop only read the list, which a debug build leaves with xs
    Assert.Contains("([int]) xs = [1, 2]", stops[2]);
    Assert.DoesNotContain("doubled", stops[2].Split("frame variable")[1]);
  }

  [Fact]
  public void TheCallStack_ShowsTheCalls_AsWritten()
  {
    var (output, ran) = Debug("breakpoint set -n twice", "run", "bt 4");
    if (!ran)
    {
      return;
    }

    var stack = output.Split("(lldb) bt 4")[1];
    // a generic function's copy by its name, the lambda that calls it (one
    // whose last thing is the call has made way for it, as a tail call), and
    // the standard library's function that calls the lambda, with its module
    Assert.Contains("`twice(x=1) at program.fors:36", stack);
    Assert.Contains("`fn(n=1) at program.fors:39", stack);
    Assert.Contains("`std.lists.map(items=[1, 2], ", stack);
    Assert.Contains("`main at program.fors:39", stack);
    Assert.DoesNotContain("·", stack);
  }
}

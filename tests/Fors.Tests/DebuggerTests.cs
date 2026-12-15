using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Fors.Cli;

namespace Fors.Tests;

// A debug build in a native debugger: lldb, with the script for Fors values
// the VS Code extension loads (editors/vscode/lldb/fors_lldb.py), shows
// each variable with its Fors type and as Fors prints it, with its parts
// to expand, a loop's variables only in the loop, and the calls as written;
// breakpoints' conditions and log messages are Fors, which the script
// evaluates (the extension's relay gives them to it as these tests do).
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
  private (string Output, bool Ran) Debug(params string[] commands) => DebugProgram(Program, commands);

  private (string Output, bool Ran) DebugProgram(string program, params string[] commands)
  {
    if (OperatingSystem.IsWindows() || !LlvmTests.ToolsAreThere() || !Installed("lldb"))
    {
      return ("", false);
    }

    var source = Path.Combine(_folder, "program.fors");
    File.WriteAllText(source, program);
    var emitted = Pipeline.EmitLlvm(program, source, debugInfo: true);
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
    // a generic function's copy by its name, the lambda that calls it, and
    // the standard library's function that calls the lambda, with its module
    Assert.Contains("`twice(x=1) at program.fors:36", stack);
    Assert.Contains("`fn(n=1) at program.fors:39", stack);
    Assert.Contains("`std.lists.map(items=[1, 2], ", stack);
    Assert.Contains("`main at program.fors:39", stack);
    Assert.DoesNotContain("·", stack);
  }

  [Fact]
  public void ACallThatCantRecurse_KeepsItsCallersFrame_AndARecursionRunsInOne()
  {
    const string program = """
      fn inc(n: int): int {
        n + 1
      }

      fn twice(n: int): int {
        n >> inc
      }

      fn even(n: int): bool {
        if n == 0 { true } else { n - 1 >> odd }
      }

      fn odd(n: int): bool {
        if n == 0 { false } else { n - 1 >> even }
      }

      1 >> twice >> print
      3 >> even >> print
      """;
    var (output, ran) = DebugProgram(program, "breakpoint set -n inc", "breakpoint set -n odd -c \"n == 0\"", "run",
      "bt 3", "continue", "bt 3");
    if (!ran)
    {
      return;
    }

    var stops = output.Split("(lldb) bt 3");
    Assert.Equal(3, stops.Length);
    // twice's last thing is a call to inc, which can't call twice again: its
    // frame stays
    Assert.Contains("`twice(n=1) at program.fors:6", stops[1]);
    // even and odd call each other as their last thing: each call takes the
    // place of the one before, so a deep recursion runs in one frame
    Assert.Contains("`odd(n=0) at program.fors:", stops[2]);
    Assert.DoesNotContain("`even(", stops[2]);
    Assert.Contains("`main at program.fors:18", stops[2]);
  }

  private const string Calls = """
    fn half(n: int): int {
      10 / n
    }

    fn spin(n: int): int {
      n -> mut i
      while i >= 0 {
        i + 1 => i
      }
      i
    }

    fn shout(s: string): string {
      s ++ "!"
    }

    fn count(xs: [string]): int {
      xs >> length
    }

    fn leave(n: int): int {
      exit(n)
    }

    ["a", "b"] -> words
    "hey" -> word
    if words >> length > 5 {
      [2 >> half >> string, 0 >> spin >> string, word >> shout, words >> count >> string, 0 >> leave >> string] >> print
    }
    [word, words >> length >> string, words >> std.lists.first ?? "-"] >> print
    """;

  // What the script shows for each expression, as a watch would, after the
  // commands; a line `=> <shown>` each.
  private (string Output, bool Ran) Watch(string program, string[] commands, params string[] expressions) =>
    DebugProgram(program, [.. commands, .. expressions.Select(e => $"script print('=>', fors_lldb.shown(lldb.frame, {Python(e)}))")]);

  [Fact]
  public void Calls_RunTheProgramsFunctions_AndLeaveItsValuesAsTheyWere()
  {
    var (output, ran) = Watch(Calls, ["breakpoint set -f program.fors -l 29", "run"],
      "count(words)", "half(2) + count(words)", "words >> count", "word >> shout >> shout",
      "std.lists.first(words) ?? \"-\"", "shout(\"hi\") == \"hi!\"", "words >> lists.first", "half(1.5)",
      "nope(1)");
    if (!ran)
    {
      return;
    }

    string[] shown =
    [
      "2", "7", "2", "hey!!", "a", "true", "a",
      "half isn't called with (float) in the program, only with (int)",
      "there's no function nope in the program (only the functions it calls are)",
    ];
    var lines = output.ReplaceLineEndings("\n").Split('\n').Where(l => l.StartsWith("=> ")).ToList();
    Assert.Equal(shown.Select(s => $"=> {s}"), lines);
  }

  [Fact]
  public void ACallThatFails_EndsOrRunsOn_IsUndone()
  {
    var (output, ran) = Watch(Calls, ["breakpoint set -f program.fors -l 29", "run"],
      "half(0)", "leave(3)", "spin(1)", "half(2)");
    if (!ran)
    {
      return;
    }

    var lines = output.ReplaceLineEndings("\n").Split('\n').Where(l => l.StartsWith("=> ")).ToList();
    Assert.Equal(
      [
        "=> the call stopped: division by zero",
        "=> the call stopped: it would end the program, with exit code 3",
        "=> the call ran longer than 3 s and was stopped",
        "=> 5",
      ], lines);
  }

  [Fact]
  public void AfterCalls_TheProgramRunsOn_AsItWould()
  {
    // a condition with calls in it, and calls of every kind at the stop,
    // then the program's own end: its values weren't changed or freed
    var (output, ran) = DebugProgram(Calls, "breakpoint set -f program.fors -l 29",
      Conditions(1, condition: "half(5) == 2 && count(words) == 2 && word >> shout == \"hey!\""), "run",
      "script print('=>', fors_lldb.shown(lldb.frame, 'half(0)'), fors_lldb.shown(lldb.frame, 'word >> shout'))",
      "frame variable words word", "continue");
    if (!ran)
    {
      return;
    }

    Assert.Equal(1, Stops(output));
    Assert.Contains("=> the call stopped: division by zero hey!", output);
    Assert.Contains("([string]) words = [\"a\", \"b\"]", output);
    Assert.Contains("[\"hey\", \"2\", \"a\"]", output);
    Assert.Contains("exited with status = 0", output);
  }

  // `fors -x <hex>` (a watch) or `fors -r <hex>` (the debug console), as
  // the relay sends them.
  private static string Fors(string mode, string expression) =>
    $"fors {mode} {Convert.ToHexString(Encoding.UTF8.GetBytes(expression))}";

  // What lldb printed for the command, up to the next prompt.
  private static string After(string output, string command)
  {
    var start = output.IndexOf($"(lldb) {command}\n", StringComparison.Ordinal);
    Assert.True(start >= 0, $"no {command} in {output}");
    start += command.Length + 8;
    var end = output.IndexOf("(lldb) ", start, StringComparison.Ordinal);
    return output[start..(end < 0 ? output.Length : end)].Trim();
  }

  [Fact]
  public void Watches_AreFors_InTheSelectedFrame()
  {
    string[] commands =
    [
      "fors x * 10 + sum", Fors("-x", "xs >> get(1) ?? 0"), "up", Fors("-x", "health.status ++ \"!\""),
      Fors("-x", "pair.0"), Fors("-x", "pair"), Fors("-x", "health.points >> length"),
    ];
    var (output, ran) = Debug(["breakpoint set -f program.fors -l 15", "run", .. commands]);
    if (!ran)
    {
      return;
    }

    output = output.ReplaceLineEndings("\n");
    Assert.Equal("10", After(output, commands[0]));
    Assert.Equal("2", After(output, commands[1]));
    // text in quotes, as Fors shows it in a list
    Assert.Equal("\"ok!\"", After(output, commands[3]));
    Assert.Equal("1", After(output, commands[4]));
    Assert.Equal("(1, \"two\")", After(output, commands[5]));
    Assert.Equal("2", After(output, commands[6]));
  }

  [Fact]
  public void TheDebugConsole_RunsLldbsCommands_ButReadsAVariableFirst()
  {
    // x is lldb's command too (memory read), but here it's the variable;
    // `frame variable` and `bt` are commands; an error ends lldb's batch, so
    // it is last
    string[] commands =
    [
      Fors("-r", "x"), Fors("-r", "frame variable sum"), Fors("-r", "bt 1"), Fors("-r", "x + nope"),
    ];
    var (output, ran) = Debug(["breakpoint set -f program.fors -l 15", "run", .. commands]);
    if (!ran)
    {
      return;
    }

    output = output.ReplaceLineEndings("\n");
    Assert.Equal("1", After(output, commands[0]));
    Assert.Equal("(int) sum = 0", After(output, commands[1]));
    Assert.Contains("`total(xs=[1, 2]) at program.fors:15", After(output, commands[2]));
    Assert.Contains("error: there's no nope here", output);
  }

  // The command the relay gives lldb for a breakpoint's Fors condition, hit
  // condition or log message: each value an x and its UTF-8 bytes in hex.
  private static string Conditions(int breakpoint, string? condition = null, string? hits = null, string? log = null)
  {
    var options = new[] { ("condition", condition), ("hits", hits), ("key", hits is null ? null : $"{breakpoint}"), ("log", log) }
      .Where(o => o.Item2 is not null)
      .Select(o => $"-k {o.Item1} -v x{Convert.ToHexString(Encoding.UTF8.GetBytes(o.Item2!))}");
    return $"breakpoint command add -F fors_lldb.stop_when {string.Join(" ", options)} {breakpoint}";
  }

  private static int Stops(string output) => output.Split("stop reason = breakpoint").Length - 1;

  [Fact]
  public void ACondition_StopsOnlyWhereItHolds()
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 15", Conditions(1, condition: "x == 2 && sum > 0"),
      "run", "frame variable x sum");
    if (!ran)
    {
      return;
    }

    Assert.Equal(1, Stops(output));
    Assert.Contains("(int) x = 2", output);
    Assert.Contains("(int) sum = 2", output);
  }

  [Fact]
  public void ALogMessage_PrintsTheValues_WithoutStopping()
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 15", Conditions(1, log: "x is {x}, sum {{sum}} {sum}"),
      "run");
    if (!ran)
    {
      return;
    }

    Assert.Equal(0, Stops(output));
    Assert.Contains("x is 1, sum {sum} 0", output);
    Assert.Contains("x is 2, sum {sum} 2", output);
    Assert.Contains("[\"hello\", \"ok\"]", output);
  }

  [Theory]
  [InlineData("health.status == \"ok\" && health.points >> length == 2", true)]
  [InlineData("numbers >> get(2) == 3 && numbers >> get(3) == none && numbers >> get(-1) == none", true)]
  [InlineData("counts >> get(\"b\") ?? 0 == 2 && counts >> get(\"c\") == none", true)]
  [InlineData("maybe ?? 0 == 1 && nothing == none && (nothing ?? \"-\") == \"-\"", true)]
  [InlineData("pair.1 ++ \"!\" == \"two!\" && greeting >> length == 5 && greeting < \"help\"", true)]
  [InlineData("counts == counts && numbers >> length > 3 || ratio * 2.0 == 5.0", true)]
  [InlineData("health.status != \"ok\" || nothing != none", false)]
  public void AConditionReads_FieldsTextOptionalsAndLengths(string condition, bool stops)
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 30", Conditions(1, condition: condition), "run");
    if (!ran)
    {
      return;
    }

    Assert.DoesNotContain("stopped at the breakpoint", output);
    Assert.Equal(stops ? 1 : 0, Stops(output));
  }

  [Theory]
  [InlineData("nope > 1", "there's no nope here")]
  [InlineData("greeting == 1", "== compares values of one type, not hello and 1")]
  [InlineData("numbers >> std.lists.first", "1 isn't true or false")]
  [InlineData("health.points.1", "health.points has no 1: read a list's item with get")]
  [InlineData("sum +", "the expression ends too soon")]
  public void ABadCondition_Stops_AndSaysWhy(string condition, string error)
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 30", Conditions(1, condition: condition), "run");
    if (!ran)
    {
      return;
    }

    Assert.Equal(1, Stops(output));
    Assert.Contains($"stopped at the breakpoint at program.fors:30: {error}", output);
  }

  [Fact]
  public void AHitCondition_CountsTheHits_WhereTheConditionHolds()
  {
    // the loop body runs for 1 and 2; the hit condition counts only the hits
    // where x > 1, of which the first stops
    var (output, ran) = Debug("breakpoint set -f program.fors -l 15", Conditions(1, condition: "x > 1", hits: "1"),
      "breakpoint set -n twice", Conditions(2, hits: "== 2"), "run", "frame variable x", "continue",
      "frame variable x");
    if (!ran)
    {
      return;
    }

    var stops = output.Split("stop reason = breakpoint");
    Assert.Equal(3, stops.Length);
    Assert.Contains("(int) x = 2", stops[1]);
    Assert.Contains("twice(x=2)", stops[2]);
  }

  [Theory]
  [InlineData("-7 / 2", "-3")]
  [InlineData("-7 % 2", "-1")]
  [InlineData("1 + 2 * 3 - (4 - 1)", "4")]
  [InlineData("1.0 / 0.0", "inf")]
  [InlineData("1e300 * 1e300 == 1.0 / 0.0", "true")]
  [InlineData("2.5e-3 * 2.0", "0.005")]
  [InlineData("9223372036854775807 + 1", "9223372036854775807 + 1 is too large for an int")]
  [InlineData("1 + 1.0", "+ needs two ints or two floats, not 1 and 1.0")]
  [InlineData("0.1 + 0.2", "0.30000000000000004")]
  [InlineData("\"a\\tb\" >> length", "3")]
  [InlineData("!(1 < 2) || false", "false")]
  [InlineData("1 < 2 < 3", "comparisons don't chain")]
  public void Arithmetic_IsFors(string expression, string shown)
  {
    var (output, ran) = Debug("breakpoint set -f program.fors -l 30", "run",
      $"script print('=', fors_lldb.shown(lldb.frame, {Python(expression)}))");
    if (!ran)
    {
      return;
    }

    Assert.Contains($"= {shown}", output);
  }

  private static string Python(string text) =>
    "'" + text.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
}

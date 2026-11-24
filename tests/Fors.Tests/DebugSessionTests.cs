using System.Collections.Concurrent;
using Fors.Debugging;

namespace Fors.Tests;

// The debugger's session: a program compiled for it pauses at breakpoints,
// steps over, into and out of calls, and shows its frames, locals, globals
// and values as the VM prints them.
public class DebugSessionTests
{
  private const string Loop = """
    0 -> mut total
    0..3 >> for i {
      total + i => total
    }
    total >> print
    """;

  private const string Calls = """
    fn double(n: int): int {
      n * 2 -> twice
      twice
    }
    1 -> a
    double(a) -> b
    b + 1 -> c
    c >> print
    """;

  // A stop as the test saw it: why, the line, the frames' names and lines,
  // and the innermost frame's locals as name=value.
  private sealed record Seen(string Reason, int Line, string Frames, string Locals, string Globals);

  // Runs the program, answering each stop with the command `next` gives for
  // it (by its number), and gives the stops, the output and how it ended.
  private static (List<Seen> Stops, string Output, DebugEnd End) Debug(string source, IReadOnlyList<int> breakpoints,
    Func<int, Action<DebugSession>> next, bool stopOnEntry = false, IReadOnlyList<DebugBreakpoint>? detailed = null,
    List<string>? logged = null)
  {
    var path = Path.Combine(Path.GetTempPath(), "fors-debug-test.fors");
    var session = DebugSession.Compile(source, path, out var diagnostics, out _);
    Assert.Empty(diagnostics);
    Assert.NotNull(session);
    session.SetBreakpoints(path, detailed ?? [.. breakpoints.Select(line => new DebugBreakpoint(line))]);
    var events = new BlockingCollection<object>();
    var output = new StringWriter { NewLine = "\n" };
    session.Start(output, output, null, [], stop => events.Add(stop), end => events.Add(end), stopOnEntry,
      line => logged?.Add(line));

    var stops = new List<Seen>();
    while (events.TryTake(out var happened, TimeSpan.FromSeconds(20)))
    {
      if (happened is DebugEnd end)
      {
        return (stops, output.ToString(), end);
      }

      var stop = (DebugStop)happened;
      var frames = session.Frames;
      stops.Add(new Seen(stop.Reason, stop.Location.Line,
        string.Join(" ", frames.Select(f => $"{f.Name}:{f.Location.Line}")),
        string.Join(" ", frames[0].Locals.Select(l => $"{l.Name}={l.Value}")),
        string.Join(" ", session.Globals.Select(g => $"{g.Name}={g.Value}"))));
      next(stops.Count)(session);
    }

    Assert.Fail("the program neither stopped nor ended");
    return default;
  }

  [Fact]
  public void ABreakpoint_StopsEveryTimeItsLineRuns()
  {
    var (stops, output, end) = Debug(Loop, [3], _ => s => s.Continue());

    Assert.Equal(["breakpoint 3 i=0", "breakpoint 3 i=1", "breakpoint 3 i=2"],
      stops.Select(s => $"{s.Reason} {s.Line} {s.Locals}"));
    Assert.Equal(["total=0", "total=0", "total=1"], stops.Select(s => s.Globals));
    Assert.Equal("3\n", output);
    Assert.Equal(new DebugEnd(0, null), end);
  }

  [Fact]
  public void StoppingOnEntry_StopsAtTheFirstStatement()
  {
    var (stops, _, _) = Debug(Loop, [], _ => s => s.Continue(), stopOnEntry: true);

    Assert.Equal(["entry 1"], stops.Select(s => $"{s.Reason} {s.Line}"));
  }

  [Fact]
  public void SteppingOver_GoesToTheNextLine_PastACall()
  {
    var (stops, _, _) = Debug(Calls, [6], n => n < 3 ? s => s.StepOver() : s => s.Continue());

    Assert.Equal(["breakpoint 6 main:6", "step 7 main:7", "step 8 main:8"],
      stops.Select(s => $"{s.Reason} {s.Line} {s.Frames}"));
    Assert.Equal("a=1 b=2 c=none", stops[1].Globals);
  }

  [Fact]
  public void SteppingIn_EntersTheCall_AndSteppingOut_LeavesIt()
  {
    var (stops, output, _) = Debug(Calls, [6], n => n switch
    {
      1 => s => s.StepIn(),
      2 => s => s.StepOver(),
      3 => s => s.StepOut(),
      _ => s => s.Continue(),
    });

    Assert.Equal(["breakpoint 6 main:6", "step 2 double:2 main:6", "step 3 double:3 main:6", "step 7 main:7"],
      stops.Select(s => $"{s.Reason} {s.Line} {s.Frames}"));
    Assert.Equal("n=1", stops[1].Locals);
    Assert.Equal("n=1 twice=2", stops[2].Locals);
    Assert.Equal("3\n", output);
  }

  [Fact]
  public void AValue_ShowsItsParts()
  {
    const string source = """
      struct Point { x: int, y: int }
      Point(x: 1, y: 2) -> p
      [10, 20] -> xs
      ["a": "b"] -> m
      (1, "t") -> pair
      p >> print
      """;
    DebugSession? seen = null;
    IReadOnlyList<DebugVariable> globals = [];
    var (_, _, _) = Debug(source, [6], _ => s =>
    {
      seen = s;
      globals = s.Globals;
      s.Continue();
    });

    Assert.NotNull(seen);
    var byName = globals.ToDictionary(g => g.Name);
    Assert.Equal("Point(x: 1, y: 2)", byName["p"].Value);
    Assert.Equal(["x=1", "y=2"], byName["p"].Children().Select(c => $"{c.Name}={c.Value}"));
    Assert.Equal(["[0]=10", "[1]=20"], byName["xs"].Children().Select(c => $"{c.Name}={c.Value}"));
    Assert.Equal(["\"a\"=\"b\""], byName["m"].Children().Select(c => $"{c.Name}={c.Value}"));
    Assert.Equal([".0=1", ".1=\"t\""], byName["pair"].Children().Select(c => $"{c.Name}={c.Value}"));
    Assert.False(byName["p"].Children()[0].HasChildren);
  }

  [Fact]
  public void ABreakpointWhereNoStatementIs_IsNotVerified()
  {
    var session = DebugSession.Compile(Loop, "x.fors", out _, out _)!;

    Assert.Equal([true, false, true], session.SetBreakpoints("x.fors", [3, 4, 5]));
  }

  [Fact]
  public void ARuntimeError_EndsTheSessionWithIt()
  {
    var (_, _, end) = Debug("1 -> a\n(a / 0) >> print", [], _ => s => s.Continue());

    Assert.Equal(1, end.ExitCode);
    Assert.Equal("division by zero", end.Error?.Message);
  }

  [Fact]
  public void Stopping_EndsTheProgramWherePaused()
  {
    var (stops, output, end) = Debug(Loop, [3], _ => s => s.Stop());

    Assert.Single(stops);
    Assert.Equal("", output);
    Assert.Equal(new DebugEnd(0, null), end);
  }

  // An expression evaluated in a frame of the paused program, as its value
  // or "error: why".
  private static string Evaluate(DebugSession session, string expression, int frame = 0)
  {
    var answer = new TaskCompletionSource<string>();
    session.Evaluate(expression, frame, (variable, error) =>
      answer.SetResult(variable is null ? $"error: {error}" : variable.Value));
    Assert.True(answer.Task.Wait(TimeSpan.FromSeconds(20)), "the evaluation never answered");
    return answer.Task.Result;
  }

  private const string Evaluated = """
    struct Pos { x: int, y: int }
    fn double(n: int): int {
      n * 2
    }
    fn find(xs: [int], wanted: int): int? {
      none -> mut found
      xs >> for x {
        if x == wanted {
          x => found
        }
      }
      found
    }
    [3, 4, 5] -> xs
    Pos(x: 1, y: 2) -> p
    (7, "seven") -> pair
    xs >> find(4) -> best
    double(xs >> length) >> print
    """;

  [Fact]
  public void NamesAndPaths_AreReadAsTheyAre()
  {
    var seen = new List<string>();
    var (_, output, _) = Debug(Evaluated, [18], _ => s =>
    {
      seen.AddRange([Evaluate(s, "xs"), Evaluate(s, "p.y"), Evaluate(s, "pair.1"), Evaluate(s, "(p).x")]);
      s.Continue();
    });

    Assert.Equal(["[3, 4, 5]", "2", "\"seven\"", "1"], seen);
    Assert.Equal("6\n", output);
  }

  [Fact]
  public void Expressions_RunOnThePausedProgram()
  {
    var seen = new List<string>();
    var (_, output, _) = Debug(Evaluated, [18], _ => s =>
    {
      seen.AddRange([
        Evaluate(s, "xs >> get(0)"),
        Evaluate(s, "double(p.x + p.y)"),
        Evaluate(s, "[5, 1] >> std.lists.sort"),
        Evaluate(s, "best + 1"),
        Evaluate(s, "\"{pair.0} is {pair.1}\""),
        Evaluate(s, "{\n  2 -> two\n  two * two\n}"),
      ]);
      s.Continue();
    });

    Assert.Equal(["3", "6", "[1, 5]", "5", "\"7 is seven\"", "4"], seen);
    Assert.Equal("6\n", output);
  }

  [Fact]
  public void AnExpression_SeesTheFrameAskedFor()
  {
    var seen = new List<string>();
    Debug(Evaluated, [9], n => s =>
    {
      if (n == 1)
      {
        seen.AddRange([Evaluate(s, "x * 100"), Evaluate(s, "wanted"), Evaluate(s, "pair", frame: 1),
          Evaluate(s, "x", frame: 1)]);
      }

      s.Continue();
    });

    Assert.Equal(["400", "4", "(7, \"seven\")", "error: 'x' is not defined"], seen);
  }

  [Fact]
  public void WhatCantBeEvaluated_SaysWhy()
  {
    var seen = new List<string>();
    var (_, output, end) = Debug(Evaluated, [18], _ => s =>
    {
      seen.AddRange([
        Evaluate(s, "xs + 1"),
        Evaluate(s, "5 => best"),
        Evaluate(s, "fn f(): int { 1 }"),
        Evaluate(s, "1 / (p.x - 1)"),
        Evaluate(s, "nope"),
      ]);
      s.Continue();
    });

    Assert.Equal([
      "error: expected int, found [int]",
      "error: evaluating can't change the program's variables ('=>')",
      "error: only an expression can be evaluated",
      "error: division by zero",
      "error: 'nope' is not defined",
    ], seen);
    Assert.Equal("6\n", output);
    Assert.Equal(new DebugEnd(0, null), end);
  }

  [Fact]
  public void AFunctionAnExpressionCalls_DoesntStopAtItsBreakpoints()
  {
    var seen = new List<string>();
    var (stops, _, _) = Debug(Evaluated, [3, 18], n => s =>
    {
      if (n == 1)
      {
        seen.Add(Evaluate(s, "double(21)"));
      }

      s.Continue();
    });

    Assert.Equal(["breakpoint 18", "breakpoint 3"], stops.Select(s => $"{s.Reason} {s.Line}"));
    Assert.Equal(["42"], seen);
  }

  private const string Counting = """
    0 -> mut total
    0..10 >> for i {
      total + i => total
    }
    total >> print
    """;

  [Fact]
  public void AConditionalBreakpoint_StopsOnlyWhereItsConditionHolds()
  {
    var (stops, output, _) = Debug(Counting, [], _ => s => s.Continue(),
      detailed: [new DebugBreakpoint(3, Condition: "i % 4 == 1")]);

    Assert.Equal(["i=1", "i=5", "i=9"], stops.Select(s => s.Locals));
    Assert.Equal("45\n", output);
  }

  [Theory]
  [InlineData("3", new[] { 2 })]
  [InlineData(">= 8", new[] { 7, 8, 9 })]
  [InlineData("< 3", new[] { 0, 1 })]
  [InlineData("% 4", new[] { 3, 7 })]
  [InlineData("== 10", new[] { 9 })]
  public void AHitCondition_CountsTheTimesTheLineIsReached(string hitCondition, int[] stoppedAt)
  {
    var (stops, _, _) = Debug(Counting, [], _ => s => s.Continue(),
      detailed: [new DebugBreakpoint(3, HitCondition: hitCondition)]);

    Assert.Equal(stoppedAt.Select(i => $"i={i}"), stops.Select(s => s.Locals));
  }

  [Fact]
  public void AHitCount_CountsOnlyWhenTheConditionHolds()
  {
    var (stops, _, _) = Debug(Counting, [], _ => s => s.Continue(),
      detailed: [new DebugBreakpoint(3, Condition: "i % 2 == 0", HitCondition: "2")]);

    Assert.Equal(["i=2"], stops.Select(s => s.Locals));
  }

  [Fact]
  public void ALogpoint_WritesItsLineAndGoesOn()
  {
    var logged = new List<string>();
    var (stops, output, _) = Debug(Counting, [], _ => s => s.Continue(),
      detailed: [new DebugBreakpoint(3, Condition: "i > 6", LogMessage: "i is {i}, \"total\" {total}")],
      logged: logged);

    Assert.Empty(stops);
    Assert.Equal(["i is 7, \"total\" 21\n", "i is 8, \"total\" 28\n", "i is 9, \"total\" 36\n"], logged);
    Assert.Equal("45\n", output);
  }

  [Fact]
  public void AConditionThatFails_StopsAndSaysWhy()
  {
    var logged = new List<string>();
    var (stops, _, _) = Debug(Counting, [], n => n == 1 ? s => s.Stop() : s => s.Continue(),
      detailed: [new DebugBreakpoint(3, Condition: "i + \"a\"")], logged: logged);

    Assert.Single(stops);
    Assert.Equal(["the condition 'i + \"a\"' on line 3 failed: expected int, found string\n"], logged);
  }

  [Fact]
  public void AHitConditionThatCantBeRead_IsNotVerified()
  {
    var session = DebugSession.Compile(Counting, "x.fors", out _, out _)!;

    Assert.Equal([true, false], session.SetBreakpoints("x.fors",
      [new DebugBreakpoint(3, HitCondition: "> 2"), new DebugBreakpoint(5, HitCondition: "often")]));
  }

  [Fact]
  public void APlainRun_HasNoStatementInstructions()
  {
    Assert.DoesNotContain("Statement", Pipeline.Compile(Loop).Disassembly);
  }

  // Tasks are threads: a breakpoint in a task's code stops that task, the
  // program's other threads paused too (only one runs at a time), each
  // showing its own frames; stepping goes on in the task that stopped.
  [Fact]
  public void ATasksBreakpoint_StopsThatTask_WithEveryThreadListed()
  {
    const string source = """
      use std.tasks
      fn square(n: int): int {
        n * n -> squared
        squared
      }
      [2, 3] >> tasks.map(square) -> squares
      squares >> print
      """;
    var path = Path.Combine(Path.GetTempPath(), "fors-debug-tasks.fors");
    var session = DebugSession.Compile(source, path, out var diagnostics, out _);
    Assert.Empty(diagnostics);
    Assert.NotNull(session);
    session.SetBreakpoints(path, [new DebugBreakpoint(4)]);
    var events = new BlockingCollection<object>();
    var output = new StringWriter { NewLine = "\n" };
    session.Start(output, output, null, [], stop => events.Add(stop), end => events.Add(end), stopOnEntry: false);

    var seen = new List<string>();
    while (events.TryTake(out var happened, TimeSpan.FromSeconds(20)))
    {
      if (happened is DebugEnd end)
      {
        Assert.Equal(new DebugEnd(0, null), end);
        break;
      }

      var stop = (DebugStop)happened;
      Assert.NotEqual(1, stop.Thread);
      Assert.Equal(stop.Thread, session.StoppedThread);
      var threads = session.Threads;
      Assert.Contains(threads, t => t is { Id: 1, Name: "main" });
      Assert.Contains(threads, t => t.Id == stop.Thread && t.Name.StartsWith("task ", StringComparison.Ordinal));
      seen.Add($"{stop.Location.Line} {string.Join(" ", session.Frames[0].Locals.Select(l => $"{l.Name}={l.Value}"))}");
      // the main task waits in the program's code, at the map
      Assert.Equal("main:6", string.Join(" ", session.FramesOf(1).Select(f => $"{f.Name}:{f.Location.Line}")));
      session.Continue();
    }

    Assert.Equal(["4 n=2 squared=4", "4 n=3 squared=9"], seen);
    Assert.Equal("[4, 9]\n", output.ToString());
  }
}

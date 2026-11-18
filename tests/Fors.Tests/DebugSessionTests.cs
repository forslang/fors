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
    Func<int, Action<DebugSession>> next, bool stopOnEntry = false)
  {
    var path = Path.Combine(Path.GetTempPath(), "fors-debug-test.fors");
    var session = DebugSession.Compile(source, path, out var diagnostics, out _);
    Assert.Empty(diagnostics);
    Assert.NotNull(session);
    session.SetBreakpoints(path, breakpoints);
    var events = new BlockingCollection<object>();
    var output = new StringWriter { NewLine = "\n" };
    session.Start(output, output, null, [], stop => events.Add(stop), end => events.Add(end), stopOnEntry);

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

  [Fact]
  public void APlainRun_HasNoStatementInstructions()
  {
    Assert.DoesNotContain("Statement", Pipeline.Compile(Loop).Disassembly);
  }
}

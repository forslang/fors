using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Debugging;

// Where a program is paused: a file (the program's own path, or a
// module's), a line and a column, counted from 1.
public sealed record DebugLocation(string File, int Line, int Column);

// Why a program paused, and where: "entry", "breakpoint", "step" or "pause".
public sealed record DebugStop(string Reason, DebugLocation Location);

// How a debugged program ended: its exit code, and its runtime error if it
// had one.
public sealed record DebugEnd(int ExitCode, Diagnostic? Error);

// A function running while the program is paused, the innermost first:
// its name ("main" for the top level), where it is, and its locals.
public sealed record DebugFrame(string Name, DebugLocation Location, IReadOnlyList<DebugVariable> Locals);

// A variable or a part of a value, as the VM shows it (text quoted), with
// its parts when it has any: a list's items, a map's entries, a struct's
// fields and so on, worked out when asked for.
public sealed class DebugVariable(string name, string value, string type,
  Func<IReadOnlyList<DebugVariable>>? children = null)
{
  public string Name { get; } = name;

  public string Value { get; } = value;

  public string Type { get; } = type;

  public bool HasChildren => children is not null;

  public IReadOnlyList<DebugVariable> Children() => children?.Invoke() ?? [];
}

// A program run under the debugger. Compiled with a Statement instruction
// at each statement's start (see Chunk.Debug), it runs on a thread of its
// own, which at each statement asks whether to pause: at a breakpoint's
// line, after a step, or when asked to. While it is paused the program's
// thread waits, and Frames and Globals describe it; Continue and the steps
// let it go on. Stepping compares frame depths: over stops at the next
// statement on another line in the same function or one that called it, in
// at the next statement on another line anywhere, out once the function has
// returned. A breakpoint stops a statement on its line, unless the statement
// before it was another one on the same line in the same function (a line
// with several statements stops once, while one statement running again,
// in a loop, stops each time).
public sealed class DebugSession
{
  private readonly Chunk _chunk;

  private readonly string _path;

  private readonly Dictionary<string, HashSet<int>> _breakpoints = new(PathComparer);

  // The lines of each file that have a statement, where a breakpoint can be.
  private readonly Dictionary<string, SortedSet<int>> _statementLines = new(PathComparer);

  private readonly SemaphoreSlim _resume = new(0);

  private readonly Lock _lock = new();

  private VirtualMachine? _vm;

  private Mode _mode = Mode.Run;

  private int _stepDepth;

  private DebugLocation? _stepLocation;

  private int _lastDepth = -1;

  private DebugLocation? _lastLocation;

  private (Chunk Chunk, int Ip) _lastStatement;

  private volatile bool _pauseRequested;

  private volatile bool _stopRequested;

  private bool _entryPending;

  private IReadOnlyList<DebugFrame> _frames = [];

  private IReadOnlyList<DebugVariable> _globals = [];

  private enum Mode
  {
    Run,
    StepOver,
    StepIn,
    StepOut,
  }

  private static StringComparer PathComparer =>
    OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

  private DebugSession(Chunk chunk, string path)
  {
    _chunk = chunk;
    _path = Path.GetFullPath(path);
    CollectStatementLines(chunk, []);
  }

  // The program at path, compiled for the debugger; or its errors.
  public static DebugSession? Compile(string source, string path, out IReadOnlyList<Diagnostic> diagnostics,
    out IReadOnlyList<Diagnostic> warnings, Func<string, string?>? readFile = null)
  {
    if (!Pipeline.TryCompileForDebugger(source, path, readFile, out var chunk, out var errors, out warnings))
    {
      diagnostics = errors;
      return null;
    }

    diagnostics = [];
    return new DebugSession(chunk, path);
  }

  // Sets a file's breakpoints, replacing the ones it had, and says for each
  // line asked for whether a statement is there (only those are kept).
  public IReadOnlyList<bool> SetBreakpoints(string file, IReadOnlyList<int> lines)
  {
    var full = Path.GetFullPath(file);
    var known = _statementLines.GetValueOrDefault(full);
    var verified = lines.Select(line => known?.Contains(line) == true).ToList();
    lock (_lock)
    {
      _breakpoints[full] = [.. lines.Where((_, i) => verified[i])];
    }

    return verified;
  }

  // Runs the program on a thread of its own (with a big stack, as the CLI
  // runs the VM), calling stopped whenever it pauses and ended once it is
  // over. With stopOnEntry, it pauses at its first statement.
  public void Start(TextWriter output, TextWriter error, TextReader? input, IReadOnlyList<string> arguments,
    Action<DebugStop> stopped, Action<DebugEnd> ended, bool stopOnEntry)
  {
    _entryPending = stopOnEntry;
    var hook = new Hook(this, stopped);
    var thread = new Thread(() =>
    {
      var vm = new VirtualMachine(_chunk, output, error, input, arguments) { StatementHook = hook };
      _vm = vm;
      try
      {
        var diagnostic = vm.Run();
        ended(new DebugEnd(vm.ExitCode ?? (diagnostic is null ? 0 : 1), diagnostic));
      }
      catch (Stopped)
      {
        ended(new DebugEnd(0, null));
      }
    }, 256 * 1024 * 1024)
    {
      IsBackground = true,
      Name = "Fors program",
    };
    thread.Start();
  }

  // The functions running, the innermost first; valid while paused.
  public IReadOnlyList<DebugFrame> Frames => _frames;

  // The program's top-level variables; valid while paused.
  public IReadOnlyList<DebugVariable> Globals => _globals;

  public void Continue() => Resume(Mode.Run);

  public void StepOver() => Resume(Mode.StepOver);

  public void StepIn() => Resume(Mode.StepIn);

  public void StepOut() => Resume(Mode.StepOut);

  // Pauses the program at its next statement.
  public void Pause() => _pauseRequested = true;

  // Ends the program at its next statement (at once when paused).
  public void Stop()
  {
    _stopRequested = true;
    _resume.Release();
  }

  private void Resume(Mode mode)
  {
    lock (_lock)
    {
      _mode = mode;
      _stepDepth = _lastDepth;
      _stepLocation = _lastLocation;
    }

    _resume.Release();
  }

  private sealed class Stopped : Exception;

  private sealed class Hook(DebugSession session, Action<DebugStop> stopped) : IStatementHook
  {
    public void AtStatement(int scope) => session.AtStatement(stopped);
  }

  private void AtStatement(Action<DebugStop> stopped)
  {
    if (_stopRequested)
    {
      throw new Stopped();
    }

    var vm = _vm!;
    var depth = vm.Depth;
    var location = Location(vm.CurrentSpan);
    var place = vm.CurrentPlace;
    string? reason;
    lock (_lock)
    {
      var sameLine = SameLine(location, _stepLocation);
      reason = _entryPending ? "entry"
        : _pauseRequested ? "pause"
        : _mode switch
        {
          Mode.StepIn when depth != _stepDepth || !sameLine => "step",
          Mode.StepOver when depth < _stepDepth || depth == _stepDepth && !sameLine => "step",
          Mode.StepOut when depth < _stepDepth => "step",
          _ => null,
        };
      if (reason is null && _breakpoints.TryGetValue(location.File, out var lines) && lines.Contains(location.Line)
          && !(depth == _lastDepth && SameLine(location, _lastLocation) && place != _lastStatement))
      {
        reason = "breakpoint";
      }

      _lastDepth = depth;
      _lastLocation = location;
      _lastStatement = place;
      if (reason is null)
      {
        return;
      }

      _entryPending = false;
      _pauseRequested = false;
      _mode = Mode.Run;
    }

    _frames = DescribeFrames(vm);
    _globals = [.. _chunk.Debug?.Globals.Select(g => Describe(g.Name, vm.Global(g.Slot))) ?? []];
    stopped(new DebugStop(reason, location));
    _resume.Wait();
    if (_stopRequested)
    {
      throw new Stopped();
    }
  }

  private static bool SameLine(DebugLocation a, DebugLocation? b) =>
    b is not null && a.Line == b.Line && PathComparer.Equals(a.File, b.File);

  private DebugLocation Location(Span span) =>
    new(span.Start.File is { } file ? Path.GetFullPath(file) : _path, span.Start.Line, span.Start.Column);

  // The frames, innermost first, leaving out the standard library's (whose
  // spans are hidden): each with the locals of the statement it is in.
  private List<DebugFrame> DescribeFrames(VirtualMachine vm)
  {
    var frames = new List<DebugFrame>();
    foreach (var (chunk, ip, frameBase) in vm.DebugFrames().Reverse())
    {
      if ((uint)ip >= (uint)chunk.Count || chunk.Spans[ip].IsHidden)
      {
        continue;
      }

      var name = ReferenceEquals(chunk, _chunk) ? "main" : chunk.Debug?.Name is { Length: > 0 } known ? known : "?";
      frames.Add(new DebugFrame(name, Location(chunk.Spans[ip]), Locals(vm, chunk, ip, frameBase)));
    }

    return frames;
  }

  // The locals visible at the statement an instruction is in: the nearest
  // Statement at or before it.
  private static List<DebugVariable> Locals(VirtualMachine vm, Chunk chunk, int ip, int frameBase)
  {
    var code = chunk.Code;
    for (var i = ip; i >= 0; i--)
    {
      if (code[i].Op == OpCode.Statement && chunk.Debug is { } debug && code[i].Operand < debug.Scopes.Count)
      {
        return [.. debug.Scopes[code[i].Operand].Select(l => Describe(l.Name, vm.StackValue(frameBase + l.Slot)))];
      }
    }

    return [];
  }

  // At most this many parts of a value are listed, and its text cut at
  // this many characters.
  private const int MostParts = 1000;

  private const int LongestText = 500;

  private static DebugVariable Describe(string name, Value value)
  {
    var text = Value.QuotedIfString(value);
    if (text.Length > LongestText)
    {
      text = text[..LongestText] + "…";
    }

    return new DebugVariable(name, text, value.Kind.Name(), Parts(value));
  }

  private static Func<IReadOnlyList<DebugVariable>>? Parts(Value value)
  {
    if (value.IsList && value.AsList.Length > 0)
    {
      var items = value.AsList.ToArray();
      return () => Numbered(items);
    }

    if (value.IsTuple)
    {
      var items = value.AsTuple;
      return () => [.. items.Take(MostParts).Select((item, i) => Describe($".{i}", item))];
    }

    if (value.IsSet && value.AsSet.Count > 0)
    {
      var set = value.AsSet;
      return () => Numbered([.. set.Take(MostParts)]);
    }

    if (value.IsMap && !value.AsMap.IsEmpty)
    {
      var map = value.AsMap;
      return () => [.. map.Take(MostParts).Select(entry => Describe(Value.QuotedIfString(entry.Key), entry.Value))];
    }

    if (value.IsStruct)
    {
      var structure = value.AsStruct;
      return () => [.. structure.Shape.FieldNames.Select((field, i) => Describe(field, structure.Fields[i]))];
    }

    if (value.IsVariant && value.AsVariant.Values.Count > 0)
    {
      var variant = value.AsVariant;
      return () => [.. variant.Values.Select((item, i) => Describe(variant.Shape.ValueNames?[i] ?? $"{i}", item))];
    }

    return null;
  }

  private static List<DebugVariable> Numbered(IReadOnlyList<Value> items) =>
    [.. items.Take(MostParts).Select((item, i) => Describe($"[{i}]", item))];

  // Every line with a statement, through every function's chunk.
  private void CollectStatementLines(Chunk chunk, HashSet<Chunk> seen)
  {
    if (!seen.Add(chunk))
    {
      return;
    }

    var code = chunk.Code;
    for (var i = 0; i < code.Length; i++)
    {
      if (code[i].Op == OpCode.Statement)
      {
        var location = Location(chunk.Spans[i]);
        if (!_statementLines.TryGetValue(location.File, out var lines))
        {
          _statementLines[location.File] = lines = [];
        }

        lines.Add(location.Line);
      }
    }

    foreach (var constant in chunk.Constants)
    {
      if (constant.IsFunction)
      {
        CollectStatementLines(constant.AsFunction.Chunk, seen);
      }
    }
  }
}

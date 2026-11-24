using System.Collections.Concurrent;
using Fors.Bytecode;
using Fors.Checking;
using Fors.Compiling;
using Fors.Lexing;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Debugging;

// Where a program is paused: a file (the program's own path, or a
// module's), a line and a column, counted from 1.
public sealed record DebugLocation(string File, int Line, int Column);

// A breakpoint: its line, and optionally a condition (an expression, which
// must be true there for it to stop), a hit condition (how many times it
// must be reached first: "5" the fifth time, ">= 5", "> 5", "<= 5", "< 5",
// "== 5", or "% 5" every fifth time; counted when the condition holds) and
// a log message (written out instead of stopping, with {expressions} in it
// as in Fors text).
public sealed record DebugBreakpoint(int Line, string? Condition = null, string? HitCondition = null,
  string? LogMessage = null);

// Why a program paused, and where: "entry", "breakpoint", "step" or "pause".
public sealed record DebugStop(string Reason, DebugLocation Location, int Thread = 1);

// A thread of the program while it is paused: its main task (1), or one of
// its tasks.
public sealed record DebugThread(int Id, string Name);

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

  private readonly Dictionary<string, Dictionary<int, Breakpoint>> _breakpoints = new(PathComparer);

  // A breakpoint as set, with how many times it has been hit.
  private sealed class Breakpoint(DebugBreakpoint given, Func<int, bool> hitCondition)
  {
    public DebugBreakpoint Given { get; } = given;

    public Func<int, bool> HitCondition { get; } = hitCondition;

    public int Hits { get; set; }
  }

  // Where logpoints write, and where a condition that fails says why.
  private Action<string> _logged = _ => { };

  // The lines of each file that have a statement, where a breakpoint can be.
  private readonly Dictionary<string, SortedSet<int>> _statementLines = new(PathComparer);

  private readonly SemaphoreSlim _resume = new(0);

  private readonly Lock _lock = new();

  private VirtualMachine? _vm;

  private Mode _mode = Mode.Run;

  private int _stepDepth;

  private DebugLocation? _stepLocation;

  // The thread a step was asked in, which alone stops for it.
  private VirtualMachine? _stepVm;

  // Each thread's last statement: its depth, line and instruction.
  private sealed class Last
  {
    public int Depth { get; set; } = -1;

    public DebugLocation? Location { get; set; }

    public (Chunk Chunk, int Ip) Statement { get; set; }
  }

  private readonly Dictionary<VirtualMachine, Last> _last = new(ReferenceEqualityComparer.Instance);

  // The threads: the program's VM and each task's, numbered as they first
  // run a statement (the program's is 1).
  private readonly List<(VirtualMachine Vm, int Id)> _threads = [];

  private int _nextThread = 1;

  private int ThreadOf(VirtualMachine vm)
  {
    foreach (var (known, id) in _threads)
    {
      if (ReferenceEquals(known, vm))
      {
        return id;
      }
    }

    var added = _nextThread++;
    _threads.Add((vm, added));
    return added;
  }

  private volatile bool _pauseRequested;

  private volatile bool _stopRequested;

  private bool _entryPending;

  private IReadOnlyList<DebugFrame> _frames = [];

  private IReadOnlyList<DebugVariable> _globals = [];

  // The program's checker and compiler, for expressions typed while it is
  // paused, and the type of each name where it is declared.
  private readonly TypeChecker _checker;

  private readonly Compiler _compiler;

  private readonly IReadOnlyDictionary<Span, TypeSymbol> _declaredTypes;

  // The frames as Frames lists them, with what evaluating in one needs.
  private IReadOnlyList<FrameData> _frameData = [];

  private sealed record FrameData(int Base, IReadOnlyList<(string Name, int Slot, Span? Declared)> Locals);

  // Work for the program's thread while it is paused (evaluating), and
  // whether it is paused, so work never waits on a program that went on.
  private readonly ConcurrentQueue<Action> _work = new();

  private bool _paused;

  private bool _evaluating;

  private enum Mode
  {
    Run,
    StepOver,
    StepIn,
    StepOut,
  }

  private static StringComparer PathComparer =>
    OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

  private DebugSession(Chunk chunk, string path, TypeChecker checker, Compiler compiler)
  {
    _chunk = chunk;
    _checker = checker;
    _compiler = compiler;
    _declaredTypes = checker.DeclaredTypes;
    _path = Path.GetFullPath(path);
    CollectStatementLines(chunk, []);
  }

  // The program at path, compiled for the debugger; or its errors.
  public static DebugSession? Compile(string source, string path, out IReadOnlyList<Diagnostic> diagnostics,
    out IReadOnlyList<Diagnostic> warnings, Func<string, string?>? readFile = null)
  {
    if (!Pipeline.TryCompileForDebugger(source, path, readFile, out var chunk, out var errors, out warnings,
          out var checker, out var compiler))
    {
      diagnostics = errors;
      return null;
    }

    diagnostics = [];
    return new DebugSession(chunk, path, checker!, compiler!);
  }

  // Sets a file's breakpoints, replacing the ones it had, and says for each
  // whether it is kept: a statement must be on its line, and its hit
  // condition must be one this understands.
  public IReadOnlyList<bool> SetBreakpoints(string file, IReadOnlyList<int> lines) =>
    SetBreakpoints(file, [.. lines.Select(line => new DebugBreakpoint(line))]);

  public IReadOnlyList<bool> SetBreakpoints(string file, IReadOnlyList<DebugBreakpoint> breakpoints)
  {
    var full = Path.GetFullPath(file);
    var known = _statementLines.GetValueOrDefault(full);
    var kept = new Dictionary<int, Breakpoint>();
    var verified = new List<bool>();
    foreach (var breakpoint in breakpoints)
    {
      var hitCondition = HitCondition(breakpoint.HitCondition);
      var ok = known?.Contains(breakpoint.Line) == true && hitCondition is not null;
      verified.Add(ok);
      if (ok)
      {
        kept[breakpoint.Line] = new Breakpoint(breakpoint, hitCondition!);
      }
    }

    lock (_lock)
    {
      _breakpoints[full] = kept;
    }

    return verified;
  }

  // A hit condition as a test of the hit count; null when it can't be read.
  private static Func<int, bool>? HitCondition(string? text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return _ => true;
    }

    var trimmed = text.Trim();
    var operators = new[] { ">=", "<=", "==", ">", "<", "%" };
    var op = operators.FirstOrDefault(trimmed.StartsWith) ?? "==";
    var number = trimmed[(trimmed.StartsWith(op) ? op.Length : 0)..].Trim();
    if (!int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
          out var n))
    {
      return null;
    }

    return op switch
    {
      ">=" => hits => hits >= n,
      "<=" => hits => hits <= n,
      ">" => hits => hits > n,
      "<" => hits => hits < n,
      "%" => hits => n > 0 && hits % n == 0,
      _ => hits => hits == n,
    };
  }

  // Runs the program on a thread of its own (with a big stack, as the CLI
  // runs the VM), calling stopped whenever it pauses and ended once it is
  // over. With stopOnEntry, it pauses at its first statement. Logpoints'
  // lines, and why a breakpoint's condition couldn't be worked out, go to
  // logged.
  public void Start(TextWriter output, TextWriter error, TextReader? input, IReadOnlyList<string> arguments,
    Action<DebugStop> stopped, Action<DebugEnd> ended, bool stopOnEntry, Action<string>? logged = null)
  {
    _entryPending = stopOnEntry;
    _logged = logged ?? (_ => { });
    var hook = new Hook(this, stopped);
    var thread = new Thread(() =>
    {
      var vm = new VirtualMachine(_chunk, output, error, input, arguments) { StatementHook = hook };
      _vm = vm;
      lock (_lock)
      {
        ThreadOf(vm);
      }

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
      var last = _vm is { } vm && _last.TryGetValue(vm, out var found) ? found : new Last();
      _stepDepth = last.Depth;
      _stepLocation = last.Location;
      _stepVm = _vm;
    }

    _resume.Release();
  }

  private sealed class Stopped : Exception;

  private sealed class Hook(DebugSession session, Action<DebugStop> stopped) : IStatementHook
  {
    public void AtStatement(VirtualMachine vm, int scope) => session.AtStatement(vm, stopped);

    public void Ended(VirtualMachine vm) => session.Ended(vm);
  }

  // A task's VM has ended: it is no longer a thread.
  private void Ended(VirtualMachine vm)
  {
    lock (_lock)
    {
      _threads.RemoveAll(t => ReferenceEquals(t.Vm, vm));
      _last.Remove(vm);
      if (ReferenceEquals(_stepVm, vm))
      {
        // a step out of a task's end stops wherever the program goes on
        _stepVm = null;
      }
    }
  }

  // The threads; valid while paused.
  public IReadOnlyList<DebugThread> Threads
  {
    get
    {
      lock (_lock)
      {
        return [.. _threads.OrderBy(t => t.Id).Select(t => new DebugThread(t.Id, t.Id == 1 ? "main" : $"task {t.Id - 1}"))];
      }
    }
  }

  // A thread's frames, innermost first; valid while paused (the other
  // threads wait their turn then, so theirs are still). The stopped thread's
  // are Frames.
  public IReadOnlyList<DebugFrame> FramesOf(int thread)
  {
    VirtualMachine? vm;
    lock (_lock)
    {
      vm = _threads.FirstOrDefault(t => t.Id == thread).Vm;
    }

    return vm is null ? [] : ReferenceEquals(vm, _vm) ? _frames : DescribeFrames(vm, keep: false);
  }

  // The thread that stopped last.
  public int StoppedThread
  {
    get
    {
      lock (_lock)
      {
        return _vm is { } vm ? ThreadOf(vm) : 1;
      }
    }
  }

  private void AtStatement(VirtualMachine vm, Action<DebugStop> stopped)
  {
    if (_stopRequested)
    {
      throw new Stopped();
    }

    // the program's own functions, called by an expression being evaluated
    if (_evaluating)
    {
      return;
    }

    // only one task runs at a time (see Scheduler), so the VM at a
    // statement is the one to describe and evaluate in
    _vm = vm;
    var depth = vm.Depth;
    var location = Location(vm.CurrentSpan);
    var place = vm.CurrentPlace;
    string? reason;
    Breakpoint? reached = null;
    int thread;
    lock (_lock)
    {
      thread = ThreadOf(vm);
      if (!_last.TryGetValue(vm, out var last))
      {
        last = new Last();
        _last[vm] = last;
      }

      var stepping = _stepVm is null || ReferenceEquals(_stepVm, vm);
      var sameLine = SameLine(location, _stepLocation);
      reason = _entryPending ? "entry"
        : _pauseRequested ? "pause"
        : !stepping ? null
        : _stepVm is null && _mode != Mode.Run ? "step"
        : _mode switch
        {
          Mode.StepIn when depth != _stepDepth || !sameLine => "step",
          Mode.StepOver when depth < _stepDepth || depth == _stepDepth && !sameLine => "step",
          Mode.StepOut when depth < _stepDepth => "step",
          _ => null,
        };
      if (reason is null && _breakpoints.TryGetValue(location.File, out var lines)
          && lines.TryGetValue(location.Line, out var breakpoint)
          && !(depth == last.Depth && SameLine(location, last.Location) && place != last.Statement))
      {
        reached = breakpoint;
      }

      last.Depth = depth;
      last.Location = location;
      last.Statement = place;
      if (reason is null && reached is null)
      {
        return;
      }
    }

    // A breakpoint's condition, hit count and log message are worked out
    // here, on the program's thread, as an evaluation in the innermost frame.
    if (reason is null)
    {
      if (reached is null || !ShouldStop(vm, reached))
      {
        return;
      }

      reason = "breakpoint";
    }

    lock (_lock)
    {
      _entryPending = false;
      _pauseRequested = false;
      _mode = Mode.Run;
    }

    _frames = DescribeFrames(vm);
    _globals = [.. _chunk.Debug?.Globals.Select(g => Describe(g.Name, vm.Global(g.Slot))) ?? []];
    lock (_lock)
    {
      _paused = true;
    }

    stopped(new DebugStop(reason, location, thread));

    // Each release is either work (an evaluation) or going on.
    while (true)
    {
      _resume.Wait();
      Action? work;
      lock (_lock)
      {
        if (!_work.TryDequeue(out work))
        {
          _paused = false;
        }
      }

      if (work is null)
      {
        break;
      }

      work();
    }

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
  private List<DebugFrame> DescribeFrames(VirtualMachine vm, bool keep = true)
  {
    var frames = new List<DebugFrame>();
    var data = new List<FrameData>();
    if (keep)
    {
      _frameData = data;
    }

    foreach (var (chunk, ip, frameBase) in vm.DebugFrames().Reverse())
    {
      if ((uint)ip >= (uint)chunk.Count || chunk.Spans[ip].IsHidden)
      {
        continue;
      }

      var name = ReferenceEquals(chunk, _chunk) ? "main" : chunk.Debug?.Name is { Length: > 0 } known ? known : "?";
      var scope = Scope(chunk, ip);
      frames.Add(new DebugFrame(name, Location(chunk.Spans[ip]),
        [.. scope.Select(l => Describe(l.Name, vm.StackValue(frameBase + l.Slot)))]));
      data.Add(new FrameData(frameBase, scope));
    }

    return frames;
  }

  // The locals visible at the statement an instruction is in: the nearest
  // Statement at or before it.
  private static IReadOnlyList<(string Name, int Slot, Span? Declared)> Scope(Chunk chunk, int ip)
  {
    var code = chunk.Code;
    for (var i = ip; i >= 0; i--)
    {
      if (code[i].Op == OpCode.Statement && chunk.Debug is { } debug && code[i].Operand < debug.Scopes.Count)
      {
        return debug.Scopes[code[i].Operand];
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

  // Evaluates an expression in one of the paused program's frames (0 the
  // innermost, as Frames lists them) and calls done with its value, or with
  // why there is none, on the program's thread (or at once when the program
  // isn't paused). A name or a path of fields and tuple items is read
  // straight from the values; anything else is checked and compiled where
  // the program is paused, with the frame's locals as its names, and run on
  // the paused program, which goes on afterwards as if nothing had run.
  // Breakpoints don't stop the program's functions it calls, and it can't
  // change the program's variables ('=>' is refused).
  public void Evaluate(string expression, int frame, Action<DebugVariable?, string?> done)
  {
    lock (_lock)
    {
      if (!_paused)
      {
        done(null, "the program isn't paused");
        return;
      }

      _work.Enqueue(() =>
      {
        var finished = false;
        try
        {
          var (value, error) = EvaluateValue(expression, frame);
          var variable = value is { } found ? Describe("", found) : null;
          finished = true;
          done(variable, error);
        }
        finally
        {
          if (!finished)
          {
            done(null, "the program was stopped");
          }
        }
      });
    }

    _resume.Release();
  }

  private (Value? Value, string? Error) EvaluateValue(string text, int frame)
  {
    var parsed = Pipeline.Parse(text, EvaluationFile);
    if (parsed.Diagnostics.FirstOrDefault() is { } parseError)
    {
      return (null, parseError.MessageWithHint);
    }

    if (parsed.Tokens.Any(t => t.Kind == TokenKind.FatArrow))
    {
      return (null, "evaluating can't change the program's variables ('=>')");
    }

    var program = parsed.Program;
    if (program.Statements is not [ExpressionStatement { Expression: var expression }]
        || program.Uses.Count + program.Functions.Count + program.NativeFunctions.Count + program.Structs.Count
        + program.Enums.Count + program.Traits.Count + program.TypeAliases.Count + program.Impls.Count
        + program.Tests.Count > 0)
    {
      return (null, "only an expression can be evaluated");
    }

    var vm = _vm!;
    var data = (uint)frame < (uint)_frameData.Count ? _frameData[frame] : null;
    if (ReadPath(expression, vm, data) is { } read)
    {
      return (read, null);
    }

    // The frame's locals and the globals they don't hide become the
    // expression's names, with their values now and their types where they
    // are declared; an optional that isn't none here is taken as what it
    // holds, as a check before the pause would have narrowed it.
    var names = new List<(string Name, Value Value, TypeSymbol Type)>();
    foreach (var local in data?.Locals ?? [])
    {
      var type = local.Declared is { } declared && _declaredTypes.TryGetValue(declared, out var found)
        ? found
        : TypeSymbol.Unknown;
      names.Add((local.Name, vm.StackValue(data!.Base + local.Slot), type));
    }

    foreach (var global in _chunk.Debug?.Globals ?? [])
    {
      if (names.All(n => n.Name != global.Name) && _checker.GlobalType(global.Name) is { } type)
      {
        names.Add((global.Name, vm.Global(global.Slot), type));
      }
    }

    var typed = names.Select(n =>
    {
      var type = TypeSymbol.Substitute(n.Type, new Dictionary<string, TypeSymbol>());
      return (n.Name, type is OptionalTypeSymbol optional && !n.Value.IsNone ? optional.Inner : type);
    }).ToList();
    var diagnostics = new DiagnosticBag();
    _checker.CheckEvaluation(expression, typed, diagnostics);
    if (diagnostics.FirstOrDefault() is { } typeError)
    {
      return (null, typeError.MessageWithHint);
    }

    var values = names.Select(n => n.Value).ToArray();
    var function = _compiler.CompileEvaluation(expression, [.. names.Select(n => n.Name)], diagnostics);
    if (diagnostics.FirstOrDefault() is { } compileError)
    {
      return (null, compileError.MessageWithHint);
    }

    _evaluating = true;
    try
    {
      var (value, error) = vm.Evaluate(Value.Function(function), values);
      return error is null ? (value, null) : (null, error);
    }
    finally
    {
      _evaluating = false;
    }
  }

  // What an expression's places are named for, so they never meet the
  // program's own.
  private const string EvaluationFile = "<evaluation>";

  // Whether a breakpoint reached stops the program: its condition holds (a
  // condition that can't be worked out stops it, saying why), its hit count
  // is one it wants, and it isn't a logpoint, which writes its line instead.
  private bool ShouldStop(VirtualMachine vm, Breakpoint breakpoint)
  {
    var given = breakpoint.Given;
    if (given.Condition is null && given.LogMessage is null)
    {
      breakpoint.Hits++;
      return breakpoint.HitCondition(breakpoint.Hits);
    }

    var (chunk, ip, frameBase) = vm.DebugFrames()[^1];
    _frameData = [new FrameData(frameBase, Scope(chunk, ip))];
    if (!string.IsNullOrWhiteSpace(given.Condition))
    {
      var (value, error) = EvaluateValue(given.Condition, 0);
      if (error is not null || value is not { IsBool: true })
      {
        _logged($"the condition '{given.Condition}' on line {given.Line} " +
                (error is not null ? $"failed: {error}" : $"isn't a bool, so it stops: {value}") + "\n");
        return true;
      }

      if (!value.Value.AsBool)
      {
        return false;
      }
    }

    breakpoint.Hits++;
    if (!breakpoint.HitCondition(breakpoint.Hits))
    {
      return false;
    }

    if (given.LogMessage is null)
    {
      return true;
    }

    // The message as Fors text, so {expressions} in it are interpolated.
    var text = "\"" + given.LogMessage.Replace("\\", "\\\\").Replace("\"", "\\\"")
      .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
    var (message, failed) = EvaluateValue(text, 0);
    _logged((failed ?? (message is { IsString: true } line ? line.AsString : message.ToString())) + "\n");
    return false;
  }

  // A name of the frame's locals or the globals, or a path of fields and
  // tuple items from one (`p.pos.x`, `pair.0`), read as it is; null for
  // anything else, which is compiled.
  private Value? ReadPath(Expression expression, VirtualMachine vm, FrameData? frame)
  {
    switch (expression)
    {
      case NameExpression name:
        if (frame?.Locals.LastOrDefault(l => l.Name == name.Name) is { Name: not null } local)
        {
          return vm.StackValue(frame.Base + local.Slot);
        }

        return _chunk.Debug?.Globals.LastOrDefault(g => g.Name == name.Name) is { Name: not null } global
          ? vm.Global(global.Slot)
          : null;
      case ParenthesizedExpression parenthesized:
        return ReadPath(parenthesized.Inner, vm, frame);
      case FieldExpression field when ReadPath(field.Target, vm, frame) is { } target:
        if (target.IsStruct)
        {
          var structure = target.AsStruct;
          var index = structure.Shape.FieldNames.ToList().IndexOf(field.Name);
          return index >= 0 ? structure.Fields[index] : null;
        }

        return target.IsTuple && int.TryParse(field.Name, out var item) && (uint)item < (uint)target.AsTuple.Length
          ? target.AsTuple[item]
          : null;
      default:
        return null;
    }
  }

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

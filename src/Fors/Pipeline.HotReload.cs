using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors;

// What a hot reload did: applied (the running program now runs the new
// functions), or not, because the new version doesn't compile (its
// errors; the old one goes on) or changes something a running program
// can't take (Restart says what, and the program must start again).
public sealed record HotReloadResult(
  bool Applied,
  string? Restart,
  IReadOnlyList<Diagnostic> Diagnostics,
  IReadOnlyList<Diagnostic> Warnings,
  int Changed);

// A program run on the VM that takes new versions of its code while it
// runs (`fors run --hot`). A reload compiles the new version, checks that
// only function and lambda bodies (and functions added) differ, and then,
// while no Fors code runs (it waits for the running task to wait: for I/O,
// a timer, a channel), gives every function and lambda of the running
// program the new code: calls from then on run it, calls running finish
// on the old code. Values, globals, open connections and tasks stay as
// they are. Anything else (top-level code, a struct, an enum, a trait, an
// impl's shape, the uses, a module's values) is a change only a new start
// can take, which Restart says.
//
// Functions are matched by a key that stays from one compile to the next
// (Chunk.GlobalKeys: a function's module and name), lambdas by their order
// in the function holding them. A new compile's global slots are moved to
// the running program's, and functions it adds get slots of their own
// past the program's (GlobalHeadroom of them).
public sealed class HotProgram
{
  private const int GlobalHeadroom = 4096;

  private readonly string _path;

  private readonly Chunk _chunk;

  private Dictionary<string, string> _skeleton;

  // Each function's and the top-level code's text with their bodies, to
  // count what a reload changed.
  private Dictionary<string, string> _bodies = [];

  // Each function's global, by its key, and its function now.
  private readonly Dictionary<string, int> _slots = [];

  private readonly Dictionary<string, FunctionObject> _functions = [];

  // The top-level code's lambdas, in order.
  private readonly List<FunctionObject> _lambdas;

  private int _nextSlot;

  private VirtualMachine? _vm;

  private HotProgram(string path, Chunk chunk, Dictionary<string, string> skeleton)
  {
    _path = path;
    _chunk = chunk;
    _skeleton = skeleton;
    foreach (var (slot, key) in chunk.GlobalKeys)
    {
      _slots[key] = slot;
    }

    var registered = Registered(chunk);
    foreach (var (key, function) in registered)
    {
      _functions[key] = function;
    }

    _lambdas = Lambdas(chunk, registered.Values);
    _nextSlot = chunk.GlobalCount;
    chunk.GlobalCount += GlobalHeadroom;
  }

  // The program compiled, or its errors.
  public static HotProgram? Compile(string source, string path, out IReadOnlyList<Diagnostic> diagnostics,
    out IReadOnlyList<Diagnostic> warnings)
  {
    Dictionary<string, string>? skeleton = null;
    Dictionary<string, string>? bodies = null;
    if (!Pipeline.TryCompileForHotReload(source, path, out var chunk, out var errors, out warnings,
          (modules, program) => (skeleton, bodies) = Skeleton(path, modules, program)))
    {
      diagnostics = errors;
      return null;
    }

    diagnostics = [];
    return new HotProgram(path, chunk, skeleton!) { _bodies = bodies! };
  }

  // Runs it, as Pipeline.Run does; reloads may come from other threads
  // meanwhile.
  public IReadOnlyList<Diagnostic> Run(TextWriter output, TextWriter? debug = null, Action<int>? exited = null,
    TextReader? input = null, IReadOnlyList<string>? arguments = null,
    IReadOnlyDictionary<string, string>? environment = null)
  {
    var vm = new VirtualMachine(_chunk, output, debug, input, arguments, environment);
    // always a scheduler, so a reload can wait for a turn
    _ = vm.Tasks;
    Volatile.Write(ref _vm, vm);
    var diagnostic = vm.Run();
    if (vm.ExitCode is { } code)
    {
      exited?.Invoke(code);
    }

    return diagnostic is not null ? [diagnostic] : [];
  }

  // Takes the file's new text (its modules read from disk), from a thread
  // of its own; waits for the running program to wait before swapping.
  public HotReloadResult Reload(string source)
  {
    Dictionary<string, string>? skeleton = null;
    Dictionary<string, string>? bodies = null;
    if (!Pipeline.TryCompileForHotReload(source, _path, out var chunk, out var errors, out var warnings,
          (modules, program) => (skeleton, bodies) = Skeleton(_path, modules, program)))
    {
      return new HotReloadResult(false, null, errors, warnings, 0);
    }

    if (Difference(_skeleton, skeleton!) is { } difference)
    {
      return new HotReloadResult(false, difference, [], warnings, 0);
    }

    // the new compile's slots, moved to the running program's
    var moved = new Dictionary<int, int>();
    var added = new Dictionary<string, int>();
    foreach (var (slot, key) in chunk.GlobalKeys)
    {
      if (_slots.TryGetValue(key, out var old))
      {
        moved[slot] = old;
      }
      else if (key.Contains("value:", StringComparison.Ordinal) || _nextSlot + added.Count >= _chunk.GlobalCount)
      {
        return new HotReloadResult(false, "the program's values changed", [], warnings, 0);
      }
      else
      {
        added[key] = _nextSlot + added.Count;
        moved[slot] = added[key];
      }
    }

    var registered = Registered(chunk);
    var lambdas = Lambdas(chunk, registered.Values);
    if (lambdas.Count != _lambdas.Count)
    {
      return new HotReloadResult(false, "the top-level code changed", [], warnings, 0);
    }

    var natives = Builtins.Functions.Count;
    var seen = new HashSet<Chunk>(ReferenceEqualityComparer.Instance) { chunk };
    foreach (var function in registered.Values.Concat(lambdas))
    {
      MoveSlots(function.Chunk, moved, natives, seen);
    }

    var vm = Volatile.Read(ref _vm) ?? throw new InvalidOperationException("the program isn't running");
    var changed = bodies!.Count(b => !_bodies.TryGetValue(b.Key, out var old) || old != b.Value);
    vm.Tasks.Scheduler.WithTurn(() =>
    {
      foreach (var (key, function) in registered)
      {
        if (_functions.TryGetValue(key, out var running))
        {
          Merge(running, function);
        }
        else
        {
          vm.Globals[added[key]] = Value.Function(function);
          _functions[key] = function;
          _slots[key] = added[key];
        }
      }

      for (var i = 0; i < lambdas.Count; i++)
      {
        Merge(_lambdas[i], lambdas[i]);
      }

      _nextSlot += added.Count;
      _skeleton = skeleton ?? _skeleton;
      _bodies = bodies ?? _bodies;
    });
    return new HotReloadResult(true, null, [], warnings, changed);
  }

  // Gives the running function the new one's code, and the lambdas inside
  // it theirs first (matched by order, when they still line up), so a
  // closure made from one before runs the new code too; the new code's
  // lambdas become the running ones, so the next reload finds them.
  private static void Merge(FunctionObject running, FunctionObject newer)
  {
    if (ReferenceEquals(running, newer))
    {
      return;
    }

    var old = FunctionConstants(running.Chunk);
    var now = FunctionConstants(newer.Chunk);
    if (old.Count == now.Count && old.Zip(now).All(p => p.First.Function.Name == p.Second.Function.Name))
    {
      for (var i = 0; i < old.Count; i++)
      {
        Merge(old[i].Function, now[i].Function);
        newer.Chunk.SetConstant(now[i].Index, Value.Function(old[i].Function));
      }
    }

    running.Replace(newer);
  }

  private static List<(int Index, FunctionObject Function)> FunctionConstants(Chunk chunk) =>
  [
    .. chunk.Constants.Select((value, index) => (value, index)).Where(c => c.value.IsFunction)
      .Select(c => (c.index, c.value.AsFunction)),
  ];

  // The functions the code registers as globals (a function constant
  // stored straight into a function's slot), by their keys.
  internal static Dictionary<string, FunctionObject> Registered(Chunk chunk)
  {
    var registered = new Dictionary<string, FunctionObject>();
    var code = chunk.Instructions;
    for (var i = 0; i + 1 < code.Count; i++)
    {
      if (code[i] is { Op: OpCode.Constant } constant && chunk.Constants[constant.Operand].IsFunction
          && code[i + 1] is { Op: OpCode.SetGlobal } set && chunk.GlobalKeys.TryGetValue(set.Operand, out var key)
          && !key.Contains("value:", StringComparison.Ordinal))
      {
        registered.TryAdd(key, chunk.Constants[constant.Operand].AsFunction);
      }
    }

    return registered;
  }

  // The top-level code's own lambdas: its function constants that aren't
  // registered functions.
  private static List<FunctionObject> Lambdas(Chunk chunk, IEnumerable<FunctionObject> registered)
  {
    var named = new HashSet<FunctionObject>(registered, ReferenceEqualityComparer.Instance);
    return [.. FunctionConstants(chunk).Select(c => c.Function).Where(f => !named.Contains(f))];
  }

  // Moves the new compile's global slots to the running program's, in the
  // chunk and the lambdas inside it.
  private static void MoveSlots(Chunk chunk, Dictionary<int, int> moved, int natives, HashSet<Chunk> seen)
  {
    if (!seen.Add(chunk))
    {
      return;
    }

    for (var i = 0; i < chunk.Count; i++)
    {
      if (chunk.Instructions[i] is { Op: OpCode.GetGlobal or OpCode.SetGlobal } instruction
          && instruction.Operand >= natives && moved.TryGetValue(instruction.Operand, out var slot))
      {
        chunk.SetOperand(i, slot);
      }
    }

    foreach (var (_, function) in FunctionConstants(chunk))
    {
      MoveSlots(function.Chunk, moved, natives, seen);
    }
  }

  // What a running program can't take a change to, per file and part:
  // its uses, types, traits, impls (their functions' bodies left out) and
  // top-level code (lambdas' bodies left out). Functions aren't in it.
  // With it, each function's and each file's top-level code's and impls'
  // text, bodies and all.
  private static (Dictionary<string, string> Skeleton, Dictionary<string, string> Bodies) Skeleton(string path,
    IReadOnlyList<Pipeline.LoadedModule> modules, ProgramNode program)
  {
    var parts = new Dictionary<string, string>();
    var bodies = new Dictionary<string, string>();
    foreach (var (file, node) in modules.Select(m => (m.Path, m.Parsed.Program)).Append((Path.GetFileName(path), program)))
    {
      foreach (var function in node.Functions)
      {
        bodies[$"fn {function.Name} in {file}"] = Printer.Print(function);
      }

      bodies[$"the top-level code in {file}"] = string.Join("\n", node.Statements.Select(Printer.Print));
      bodies[$"the impls in {file}"] = string.Join("\n", node.Impls.Select(Printer.Print));
    }

    Printer.SkipBodies = true;
    try
    {
      foreach (var (file, node) in modules.Select(m => (m.Path, m.Parsed.Program)).Append((Path.GetFileName(path), program)))
      {
        void Part(string what, string text) => parts[$"{what} in {file}"] = text;

        Part("the uses", string.Join("\n", node.Uses.Select(Printer.Print).Order(StringComparer.Ordinal)));
        Part("the top-level code", string.Join("\n", node.Statements.Select(Printer.Print)));
        foreach (var alias in node.TypeAliases)
        {
          Part($"type {alias.Name}", Printer.Print(alias));
        }

        foreach (var declaration in node.Structs)
        {
          Part($"struct {declaration.Name}", Printer.Print(declaration));
        }

        foreach (var declaration in node.Enums)
        {
          Part($"enum {declaration.Name}", Printer.Print(declaration));
        }

        foreach (var declaration in node.Traits)
        {
          Part($"trait {declaration.Name}", Printer.Print(declaration));
        }

        var impls = node.Impls.Select(Printer.Print).ToList();
        Part("the impls", string.Join("\n", impls));
      }
    }
    finally
    {
      Printer.SkipBodies = false;
    }

    return (parts, bodies);
  }

  // The first part that differs, as "struct Point in main.fors changed".
  private static string? Difference(Dictionary<string, string> running, Dictionary<string, string> newer)
  {
    foreach (var (what, text) in newer)
    {
      if (!running.TryGetValue(what, out var old))
      {
        return $"{what} is new";
      }

      if (old != text)
      {
        return $"{what} changed";
      }
    }

    return running.Keys.FirstOrDefault(what => !newer.ContainsKey(what)) is { } gone ? $"{gone} is gone" : null;
  }
}

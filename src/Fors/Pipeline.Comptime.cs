using System.Runtime.CompilerServices;
using Fors.Bytecode;
using Fors.Checking;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors;

// `comptime E`: worked out while compiling. Once the program is checked,
// it is compiled one more time without its top-level code, each comptime
// expression bound to a hidden global (`comptime·3`), and a top-level
// `comptime f() -> table` kept as a bind so later ones can use `table`.
// That runs on the VM here, with only computing and reading allowed; the
// hidden globals are read back, and the final compile has each value as a
// constant (both backends: ComptimeValues). A runtime error while
// compiling is a compile error; what it prints is a note.
public static partial class Pipeline
{
  private static readonly TimeSpan ComptimeLimit = TimeSpan.FromSeconds(30);

  private const char Marker = '\u0001';

  // A module only declares, so its values stay (its functions may read
  // them); the program's own top-level code is left out.
  private static ProgramNode ComptimeProgram(TypeChecker checker, IReadOnlyDictionary<ComptimeExpression, int> ids,
    bool module)
  {
    var program = checker.Program;
    var statements = new List<Statement>();
    var bound = new HashSet<ComptimeExpression>(ReferenceEqualityComparer.Instance);
    // a marker in the output before each, so what it prints is told apart
    // (`write` being the prelude's, unless the file has its own)
    var marked = !program.Functions.Any(f => f.Name == "write");
    void Mark(int id, Span span)
    {
      if (marked)
      {
        statements.Add(new ExpressionStatement(new CallExpression(new NameExpression("write", span),
          [new StringLiteralExpression($"{Marker}{id}{Marker}", span)], span), span));
      }
    }

    // The main file's functions may read its top-level values, which only
    // have values when the program runs (the checker reports a comptime
    // expression reaching one), so here each is a placeholder the functions
    // can be compiled against.
    if (!module)
    {
      foreach (var (name, mutable, span) in program.Statements.SelectMany(TopLevelNames))
      {
        statements.Add(new BindStatement(new NoneLiteralExpression(span), name, span, mutable, span));
      }
    }

    foreach (var statement in program.Statements)
    {
      if (statement is BindStatement { Value: ComptimeExpression value } bind && ids.TryGetValue(value, out var id))
      {
        Mark(id, value.Span);
        statements.Add(bind);
        statements.Add(new BindStatement(new NameExpression(bind.Name, bind.NameSpan), $"comptime·{id}", value.Span,
          false, value.Span));
        bound.Add(value);
      }
      else if (module)
      {
        statements.Add(statement);
      }
    }

    foreach (var expression in checker.ComptimeExpressions.Where(e => !bound.Contains(e)))
    {
      Mark(ids[expression], expression.Span);
      statements.Add(new BindStatement(expression, $"comptime·{ids[expression]}", expression.Span, false,
        expression.Span));
    }

    return program with { Statements = statements };
  }

  // The names a top-level statement binds, with whether they're mut.
  private static IEnumerable<(string Name, bool Mutable, Span Span)> TopLevelNames(Statement statement)
  {
    switch (statement)
    {
      case BindStatement bind:
        yield return (bind.Name, bind.Mutable, bind.NameSpan);
        break;
      case TupleBindStatement tuple:
        foreach (var name in Names(tuple.Pattern))
        {
          yield return (name.Name, tuple.Mutable, name.Span);
        }

        break;
    }

    static IEnumerable<BindingPattern> Names(Pattern pattern) => pattern switch
    {
      BindingPattern binding => [binding],
      TuplePattern tuple => tuple.Elements.SelectMany(Names),
      _ => [],
    };
  }

  // The paths comptime code read (a file's contents, what a path is, a
  // folder's names) in the compiles on this thread since the last
  // TakeComptimeReads, from a run or from the cache, so `fors run --watch`
  // can build again when one changes.
  [ThreadStatic] private static HashSet<ComptimeRead>? _comptimeReads;

  private static void NoteComptimeReads(IEnumerable<(string Kind, string Key)> facts)
  {
    _comptimeReads ??= [];
    foreach (var (kind, key) in facts)
    {
      if (kind is "file" or "kind" or "dir")
      {
        _comptimeReads.Add(new ComptimeRead(kind == "dir", key));
      }
    }
  }

  // The paths comptime code read since the last call, forgotten after.
  public static IReadOnlyList<ComptimeRead> TakeComptimeReads()
  {
    var reads = _comptimeReads?.OrderBy(r => r.Path, StringComparer.Ordinal).ToList() ?? [];
    _comptimeReads = null;
    return reads;
  }

  private static void RunComptime(IReadOnlyList<ComptimeExpression> expressions, DiagnosticBag bag,
    List<Diagnostic> found, string? cacheFile, Func<Chunk> compile)
  {
    if (cacheFile is not null && !IgnoreComptimeCache && TryLoadComptime(cacheFile, expressions.Count, out var cached, out var cachedPrinted))
    {
      ReportPrinted(expressions, found, cachedPrinted);
      for (var i = 0; i < expressions.Count; i++)
      {
        ComptimeValues.Set(expressions[i], cached[i]);
      }

      return;
    }

    var chunk = compile();
    if (bag.Any())
    {
      return;
    }

    var output = new StringWriter { NewLine = "\n" };
    Diagnostic? failure = null;
    VirtualMachine? vm = null;
    var inputs = new ComptimeInputs();
    var thread = new Thread(() =>
    {
      ComptimeInputs.Current = inputs;
      vm = new VirtualMachine(chunk, output, output, TextReader.Null, []) { CompileTime = true };
      failure = vm.Run();
    }, 256 * 1024 * 1024) { IsBackground = true };
    thread.Start();
    var finished = thread.Join(ComptimeLimit);
    if (finished)
    {
      // what it read, whether or not it worked: a fix to a file it read is a
      // reason to build again
      NoteComptimeReads(inputs.Facts.Keys);
      NoteBuildFacts(inputs.Facts.Select(f => (f.Key.Kind, f.Key.Key, f.Value)), inputs.Unrepeatable);
    }
    else
    {
      NoteBuildFacts([], unrepeatable: true);
    }

    if (!finished)
    {
      bag.Report($"working this out while compiling took longer than {ComptimeLimit.TotalSeconds:0} seconds",
        expressions[0].Span);
      return;
    }

    if (failure is not null)
    {
      bag.Report(failure.Message, failure.Span, hint: failure.Hint, notes: ["while compiling a comptime expression"]);
      return;
    }

    if (vm!.ExitCode is not null)
    {
      return;
    }

    // each comptime expression's output, after its marker
    var pieces = output.ToString().Split(Marker);
    var printed = new Dictionary<int, string> { [0] = pieces[0] };
    for (var i = 1; i + 1 < pieces.Length; i += 2)
    {
      if (int.TryParse(pieces[i], out var id))
      {
        printed[id] = printed.GetValueOrDefault(id, "") + pieces[i + 1];
      }
    }

    foreach (var id in printed.Where(p => p.Value.Length == 0).Select(p => p.Key).ToList())
    {
      printed.Remove(id);
    }

    ReportPrinted(expressions, found, printed);

    // the hidden globals' slots (other keys may repeat: each module has its
    // own copies of the standard functions it uses)
    var slots = chunk.GlobalKeys.Where(k => k.Value.Contains("value:comptime·", StringComparison.Ordinal))
      .ToDictionary(k => k.Value, k => k.Key);
    // the run's functions held in globals, by their keys, to find them in
    // the program again
    var run = new ComptimeRun(chunk.GlobalKeys, new Dictionary<FunctionObject, string>(ReferenceEqualityComparer.Instance));
    foreach (var (slot, key) in chunk.GlobalKeys)
    {
      if (slot < vm.Globals.Length && vm.Globals[slot].IsFunction && !key.Contains("value:", StringComparison.Ordinal))
      {
        run.Keys.TryAdd(vm.Globals[slot].AsFunction, key);
      }
    }

    var values = new List<Value>();
    for (var i = 0; i < expressions.Count; i++)
    {
      var key = slots.Keys.FirstOrDefault(k => k.EndsWith($"value:comptime·{i}#1", StringComparison.Ordinal));
      if (key is not null)
      {
        var value = vm.Globals[slots[key]];
        foreach (var function in FunctionsIn(value))
        {
          ComptimeRun.Of.AddOrUpdate(function, run);
        }

        ComptimeValues.Set(expressions[i], value);
        values.Add(value);
      }
    }

    if (cacheFile is not null && values.Count == expressions.Count)
    {
      SaveComptime(cacheFile, values, inputs, printed);
    }
  }

  private static void ReportPrinted(IReadOnlyList<ComptimeExpression> expressions, List<Diagnostic> found,
    Dictionary<int, string> printed)
  {
    foreach (var (id, text) in printed.Where(p => p.Value.Length > 0 && p.Key < expressions.Count))
    {
      found.Add(new Diagnostic("printed while compiling", expressions[id].Span,
        Notes: [.. text.TrimEnd('\n').Split('\n')], Severity: DiagnosticSeverity.Warning));
    }
  }

  // The functions a value holds (not natives, which are the same objects
  // in every compile).
  internal static IEnumerable<FunctionObject> FunctionsIn(Value value)
  {
    var work = new Stack<Value>([value]);
    while (work.TryPop(out var next))
    {
      if (next.IsFunction)
      {
        yield return next.AsFunction;
        foreach (var captured in next.AsFunction.Captures)
        {
          work.Push(captured);
        }
      }
      else if (next.IsList)
      {
        foreach (var item in next.AsList.ToArray())
        {
          work.Push(item);
        }
      }
      else if (next.IsTuple)
      {
        foreach (var item in next.AsTuple)
        {
          work.Push(item);
        }
      }
      else if (next.IsStruct)
      {
        foreach (var field in next.AsStruct.Fields)
        {
          work.Push(field);
        }
      }
      else if (next.IsVariant)
      {
        foreach (var item in next.AsVariant.Values)
        {
          work.Push(item);
        }
      }
      else if (next.IsMap)
      {
        foreach (var (_, item) in next.AsMap)
        {
          work.Push(item);
        }
      }
    }
  }

  // After the final compile: each function a comptime value holds, from
  // the run, made the program's own: a named function the program's
  // function of the same key, a lambda its code with the run's global slots
  // moved to the program's (as a hot reload moves them), its copied values
  // made the same way.
  private static void RelinkComptimeFunctions(Chunk program, DiagnosticBag bag, Span at)
  {
    var registered = HotProgram.Registered(program);
    var slots = new Dictionary<string, int>();
    foreach (var (slot, key) in program.GlobalKeys)
    {
      slots.TryAdd(key, slot);
    }

    var relinked = new Dictionary<FunctionObject, FunctionObject>(ReferenceEqualityComparer.Instance);
    var seen = new HashSet<Chunk>(ReferenceEqualityComparer.Instance);
    string? missing = null;

    FunctionObject Function(FunctionObject function)
    {
      if (!ComptimeRun.Of.TryGetValue(function, out var run))
      {
        return function;
      }

      if (relinked.TryGetValue(function, out var known))
      {
        return known;
      }

      if (run.Keys.TryGetValue(function, out var key))
      {
        if (registered.TryGetValue(key, out var own))
        {
          return relinked[function] = own;
        }

        missing ??= key;
        return function;
      }

      var chunk = new Chunk();
      var made = new FunctionObject(function.Name, function.Arity, chunk)
      {
        Origin = function.Origin, CaptureNames = function.CaptureNames,
      };
      relinked[function] = made;
      var code = function.Chunk;
      for (var i = 0; i < code.Count; i++)
      {
        var instruction = code.Instructions[i];
        var operand = instruction.Operand;
        if (instruction.Op is OpCode.GetGlobal or OpCode.SetGlobal && run.GlobalKeys.TryGetValue(operand, out var global))
        {
          if (slots.TryGetValue(global, out var slot))
          {
            operand = slot;
          }
          else
          {
            missing ??= global;
          }
        }

        chunk.Add(instruction.Op, code.Spans[i], operand);
      }

      foreach (var constant in code.Constants)
      {
        if (constant.IsFunction)
        {
          ComptimeRun.Of.AddOrUpdate(constant.AsFunction, run);
        }

        chunk.AddConstant(Made(constant));
      }

      var captures = function.Captures.Select(Made).ToArray();
      return relinked[function] = captures.Length == 0 ? made : made.WithCaptures(captures);
    }

    Value Made(Value value)
    {
      if (value.IsFunction)
      {
        return Value.Function(Function(value.AsFunction));
      }

      if (!FunctionsIn(value).Any(f => ComptimeRun.Of.TryGetValue(f, out _)))
      {
        return value;
      }

      if (value.IsList)
      {
        return Value.List([.. value.AsList.ToArray().Select(Made)]);
      }

      if (value.IsTuple)
      {
        return Value.Tuple([.. value.AsTuple.Select(Made)]);
      }

      if (value.IsStruct)
      {
        return Value.Struct(value.AsStruct.Shape, [.. value.AsStruct.Fields.Select(Made)]);
      }

      if (value.IsVariant)
      {
        return Value.Variant(value.AsVariant.Shape, [.. value.AsVariant.Values.Select(Made)]);
      }

      if (value.IsMap)
      {
        var map = value.AsMap;
        foreach (var (key, item) in map)
        {
          map = map.SetItem(key, Made(item));
        }

        return Value.Map(map);
      }

      return value;
    }

    void Walk(Chunk chunk)
    {
      if (!seen.Add(chunk))
      {
        return;
      }

      for (var i = 0; i < chunk.Constants.Count; i++)
      {
        var constant = chunk.Constants[i];
        var made = Made(constant);
        if (!made.Equals(constant) || (constant.IsFunction && !ReferenceEquals(made.AsFunction, constant.AsFunction)))
        {
          chunk.SetConstant(i, made);
        }

        if (made.IsFunction)
        {
          Walk(made.AsFunction.Chunk);
        }
      }
    }

    Walk(program);
    if (missing is not null)
    {
      bag.Report($"a function in a comptime value uses '{missing[(missing.LastIndexOf(':') + 1)..]}', "
                 + "which the program doesn't have", at);
    }
  }
}

// A comptime run's global keys, and the functions it held in globals by
// their keys; each function a comptime value holds points to its run.
internal sealed record ComptimeRun(IReadOnlyDictionary<int, string> GlobalKeys, Dictionary<FunctionObject, string> Keys)
{
  public static readonly ConditionalWeakTable<FunctionObject, ComptimeRun> Of = new();
}

// What each comptime expression was worked out to, for the compilers.
internal static class ComptimeValues
{
  private static readonly ConditionalWeakTable<ComptimeExpression, StrongBox<Value>> Values = new();

  public static void Set(ComptimeExpression expression, Value value) =>
    Values.AddOrUpdate(expression, new StrongBox<Value>(value));

  public static bool TryGet(ComptimeExpression expression, out Value value)
  {
    if (Values.TryGetValue(expression, out var box))
    {
      value = box.Value;
      return true;
    }

    value = default;
    return false;
  }
}

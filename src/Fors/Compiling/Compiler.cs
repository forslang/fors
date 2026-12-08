using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

internal partial class Compiler
{
  // Declared is where the name was given, and What how, for errors that
  // point back at it (`'x' is bound here`); natives have neither.
  internal sealed record Global(
    int Slot,
    bool Mutable,
    bool IsFunction,
    bool IsBuiltin,
    Span? Declared = null,
    string? What = null);

  private sealed record Local(string Name, int Slot, bool Mutable, int Depth, Span? Declared = null,
    string? What = null);

  private sealed record Loop(int Height, List<int> Breaks, List<int> Continues, int? BufferSlot);

  private sealed record Binding(string Name, int Statement, Span Declared);

  private sealed record FunctionUse(string Name, int Slot, int Statement, Span Span);

  private readonly ProgramNode? _program;

  // Where a quick fix adds a `use`: before the file's first `use`, or before
  // its first line of code (with a blank line after); null in an empty file.
  private readonly (Position Position, string After)? _useInsertion;

  private readonly DiagnosticBag _diagnostics;

  private readonly Chunk _chunk;

  private readonly Dictionary<string, Global> _globals;

  private readonly Dictionary<string, Dictionary<string, Global>> _modules;

  private readonly List<Local> _locals = [];

  private readonly Stack<Loop> _loops = [];

  private readonly Dictionary<int, Binding> _bindings = [];

  private readonly List<FunctionUse> _functionUses = [];

  private readonly HashSet<int> _usedGlobals = [];

  private int _globalCount;

  private int _blockDepth;

  private int _stackHeight;

  private int _statementIndex;

  private readonly SourceKind _kind;

  // The standard library's modules by path, such as std.env.
  internal IReadOnlyList<string> StandardModules { get; init; } = [];

  // What each standard module written as a module gives, for hints about
  // one that isn't loaded.
  internal IReadOnlyDictionary<string, IReadOnlyList<string>> StandardModuleNames { get; init; } =
    new Dictionary<string, IReadOnlyList<string>>();

  // Whether this code may use std.system: the standard library's files and
  // the bodies of its functions written in Fors, never a program.
  private readonly bool _mayUseSystem;

  private readonly IReadOnlyList<StandardFunction> _standardFunctions = [];

  // A standard library function's instructions get Span.Hidden, since its
  // spans point into a Std file, not into the program being compiled.
  private readonly bool _hideSpans;

  // A standard module's code gets hidden spans, as the standard functions'
  // does, so its runtime errors point at the program's call into it, not
  // into the installed Std file.
  internal bool HideSpans
  {
    init => _hideSpans = value;
  }

  // Inside a function declared to return none (or nothing), where a
  // `return x` gives none, as the end of the body does.
  private bool _returnsNone;

  // For hot reload's keys (see Chunk.GlobalKeys): the module's path and a
  // dot, empty for the program's own file; and how often each name has
  // been bound at the top level so far.
  internal string HotKeyPrefix { get; init; } = "";

  private readonly Dictionary<string, int> _valueBinds = [];

  // The compiler of the function or top-level code around a lambda, whose
  // locals the lambda can copy, and the names it copied, in capture order.
  private readonly Compiler? _enclosing;

  private readonly List<string> _captures = [];

  // The hidden slots of the values `?>>` stages read, innermost last.
  private readonly Stack<int> _pipedValueSlots = new();

  private Compiler(Dictionary<string, Global> globals, Dictionary<string, Dictionary<string, Global>> modules,
    DiagnosticBag diagnostics, Chunk chunk, Dictionary<string, CompiledStruct> structs, bool hideSpans = false,
    Compiler? enclosing = null, Dictionary<string, (string Path, CompiledModule Module)>? usedModules = null,
    IReadOnlyDictionary<string, CompiledModule>? imports = null, (Position, string)? useInsertion = null,
    bool mayUseSystem = false, string? moduleRoot = null)
  {
    _moduleRoot = moduleRoot ?? enclosing?._moduleRoot;
    _mayUseSystem = mayUseSystem;
    _useInsertion = useInsertion;
    _usedModules = usedModules ?? [];
    _imports = imports ?? new Dictionary<string, CompiledModule>();
    _structs = structs;
    _hideSpans = hideSpans;
    _enclosing = enclosing;
    _diagnostics = diagnostics;
    _chunk = chunk;
    _globals = globals;
    _modules = modules;
  }

  // imports are the modules loaded for this file, by path, compiled before
  // it into the same chunk; this file's own globals start at firstSlot, after
  // theirs. moduleRoot is the folder `use` paths start from, for errors.
  public Compiler(ProgramNode program, DiagnosticBag diagnostics, SourceKind kind = SourceKind.Program,
    IReadOnlyList<StandardFunction>? standardFunctions = null,
    IReadOnlyDictionary<string, CompiledModule>? imports = null, Chunk? chunk = null, int firstSlot = 0,
    string? moduleRoot = null)
  {
    _program = program;
    _useInsertion = UseInsertionOf(program);
    _kind = kind;
    _mayUseSystem = kind == SourceKind.StandardLibrary;
    _standardFunctions = standardFunctions ?? [];
    _imports = imports ?? new Dictionary<string, CompiledModule>();
    _firstSlot = firstSlot;
    _moduleRoot = moduleRoot;
    _diagnostics = diagnostics;
    _chunk = chunk ?? new Chunk();
    _globals = new Dictionary<string, Global>();
    _modules = new Dictionary<string, Dictionary<string, Global>>();
    _structs = program.Structs
      .Where(s => s.Name != "")
      .DistinctBy(s => s.Name)
      .ToDictionary(s => s.Name,
        s => new CompiledStruct(new StructShape(s.Name, [.. s.Fields.Select(f => f.Name).Distinct()]), s));
    // the structs code made while compiling names by a hidden name
    foreach (var (name, target) in Checking.HiddenTypeNames.All())
    {
      if (target is Checking.StructDefinition definition)
      {
        var declaration = Checking.HiddenTypeNames.DeclarationOf(definition);
        _structs.TryAdd(name, new CompiledStruct(
          new StructShape(declaration.Name, [.. declaration.Fields.Select(f => f.Name).Distinct()]), declaration));
      }
    }
  }

  // A struct's shape for the runtime, its declaration, and its defaults
  // as values, worked out by the file declaring it (Compiler.Defaults).
  internal sealed record CompiledStruct(StructShape Shape, StructDeclaration Declaration)
  {
    public Dictionary<string, Value> Constants { get; } = [];
    public bool Filled { get; set; }
  }

  // What a module gives the files that use it: its pub functions' and
  // values' globals, its pub structs, and where its other names are
  // declared, so using one can say it is private.
  internal sealed record CompiledModule(
    Dictionary<string, Global> Members,
    IReadOnlyDictionary<string, CompiledStruct> Structs,
    IReadOnlyDictionary<string, Span> Private)
  {
    // Its pub enums' cases, by the enum's name.
    public IReadOnlyDictionary<string, IReadOnlyList<CompiledCase>> Enums { get; init; } =
      new Dictionary<string, IReadOnlyList<CompiledCase>>();

    // Where `pub ` goes to make each private name pub: before `fn`,
    // `struct`, `enum` or `type`, or before a bound value's name.
    public IReadOnlyDictionary<string, Position> PubAt { get; init; } = new Dictionary<string, Position>();

    // Its pub type aliases' names: nothing of them is left when compiling,
    // but a `use` may name them.
    public IReadOnlySet<string> TypeAliases { get; init; } = new HashSet<string>();

    // Its pub traits' functions' names, by the trait's name.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Traits { get; init; } =
      new Dictionary<string, IReadOnlyList<string>>();

    // The global of every impl function it compiled, which a call in another
    // file may be resolved to.
    public IReadOnlyDictionary<FunctionDeclaration, Global> ImplSlots { get; init; } =
      new Dictionary<FunctionDeclaration, Global>();
  }

  private readonly IReadOnlyDictionary<string, CompiledModule> _imports = new Dictionary<string, CompiledModule>();

  private readonly int _firstSlot;

  private readonly string? _moduleRoot;

  // Each name a `use` gave a whole module of the program's own, with its path.
  private readonly Dictionary<string, (string Path, CompiledModule Module)> _usedModules = [];

  // The global slots used so far, where the next file's start.
  public int GlobalCount => _globalCount;

  // The program's structs by name; the type checker has checked their use.
  private readonly Dictionary<string, CompiledStruct> _structs;

  public Chunk Compile()
  {
    if (_program is null)
    {
      throw new UnreachableException("Compile is only for the top-level compiler");
    }

    // Natives are always the first slots, in list order; a module compiled
    // before this file has taken the slots up to firstSlot.
    for (var slot = 0; slot < Builtins.Functions.Count; slot++)
    {
      var nativeFunc = Builtins.Functions[slot];
      if (nativeFunc.Module is { } module)
      {
        ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(_modules, module, out _);
        inner ??= new Dictionary<string, Global>();
        inner[nativeFunc.Name] = new Global(slot, false, true, true);
      }
      else
      {
        _globals[nativeFunc.Name] = new Global(slot, false, true, true);
      }
    }

    // Every standard module exists, also one made only of functions written in
    // Fors (std.env), whose functions are compiled in only when the program
    // names them, so `use std.env` alone is no unknown module.
    foreach (var module in StandardModules)
    {
      ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(_modules, module, out _);
      inner ??= new Dictionary<string, Global>();
    }

    // A standard module written as a module (std.time) was compiled before
    // the program, like one of its own; its members, structs and cases are
    // found by their full path too, without a `use`.
    foreach (var (path, module) in _imports.Where(i => i.Key.StartsWith(Modules.Root + ".", StringComparison.Ordinal)))
    {
      ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(_modules, path, out _);
      inner ??= new Dictionary<string, Global>();
      foreach (var (name, global) in module.Members)
      {
        inner[name] = global;
      }

      foreach (var (name, compiled) in module.Structs)
      {
        _structs.TryAdd($"{path}.{name}", compiled);
      }

      foreach (var compiled in module.Enums.Values.SelectMany(cases => cases))
      {
        _cases.TryAdd($"{path}.{compiled.Shape.Name}", compiled);
      }
    }

    _globalCount = Math.Max(Builtins.Functions.Count, _firstSlot);
    _typeAliasNames.UnionWith(_program.TypeAliases.Where(a => a.Name != "").Select(a => a.Name));
    RegisterEnums(_program.Enums);
    RegisterEnums(PreludeEnums);

    // The standard library's own functions are compiled into the program like
    // its own, but under their module only, and their bodies see only the
    // prelude and their module, so nothing the program defines changes them.
    var preludeScope = new Dictionary<string, Global>(_globals);
    var standardFuncs = new List<(FunctionObject Function, StandardFunction Source)>();
    foreach (var standard in _standardFunctions)
    {
      var declaration = standard.Declaration;
      var fnObj = new FunctionObject(declaration.Name, declaration.Parameters.Count + DictionaryCount(declaration),
        new Chunk()) { Origin = declaration };
      var slot = _globalCount;
      _globalCount++;
      _chunk.GlobalKeys[slot] = $"std:{standard.Module}.{declaration.Name}";
      EmitConstant(Value.Function(fnObj), Span.Hidden);
      Emit(OpCode.SetGlobal, Span.Hidden, slot);
      var global = new Global(slot, false, true, true);
      if (standard.Module is { } module)
      {
        ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(_modules, module, out _);
        inner ??= new Dictionary<string, Global>();
        inner[declaration.Name] = global;
      }
      else
      {
        _globals[declaration.Name] = global;
        preludeScope[declaration.Name] = global;
      }

      standardFuncs.Add((fnObj, standard));
    }

    CompileUses(_program.Uses);
    WorkOutDefaults();

    var globalFuncs = new List<FunctionObject>();
    var globalFuncDeclarations = new List<FunctionDeclaration>();
    foreach (var func in _program.Functions)
    {
      if ((_globals.TryGetValue(func.Name, out var f) && !f.IsBuiltin) || _structs.ContainsKey(func.Name)
          || _cases.ContainsKey(func.Name))
      {
        _diagnostics.Report($"'{func.Name}' is already defined", func.NameSpan,
          related: _structs.TryGetValue(func.Name, out var clash)
            ? [new DiagnosticLabel(clash.Declaration.NameSpan, "first defined here")]
            : CaseDefined(func.Name) ?? FirstDefined(func.Name, f!));
      }
      else
      {
        var chunk = new Chunk();
        var fnObj = new FunctionObject(func.Name, func.Parameters.Count + DictionaryCount(func), chunk)
        {
          Origin = func,
        };
        var slot = _globalCount;
        _globalCount++;
        _chunk.GlobalKeys[slot] = $"{HotKeyPrefix}fn:{func.Name}";
        _globals[func.Name] = new Global(slot, false, true, false, func.NameSpan, "declared");
        EmitConstant(Value.Function(fnObj), func.Span);
        Emit(OpCode.SetGlobal, func.Span, slot);
        globalFuncs.Add(fnObj);
        globalFuncDeclarations.Add(func);
      }
    }

    // A standard library file declares natives for the editor and the type
    // checker; the runtime registers them itself, so nothing is compiled.
    if (_kind != SourceKind.StandardLibrary)
    {
      foreach (var nativeFunction in _program.NativeFunctions)
      {
        _diagnostics.Report("native functions can only be declared in the standard library", nativeFunction.Span);
      }
    }

    RegisterImpls();

    _chunk.StatementsStart = _chunk.Count;
    for (var i = 0; i < _program.Statements.Count; i++)
    {
      _statementIndex = i;
      var statement = _program.Statements[i];
      CompileStatement(statement);
      if (_stackHeight != 0)
      {
        throw new UnreachableException(
          $"stack height is {_stackHeight} after the statement on line {statement.Span.Start.Line}");
      }
    }

    var bodyUses = new Dictionary<int, HashSet<int>>();
    var moduleScopes = new Dictionary<string, Dictionary<string, Global>>();
    var standardModules = StandardModuleScope();
    foreach (var (fnObj, standard) in standardFuncs)
    {
      var scope = preludeScope;
      if (standard.Module is { } module)
      {
        if (!moduleScopes.TryGetValue(module, out scope))
        {
          scope = new Dictionary<string, Global>(preludeScope);
          foreach (var (name, member) in _modules[module])
          {
            scope[name] = member;
          }

          moduleScopes[module] = scope;
        }
      }

      var compiler = new Compiler(scope, standardModules, _diagnostics, fnObj.Chunk, [], hideSpans: true, mayUseSystem: true)
      {
        _cases = PreludeCases(), _caseFunctions = _caseFunctions, _standardImplFunctions = _standardImplFunctions,
        TraitTargets = StandardResolutions?.Value.TraitTargets ?? new Dictionary<Expression, TraitTarget>(),
        TraitDictionaries = StandardResolutions?.Value.TraitDictionaries
                            ?? new Dictionary<CallExpression, IReadOnlyList<DictionarySource>>(),
        ResultOperators = StandardResolutions?.Value.ResultOperators ?? new Dictionary<Expression, bool>(),
        RangeLists = StandardResolutions?.Value.RangeLists ?? new HashSet<Expression>(),
      };
      compiler.CompileFunction(standard.Declaration);
      bodyUses[scope[standard.Declaration.Name].Slot] = compiler._usedGlobals;
    }

    for (var i = 0; i < globalFuncs.Count; i++)
    {
      var func = globalFuncs[i];
      var funcDecl = globalFuncDeclarations[i];
      var compiler = FunctionCompiler(func.Chunk);
      compiler.CompileFunction(funcDecl);
      bodyUses[_globals[funcDecl.Name].Slot] = compiler._usedGlobals;
    }

    CompileImplBodies(bodyUses);
    CompileTests(bodyUses);

    foreach (var use in _functionUses)
    {
      var visited = new HashSet<int>();
      var reached = new HashSet<int>();
      Reach(use.Slot, visited, reached);
      foreach (var globalSlot in reached)
      {
        if (_bindings.TryGetValue(globalSlot, out var binding) && binding.Statement >= use.Statement)
        {
          _diagnostics.Report($"'{use.Name}' uses '{binding.Name}' before it is bound", use.Span,
            related: [new DiagnosticLabel(binding.Declared, $"'{binding.Name}' is bound here")]);
        }
      }
    }

    // for the debugger: this file's top-level variables by name (not its
    // functions, nor the standard library's)
    if (_chunk.Debug is { } debug && _kind != SourceKind.StandardLibrary)
    {
      debug.Globals.AddRange(_globals.Where(g => g.Value is { IsFunction: false, IsBuiltin: false }
                                                 && g.Value.Slot >= _firstSlot)
        .Select(g => (g.Key, g.Value.Slot)));
    }

    _chunk.GlobalCount = _globalCount;
    return _chunk;

    void Reach(int functionsSlot, HashSet<int> visited, HashSet<int> reached)
    {
      if (!visited.Add(functionsSlot))
      {
        return;
      }

      if (!bodyUses.TryGetValue(functionsSlot, out var uses))
      {
        return;
      }

      foreach (var slot in uses)
      {
        if (!bodyUses.ContainsKey(slot))
        {
          reached.Add(slot);
          continue;
        }

        Reach(slot, visited, reached);
      }
    }
  }

  // Each test becomes a function taking nothing, kept on the chunk for
  // `fors test`. Tests run without the top-level code, so one that reaches
  // a variable it binds, itself or through the functions it calls, is an
  // error: that variable would never have been set.
  private void CompileTests(Dictionary<int, HashSet<int>> bodyUses)
  {
    var tests = new List<CompiledTest>();
    foreach (var test in _program!.Tests)
    {
      var function = new FunctionObject(test.Name, 0, new Chunk());
      var compiler = FunctionCompiler(function.Chunk);
      compiler.CompileFunction(new FunctionDeclaration(test.Name, test.NameSpan, [], [], null, test.Body, test.Span));
      tests.Add(new CompiledTest(test.Name, function, test.NameSpan));

      var visited = new HashSet<int>();
      var reached = new HashSet<int>();
      var pending = new Stack<int>(compiler._usedGlobals);
      while (pending.TryPop(out var slot))
      {
        if (!visited.Add(slot))
        {
          continue;
        }

        if (bodyUses.TryGetValue(slot, out var uses))
        {
          foreach (var used in uses)
          {
            pending.Push(used);
          }
        }
        else
        {
          reached.Add(slot);
        }
      }

      foreach (var slot in reached.Order())
      {
        if (_bindings.TryGetValue(slot, out var binding))
        {
          _diagnostics.Report($"this test uses '{binding.Name}', which the top-level code binds", test.NameSpan,
            related: [new DiagnosticLabel(binding.Declared, $"'{binding.Name}' is bound here")],
            notes:
            [
              "tests run without the file's top-level code; bind it inside the test, or have a function give it",
            ]);
        }
      }
    }

    _chunk.Tests = tests;
  }

  // Binds the value on top of the stack to a name: a local in a block (the
  // value stays as its slot), a global at the top level (the value popped).
  // what says how it was bound, for a "not mutable" error.
  private void BindFromStack(string name, Span nameSpan, Span span, bool mutable, string what = "bound")
  {
    if (_blockDepth > 0)
    {
      ReportIfModule(name, span);
      _locals.Add(new Local(name, _stackHeight - 1, mutable, _blockDepth, nameSpan, what));
      return;
    }

    if (name == Modules.Root)
    {
      ReportIfModule(name, span);
      Emit(OpCode.Pop, span);
      return;
    }

    if ((_globals.TryGetValue(name, out var existing) && existing is { IsFunction: true, IsBuiltin: false }) ||
        _modules.ContainsKey(name) || _cases.ContainsKey(name))
    {
      _diagnostics.Report($"'{name}' is already defined", span,
        related: CaseDefined(name) ?? (existing is null ? null : FirstDefined(name, existing)));
      Emit(OpCode.Pop, span);
      return;
    }

    var slot = _globalCount;
    _bindings[slot] = new Binding(name, _statementIndex, nameSpan);
    _globalCount++;
    _valueBinds[name] = _valueBinds.GetValueOrDefault(name) + 1;
    _chunk.GlobalKeys[slot] = $"{HotKeyPrefix}value:{name}#{_valueBinds[name]}";
    _globals[name] = new Global(slot, mutable, false, false, nameSpan, what);
    Emit(OpCode.SetGlobal, span, slot);
  }

  // Assigns the value on top of the stack (popping it) to a mut variable.
  private void AssignFromStack(string name, Span span)
  {
    if (_locals.All(l => l.Name != name) && _enclosing?.FindLocal(name) is not null)
    {
      _diagnostics.Report($"{_innerName} can't change '{name}', which belongs outside it", span);
      Emit(OpCode.Pop, span);
      return;
    }

    if (_locals.LastOrDefault(l => l.Name == name) is { } local)
    {
      if (!local.Mutable)
      {
        ReportNotMutable(name, span, local.Declared, local.What);
        Emit(OpCode.Pop, span);
      }
      else
      {
        Emit(OpCode.SetLocal, span, local.Slot);
      }

      return;
    }

    if (!_globals.TryGetValue(name, out var global))
    {
      _diagnostics.Report($"'{name}' is not defined", span);
      Emit(OpCode.Pop, span);
    }
    else if (!global.Mutable)
    {
      ReportNotMutable(name, span, global.Declared, global.What);
      Emit(OpCode.Pop, span);
    }
    else
    {
      if (_program is null)
      {
        _usedGlobals.Add(global.Slot);
      }

      Emit(OpCode.SetGlobal, span, global.Slot);
    }
  }

  // `pair -> (a, b)`: the tuple is kept while each name is bound to its
  // item; in a block it stays as a hidden local under them (dropped with
  // the block), at the top level it is popped once every global is set.
  private void CompileTupleBind(TupleBindStatement s)
  {
    CompileExpression(s.Value);
    var subject = _stackHeight - 1;
    var bindings = new List<(string Name, Span Span, Step[]? Path)>();
    CollectBindings(s.Pattern, [], bindings);
    if (_blockDepth > 0)
    {
      _locals.Add(new Local("", subject, false, _blockDepth, s.Pattern.Span, "bound"));
    }

    foreach (var (name, span, path) in bindings)
    {
      EmitAccess(subject, path!, span);
      BindFromStack(name, span, span, s.Mutable, "taken from a tuple");
    }

    if (_blockDepth == 0)
    {
      Emit(OpCode.Pop, s.Span);
    }
  }

  // `(b, a + b) => (a, b)`: the whole tuple first, then each item into its
  // variable, so every item is computed from the values before.
  private void CompileTupleAssign(TupleAssignStatement s)
  {
    CompileExpression(s.Value);
    var subject = _stackHeight - 1;
    var targets = new List<(string Name, Span Span, Step[]? Path)>();
    CollectBindings(s.Targets, [], targets);
    foreach (var (name, span, path) in targets)
    {
      EmitAccess(subject, path!, span);
      AssignFromStack(name, span);
    }

    Emit(OpCode.Pop, s.Span);
  }

  // A for's item or a then's value, at subject, taken apart into locals:
  // the value itself stays as a hidden local under them. Gives how many
  // locals it added, the hidden one included.
  private int DestructureIntoLocals(TuplePattern pattern, int subject, string what)
  {
    _locals.Add(new Local("", subject, false, _blockDepth, pattern.Span, "bound"));
    var bindings = new List<(string Name, Span Span, Step[]? Path)>();
    CollectBindings(pattern, [], bindings);
    foreach (var (name, span, path) in bindings)
    {
      EmitAccess(subject, path!, span);
      ReportIfModule(name, span);
      _locals.Add(new Local(name, _stackHeight - 1, false, _blockDepth, span, what));
    }

    return bindings.Count + 1;
  }

  private void CompileStatement(Statement statement)
  {
    StatementStart(statement.Span);
    switch (statement)
    {
      case ExpressionStatement s:
        CompileExpression(s.Expression);
        Emit(OpCode.Pop, s.Span);
        break;
      case BindStatement s:
        CompileExpression(s.Value);
        BindFromStack(s.Name, s.NameSpan, s.Span, s.Mutable);
        break;
      case TupleBindStatement s:
        CompileTupleBind(s);
        break;
      case TupleAssignStatement s:
        CompileTupleAssign(s);
        break;
      // `v => p.pos.x` is `p with(pos: p.pos with(x: v)) => p`: the variable
      // gets a copy with the field changed. v runs first, as in any `=>`, and
      // is kept in a hidden slot: it may change p itself (a function
      // assigning another field), which the copy must start from.
      case AssignStatement { Fields: { } fields } s:
      {
        CompileExpression(s.Value);
        _pipedValueSlots.Push(_stackHeight - 1);

        Expression Rebuilt(Expression current, int depth)
        {
          if (depth == fields.Count)
          {
            return new PipedValueExpression(s.Value.Span);
          }

          var (name, span) = fields[depth];
          var inner = new FieldExpression(current, name, Span.Join(current.Span, span));
          return new WithExpression(current,
            [new NamedArgumentExpression(name, span, Rebuilt(inner, depth + 1), span)], s.Span);
        }

        CompileStatement(new AssignStatement(Rebuilt(new NameExpression(s.Name, s.NameSpan), 0), s.Name, s.NameSpan,
          s.Span));
        _pipedValueSlots.Pop();
        Emit(OpCode.Pop, s.Span);
        break;
      }
      case AssignStatement s:
        CompileExpression(s.Value);
        AssignFromStack(s.Name, s.Span);
        break;
      case LocalFunctionStatement s:
        // one of a group, made with the first of it
        if (!_madeInGroup.Remove(s.Function))
        {
          CompileLocalFunction(s.Function);
        }

        break;
      case WhileStatement s:
        CompileWhile(s);
        break;
      case BreakStatement s:
      {
        if (!_loops.TryPeek(out var loop))
        {
          if (s.Value is not null)
          {
            CompileExpression(s.Value);
            Emit(OpCode.Pop, s.Span);
          }

          _diagnostics.Report("'break' must be inside a loop", s.Span);
        }
        else if (s.Value is not null)
        {
          if (loop.BufferSlot is { } b)
          {
            CompileExpression(s.Value);
            Emit(OpCode.Append, s.Span, b);
            JumpOutOf(loop, loop.Breaks, s.Span);
          }
          else
          {
            CompileExpression(s.Value);
            _diagnostics.Report("a while has no value to break with", s.Span);
            Emit(OpCode.Pop, s.Span);
          }
        }
        else
        {
          JumpOutOf(loop, loop.Breaks, s.Span);
        }

        break;
      }
      case ReturnStatement s:
        CompileReturn(s);
        break;
      case ContinueStatement s:
      {
        if (!_loops.TryPeek(out var loop))
        {
          _diagnostics.Report("'continue' must be inside a loop", s.Span);
        }
        else
        {
          JumpOutOf(loop, loop.Continues, s.Span);
        }

        break;
      }
      default:
        _diagnostics.Report($"'{statement.GetType().Name[..^"Statement".Length]}' isn't supported yet",
          statement.Span);
        break;
    }
  }

  private void CompileExpression(Expression expression)
  {
    CompileUnconverted(expression);
    if (RangeLists.Contains(expression))
    {
      Emit(OpCode.RangeToList, expression.Span);
    }
  }

  private void CompileUnconverted(Expression expression)
  {
    System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
    switch (expression)
    {
      case IntLiteralExpression e:
        EmitConstant(Value.Int(e.Value), e.Span);
        break;
      case FloatLiteralExpression e:
        EmitConstant(Value.Float(e.Value), e.Span);
        break;
      case StringLiteralExpression e:
        EmitConstant(Value.String(e.Value), e.Span);
        break;
      case InterpolatedStringExpression e:
        // Its own instruction rather than calls to `string` and `++`, so a
        // program's own `string` can't change what it shows.
        ReportIfTooLong(e.Parts.Count, "an interpolated string holds", "parts", e.Span);
        foreach (var part in e.Parts)
        {
          if (part is NameExpression name)
          {
            _interpolatedNames.Add(name.Span);
          }

          CompileExpression(part);
        }

        Emit(OpCode.Interpolate, e.Span, e.Parts.Count);
        break;
      case BoolLiteralExpression e:
        EmitConstant(Value.Bool(e.Value), e.Span);
        break;
      case NoneLiteralExpression e:
        EmitConstant(Value.None, e.Span);
        break;
      case ParenthesizedExpression e:
        // ReSharper disable once TailRecursiveCall
        CompileExpression(e.Inner);
        break;
      case UnaryExpression e:
        CompileExpression(e.Operand);
        Emit(ToOpCode(e.Operator), e.Span);
        break;
      case BinaryExpression e:
        if (e.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
          CompileAndOr(e);
        }
        else if (e.Operator is BinaryOperator.Fallback && ResultOperators.ContainsKey(e))
        {
          CompileResultFallback(e);
        }
        else if (e.Operator is BinaryOperator.Fallback)
        {
          // The left value stays when it isn't none (the jump keeps it);
          // otherwise it is dropped and the right side runs instead.
          var traced = IsTraced(e);
          CompileExpression(e.Left);
          if (traced)
          {
            TraceHead(e.Left);
          }

          var toEnd = Emit(OpCode.JumpIfNotNone, e.Span);
          CompileExpression(e.Right);
          _chunk.Patch(toEnd, _chunk.Count);
          if (traced)
          {
            TraceStage("??", e.Right);
          }
        }
        else
        {
          CompileExpression(e.Left);
          CompileExpression(e.Right);
          Emit(ToOpCode(e.Operator), e.Span);
        }

        break;
      case BlockExpression e:
        CompileBlock(e);
        break;
      case IfExpression e:
        CompileIf(e);
        break;
      case ListLiteralExpression e:
        // MakeList takes its items from the VM's stack, which holds 65,536
        // values, so a longer list (pasted data) is made in pieces joined
        // with `++`, which adds to the fresh list in place.
        for (var start = 0; start < e.Elements.Count || start == 0; start += ListPiece)
        {
          var count = Math.Min(ListPiece, e.Elements.Count - start);
          for (var i = start; i < start + count; i++)
          {
            CompileExpression(e.Elements[i]);
          }

          Emit(OpCode.MakeList, e.Span, count);
          if (start > 0)
          {
            Emit(OpCode.Concat, e.Span);
          }
        }

        break;
      case TupleExpression e:
        ReportIfTooLong(e.Elements.Count, "a tuple holds", "items", e.Span);
        foreach (var item in e.Elements)
        {
          CompileExpression(item);
        }

        Emit(OpCode.MakeTuple, e.Span, e.Elements.Count);
        break;
      case FanOutExpression e:
      {
        // The value is a hidden local each stage reads, as for `_`; the
        // fan-out is traced as one stage.
        var traced = IsTraced(e);
        CompileExpression(e.Value);
        if (traced)
        {
          TraceHead(e.Value);
          foreach (var stage in e.Stages)
          {
            _untracedStages.Add(stage);
          }
        }

        _pipedValueSlots.Push(_stackHeight - 1);
        foreach (var stage in e.Stages)
        {
          CompileExpression(stage);
        }

        _pipedValueSlots.Pop();
        Emit(OpCode.MakeTuple, e.Span, e.Stages.Count);
        Emit(OpCode.PopUnder, e.Span, 1);
        if (traced)
        {
          TraceStage(">>", e);
        }

        break;
      }
      case RangeExpression e:
      {
        CompileExpression(e.Start);
        CompileExpression(e.End);
        Emit(OpCode.MakeRange, e.Span, e.Inclusive ? 1 : 0);
        break;
      }
      // Where a range is expected (`slice(2..)`), `a..` is a range whose end
      // is the largest int, which reads as no end at all.
      case EndlessRangeExpression e when OpenRanges.Contains(e):
      {
        CompileExpression(e.Start);
        EmitConstant(Value.Int(long.MaxValue), e.Span);
        Emit(OpCode.MakeRange, e.Span, 0);
        break;
      }
      // `1..` is std.seqs.count_from(1), which the loader loads for it.
      case EndlessRangeExpression e:
      {
        var seqs = new FieldExpression(new NameExpression(Modules.Root, e.Span), "seqs", e.Span);
        CompileExpression(new CallExpression(new FieldExpression(seqs, "count_from", e.Span), [e.Start], e.Span));
        break;
      }
      case MapLiteralExpression e:
      {
        ReportIfTooLong(e.Entries.Count * 2, "a map literal holds", "entries", e.Span, perItem: 2);
        var keys = new Dictionary<Value, Span>();
        foreach (var mapEntry in e.Entries)
        {
          if (TryGetLiteral(mapEntry.Key, out var key) && !keys.TryAdd(key, mapEntry.Key.Span))
          {
            _diagnostics.Report($"duplicate key {Value.QuotedIfString(key)} in map literal", mapEntry.Key.Span,
              related: [new DiagnosticLabel(keys[key], "first used here")]);
          }

          CompileExpression(mapEntry.Key);
          CompileExpression(mapEntry.Value);
        }

        Emit(OpCode.MakeMap, e.Span, e.Entries.Count);
        break;
      }
      case CallExpression e when Checking.SpreadRewrites.TryGet(e, out var rewritten):
        CompileExpression(rewritten);
        break;
      case CallExpression e when CaseCreatedBy(e) is { } created:
        CompileCaseCreation(e, created);
        break;
      case MatchExpression e:
        CompileMatch(e);
        break;
      case CallExpression e when StructCreatedBy(e) is { } created:
        CompileStructCreation(e, created);
        break;
      case WithExpression e:
        CompileWith(e);
        break;
      case NamedArgumentExpression e:
        // Outside a struct's creation; the type checker reports it.
        CompileExpression(e.Value);
        break;
      case CallExpression e:
      {
        var traced = e.IsPiped && IsTraced(e);
        CompileExpression(e.Callee);
        for (var i = 0; i < e.Arguments.Count; i++)
        {
          CompileExpression(e.Arguments[i]);
          if (i == 0 && traced)
          {
            TraceHead(e.Arguments[0]);
          }
        }

        var dictionaries = EmitDictionaries(e);
        Emit(IsTailCall(e, traced) ? OpCode.TailCall : OpCode.Call, e.Span, e.Arguments.Count + dictionaries);
        if (traced)
        {
          TraceStage(">>", e);
        }

        break;
      }
      case NameExpression e:
      {
        if (TraitTargets.TryGetValue(e, out var target))
        {
          EmitTraitTarget(target, e.Span);
          break;
        }

        if (_locals.LastOrDefault(l => l.Name == e.Name) is { } local)
        {
          Emit(OpCode.GetLocal, e.Span, local.Slot);
          break;
        }

        // a local function calling itself
        if (e.Name == _selfName)
        {
          Emit(OpCode.GetLocal, e.Span, 0);
          break;
        }

        if (_enclosing?.FindLocal(e.Name) is { } outer)
        {
          if (outer.Mutable)
          {
            _diagnostics.Report($"{_innerName} can't use the mutable '{e.Name}'", e.Span,
              related: outer.Declared is null ? null : [new DiagnosticLabel(outer.Declared, $"'{e.Name}' is bound here")],
              notes: [$"{_innerName} copies the values it uses when it is created, so it wouldn't see '{e.Name}' change"]);
            EmitConstant(Value.None, e.Span);
            break;
          }

          var index = _captures.IndexOf(e.Name);
          if (index < 0)
          {
            index = _captures.Count;
            _captures.Add(e.Name);
          }

          Emit(OpCode.GetCapture, e.Span, index);
          break;
        }

        // A built-in (the prelude's `Set`) gives way to the program's own
        // case, struct or enum of that name.
        if (!_globals.TryGetValue(e.Name, out var global)
            || (global.IsBuiltin
                && (_cases.ContainsKey(e.Name) || _structs.ContainsKey(e.Name) || _enums.ContainsKey(e.Name))))
        {
          if (_modules.ContainsKey(e.Name) || e.Name == Modules.Root)
          {
            _diagnostics.Report($"'{e.Name}' is a module, not a value", e.Span);
          }
          else if (_cases.TryGetValue(e.Name, out var compiled))
          {
            CompileCaseName(compiled, e.Name, e.Span);
            break;
          }
          else if (_enums.ContainsKey(e.Name))
          {
            _diagnostics.Report($"'{e.Name}' is an enum, not a value", e.Span, hint: "use one of its cases");
          }
          else if (_structs.ContainsKey(e.Name))
          {
            _diagnostics.Report($"'{e.Name}' is a struct, not a value", e.Span,
              hint: $"create one with {e.Name}(field: value)");
          }
          else if (_typeAliasNames.Contains(e.Name))
          {
            _diagnostics.Report($"'{e.Name}' is a type, not a value", e.Span,
              hint: "a type alias names a type, for annotations");
          }
          else if (_traitFunctionNames.Contains(e.Name))
          {
            // a trait's function the type checker couldn't resolve, and said so
          }
          else
          {
            ReportNotDefined(e.Name, e.Span);
          }

          EmitConstant(Value.None, e.Span);
        }
        else
        {
          EmitGlobal(e.Name, global, e.Span);
        }

        break;
      }
      case ForExpression e:
        CompileFor(e);
        break;
      case ThenExpression e:
        CompileThen(e);
        break;
      case FieldExpression e:
        CompileField(e);
        break;
      case LambdaExpression e:
        CompileLambda(e);
        break;
      case OptionalPipeExpression e when ResultOperators.TryGetValue(e, out var wrap):
        CompileResultPipe(e, wrap);
        break;
      case OptionalPipeExpression e:
      {
        // The value is a hidden local the stage reads; a none skips the stage
        // and is the result.
        var traced = IsTraced(e);
        CompileExpression(e.Value);
        if (traced)
        {
          TraceHead(e.Value);
          _untracedStages.Add(e.Stage);
        }

        var slot = _stackHeight - 1;
        var toEnd = Emit(OpCode.JumpIfNone, e.Span);
        _pipedValueSlots.Push(slot);
        CompileExpression(e.Stage);
        _pipedValueSlots.Pop();
        Emit(OpCode.PopUnder, e.Span, 1);
        _chunk.Patch(toEnd, _chunk.Count);
        if (traced)
        {
          TraceStage("?>>", e.Stage);
        }

        break;
      }
      case PipedValueExpression e:
        Emit(OpCode.GetLocal, e.Span, _pipedValueSlots.Peek());
        break;
      case PlaceholderPipeExpression e:
      {
        // The value is a hidden local each `_` in the stage reads.
        var traced = IsTraced(e);
        CompileExpression(e.Value);
        if (traced)
        {
          TraceHead(e.Value);
        }

        // The call inside is traced as this stage (or as the `?>>` or
        // fan-out around it), never by itself, which would also trace its
        // first argument as a chain's start.
        if (TraceSource is not null)
        {
          _untracedStages.Add(e.Stage);
        }

        _pipedValueSlots.Push(_stackHeight - 1);
        CompileExpression(e.Stage);
        _pipedValueSlots.Pop();
        Emit(OpCode.PopUnder, e.Span, 1);
        if (traced)
        {
          TraceStage(">>", e.Stage);
        }

        break;
      }
      case TryExpression e:
        CompileTry(e);
        break;
      case JumpExpression e:
        // The jump leaves the height as it was before it; an expression
        // leaves one value, which this dead code only pretends to.
        CompileStatement(e.Jump);
        _stackHeight++;
        break;

      // a spread outside a creation, or a spread's field of the wrong type:
      // the checker has said so, and nothing runs
      // worked out while compiling: its value, or (in the run that works it
      // out) the expression as written
      case ComptimeExpression e when ComptimeValues.TryGet(e, out var known):
        EmitConstant(known, e.Span);
        break;
      case ComptimeExpression e:
        CompileExpression(e.Inner);
        break;
      case SpreadExpression or ErrorExpression:
        EmitConstant(Value.None, expression.Span);
        break;

      default:
        _diagnostics.Report($"'{expression.GetType().Name[..^"Expression".Length]}' isn't supported yet",
          expression.Span);
        EmitConstant(Value.None, expression.Span);
        break;
    }
  }

  // Return drops the whole frame (the function, its parameters, its locals
  // and the hidden slots of any loop it is in), so nothing is popped first.
  // The code after it is dead, so the height goes back to its value before.
  private void CompileReturn(ReturnStatement s)
  {
    var height = _stackHeight;
    if (s.Value is not null)
    {
      MarkTailCalls(s.Value);
      CompileExpression(s.Value);
    }
    else
    {
      EmitConstant(Value.None, s.Span);
    }

    if (_program is not null)
    {
      _diagnostics.Report("'return' must be inside a function", s.Span);
      Emit(OpCode.Pop, s.Span);
      return;
    }

    if (_returnsNone && s.Value is not null)
    {
      Emit(OpCode.Pop, s.Span);
      EmitConstant(Value.None, s.Span);
    }

    Emit(OpCode.Return, s.Span);
    _stackHeight = height;
  }

  // A compiler for the body of one of the file's functions.
  private Compiler FunctionCompiler(Chunk chunk) =>
    new(_globals, _modules, _diagnostics, chunk, _structs, _hideSpans, usedModules: _usedModules, imports: _imports,
      moduleRoot: _moduleRoot,
      useInsertion: _useInsertion, mayUseSystem: _mayUseSystem)
    {
      TraceSource = TraceSource, _cases = _cases, _caseFunctions = _caseFunctions, ResultOperators = ResultOperators,
      TraitTargets = TraitTargets, TraitDictionaries = TraitDictionaries, _implSlots = _implSlots,
      _traitFunctionNames = _traitFunctionNames, _standardImplFunctions = _standardImplFunctions,
      _typeAliasNames = _typeAliasNames, SeqLoops = SeqLoops, OpenRanges = OpenRanges, RangeLists = RangeLists,
    };

  // A generic function with traits takes their dictionaries after its own
  // parameters.
  private void CompileFunction(FunctionDeclaration e)
  {
    _functionName = e.Name;
    CompileFunction([.. e.Parameters, .. DictionaryParameters(e)], e.ReturnType, e.Body, e.Span);
  }

  // Tail calls: the calls whose value is the function's own (its body's
  // last expression, through blocks, an if's branches, a match's arms and a
  // then's body, and a return's value), which reuse the frame. In a function
  // returning none, whose value is dropped, only a call to itself, which
  // gives none too.
  private readonly HashSet<CallExpression> _tailCalls = new(ReferenceEqualityComparer.Instance);

  // The declared function being compiled, for telling a call to itself.
  private string? _functionName;

  private void MarkTailCalls(Expression expression)
  {
    switch (expression)
    {
      case BlockExpression { Statements: [.., ExpressionStatement last] }:
        MarkTailCalls(last.Expression);
        break;
      case IfExpression e:
        MarkTailCalls(e.Then);
        if (e.Else is not null)
        {
          MarkTailCalls(e.Else);
        }

        break;
      case ParenthesizedExpression e:
        MarkTailCalls(e.Inner);
        break;
      case MatchExpression e:
        foreach (var arm in e.Arms)
        {
          MarkTailCalls(arm.Body);
        }

        break;
      case ThenExpression e:
        MarkTailCalls(e.Body);
        break;
      case CallExpression e:
        _tailCalls.Add(e);
        break;
    }
  }

  private bool IsTailCall(CallExpression e, bool traced) =>
    !traced && _program is null && _tailCalls.Contains(e)
    && (!_returnsNone || (e.Callee is NameExpression name && name.Name == _functionName
                          && _locals.All(l => l.Name != name.Name)
                          && (name.Name == _selfName || _globals.GetValueOrDefault(name.Name)?.IsFunction == true)));

  // A declared function without a return type returns none; a lambda
  // without one returns its body's value, whose type the checker infers.
  private void CompileFunction(IReadOnlyList<ParameterDeclaration> parameters, TypeNode? returnType,
    BlockExpression body, Span span, bool inferReturn = false)
  {
    _returnsNone = returnType is NamedType { Name: "none" } || (returnType is null && !inferReturn);
    _stackHeight = 1 + parameters.Count;
    for (var i = 0; i < parameters.Count; i++)
    {
      var parameter = parameters[i];
      ReportIfModule(parameter.Name, parameter.Span);
      var nameEnd = parameter.Span.Start with
      {
        Index = parameter.Span.Start.Index + parameter.Name.Length,
        Column = parameter.Span.Start.Column + parameter.Name.Length,
      };
      _locals.Add(new Local(parameter.Name, i + 1, false, 0, new Span(parameter.Span.Start, nameEnd), "a parameter"));
    }

    MarkTailCalls(body);
    CompileBlock(body);
    if (_returnsNone)
    {
      Emit(OpCode.Pop, span);
      EmitConstant(Value.None, span);
    }

    if (_stackHeight != parameters.Count + 2)
    {
      throw new UnreachableException(
        $"stack height is {_stackHeight} after the function on line {span.Start.Line}");
    }

    Emit(OpCode.Return, body.Span);
    _chunk.ReturnInsteadOfJumpingToReturn();
  }

  // A lambda's body is compiled into a function of its own, as a declared
  // function's is. The values of the locals it uses from around it are
  // copied into it when it is created (MakeClosure), so it needs no frame
  // of the code around it; using a mutable one is an error, since a copy
  // wouldn't see it change. Globals are read when the lambda runs, as in
  // a declared function.
  private void CompileLambda(LambdaExpression e)
  {
    var function = new FunctionObject("lambda", e.Parameters.Count, new Chunk()) { Origin = e };
    var compiler = InnerCompiler(function.Chunk);
    compiler.CompileFunction(e.Parameters, e.ReturnType, e.Body, e.Span, inferReturn: true);
    function.CaptureNames = [.. compiler._captures];
    MakeClosure(compiler, function, e.Span, "lambda");
  }

  // `fn walk(p: Pos): int { … }` in a block: made as a lambda is, copying
  // the locals around it that it uses; a call to itself inside is slot 0 of
  // its own frame, the function itself, captures and all. The function is
  // then a local of the block, from here on.
  private void CompileLocalFunction(FunctionDeclaration declaration)
  {
    var function = new FunctionObject(declaration.Name, declaration.Parameters.Count + DictionaryCount(declaration),
      new Chunk());
    var compiler = InnerCompiler(function.Chunk);
    compiler._selfName = declaration.Name;
    compiler._innerName = $"'{declaration.Name}'";
    compiler.CompileFunction(declaration);
    MakeClosure(compiler, function, declaration.Span, declaration.Name);
    _locals.Add(new Local(declaration.Name, _stackHeight - 1, false, _blockDepth, declaration.NameSpan, "declared"));
  }

  // The local functions of a group already made, whose statements make
  // nothing more.
  private readonly HashSet<FunctionDeclaration> _madeInGroup = [];

  // Local functions written one after another, with nothing between them,
  // are a group that can call each other (`is_even` calling `is_odd` and
  // back). Before any body is compiled, each gets its local at the slot its
  // function will take, so a body copies the others as it copies any local
  // around it. They are then made in order: one made before a function is
  // copied as it stands, one made after is left open (none) and filled in
  // with SetCapture once all are made, before any can run.
  private void CompileLocalFunctionGroupAt(BlockExpression block, int index)
  {
    if (block.Statements[index] is not LocalFunctionStatement
        || (index > 0 && block.Statements[index - 1] is LocalFunctionStatement))
    {
      return;
    }

    var group = block.Statements.Skip(index).TakeWhile(s => s is LocalFunctionStatement)
      .Select(s => ((LocalFunctionStatement)s).Function).ToList();
    if (group.Count < 2)
    {
      return;
    }

    var first = _stackHeight;
    for (var i = 0; i < group.Count; i++)
    {
      _locals.Add(new Local(group[i].Name, first + i, false, _blockDepth, group[i].NameSpan, "declared"));
    }

    var open = new List<(int Function, int Capture, int Sibling)>();
    for (var i = 0; i < group.Count; i++)
    {
      var declaration = group[i];
      var function = new FunctionObject(declaration.Name,
        declaration.Parameters.Count + DictionaryCount(declaration), new Chunk());
      var compiler = InnerCompiler(function.Chunk);
      compiler._selfName = declaration.Name;
      compiler._innerName = $"'{declaration.Name}'";
      compiler.CompileFunction(declaration);
      var later = group.Skip(i + 1).Select(d => d.Name).ToHashSet();
      foreach (var (capture, name) in MakeClosure(compiler, function, declaration.Span, declaration.Name, later))
      {
        open.Add((i, capture, first + group.FindLastIndex(d => d.Name == name)));
      }

      _madeInGroup.Add(declaration);
    }

    foreach (var (i, capture, sibling) in open)
    {
      Emit(OpCode.GetLocal, group[i].Span, first + i);
      Emit(OpCode.GetLocal, group[i].Span, sibling);
      Emit(OpCode.SetCapture, group[i].Span, capture);
    }
  }

  // The type aliases the file can name bare, its own and those a `use`
  // brought in, only for telling one used as a value apart from a typo.
  private HashSet<string> _typeAliasNames = [];

  // The function its own name means inside a local function's body, and
  // how messages call the function being compiled inside another.
  private string? _selfName;

  private string _innerName = "a lambda";

  private Compiler InnerCompiler(Chunk chunk, DiagnosticBag? diagnostics = null) =>
    new(_globals, _modules, diagnostics ?? _diagnostics, chunk, _structs, _hideSpans, this, _usedModules, _imports, _useInsertion,
      _mayUseSystem)
    {
      TraceSource = TraceSource, _cases = _cases, _caseFunctions = _caseFunctions, ResultOperators = ResultOperators,
      TraitTargets = TraitTargets, TraitDictionaries = TraitDictionaries, _implSlots = _implSlots,
      _traitFunctionNames = _traitFunctionNames, _standardImplFunctions = _standardImplFunctions,
      _typeAliasNames = _typeAliasNames, SeqLoops = SeqLoops, OpenRanges = OpenRanges, RangeLists = RangeLists,
    };

  // The compiled function as a value: a constant, or, when it copies values
  // from around it, a closure made from them.
  // A name in `later` is a local not made yet (another function of a local
  // group): it is left open, none for now, and given back with its place
  // among the copied values, for the caller to fill in.
  private List<(int Capture, string Name)> MakeClosure(Compiler compiler, FunctionObject function, Span span,
    string name, IReadOnlySet<string>? later = null)
  {
    if (_program is null)
    {
      _usedGlobals.UnionWith(compiler._usedGlobals);
    }
    else
    {
      // At the top level, creating a lambda counts as using everything its
      // body reaches, since it may run any time after: the use-before-bind
      // check follows the functions it calls.
      foreach (var slot in compiler._usedGlobals)
      {
        var used = _globals.FirstOrDefault(g => g.Value.Slot == slot).Key ?? name;
        _functionUses.Add(new FunctionUse(used, slot, _statementIndex, span));
      }
    }

    EmitConstant(Value.Function(function), span);
    var open = new List<(int, string)>();
    for (var i = 0; i < compiler._captures.Count; i++)
    {
      var captured = compiler._captures[i];
      if (later?.Contains(captured) == true)
      {
        EmitConstant(Value.None, span);
        open.Add((i, captured));
      }
      else
      {
        CompileExpression(new NameExpression(captured, span));
      }
    }

    if (compiler._captures.Count > 0)
    {
      Emit(OpCode.MakeClosure, span, compiler._captures.Count);
    }

    return open;
  }

  // A local of this code, or one it can copy from further out, as seen from
  // a lambda inside it; null when the name is not a local anywhere around.
  private Local? FindLocal(string name)
  {
    return _locals.LastOrDefault(l => l.Name == name)
           ?? (name == _selfName ? new Local(name, 0, false, 0) : null)
           ?? _enclosing?.FindLocal(name);
  }

  // The fors over a lazy sequence, as the checker found them.
  internal IReadOnlySet<ForExpression> SeqLoops { get; init; } = new HashSet<ForExpression>();

  // The `a..`s that are ranges without an end, as the checker found them.
  internal IReadOnlySet<EndlessRangeExpression> OpenRanges { get; init; } = new HashSet<EndlessRangeExpression>();

  // The ranges given where a list is wanted, as the checker found them:
  // each is made a list of its ints.
  internal IReadOnlySet<Expression> RangeLists { get; init; } = new HashSet<Expression>();

  private void CompileFor(ForExpression e)
  {
    e = Checking.ForRewrites.Of(e);
    if (SeqLoops.Contains(e))
    {
      CompileSeqFor(e);
      return;
    }

    var traced = IsTraced(e);
    CompileExpression(e.Iterable);
    if (traced)
    {
      TraceHead(e.Iterable);
    }

    // Three hidden slots: the iterable, the index of the next item and the
    // buffer collecting the result.
    EmitConstant(Value.Int(0), e.Span);
    Emit(OpCode.NewBuffer, e.Span);
    var bufferSlot = _stackHeight - 1;

    // Each round, ForNext pushes the next item and counts the index on, so
    // a continue simply jumps back to it; when the items run out, it jumps
    // to the end with the stack at the loop's level.
    var breaks = new List<int>();
    var continues = new List<int>();
    _loops.Push(new Loop(_stackHeight, breaks, continues, bufferSlot));
    var start = Emit(OpCode.ForNext, e.Iterable.Span);
    var localIndex = _locals.Count;
    var itemLocals = 1;
    if (e.Pattern is { } pattern)
    {
      itemLocals = DestructureIntoLocals(pattern, _stackHeight - 1, "bound by 'for'");
    }
    else
    {
      ReportIfModule(e.Variable, e.Span);
      _locals.Add(new Local(e.Variable, _stackHeight - 1, false, _blockDepth, e.VariableSpan, "bound by 'for'"));
    }

    if (CompileBlock(e.Body, valueNeeded: false))
    {
      Emit(OpCode.Append, e.Body.Span, bufferSlot);
    }

    for (var i = 0; i < itemLocals; i++)
    {
      Emit(OpCode.Pop, e.Span);
    }

    _locals.RemoveRange(localIndex, _locals.Count - localIndex);

    Emit(OpCode.Jump, e.Span, start);
    _chunk.Patch(start, _chunk.Count);
    foreach (var b in breaks)
    {
      _chunk.Patch(b, _chunk.Count);
    }

    foreach (var c in continues)
    {
      _chunk.Patch(c, start);
    }

    _loops.Pop();
    Emit(OpCode.FinishList, e.Span);
    Emit(OpCode.PopUnder, e.Span, 2);
    if (traced)
    {
      TraceStage(">>", e);
    }
  }

  // A for over a lazy sequence (std.seqs's Seq): each round calls its pull,
  // which gives the next item and the rest, or none at the end. The hidden
  // slots are as for a list's (the sequence left to read, an unused one and
  // the buffer), so break, continue and the end work the same.
  private void CompileSeqFor(ForExpression e)
  {
    var traced = IsTraced(e);
    CompileExpression(e.Iterable);
    if (traced)
    {
      TraceHead(e.Iterable);
    }

    var seqSlot = _stackHeight - 1;
    EmitConstant(Value.None, e.Span);
    Emit(OpCode.NewBuffer, e.Span);
    var bufferSlot = _stackHeight - 1;

    var breaks = new List<int>();
    var continues = new List<int>();
    var level = _stackHeight;
    _loops.Push(new Loop(level, breaks, continues, bufferSlot));

    // the next step: (item, rest), or none
    var start = Emit(OpCode.GetLocal, e.Iterable.Span, seqSlot);
    Emit(OpCode.GetField, e.Iterable.Span, _chunk.AddConstant(Value.String("pull")));
    Emit(OpCode.Call, e.Iterable.Span, 0);
    var exit = Emit(OpCode.JumpIfNone, e.Iterable.Span);
    // the rest becomes the sequence left, and the item takes the step's place
    Emit(OpCode.GetLocal, e.Iterable.Span, level);
    Emit(OpCode.GetTupleItem, e.Iterable.Span, 1);
    Emit(OpCode.SetLocal, e.Iterable.Span, seqSlot);
    Emit(OpCode.GetTupleItem, e.Iterable.Span, 0);

    var localIndex = _locals.Count;
    var itemLocals = 1;
    if (e.Pattern is { } pattern)
    {
      itemLocals = DestructureIntoLocals(pattern, _stackHeight - 1, "bound by 'for'");
    }
    else
    {
      ReportIfModule(e.Variable, e.Span);
      _locals.Add(new Local(e.Variable, _stackHeight - 1, false, _blockDepth, e.VariableSpan, "bound by 'for'"));
    }

    if (CompileBlock(e.Body, valueNeeded: false))
    {
      Emit(OpCode.Append, e.Body.Span, bufferSlot);
    }

    for (var i = 0; i < itemLocals; i++)
    {
      Emit(OpCode.Pop, e.Span);
    }

    _locals.RemoveRange(localIndex, _locals.Count - localIndex);
    Emit(OpCode.Jump, e.Span, start);

    // the end of the sequence: its none is dropped
    _chunk.Patch(exit, _chunk.Count);
    _stackHeight++;
    Emit(OpCode.Pop, e.Span);
    foreach (var b in breaks)
    {
      _chunk.Patch(b, _chunk.Count);
    }

    foreach (var c in continues)
    {
      _chunk.Patch(c, start);
    }

    _loops.Pop();
    Emit(OpCode.FinishList, e.Span);
    Emit(OpCode.PopUnder, e.Span, 2);
    if (traced)
    {
      TraceStage(">>", e);
    }
  }

  private void CompileThen(ThenExpression e)
  {
    var traced = IsTraced(e);
    CompileExpression(e.Value);
    if (traced)
    {
      TraceHead(e.Value);
    }

    var localIndex = _locals.Count;
    var valueLocals = 1;
    if (e.Pattern is { } pattern)
    {
      valueLocals = DestructureIntoLocals(pattern, _stackHeight - 1, "bound by 'then'");
    }
    else
    {
      ReportIfModule(e.Variable, e.Span);
      _locals.Add(new Local(e.Variable, _stackHeight - 1, false, _blockDepth, e.VariableSpan, "bound by 'then'"));
    }

    CompileBlock(e.Body);
    _locals.RemoveRange(localIndex, _locals.Count - localIndex);
    Emit(OpCode.PopUnder, e.Span, valueLocals);
    if (traced)
    {
      TraceStage(">>", e);
    }
  }

  private void CompileField(FieldExpression e)
  {
    // `shapes.show`: a trait's function through its module. One the type
    // checker couldn't resolve was reported there.
    if (TraitTargets.TryGetValue(e, out var target))
    {
      EmitTraitTarget(target, e.Span);
      return;
    }

    if (TryGetPath(e.Target, out var owner) && _usedModules.TryGetValue(owner, out var ownerModule)
                                            && ownerModule.Module.Traits.Values.Any(f => f.Contains(e.Name)))
    {
      EmitConstant(Value.None, e.Span);
      return;
    }

    // `pair.0`: a tuple's item, by its place.
    if (e.Name.Length > 0 && char.IsAsciiDigit(e.Name[0]))
    {
      CompileExpression(e.Target);
      Emit(OpCode.GetTupleItem, e.Span, int.TryParse(e.Name, out var index) ? index : int.MaxValue);
      return;
    }

    if (!_mayUseSystem && TryGetPath(e, out var fullPath) && IsSystemPath(fullPath))
    {
      ReportSystem(e.Span);
      EmitConstant(Value.None, e.Span);
      return;
    }

    if (TryGetPath(e, out var casePath) && _cases.TryGetValue(casePath, out var compiled))
    {
      CompileCaseName(compiled, casePath, e.Span);
      return;
    }

    if (TryGetPath(e, out var path) && _modules.ContainsKey(path))
    {
      _diagnostics.Report($"'{path}' is a module, not a value", e.Span);
      EmitConstant(Value.None, e.Span);
      return;
    }

    if (TryGetPath(e.Target, out var targetPath))
    {
      if (_modules.TryGetValue(targetPath, out var module))
      {
        if (!module.TryGetValue(e.Name, out var global))
        {
          if (_usedModules.TryGetValue(targetPath, out var used) && used.Module.Structs.ContainsKey(e.Name))
          {
            _diagnostics.Report($"'{targetPath}.{e.Name}' is a struct, not a value", e.Span,
              hint: $"create one with {targetPath}.{e.Name}(field: value)");
          }
          else if (used.Module is not null && used.Module.TypeAliases.Contains(e.Name))
          {
            _diagnostics.Report($"'{targetPath}.{e.Name}' is a type, not a value", e.Span,
              hint: "a type alias names a type, for annotations");
          }
          else if (used.Module is not null && used.Module.Private.TryGetValue(e.Name, out var declared))
          {
            ReportPrivate(used.Path, e.Name, e.Span, declared, used.Module.PubAt.GetValueOrDefault(e.Name));
          }
          else
          {
            // the member's own name is the end of the path
            var end = e.Span.End;
            var nameSpan = new Span(end with { Index = end.Index - e.Name.Length, Column = end.Column - e.Name.Length }, end);
            _diagnostics.ReportNear($"'{targetPath}' has no member '{e.Name}'", nameSpan, e.Name, module.Keys);
          }

          EmitConstant(Value.None, e.Span);
          return;
        }

        EmitGlobal($"{targetPath}.{e.Name}", global, e.Span);
        return;
      }

      if (IsStandardPath(targetPath) && TryGetPath(e, out var wholePath))
      {
        ReportStandardPath([.. wholePath.Split('.').Select(n => new UseName(n, e.Span))], fixable: false);
        EmitConstant(Value.None, e.Span);
        return;
      }
    }

    if (RootName(e.Target) is { } root
        && _locals.All(x => x.Name != root.Name)
        && _enclosing?.FindLocal(root.Name) is null
        && !_globals.ContainsKey(root.Name)
        && !_modules.ContainsKey(root.Name))
    {
      ReportNotDefined(root.Name, root.Span);
      EmitConstant(Value.None, e.Span);
      return;
    }

    // A field of a struct, found by name when the program runs.
    CompileExpression(e.Target);
    Emit(OpCode.GetField, e.Span, _chunk.AddConstant(Value.String(e.Name)));
  }

  // The struct a call creates: `Point(…)` where Point is a struct and no
  // local or global of that name hides it (a built-in, such as the prelude's
  // `Set`, doesn't).
  // A struct from a used module is created through its path, `common.Point(…)`.
  private CompiledStruct? StructCreatedBy(CallExpression e) =>
    e.Callee is NameExpression or FieldExpression
    && TryGetPath(e.Callee, out var path)
    && RootName(e.Callee) is { } root
    && _locals.All(l => l.Name != root.Name)
    && _enclosing?.FindLocal(root.Name) is null
    && (path.Contains('.') || !_globals.TryGetValue(root.Name, out var global) || global.IsBuiltin)
      ? _structs.GetValueOrDefault(path)
      : null;

  // The creation constant, then each given field's value in the order it is
  // written (so they run in that order), then the defaults of the fields
  // left out; the constant says which field each value goes to. Arguments the
  // type checker rejected are compiled and dropped, keeping the stack right.
  private void CompileStructCreation(CallExpression e, CompiledStruct created)
  {
    var shape = created.Shape;

    // Which argument fills which field, worked out first, so the constant
    // can be pushed before the values.
    var given = new List<(int Field, Expression Value)>();
    foreach (var argument in e.Arguments)
    {
      if (argument is NamedArgumentExpression named && shape.IndexOf(named.Name) is var index and >= 0
          && given.All(g => g.Field != index))
      {
        given.Add((index, named.Value));
      }
    }

    var defaults = Enumerable.Range(0, shape.FieldNames.Count).Where(i => given.All(g => g.Field != i)).ToList();
    var slots = given.Select(g => g.Field).Concat(defaults).ToArray();
    EmitConstant(Value.StructCreation(new StructCreation(shape, slots)), e.Span);

    foreach (var argument in e.Arguments)
    {
      if (given.FirstOrDefault(g => argument is NamedArgumentExpression n && ReferenceEquals(n.Value, g.Value)) is
          { Value: not null } fill)
      {
        CompileExpression(fill.Value);
      }
      else
      {
        // Rejected by the type checker: compiled for its errors, then dropped.
        CompileExpression(argument);
        Emit(OpCode.Pop, argument.Span);
      }
    }

    foreach (var index in defaults)
    {
      var field = created.Declaration.Fields.FirstOrDefault(f => f.Name == shape.FieldNames[index]);
      if (created.Constants.TryGetValue(shape.FieldNames[index], out var constant))
      {
        EmitConstant(constant, field?.Default?.Span ?? e.Span);
      }
      else if (field?.Default is { } value && BytesLiterals.ValueOf(value) is { } data)
      {
        EmitConstant(Value.Bytes(data), value.Span);
      }
      else if (field?.Default is { } other)
      {
        CompileExpression(other);
      }
      else
      {
        EmitConstant(Value.None, e.Span);
      }
    }

    Emit(OpCode.MakeStruct, e.Span, slots.Length);
  }

  // `p with(x: 1)`: the struct, then for each field its value and a SetField.
  private void CompileWith(WithExpression e)
  {
    CompileExpression(e.Target);
    foreach (var argument in e.Arguments)
    {
      if (argument is NamedArgumentExpression named)
      {
        CompileExpression(named.Value);
        Emit(OpCode.SetField, named.Span, _chunk.AddConstant(Value.String(named.Name)));
      }
      else
      {
        CompileExpression(argument);
        Emit(OpCode.Pop, argument.Span);
      }
    }
  }

  private void CompileAndOr(BinaryExpression e)
  {
    var isAnd = e.Operator == BinaryOperator.And;
    CompileExpression(e.Left);
    var toElse = Emit(OpCode.JumpIfFalse, e.Left.Span);
    if (isAnd)
    {
      CompileExpression(e.Right);
    }
    else
    {
      EmitConstant(Value.Bool(true), e.Span);
    }

    var toEnd = Emit(OpCode.Jump, e.Span);
    _stackHeight--; // the second part is reached by the JumpIfFalse, so the first part's value isn't on the stack here
    _chunk.Patch(toElse, _chunk.Count);
    if (isAnd)
    {
      EmitConstant(Value.Bool(false), e.Span);
    }
    else
    {
      CompileExpression(e.Right);
    }

    _chunk.Patch(toEnd, _chunk.Count);
  }

  private void CompileWhile(WhileStatement s)
  {
    var start = _chunk.Count;
    CompileExpression(s.Condition);
    var toEnd = Emit(OpCode.JumpIfFalse, s.Condition.Span);
    var breaks = new List<int>();
    var continues = new List<int>();
    _loops.Push(new Loop(_stackHeight, breaks, continues, null));
    if (CompileBlock(s.Body, valueNeeded: false))
    {
      Emit(OpCode.Pop, s.Body.Span);
    }

    Emit(OpCode.Jump, s.Body.Span, start);
    _chunk.Patch(toEnd, _chunk.Count);
    foreach (var b in breaks)
    {
      _chunk.Patch(b, _chunk.Count);
    }

    foreach (var c in continues)
    {
      _chunk.Patch(c, start);
    }

    _loops.Pop();
  }

  private void CompileIf(IfExpression e)
  {
    if (e.Bind is not null)
    {
      CompileBindingIf(e);
      return;
    }

    CompileExpression(e.Condition);
    var toElse = Emit(OpCode.JumpIfFalse, e.Condition.Span);
    CompileBlock(e.Then);
    var toEnd = Emit(OpCode.Jump, e.Then.Span);
    _stackHeight--; // the else part is reached by the JumpIfFalse, so the then-value isn't on the stack here
    _chunk.Patch(toElse, _chunk.Count);
    if (e.Else is not null)
    {
      CompileExpression(e.Else);
    }
    else
    {
      EmitConstant(Value.None, e.Span);
    }

    _chunk.Patch(toEnd, _chunk.Count);
  }

  // `if value -> v { … } else { … }`: the value stays on the stack as v in
  // the then-branch (as a then's value does); a none jumps to the else part,
  // where it is dropped.
  private void CompileBindingIf(IfExpression e)
  {
    CompileExpression(e.Condition);
    var toElse = Emit(OpCode.JumpIfNone, e.Condition.Span);
    var localIndex = _locals.Count;
    ReportIfModule(e.Bind!, e.BindSpan ?? e.Span);
    _locals.Add(new Local(e.Bind!, _stackHeight - 1, false, _blockDepth, e.BindSpan, "bound by the 'if'"));
    CompileBlock(e.Then);
    _locals.RemoveAt(localIndex);
    Emit(OpCode.PopUnder, e.Then.Span, 1);
    var toEnd = Emit(OpCode.Jump, e.Then.Span);

    // The else part is reached with the none on the stack, as many values as
    // the then-branch leaves.
    _chunk.Patch(toElse, _chunk.Count);
    Emit(OpCode.Pop, e.Span);
    if (e.Else is not null)
    {
      CompileExpression(e.Else);
    }
    else
    {
      EmitConstant(Value.None, e.Span);
    }

    _chunk.Patch(toEnd, _chunk.Count);
  }

  private void CompileBlock(BlockExpression block) => CompileBlock(block, valueNeeded: true);

  // Leaves the block's value on the stack. A loop body throws its value away
  // (a for skips a none), so with valueNeeded false a body ending in a
  // statement pushes no none for it; the result says whether a value was
  // pushed.
  private bool CompileBlock(BlockExpression block, bool valueNeeded)
  {
    _blockDepth++;
    // Compile all statements except the last one, which is treated as an expression if it's an expression statement.
    for (var i = 0; i < block.Statements.Count - 1; i++)
    {
      CompileLocalFunctionGroupAt(block, i);
      CompileStatement(block.Statements[i]);
    }

    if (block.Statements.Count > 0)
    {
      CompileLocalFunctionGroupAt(block, block.Statements.Count - 1);
    }

    var lastStatement = block.Statements.Count == 0 ? null : block.Statements[^1];
    var pushed = true;
    if (lastStatement is ExpressionStatement e)
    {
      StatementStart(e.Span);
      CompileExpression(e.Expression);
    }
    else if (lastStatement is not null)
    {
      CompileStatement(lastStatement);
      if (valueNeeded)
      {
        EmitConstant(Value.None, lastStatement.Span);
      }
      else
      {
        pushed = false;
      }
    }
    else if (valueNeeded)
    {
      // If the block is empty, push None onto the stack.
      EmitConstant(Value.None, block.Span);
    }
    else
    {
      pushed = false;
    }

    // this block's locals are the last entries, since inner blocks have already removed theirs
    var removedLocals = 0;
    while (_locals.Count > 0 && _locals[^1].Depth == _blockDepth)
    {
      _locals.RemoveAt(_locals.Count - 1);
      removedLocals++;
    }

    if (removedLocals > 0 && pushed)
    {
      Emit(OpCode.PopUnder, block.Span, removedLocals);
    }
    else
    {
      for (var i = 0; i < removedLocals; i++)
      {
        Emit(OpCode.Pop, block.Span);
      }
    }

    _blockDepth--;
    return pushed;
  }

  private void CompileUses(IReadOnlyList<UseDeclaration> uses)
  {
    foreach (var use in uses)
    {
      // The program's own modules, which the loader found as files.
      var whole = string.Join('.', use.Path.Select(p => p.Text));

      if (!_mayUseSystem && IsSystemPath(whole))
      {
        ReportSystem(Span.Join(use.Path[0].Span, use.Path[^1].Span));
        continue;
      }

      // A `pub use` passes names on; a whole module has none of its own to.
      if (use is { IsPublic: true, Items: null, PassesOnModule: false }
          && (_imports.ContainsKey(whole) || _modules.ContainsKey(whole)))
      {
        _diagnostics.Report("'pub use' passes on names, not a whole module", Span.Join(use.Path[0].Span, use.Path[^1].Span),
          hint: $"list them: pub use {whole}.{{…}}");
      }

      if (use.Items is not null && _imports.TryGetValue(whole, out var listed))
      {
        foreach (var item in use.Items)
        {
          UseModuleMember(whole, listed, item.Name, item.Alias);
        }

        continue;
      }

      if (use.Items is null)
      {
        if (_imports.TryGetValue(whole, out var module))
        {
          UseModule(whole, module, use.Alias ?? use.Path[^1]);
          continue;
        }

        var owner = string.Join('.', use.Path.SkipLast(1).Select(p => p.Text));
        if (owner != "" && _imports.TryGetValue(owner, out var ownerModule))
        {
          UseModuleMember(owner, ownerModule, use.Path[^1], use.Alias);
          continue;
        }
      }

      if (use.Items is null)
      {
        var fullPath = string.Join('.', use.Path.Select(p => p.Text));
        var path = string.Join('.', use.Path.SkipLast(1).Select(p => p.Text));
        var memberName = use.Path[^1].Text;

        if (_modules.TryGetValue(fullPath, out var existingModule))
        {
          var used = use.Alias ?? use.Path[^1];
          // adds the alias unless the name is taken
          if (_globals.ContainsKey(used.Text) || !_modules.TryAdd(used.Text, existingModule))
          {
            _diagnostics.Report($"'{used.Text}' is already defined", used.Span);
          }

          continue;
        }

        if (!_modules.TryGetValue(path, out var module) && IsStandardPath(fullPath))
        {
          ReportStandardPath(use.Path);
          continue;
        }

        if (module is null && ReportPackage(use.Path))
        {
          continue;
        }

        if (module is null)
        {
          var isSingle = use.Path.Count == 1;
          var first = use.Path[0];
          var last = isSingle ? first : use.Path[^2];
          _diagnostics.Report($"'{(isSingle ? fullPath : path)}' is not a module",
            Span.Join(first.Span, last.Span), hint: ModuleFileHint(isSingle ? fullPath : path));
          continue;
        }

        UseMember(path, module, use.Path[^1], use.Alias);
      }
      else
      {
        var path = string.Join('.', use.Path.Select(p => p.Text));
        if (!_modules.TryGetValue(path, out var module) && IsStandardPath(path))
        {
          ReportStandardPath(use.Path);
          continue;
        }

        if (module is null && ReportPackage(use.Path))
        {
          continue;
        }

        if (module is null)
        {
          _diagnostics.Report($"'{path}' is not a module", Span.Join(use.Path[0].Span, use.Path[^1].Span),
            hint: ModuleFileHint(path));
          continue;
        }

        foreach (var useItem in use.Items)
        {
          UseMember(path, module, useItem.Name, useItem.Alias);
        }
      }
    }
  }

  // `use common` (or `-> c`): the module's pub members through its name,
  // and its pub structs as `common.Point`.
  private void UseModule(string path, CompiledModule module, UseName used)
  {
    if (used.Text == "")
    {
      return;
    }

    if (_globals.ContainsKey(used.Text) || !_modules.TryAdd(used.Text, module.Members))
    {
      _diagnostics.Report($"'{used.Text}' is already defined", used.Span);
      return;
    }

    _usedModules[used.Text] = (path, module);
    foreach (var (name, compiled) in module.Structs)
    {
      _structs.TryAdd($"{used.Text}.{name}", compiled);
    }

    foreach (var cases in module.Enums.Values)
    {
      foreach (var compiled in cases)
      {
        _cases.TryAdd($"{used.Text}.{compiled.Shape.Name}", compiled);
      }
    }
  }

  // `use common.report` or one item of `use common.{…}`: a pub member or
  // struct under its own name or its rename.
  private void UseModuleMember(string path, CompiledModule module, UseName member, UseName? alias)
  {
    var used = alias ?? member;
    // A trait brings its functions in; a trait's function is resolved by the
    // type checker wherever it is used.
    if (module.Traits.TryGetValue(member.Text, out var traitFunctions))
    {
      _traitFunctionNames.UnionWith(traitFunctions);
      return;
    }

    if (module.Traits.Values.Any(functions => functions.Contains(member.Text)))
    {
      _traitFunctionNames.Add(used.Text);
      return;
    }

    // A type alias is only the checker's; its name is kept for messages.
    if (module.TypeAliases.Contains(member.Text))
    {
      _typeAliasNames.Add(used.Text);
      return;
    }

    if (module.Enums.TryGetValue(member.Text, out var cases))
    {
      // The checker reports a case clashing with a name of this file's.
      foreach (var enumCase in cases)
      {
        _cases.TryAdd(enumCase.Shape.Name, enumCase);
      }

      return;
    }

    // One case of a pub enum (`use std.http.{Get, Post}`), bare.
    if (module.Enums.Values.SelectMany(c => c).FirstOrDefault(c => c.Shape.Name == member.Text) is { } oneCase)
    {
      if (used.Text != "" && !_cases.TryAdd(used.Text, oneCase) && _cases[used.Text] != oneCase)
      {
        _diagnostics.Report($"'{used.Text}' is already defined", used.Span);
      }

      return;
    }

    if (module.Structs.TryGetValue(member.Text, out var compiled))
    {
      if (used.Text != "" && !_structs.TryAdd(used.Text, compiled))
      {
        _diagnostics.Report($"'{used.Text}' is already defined", used.Span);
      }

      return;
    }

    if (!module.Members.ContainsKey(member.Text) && module.Private.TryGetValue(member.Text, out var declared))
    {
      ReportPrivate(path, member.Text, member.Span, declared, module.PubAt.GetValueOrDefault(member.Text));
      return;
    }

    UseMember(path, module.Members, member, alias);
  }

  private void ReportPrivate(string path, string name, Span span, Span declared, Position? pubAt)
  {
    _diagnostics.Report($"'{name}' is private in {path}", span, hint: $"mark it 'pub' in {path}",
      related: [new DiagnosticLabel(declared, $"'{name}' is declared here without 'pub'")],
      fixes: pubAt is null ? null : [new DiagnosticFix($"Make '{name}' pub in {path}", [new TextChange(Span.Empty(pubAt), "pub ")])]);
  }

  private static bool IsStandardPath(string path) =>
    path == Modules.Root || path.StartsWith($"{Modules.Root}.", StringComparison.Ordinal);

  // The standard modules a program may name (std.system only in the
  // standard library).
  private IEnumerable<string> VisibleStandardModules =>
    StandardModules.Where(m => _mayUseSystem || !IsSystemPath(m));

  // std, and every folder of the standard library (std.time): a namespace
  // holds modules but is none itself.
  private bool IsStandardNamespace(string path) =>
    path == Modules.Root || VisibleStandardModules.Any(m => m.StartsWith($"{path}.", StringComparison.Ordinal));

  // A std path that names no module, from the longest namespace it starts
  // with: either it ends there (`use std.time`, a namespace), or the name
  // after it is no module there (`std.time.timestamp`), with a module
  // holding that name, or else the closest module, as the hint and a fix.
  // An expression's path has no span per name, so it gets no fix.
  private void ReportStandardPath(IReadOnlyList<UseName> names, bool fixable = true)
  {
    var length = 1;
    while (length < names.Count && IsStandardNamespace(string.Join('.', names.Take(length + 1).Select(n => n.Text))))
    {
      length++;
    }

    var space = string.Join('.', names.Take(length).Select(n => n.Text));
    var children = VisibleStandardModules
      .Where(m => m.StartsWith($"{space}.", StringComparison.Ordinal))
      .Select(m => $"{space}.{m[(space.Length + 1)..].Split('.')[0]}")
      .Distinct()
      .Order(StringComparer.Ordinal)
      .ToList();
    var list = string.Join(", ", children);
    if (length == names.Count)
    {
      _diagnostics.Report($"'{space}' is a namespace, not a module", Span.Join(names[0].Span, names[^1].Span),
        hint: $"use one of its modules: {list}");
      return;
    }

    var name = names[length];
    // Every module holding the name (`lines` is in std.strings and in
    // std.io.files), or else the closest module's own name.
    var holders = VisibleStandardModules
      .Where(m => m.StartsWith($"{space}.", StringComparison.Ordinal)
                  && ((_modules.TryGetValue(m, out var members) && members.ContainsKey(name.Text))
                      || (StandardModuleNames.TryGetValue(m, out var given) && given.Contains(name.Text))))
      .Order(StringComparer.Ordinal)
      .ToList();
    var closest = children
      .Select(c => (Path: c, Distance: Spelling.Distance(c[(space.Length + 1)..], name.Text)))
      .Where(c => c.Distance <= (name.Text.Length + 2) / 3)
      .OrderBy(c => c.Distance)
      .Select(c => c.Path)
      .FirstOrDefault();

    // What a fix writes in the name's place: the module holding it, then the
    // name (`timestamps.now`), or the closest module's own name.
    List<(string Suggested, string Replacement)> suggestions = holders.Count > 0
      ? [.. holders.Select(h => ($"{h}.{name.Text}", $"{h[(space.Length + 1)..]}.{name.Text}"))]
      : closest is not null ? [(closest, closest[(space.Length + 1)..])] : [];
    _diagnostics.Report($"'{space}' has no module '{name.Text}'", name.Span,
      hint: suggestions.Count > 0
        ? $"did you mean {OneOf(suggestions.Select(s => $"'{s.Suggested}'").ToList())}?"
        : $"its modules are {list}",
      fixes: suggestions.Count > 0 && fixable
        ? [.. suggestions.Select(s => new DiagnosticFix($"Write '{s.Suggested}'", [new TextChange(name.Span, s.Replacement)]))]
        : null);
  }

  // `use pkg` alone, or `use pkg.<name>` naming a package the lock file
  // doesn't list: said so, rather than as a module that isn't there.
  private bool ReportPackage(IReadOnlyList<UseName> path)
  {
    if (_moduleRoot is null || path[0].Text != Pipeline.PackageRoot)
    {
      return false;
    }

    if (path.Count == 1)
    {
      _diagnostics.Report("'pkg' isn't a module", path[0].Span, hint: "it holds the project's packages: use pkg.<name>");
      return true;
    }

    if (Pipeline.HasPackage(_moduleRoot, path[1].Text))
    {
      return false;
    }

    _diagnostics.Report($"there is no package '{path[1].Text}'", path[1].Span,
      hint: Pipeline.PackageHint(_moduleRoot, $"{Pipeline.PackageRoot}.{path[1].Text}"));
    return true;
  }

  // An unknown module of the program's own: say where its file was looked for.
  private string? ModuleFileHint(string path) =>
    _moduleRoot is null || path == Modules.Root || path.StartsWith($"{Modules.Root}.", StringComparison.Ordinal)
      ? null
      : path == Pipeline.PackageRoot || path.StartsWith($"{Pipeline.PackageRoot}.", StringComparison.Ordinal)
        ? Pipeline.PackageHint(_moduleRoot, path)
        : $"there is no {path.Replace('.', '/')}.fors in {_moduleRoot}";

  // What this file gives the files that use it as a module.
  public CompiledModule Exports()
  {
    var members = new Dictionary<string, Global>();
    var hidden = new Dictionary<string, Span>();
    var pubAt = new Dictionary<string, Position>();
    foreach (var function in _program!.Functions.Where(f => f.Name != ""))
    {
      if (function.IsPublic && _globals.TryGetValue(function.Name, out var global))
      {
        members[function.Name] = global;
      }
      else if (!function.IsPublic)
      {
        hidden[function.Name] = function.NameSpan;
        pubAt[function.Name] = function.Span.Start;
      }
    }

    foreach (var bind in _program.Statements.OfType<BindStatement>().Where(b => b.Name != ""))
    {
      if (bind.IsPublic && _globals.TryGetValue(bind.Name, out var global))
      {
        members[bind.Name] = global;
      }
      else if (!bind.IsPublic)
      {
        hidden[bind.Name] = bind.NameSpan;
        pubAt[bind.Name] = bind.NameSpan.Start;
      }
    }

    foreach (var declaration in _program.Structs.Where(s => s.Name != "" && !s.IsPublic))
    {
      hidden[declaration.Name] = declaration.NameSpan;
      pubAt[declaration.Name] = declaration.Span.Start;
    }

    foreach (var declaration in _program.Enums.Where(e => e.Name != "" && !e.IsPublic))
    {
      hidden[declaration.Name] = declaration.NameSpan;
      pubAt[declaration.Name] = declaration.Span.Start;
    }

    foreach (var declaration in _program.TypeAliases.Where(a => a.Name != "" && !a.IsPublic))
    {
      hidden[declaration.Name] = declaration.NameSpan;
      pubAt[declaration.Name] = declaration.Span.Start;
    }

    var aliases = _program.TypeAliases.Where(a => a.IsPublic && a.Name != "").Select(a => a.Name).ToHashSet();

    var enums = _program.Enums
      .Where(e => e.IsPublic && _enums.TryGetValue(e.Name, out var registered) && registered == e)
      .ToDictionary(e => e.Name, IReadOnlyList<CompiledCase> (e) =>
        [.. _cases.Values.Where(c => e.Cases.Contains(c.Declaration))]);

    var structs = _program.Structs
      .Where(s => s.IsPublic && _structs.TryGetValue(s.Name, out var c) && c.Declaration == s)
      .ToDictionary(s => s.Name, s => _structs[s.Name]);

    var traits = _program.Traits.Where(t => t.IsPublic && t.Name != "")
      .ToDictionary(t => t.Name, IReadOnlyList<string> (t) => [.. t.Functions.Select(f => f.Name)]);

    // `pub use common.report`: what it brings in, under the name it has here.
    foreach (var (module, member, name) in _program.Uses.Where(u => u.IsPublic).SelectMany(u => u.Members()))
    {
      if (_imports.TryGetValue(module, out var imported))
      {
        if (imported.Traits.TryGetValue(member.Text, out var traitFunctions))
        {
          traits.TryAdd(name, traitFunctions);
        }
        else if (imported.Members.TryGetValue(member.Text, out var global))
        {
          members.TryAdd(name, global);
        }
        else if (imported.Structs.TryGetValue(member.Text, out var compiled))
        {
          structs.TryAdd(name, compiled);
        }
        else if (imported.Enums.TryGetValue(member.Text, out var cases))
        {
          enums.TryAdd(name, cases);
        }
        else if (imported.TypeAliases.Contains(member.Text))
        {
          aliases.Add(name);
        }
      }
      else if (_modules.TryGetValue(module, out var standard) && standard.TryGetValue(member.Text, out var native))
      {
        members.TryAdd(name, native);
      }
    }

    return new CompiledModule(members, structs, hidden)
    {
      PubAt = pubAt,
      Enums = enums, Traits = traits, ImplSlots = _implSlots, TypeAliases = aliases,
    };
  }

  private void UseMember(string modulePath, Dictionary<string, Global> module, UseName member, UseName? alias)
  {
    if (!module.TryGetValue(member.Text, out var foundMember))
    {
      _diagnostics.ReportNear($"'{modulePath}' has no member '{member.Text}'", member.Span, member.Text, module.Keys,
        hint: modulePath.Split('.') is [Pipeline.PackageRoot, var package] ? Pipeline.OutsideHint(package) : null);
      return;
    }

    var used = alias ?? member;
    if ((_globals.TryGetValue(used.Text, out var global) && !global.IsBuiltin) || _modules.ContainsKey(used.Text))
    {
      _diagnostics.Report($"'{used.Text}' is already defined", used.Span);
      return;
    }

    _globals[used.Text] = foundMember with { IsBuiltin = false, Declared = used.Span, What = "brought in" };
  }

  private static NameExpression? RootName(Expression expression)
  {
    return expression switch
    {
      NameExpression name => name,
      FieldExpression field => RootName(field.Target),
      _ => null
    };
  }

  private void JumpOutOf(Loop loop, List<int> jumps, Span span)
  {
    var height = _stackHeight;
    var toPop = _stackHeight - loop.Height;
    for (var i = 0; i < toPop; i++)
    {
      Emit(OpCode.Pop, span);
    }

    jumps.Add(Emit(OpCode.Jump, span));
    _stackHeight = height;
  }

  private static bool TryGetLiteral(Expression expression, out Value value)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        value = Value.Int(e.Value);
        return true;
      case FloatLiteralExpression e:
        value = Value.Float(e.Value);
        return true;
      case StringLiteralExpression e:
        value = Value.String(e.Value);
        return true;
      case BoolLiteralExpression e:
        value = Value.Bool(e.Value);
        return true;
      case NoneLiteralExpression:
        value = Value.None;
        return true;
      default:
        value = default;
        return false;
    }
  }

  private static bool TryGetPath(Expression expression, [NotNullWhen(true)] out string? path)
  {
    switch (expression)
    {
      case NameExpression e:
        path = e.Name;
        return true;
      case FieldExpression e:
        if (!TryGetPath(e.Target, out var target))
        {
          path = null;
          return false;
        }

        path = $"{target}.{e.Name}";
        return true;
      default:
        path = null;
        return false;
    }
  }

  private void ReportNotDefined(string name, Span span)
  {
    if (name == "_")
    {
      _diagnostics.Report("'_' stands for the piped value only as a whole argument of a pipe stage", span,
        hint: "write x >> f(1, _)");
      return;
    }

    // std.system's names only where they may be used.
    var suggestions = _modules
      .Where(x => x.Key.StartsWith($"{Modules.Root}.", StringComparison.Ordinal) && x.Value.ContainsKey(name)
                  && (_mayUseSystem || !IsSystemPath(x.Key)))
      .Select(x => $"'{x.Key}.{name}'")
      .Order(StringComparer.Ordinal)
      .ToList();

    // A standard module by its last name, `strings` for `std.strings`, as
    // in `text >> strings.chars` without a `use`.
    var stdModules = _modules.Keys
      .Where(k => k.StartsWith($"{Modules.Root}.", StringComparison.Ordinal) && k[(k.LastIndexOf('.') + 1)..] == name
                  && (_mayUseSystem || !IsSystemPath(k)))
      .Order(StringComparer.Ordinal)
      .ToList();
    // a module of the program's own, loaded or not: `utils` is utils.fors
    var modules = _imports.ContainsKey(name) || IsOwnModuleFile(name) ? [name] : stdModules;

    // A standard module the file already uses under another name is
    // written with that name.
    var renamed = stdModules
      .SelectMany(m => _modules.Where(x => !x.Key.Contains('.') && x.Key != Modules.Root
                                           && ReferenceEquals(x.Value, _modules[m])).Select(x => (Module: m, Alias: x.Key)))
      .FirstOrDefault();
    if (renamed.Alias is { } alias)
    {
      _diagnostics.Report($"'{name}' is not defined", span, hint: $"'{renamed.Module}' is used as '{alias}' here",
        fixes: [new DiagnosticFix($"Write '{alias}'", [new TextChange(span, alias)])]);
      return;
    }

    // A name a module the file uses whole has, written through it: `Get`
    // after `use std.http` is `http.Get`.
    var through = _cases.Keys
      .Where(k => k.EndsWith($".{name}", StringComparison.Ordinal) && k.Count(c => c == '.') == 1
                  && !k.StartsWith($"{Modules.Root}.", StringComparison.Ordinal))
      .Concat(_modules.Where(x => !x.Key.Contains('.') && x.Key != Modules.Root && x.Value.ContainsKey(name))
        .Select(x => $"{x.Key}.{name}"))
      .Distinct()
      .Order(StringComparer.Ordinal)
      .ToList();
    if (through.Count > 0)
    {
      _diagnostics.Report($"'{name}' is not defined", span,
        hint: $"did you mean {OneOf([.. through.Select(t => $"'{t}'")])}?",
        fixes: [.. through.Select(t => new DiagnosticFix($"Write '{t}'", [new TextChange(span, t)]))]);
      return;
    }

    // A typo of a name that is here: a local, a global, a module's name.
    var close = modules.Count > 0 || suggestions.Count > 0
      ? []
      : Spelling.Close(name, VisibleNames());
    var hint = modules.Count > 0 ? $"add {string.Join(" or ", modules.Select(m => $"'use {m}'"))} to use the module"
      : suggestions.Count > 0 ? $"did you mean {OneOf(suggestions)}?"
      : close.Count > 0 ? $"did you mean {OneOf([.. close.Select(c => $"'{c}'")])}?"
      : null;

    // A module is brought in with a `use` (put before the file's first
    // `use`, or its first line of code, for fors fmt to sort), a standard
    // one may be written in full too; a member of a module may be written
    // in full or brought in by itself.
    var fixes = new List<DiagnosticFix>();
    foreach (var module in modules)
    {
      if (_useInsertion is { } at)
      {
        fixes.Add(new DiagnosticFix($"Add 'use {module}'", [new TextChange(Span.Empty(at.Position), $"use {module}\n{at.After}")]));
      }

      if (module != name)
      {
        fixes.Add(new DiagnosticFix($"Write '{module}'", [new TextChange(span, module)]));
      }
    }

    foreach (var path in suggestions.Select(s => s.Trim('\'')))
    {
      fixes.Add(new DiagnosticFix($"Write '{path}'", [new TextChange(span, path)]));
      if (_useInsertion is { } at)
      {
        fixes.Add(new DiagnosticFix($"Add 'use {path}'", [new TextChange(Span.Empty(at.Position), $"use {path}\n{at.After}")]));
      }
    }

    foreach (var near in close)
    {
      fixes.Add(new DiagnosticFix($"Change to '{near}'", [new TextChange(span, near)]));
    }

    // `"/books/{id}"` meant as text, as in a path template
    if (hint is null && _interpolatedNames.Contains(span))
    {
      hint = "inside a string, {…} is a value; write \\{ for a brace itself";
    }

    _diagnostics.Report($"'{name}' is not defined", span, hint: hint, fixes: fixes);
  }

  // The names written alone in an interpolated string's braces.
  private readonly HashSet<Span> _interpolatedNames = [];

  // The names code here can use by themselves: the locals around it (in
  // the functions around it too), the globals (the program's functions and
  // values, built-ins and names a use brought in) and modules' names.
  private IEnumerable<string> VisibleNames()
  {
    for (var compiler = this; compiler is not null; compiler = compiler._enclosing)
    {
      foreach (var local in compiler._locals)
      {
        yield return local.Name;
      }
    }

    foreach (var name in _globals.Keys)
    {
      yield return name;
    }

    foreach (var name in _modules.Keys.Where(k => !k.Contains('.') && k != Modules.Root))
    {
      yield return name;
    }
  }

  // Where a fix adds a `use`: before the file's first `use`, or before its
  // first line of code with a blank line after.
  internal static (Position Position, string After)? UseInsertionOf(ProgramNode program) =>
    program.Uses.Count > 0
      ? (program.Uses.MinBy(u => u.Span.Start.Index)!.Span.Start, "")
      : new[]
        {
          program.Functions.Select(f => f.Span), program.NativeFunctions.Select(f => f.Span),
          program.Structs.Select(d => d.Span), program.Enums.Select(d => d.Span), program.Statements.Select(t => t.Span),
          program.Traits.Select(d => d.Span), program.Impls.Select(d => d.Span), program.TypeAliases.Select(d => d.Span),
        }.SelectMany(spans => spans).Where(span => span.Start.Line > 0).MinBy(span => span.Start.Index) is { } first
        ? (first.Start, "\n")
        : null;

  // Whether the project has a module of that name, a .fors file at its
  // root, that the file hasn't loaded.
  private bool IsOwnModuleFile(string name) =>
    _moduleRoot is not null && !_mayUseSystem && Pipeline.IsModuleFileAt(_moduleRoot, name);

  // "a", "a or b", "a, b or c".
  private static string OneOf(IReadOnlyList<string> items) =>
    items.Count <= 2 ? string.Join(" or ", items) : $"{string.Join(", ", items.Take(items.Count - 1))} or {items[^1]}";

  // Points at where the name was declared, and for a plain bind says how to
  // make it changeable.
  private void ReportNotMutable(string name, Span span, Span? declared, string? what)
  {
    _diagnostics.Report($"'{name}' is not mutable", span,
      related: declared is null ? null : [new DiagnosticLabel(declared, $"'{name}' is {what} here")],
      notes: what switch
      {
        "bound" => [$"bind it with '-> mut {name}' to change it"],
        "taken from a tuple" => ["bind the tuple with '-> mut (…)' to change the names taken from it"],
        _ => null,
      },
      fixes: what == "bound" && declared is not null
        ? [new DiagnosticFix($"Make '{name}' mutable", [new TextChange(Span.Empty(declared.Start), "mut ")])]
        : null);
  }

  // The first declaration of a name being defined again: a global's, or for
  // a function declared twice, the first of the program's functions.
  private List<DiagnosticLabel>? FirstDefined(string name, Global existing)
  {
    var first = existing.Declared
                ?? _program?.Functions.FirstOrDefault(f => f.Name == name)?.NameSpan;
    return first is null ? null : [new DiagnosticLabel(first, "first defined here")];
  }

  private static bool IsSystemPath(string path) =>
    path == Modules.System || path.StartsWith(Modules.System + ".", StringComparison.Ordinal);

  private void ReportSystem(Span span) =>
    _diagnostics.Report("'std.system' is only for the standard library", span,
      hint: "use what is built on it, such as std.io.console.read_line or std.env.get");

  // How many items a list literal's MakeList takes at once.
  private const int ListPiece = 1024;

  // Values one instruction takes from the stack at once, well within its
  // 65,536 (which also holds the frames around).
  private const int MaxStackItems = 32_768;

  private void ReportIfTooLong(int values, string what, string items, Span span, int perItem = 1)
  {
    if (values > MaxStackItems)
    {
      _diagnostics.Report($"{what} at most {MaxStackItems / perItem} {items}", span,
        hint: "build a bigger one with a loop");
    }
  }

  // The modules the standard library's own code sees: by their full paths,
  // never by the names the program's `use` lines give them, so
  // `use std.results` can't clash with a local `results` in std.lists.map.
  private Dictionary<string, Dictionary<string, Global>> StandardModuleScope() =>
    _modules.Where(m => m.Key == Modules.Root || m.Key.StartsWith($"{Modules.Root}.", StringComparison.Ordinal))
      .ToDictionary(m => m.Key, m => m.Value);

  private void ReportIfModule(string name, Span span)
  {
    if (name == Modules.Root)
    {
      _diagnostics.Report($"'{name}' is the standard library's root, so it can't be a name", span);
    }
    else if (_modules.ContainsKey(name))
    {
      _diagnostics.Report($"'{name}' is already defined", span);
    }
  }

  private static OpCode ToOpCode(UnaryOperator op)
  {
    return op switch
    {
      UnaryOperator.Negate => OpCode.Negate,
      UnaryOperator.Not => OpCode.Not,
      _ => throw new UnreachableException($"unhandled unary operator: '{op.Symbol()}'"),
    };
  }

  private static OpCode ToOpCode(BinaryOperator op)
  {
    return op switch
    {
      BinaryOperator.Add => OpCode.Add,
      BinaryOperator.Subtract => OpCode.Subtract,
      BinaryOperator.Multiply => OpCode.Multiply,
      BinaryOperator.Divide => OpCode.Divide,
      BinaryOperator.Equal => OpCode.Equal,
      BinaryOperator.NotEqual => OpCode.NotEqual,
      BinaryOperator.Greater => OpCode.Greater,
      BinaryOperator.GreaterEqual => OpCode.GreaterEqual,
      BinaryOperator.Less => OpCode.Less,
      BinaryOperator.LessEqual => OpCode.LessEqual,
      BinaryOperator.Concat => OpCode.Concat,
      BinaryOperator.Remainder => OpCode.Remainder,
      BinaryOperator.And => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
      BinaryOperator.Or => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
      _ => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
    };
  }

  private int Emit(OpCode opCode, Span span, int operand = 0)
  {
    var index = _chunk.Add(opCode, _hideSpans ? Span.Hidden : span, operand);
    _stackHeight += StackEffect(opCode, operand);
    return index;
  }

  // For the debugger (see Chunk.Debug): a Statement instruction where a
  // statement starts, with the locals visible there. Not in the standard
  // library's code, whose spans are hidden, so stepping goes over it.
  private void StatementStart(Span span)
  {
    if (_chunk.Debug is not { } debug || _hideSpans)
    {
      return;
    }

    var visible = new List<(string Name, int Slot, Span? Declared)>();
    for (var i = _locals.Count - 1; i >= 0; i--)
    {
      var local = _locals[i];
      if (local.Name != "" && visible.All(v => v.Name != local.Name))
      {
        visible.Add((local.Name, local.Slot, local.Declared));
      }
    }

    visible.Reverse();
    debug.Scopes.Add(visible);
    Emit(OpCode.Statement, span, debug.Scopes.Count - 1);
  }

  private static int StackEffect(OpCode opCode, int operand) => opCode switch
  {
    OpCode.Statement => 0,
    OpCode.Constant => +1,
    OpCode.Add or OpCode.Subtract or OpCode.Multiply => -1,
    OpCode.Divide or OpCode.Remainder => -1,
    OpCode.Concat => -1,
    OpCode.Equal or OpCode.NotEqual => -1,
    OpCode.Less or OpCode.LessEqual or OpCode.Greater or OpCode.GreaterEqual => -1,
    OpCode.Negate or OpCode.Not => 0,
    OpCode.Jump => 0,
    OpCode.JumpIfFalse => -1,
    OpCode.JumpIfNotNone => -1,
    OpCode.JumpIfNone => 0,
    OpCode.ForNext => +1, // counted for going on: a jump to the end pushes nothing
    OpCode.Pop => -1,
    OpCode.GetGlobal or OpCode.GetLocal => +1,
    OpCode.SetGlobal or OpCode.SetLocal => -1,
    OpCode.PopUnder => -operand,
    OpCode.MakeList => 1 - operand,
    OpCode.MakeTuple => 1 - operand,
    OpCode.GetTupleItem => 0,
    OpCode.MakeRange => -1,
    OpCode.NewBuffer => +1,
    OpCode.Append => -1,
    OpCode.FinishList => 0,
    OpCode.Length => 0,
    OpCode.GetItem => -1,
    OpCode.ListItem => 0,
    OpCode.ListRest => -1,
    OpCode.RangeToList => 0,
    OpCode.FailWithValue => -1,
    OpCode.Return => -1,
    OpCode.Call or OpCode.TailCall => -operand,
    OpCode.MakeMap => 1 - 2 * operand,
    OpCode.GetCapture => 1,
    OpCode.MakeClosure => -operand,
    OpCode.SetCapture or OpCode.RegisterOrder => -2,
    OpCode.Interpolate => 1 - operand,
    OpCode.MakeStruct => -operand,
    OpCode.GetField => 0,
    OpCode.SetField => -1,
    OpCode.Trace => 0,
    OpCode.MakeVariant => -operand,
    OpCode.IsCase or OpCode.GetCaseValue or OpCode.NoMatch or OpCode.MatchSwitch => 0,
    _ => throw new UnreachableException($"unhandled opcode: {opCode}")
  };

  private void EmitConstant(Value value, Span span)
  {
    var index = _chunk.AddConstant(value);
    Emit(OpCode.Constant, span, index);
  }

  private void EmitGlobal(string name, Global global, Span span)
  {
    if (global.IsFunction && _program is not null)
    {
      _functionUses.Add(new FunctionUse(name, global.Slot, _statementIndex, span));
    }

    if (_program is null)
    {
      _usedGlobals.Add(global.Slot);
    }

    Emit(OpCode.GetGlobal, span, global.Slot);
  }
}

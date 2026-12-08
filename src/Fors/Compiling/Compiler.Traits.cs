using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// Traits, as the type checker resolved them: each impl's functions are
// hidden globals; a generic function takes a dictionary (a tuple of an
// impl's functions in the trait's order) as a hidden parameter per trait
// of its type parameters, after its own; a call to one passes them; and a
// use of a trait's function becomes the impl's function, or the item of
// the dictionary it was resolved to.
internal partial class Compiler
{
  internal IReadOnlyDictionary<Expression, TraitTarget> TraitTargets { get; init; } =
    new Dictionary<Expression, TraitTarget>();

  internal IReadOnlyDictionary<CallExpression, IReadOnlyList<DictionarySource>> TraitDictionaries { get; init; } =
    new Dictionary<CallExpression, IReadOnlyList<DictionarySource>>();

  // The functions the file's impls get from their traits' default bodies,
  // which the type checker made.
  internal IReadOnlyList<FunctionDeclaration> DefaultImplFunctions { get; init; } = [];

  // What the standard library's functions' bodies resolve to, for compiling
  // them into a program; only worked out when one is.
  internal Lazy<StandardResolutions>? StandardResolutions { get; init; }

  // Each impl function's global, shared by every compiler of the file.
  private Dictionary<FunctionDeclaration, Global> _implSlots = new(ReferenceEqualityComparer.Instance);

  // The names of the file's traits' functions, which have no value of
  // their own: a use the checker couldn't resolve was reported there.
  private HashSet<string> _traitFunctionNames = [];

  internal IReadOnlyList<string> PreludeTraitFunctions { get; init; } = [];

  private readonly List<(FunctionObject Function, FunctionDeclaration Declaration)> _implFunctions = [];

  private void RegisterImpls()
  {
    // Every file compiles into one chunk, so an impl function another file
    // compiled has its global here too.
    foreach (var module in _imports.Values)
    {
      foreach (var (function, global) in module.ImplSlots)
      {
        _implSlots.TryAdd(function, global);
      }
    }

    foreach (var trait in _program!.Traits)
    {
      foreach (var function in trait.Functions)
      {
        _traitFunctionNames.Add(function.Name);
      }
    }

    _traitFunctionNames.UnionWith(PreludeTraitFunctions);

    // A trait's default bodies are hidden globals too, taking the impl's
    // dictionary as their Self's; and so are the functions an impl gets
    // from them, which call them.
    var defaults = _program.Traits.SelectMany(t => t.Functions).Select(f => f.Default)
      .OfType<FunctionDeclaration>();
    var index = 0;
    foreach (var function in _program.Impls.SelectMany(i => i.Functions).Concat(defaults).Concat(DefaultImplFunctions))
    {
      {
        // a default body takes the impl's dictionary after its parameters
        var fnObj = new FunctionObject(function.Name, function.Parameters.Count + DictionaryCount(function),
          new Chunk());
        var slot = _globalCount;
        _globalCount++;
        // the impls themselves don't change in a hot reload, so their order
        // doesn't either
        _chunk.GlobalKeys[slot] = $"{HotKeyPrefix}impl#{index++}:{function.Name}";
        _implSlots[function] = new Global(slot, false, true, false, function.NameSpan, "declared");
        EmitConstant(Value.Function(fnObj), function.Span);
        Emit(OpCode.SetGlobal, function.Span, slot);
        _implFunctions.Add((fnObj, function));
        if (PendingImplSlots.TryGetValue(function, out var pending))
        {
          foreach (var (chunk, at) in pending)
          {
            chunk.SetOperand(at, slot);
          }

          PendingImplSlots.Remove(function);
        }
      }
    }

    // An order written by hand, registered under its type's name.
    foreach (var impl in _program.Impls.Where(i => i.Trait.Name == "Ordered"))
    {
      if (impl.Type is NamedType type && impl.Functions.FirstOrDefault(f => f.Name == "compare") is { } compare
          && _implSlots.TryGetValue(compare, out var global))
      {
        Emit(OpCode.GetGlobal, impl.Span, global.Slot);
        EmitConstant(Value.String(type.Name.Split('.')[^1]), impl.Span);
        Emit(OpCode.RegisterOrder, impl.Span);
      }
    }
  }

  private void CompileImplBodies(Dictionary<int, HashSet<int>> bodyUses)
  {
    // A conditional impl's functions copy in the dictionaries of its type
    // parameters' traits, as a lambda copies the values it uses: they are
    // compiled as if inside code holding them as locals, so each use is a
    // captured value, and a use site makes the function a closure of the
    // dictionaries for its types (see EmitDictionary).
    var conditions = new Dictionary<FunctionDeclaration, List<string>>(ReferenceEqualityComparer.Instance);
    foreach (var impl in _program!.Impls.Where(i => i.TypeParameters.Count > 0))
    {
      var names = ConditionalDictionaryNames(impl);
      foreach (var function in impl.Functions)
      {
        conditions[function] = names;
      }
    }

    foreach (var (fnObj, declaration) in _implFunctions)
    {
      Compiler compiler;
      // a function the checker made for a conditional impl from a default
      if (!conditions.TryGetValue(declaration, out var names) && Checking.ImplCaptures.Of(declaration) is { } made)
      {
        names = [.. made];
      }

      if (names is { Count: > 0 })
      {
        var holder = FunctionCompiler(new Chunk());
        for (var i = 0; i < names.Count; i++)
        {
          holder._locals.Add(new Local(names[i], i, false, 0));
        }

        compiler = holder.InnerCompiler(fnObj.Chunk);
        compiler._captures.AddRange(names);
      }
      else
      {
        compiler = FunctionCompiler(fnObj.Chunk);
      }

      compiler.CompileFunction(declaration);
      bodyUses[_implSlots[declaration].Slot] = compiler._usedGlobals;
    }
  }

  // The dictionaries a conditional impl's functions copy in, in order:
  // each type parameter's traits as written, Ordered left out.
  private static List<string> ConditionalDictionaryNames(ImplDeclaration impl) =>
  [
    .. impl.TypeParameters.SelectMany(t => t.Constraints.Where(c => c.Name != "Ordered")
      .Select(c => TraitNames.DictionaryParameter(t.Name, c.Name))),
  ];

  // A function's hidden parameters: a dictionary per trait of its type
  // parameters, in their order and then as written. Ordered has nothing to
  // pass: it is only checked.
  private static IEnumerable<ParameterDeclaration> DictionaryParameters(FunctionDeclaration function) =>
    function.TypeParameters.SelectMany(t => t.Constraints.Where(c => c.Name != "Ordered").Select(c =>
      new ParameterDeclaration(TraitNames.DictionaryParameter(t.Name, c.Name), new ErrorType(c.Span), c.Span)));

  private static int DictionaryCount(FunctionDeclaration function) =>
    function.TypeParameters.Sum(t => t.Constraints.Count(c => c.Name != "Ordered"));

  // Uses of an impl function before its file registers it, by the
  // function: each a chunk and its GetGlobal to fill in.
  private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FunctionDeclaration,
    List<(Chunk Chunk, int Index)>> PendingImplSlots = new();

  // The prelude's impl functions, which no file compiles as its own.
  private static bool IsStandard(FunctionDeclaration function) =>
    function.Span.IsHidden || function.Span.Start.File is { } file && Pipeline.IsStandardLibraryFile(file)
                              && Path.GetFileName(file) == "prelude.fors";

  // The standard library's impl functions (zero for int), compiled the
  // first time a program uses them and kept as constants.
  private Dictionary<FunctionDeclaration, FunctionObject> _standardImplFunctions =
    new(ReferenceEqualityComparer.Instance);

  private void EmitImplFunction(FunctionDeclaration function, Span span)
  {
    if (_implSlots.TryGetValue(function, out var global))
    {
      EmitGlobal(function.Name, global, span);
      return;
    }

    // an impl function of a file compiled later (a module's copy of a
    // derive calling the program's own impl): its global, filled in when
    // that file registers it
    if (!IsStandard(function))
    {
      Emit(OpCode.GetGlobal, span, 0);
      PendingImplSlots.GetOrCreateValue(function).Add((_chunk, _chunk.Count - 1));
      return;
    }

    if (!_standardImplFunctions.TryGetValue(function, out var compiled))
    {
      compiled = new FunctionObject(function.Name, function.Parameters.Count, new Chunk());
      _standardImplFunctions[function] = compiled;
      var compiler = new Compiler(_globals, StandardModuleScope(), _diagnostics, compiled.Chunk, [], hideSpans: true,
        mayUseSystem: true);
      compiler.CompileFunction(function);
    }

    EmitConstant(Value.Function(compiled), span);
  }

  private void EmitTraitTarget(TraitTarget target, Span span)
  {
    switch (target)
    {
      case ImplTarget(var function):
        EmitImplFunction(function, span);
        break;
      case ConditionalImplTarget(var function, var inner):
        EmitConditionalImplFunction(function, inner, span);
        break;
      case DictionaryTarget(var typeParameter, var trait, var index):
        CompileExpression(new NameExpression(TraitNames.DictionaryParameter(typeParameter, trait), span));
        Emit(OpCode.GetTupleItem, span, index);
        break;
      default:
        EmitConstant(Value.None, span);
        break;
    }
  }

  // The dictionaries a call to a generic function passes after its
  // arguments; how many.
  private int EmitDictionaries(CallExpression call)
  {
    if (!TraitDictionaries.TryGetValue(call, out var sources))
    {
      return 0;
    }

    foreach (var source in sources)
    {
      EmitDictionary(source, call.Span);
    }

    return sources.Count;
  }

  private void EmitDictionary(DictionarySource source, Span span)
  {
    switch (source)
    {
      case ImplDictionary(var functions):
        foreach (var function in functions)
        {
          EmitImplFunction(function, span);
        }

        Emit(OpCode.MakeTuple, span, functions.Count);
        break;
      case ConditionalImplDictionary(var functions, var inner):
        foreach (var function in functions)
        {
          EmitConditionalImplFunction(function, inner, span);
        }

        Emit(OpCode.MakeTuple, span, functions.Count);
        break;
      case ParameterDictionary(var typeParameter, var trait):
        CompileExpression(new NameExpression(TraitNames.DictionaryParameter(typeParameter, trait), span));
        break;
    }
  }

  // A conditional impl's function for one type: a closure of the
  // dictionaries its type parameters' traits get there.
  private void EmitConditionalImplFunction(FunctionDeclaration function, IReadOnlyList<DictionarySource> inner,
    Span span)
  {
    EmitImplFunction(function, span);
    foreach (var source in inner)
    {
      EmitDictionary(source, span);
    }

    if (inner.Count > 0)
    {
      Emit(OpCode.MakeClosure, span, inner.Count);
    }
  }
}

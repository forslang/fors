using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// library is true for a standard library file, whose functions are there
// for programs to use, so an unused one isn't worth a warning (as a `pub`
// function never is). imports are the modules loaded for this file, by
// path (`common`, `shared.input`), already checked.
internal partial class TypeChecker(
  ProgramNode program,
  IReadOnlyDictionary<(string? Module, string Name), IReadOnlyList<NativeFunctionDeclaration>> natives,
  DiagnosticBag diagnostics,
  bool library = false,
  IReadOnlyDictionary<string, ModuleTypes>? imports = null,
  IReadOnlyList<EnumDeclaration>? preludeEnums = null,
  ProgramNode? prelude = null)
{
  // Definition is where the name was declared, null for natives, which
  // the editor describes from the standard library's files instead.
  internal sealed record Variable(
    TypeSymbol Type,
    bool Mutable,
    SymbolKind Kind = SymbolKind.Variable,
    Span? Definition = null,
    FunctionDeclaration? Function = null,
    IReadOnlyList<FunctionTypeSymbol>? Shapes = null,
    IReadOnlyList<NativeFunctionDeclaration>? Declarations = null,
    FunctionTypeSymbol? Signature = null,
    Variable? NarrowedFrom = null,
    TraitFunctionInfo? TraitFunction = null);

  private static readonly IReadOnlyDictionary<string, TypeSymbol> NoBindings = new Dictionary<string, TypeSymbol>();

  private static readonly IReadOnlySet<string> NoTypeParameters = new HashSet<string>();

  // The type parameters of the function whose body is being checked, so a
  // bind's annotation or a lambda inside it can name them.
  private IReadOnlySet<string> _typeParameters = NoTypeParameters;

  // While an impl's bodies are checked: its type, which `Self` written in
  // them (a lambda's types, a bind's, a local function's) stands for, as in
  // its signatures.
  private TypeSymbol? _selfType;

  // A type written in a body: with the type parameters in scope, and
  // `Self` as the impl's type inside an impl.
  private TypeSymbol BodyType(TypeNode node) =>
    WithSelf(TypeSymbol.FromNode(node, TypeParametersWithSelf(_typeParameters), _diagnostics, _structs, _enumTypes,
      _typeAliases));

  private IReadOnlySet<string> TypeParametersWithSelf(IReadOnlySet<string> names) =>
    _selfType is null || names.Contains("Self") ? names : new HashSet<string>(names) { "Self" };

  private T WithSelf<T>(T type) where T : TypeSymbol
  {
    if (_selfType is null && _concreteTypes is null)
    {
      return type;
    }

    var bindings = TypeParametersIn(type).Distinct().ToDictionary(n => n, TypeSymbol (n) => new TypeParameterSymbol(n));
    if (_selfType is not null)
    {
      bindings["Self"] = _selfType;
    }

    // in a copy made for a type (see TypeChecker.Comptime), T is that type
    foreach (var (name, concrete) in _concreteTypes ?? [])
    {
      bindings[name] = concrete;
    }

    return (T)TypeSymbol.Substitute(type, bindings);
  }

  // Every declaration of a program's own name and every use the checker
  // resolved, for hover (and later go-to-definition).
  private readonly List<CheckedSymbol> _symbols = [];

  internal IReadOnlyList<CheckedSymbol> Symbols => [.. _symbols.Where(s => !s.Span.IsDerived && !s.Definition.IsDerived)];

  // Every call to a native that picked a shape, for hover.
  private readonly List<CheckedNativeCall> _nativeCalls = [];

  private readonly List<Span> _nativeNames = [];

  internal IReadOnlyList<CheckedNativeCall> NativeCalls => [.. _nativeCalls.Where(c => !c.Span.IsDerived)];

  // Every bare name that is a native or a standard library function, called
  // or not (`print`, `xs >> map(print)`, a `use`d `split`), for highlighting.
  internal IReadOnlyList<Span> NativeNames => [.. _nativeNames.Where(s => !s.IsDerived)];

  // Every call to a native, whatever its arguments, for signature help.
  private readonly List<CheckedNativeCallSite> _nativeCallSites = [];

  internal IReadOnlyList<CheckedNativeCallSite> NativeCallSites => [.. _nativeCallSites.Where(c => !c.Span.IsDerived)];

  // Every call to one of the program's own functions, finished or not, for
  // signature help.
  private readonly List<CheckedFunctionCallSite> _functionCallSites = [];

  internal IReadOnlyList<CheckedFunctionCallSite> FunctionCallSites =>
    [.. _functionCallSites.Where(c => !c.Span.IsDerived)];

  // Every call to one of the program's own functions with the right number
  // of arguments, with what its type parameters turned out to be, for hover.
  private readonly List<CheckedFunctionCall> _functionCalls = [];

  internal IReadOnlyList<CheckedFunctionCall> FunctionCalls => [.. _functionCalls.Where(c => !c.Span.IsDerived)];

  // Every pipe stage with the type it gives, for the editor's type hints.
  private readonly List<CheckedStage> _stages = [];

  internal IReadOnlyList<CheckedStage> Stages => [.. _stages.Where(s => s.End.Derived == 0)];

  private readonly List<CheckedBind> _binds = [];

  internal IReadOnlyList<CheckedBind> Binds => [.. _binds.Where(b => b.NameEnd.Derived == 0)];

  private readonly ProgramNode _program = program;

  // Not readonly: a speculative check of a loop body reports into a
  // throwaway bag (see CheckLoopBody).
  private DiagnosticBag _diagnostics = diagnostics;

  private readonly IReadOnlyDictionary<(string? Module, string Name), IReadOnlyList<NativeFunctionDeclaration>>
    _natives = natives;

  private readonly Dictionary<string, Variable> _moduleNatives = [];

  private readonly IReadOnlyDictionary<string, ModuleTypes> _imports =
    imports ?? new Dictionary<string, ModuleTypes>();

  // The pub values bound at the top level, there for other files, so never
  // warned about as unused.
  private readonly HashSet<Variable> _publicValues = new(ReferenceEqualityComparer.Instance);

  // The name a `use` gives a module in code (`strings`, or the alias after
  // `->`), mapped to the module's full path (`std.strings`).
  private readonly Dictionary<string, string> _moduleAliases = [];

  // The first scope holds the globals; each block, function body and loop
  // variable pushes one more.
  private readonly List<Dictionary<string, Variable>> _scopes = [[]];

  private Dictionary<string, Variable> Globals => _scopes[0];

  // Where each scope after the globals ends, parallel to _scopes, so a
  // local can record how far it is visible.
  private readonly List<Position> _scopeEnds = [];

  // Every local (a parameter, a bind inside a block, a for or then
  // variable) with the span in which it is visible, for completion.
  private readonly List<CheckedLocal> _locals = [];

  internal IReadOnlyList<CheckedLocal> Locals => [.. _locals.Where(l => !l.Definition.IsDerived)];

  // The return type of the function whose body is being checked, for
  // `return x`; null at the top level, where the compiler reports it.
  private TypeSymbol? _returnType;

  // While checking a lambda that leaves its return type out: the type and
  // span of each `return` value, which decide the type with the body's.
  private List<(TypeSymbol Type, Span Span)>? _inferredReturns;

  // Warnings never stop a program, so they are kept apart from the bag of
  // errors.
  private readonly List<Diagnostic> _warnings = [];

  internal IReadOnlyList<Diagnostic> Warnings => _warnings;

  // For unused-name warnings: every local and top-level variable declared,
  // and which of them are read (a name in an expression) or written (`=>`).
  private readonly List<(Variable Variable, string Name, Span NameSpan)> _declared = [];

  private readonly HashSet<Variable> _reads = new(ReferenceEqualityComparer.Instance);

  private readonly HashSet<Variable> _writes = new(ReferenceEqualityComparer.Instance);

  // The names `use` brings in (a module alias, a member or a renamed one),
  // where each is written, and those the file uses.
  private readonly Dictionary<string, Span> _useNames = [];

  private readonly HashSet<string> _usedUseNames = [];

  // The prelude's todo, so a call to it (and not to a program's own todo)
  // gets a warning.
  private Variable? _todo;

  // For unused-function warnings: the program's functions the top-level
  // code reads (directly, or in a lambda created there), and those each
  // function's body reads, so the ones reachable from the top level are
  // known. _currentFunction is the declared function whose body is being
  // checked, null at the top level.
  private readonly HashSet<Variable> _topLevelFunctions = new(ReferenceEqualityComparer.Instance);

  private readonly Dictionary<Variable, HashSet<Variable>> _functionReads = new(ReferenceEqualityComparer.Instance);

  private Variable? _currentFunction;

  // The built-ins a function of the file's own replaces, by name.
  private readonly HashSet<string> _replacedBuiltins = [];

  // A prelude native, or a function of a prelude trait.
  private bool IsBuiltin(Variable? variable) =>
    variable is { Declarations: not null, Function: null }
    || (variable?.TraitFunction is { } info && _prelude?.Traits.Contains(info.Trait.Declaration) == true);

  public void Check()
  {
    _diagnostics.UseInsertion = Compiling.Compiler.UseInsertionOf(_program);
    // The prelude's enums first, so a native may give a Result.
    RegisterPreludeEnums();
    var nativeTypes = NativeTypes.GetValue(_preludeEnumTable, _ => new(ReferenceEqualityComparer.Instance));
    foreach (var ((module, name), shapes) in _natives)
    {
      var (type, typedShapes) = nativeTypes.GetOrAdd(shapes,
        s => (NativeType(s, _preludeEnumTable), NativeShapes(s, _preludeEnumTable)));
      if (module is not null)
      {
        _moduleNatives[$"{module}.{name}"] = new Variable(type, false, Shapes: typedShapes, Declarations: shapes);
        continue;
      }

      Globals[name] = new Variable(type, false, Shapes: typedShapes, Declarations: shapes);
    }

    _todo = Globals.GetValueOrDefault("todo");

    // A module's pub members are found by their full path like a standard
    // module's, so `use common`, `common.report` and `use common.{report}`
    // work the same way; only a `use` brings its name in.
    foreach (var (path, module) in _imports)
    {
      foreach (var (name, member) in module.Members)
      {
        _moduleNatives[$"{path}.{name}"] = member;
      }

      foreach (var (function, constraints) in module.Constraints)
      {
        _functionConstraints.TryAdd(function, constraints);
      }

      // A standard module's types and cases are found by their full path
      // too, as its functions are: `std.time.Date`, `std.time.Monday`.
      if (path.StartsWith(Runtime.Modules.Root + ".", StringComparison.Ordinal))
      {
        foreach (var (name, definition) in module.Structs)
        {
          _structs.TryAdd($"{path}.{name}", definition);
        }

        foreach (var (name, definition) in module.Enums)
        {
          UseEnum(definition, $"{path}.{name}", $"{path}.", path);
        }

        foreach (var (name, definition) in module.TypeAliases)
        {
          _typeAliases.TryAdd($"{path}.{name}", definition);
        }

        foreach (var (name, trait) in module.Traits)
        {
          _traits.TryAdd($"{path}.{name}", trait);
        }
      }
    }

    RegisterUses();

    RegisterEnumNames();
    RegisterTypeAliases();
    RegisterStructs();
    RegisterEnumCases();
    CheckDefaults();
    CheckTypeAliases();
    RegisterTraits();
    RegisterPreludeTraits();
    CheckTypeTraits();

    // The file's own native declarations only have their signatures checked
    // (an unknown type name): what they mean comes from the loaded standard
    // library, and a program can't declare them anyway (the compiler says so).
    foreach (var native in _program.NativeFunctions)
    {
      FunctionType(native.Parameters, native.ReturnType, TypeParameterNames(native.TypeParameters), _diagnostics,
        _structs, _enumTypes, _typeAliases);
    }

    // A function keeps its type parameters in its signature, which its body
    // and its calls are checked against; used as a value, it has them erased,
    // so one function's T can't meet another's (natives do the same).

    var signatures = new List<FunctionTypeSymbol>();
    var functionVariables = new List<Variable>();
    foreach (var function in _program.Functions)
    {
      var signature = FunctionType(function.Parameters, function.ReturnType,
        TypeParameterNames(function.TypeParameters), _diagnostics, _structs, _enumTypes, _typeAliases);
      signatures.Add(signature);
      _functionSignatures[function] = signature;
      var type = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, NoBindings);
      var variable = new Variable(type, false, SymbolKind.Function, function.NameSpan, function,
        Signature: signature);
      if (Globals.GetValueOrDefault(function.Name) is { TraitFunction: { } info, Definition: { } traitFunction }
          && _program.Traits.Contains(info.Trait.Declaration))
      {
        _diagnostics.Report($"'{function.Name}' is already defined", function.NameSpan,
          related: [new DiagnosticLabel(traitFunction, "a trait's function here")]);
      }

      // A function of the file's own with a built-in's name replaces it in
      // the whole file, lines above it too, which is easy to miss when the
      // built-in was meant (`response.headers >> get(…)`). A pub one is a
      // module's, named for its callers (`http.get`), so it isn't warned of.
      if (!library && !function.IsPublic && IsBuiltin(Globals.GetValueOrDefault(function.Name)))
      {
        Warn($"'{function.Name}' replaces the built-in {function.Name} in this file", function.NameSpan,
          hint: $"rename it to keep the built-in {function.Name}");
        _replacedBuiltins.Add(function.Name);
      }

      RegisterConstraints(function);
      Globals[function.Name] = variable;
      functionVariables.Add(variable);
      Record(function.NameSpan, function.Name, variable);
      MarkTypeNames(function.ReturnType);
      foreach (var parameter in function.Parameters)
      {
        MarkTypeNames(parameter.Type);
      }
    }

    // attributes first: an impl's copy of a trait's default reads them
    CheckAllAttributes();
    RegisterImpls();
    FindComptimeFunctions();
    _topLevel = ExpandTopLevel();

    foreach (var statement in _topLevel)
    {
      CheckStatement(statement);
      ApplyGuard(statement);
    }

    RestoreGlobals();

    for (var i = 0; i < _program.Functions.Count; i++)
    {
      var function = _program.Functions[i];
      // a reflecting function is checked as written too, its reflection
      // giving unknown, so what doesn't depend on T is checked (and the
      // editor sees it) before it is called; each copy is checked fully
      // (see TypeChecker.Comptime)
      _inReflectingBody = _comptimeFunctions.Contains(function);
      _currentFunction = functionVariables[i];
      _typeParameters = FunctionTypeParameterNames(function);
      EnterConstraints(function);
      // a comptime parameter's type is only known in each copy, so here it
      // is unknown (`handler(n)` on a `handler: F`)
      var signature = function.Parameters.Any(p => p.IsComptime)
        ? signatures[i] with
        {
          Parameters = [.. signatures[i].Parameters.Select((t, j) => function.Parameters[j].IsComptime ? TypeSymbol.Unknown : t)],
        }
        : signatures[i];
      // what each `_` of the return type and each `comptime t: type` stand
      // for is only known in each copy, so here they are unknown
      var onlyInCopies = FunctionTypeParameterNames(function)
        .Where(n => n.StartsWith(WorkedOutPrefix, StringComparison.Ordinal)
                    || function.Parameters.Any(p => p.Name == n && TakesAType(p)))
        .ToList();
      if (onlyInCopies.Count > 0)
      {
        var erased = FunctionTypeParameterNames(function).ToDictionary(n => n,
          n => onlyInCopies.Contains(n) ? TypeSymbol.Unknown : new TypeParameterSymbol(n));
        signature = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, erased);
        _concreteTypes = onlyInCopies.ToDictionary(n => n, _ => TypeSymbol.Unknown);
      }

      CheckFunctionBody(function.Parameters, signature, function.Body, function.ReturnType, $"'{function.Name}'");
      _concreteTypes = null;
      _constraints = [];
      _typeParameters = NoTypeParameters;
      _currentFunction = null;
      _inReflectingBody = false;
    }

    CheckImplBodies();
    CheckDefaultBodies();
    CheckTests();
    MakeComptimeCopies();
    CheckPendingFallbacks();
    ResolvePendingDictionaries();
    FinishComptimeCalls();
    ResolveRecords();

    CheckComptimeReads();
    CheckTasksKeepNoState();
    WarnAboutUnusedNames();
    if (!library)
    {
      WarnAboutUnusedFunctions(functionVariables);
    }
  }

  // A test's body is checked as a function's that returns none; what it
  // reads counts as reached, as the top-level code's does, so a function
  // only a test calls isn't unused.
  private void CheckTests()
  {
    var names = new Dictionary<string, Span>();
    foreach (var test in _program.Tests)
    {
      if (test.Name.Trim() == "")
      {
        _diagnostics.Report("a test needs a name, such as test \"part 1 on the sample\"", test.NameSpan);
      }
      else if (!names.TryAdd(test.Name, test.NameSpan))
      {
        _diagnostics.Report($"there is already a test named \"{test.Name}\"", test.NameSpan,
          related: [new DiagnosticLabel(names[test.Name], "first named here")]);
      }

      CheckFunctionBody([], [], TypeSymbol.None, test.Body, null, "the test");
    }
  }

  // A name declared but never read: never used at all, or (for a mut
  // variable) only assigned. A name starting with `_` is unused on purpose.
  // Functions are left out, since a helper written ahead of its first use
  // is normal in a script.
  private void WarnAboutUnusedNames()
  {
    foreach (var (variable, name, nameSpan) in _declared)
    {
      if (name.StartsWith('_') || _reads.Contains(variable) || _publicValues.Contains(variable))
      {
        continue;
      }

      var message = _writes.Contains(variable) ? $"'{name}' is assigned but never read" : $"'{name}' is never used";
      Warn(message, nameSpan, unnecessary: true, hint: $"write '_{name}' if that's on purpose",
        fixes: [PrefixWithUnderscore(name, nameSpan)]);
    }

    foreach (var (name, span) in _useNames)
    {
      if (!_usedUseNames.Contains(name))
      {
        Warn($"'{name}' is never used", span, unnecessary: true);
      }
    }
  }

  private void RecordFunctionRead(Variable function)
  {
    if (_comptimeScope >= 0)
    {
      _comptimeReached?.Add(function);
    }

    if (_currentFunction is null)
    {
      _topLevelFunctions.Add(function);
      return;
    }

    if (!_functionReads.TryGetValue(_currentFunction, out var reads))
    {
      reads = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
      _functionReads[_currentFunction] = reads;
    }

    reads.Add(function);
  }

  // A function the top-level code can't reach, directly or through other
  // functions, can never run: unused, even if it calls itself or is called
  // by another unused one.
  private void WarnAboutUnusedFunctions(IReadOnlyList<Variable> functions)
  {
    // A pub function is there for other files, so it counts as reached.
    var reached = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
    var pending = new Stack<Variable>(_topLevelFunctions.Concat(
      functions.Where(f => f.Function is { IsPublic: true })));
    while (pending.TryPop(out var function))
    {
      if (!reached.Add(function) || !_functionReads.TryGetValue(function, out var reads))
      {
        continue;
      }

      foreach (var read in reads)
      {
        pending.Push(read);
      }
    }

    foreach (var function in functions)
    {
      if (function.Function is { } declaration && !declaration.Name.StartsWith('_') && declaration.Name != ""
          && !reached.Contains(function))
      {
        Warn($"'{declaration.Name}' is never used", declaration.NameSpan, unnecessary: true,
          hint: $"write '_{declaration.Name}' if that's on purpose",
          fixes: [PrefixWithUnderscore(declaration.Name, declaration.NameSpan)]);
      }
    }
  }

  private void Warn(string message, Span span, bool unnecessary = false, string? hint = null,
    IReadOnlyList<string>? notes = null, IReadOnlyList<DiagnosticFix>? fixes = null)
  {
    // code the compiler wrote (a derive, a copy made for a type) is no one's
    // to change
    if (span.IsDerived)
    {
      return;
    }

    _warnings.Add(new Diagnostic(message, span, hint, null, notes, DiagnosticSeverity.Warning, unnecessary, fixes));
  }

  // Renames an unused name to `_name`, wherever it is written: its
  // declaration, and the `=>`s of one that is only assigned.
  private DiagnosticFix PrefixWithUnderscore(string name, Span declaration) =>
    new($"Rename to '_{name}'",
    [
      .. _symbols.Where(s => s.Definition == declaration && s.Span.End.Index - s.Span.Start.Index == name.Length)
        .Select(s => s.Span)
        .Append(declaration)
        .Distinct()
        .Select(span => new TextChange(Span.Empty(span.Start), "_"))
    ]);

  // A bool computed by an operator and then dropped is almost always a
  // mistake, most often `a == b >> f`, which compares with f's result. A call
  // giving a bool is left alone, since it may be there for what it does.
  private void WarnIfBoolThrownAway(Expression expression, TypeSymbol type)
  {
    if (type != TypeSymbol.Bool || !IsComputedBool(expression))
    {
      return;
    }

    var piped = Unparenthesized(expression) is BinaryExpression { Right: CallExpression { IsPiped: true } };
    Warn("this bool is computed and thrown away", expression.Span,
      notes: piped
        ? ["'>>' binds tighter than a comparison, so this compares with what the pipe gives; "
           + "put the comparison in parentheses before piping it"]
        : null);
  }

  private static bool IsComputedBool(Expression expression) =>
    Unparenthesized(expression) is BinaryExpression or UnaryExpression { Operator: UnaryOperator.Not }
      or BoolLiteralExpression;

  private void CheckStatement(Statement statement)
  {
    switch (statement)
    {
      case ExpressionStatement s:
        // Only top-level statements get here (a block checks its own), and
        // their values are thrown away.
      {
        var type = CheckExpression(s.Expression);
        WarnIfBoolThrownAway(s.Expression, type);
        ReportIfResultThrownAway(s.Expression, type);
        break;
      }
      case BindStatement s:
      {
        // `comptime f() -> table` at the top level: a value known while
        // compiling, so other comptime expressions may use it
        if (s.Value is ComptimeExpression && !s.Mutable && _scopes.Count == 1)
        {
          _comptimeGlobals.Add(s.Name);
        }

        // With an annotation, the value must fit it and the name has its type;
        // without one, a mut variable starting as none is meant to be filled
        // in later, so it is unknown rather than none.
        var annotated = s.Type is null ? null : BodyType(s.Type);
        var valueType = CheckExpression(s.Value, annotated);
        if (annotated is not null)
        {
          Expect(annotated, valueType, s.Value.Span);
        }

        var declared = annotated
                       ?? (s.Mutable && valueType == TypeSymbol.None ? NewOptionalHole() : valueType);
        // An immutable bool remembers what its condition narrows.
        var narrows = !s.Mutable && declared == TypeSymbol.Bool ? ConditionNarrowings(s.Value) : null;
        Declare(s.Name, s.NameSpan, declared, s.Mutable);
        if (Unparenthesized(s.Value) is ForExpression && _scopes[^1].TryGetValue(s.Name, out var fromFor))
        {
          _listsFromFor.Add(fromFor);
        }

        if (narrows is { } condition && _scopes[^1].TryGetValue(s.Name, out var alias))
        {
          _conditionAliases[alias] = condition;
        }

        if (annotated is null)
        {
          _binds.Add(new CheckedBind(s.NameSpan.End, declared, s.Value.Span.End, IsObvious(s.Value)));
        }

        MarkTypeNames(s.Type);
        if (s.IsPublic && _scopes[^1].TryGetValue(s.Name, out var bound))
        {
          _publicValues.Add(bound);
        }

        break;
      }
      case TupleBindStatement s:
        DeclarePattern(s.Pattern, CheckExpression(s.Value), s.Value.Span, s.Mutable, hint: true);
        break;
      case LocalFunctionStatement s:
        CheckLocalFunction(s.Function);
        break;
      case TupleAssignStatement s:
      {
        // The targets' types tell a lambda among the values its types.
        var valueType = CheckExpression(s.Value, TargetsType(s.Targets));
        AssignPattern(s.Targets, valueType, s.Value.Span);
        break;
      }
      case AssignStatement s:
      {
        // A narrowed name takes any value of its declared type, and stops
        // being narrowed from here on.
        var target = Lookup(s.Name);
        var narrowed = target;
        if (target is { NarrowedFrom: { } original })
        {
          target = original;
        }

        // `v => p.x`: the value goes into the field at the end of the path.
        if (s.Fields is { } fields)
        {
          var fieldType = narrowed is null ? null : FieldPathType(narrowed.Type, fields);
          var fieldValue = CheckExpression(s.Value, fieldType);

          // Anything under the name may change.
          EndPathNarrowings(s.Name);
          if (target is not null)
          {
            _writes.Add(target);
            _reads.Add(target);
            Record(s.NameSpan, s.Name, target);
            if (fieldType is not null)
            {
              Expect(fieldType, fieldValue, s.Value.Span);
            }
          }

          break;
        }

        var valueType = CheckExpression(s.Value, target?.Type);
        EndPathNarrowings(s.Name);
        if (narrowed is { NarrowedFrom: not null } && MayBeNone(valueType))
        {
          EndNarrowing(s.Name, narrowed);
          _invalidated?.Add(s.Name);
        }

        if (target is { } variable)
        {
          _writes.Add(variable);
          Record(s.NameSpan, s.Name, variable);
          Expect(variable.Type, valueType, s.Value.Span,
            variable.Definition is { } declared
              ? new DiagnosticLabel(declared, $"'{s.Name}' is {variable.Type} from here")
              : null);
        }

        break;
      }
      case WhileStatement s:
        CheckLoopBody(s, s.Body.Span.End, () =>
        {
          Expect(TypeSymbol.Bool, CheckExpression(s.Condition), s.Condition.Span);
          _loopBreaks.Push(null);
          var type = CheckNarrowed(Narrowings(s.Condition, whenTrue: true), s.Body.Span.End,
            () => CheckBlock(s.Body, valueUsed: false));
          _loopBreaks.Pop();
          return type;
        });
        break;
      case BreakStatement s:
        if (s.Value is not null)
        {
          var valueType = CheckExpression(s.Value);
          if (_loopBreaks.TryPeek(out var breaks))
          {
            breaks?.Add((valueType, s.Value.Span));
          }
        }

        break;
      case ContinueStatement:
        break;
      case ReturnStatement s:
      {
        var valueType = s.Value is null ? TypeSymbol.None : CheckExpression(s.Value, _returnType);
        if (_returnType is not null)
        {
          Expect(_returnType, valueType, s.Value?.Span ?? s.Span);
        }
        else
        {
          _inferredReturns?.Add((valueType, s.Value?.Span ?? s.Span));
        }

        break;
      }
    }
  }

  // The type every expression was found to have, as the last check of it
  // saw it (a loop's body is checked twice, the second time for real), for
  // the native backend, which needs a type for every value. Only kept when
  // asked for (RecordTypes): it made building a 75,000-line file about 15%
  // slower, which nothing else needs to pay.
  private readonly Dictionary<Expression, TypeSymbol> _expressionTypes = new(ReferenceEqualityComparer.Instance);

  internal bool RecordTypes { get; init; }

  internal IReadOnlyDictionary<Expression, TypeSymbol> ExpressionTypes => _expressionTypes;

  // Each top-level function's signature with its type parameters kept, for
  // the native backend, which compiles a copy per set of types it is used
  // with.
  private readonly Dictionary<FunctionDeclaration, FunctionTypeSymbol> _functionSignatures = [];

  internal IReadOnlyDictionary<FunctionDeclaration, FunctionTypeSymbol> FunctionSignatures => _functionSignatures;

  // The same for local functions, kept apart: a local function is a value
  // of its block, never compiled on its own as a top-level one is.
  private readonly Dictionary<FunctionDeclaration, FunctionTypeSymbol> _localFunctionSignatures = [];

  internal IReadOnlyDictionary<FunctionDeclaration, FunctionTypeSymbol> LocalFunctionSignatures =>
    _localFunctionSignatures;

  // The native (or the standard library's Fors function) each call goes
  // to, as the shape of its declaration it used, for the native backend.
  private readonly Dictionary<CallExpression, NativeFunctionDeclaration> _nativeTargets =
    new(ReferenceEqualityComparer.Instance);

  internal IReadOnlyDictionary<CallExpression, NativeFunctionDeclaration> NativeTargets => _nativeTargets;

  // A native (or a standard library Fors function) used as a value
  // (`xs >> map(print)`, `["a": length]`): the shape it is used as, for
  // the native backend, which wraps it in a function of that type.
  private readonly Dictionary<Expression, NativeFunctionDeclaration> _nativeValues =
    new(ReferenceEqualityComparer.Instance);

  internal IReadOnlyDictionary<Expression, NativeFunctionDeclaration> NativeValues => _nativeValues;

  // A native used as a value where a function type is expected: the shape
  // whose parameters fit, with its type parameters taken from that type,
  // so `xs >> map(print)` passes a `fn(int): none`. Anywhere else, or when
  // no shape fits, it keeps the type it has as a name.
  private TypeSymbol CheckNativeValue(Expression expression, Variable native, FunctionTypeSymbol expected)
  {
    var type = CheckExpression(expression);
    var shapes = native.Shapes!;
    var index = PickShape(shapes, expected.Parameters);
    if (index < 0 || shapes[index].Parameters.Count != expected.Parameters.Count)
    {
      return type;
    }

    var shape = shapes[index];
    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < shape.Parameters.Count; i++)
    {
      Unify(shape.Parameters[i], expected.Parameters[i], bindings);
    }

    var instantiated = TypeSymbol.Substitute(shape, bindings);
    if (!TypeSymbol.IsAssignable(expected, instantiated))
    {
      return type;
    }

    _nativeValues[expression] = native.Declarations![index];
    return instantiated;
  }

  // A function's type as a value where nothing says which types it is used
  // with: a generic one (a native of one shape, or one of the program's)
  // with a fresh hole for each type parameter, so how the value is used
  // tells them (`print -> p`, then `"hi" >> p` makes `p` a fn(string): none),
  // as a generic call's are; any other as it is.
  private TypeSymbol ValueType(Variable variable)
  {
    var signature = variable.Shapes is [var shape] ? shape : variable.Function is not null ? variable.Signature : null;
    return signature is not null && TypeParametersIn(signature).Any()
      ? TypeSymbol.Substitute(signature, WithHoles([], signature))
      : variable.Type;
  }

  // One of the program's generic functions used as a value where a
  // function type is expected (`xs >> map(first)`): its type parameters
  // taken from that type, for the native backend, which compiles the copy
  // for those types.
  private readonly Dictionary<Expression, FunctionDeclaration> _genericFunctionValues =
    new(ReferenceEqualityComparer.Instance);

  internal IReadOnlyDictionary<Expression, FunctionDeclaration> GenericFunctionValues => _genericFunctionValues;

  private TypeSymbol CheckGenericFunctionValue(NameExpression e, Variable function, FunctionTypeSymbol expected)
  {
    var type = CheckExpression(e);
    var signature = function.Signature!;
    if (signature.Parameters.Count != expected.Parameters.Count)
    {
      return type;
    }

    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < signature.Parameters.Count; i++)
    {
      Unify(signature.Parameters[i], expected.Parameters[i], bindings);
    }

    var instantiated = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, bindings);
    if (!TypeSymbol.IsAssignable(expected, instantiated))
    {
      return type;
    }

    _genericFunctionValues[e] = function.Function!;
    return instantiated;
  }

  // The function (of this file, or of a module it uses) each call of one
  // goes to, for the native backend.
  private readonly Dictionary<CallExpression, FunctionDeclaration> _functionTargets =
    new(ReferenceEqualityComparer.Instance);

  // (a function worked out in place being its expansion)
  internal IReadOnlyDictionary<CallExpression, FunctionDeclaration> FunctionTargets =>
    _functionTargets.ToDictionary(t => t.Key, t => AsCompiled(t.Value),
      (IEqualityComparer<CallExpression>)ReferenceEqualityComparer.Instance);

  // Where each name used is declared, by the span of the use, for the
  // native backend (a module's value read from another file).
  internal IReadOnlyDictionary<Span, Span> UseDefinitions =>
    _symbols.Where(s => s.Span != s.Definition).GroupBy(s => s.Span).ToDictionary(g => g.Key, g => g.Last().Definition);

  // This file's program, as checked.
  // The program as checked, with the copies made of functions reading their
  // type while compiling (see TypeChecker.Comptime), for the compilers.
  // A function read only in its copies keeps an empty body, which would
  // mean nothing compiled as written.
  internal ProgramNode Program => _comptimeFunctions.Count == 0 && _copyUses.Count == 0 && _reflectingDefaults.Count == 0
                                  && ReferenceEquals(_topLevel, _program.Statements)
    ? _program
    : _program with
    {
      Uses = [.. _program.Uses, .. _copyUses],
      Statements = _topLevel,
      Traits =
      [
        .. _program.Traits.Select(t => t with
        {
          Functions =
          [
            .. t.Functions.Select(f => f.Default is { } body && _reflectingDefaults.Contains(body)
              ? f with { Default = Emptied(body) }
              : f),
          ],
        }),
      ],
      Functions =
      [
        .. _program.Functions.Select(f =>
          _inPlace.Contains(f) ? AsCompiled(f) : _comptimeFunctions.Contains(f) ? Emptied(f) : f),
        .. Copies,
      ],
    };

  // The type of each name where it is declared (a bind, a parameter, a
  // loop's variable, a pattern's name, a function), by the span of the name
  // there, for the native backend.
  internal IReadOnlyDictionary<Span, TypeSymbol> DeclaredTypes =>
    _symbols.Where(s => s.Span == s.Definition).GroupBy(s => s.Span).ToDictionary(g => g.Key, g => g.Last().Type);

  // What every expression's check gives goes through here: with what has
  // been inferred so far put in (and an optional of a type still being
  // inferred free, as `unknown?` is `unknown`), and recorded when asked.
  [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
  // The type is recorded as it is, holes and all, and resolved at the end
  // (ResolveRecords): resolving it now would make a `none -> mut best` that
  // nothing has assigned yet an open hole, which a later `5 => best` would
  // make an int rather than an int?.
  private TypeSymbol Recorded(Expression expression, TypeSymbol type)
  {
    if (expression is ForExpression)
    {
      _forValues.Add(expression.Span);
    }

    if (RecordTypes)
    {
      _expressionTypes[expression] = type;
    }

    return Resolve(type);
  }

  private TypeSymbol CheckExpression(Expression expression) => Recorded(expression, CheckUnrecorded(expression));

  private TypeSymbol CheckUnrecorded(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression:
        return TypeSymbol.Int;
      case FloatLiteralExpression:
        return TypeSymbol.Float;
      case StringLiteralExpression:
        return TypeSymbol.String;
      case InterpolatedStringExpression e:
        // Any value can be shown, as print shows it.
        foreach (var part in e.Parts)
        {
          CheckExpression(part);
        }

        return TypeSymbol.String;
      case BoolLiteralExpression:
        return TypeSymbol.Bool;
      case NoneLiteralExpression:
        return TypeSymbol.None;
      case NameExpression e:
      {
        if (Lookup(e.Name) is not { } variable)
        {
          if (FindCase(e.Name) is { } info)
          {
            return CheckCaseName(info, e.Span, null);
          }

          // the compiler, which reports names that aren't there, only sees a
          // reflecting function's copies
          if (_inReflectingBody && !_typeParameters.Contains(e.Name) && TypeNamed(e) is null && TraitNamed(e) is null
              && !_moduleAliases.ContainsKey(e.Name) && e.Name != Runtime.Modules.Root)
          {
            _diagnostics.Report($"'{e.Name}' is not defined", e.Span);
          }

          return TypeSymbol.Unknown;
        }

        if (IsFreeForType(e.Name) && FindCase(e.Name) is { } shadowing)
        {
          return CheckCaseName(shadowing, e.Span, null);
        }

        ReportIfNotComptime(e.Name, variable, e.Span);
        RecordGlobalRead(e.Name, variable, e.Span);
        if (_listsFromFor.Contains(variable.NarrowedFrom ?? variable))
        {
          _forValues.Add(e.Span);
        }

        if (variable.TraitFunction is { } traitFunction && !ReferenceEquals(expression, _callee))
        {
          return CheckTraitFunctionValue(e, variable, traitFunction, null);
        }

        if (!ReferenceEquals(expression, _callee))
        {
          ReportIfOnlyCallable(variable, e.Name, e.Span);
        }

        _reads.Add(variable.NarrowedFrom ?? variable);
        if (variable.Kind == SymbolKind.Function)
        {
          RecordFunctionRead(variable);
        }
        if (_useNames.ContainsKey(e.Name) && Globals.TryGetValue(e.Name, out var global)
            && ReferenceEquals(global, variable))
        {
          _usedUseNames.Add(e.Name);
        }

        if (variable.Declarations is not null)
        {
          _nativeNames.Add(e.Span);
          if (!ReferenceEquals(expression, _callee))
          {
            _nativeValues[e] = variable.Declarations[0];
          }
        }

        if (variable.Function is { TypeParameters.Count: > 0 } generic && !ReferenceEquals(expression, _callee))
        {
          _genericFunctionValues[e] = generic;
        }

        Record(e.Span, e.Name, variable);
        return ReferenceEquals(expression, _callee) ? variable.Type : ValueType(variable);
      }
      case ParenthesizedExpression e:
        return CheckExpression(e.Inner);
      case BinaryExpression e:
        return CheckBinary(e);
      case UnaryExpression e:
        return CheckUnary(e);
      case RangeExpression e:
        Expect(TypeSymbol.Int, CheckExpression(e.Start), e.Start.Span);
        Expect(TypeSymbol.Int, CheckExpression(e.End), e.End.Span);
        return TypeSymbol.Range;
      case EndlessRangeExpression e:
        Expect(TypeSymbol.Int, CheckExpression(e.Start), e.Start.Span);
        return SeqDefinition is { } seq ? new StructTypeSymbol(seq, [TypeSymbol.Int]) : TypeSymbol.Unknown;
      case ComptimeExpression e:
        return CheckComptime(e);
      case SpreadExpression e:
        _diagnostics.Report("a spread ('..x') only goes among a struct's fields when making one", e.Span,
          hint: "write it as Point(..p, x: 1)");
        CheckExpression(e.Value);
        return TypeSymbol.Unknown;
      case ListLiteralExpression e:
        return CheckList(e);
      case MapLiteralExpression e:
        return CheckMap(e);
      case CallExpression e:
      {
        var callType = CheckCall(e);
        if (e.IsPiped)
        {
          RecordStage(e.Span, callType);
        }

        return callType;
      }
      case FieldExpression e when CaseNamed(e) is { } info:
        return CheckCaseName(info, CalleeNameSpan(e) ?? e.Span, null);
      case MatchExpression e:
        return CheckMatch(e, null);
      case FieldExpression e:
      {
        if (CalleeName(e) is { } name && _moduleNatives.TryGetValue(ResolveAlias(name), out var found))
        {
          // A module's own member (not a native) is a symbol for hover and
          // go-to-definition, at its name.
          if (CalleeNameSpan(e) is { } memberSpan)
          {
            Record(memberSpan, e.Name, found);
            if (found.Declarations is not null)
            {
              _nativeNames.Add(memberSpan);
            }
          }

          if (!ReferenceEquals(expression, _callee) && found.TraitFunction is { } traitFunction)
          {
            return CheckTraitFunctionValue(e, e.Name, CalleeNameSpan(e) ?? e.Span, found, traitFunction, null);
          }

          if (!ReferenceEquals(expression, _callee))
          {
            ReportIfOnlyCallable(found, name, e.Span);
            if (found.Declarations is { } declarations)
            {
              _nativeValues[e] = declarations[0];
            }

            return ValueType(found);
          }

          return found.Type;
        }

        var fieldType = CheckFieldAccess(e);
        _fieldTypes[e] = fieldType;
        return NarrowedPathType(e) ?? fieldType;
      }
      case IfExpression e:
        return CheckIf(e);
      case BlockExpression e:
        return CheckBlock(e);
      case ForExpression e:
      {
        var iterableType = CheckExpression(e.Iterable);
        TypeSymbol itemType;
        if (ReceiverItem(iterableType) is { } message)
        {
          // a channel's messages, read as `std.tasks.messages(receiver)`
          // reads them, until the channel is closed and empty
          var at = Generated(e.Iterable.Span.End);
          var path = new FieldExpression(
            new FieldExpression(new NameExpression(Runtime.Modules.Root, at), "tasks", at), "messages", at);
          var rewritten = e with { Iterable = new CallExpression(path, [e.Iterable], at) };
          CheckExpression(rewritten.Iterable);
          ForRewrites.Set(e, rewritten);
          _seqLoops.Add(rewritten);
          itemType = message;
        }
        else
        {
          itemType = ItemType(iterableType, e.Iterable.Span);
          if (iterableType is StructTypeSymbol { Definition: var definition } && definition == SeqDefinition)
          {
            _seqLoops.Add(e);
          }
        }

        var breaks = new List<(TypeSymbol Type, Span Span)>();
        _loopBreaks.Push(breaks);
        var bodyType = CheckLoopBody(e.Body, e.Body.Span.End,
          () => CheckInScope(e.Variable, e.VariableSpan, itemType, e.Body, e.Pattern));
        _loopBreaks.Pop();
        var forType = new ListTypeSymbol(ForItemType(bodyType, ValueSpan(e.Body), breaks));
        RecordStage(e.Span, forType);
        if (ForRewrites.Of(e) is var compiled && !ReferenceEquals(compiled, e))
        {
          Recorded(compiled, forType);
        }

        return forType;
      }
      case ThenExpression e:
      {
        var thenType = CheckInScope(e.Variable, e.VariableSpan, CheckExpression(e.Value), e.Body, e.Pattern);
        RecordStage(e.Span, thenType);
        return thenType;
      }
      case LambdaExpression e:
        return CheckLambda(e, null);
      case OptionalPipeExpression e:
        return CheckOptionalPipe(e);
      case PlaceholderPipeExpression e:
      {
        // The stage sees the value wherever `_` stands.
        _pipedValueTypes.Push(CheckExpression(e.Value));
        var stageType = CheckExpression(e.Stage);
        _pipedValueTypes.Pop();
        return stageType;
      }
      case WithExpression e:
        return CheckWith(e);
      case NamedArgumentExpression e:
        _diagnostics.Report("a named argument creates a struct: only a struct takes one", e.NameSpan);
        return CheckExpression(e.Value);
      case JumpExpression e:
        CheckStatement(e.Jump);
        return TypeSymbol.Never;
      case TryExpression e:
        return CheckTry(e);
      case PipedValueExpression:
        return _pipedValueTypes.TryPeek(out var piped) ? piped : TypeSymbol.Unknown;
      case TupleExpression e:
        return new TupleTypeSymbol([.. e.Elements.Select(CheckExpression)]);
      case FanOutExpression e:
      {
        // Each stage sees the value, as a `_` stage does.
        _pipedValueTypes.Push(CheckExpression(e.Value));
        var stageTypes = e.Stages.Select(CheckExpression).ToList();
        _pipedValueTypes.Pop();
        var fanType = new TupleTypeSymbol(stageTypes);
        RecordStage(e.Span, fanType);
        return fanType;
      }
      default:
        return TypeSymbol.Unknown;
    }
  }

  // Checks an expression whose type the context already knows, which a
  // lambda (also in parentheses or at the end of a block) uses for what it
  // leaves out. Anything else is checked as usual.
  private TypeSymbol CheckExpression(Expression expression, TypeSymbol? expected)
  {
    // The parser bounds a tree's depth; on a small stack, this stops first
    // (see Pipeline.TooDeep).
    System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
    return Recorded(expression, expression switch
    {
      _ when expected is null => CheckExpression(expression),
      NameExpression or FieldExpression when expected is FunctionTypeSymbol wanted
                                             && !ReferenceEquals(expression, _callee)
                                             && NativeOf(expression) is { Shapes: not null, Declarations: not null } native =>
        CheckNativeValue(expression, native, wanted),
      NameExpression e when expected is FunctionTypeSymbol wanted && !ReferenceEquals(expression, _callee)
                            && Lookup(e.Name) is { Function.TypeParameters.Count: > 0, Signature: not null } function =>
        CheckGenericFunctionValue(e, function, wanted),
      // where an optional function goes, too: `done: (fn(string): M)? = none`
      LambdaExpression e => CheckLambda(e, expected as FunctionTypeSymbol ?? (expected as OptionalTypeSymbol)?.Inner as FunctionTypeSymbol),
      EndlessRangeExpression e when expected == TypeSymbol.Range => CheckOpenRange(e),
      MatchExpression e => CheckMatch(e, expected),
      CallExpression e when CaseCreatedBy(e) is { } info => CaseCreationStage(e, info, expected),
      NameExpression e when CaseNamed(e) is { } info => CheckCaseName(info, e.Span, expected),
      NameExpression e when Lookup(e.Name) is { TraitFunction: { } info } variable =>
        CheckTraitFunctionValue(e, variable, info, expected),
      FieldExpression e when !ReferenceEquals(expression, _callee) && TraitFunctionAt(e) is var (variable, info) =>
        CheckTraitFunctionValue(e, e.Name, CalleeNameSpan(e) ?? e.Span, variable, info, expected),
      CallExpression e => CheckCallExpected(e, expected),
      ParenthesizedExpression e => CheckExpression(e.Inner, expected),
      BlockExpression e => CheckBlock(e, expected),
      // each branch gets the type wanted, as a block's last value does
      IfExpression { Else: not null } e => CheckIf(e, expected),
      // `from_json(j, p)?` where a T is wanted: the call is a Result of T
      // (or a T? in a function giving an optional)
      TryExpression e => CheckTry(e, TryWanted(expected)),
      // Each item gets its own expected type, so a lambda in a tuple is inferred.
      // a list's or map's items get the item type expected, so a lambda
      // among them takes its types from it
      ListLiteralExpression e when Unwrapped(expected) is ListTypeSymbol list => CheckList(e, list.Element),
      BinaryExpression { Operator: BinaryOperator.Concat } e when Unwrapped(expected) is ListTypeSymbol =>
        CheckBinary(e, Unwrapped(expected)),
      MapLiteralExpression e when Unwrapped(expected) is MapTypeSymbol map => CheckMap(e, map),
      TupleExpression e when expected is TupleTypeSymbol t && t.Elements.Count == e.Elements.Count =>
        new TupleTypeSymbol([.. e.Elements.Select((element, i) => CheckExpression(element, t.Elements[i]))]),
      _ => CheckExpression(expression),
    });
  }

  // A lambda's parameter types come from where it is used (`xs >> map(fn(x)
  // { … })` takes x's type from map's parameter), and its return type, when
  // left out, from its body and its returns.
  private FunctionTypeSymbol CheckLambda(LambdaExpression e, FunctionTypeSymbol? expected)
  {
    CheckParameterAttributes(e.Parameters);
    if (expected is not null && expected.Parameters.Count != e.Parameters.Count)
    {
      expected = null;
    }

    var parameterTypes = new List<TypeSymbol>();
    for (var i = 0; i < e.Parameters.Count; i++)
    {
      var parameter = e.Parameters[i];
      if (parameter.Type is not InferredType)
      {
        MarkTypeNames(parameter.Type);
        parameterTypes.Add(BodyType(parameter.Type));
        continue;
      }

      var fromContext = expected?.Parameters[i];
      // a reflecting body as written: what its reflection takes is only
      // known in each copy (std.reflect.make's function is written out there)
      if (fromContext == TypeSymbol.Unknown && _inReflectingBody)
      {
        parameterTypes.Add(TypeSymbol.Unknown);
        continue;
      }

      if (fromContext is null || fromContext == TypeSymbol.Unknown)
      {
        _diagnostics.Report($"can't infer the type of '{parameter.Shown}'", ParameterNameSpan(parameter),
          hint: $"write it as '{parameter.Shown}: type'");
        fromContext = TypeSymbol.Unknown;
      }

      parameterTypes.Add(fromContext);
    }

    MarkTypeNames(e.ReturnType);
    var declared = e.ReturnType is null
      ? null
      : BodyType(e.ReturnType);
    // without its own, the return type wanted where the lambda stands guides
    // its body, so a lambda it ends with takes its types from it:
    // `on_input(fn(typed) { fn(m) { m with(draft: typed) } })`
    var wanted = expected?.ReturnType is { } r && r != TypeSymbol.Unknown ? r : null;
    if (ReferenceEquals(e, _inlinedLambda))
    {
      _inlinedLambda = null;
      return new FunctionTypeSymbol(parameterTypes, CheckInlinedBody(e.Parameters, parameterTypes, e.Body));
    }

    var returnType = CheckFunctionBody(e.Parameters, parameterTypes, declared, e.Body, e.ReturnType, "the lambda",
      wanted);
    return new FunctionTypeSymbol(parameterTypes, returnType);
  }

  // A lambda std.reflect writes out in place: its parameters are locals,
  // and its returns, `?`s and breaks belong to what is around it.
  private LambdaExpression? _inlinedLambda;

  private TypeSymbol CheckInlinedBody(IReadOnlyList<ParameterDeclaration> parameters,
    IReadOnlyList<TypeSymbol> parameterTypes, BlockExpression body)
  {
    var scope = new Dictionary<string, Variable>();
    for (var i = 0; i < parameters.Count; i++)
    {
      var nameSpan = ParameterNameSpan(parameters[i]);
      var variable = new Variable(parameterTypes[i], false, SymbolKind.Parameter, nameSpan);
      scope[parameters[i].Name] = variable;
      Record(nameSpan, parameters[i].Name, variable);
      _reads.Add(variable);
    }

    PushScope(scope, body.Span.End);
    var bodyType = CheckExpression(body);
    PopScope();
    return bodyType;
  }

  // The type the argument at `index` is expected to have, from the shape
  // or signature the call uses, with what the arguments before it give its
  // type parameters; null when it isn't known yet. A type parameter of the
  // callee that they don't tell is one of the call's holes (`holes`, made
  // as needed), so a lambda's body can still tell it:
  // `counter >> tasks.ask(fn(reply) { Count(reply: reply) })` learns `T`
  // from the case `reply` goes into. What the arguments leave open, the
  // type wanted where the call stands may tell (`wanted`): in a view
  // returning `Html[Model]`, `div([on_click(fn(m) { … })])` gives the lambda
  // a Model.
  private TypeSymbol? ExpectedArgument(Variable? callee, TypeSymbol calleeType,
    IReadOnlyList<TypeSymbol> before, int index, int count, Dictionary<string, TypeSymbol> holes,
    TypeSymbol? wanted)
  {
    FunctionTypeSymbol? signature = null;
    // the type parameters that are the callee's own to infer (a local
    // function's signature may also hold those of the function around it)
    IReadOnlyCollection<string> own = [];
    if (callee is { Shapes: { Count: > 0 } shapes })
    {
      var shape = shapes.Count == 1 ? 0
        : before.Count == 0 || before[0] == TypeSymbol.Unknown ? -1
        : PickShape(shapes, before);
      signature = shape < 0 ? null : shapes[shape];
      own = signature is null ? [] : [.. TypeParametersIn(signature)];
    }
    else if (callee is { Function: { } function, Signature: { } declared })
    {
      signature = declared;
      own = TypeParameterNames(function.TypeParameters);
    }
    else if (calleeType is FunctionTypeSymbol c)
    {
      signature = c;
    }

    if (signature is null || signature.Parameters.Count != count)
    {
      return null;
    }

    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < before.Count; i++)
    {
      Unify(signature.Parameters[i], before[i], bindings);
    }

    if (wanted is not null)
    {
      Unify(signature.ReturnType, wanted, bindings);
    }

    foreach (var name in TypeParametersIn(signature.Parameters[index]))
    {
      if (own.Contains(name) && !bindings.ContainsKey(name))
      {
        bindings[name] = holes.TryGetValue(name, out var hole) ? hole : holes[name] = NewHole();
      }
    }

    return TypeSymbol.Substitute(signature.Parameters[index], bindings);
  }

  private TypeSymbol CaseCreationStage(CallExpression e, EnumCaseInfo info, TypeSymbol? expected)
  {
    var type = CheckCaseCreation(e, info, expected);
    if (e.IsPiped)
    {
      RecordStage(e.Span, type);
    }

    return type;
  }

  // A call where a type is expected: a trait's function may take its Self
  // from it (`zero() -> total: int`).
  private TypeSymbol CheckCallExpected(CallExpression e, TypeSymbol expected)
  {
    var callType = CheckCall(e, expected);
    if (e.IsPiped)
    {
      RecordStage(e.Span, callType);
    }

    return callType;
  }

  private TypeSymbol CheckCall(CallExpression e, TypeSymbol? expected = null)
  {
    var before = _diagnostics.Count;
    var type = CheckCallOf(e, expected);
    // a call that doesn't fit the file's own function may have meant the
    // built-in it replaces
    if (e.Callee is NameExpression { Name: var name } && _replacedBuiltins.Contains(name))
    {
      _diagnostics.NoteFrom(before, $"'{name}' here is the file's own function, which replaces the built-in {name}");
    }

    return type;
  }

  private TypeSymbol CheckCallOf(CallExpression e, TypeSymbol? expected)
  {
    if (CheckedProbe(e))
    {
      return TypeSymbol.Unknown;
    }

    // worked out in a copy made for a type, never left for the program
    if (ReflectMember(e.Callee) is { } member && !_inReflectingBody)
    {
      _diagnostics.Report($"std.reflect.{member} works only while compiling", e.Span,
        hint: "use it in a function, where it is worked out while compiling: std.reflect.fields(T)");
    }

    if (CaseCreatedBy(e) is { } info)
    {
      return CheckCaseCreation(e, info, null);
    }

    if (StructCreatedBy(e) is { } structType)
    {
      return CheckStructCreation(e, structType, expected);
    }

    // A lambda called on the spot (`fn(n) { … }(x)`) takes its parameter
    // types from the arguments, so they are checked first.
    if (Unparenthesized(e.Callee) is LambdaExpression immediate)
    {
      var immediateArguments = e.Arguments.Select(CheckExpression).ToList();
      var lambdaType = CheckExpression(e.Callee,
        new FunctionTypeSymbol(immediateArguments, TypeSymbol.Unknown));
      return CheckCallTo(e, lambdaType, null, immediateArguments);
    }

    // `(show)(1)` calls what `show(1)` does.
    var outerCallee = _callee;
    _callee = Unparenthesized(e.Callee);
    var calleeType = CheckExpression(e.Callee);
    _callee = outerCallee;
    var callee = NativeOf(Unparenthesized(e.Callee));
    RecordTaskStart(e, callee);

    // In order, so a lambda argument knows what the ones before it decided.
    var argumentTypes = new List<TypeSymbol>();
    var holes = new Dictionary<string, TypeSymbol>();
    foreach (var argument in e.Arguments)
    {
      // A lambda, a case or a built-in used as a function, or a tuple
      // holding either takes its types from here, and `a..` is a range
      // without an end where a range is wanted (`slice(2..)`).
      // (In parentheses too, which pass an expected type on.)
      var bare = Unparenthesized(argument);
      var argumentExpected = bare is LambdaExpression or TupleExpression or EndlessRangeExpression
                             || CaseNamed(bare) is { Types.Count: > 0 }
                             || (bare is NameExpression n && Lookup(n.Name) is { TraitFunction: not null })
                             || (bare is FieldExpression path && TraitFunctionAt(path) is not null)
                             || (bare is NameExpression or FieldExpression
                                 && NativeOf(bare) is { Shapes: not null, Declarations: not null })
                             || (bare is NameExpression g && Lookup(g.Name) is { Function.TypeParameters.Count: > 0 })
                             // these pass it on to what they hold: a lambda in
                             // a list, or in a call's arguments
                             || bare is ListLiteralExpression or MapLiteralExpression or CallExpression
                               or IfExpression { Else: not null }
        ? ExpectedArgument(callee, calleeType, argumentTypes, argumentTypes.Count, e.Arguments.Count, holes, expected)
        : null;
      // the function std.reflect.make, call and each_case are given is
      // written out in place in each copy, so its `return` and `?` leave
      // the function around it, and as written it is checked so
      if (_inReflectingBody && bare is LambdaExpression inlined
          && ReflectMember(e.Callee) is "make" or "call" or "each_case")
      {
        _inlinedLambda = inlined;
      }

      var argumentType = CheckExpression(argument, argumentExpected);
      if (Resolve(argumentType) == TypeSymbol.Range
          && RangeAsList(callee, calleeType, argumentTypes, e.Arguments.Count))
      {
        _rangeLists.Add(argument);
        argumentType = new ListTypeSymbol(TypeSymbol.Int);
        if (RecordTypes)
        {
          _expressionTypes[argument] = argumentType;
        }
      }

      argumentTypes.Add(argumentType);
    }

    return CheckCallTo(e, calleeType, callee, argumentTypes, expected);
  }

  // The ranges given where a list of ints is wanted, `0..6 >>
  // std.lists.find(…)`, which the compilers turn into the list of their ints.
  private readonly HashSet<Expression> _rangeLists = new(ReferenceEqualityComparer.Instance);

  internal IReadOnlySet<Expression> RangeLists => _rangeLists;

  // Whether the next argument (after `before`), a range, goes where the
  // callee wants a list whose items an int fits: then it is taken as the
  // list of its ints. Not where a shape of the callee takes a range itself
  // (`get`, `length`, `has`).
  private bool RangeAsList(Variable? callee, TypeSymbol calleeType, IReadOnlyList<TypeSymbol> before, int count)
  {
    var index = before.Count;
    FunctionTypeSymbol? signature = null;
    if (callee is { Shapes: { Count: > 0 } shapes })
    {
      var shape = shapes.Count == 1 ? 0
        : index > 0 ? PickShape(shapes, before)
        : PickShape(shapes, [TypeSymbol.Range]) >= 0 ? -1
        : PickShape(shapes, [new ListTypeSymbol(TypeSymbol.Int)]);
      signature = shape < 0 ? null : shapes[shape];
    }
    else if (callee is { Function: not null, Signature: { } declared })
    {
      signature = declared;
    }
    else if (calleeType is FunctionTypeSymbol c)
    {
      signature = c;
    }

    if (signature is null || signature.Parameters.Count != count)
    {
      return false;
    }

    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < index; i++)
    {
      Unify(signature.Parameters[i], before[i], bindings);
    }

    return Resolve(TypeSymbol.Substitute(signature.Parameters[index], bindings)) is ListTypeSymbol list
           && TypeSymbol.IsAssignable(list.Element, TypeSymbol.Int);
  }

  // The type of the value a `?>>` stage is checked with, innermost last.
  private readonly Stack<TypeSymbol> _pipedValueTypes = new();

  // `value ?>> stage`: the stage sees the value without its none, and the
  // result is optional, since a none value skips the stage.
  private TypeSymbol CheckOptionalPipe(OptionalPipeExpression e)
  {
    var valueType = Seen(CheckExpression(e.Value));
    if (IsPreludeResult(valueType))
    {
      return CheckResultPipe(e, (EnumTypeSymbol)valueType);
    }

    var inner = valueType switch
    {
      OptionalTypeSymbol optional => optional.Inner,
      _ when valueType == TypeSymbol.None => TypeSymbol.Never,
      _ => valueType,
    };

    if (valueType is not (OptionalTypeSymbol or TypeParameterSymbol) && valueType != TypeSymbol.None
        && valueType != TypeSymbol.Unknown && valueType != TypeSymbol.Never)
    {
      Warn("'?>>' is not needed: the value is never none", e.Stage.Span, notes: ["write '>>' instead"]);
    }

    _pipedValueTypes.Push(inner);
    var stageType = CheckExpression(e.Stage);
    _pipedValueTypes.Pop();

    var result = valueType == TypeSymbol.None ? TypeSymbol.None
      : valueType == TypeSymbol.Unknown ? TypeSymbol.Unknown
      // a type parameter may stand for an optional type, whose none skips
      // the stage
      : valueType is OptionalTypeSymbol or TypeParameterSymbol ? TypeSymbol.Optional(stageType)
      : stageType;

    // The stage's own type hint becomes the whole's.
    if (_stages.Count > 0 && _stages[^1].End == e.Stage.Span.End)
    {
      _stages[^1] = _stages[^1] with { Type = result };
    }

    return result;
  }

  private static Expression Unparenthesized(Expression expression) =>
    expression is ParenthesizedExpression p ? Unparenthesized(p.Inner) : expression;

  private TypeSymbol CheckCallTo(CallExpression e, TypeSymbol calleeType, Variable? callee,
    List<TypeSymbol> argumentTypes, TypeSymbol? expected = null)
  {
    if (callee is { TraitFunction: { } traitFunction })
    {
      return CheckTraitCall(e, callee, traitFunction, argumentTypes, expected);
    }

    // A todo is unfinished code: a warning, so it is easy to find before it
    // stops the program.
    if (_todo is not null && ReferenceEquals(callee, _todo))
    {
      var what = e.Arguments is [StringLiteralExpression message] ? $": {message.Value}" : "";
      Warn($"not implemented yet{what}", CalleeNameSpan(e.Callee) ?? e.Span);
    }

    if (callee is { Shapes: { Count: > 0 } siteShapes, Declarations: { } siteDeclarations }
        && CalleeNameSpan(e.Callee) is { } siteSpan)
    {
      _nativeCallSites.Add(new CheckedNativeCallSite(siteSpan, siteDeclarations, siteShapes, argumentTypes));
    }
    else if (callee is { Function: { } function, Signature: { } siteSignature }
             && CalleeNameSpan(e.Callee) is { } functionSpan)
    {
      _functionCallSites.Add(new CheckedFunctionCallSite(functionSpan, function, siteSignature, argumentTypes));
    }

    // With several shapes and an unknown first argument, any shape could be
    // the one, so none is picked: the erased type checks nothing it can't be
    // sure of and gives the return type the shapes agree on.
    if (callee is { Shapes: { Count: > 0 } shapes } native
        && shapes[0].Parameters.Count == e.Arguments.Count
        && (shapes.Count == 1 || argumentTypes.Count == 0 || argumentTypes[0] != TypeSymbol.Unknown))
    {
      return CheckNativeCall(e, native, argumentTypes);
    }

    if (callee is { Function: { } declaration, Signature: { } signature })
    {
      return CheckFunctionCall(e, declaration, signature, argumentTypes, expected);
    }

    if (calleeType is FunctionTypeSymbol c)
    {
      var calleeName = CalleeName(e.Callee);
      if (e.Arguments.Count != c.Parameters.Count)
      {
        var argText = c.Parameters.Count == 1 ? "argument" : "arguments";
        var name = calleeName is null ? "this function" : $"'{calleeName}'";
        _diagnostics.Report($"{name} takes {c.Parameters.Count} {argText}, got {e.Arguments.Count}", e.Span);
      }
      else
      {
        for (var i = 0; i < e.Arguments.Count; i++)
        {
          Expect(c.Parameters[i], argumentTypes[i], e.Arguments[i].Span);
        }
      }

      return c.ReturnType;
    }

    if (calleeType == TypeSymbol.Unknown || calleeType == TypeSymbol.Never)
    {
      return TypeSymbol.Unknown;
    }

    _diagnostics.Report($"expected function, found {calleeType}", e.Callee.Span);
    return TypeSymbol.Unknown;
  }

  // A call to one of the program's own functions: its type parameters are
  // worked out from the arguments, as for a native with one shape, and one
  // nothing pins down is unknown in the result.
  private TypeSymbol CheckFunctionCall(CallExpression e, FunctionDeclaration function, FunctionTypeSymbol signature,
    List<TypeSymbol> argumentTypes, TypeSymbol? expected = null)
  {
    _functionTargets[e] = function;
    if (e.Arguments.Count != signature.Parameters.Count)
    {
      var argText = signature.Parameters.Count == 1 ? "argument" : "arguments";
      _diagnostics.Report(
        $"'{CalleeName(e.Callee)}' takes {signature.Parameters.Count} {argText}, got {e.Arguments.Count}", e.Span,
        related: [new DiagnosticLabel(function.NameSpan, $"'{function.Name}' is declared here")]);
      return TypeSymbol.Substitute(signature.ReturnType, NoBindings);
    }

    // A local function's signature may hold the type parameters of the
    // function around it, which stand for one type throughout its body: a
    // call can't decide them (`fn g(a: T)` called as `g("s")`). Its own are
    // the callee's to infer.
    var bindings = new Dictionary<string, TypeSymbol>();
    var own = FunctionTypeParameterNames(function);
    foreach (var name in _typeParameters.Where(n => !own.Contains(n)))
    {
      bindings[name] = new TypeParameterSymbol(name);
    }

    for (var i = 0; i < argumentTypes.Count; i++)
    {
      Unify(signature.Parameters[i], argumentTypes[i], bindings);
    }

    // a type given to `comptime t: type` is what `t` stands for
    for (var i = 0; i < function.Parameters.Count && i < e.Arguments.Count; i++)
    {
      if (TakesAType(function.Parameters[i]) && TypeArgument(e.Arguments[i]) is { } given)
      {
        bindings[function.Parameters[i].Name] = given;
      }
    }

    // What the arguments leave open, the type wanted where the call stands
    // may tell (`text >> json.decode -> user: Result[User, JsonError]`), as
    // it does for a trait's function such as zero().
    if (expected is not null)
    {
      Unify(signature.ReturnType, expected, bindings);
      // what a `_` stands for is the copy's to say, not the place's
      foreach (var name in bindings.Keys.Where(n => n.StartsWith(WorkedOutPrefix, StringComparison.Ordinal)).ToList())
      {
        bindings.Remove(name);
      }
    }

    var withHoles = WithHoles(bindings, signature);
    for (var i = 0; i < argumentTypes.Count; i++)
    {
      // a value piped in from a chain of stages is shown at the stage it
      // doesn't fit, not as the whole chain before it
      var argumentSpan = i == 0 && e.IsPiped && Unparenthesized(e.Arguments[0]) is CallExpression { IsPiped: true }
        ? StageSpan(e)
        : e.Arguments[i].Span;
      Expect(TypeSymbol.Substitute(signature.Parameters[i], withHoles), argumentTypes[i], argumentSpan,
        new DiagnosticLabel(ParameterNameSpan(function.Parameters[i]), $"'{function.Parameters[i].Shown}' is declared here"));
    }

    // with the holes, so a type parameter told only later (the flow binding
    // what the call gives) is still found (see RecordDictionaries); before
    // the copy is worked out, since a type missing a trait the function
    // needs would only fail again inside it
    var beforeTraits = _diagnostics.Count;
    RecordDictionaries(e, function, withHoles);
    var traitsFit = _diagnostics.Count == beforeTraits;

    if (traitsFit)
    {
      WorkOutReturnType(e, function, signature, withHoles);
    }

    if (CalleeNameSpan(e.Callee) is { } span)
    {
      _functionCalls.Add(new CheckedFunctionCall(span, function, signature, bindings));
    }

    if (traitsFit)
    {
      QueueComptimeCall(e, function, signature, withHoles);
    }

    return TypeSymbol.Substitute(signature.ReturnType, withHoles);
  }

  private TypeSymbol CheckNativeCall(CallExpression e, Variable native, List<TypeSymbol> argumentTypes)
  {
    var shapes = native.Shapes!;
    var index = PickShape(shapes, argumentTypes);
    if (index < 0)
    {
      _diagnostics.Report($"expected {FirstParameters(shapes)}, found {argumentTypes[0]}", e.Arguments[0].Span);
      return TypeSymbol.Unknown;
    }

    var shape = shapes[index];
    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < argumentTypes.Count; i++)
    {
      Unify(shape.Parameters[i], argumentTypes[i], bindings);
    }

    var withHoles = WithHoles(bindings, shape);
    for (var i = 0; i < argumentTypes.Count; i++)
    {
      Expect(TypeSymbol.Substitute(shape.Parameters[i], withHoles), argumentTypes[i], e.Arguments[i].Span);
    }

    if (native.Declarations is { } declarations && CalleeNameSpan(e.Callee) is { } span)
    {
      _nativeCalls.Add(new CheckedNativeCall(span, declarations[index], shape, bindings));
    }

    if (native.Declarations is { } targets)
    {
      _nativeTargets[e] = targets[index];
    }

    if (native.Declarations is { } shapeDeclarations)
    {
      RecordNativeDictionaries(e, shapeDeclarations[index], bindings);
    }

    return TypeSymbol.Substitute(shape.ReturnType, withHoles);
  }

  // The span of the name a callee ends in: the whole name, or the last part
  // of a path such as std.strings.split, so std and strings keep their own
  // hovers. A field's span ends with its name, on one line.
  private static Span? CalleeNameSpan(Expression callee)
  {
    switch (callee)
    {
      case NameExpression e:
        return e.Span;
      case FieldExpression { Name: not "" } e:
      {
        var end = e.Span.End;
        var length = e.Name.Length;
        return new Span(end with { Index = end.Index - length, Column = end.Column - length }, end);
      }
      default:
        return null;
    }
  }

  // The index of the first shape whose first parameter, with its type
  // parameters erased, fits the first argument, or -1 when none does.
  internal static int PickShape(IReadOnlyList<FunctionTypeSymbol> shapes, IReadOnlyList<TypeSymbol> argumentTypes)
  {
    if (argumentTypes.Count == 0)
    {
      return 0;
    }

    for (var i = 0; i < shapes.Count; i++)
    {
      // A shape taking nothing (`arguments()`) can't be told apart by a
      // first argument; its arity is checked on its own.
      if (shapes[i].Parameters.Count == 0
          || TypeSymbol.IsAssignable(TypeSymbol.Substitute(shapes[i].Parameters[0], NoBindings), argumentTypes[0]))
      {
        return i;
      }
    }

    return -1;
  }

  private static string FirstParameters(IReadOnlyList<FunctionTypeSymbol> shapes)
  {
    var names = shapes.Where(s => s.Parameters.Count > 0).Select(s => KindName(s.Parameters[0])).Distinct().ToList();
    return names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} or {names[^1]}";
  }

  private static string KindName(TypeSymbol type)
  {
    return type switch
    {
      ListTypeSymbol { Element: TypeParameterSymbol } => "list",
      SetTypeSymbol { Element: TypeParameterSymbol } => "set",
      MapTypeSymbol { Key: TypeParameterSymbol, Value: TypeParameterSymbol } => "map",
      FunctionTypeSymbol => "function",
      _ => type.ToString(),
    };
  }

  // The native a callee names, through scopes (so a local or a program's
  // function with a native's name is not one) or a module path.
  private Variable? NativeOf(Expression callee)
  {
    switch (callee)
    {
      case NameExpression e:
        return Lookup(e.Name);
      case FieldExpression e:
      {
        var calleeName = CalleeName(e);
        if (calleeName is null)
        {
          return null;
        }

        var name = ResolveAlias(calleeName);
        return _moduleNatives.GetValueOrDefault(name);
      }
      default:
        return null;
    }
  }

  // The type of a collection's items so far, joined with the next one's: a
  // none makes it optional (`[1, none]` is `[int?]`), and an item that fits
  // neither way is reported at the item.
  private TypeSymbol JoinOrReport(TypeSymbol sofar, TypeSymbol next, Span span)
  {
    if (JoinInferring(sofar, next) is { } joined)
    {
      return joined;
    }

    Expect(sofar, next, span);
    return sofar;
  }

  private static TypeSymbol Unwrapped(TypeSymbol type) => type is OptionalTypeSymbol optional ? optional.Inner : type;

  private TypeSymbol CheckMap(MapLiteralExpression e, MapTypeSymbol? expected = null)
  {
    if (e.Entries.Count == 0)
    {
      return new MapTypeSymbol(NewHole(), NewHole());
    }

    var keyType = TypeSymbol.Unknown;
    var valueType = TypeSymbol.Unknown;
    foreach (var entry in e.Entries)
    {
      var k = expected is null ? CheckExpression(entry.Key) : CheckExpression(entry.Key, expected.Key);
      var v = expected is null ? CheckExpression(entry.Value) : CheckExpression(entry.Value, expected.Value);

      keyType = JoinOrReport(keyType, k, entry.Key.Span);
      valueType = JoinOrReport(valueType, v, entry.Value.Span);
    }

    return new MapTypeSymbol(keyType, valueType);
  }

  private TypeSymbol CheckList(ListLiteralExpression e, TypeSymbol? expectedElement = null)
  {
    if (e.Elements.Count == 0)
    {
      return new ListTypeSymbol(NewHole());
    }

    var elementType = TypeSymbol.Unknown;
    foreach (var element in e.Elements)
    {
      var t = expectedElement is null ? CheckExpression(element) : CheckExpression(element, expectedElement);
      elementType = JoinOrReport(elementType, t, element.Span);
    }

    return new ListTypeSymbol(elementType);
  }

  // The value of each `break x` in the for being checked, innermost loop
  // last; null for a while or a function body, which a break inside doesn't
  // add to.
  private readonly Stack<List<(TypeSymbol Type, Span Span)>?> _loopBreaks = new();

  // A for collects its body's values and its `break x` values, leaving out
  // none (so an `int?` body gives an `[int]`, the for being map and filter
  // at once); with nothing known, the items are unknown.
  private TypeSymbol ForItemType(TypeSymbol bodyType, Span bodySpan, List<(TypeSymbol Type, Span Span)> breaks)
  {
    var item = TypeSymbol.Unknown;
    foreach (var (type, span) in breaks.Prepend((bodyType, bodySpan)))
    {
      var collected = type is OptionalTypeSymbol optional ? optional.Inner : type;
      if (collected == TypeSymbol.None || collected == TypeSymbol.Never || collected == TypeSymbol.Unknown)
      {
        continue;
      }

      item = JoinOrReport(item, collected, span);
    }

    return item;
  }

  // std.seqs's Seq, when the program loaded std.seqs (`1..` loads it).
  private StructDefinition? SeqDefinition =>
    _imports.TryGetValue(SeqsModule, out var seqs) && seqs.Structs.TryGetValue("Seq", out var seq) ? seq : null;

  internal const string SeqsModule = "std.seqs";

  // What a std.tasks Receiver carries, for a `for` over one; null for any
  // other type.
  private TypeSymbol? ReceiverItem(TypeSymbol type) =>
    type is StructTypeSymbol { Definition: var definition, TypeArguments: [var message] }
    && _imports.TryGetValue("std.tasks", out var tasks)
    && tasks.Structs.TryGetValue("Receiver", out var receiver)
    && ReferenceEquals(definition, receiver)
      ? message
      : null;

  // The fors over a lazy sequence, which the compiler reads one pull at a
  // time.
  private readonly HashSet<ForExpression> _seqLoops = new(ReferenceEqualityComparer.Instance);

  internal IReadOnlySet<ForExpression> SeqLoops => _seqLoops;

  // The `a..`s checked where a range is expected (`slice(2..)`), which are
  // ranges without an end rather than the endless Seq `1..` is elsewhere.
  private readonly HashSet<EndlessRangeExpression> _openRanges = new(ReferenceEqualityComparer.Instance);

  internal IReadOnlySet<EndlessRangeExpression> OpenRanges => _openRanges;

  private TypeSymbol CheckOpenRange(EndlessRangeExpression e)
  {
    Expect(TypeSymbol.Int, CheckExpression(e.Start), e.Start.Span);
    _openRanges.Add(e);
    return TypeSymbol.Range;
  }

  private TypeSymbol ItemType(TypeSymbol iterable, Span span)
  {
    switch (iterable)
    {
      case StructTypeSymbol seq when seq.Definition == SeqDefinition:
        return seq.TypeArguments[0];
      case ListTypeSymbol list:
        return list.Element;
      case SetTypeSymbol set:
        return set.Element;
      case PrimitiveTypeSymbol t when t == TypeSymbol.Range || t == TypeSymbol.Bytes:
        return TypeSymbol.Int;
      case PrimitiveTypeSymbol t when t == TypeSymbol.Unknown || t == TypeSymbol.Never:
        return TypeSymbol.Unknown;
      default:
        _diagnostics.Report($"expected list, range, set, sequence or bytes, found {iterable}", span);
        return TypeSymbol.Unknown;
    }
  }

  private TypeSymbol CheckIf(IfExpression e, TypeSymbol? expected = null)
  {
    TypeSymbol thenType;
    if (e.Bind is { } bind)
    {
      // The condition is an optional value, and the then-branch sees it,
      // without its none, as the bound name.
      var valueType = Seen(CheckExpression(e.Condition));
      var inner = valueType switch
      {
        OptionalTypeSymbol optional => optional.Inner,
        _ when valueType == TypeSymbol.None => TypeSymbol.Never,
        _ => valueType,
      };
      if (valueType is not (OptionalTypeSymbol or TypeParameterSymbol) && valueType != TypeSymbol.None
          && valueType != TypeSymbol.Unknown && valueType != TypeSymbol.Never)
      {
        Warn("the value is never none, so the else-branch never runs", e.Condition.Span,
          notes: ["bind it with '->' on its own line instead"]);
      }

      thenType = CheckInScope(bind, e.BindSpan!, inner, e.Then, expected: expected);
    }
    else
    {
      Expect(TypeSymbol.Bool, CheckExpression(e.Condition), e.Condition.Span);
      thenType = CheckNarrowed(Narrowings(e.Condition, whenTrue: true), e.Then.Span.End,
        () => CheckExpression(e.Then, expected));
    }

    // Without an else, a false condition gives none, so the if is optional.
    if (e.Else is null)
    {
      _ifEnds[e] = (thenType == TypeSymbol.Never, false);
      return TypeSymbol.Optional(thenType);
    }

    var elseType = e.Bind is not null
      ? CheckExpression(e.Else, expected)
      : CheckNarrowed(Narrowings(e.Condition, whenTrue: false), e.Else.Span.End,
        () => CheckExpression(e.Else, expected));
    _ifEnds[e] = (thenType == TypeSymbol.Never, elseType == TypeSymbol.Never);

    // One type, a branch that never finishes giving the other's, or none in
    // one branch making it optional.
    if (JoinInferring(thenType, elseType) is { } joined)
    {
      return joined;
    }

    // in a reflecting body as written, an `if` may be one each copy decides
    // while compiling, keeping one branch; the copies are checked fully
    if (_inReflectingBody)
    {
      return TypeSymbol.Unknown;
    }

    var (shownThen, shownElse) = Shown(thenType, elseType);
    _diagnostics.Report($"'if' and 'else' have different types: {shownThen} and {shownElse}", ValueSpan(e.Else),
      related: [new DiagnosticLabel(ValueSpan(e.Then), $"this is {thenType}")]);
    return TypeSymbol.Unknown;
  }

  private TypeSymbol CheckUnary(UnaryExpression e)
  {
    switch (e.Operator)
    {
      case UnaryOperator.Negate:
      {
        var operand = CheckExpression(e.Operand);
        if (operand == TypeSymbol.Float || IsNumberParameter(operand))
        {
          return operand;
        }

        Expect(TypeSymbol.Int, operand, e.Operand.Span);
        return operand == TypeSymbol.Unknown ? TypeSymbol.Unknown : TypeSymbol.Int;
      }
      case UnaryOperator.Not:
      {
        Expect(TypeSymbol.Bool, CheckExpression(e.Operand), e.Operand.Span);
        return TypeSymbol.Bool;
      }
      default:
        throw new UnreachableException($"unhandled unary operator: {e.Operator}");
    }
  }

  // `a ?? b`: a's type without its none, joined with b's, so `int? ?? 0` is
  // an int and `int? ?? none` stays an int?. A fallback for a value that is
  // never none can't be used, which is worth a warning.
  private TypeSymbol CheckFallback(BinaryExpression e, TypeSymbol left, TypeSymbol right)
  {
    // An optional of a type not known yet: what it holds, its fallback
    // checked once the type is known.
    if (IsOptionalOfHole(left, out var hole))
    {
      if (right == TypeSymbol.None)
      {
        return left;
      }

      if (right != TypeSymbol.Never)
      {
        _pendingFallbacks.Add((hole, right, e.Right.Span));
      }

      return hole;
    }

    if (left == TypeSymbol.Unknown)
    {
      return TypeSymbol.Unknown;
    }

    // `result ?? x`: the Ok's value, or x for an Err.
    if (IsPreludeResult(left) && left is EnumTypeSymbol result)
    {
      _resultOperators[e] = false;
      var value = result.TypeArguments[0];
      if (JoinInferring(value, right) is { } joinedValue)
      {
        return joinedValue;
      }

      Expect(value, right, e.Right.Span);
      return value;
    }

    if (left == TypeSymbol.None)
    {
      return right;
    }

    // A type parameter may stand for an optional type, so its value may be
    // none: the fallback must be one too.
    if (left is TypeParameterSymbol)
    {
      Expect(left, right, e.Right.Span);
      return left;
    }

    if (left is not OptionalTypeSymbol optional)
    {
      if (left != TypeSymbol.Never)
      {
        Warn("the fallback is never used: the value is never none", e.Right.Span, unnecessary: true);
      }

      return left;
    }

    if (JoinInferring(optional.Inner, right) is { } joined)
    {
      return joined;
    }

    Expect(optional.Inner, right, e.Right.Span);
    return optional.Inner;
  }

  // `expected`: the list type wanted for a `++`, which both sides take, so
  // a lambda in either list is inferred.
  private TypeSymbol CheckBinary(BinaryExpression e, TypeSymbol? expected = null)
  {
    // The right side of && runs only when the left is true (of || when it is
    // false), so it sees what that narrows.
    var left = CheckExpression(e.Left, expected);
    var right = e.Operator switch
    {
      BinaryOperator.And => CheckNarrowed(Narrowings(e.Left, whenTrue: true), e.Right.Span.End,
        () => CheckExpression(e.Right)),
      BinaryOperator.Or => CheckNarrowed(Narrowings(e.Left, whenTrue: false), e.Right.Span.End,
        () => CheckExpression(e.Right)),
      // A trait function that takes no Self (`zero()`) learns it from the
      // other side: `total == zero()`.
      _ when Unparenthesized(e.Right) is CallExpression { Callee: NameExpression callee }
             && Lookup(callee.Name) is { TraitFunction: not null }
             && left != TypeSymbol.Unknown && left != TypeSymbol.Never && e.Operator != BinaryOperator.Fallback
        => CheckExpression(e.Right, left),
      _ => CheckExpression(e.Right, expected),
    };

    switch (e.Operator)
    {
      case BinaryOperator.Add:
      case BinaryOperator.Subtract:
      case BinaryOperator.Multiply:
      case BinaryOperator.Divide:
      case BinaryOperator.Remainder:
        return CheckNumbers(e, left, right);
      case BinaryOperator.Less:
      case BinaryOperator.Greater:
      case BinaryOperator.LessEqual:
      case BinaryOperator.GreaterEqual:
        CheckOrder(e, left, right);
        return TypeSymbol.Bool;
      case BinaryOperator.And:
      case BinaryOperator.Or:
        Expect(TypeSymbol.Bool, left, e.Left.Span);
        Expect(TypeSymbol.Bool, right, e.Right.Span);
        return TypeSymbol.Bool;
      case BinaryOperator.Fallback:
        return CheckFallback(e, left, right);
      // Either side may be the optional one: `x == none` and `none == x`.
      case BinaryOperator.Equal:
      case BinaryOperator.NotEqual:
        // `xs == []`: the empty list is a list of what xs holds (but `x == none`
        // says nothing of what x holds when it isn't none)
        if (left != TypeSymbol.None && right != TypeSymbol.None)
        {
          Infer(left, right);
        }

        if (!TypeSymbol.IsAssignable(Resolve(right), Resolve(left)))
        {
          Expect(left, right, e.Right.Span);
        }

        return TypeSymbol.Bool;
      case BinaryOperator.Concat:
        return CheckConcat(e, left, right);
      default:
        throw new UnreachableException($"unhandled binary operator: {e.Operator}");
    }
  }

  // Arithmetic and ordering take two ints or two floats, never one of
  // each: the left side decides which (or the right, when the left isn't a
  // number or isn't known), and gives the result's type. Unknown on both
  // sides could be either.
  private TypeSymbol CheckNumbers(BinaryExpression e, TypeSymbol left, TypeSymbol right)
  {
    // A T with Number: both sides that T.
    if (IsNumberParameter(left) || (left == TypeSymbol.Unknown && IsNumberParameter(right)))
    {
      var parameter = IsNumberParameter(left) ? left : right;
      Expect(parameter, left, e.Left.Span);
      Expect(parameter, right, e.Right.Span);
      return parameter;
    }

    var number = left == TypeSymbol.Float || (left != TypeSymbol.Int && right == TypeSymbol.Float)
      ? TypeSymbol.Float
      : TypeSymbol.Int;
    if (left == TypeSymbol.Unknown && right == TypeSymbol.Unknown)
    {
      return TypeSymbol.Unknown;
    }

    Expect(number, left, e.Left.Span);
    if ((left == TypeSymbol.Int && right == TypeSymbol.Float) || (left == TypeSymbol.Float && right == TypeSymbol.Int))
    {
      _diagnostics.Report($"expected {left}, found {right}", e.Right.Span,
        hint: "turn the int into a float with float(…), or the float into an int with int(…)");
    }
    else
    {
      Expect(number, right, e.Right.Span);
    }

    return number;
  }

  // `<` and its kind take two values of one Ordered type: numbers as for
  // arithmetic (no int with a float), anything else ordered by its kind or
  // by deriving Ordered.
  private void CheckOrder(BinaryExpression e, TypeSymbol left, TypeSymbol right)
  {
    bool IsNumber(TypeSymbol t) => t == TypeSymbol.Int || t == TypeSymbol.Float || IsNumberParameter(t);
    if (IsNumber(left) || (left == TypeSymbol.Unknown && (IsNumber(right) || right == TypeSymbol.Unknown)))
    {
      _ = CheckNumbers(e, left, right);
      return;
    }

    if (left == TypeSymbol.Unknown)
    {
      if (!IsOrdered(right))
      {
        ReportUnordered(right, e.Right.Span);
      }

      return;
    }

    // A value that may be none: compare the value once it is known not to be.
    if (left is OptionalTypeSymbol optional)
    {
      Expect(optional.Inner, left, e.Left.Span);
      return;
    }

    if (!IsOrdered(left))
    {
      ReportUnordered(left, e.Left.Span);
      return;
    }

    Expect(left, right, e.Right.Span);
  }

  private TypeSymbol CheckConcat(BinaryExpression e, TypeSymbol left, TypeSymbol right)
  {
    if (left == TypeSymbol.String)
    {
      Expect(TypeSymbol.String, right, e.Right.Span);
      return TypeSymbol.String;
    }

    if (left == TypeSymbol.Bytes)
    {
      Expect(left, right, e.Right.Span);
      return left;
    }

    // Joined, so a list whose items nothing tells (`[]`, a `for` that
    // always continues) takes the other side's items: `[] ++ [p]` is a [P].
    if (left is ListTypeSymbol)
    {
      Expect(left, right, e.Right.Span);
      return TypeSymbol.IsAssignable(left, right) && TypeSymbol.Join(left, right) is { } joined ? joined : left;
    }

    if (left == TypeSymbol.Unknown)
    {
      return right is ListTypeSymbol || right == TypeSymbol.String || right == TypeSymbol.Bytes ? right : TypeSymbol.Unknown;
    }

    _diagnostics.Report($"expected string, list or bytes, found {left}", e.Left.Span);
    return TypeSymbol.Unknown;
  }

  // valueUsed is false where the block's value is dropped (a while body, a
  // function that returns none), so a bool at its end is thrown away too.
  private TypeSymbol CheckBlock(BlockExpression block, TypeSymbol? expected = null, bool valueUsed = true)
  {
    PushScope([], block.Span.End);
    var type = TypeSymbol.None;
    for (var index = 0; index < block.Statements.Count; index++)
    {
      var statement = block.Statements[index];
      DeclareLocalFunctionGroupAt(block, index);
      if (statement is ExpressionStatement s)
      {
        var isLast = ReferenceEquals(statement, block.Statements[^1]);
        type = isLast ? CheckExpression(s.Expression, expected) : CheckExpression(s.Expression);
        if (!isLast || !valueUsed)
        {
          WarnIfBoolThrownAway(s.Expression, type);
          ReportIfResultThrownAway(s.Expression, type);
        }

        ApplyGuard(statement);
      }
      else
      {
        CheckStatement(statement);
        type = statement is BreakStatement or ContinueStatement or ReturnStatement
          ? TypeSymbol.Never
          : TypeSymbol.None;
      }
    }

    PopScope();
    return type;
  }

  // Checks the body with one variable around it, as for and then have.
  private TypeSymbol CheckInScope(string name, Span nameSpan, TypeSymbol type, BlockExpression body,
    TuplePattern? pattern = null, TypeSymbol? expected = null)
  {
    PushScope([], body.Span.End);
    if (pattern is not null)
    {
      DeclarePattern(pattern, type, nameSpan, false);
    }
    else
    {
      Declare(name, nameSpan, type, false);
    }

    var bodyType = CheckExpression(body, expected);
    PopScope();
    return bodyType;
  }

  private void CheckFunctionBody(IReadOnlyList<ParameterDeclaration> parameters, FunctionTypeSymbol type,
    BlockExpression body, TypeNode? returnTypeNode, string name)
  {
    CheckFunctionBody(parameters, type.Parameters, type.ReturnType, body, returnTypeNode, name);
  }

  // Checks a body against its return type, or, when there is none (a lambda
  // that leaves it out), works it out and gives it.
  // name is how the messages call the function (`'double'`, `the lambda`),
  // and returnTypeNode where its return type is written.
  private TypeSymbol CheckFunctionBody(IReadOnlyList<ParameterDeclaration> parameters,
    IReadOnlyList<TypeSymbol> parameterTypes, TypeSymbol? returnType, BlockExpression body,
    TypeNode? returnTypeNode, string name, TypeSymbol? wanted = null)
  {
    var scope = new Dictionary<string, Variable>();
    for (var i = 0; i < parameters.Count; i++)
    {
      var parameter = parameters[i];
      var nameSpan = ParameterNameSpan(parameter);
      var variable = new Variable(parameterTypes[i], false, SymbolKind.Parameter, nameSpan);
      scope[parameter.Name] = variable;
      // one written as a tuple is only a hidden name, which its names, bound
      // at the body's start, stand for in the editor
      if (parameter.Pattern is not null)
      {
        continue;
      }

      Record(nameSpan, parameter.Name, variable);
      _locals.Add(new CheckedLocal(parameter.Name, SymbolKind.Parameter, false, parameterTypes[i], nameSpan,
        body.Span));
      if (parameter.Name != "")
      {
        _declared.Add((variable, parameter.Name, nameSpan));
      }

      // a type given to `comptime t: type` is used when `t` names a type in
      // the signature
      if (TakesAType(parameter)
          && (parameters.Any(p => p.Type is { } t && NamesType(t, parameter.Name))
              || (returnTypeNode is not null && NamesType(returnTypeNode, parameter.Name))))
      {
        _reads.Add(variable);
      }
    }

    // A function made where a mut global is narrowed (a lambda inside
    // `if g != none`) may run after the global is none again, so its body
    // sees the global as declared.
    foreach (var (globalName, original) in NarrowedMutableGlobals())
    {
      scope.TryAdd(globalName, original);
    }

    _loopBreaks.Push(null);
    var outerReturnType = _returnType;
    var outerReturns = _inferredReturns;
    _returnType = returnType;
    _inferredReturns = returnType is null ? [] : null;
    PushScope(scope, body.Span.End);
    var bodyType = returnType == TypeSymbol.None
      ? CheckBlock(body, valueUsed: false)
      : CheckExpression(body, returnType ?? wanted);
    PopScope();
    if (returnType is not null && returnType != TypeSymbol.None)
    {
      CheckBodyValue(returnType, bodyType, body, returnTypeNode, name);
    }

    var result = returnType ?? InferReturnType(bodyType, body, _inferredReturns!);
    _returnType = outerReturnType;
    _inferredReturns = outerReturns;
    _loopBreaks.Pop();
    return result;
  }

  // A body's value is what the function returns, so it must fit the declared
  // return type, as a `return`'s value must: reported at the value, or at
  // the closing brace when the body ends without one (in a statement, or
  // empty), with the declared type as a related place.
  private void CheckBodyValue(TypeSymbol returnType, TypeSymbol bodyType, BlockExpression body,
    TypeNode? returnTypeNode, string name)
  {
    // an empty list or map the body ends with takes the return type's items
    Infer(returnType, bodyType);
    if (IsOptionalOfHole(bodyType, out var hole) && Resolve(returnType) is not OptionalTypeSymbol)
    {
      bodyType = hole;
    }

    bodyType = Resolve(bodyType);
    if (TypeSymbol.IsAssignable(Resolve(returnType), bodyType))
    {
      return;
    }

    List<DiagnosticLabel>? related = returnTypeNode is null
      ? null
      : [new DiagnosticLabel(returnTypeNode.Span, $"{name} returns {returnType}")];
    if (body.Statements is [.., ExpressionStatement])
    {
      _diagnostics.Report($"expected {returnType}, found {bodyType}", ValueSpan(body), related: related,
        fixes: ConversionFixes(Resolve(returnType), bodyType, ValueSpan(body)));
      return;
    }

    var end = body.Span.End;
    var brace = new Span(end with { Index = end.Index - 1, Column = end.Column - 1 }, end);
    _diagnostics.Report($"{name} returns {returnType}, but its body ends without a value", brace,
      hint: "end it with a value, or 'return' one", related: related);
  }

  // The first known type among the returns and the body's value, in source
  // order; the others must fit it. Only returns, or a body that never
  // finishes, give never.
  private TypeSymbol InferReturnType(TypeSymbol bodyType, BlockExpression body,
    List<(TypeSymbol Type, Span Span)> returns)
  {
    var candidates = new List<(TypeSymbol Type, Span Span)>(returns);
    if (bodyType != TypeSymbol.Never)
    {
      candidates.Add((bodyType, ValueSpan(body)));
    }

    if (candidates.Count == 0)
    {
      return TypeSymbol.Never;
    }

    var known = candidates.FirstOrDefault(c => c.Type != TypeSymbol.Unknown && c.Type != TypeSymbol.Never);
    if (known.Type is null)
    {
      // a type not known yet stays one, so what the body turns out to give
      // is what the lambda returns
      return candidates.Select(c => c.Type).FirstOrDefault(t => IsHole(t) || IsOptionalOfHole(t, out _))
             ?? TypeSymbol.Unknown;
    }

    // Joined, so a `none` (from a `?` or `return none`) next to an int makes
    // an int?, and an Ok and an Err make one Result.
    var result = known.Type;
    foreach (var (type, span) in candidates)
    {
      if (JoinInferring(result, type) is { } joined)
      {
        result = joined;
      }
      else
      {
        Expect(result, type, span);
      }
    }

    return result;
  }

  private static FunctionTypeSymbol FunctionType(IReadOnlyList<ParameterDeclaration> parameters, TypeNode? returnType,
    IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs = null,
    IReadOnlyDictionary<string, EnumDefinition>? enums = null,
    IReadOnlyDictionary<string, TypeAliasDefinition>? aliases = null)
  {
    // a type given to `comptime t: type` is `t` in the other types, and each
    // `_` in the return type is worked out by the copy for a call
    var names = new HashSet<string>(typeParameters);
    names.UnionWith(parameters.Where(TakesAType).Select(p => p.Name));
    if (returnType is not null)
    {
      var count = 0;
      returnType = NumberWorkedOut(returnType, ref count);
      for (var i = 1; i <= count; i++)
      {
        names.Add($"{WorkedOutPrefix}{i}");
      }
    }

    typeParameters = names;
    return new FunctionTypeSymbol(
      [
        .. parameters.Select(p => TakesAType(p)
          ? TypeSymbol.Unknown
          : TypeSymbol.FromNode(p.Type, typeParameters, diagnostics, structs, enums, aliases)),
      ],
      returnType is null
        ? TypeSymbol.None
        : TypeSymbol.FromNode(returnType, typeParameters, diagnostics, structs, enums, aliases));
  }

  // `comptime t: type`: a parameter given a type, each call a copy of the
  // function for it (`schema(User)`, `schema(field.type)`), which exists
  // only while compiling.
  internal static bool TakesAType(ParameterDeclaration parameter) =>
    parameter is { IsComptime: true, Type: NamedType { Name: "type", Arguments: null or [] } };

  // A built-in type's name given to such a parameter (`describe(int)`),
  // which elsewhere is the function converting to it.
  internal static TypeSymbol? BuiltinTypeNamed(Expression argument) => argument switch
  {
    NameExpression { Name: "int" } => TypeSymbol.Int,
    NameExpression { Name: "float" } => TypeSymbol.Float,
    NameExpression { Name: "string" } => TypeSymbol.String,
    NameExpression { Name: "bool" } => TypeSymbol.Bool,
    NameExpression { Name: "bytes" } => TypeSymbol.Bytes,
    NoneLiteralExpression => TypeSymbol.None,
    _ => null,
  };

  private static HashSet<string> TypeParameterNames(IReadOnlyList<TypeParameter> typeParameters)
  {
    return [.. typeParameters.Select(p => p.Name)];
  }

  // Whether a type names this one anywhere inside it.
  private static bool NamesType(TypeNode node, string name) => node switch
  {
    NamedType named => named.Name == name || (named.Arguments ?? []).Any(a => NamesType(a, name)),
    ListType list => NamesType(list.Element, name),
    MapType map => NamesType(map.Key, name) || NamesType(map.Value, name),
    OptionalType optional => NamesType(optional.Inner, name),
    TupleType tuple => tuple.Elements.Any(e => NamesType(e, name)),
    Syntax.FunctionType function => function.Parameters.Any(p => NamesType(p, name))
                                    || (function.ReturnType is not null && NamesType(function.ReturnType, name)),
    _ => false,
  };

  // `_` in a return type, numbered: what each stands for is worked out by
  // the copy a call gets (`fn field[T, X](…): On[T, _]`).
  internal const string WorkedOutPrefix = "_·";

  // A function's type parameters, with the names of its `comptime t: type`
  // parameters and of the `_`s in its return type.
  internal static HashSet<string> FunctionTypeParameterNames(FunctionDeclaration function)
  {
    var names = TypeParameterNames(function.TypeParameters);
    names.UnionWith(function.Parameters.Where(TakesAType).Select(p => p.Name));
    var count = function.ReturnType is null ? 0 : WorkedOutCount(function.ReturnType);
    for (var i = 1; i <= count; i++)
    {
      names.Add($"{WorkedOutPrefix}{i}");
    }

    return names;
  }

  internal static int WorkedOutCount(TypeNode node)
  {
    var count = 0;
    NumberWorkedOut(node, ref count);
    return count;
  }

  private static TypeNode NumberWorkedOut(TypeNode node, ref int count)
  {
    switch (node)
    {
      case NamedType { Name: "_", Arguments: null or [] } named:
        count++;
        return named with { Name = $"{WorkedOutPrefix}{count}" };
      case NamedType { Arguments: { Count: > 0 } arguments } named:
        var numbered = new List<TypeNode>();
        foreach (var argument in arguments)
        {
          numbered.Add(NumberWorkedOut(argument, ref count));
        }

        return named with { Arguments = numbered };
      case ListType list:
        return list with { Element = NumberWorkedOut(list.Element, ref count) };
      case MapType map:
        var key = NumberWorkedOut(map.Key, ref count);
        return map with { Key = key, Value = NumberWorkedOut(map.Value, ref count) };
      case OptionalType optional:
        return optional with { Inner = NumberWorkedOut(optional.Inner, ref count) };
      case TupleType tuple:
        var elements = new List<TypeNode>();
        foreach (var element in tuple.Elements)
        {
          elements.Add(NumberWorkedOut(element, ref count));
        }

        return tuple with { Elements = elements };
      case Syntax.FunctionType function:
        var parameters = new List<TypeNode>();
        foreach (var parameter in function.Parameters)
        {
          parameters.Add(NumberWorkedOut(parameter, ref count));
        }

        return function with
        {
          Parameters = parameters,
          ReturnType = function.ReturnType is null ? null : NumberWorkedOut(function.ReturnType, ref count),
        };
      default:
        return node;
    }
  }

  private static string? CalleeName(Expression callee)
  {
    switch (callee)
    {
      case NameExpression e:
        return e.Name;
      case FieldExpression e:
        return CalleeName(e.Target) is { } target ? $"{target}.{e.Name}" : null;
      default:
        return null;
    }
  }

  // Makes the names a file's `use` declarations bring in known, after the
  // prelude natives (which a used name may replace) and before the
  // program's functions (which replace a used name, as in the compiler).
  // Unknown modules and members are skipped; the compiler reports them.
  private void RegisterUses()
  {
    foreach (var use in _program.Uses)
    {
      var path = string.Join(".", use.Path.Select(n => n.Text));

      if (use.Items is not null)
      {
        // use std.strings.{split -> cut, chars}
        foreach (var item in use.Items)
        {
          AddUsedNative($"{path}.{item.Name.Text}", item.Alias ?? item.Name);
        }
      }
      else if (_moduleNatives.ContainsKey(path))
      {
        // use std.strings.split -> cut
        AddUsedNative(path, use.Alias ?? use.Path[^1]);
      }
      else if (IsModule(path) || _imports.ContainsKey(path))
      {
        // use std.strings -> s
        var name = use.Alias ?? use.Path[^1];
        if (name.Text != "")
        {
          _moduleAliases[name.Text] = path;
          // a submodule's hidden alias (`http.client`) is used through its
          // module's, and a module passed on is there for other files
          if (!name.Text.Contains('.') && !use.PassesOnModule)
          {
            _useNames.TryAdd(name.Text, name.Span);
          }
        }
      }

      UseStructs(use, path);
      UseTraits(use, path);
      RecordUseNames(use, path);

      // A name passed on is there for other files, so it is never unused.
      foreach (var (_, _, name) in use.IsPublic ? use.Members() : [])
      {
        _usedUseNames.Add(name);
      }
    }
  }

  // The names on a `use` line are symbols of what they bring in, a module's
  // function, value, struct or enum, at the name and at its `->` rename,
  // so hover, go-to-definition and highlighting work on the line itself.
  // (The standard library's natives have no place in the file to point at.)
  private void RecordUseNames(UseDeclaration use, string path)
  {
    if (use.Items is not null)
    {
      foreach (var item in use.Items)
      {
        RecordUseName(path, item.Name, item.Alias);
      }
    }
    else if (use.Path.Count > 1)
    {
      RecordUseName(path[..path.LastIndexOf('.')], use.Path[^1], use.Alias);
    }
  }

  private void RecordUseName(string module, UseName name, UseName? alias)
  {
    Variable? variable = null;
    if (_moduleNatives.TryGetValue($"{module}.{name.Text}", out var member))
    {
      variable = member;
    }
    else if (_imports.TryGetValue(module, out var types))
    {
      variable = types.Structs.TryGetValue(name.Text, out var structType) ? StructVariable(structType)
        : types.Enums.TryGetValue(name.Text, out var enumType) ? EnumVariable(enumType)
        : types.Traits.TryGetValue(name.Text, out var trait)
          ? new Variable(TypeSymbol.Unknown, false, SymbolKind.Trait, trait.Declaration.NameSpan)
          : null;
    }

    if (variable is null)
    {
      return;
    }

    Record(name.Span, name.Text, variable);
    if (alias is not null)
    {
      Record(alias.Span, alias.Text, variable);
    }
  }

  // The pub structs a `use` of a module brings in: every one under the
  // module's name (`common.Point`), or one by itself (`Point`, or its rename).
  private void UseStructs(UseDeclaration use, string path)
  {
    if (use.Items is not null)
    {
      if (_imports.TryGetValue(path, out var listed))
      {
        foreach (var item in use.Items)
        {
          UseStruct(listed, item.Name.Text, item.Alias ?? item.Name);
        }
      }

      return;
    }

    if (_imports.TryGetValue(path, out var whole))
    {
      var alias = (use.Alias ?? use.Path[^1]).Text;
      foreach (var (name, definition) in whole.Structs)
      {
        _structs.TryAdd($"{alias}.{name}", definition);
        _structUseNames[$"{alias}.{name}"] = alias;
      }

      foreach (var (name, definition) in whole.Enums)
      {
        UseEnum(definition, $"{alias}.{name}", $"{alias}.", alias);
      }

      foreach (var (name, definition) in whole.TypeAliases)
      {
        _typeAliases.TryAdd($"{alias}.{name}", definition);
        _structUseNames[$"{alias}.{name}"] = alias;
      }

      return;
    }

    var dot = path.LastIndexOf('.');
    if (dot > 0 && _imports.TryGetValue(path[..dot], out var module))
    {
      UseStruct(module, use.Path[^1].Text, use.Alias ?? use.Path[^1]);
    }
  }

  private void UseStruct(ModuleTypes module, string name, UseName used)
  {
    if (used.Text != "" && module.Enums.TryGetValue(name, out var enumDefinition))
    {
      UseEnum(enumDefinition, used.Text, "", used.Text);
      _useNames.TryAdd(used.Text, used.Span);
      return;
    }

    if (used.Text != "" && module.TypeAliases.TryGetValue(name, out var aliasDefinition))
    {
      _typeAliases.TryAdd(used.Text, aliasDefinition);
      _structUseNames[used.Text] = used.Text;
      _useNames.TryAdd(used.Text, used.Span);
      return;
    }

    // one case of a pub enum, bare: `use std.http.{Get, Post}`
    if (used.Text != "" && !module.Structs.ContainsKey(name)
        && module.Enums.Values.SelectMany(e => e.Cases).FirstOrDefault(c => c.Name == name) is { } oneCase)
    {
      if (used.Text != name)
      {
        _diagnostics.Report($"'{name}' is a case of {oneCase.Enum.Name}, which keeps its name", used.Span,
          hint: $"bring it in as '{name}'");
        return;
      }

      if (_caseTable.TryAdd(used.Text, oneCase))
      {
        _caseUseNames[used.Text] = used.Text;
      }

      _useNames.TryAdd(used.Text, used.Span);
      return;
    }

    if (used.Text == "" || !module.Structs.TryGetValue(name, out var definition))
    {
      return;
    }

    _structs.TryAdd(used.Text, definition);
    _structUseNames[used.Text] = used.Text;
    _useNames.TryAdd(used.Text, used.Span);
  }

  // A struct name a file looked up: the `use` it came through is used.
  private void StructFound(string key)
  {
    if (_structUseNames.TryGetValue(key, out var useName))
    {
      _usedUseNames.Add(useName);
    }
  }

  // Looks up every struct a type names, so a `use` that only brings in a
  // struct for annotations counts as used, and records each struct and enum
  // a type names as a symbol of it, for hover, go-to-definition and
  // highlighting (`p: Point`, `-> s: [Shape]`).
  private void MarkTypeNames(TypeNode? node)
  {
    switch (node)
    {
      case NamedType named:
        if (((IReadOnlyDictionary<string, StructDefinition>)_structs).TryGetValue(named.Name, out var structType))
        {
          Record(named.Span, named.Name[(named.Name.LastIndexOf('.') + 1)..], StructVariable(structType));
        }
        else if (_enumTypes.TryGetValue(named.Name, out var enumType))
        {
          Record(named.Span, named.Name[(named.Name.LastIndexOf('.') + 1)..], EnumVariable(enumType));
        }
        else if (((IReadOnlyDictionary<string, TypeAliasDefinition>)_typeAliases).TryGetValue(named.Name, out var alias))
        {
          Record(named.Span, named.Name[(named.Name.LastIndexOf('.') + 1)..], TypeAliasVariable(alias));
        }

        foreach (var argument in named.Arguments ?? [])
        {
          MarkTypeNames(argument);
        }

        break;
      case TupleType tuple:
        foreach (var element in tuple.Elements)
        {
          MarkTypeNames(element);
        }

        break;
      case ListType list:
        MarkTypeNames(list.Element);
        break;
      case MapType map:
        MarkTypeNames(map.Key);
        MarkTypeNames(map.Value);
        break;
      case FunctionType function:
        foreach (var parameter in function.Parameters)
        {
          MarkTypeNames(parameter);
        }

        MarkTypeNames(function.ReturnType);
        break;
      case OptionalType optional:
        MarkTypeNames(optional.Inner);
        break;
    }
  }

  // What this file gives the files that use it as a module: its pub
  // functions, values and structs.
  internal ModuleTypes Exports()
  {
    var members = new Dictionary<string, Variable>();
    foreach (var function in _program.Functions.Where(f => f.IsPublic && f.Name != ""))
    {
      if (Globals.TryGetValue(function.Name, out var variable))
      {
        members[function.Name] = variable;
      }
    }

    foreach (var bind in _program.Statements.OfType<BindStatement>().Where(b => b.IsPublic && b.Name != ""))
    {
      if (Globals.TryGetValue(bind.Name, out var variable))
      {
        members[bind.Name] = variable;
      }
    }

    var structs = _program.Structs
      .Where(s => s.IsPublic && s.Name != "" && _structs.ContainsKey(s.Name))
      .ToDictionary(s => s.Name, s => _structs[s.Name]);
    var enums = _program.Enums
      .Where(e => e.IsPublic && e.Name != "" && _enumTable.TryGetValue(e.Name, out var d) && d.Declaration == e)
      .ToDictionary(e => e.Name, e => _enumTable[e.Name]);

    var traits = new Dictionary<string, TraitDefinition>();
    var aliases = _program.TypeAliases
      .Where(a => a.IsPublic && a.Name != "" && _typeAliases.TryGetValue(a.Name, out var d) && d.Declaration == a)
      .ToDictionary(a => a.Name, a => _typeAliases[a.Name]);

    // `pub use common.report`: what it brings in, under the name it has here.
    foreach (var (module, member, name) in _program.Uses.Where(u => u.IsPublic).SelectMany(u => u.Members()))
    {
      // A trait, with its functions, as its own module gives them.
      if (_imports.TryGetValue(module, out var traitModule) && traitModule.Traits.TryGetValue(member.Text, out var trait))
      {
        traits.TryAdd(name, trait);
        foreach (var (functionName, function) in traitModule.Members.Where(m => m.Value.TraitFunction?.Trait == trait))
        {
          members.TryAdd(functionName, function);
        }
      }
      else if (_moduleNatives.TryGetValue($"{module}.{member.Text}", out var variable))
      {
        members.TryAdd(name, variable);
      }
      else if (_imports.TryGetValue(module, out var types))
      {
        if (types.Structs.TryGetValue(member.Text, out var structType))
        {
          structs.TryAdd(name, structType);
        }
        else if (types.Enums.TryGetValue(member.Text, out var enumType))
        {
          enums.TryAdd(name, enumType);
        }
        else if (types.TypeAliases.TryGetValue(member.Text, out var aliasType))
        {
          aliases.TryAdd(name, aliasType);
        }
      }
    }

    // A pub trait and its functions.
    foreach (var declaration in _program.Traits.Where(t => t.IsPublic && t.Name != ""))
    {
      if (_traits.TryGetValue(declaration.Name, out var trait) && trait.Declaration == declaration)
      {
        traits[declaration.Name] = trait;
        foreach (var (name, _) in trait.Functions)
        {
          if (Globals.TryGetValue(name, out var variable) && variable.TraitFunction?.Trait == trait)
          {
            members[name] = variable;
          }
        }
      }
    }

    return new ModuleTypes(members, structs)
    {
      Enums = enums, Traits = traits, Constraints = _functionConstraints, TypeAliases = aliases, Owner = this,
    };
  }

  private void AddUsedNative(string fullPath, UseName name)
  {
    if (name.Text != "" && _moduleNatives.TryGetValue(fullPath, out var found))
    {
      Globals[name.Text] = found;
      _useNames.TryAdd(name.Text, name.Span);
    }
  }

  private bool IsModule(string path)
  {
    var prefix = path + ".";
    return _moduleNatives.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
  }

  // Turns a path that starts with a used module's name into the full path:
  // `strings.split` after `use std.strings` is `std.strings.split`.
  private string ResolveAlias(string path)
  {
    var dot = path.IndexOf('.');
    var first = dot < 0 ? path : path[..dot];
    // the longest alias first: a submodule passed on (`http.client`)
    for (var end = path.Length; end > 0; end = path.LastIndexOf('.', end - 1))
    {
      if (_moduleAliases.TryGetValue(path[..end], out var full))
      {
        _usedUseNames.Add(first);
        return full + path[end..];
      }

      if (end == 0 || path.LastIndexOf('.', end - 1) < 0)
      {
        break;
      }
    }

    return path;
  }

  // enums are the prelude's, which a native's types may name (Result).
  private static FunctionTypeSymbol NativeType(IReadOnlyList<NativeFunctionDeclaration> shapes,
    IReadOnlyDictionary<string, EnumDefinition>? enums = null)
  {
    var ignored = new DiagnosticBag();
    if (shapes.Count == 1)
    {
      var shape = shapes[0];
      return (FunctionTypeSymbol)TypeSymbol.Substitute(
        FunctionType(shape.Parameters, shape.ReturnType, TypeParameterNames(shape.TypeParameters), ignored, null,
          enums),
        NoBindings);
    }

    var returnTypes = shapes.Select(s =>
        s.ReturnType is null
          ? TypeSymbol.None
          : TypeSymbol.FromNode(s.ReturnType, TypeParameterNames(s.TypeParameters), ignored, null, enums))
      .ToList();

    var returnType = returnTypes.All(t => t == returnTypes[0]) ? returnTypes[0] : TypeSymbol.Unknown;

    return (FunctionTypeSymbol)TypeSymbol.Substitute(
      new FunctionTypeSymbol([.. Enumerable.Repeat(TypeSymbol.Unknown, shapes[0].Parameters.Count)], returnType),
      NoBindings);
  }

  // The natives' types and shapes, by their declarations, for each prelude
  // (whose enums they may give): the same for every file checked, so worked
  // out once.
  private static readonly ConditionalWeakTable<Dictionary<string, EnumDefinition>,
      ConcurrentDictionary<IReadOnlyList<NativeFunctionDeclaration>, (TypeSymbol Type, IReadOnlyList<FunctionTypeSymbol> Shapes)>>
    NativeTypes = new();

  private static IReadOnlyList<FunctionTypeSymbol> NativeShapes(IReadOnlyList<NativeFunctionDeclaration> shapes,
    IReadOnlyDictionary<string, EnumDefinition>? enums = null)
  {
    var ignored = new DiagnosticBag();
    return
    [
      .. shapes.Select(s =>
        FunctionType(s.Parameters, s.ReturnType, TypeParameterNames(s.TypeParameters), ignored, null, enums))
    ];
  }

  internal static void Unify(TypeSymbol parameter, TypeSymbol argument, Dictionary<string, TypeSymbol> bindings)
  {
    if (argument == TypeSymbol.Unknown || argument == TypeSymbol.Never)
    {
      return;
    }

    switch (parameter, argument)
    {
      case (TypeParameterSymbol t, _):
        bindings.TryAdd(t.Name, argument);
        break;
      // T? against an optional or a plain value: T is what is inside; against
      // none, nothing is learned.
      case (OptionalTypeSymbol p, OptionalTypeSymbol a):
        Unify(p.Inner, a.Inner, bindings);
        break;
      case (OptionalTypeSymbol, _) when argument == TypeSymbol.None:
        break;
      case (OptionalTypeSymbol p, _):
        Unify(p.Inner, argument, bindings);
        break;
      case (EnumTypeSymbol p, EnumTypeSymbol a) when ReferenceEquals(p.Definition, a.Definition):
        foreach (var (pArgument, aArgument) in p.TypeArguments.Zip(a.TypeArguments))
        {
          Unify(pArgument, aArgument, bindings);
        }

        break;
      case (StructTypeSymbol p, StructTypeSymbol a) when ReferenceEquals(p.Definition, a.Definition):
        foreach (var (pArgument, aArgument) in p.TypeArguments.Zip(a.TypeArguments))
        {
          Unify(pArgument, aArgument, bindings);
        }

        break;
      case (ListTypeSymbol p, ListTypeSymbol a):
        Unify(p.Element, a.Element, bindings);
        break;
      case (SetTypeSymbol p, SetTypeSymbol a):
        Unify(p.Element, a.Element, bindings);
        break;
      case (TupleTypeSymbol p, TupleTypeSymbol a) when p.Elements.Count == a.Elements.Count:
        for (var i = 0; i < p.Elements.Count; i++)
        {
          Unify(p.Elements[i], a.Elements[i], bindings);
        }

        break;
      case (MapTypeSymbol p, MapTypeSymbol a):
        Unify(p.Key, a.Key, bindings);
        Unify(p.Value, a.Value, bindings);
        break;
      case (FunctionTypeSymbol p, FunctionTypeSymbol a) when p.Parameters.Count == a.Parameters.Count:
      {
        for (var i = 0; i < p.Parameters.Count; i++)
        {
          Unify(p.Parameters[i], a.Parameters[i], bindings);
        }

        Unify(p.ReturnType, a.ReturnType, bindings);
        break;
      }
    }
  }

  private static Span ValueSpan(Expression expression)
  {
    if (expression is BlockExpression { Statements: [.., ExpressionStatement last] })
    {
      return ValueSpan(last.Expression);
    }

    return expression.Span;
  }

  // The types of a tuple's items as a pattern takes them apart: unknown
  // where nothing is known; a value that isn't a tuple of as many items is
  // reported (at valueSpan) and gives unknown items.
  private IReadOnlyList<TypeSymbol> TupleItems(TuplePattern pattern, TypeSymbol type, Span valueSpan)
  {
    var count = pattern.Elements.Count;
    var unknown = Enumerable.Repeat(TypeSymbol.Unknown, count).ToList();
    switch (type)
    {
      case TupleTypeSymbol tuple when tuple.Elements.Count == count:
        return tuple.Elements;
      case TupleTypeSymbol tuple:
        _diagnostics.Report($"this {tuple} has {tuple.Elements.Count} items, but the pattern takes apart {count}",
          pattern.Span);
        return unknown;
      case var other when other != TypeSymbol.Unknown && other != TypeSymbol.Never:
        _diagnostics.Report($"expected a tuple of {count} items, found {other}", valueSpan);
        return unknown;
      default:
        return unknown;
    }
  }

  // `-> (a, b)`, `for (k, v)`: each name a new variable with its item's
  // type (a mut one starting as none is unknown, as in a plain bind).
  // hint: each name gets a type hint, as a plain bind's does.
  private void DeclarePattern(TuplePattern pattern, TypeSymbol type, Span valueSpan, bool mutable, bool hint = false)
  {
    var items = TupleItems(pattern, type, valueSpan);
    for (var i = 0; i < pattern.Elements.Count; i++)
    {
      switch (pattern.Elements[i])
      {
        case BindingPattern binding:
        {
          var itemType = mutable && items[i] == TypeSymbol.None ? NewOptionalHole() : items[i];
          Declare(binding.Name, binding.Span, itemType, mutable);
          if (hint)
          {
            _binds.Add(new CheckedBind(binding.Span.End, itemType, valueSpan.End, false));
          }

          break;
        }
        case TuplePattern inner:
          DeclarePattern(inner, items[i], hint ? valueSpan : inner.Span, mutable, hint);
          break;
      }
    }
  }

  // A value that says its type itself: a literal, or a struct made by name.
  private bool IsObvious(Expression value) =>
    Unparenthesized(value) switch
    {
      IntLiteralExpression or FloatLiteralExpression or StringLiteralExpression or InterpolatedStringExpression
        or BoolLiteralExpression => true,
      UnaryExpression { Operand: IntLiteralExpression or FloatLiteralExpression } => true,
      CallExpression call => StructCreatedBy(call) is not null,
      _ => false,
    };

  // The tuple type the targets of `=> (a, b)` take: each variable's type.
  private TupleTypeSymbol TargetsType(TuplePattern targets) =>
    new([
      .. targets.Elements.Select(t => t switch
      {
        BindingPattern binding => Lookup(binding.Name)?.Type ?? TypeSymbol.Unknown,
        TuplePattern inner => TargetsType(inner),
        _ => TypeSymbol.Unknown,
      })
    ]);

  // `=> (a, b)`: each item assigned to its variable, as `=>` assigns one.
  private void AssignPattern(TuplePattern targets, TypeSymbol type, Span valueSpan)
  {
    var items = TupleItems(targets, type, valueSpan);
    for (var i = 0; i < targets.Elements.Count; i++)
    {
      switch (targets.Elements[i])
      {
        case BindingPattern binding when Lookup(binding.Name) is { } found:
        {
          EndPathNarrowings(binding.Name);
          var target = found.NarrowedFrom ?? found;
          if (found.NarrowedFrom is not null && MayBeNone(items[i]))
          {
            EndNarrowing(binding.Name, found);
            _invalidated?.Add(binding.Name);
          }

          _writes.Add(target);
          Record(binding.Span, binding.Name, target);
          Expect(target.Type, items[i], valueSpan);
          break;
        }
        case TuplePattern inner:
          AssignPattern(inner, items[i], valueSpan);
          break;
      }
    }
  }

  // A function inside a block: a local of its own function type, declared
  // before its body is checked so the body may call it, and checked as a
  // declared function, with the type parameters and traits of the function
  // around it as well as its own.
  // The local functions of a group declared ahead of their statements.
  private readonly Dictionary<FunctionDeclaration, (FunctionTypeSymbol Signature, HashSet<string> TypeParameters)>
    _declaredLocalFunctions = [];

  // Local functions written one after another, with nothing between them,
  // can call each other: all of them are declared before any body is
  // checked (the compiler makes them together, see CompileLocalFunctionGroupAt).
  private void DeclareLocalFunctionGroupAt(BlockExpression block, int index)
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

    var seen = new Dictionary<string, Span>();
    foreach (var function in group)
    {
      if (function.Name != "" && !seen.TryAdd(function.Name, function.NameSpan))
      {
        _diagnostics.Report($"'{function.Name}' is already defined", function.NameSpan,
          related: [new DiagnosticLabel(seen[function.Name], "first defined here")]);
      }

      _declaredLocalFunctions[function] = DeclareLocalFunction(function, group[0].Span.Start);
    }
  }

  // The function's local, seen from here (or from the start of its group)
  // to the end of the block, and the signature its body and its calls are
  // checked against.
  private (FunctionTypeSymbol Signature, HashSet<string> TypeParameters) DeclareLocalFunction(
    FunctionDeclaration function, Position? visibleFrom = null)
  {
    var typeParameters = new HashSet<string>(_typeParameters);
    typeParameters.UnionWith(TypeParameterNames(function.TypeParameters));
    var signature = WithSelf(FunctionType(function.Parameters, function.ReturnType,
      TypeParametersWithSelf(typeParameters), _diagnostics, _structs, _enumTypes, _typeAliases));
    // used as a value it keeps the outer type parameters, and erases its own
    var outer = _typeParameters.ToDictionary(n => n, TypeSymbol (n) => new TypeParameterSymbol(n));
    var type = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, outer);
    var variable = new Variable(type, false, SymbolKind.Function, function.NameSpan, function, Signature: signature);
    MarkTypeNames(function.ReturnType);
    foreach (var parameter in function.Parameters)
    {
      MarkTypeNames(parameter.Type);
    }

    if (function.Name != "")
    {
      _scopes[^1][function.Name] = variable;
      _declared.Add((variable, function.Name, function.NameSpan));
      Record(function.NameSpan, function.Name, variable);
      if (_scopeEnds.Count > 0)
      {
        _locals.Add(new CheckedLocal(function.Name, SymbolKind.Function, false, type, function.NameSpan,
          new Span(visibleFrom ?? function.NameSpan.End, _scopeEnds[^1])) { Function = function });
      }
    }

    RegisterConstraints(function);
    return (signature, typeParameters);
  }

  private void CheckLocalFunction(FunctionDeclaration function)
  {
    CheckFunctionAttributes(function);
    var outerTypeParameters = _typeParameters;
    var outerConstraints = _constraints;
    var (signature, typeParameters) = _declaredLocalFunctions.Remove(function, out var declared)
      ? declared
      : DeclareLocalFunction(function);
    _typeParameters = typeParameters;
    EnterConstraints(function);
    foreach (var (name, traits) in outerConstraints)
    {
      _constraints.TryAdd(name, traits);
    }

    CheckFunctionBody(function.Parameters, signature, function.Body, function.ReturnType, $"'{function.Name}'");
    _typeParameters = outerTypeParameters;
    _constraints = outerConstraints;
    // with its type parameters, for the native backend's copies of a
    // generic one
    _localFunctionSignatures[function] = signature;
  }

  private void Declare(string name, Span nameSpan, TypeSymbol type, bool mutable)
  {
    var variable = new Variable(type, mutable, SymbolKind.Variable, nameSpan);
    _scopes[^1][name] = variable;
    if (name != "")
    {
      _declared.Add((variable, name, nameSpan));
    }

    Record(nameSpan, name, variable);
    if (_scopeEnds.Count > 0 && name != "" && !name.StartsWith(ParameterDeclaration.HiddenPrefix))
    {
      _locals.Add(new CheckedLocal(name, SymbolKind.Variable, mutable, type, nameSpan,
        new Span(nameSpan.End, _scopeEnds[^1])));
    }
  }

  private void PushScope(Dictionary<string, Variable> scope, Position end)
  {
    _scopes.Add(scope);
    _scopeEnds.Add(end);
  }

  private void PopScope()
  {
    _scopes.RemoveAt(_scopes.Count - 1);
    _scopeEnds.RemoveAt(_scopeEnds.Count - 1);
  }

  // `for` and `then` only exist as pipe stages, so they are always recorded.
  private void RecordStage(Span span, TypeSymbol type)
  {
    _stages.Add(new CheckedStage(span.End, type));
  }

  private void Record(Span span, string name, Variable variable)
  {
    if (name == "" || variable.Definition is null || name.StartsWith(ParameterDeclaration.HiddenPrefix))
    {
      return;
    }

    _symbols.Add(new CheckedSymbol(span, name, variable.Type, variable.Mutable, variable.Kind, variable.Definition,
      variable.Function));
  }

  // A parameter's span covers `name: type`; the name is its start, on one
  // line, since identifiers are ASCII.
  private static Span ParameterNameSpan(ParameterDeclaration parameter)
  {
    if (parameter.Pattern is { } pattern)
    {
      return pattern.Span;
    }

    var start = parameter.Span.Start;
    var length = parameter.Name.Length;
    return new Span(start, start with { Index = start.Index + length, Column = start.Column + length });
  }

  private void Expect(TypeSymbol expected, TypeSymbol actual, Span span, DiagnosticLabel? related = null)
  {
    Infer(expected, actual);
    expected = Resolve(expected);
    // An optional of a type not known when it was read is as free as it
    // was then, unless an optional is wanted
    if (IsOptionalOfHole(actual, out var hole) && expected is not OptionalTypeSymbol)
    {
      actual = hole;
    }

    actual = Resolve(actual);
    if (TypeSymbol.IsAssignable(expected, actual))
    {
      return;
    }

    var (shownExpected, shownActual) = Shown(expected, actual);
    var fromFor = FromFor(expected, actual, span);
    _diagnostics.Report($"expected {shownExpected}, found {shownActual}", span,
      hint: fromFor ? "a 'for' gives a list of its rounds' values" : null,
      related: related is null ? null : [related],
      notes: fromFor
        ? ["take one with '>> get(0)', search with std.lists.find, or change a variable in the loop with '=>'"]
        : null,
      fixes: ConversionFixes(expected, actual, span));
  }

  // Where a `for` gave a list (or a name bound from one does): the places,
  // so a list where one of its items was wanted can say why.
  private readonly HashSet<Span> _forValues = [];

  // The names bound from a `for`, `… >> for k { … } -> k`.
  private readonly HashSet<Variable> _listsFromFor = new(ReferenceEqualityComparer.Instance);

  // A `for`'s list where one value was wanted: a `for` is a list of its
  // rounds' values, not the value a searching loop found.
  private bool FromFor(TypeSymbol expected, TypeSymbol actual, Span span) =>
    _forValues.Contains(span) && actual is ListTypeSymbol list && expected is not ListTypeSymbol
    && TypeSymbol.IsAssignable(expected, list.Element);

  private Variable? Lookup(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var variable))
      {
        return variable;
      }
    }

    return null;
  }
}

using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// Functions that read their type parameter while compiling: `check[T]`
// whose body uses `T` as a value (`std.reflect.fields(T)`). Such a body
// isn't checked as written, since what it means depends on T; each call
// with a concrete type gets a copy of the function for that type (see
// ComptimeExpander), checked with T fixed, and the call goes to the copy.
// Copies are made once the file is checked, so a type told only later in
// the flow is known, and a copy's own calls may ask for more.
internal partial class TypeChecker : IComptimeHost
{
  private readonly HashSet<FunctionDeclaration> _comptimeFunctions = new(ReferenceEqualityComparer.Instance);

  // Calls waiting for a copy, with the checker of the module declaring the
  // function (this one for its own) and that module's path (null here).
  private readonly List<(CallExpression Call, FunctionDeclaration Function, FunctionTypeSymbol Signature,
    Dictionary<string, TypeSymbol> Bindings, TypeChecker Owner, string? Module)> _comptimeCalls = [];

  // `use common.{check·1}` for a copy a bare name called (`use common.check`),
  // so the compiler finds it as it found the function.
  private readonly List<UseDeclaration> _copyUses = [];

  private readonly List<(FunctionDeclaration Function, IReadOnlyList<TypeSymbol> Types, FunctionDeclaration Copy)>
    _copies = [];

  private readonly List<(FunctionDeclaration Copy, FunctionDeclaration Function, FunctionTypeSymbol Signature,
    Dictionary<string, TypeSymbol> Types)> _copiesToCheck = [];

  private readonly List<(CallExpression Call, CallExpression Rewritten)> _copyCalls = [];

  // While a copy's body is checked: what its type parameters stand for.
  private Dictionary<string, TypeSymbol>? _concreteTypes;

  // While a reflecting function's body is checked as written: its
  // reflection is unknown, and its calls to other reflecting functions are
  // for its copies to make.
  private bool _inReflectingBody;

  // The copies made, for the compilers to compile with the file's functions.
  internal IReadOnlyList<FunctionDeclaration> Copies => [.. _copies.Select(c => c.Copy)];

  private readonly Dictionary<FunctionDeclaration, FunctionDeclaration> _emptied = new(ReferenceEqualityComparer.Instance);

  // The function with an empty body, made once and with its signature, so
  // the compilers see one function each time they ask.
  private FunctionDeclaration Emptied(FunctionDeclaration function)
  {
    if (!_emptied.TryGetValue(function, out var emptied))
    {
      emptied = function with { Body = function.Body with { Statements = [] } };
      _emptied[function] = emptied;
      if (_functionSignatures.TryGetValue(function, out var signature))
      {
        _functionSignatures[emptied] = signature;
      }
    }

    return emptied;
  }

  // Functions that aren't generic but read something while compiling
  // (`std.reflect.attribute(handler, Route)`): worked out once, in their
  // own place, under their own name.
  private readonly HashSet<FunctionDeclaration> _inPlace = new(ReferenceEqualityComparer.Instance);

  private static readonly ConditionalWeakTable<FunctionDeclaration, FunctionDeclaration> InPlaceBodies = new();

  // The function as the compilers see it: a function worked out in place
  // is its expansion.
  internal static FunctionDeclaration AsCompiled(FunctionDeclaration function) =>
    InPlaceBodies.TryGetValue(function, out var expanded) ? expanded : function;

  // The top-level statements as checked and compiled: worked out in place
  // when any reads something while compiling (`std.reflect.name(Point)`).
  private IReadOnlyList<Statement> _topLevel = [];

  private IReadOnlyList<Statement> ExpandTopLevel()
  {
    if (!_program.Statements.Any(statement =>
          Descendants(statement).OfType<CallExpression>().Any(c => ReflectMember(c.Callee) is not null)))
    {
      return _program.Statements;
    }

    var problems = new List<Diagnostic>();
    var topExpander = Expander(problems);
    var expanded = topExpander.ExpandTopLevel(_program.Statements);
    problems.AddRange(topExpander.Raised);
    foreach (var problem in problems)
    {
      _diagnostics.Report(problem.Message, problem.Span, hint: problem.Hint);
    }

    return expanded;
  }

  private void FindComptimeFunctions()
  {
    // comptime parameters are copied for each call, which only top-level
    // functions are
    var elsewhere = _program.Functions.SelectMany(f => Descendants(f.Body))
      .Concat(_program.Statements.SelectMany(Descendants))
      .OfType<LocalFunctionStatement>().Select(l => l.Function)
      .Concat(_program.Impls.SelectMany(i => i.Functions))
      .Concat(_program.Traits.SelectMany(t => t.Functions).Select(f => f.Default).OfType<FunctionDeclaration>());
    foreach (var parameter in elsewhere.SelectMany(f => f.Parameters).Where(p => p.IsComptime))
    {
      _diagnostics.Report("only a top-level function's parameter can be comptime", parameter.ComptimeSpan ?? parameter.Span);
    }

    foreach (var function in elsewhere.Where(f => f.ReturnType is { } r && WorkedOutCount(r) > 0))
    {
      ReportWorkedOut(function);
    }

    foreach (var function in _program.Functions)
    {
      var names = TypeParameterNames(function.TypeParameters);
      var descendants = Descendants(function.Body).ToList();
      var used = descendants.OfType<NameExpression>().ToList();
      var reflects = descendants.OfType<CallExpression>().Any(c => ReflectMember(c.Callee) is not null);
      var comptimeParameters = function.Parameters.Any(p => p.IsComptime);
      if (!(function.TypeParameters.Count > 0 && used.Any(n => names.Contains(n.Name))) && !reflects
          && !comptimeParameters)
      {
        if (function.ReturnType is { } returned && WorkedOutCount(returned) > 0)
        {
          ReportWorkedOut(function);
        }

        continue;
      }

      _comptimeFunctions.Add(function);
      if (function.TypeParameters.Count == 0 && !comptimeParameters)
      {
        _inPlace.Add(function);
      }
      // its body is only checked in copies, made later (another file's after
      // this module's warnings), so the uses and functions it names count
      // as used by it already
      var reads = Globals.GetValueOrDefault(function.Name) is { } variable
        ? _functionReads.TryGetValue(variable, out var known) ? known : _functionReads[variable] = []
        : null;
      foreach (var name in used)
      {
        _usedUseNames.Add(name.Name);
        if (reads is not null && Globals.GetValueOrDefault(name.Name) is { Kind: SymbolKind.Function } called)
        {
          reads.Add(called);
        }
      }
    }
  }

  private void QueueComptimeCall(CallExpression e, FunctionDeclaration function, FunctionTypeSymbol signature,
    Dictionary<string, TypeSymbol> bindings)
  {
    if (_inReflectingBody)
    {
      return;
    }

    if (_inPlace.Contains(function))
    {
      return;
    }

    if (_comptimeFunctions.Contains(function))
    {
      _comptimeCalls.Add((e, function, signature, bindings, this, null));
      _askedFrom[e] = _checkingAskedAt ?? StageSpan(e);
      return;
    }

    foreach (var (path, module) in _imports)
    {
      if (module.Owner is { } owner && owner._comptimeFunctions.Contains(function)
                                    && !owner._inPlace.Contains(function))
      {
        _comptimeCalls.Add((e, function, signature, bindings, owner, path));
        _askedFrom[e] = _checkingAskedAt ?? StageSpan(e);
        return;
      }
    }
  }

  private void MakeComptimeCopies()
  {
    FinishOwners();

    foreach (var function in _inPlace.Where(f => !InPlaceBodies.TryGetValue(f, out _)))
    {
      var problems = new List<Diagnostic>();
      var placeExpander = Expander(problems);
      var expanded = placeExpander.ExpandInPlace(function);
      problems.AddRange(placeExpander.Raised);
      foreach (var problem in problems)
      {
        _diagnostics.Report(problem.Message, problem.Span, hint: problem.Hint);
      }

      InPlaceBodies.AddOrUpdate(function, expanded);
      if (_functionSignatures.TryGetValue(function, out var signature))
      {
        _functionSignatures[expanded] = signature;
        _copiesToCheck.Add((expanded, function, signature, []));
      }
    }

    while (_comptimeCalls.Count > 0 || _copiesToCheck.Count > 0)
    {
      foreach (var waiting in _comptimeCalls.ToList())
      {
        _comptimeCalls.Remove(waiting);
        var (call, function, signature, bindings, owner, module) = waiting;
        var types = new Dictionary<string, TypeSymbol>();
        var concrete = true;
        foreach (var parameter in function.TypeParameters)
        {
          var type = Resolve(bindings.GetValueOrDefault(parameter.Name, TypeSymbol.Unknown));
          if (!IsConcrete(type))
          {
            _diagnostics.Report(
              $"'{function.Name}' reads its type while compiling, so it needs a known type here, not {type}",
              call.Span, hint: "call it where the type is known, or annotate the value");
            concrete = false;
            break;
          }

          types[parameter.Name] = type;
        }

        // the types given to `comptime t: type` and what each `_` of the
        // return type was worked out to be
        foreach (var name in ExtraTypeNames(function))
        {
          types[name] = Resolve(bindings.GetValueOrDefault(name, TypeSymbol.Unknown));
        }

        if (!concrete)
        {
          continue;
        }

        if (ComptimeArguments(call, function) is not { } known)
        {
          continue;
        }

        var writable = WriteInto(owner);
        writable.NoteWrite(this);
        var copy = writable.CopyFor(function, signature, types, known, _askedFrom.GetValueOrDefault(call, call.Span));
        if (writable != this)
        {
          _ownersToFinish.Add(writable);
        }

        var at = Generated(call.Callee.Span.Start);
        Expression callee = new NameExpression(copy.Name, at);
        if (module is not null && call.Callee is FieldExpression path)
        {
          callee = path with { Name = copy.Name, Span = at };
        }
        else if (module is not null)
        {
          _copyUses.Add(new UseDeclaration([.. module.Split('.').Select(p => new UseName(p, at))], null,
            [new UseItem(new UseName(copy.Name, at), null, at)], at));
        }

        // the types given to `comptime t: type` parameters only existed
        // while compiling: the copy knows them
        var rewritten = call with
        {
          Callee = callee,
          Arguments = [.. call.Arguments.Where((_, i) => i >= function.Parameters.Count || !TakesAType(function.Parameters[i]))],
        };
        _functionTargets[rewritten] = copy;
        SpreadRewrites.Set(call, rewritten);
        _copyCalls.Add((call, rewritten));
      }

      // the other modules' copies checked once all the calls asked for
      // theirs: checking a module's copies resolves all it recorded again
      FinishOwners();

      foreach (var (copy, function, signature, types) in _copiesToCheck.ToList())
      {
        _copiesToCheck.Remove((copy, function, signature, types));
        // calls the copy makes are asked for by the call it was made for
        _checkingAskedAt = _askedAt.GetValueOrDefault(copy);
        _typeParameters = FunctionTypeParameterNames(function);
        EnterConstraints(function);
        if (_implCopyConditions.TryGetValue(copy, out var conditions))
        {
          _typeParameters = new HashSet<string>([.. _typeParameters, .. conditions.Select(c => c.TypeParameter)]);
          foreach (var (typeParameter, trait, written) in conditions)
          {
            if (!_constraints.TryGetValue(typeParameter, out var list))
            {
              list = [];
              _constraints[typeParameter] = list;
            }

            list.Add((trait, written));
          }
        }

        _concreteTypes = types;
        // what a copy reads, the function it was made from reads
        _currentFunction = Globals.GetValueOrDefault(function.Name) ?? Globals[copy.Name];
        // an impl's copy reports at the derive that asked for it, as the
        // file deriving it sees it
        var site = _implCopySites.GetValueOrDefault(copy);
        var bag = _diagnostics;
        if (site.Requester is not null)
        {
          _diagnostics = new DiagnosticBag();
          _copyRequester = site.Requester;
        }

        // a function's copy reports at the call that asked for it, since
        // what is wrong comes from what the call gave it
        var asked = site.Requester is null && _askedAt.TryGetValue(copy, out var at) ? at : null;
        if (asked is not null)
        {
          _diagnostics = new DiagnosticBag();
        }

        CheckFunctionBody(copy.Parameters, (FunctionTypeSymbol)TypeSymbol.Substitute(signature, types), copy.Body,
          copy.ReturnType, $"'{function.Name}'");
        if (site.Requester is not null)
        {
          foreach (var problem in _diagnostics)
          {
            bag.Report(problem.Message, site.At, hint: problem.Hint,
              related: [.. problem.RelatedLabels, new DiagnosticLabel(problem.Span, $"in {site.Trait}'s default body")],
              notes: problem.NoteLines);
          }

          _diagnostics = bag;
          _copyRequester = null;
        }

        if (asked is not null)
        {
          foreach (var problem in _diagnostics)
          {
            // one the body as written has too is the function's own mistake
            if (bag.Any(d => d.Message == problem.Message && SamePlace(d.Span, problem.Span)))
            {
              continue;
            }

            bag.Report(problem.Message, asked, hint: problem.Hint,
              related: [.. problem.RelatedLabels, new DiagnosticLabel(problem.Span, $"in '{function.Name}', for this call")],
              notes: problem.NoteLines);
          }

          _diagnostics = bag;
        }

        _currentFunction = null;
        _checkingAskedAt = null;
        _concreteTypes = null;
        _constraints = [];
        _typeParameters = NoTypeParameters;
      }
    }
  }

  // The modules this one asked for copies (another module's function's
  // for a comptime call, a trait's default body's for an impl), their
  // copies checked.
  private void FinishOwners()
  {
    foreach (var owner in _ownersToFinish.ToList())
    {
      owner.NoteWrite(this);
      owner.CheckCopies();
    }

    _ownersToFinish.Clear();
  }

  // Whether two spans cover the same text, one of them maybe in a copy.
  private static bool SamePlace(Span a, Span b) =>
    a.Start.File == b.Start.File && a.Start.Line == b.Start.Line && a.Start.Column == b.Start.Column &&
    a.End.Line == b.End.Line && a.End.Column == b.End.Column;

  // A module's copies asked for by another file, checked and resolved at
  // once (this module's own Check is over).
  private void CheckCopies()
  {
    MakeComptimeCopies();
    CheckPendingFallbacks();
    ResolvePendingDictionaries();
    FinishComptimeCalls();
    ResolveRecords();
  }

  // After the dictionaries are resolved: a call sent to a copy passes the
  // same, and has the same type.
  private void FinishComptimeCalls()
  {
    foreach (var (call, rewritten) in _copyCalls)
    {
      if (_traitDictionaries.TryGetValue(call, out var dictionaries))
      {
        _traitDictionaries[rewritten] = dictionaries;
      }

      if (_expressionTypes.TryGetValue(call, out var type))
      {
        _expressionTypes[rewritten] = type;
      }
    }
  }

  private static bool IsConcrete(TypeSymbol type) =>
    type != TypeSymbol.Unknown && type is not TypeParameterSymbol && TypeParametersIn(type).All(_ => false)
    && type switch
    {
      ListTypeSymbol t => IsConcrete(t.Element),
      OptionalTypeSymbol t => IsConcrete(t.Inner),
      MapTypeSymbol t => IsConcrete(t.Key) && IsConcrete(t.Value),
      TupleTypeSymbol t => t.Elements.All(IsConcrete),
      _ => true,
    };

  private FunctionDeclaration CopyFor(FunctionDeclaration function, FunctionTypeSymbol signature,
    Dictionary<string, TypeSymbol> types, IReadOnlyDictionary<string, ComptimeValue>? values = null,
    Span? askedAt = null)
  {
    values ??= new Dictionary<string, ComptimeValue>();
    var key = function.TypeParameters.Select(p => types[p.Name]).ToList();
    var valueKeys = function.Parameters.Where(p => p.IsComptime)
      .Select(p => values.TryGetValue(p.Name, out var v) ? ComptimeKey(v) : null).ToList();
    if (_copies.FirstOrDefault(c => ReferenceEquals(c.Function, function) && c.Types.SequenceEqual(key)
                                    && _copyValueKeys.GetValueOrDefault(c.Copy) is { } known
                                    && known.SequenceEqual(valueKeys))
        is { Copy: { } found })
    {
      return found;
    }

    var problems = new List<Diagnostic>();
    var expander = Expander(problems);
    var copy = expander.Expand(function, types, $"{function.Name}·{_copies.Count + 1}", values);
    _copyValueKeys[copy] = valueKeys;
    if (askedAt is { } asked)
    {
      _askedAt[copy] = asked;
    }

    foreach (var problem in problems)
    {
      _diagnostics.Report(problem.Message, problem.Span, hint: problem.Hint);
    }

    // what the function says is wrong with this call, at the call
    foreach (var raised in expander.Raised)
    {
      _diagnostics.Report(raised.Message, askedAt ?? raised.Span,
        related: askedAt is null ? null : [new DiagnosticLabel(raised.Span, $"'{function.Name}' says so here")]);
    }

    _copies.Add((function, key, copy));
    // a parameter given a type is left out of the copy, which knows it, as
    // it knows what each `_` of its return type is
    signature = signature with
    {
      Parameters = [.. signature.Parameters.Where((_, i) => i >= function.Parameters.Count || !TakesAType(function.Parameters[i]))],
    };
    var extras = ExtraTypeNames(function).ToList();
    if (extras.Count > 0)
    {
      var fixedTypes = function.TypeParameters.ToDictionary(p => p.Name, TypeSymbol (p) => new TypeParameterSymbol(p.Name));
      foreach (var name in extras)
      {
        fixedTypes[name] = types.GetValueOrDefault(name, TypeSymbol.Unknown);
      }

      signature = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, fixedTypes);
    }
    _functionSignatures[copy] = signature;
    var variable = new Variable((FunctionTypeSymbol)TypeSymbol.Substitute(signature, NoBindings), false,
      SymbolKind.Function, copy.NameSpan, copy, Signature: signature);
    Globals[copy.Name] = variable;
    // a copy that says what is wrong with its call isn't checked: what is
    // wrong in it follows from that
    if (expander.Raised.Count == 0)
    {
      _copiesToCheck.Add((copy, function, signature, types));
    }

    return copy;
  }

  private ComptimeExpander Expander(List<Diagnostic> problems) => new(this, problems);

  // The last number given to code worked out while compiling (see
  // IComptimeHost.NextOrdinal); a fork goes on from its checker's.
  private int _ordinals = 3_000_000;

  // Where this checker's numbers start: the native backend's own checkers
  // of the standard library's files count apart from the program's
  // checkers of the same files, whose code it compiles alongside.
  internal int FirstOrdinal
  {
    init => _ordinals = value;
  }

  int IComptimeHost.NextOrdinal() => ++_ordinals;

  // `_` in a return type is worked out by each copy, which only a function
  // read while compiling gets.
  private void ReportWorkedOut(FunctionDeclaration function)
  {
    _diagnostics.Report("'_' in a return type is worked out by each copy of the function, so only one that reads types while compiling can have it",
      function.ReturnType!.Span, hint: "write the type");
  }

  // The names a function's type parameters don't list: its `comptime t:
  // type` parameters and the `_`s of its return type.
  private static IEnumerable<string> ExtraTypeNames(FunctionDeclaration function) =>
    FunctionTypeParameterNames(function).Except(function.TypeParameters.Select(p => p.Name));

  // The type an argument given to `comptime t: type` names, when it is known
  // here.
  private TypeSymbol? TypeArgument(Expression argument) =>
    (ComptimeExpander.ForwardedArgument(argument) ?? Expander([]).Known(argument)) is TypeValue value
      ? value.Type
      : BuiltinTypeNamed(argument);

  [ThreadStatic] private static int _workingOut;

  // What each `_` of a reflecting function's return type stands for at this
  // call: the copy the call gets is made and checked now, in a fork of the
  // checker the function belongs to, with each `_` a hole its body fills.
  // So the flow after the call knows the type (`field("tags")` gives an
  // On[User, [string]]). The real copy is made with the others, later.
  private void WorkOutReturnType(CallExpression e, FunctionDeclaration function, FunctionTypeSymbol signature,
    Dictionary<string, TypeSymbol> withHoles)
  {
    var open = ExtraTypeNames(function).Where(n => n.StartsWith(WorkedOutPrefix, StringComparison.Ordinal)
                                                   && !IsConcrete(Resolve(withHoles.GetValueOrDefault(n, TypeSymbol.Unknown))))
      .ToList();
    if (open.Count == 0 || _inReflectingBody || _workingOut > 8)
    {
      return;
    }

    var owner = _comptimeFunctions.Contains(function)
      ? this
      : _imports.Select(i => i.Value.Owner).FirstOrDefault(o => o is not null && o._comptimeFunctions.Contains(function));
    if (owner is null)
    {
      return;
    }

    var types = new Dictionary<string, TypeSymbol>();
    foreach (var name in FunctionTypeParameterNames(function).Except(open))
    {
      var type = Resolve(withHoles.GetValueOrDefault(name, TypeSymbol.Unknown));
      if (!IsConcrete(type))
      {
        return;
      }

      types[name] = type;
    }

    var bag = _diagnostics;
    _diagnostics = new DiagnosticBag();
    var values = ComptimeArguments(e, function);
    _diagnostics = bag;
    if (values is null)
    {
      return;
    }

    var fork = owner.Fork(new DiagnosticBag());
    fork.StartClean();
    var copy = fork.CopyFor(function, signature, types, values);
    var holes = open.ToDictionary(n => n, _ => fork.NewHole());
    foreach (var (name, hole) in holes)
    {
      types[name] = hole;
    }

    fork._typeParameters = FunctionTypeParameterNames(function);
    fork.EnterConstraints(function);
    fork._concreteTypes = types;
    _workingOut++;
    try
    {
      var full = (FunctionTypeSymbol)TypeSymbol.Substitute(signature with
      {
        Parameters = [.. signature.Parameters.Where((_, i) => i >= function.Parameters.Count || !TakesAType(function.Parameters[i]))],
      }, types);
      fork.CheckFunctionBody(copy.Parameters, full, copy.Body, copy.ReturnType, $"'{function.Name}'");
    }
    finally
    {
      _workingOut--;
    }

    foreach (var (name, hole) in holes)
    {
      var found = fork.Resolve(hole);
      if (IsConcrete(found))
      {
        Infer(withHoles[name], found);
      }
    }
  }

  // A fork that checks a copy as if at the top: no locals, loops or
  // function around it.
  private void StartClean()
  {
    Unsafe.AsRef(in _scopes).RemoveRange(1, _scopes.Count - 1);
    _scopeEnds.Clear();
    _pipedValueTypes.Clear();
    _loopBreaks.Clear();
    _returnType = null;
    _inferredReturns = null;
    _inReflectingBody = false;
    _currentFunction = null;
    _concreteTypes = null;
    _checkingAskedAt = null;
  }

  // What the comptime parameters of each copy were given, as keys: two
  // calls giving the same values share a copy.
  private readonly Dictionary<FunctionDeclaration, List<object?>> _copyValueKeys =
    new(ReferenceEqualityComparer.Instance);

  // A function by its declaration (two files' `get_user`s are two), a plain
  // value by itself.
  private static object? ComptimeKey(ComptimeValue value) => value switch
  {
    FunctionValue f => f.Key ?? f.Name,
    PlainValue p => p.Value ?? ComptimeNoneKey,
    _ => value,
  };

  private static readonly object ComptimeNoneKey = new();

  // The program's call each copy was first made for, which a copy made
  // for a call inside it is asked for by too, so what a library says is
  // wrong (std.reflect.compile_error) lands on the program's call.
  private readonly Dictionary<FunctionDeclaration, Span> _askedAt = new(ReferenceEqualityComparer.Instance);

  private readonly Dictionary<CallExpression, Span> _askedFrom = new(ReferenceEqualityComparer.Instance);

  private Span? _checkingAskedAt;

  // A call as written: a piped one from its callee (`sluss.get(…)` in a
  // flow, not the whole flow before it).
  private static Span StageSpan(CallExpression e) =>
    e.IsPiped ? new Span(e.Callee.Span.Start, e.Span.End) : e.Span;

  // The values a call gives its function's comptime parameters, by name,
  // or null when one isn't known while compiling (reported at it).
  private Dictionary<string, ComptimeValue>? ComptimeArguments(CallExpression call, FunctionDeclaration function)
  {
    var values = new Dictionary<string, ComptimeValue>();
    var evaluator = Expander([]);
    for (var i = 0; i < function.Parameters.Count; i++)
    {
      var parameter = function.Parameters[i];
      if (!parameter.IsComptime || i >= call.Arguments.Count)
      {
        continue;
      }

      var argument = call.Arguments[i];
      var value = ComptimeExpander.ForwardedArgument(argument) ?? evaluator.Known(argument);
      if (TakesAType(parameter))
      {
        if (value is not TypeValue && ComptimeExpander.ForwardedArgument(argument) is null
            && BuiltinTypeNamed(argument) is { } builtin)
        {
          value = new TypeValue(builtin);
        }

        if (value is not TypeValue)
        {
          _diagnostics.Report($"'{parameter.Name}' takes a type, such as a struct's name or a field's type",
            argument.Span, hint: "give it a type known while compiling (User, field.type, T)");
          return null;
        }

        values[parameter.Name] = value;
        continue;
      }

      if (value is not (PlainValue or FunctionValue or ComptimeList))
      {
        _diagnostics.Report(
          $"'{parameter.Name}' is a comptime parameter of '{function.Name}', so it needs a value known while compiling",
          argument.Span, hint: "give it a literal, or a function's name");
        return null;
      }

      values[parameter.Name] = value;
    }

    return values;
  }

  // A trait's default body that reads Self while compiling
  // (`std.reflect.fields(Self)`, any std.reflect call): each impl leaving it
  // out gets a copy of it for its type.
  private bool ReflectsWhileCompiling(FunctionDeclaration defaultBody)
  {
    var descendants = Descendants(defaultBody.Body).ToList();
    return descendants.OfType<NameExpression>().Any(n => n.Name == "Self")
           || descendants.OfType<CallExpression>().Any(c => ReflectMember(c.Callee) is not null);
  }

  // The checker of the file declaring a trait: this one, or a module's.
  private TypeChecker? OwnerOf(TraitDefinition trait) =>
    _program.Traits.Contains(trait.Declaration)
      ? this
      : _imports.Values.Select(m => m.Owner).FirstOrDefault(o => o is not null && o._program.Traits.Contains(trait.Declaration));

  // The file's trait defaults that read Self while compiling: only their
  // copies are compiled.
  private readonly HashSet<FunctionDeclaration> _reflectingDefaults = new(ReferenceEqualityComparer.Instance);

  // Modules whose copies this file asked for, checked once its impls are known.
  private readonly HashSet<TypeChecker> _ownersToFinish = [];

  private readonly List<(FunctionDeclaration Default, TypeSymbol Type, FunctionDeclaration Copy)> _implCopies = [];

  // A default body copied for an impl's type: an impl function of this
  // module (compiled with its impls, so every file reaches it as it reaches
  // an impl's function), checked with Self as the type.
  // Where each impl copy was asked for (the derive), and by which file's
  // checker: what goes wrong in it is reported there.
  private readonly Dictionary<FunctionDeclaration, (TypeChecker Requester, Span At, string Trait)> _implCopySites =
    new(ReferenceEqualityComparer.Instance);

  // While an impl copy is checked: the file that asked for it.
  private TypeChecker? _copyRequester;

  // A conditional impl's copies: its type parameters with their traits.
  private readonly Dictionary<FunctionDeclaration,
      IReadOnlyList<(string TypeParameter, TraitDefinition Trait, string Written)>> _implCopyConditions =
    new(ReferenceEqualityComparer.Instance);

  private FunctionDeclaration ImplCopyFor(FunctionDeclaration defaultBody, FunctionTypeSymbol signature, TypeSymbol type,
    TypeChecker requester, Span at, string trait,
    IReadOnlyList<(string TypeParameter, TraitDefinition Trait, string Written)> conditions)
  {
    if (_implCopies.FirstOrDefault(c => ReferenceEquals(c.Default, defaultBody) && c.Type == type) is { Copy: { } known })
    {
      return known;
    }

    var types = new Dictionary<string, TypeSymbol> { ["Self"] = type };
    var problems = new List<Diagnostic>();
    var implExpander = Expander(problems);
    var copy = implExpander.Expand(defaultBody, types, $"{defaultBody.Name}·{_implCopies.Count + 1}") with
    {
      TypeParameters = [],
    };
    foreach (var problem in problems)
    {
      _diagnostics.Report(problem.Message, problem.Span, hint: problem.Hint);
    }

    // what the default body says is wrong with the type, at the derive
    foreach (var raised in implExpander.Raised)
    {
      _diagnostics.Report(raised.Message, at, related: [new DiagnosticLabel(raised.Span, $"in {trait}'s default body")]);
    }

    _implCopies.Add((defaultBody, type, copy));
    _implCopySites[copy] = (requester, at, trait);
    // for a conditional impl, Self holds its type parameters: the copy sees
    // them, with their traits, and copies in their dictionaries
    if (conditions.Count > 0)
    {
      _implCopyConditions[copy] = conditions;
      var captures = conditions.Where(c => !SameTrait(c.Trait, _ordered))
        .Select(c => Fors.TraitNames.DictionaryParameter(c.TypeParameter, c.Written)).ToList();
      if (captures.Count > 0)
      {
        ImplCaptures.Set(copy, captures);
      }
    }
    _functionSignatures[copy] = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, types);
    _copiesToCheck.Add((copy, defaultBody, signature, types));
    _defaultImplFunctions.Add(copy);
    return copy;
  }

  string? IComptimeHost.ReflectMember(Expression callee) => ReflectMember(callee);

  TraitDefinition? IComptimeHost.TraitNamed(Expression expression) => TraitNamed(expression);

  private TraitDefinition? TraitNamed(Expression expression) =>
    CalleeName(expression) is { } name ? _traits.GetValueOrDefault(name) ?? _traits.GetValueOrDefault(ResolveAlias(name)) : null;

  bool IComptimeHost.Implements(TypeSymbol type, TraitDefinition trait)
  {
    if (type == TypeSymbol.Unknown || type == TypeSymbol.Never)
    {
      return false;
    }

    if (_ordered is not null && SameTrait(trait, _ordered))
    {
      return IsOrdered(type);
    }

    if (_number is not null && SameTrait(trait, _number))
    {
      return type == TypeSymbol.Int || type == TypeSymbol.Float;
    }

    return FindImpl(trait, type) is not null;
  }

  string? IComptimeHost.StringsMember(Expression callee) => MemberOf(callee, "std.strings");

  string? IComptimeHost.ListsMember(Expression callee) => MemberOf(callee, "std.lists");

  TypeSymbol? IComptimeHost.TypeNamed(Expression expression) => TypeNamed(expression);

  IReadOnlyList<FieldValue>? IComptimeHost.FieldsOf(TypeSymbol type) => FieldsOf(type);

  IReadOnlyList<ComptimeStruct> IComptimeHost.AttributesOf(TypeSymbol type) => AttributesOf(type);

  IReadOnlyList<CaseValue>? IComptimeHost.CasesOf(TypeSymbol type) => CasesOf(type);

  FunctionValue? IComptimeHost.FunctionNamed(Expression expression) => FunctionNamed(expression);

  bool IComptimeHost.TakesAType(Expression callee, int index) =>
    CalleeName(callee) is { } name
    && (name.Contains('.') ? _moduleNatives.GetValueOrDefault(ResolveAlias(name)) : Globals.GetValueOrDefault(name))
      is { Kind: SymbolKind.Function, Function: { } function }
    && index < function.Parameters.Count && TakesAType(function.Parameters[index]);

  string IComptimeHost.HiddenName(object target)
  {
    switch (target)
    {
      case StructDefinition definition:
      {
        var name = HiddenTypeNames.For(definition, definition.Name);
        _structs[name] = definition;
        if (!HiddenTypeNames.HasDeclaration(definition))
        {
          // the declaration as written first, so a default making this
          // struct again doesn't come back here
          HiddenTypeNames.SetDeclaration(definition, definition.Declaration);
          var types = definition.Fields.ToDictionary(f => f.Name, f => f.Type);
          HiddenTypeNames.SetDeclaration(definition, definition.Declaration with
          {
            Fields =
            [
              .. definition.Declaration.Fields.Select(f => f.Default is { } written && types.TryGetValue(f.Name, out var type)
                ? f with { Default = HiddenDefaults.Rewrite(written, type, ((IComptimeHost)this).HiddenName, s => s, e => e) }
                : f),
            ],
          });
        }

        return name;
      }
      case EnumCaseInfo info:
      {
        var name = HiddenTypeNames.For(info, info.Name);
        _caseTable[name] = info;
        return name;
      }
      case EnumDefinition definition:
      {
        var name = HiddenTypeNames.For(definition, definition.Name);
        _enumTable[name] = definition;
        return name;
      }
      default:
        throw new System.Diagnostics.UnreachableException($"no hidden name for {target}");
    }
  }

  ComptimeStruct? IComptimeHost.StructValue(StructTypeSymbol type, IReadOnlyList<Expression> arguments)
  {
    var fields = new Dictionary<string, ComptimeValue>();
    foreach (var field in type.Definition.Declaration.Fields)
    {
      if (field.Default is { } value && PlainOf(value) is { } plain)
      {
        fields[field.Name] = plain;
      }
    }

    foreach (var argument in arguments)
    {
      if (argument is not NamedArgumentExpression named || PlainOf(named.Value) is not { } plain)
      {
        return null;
      }

      fields[named.Name] = plain;
    }

    return new ComptimeStruct(type.Definition, fields);
  }

  // An enum's cases while compiling: name and attributes.
  private static IReadOnlyList<CaseValue>? CasesOf(TypeSymbol type) =>
    type is EnumTypeSymbol enumType
      ? [.. enumType.Definition.Cases.Select(info => new CaseValue(info.Name,
          [.. info.Declaration.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()], info, enumType))]
      : null;

  // A function of the program's own an expression names (a name, or a
  // path through a module), with its attributes and parameters.
  private FunctionValue? FunctionNamed(Expression expression)
  {
    if (CalleeName(expression) is not { } name)
    {
      return null;
    }

    var variable = name.Contains('.')
      ? _moduleNatives.GetValueOrDefault(ResolveAlias(name))
      : Globals.GetValueOrDefault(name);
    if (variable is not { Kind: SymbolKind.Function, Function: { } function })
    {
      return null;
    }

    var parameterTypes = (variable.Signature ?? variable.Type as FunctionTypeSymbol)?.Parameters;
    var parameters = function.Parameters.Select((p, i) => new ParameterValue(p.Name,
      parameterTypes is not null && i < parameterTypes.Count ? parameterTypes[i] : TypeSymbol.Unknown,
      [.. p.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()])).ToList();
    return new FunctionValue(function.Name, expression,
      [.. function.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()], parameters)
    {
      Key = function,
      ReturnType = (variable.Signature ?? variable.Type as FunctionTypeSymbol)?.ReturnType ?? TypeSymbol.Unknown,
    };
  }

  // The std.reflect function a callee names (`std.reflect.fields`,
  // `reflect.fields` after `use std.reflect`, or a name a `use` brings in),
  // or null.
  private string? ReflectMember(Expression callee) => MemberOf(callee, "std.reflect");

  // The member of a standard module a callee names (`fields` for
  // `std.reflect.fields`, `reflect.fields` after `use std.reflect`, or a
  // name a `use` brings in), or null.
  private string? MemberOf(Expression callee, string module)
  {
    if (CalleeName(callee) is not { } name)
    {
      return null;
    }

    var full = ResolveAlias(name);
    if (full.StartsWith(module + ".", StringComparison.Ordinal) && !full[(module.Length + 1)..].Contains('.'))
    {
      return full[(module.Length + 1)..];
    }

    if (name.Contains('.'))
    {
      return null;
    }

    foreach (var use in _program.Uses)
    {
      var path = string.Join('.', use.Path.Select(p => p.Text));
      if (path == module && use.Items?.FirstOrDefault(i => (i.Alias ?? i.Name).Text == name) is { } item)
      {
        return item.Name.Text;
      }

      if (use.Items is null && path.StartsWith(module + ".", StringComparison.Ordinal)
                            && (use.Alias ?? use.Path[^1]).Text == name)
      {
        return use.Path[^1].Text;
      }
    }

    return null;
  }

  // A struct or enum an expression names, as a type.
  private TypeSymbol? TypeNamed(Expression expression)
  {
    if (CalleeName(expression) is not { } name)
    {
      return null;
    }

    if (_structs.GetValueOrDefault(name) is { } structType)
    {
      return new StructTypeSymbol(structType, [.. structType.TypeParameters.Select(_ => TypeSymbol.Unknown)]);
    }

    return _enumTypes.GetValueOrDefault(name) is { } enumType
      ? new EnumTypeSymbol(enumType, [.. enumType.TypeParameters.Select(_ => TypeSymbol.Unknown)])
      : null;
  }

  // A struct's fields while compiling: name, type and attributes.
  private static IReadOnlyList<FieldValue>? FieldsOf(TypeSymbol type)
  {
    if (type is not StructTypeSymbol structType)
    {
      return null;
    }

    var declared = structType.Definition.Declaration.Fields.ToDictionary(f => f.Name);
    return
    [
      .. structType.Fields.Select(f => new FieldValue(f.Name, f.Type,
        declared.TryGetValue(f.Name, out var field) ? [.. field.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()] : [])
      {
        Default = declared.TryGetValue(f.Name, out var withDefault) ? withDefault.Default : null,
      }),
    ];
  }

  // A struct's or an enum's own attributes.
  private static IReadOnlyList<ComptimeStruct> AttributesOf(TypeSymbol type) =>
    type switch
    {
      StructTypeSymbol s => [.. s.Definition.Declaration.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()],
      EnumTypeSymbol e => [.. e.Definition.Declaration.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()],
      _ => [],
    };

  // The structs attributes name, as their files' checkers found them, so a
  // copy made elsewhere can read them.
  private static readonly ConditionalWeakTable<AttributeNode, StructDefinition> AttributeStructs = new();

  // The cases holding no values an attribute's fields were given, as the
  // checker of the attribute's file found them.
  private static readonly ConditionalWeakTable<Expression, EnumCaseInfo> AttributeCases = new();

  // An attribute's value field by field: what it gives, then its struct's
  // defaults; null when its struct wasn't found.
  private static ComptimeStruct? AttributeValue(AttributeNode attribute)
  {
    if (!AttributeStructs.TryGetValue(attribute, out var definition))
    {
      return null;
    }

    var fields = new Dictionary<string, ComptimeValue>();
    foreach (var field in definition.Declaration.Fields)
    {
      if (field.Default is { } value && PlainOf(value) is { } plain)
      {
        fields[field.Name] = plain;
      }
    }

    foreach (var argument in attribute.Arguments.OfType<NamedArgumentExpression>())
    {
      if (PlainOf(argument.Value) is { } plain)
      {
        fields[argument.Name] = plain;
      }
    }

    return new ComptimeStruct(definition, fields);
  }

  // A literal value (an attribute holds only values).
  private static ComptimeValue? PlainOf(Expression expression) => expression switch
  {
    IntLiteralExpression e => new PlainValue(e.Value),
    FloatLiteralExpression e => new PlainValue(e.Value),
    StringLiteralExpression e => new PlainValue(e.Value),
    BoolLiteralExpression e => new PlainValue(e.Value),
    NoneLiteralExpression => new PlainValue(null),
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression n } => new PlainValue(-n.Value),
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: FloatLiteralExpression f } => new PlainValue(-f.Value),
    ParenthesizedExpression e => PlainOf(e.Inner),
    NameExpression or FieldExpression when AttributeCases.TryGetValue(expression, out var info) => new CaseNameValue(info),
    ListLiteralExpression e when e.Elements.Select(PlainOf).ToList() is var items && items.All(i => i is not null)
      => new ComptimeList(items!),
    MapLiteralExpression e when e.Entries.Select(entry => (Key: PlainOf(entry.Key), Value: PlainOf(entry.Value))).ToList()
                                  is var entries && entries.All(entry => entry.Key is not null && entry.Value is not null)
      => new ComptimeMap([.. entries.Select(entry => (entry.Key!, entry.Value!))]),
    _ => null,
  };
}

using Fors.Syntax;

namespace Fors.Checking;

// Narrowing: where a condition proves an optional name isn't none, the name
// has the inner type, as in Kotlin and TypeScript. `if x != none { … }`
// narrows x in the then-branch, `x == none` in the else-branch, `&&` and
// `||` pass it on to their right side and to the branch, and a guard, a
// statement `if x == none { return … }` whose branch never finishes,
// narrows x for the rest of its block. A narrowed name is a copy of its
// variable with the inner type and a link to the original, which reads,
// writes and assignments go to. Assigning a narrowed mut variable ends its
// narrowing from there on; a loop that assigns it sees it un-narrowed, since
// a later round could find it none; and a mut global that any function or
// lambda assigns is never narrowed, since a call could change it.
//
// A condition bound to a name narrows where the name is tested, as in
// TypeScript 4.4: after `x != none && x > 0 -> ok`, `if ok { … }` sees x
// narrowed. Only an immutable bind of a bool is such an alias, and only
// the immutable names its condition narrows (parameters, `->` binds, and
// the fields under them) are narrowed through it, since nothing can change
// those between the bind and the test; a name bound again since then is
// another variable and isn't narrowed.
internal partial class TypeChecker
{
  // What each bool alias's condition narrows when it is true and when it is
  // false, worked out where it was bound.
  private readonly Dictionary<Variable, (List<(string Name, Variable Narrowed)> WhenTrue,
    List<(string Name, Variable Narrowed)> WhenFalse)> _conditionAliases = new(ReferenceEqualityComparer.Instance);

  // What an immutable bool bind's value narrows, worked out before its name
  // is declared (`ok && x != none -> ok` reads the ok before it), or null
  // when it narrows nothing.
  private (List<(string Name, Variable Narrowed)> WhenTrue, List<(string Name, Variable Narrowed)> WhenFalse)?
    ConditionNarrowings(Expression condition)
  {
    var whenTrue = Immutable(Narrowings(condition, whenTrue: true));
    var whenFalse = Immutable(Narrowings(condition, whenTrue: false));
    return whenTrue.Count > 0 || whenFalse.Count > 0 ? (whenTrue, whenFalse) : null;

    static List<(string Name, Variable Narrowed)> Immutable(List<(string Name, Variable Narrowed)> narrowings) =>
      [.. narrowings.Where(n => n.Narrowed.NarrowedFrom is { Mutable: false })];
  }

  // Names assigned with `=>` inside any function's or lambda's body.
  private HashSet<string>? _assignedInFunctions;

  // For guards: whether each if's branches never finish.
  private readonly Dictionary<IfExpression, (bool ThenNever, bool ElseNever)> _ifEnds =
    new(ReferenceEqualityComparer.Instance);

  private List<(string Name, Variable Narrowed)> Narrowings(Expression condition, bool whenTrue)
  {
    var result = new List<(string Name, Variable Narrowed)>();
    CollectNarrowings(condition, whenTrue, result);
    if (result.Count == 0)
    {
      return result;
    }

    // A name the condition assigns itself (`x != none && { none => x … }`)
    // may be none again by the time the condition is decided.
    var assigned = AssignedNames(condition).ToHashSet();
    return [.. result.Where(n => !assigned.Contains(Root(n.Name)))];
  }

  private void CollectNarrowings(Expression condition, bool whenTrue, List<(string Name, Variable Narrowed)> result)
  {
    switch (condition)
    {
      case ParenthesizedExpression e:
        CollectNarrowings(e.Inner, whenTrue, result);
        break;
      case UnaryExpression { Operator: UnaryOperator.Not } e:
        CollectNarrowings(e.Operand, !whenTrue, result);
        break;
      case NameExpression e when Lookup(e.Name) is { } alias
                                 && _conditionAliases.TryGetValue(alias, out var narrows):
        // Each name its condition narrows, while it is still that variable.
        foreach (var (name, narrowed) in whenTrue ? narrows.WhenTrue : narrows.WhenFalse)
        {
          if (Lookup(Root(name)) is { } current
              && ReferenceEquals(current.NarrowedFrom ?? current, narrowed.NarrowedFrom))
          {
            result.Add((name, narrowed));
          }
        }

        break;
      case BinaryExpression { Operator: BinaryOperator.And } when whenTrue:
      case BinaryExpression { Operator: BinaryOperator.Or } when !whenTrue:
      {
        var both = (BinaryExpression)condition;
        CollectNarrowings(both.Left, whenTrue, result);
        CollectNarrowings(both.Right, whenTrue, result);
        break;
      }
      case BinaryExpression { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual } e
        when (e.Left, e.Right) is (FieldExpression, NoneLiteralExpression) or (NoneLiteralExpression, FieldExpression):
      {
        var field = (FieldExpression)(e.Left is FieldExpression ? e.Left : e.Right);
        var notNone = e.Operator == BinaryOperator.NotEqual ? whenTrue : !whenTrue;
        if (notNone && NarrowablePath(field) is var (path, root)
            && _fieldTypes.TryGetValue(field, out var type) && type is OptionalTypeSymbol optional)
        {
          result.Add((path, new Variable(optional.Inner, false, SymbolKind.Field, NarrowedFrom: root)));
        }

        break;
      }
      case BinaryExpression { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual } e:
      {
        var name = (e.Left, e.Right) switch
        {
          (NameExpression n, NoneLiteralExpression) => n,
          (NoneLiteralExpression, NameExpression n) => n,
          _ => null,
        };
        var notNone = e.Operator == BinaryOperator.NotEqual ? whenTrue : !whenTrue;
        if (name is not null && notNone && Lookup(name.Name) is { } variable
            && Seen(Resolve(variable.Type)) is OptionalTypeSymbol optional && CanNarrow(name.Name, variable))
        {
          var original = variable.NarrowedFrom ?? variable;
          result.Add((name.Name, original with { Type = optional.Inner, NarrowedFrom = original }));
        }

        break;
      }
    }
  }

  // The type each field read last had, before any narrowing, so a condition
  // comparing it with none knows whether it is optional.
  private readonly Dictionary<FieldExpression, TypeSymbol> _fieldTypes = new(ReferenceEqualityComparer.Instance);

  // Field paths are narrowed as names are, under a key such as "p.next"
  // (no name holds a dot), with the root's variable as NarrowedFrom. Any
  // assignment to the root or under it ends them, since it may change the
  // field. A mut global's paths aren't narrowed: a lambda may read them
  // after they change.
  private static string Root(string name) => name.Split('.')[0];

  // "p.next" and p's variable, for a path of fields from a variable.
  private (string Path, Variable Root)? NarrowablePath(FieldExpression field)
  {
    var names = new List<string>();
    Expression current = field;
    while (current is FieldExpression { Name: not "" } step)
    {
      names.Add(step.Name);
      current = step.Target;
    }

    if (current is not NameExpression { Name: not "" } root || Lookup(root.Name) is not { } variable)
    {
      return null;
    }

    var original = variable.NarrowedFrom ?? variable;
    if (original.Kind is not (SymbolKind.Variable or SymbolKind.Parameter)
        || (original.Mutable && Globals.TryGetValue(root.Name, out var global) && ReferenceEquals(global, original)))
    {
      return null;
    }

    names.Reverse();
    return ($"{root.Name}.{string.Join('.', names)}", original);
  }

  // The narrowed type of a field path, when a condition narrowed it and its
  // root is still the same variable.
  private TypeSymbol? NarrowedPathType(FieldExpression field)
  {
    if (NarrowablePath(field) is not var (path, root) || Lookup(path) is not { NarrowedFrom: { } narrowedRoot } entry)
    {
      return null;
    }

    return ReferenceEquals(root, narrowedRoot) ? entry.Type : null;
  }

  // After an assignment to the name or under it, its paths are as declared.
  private void EndPathNarrowings(string name)
  {
    var prefix = name + ".";
    foreach (var scope in _scopes)
    {
      foreach (var key in scope.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
      {
        scope.Remove(key);
      }
    }
  }

  // The mut globals narrowed where the checker is, with their originals.
  private IEnumerable<(string Name, Variable Original)> NarrowedMutableGlobals()
  {
    var seen = new HashSet<string>();
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      foreach (var (name, variable) in _scopes[i])
      {
        // a narrowed global at the top level stands in the globals themselves
        if (seen.Add(name) && variable.NarrowedFrom is { Mutable: true } original
            && Globals.TryGetValue(name, out var global)
            && (ReferenceEquals(global, original) || ReferenceEquals(global, variable)))
        {
          yield return (name, original);
        }
      }
    }
  }

  private bool CanNarrow(string name, Variable variable)
  {
    if (!variable.Mutable || !Globals.TryGetValue(name, out var global) || !ReferenceEquals(global, variable))
    {
      return true;
    }

    _assignedInFunctions ??= AssignedInFunctions(_program);
    return !_assignedInFunctions.Contains(name);
  }

  // Checks code with names narrowed around it.
  private TypeSymbol CheckNarrowed(List<(string Name, Variable Narrowed)> narrowings, Position end,
    Func<TypeSymbol> check)
  {
    if (narrowings.Count == 0)
    {
      return check();
    }

    PushScope(narrowings.ToDictionary(n => n.Name, n => n.Narrowed), end);
    var type = check();
    PopScope();
    return type;
  }

  // While checking a loop body speculatively: the narrowed names assigned a
  // value that may be none.
  private HashSet<string>? _invalidated;

  private static bool MayBeNone(TypeSymbol type) =>
    type is OptionalTypeSymbol || type == TypeSymbol.None || type == TypeSymbol.Unknown;

  // A loop body that may assign none to a name narrowed outside it sees the
  // name as declared, since a later round could find it none; assigning a
  // plain value keeps the narrowing (`n - 1 => n`). Which names that is only
  // shows by checking the body, so it is first checked silently, with what
  // it records thrown away, and then for real.
  private TypeSymbol CheckLoopBody(object body, Position end, Func<TypeSymbol> check)
  {
    var candidates = new Dictionary<string, Variable>();
    foreach (var name in AssignedNames(body))
    {
      EndPathNarrowings(name);
      if (Lookup(name) is { NarrowedFrom: { } original })
      {
        candidates[name] = original;
      }
    }

    if (candidates.Count == 0)
    {
      return check();
    }

    var outer = _invalidated;
    _invalidated = [];
    Speculate(() => check());
    var invalidated = _invalidated;
    _invalidated = outer;

    var restored = candidates.Where(c => invalidated.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);

    if (restored.Count == 0)
    {
      return check();
    }

    PushScope(restored, end);
    var type = check();
    PopScope();

    // And after the loop, which may have made them none.
    foreach (var name in restored.Keys)
    {
      if (Lookup(name) is { NarrowedFrom: not null } narrowed)
      {
        EndNarrowing(name, narrowed);
      }
    }

    return type;
  }

  // Runs a check whose diagnostics, warnings and records are thrown away,
  // and whose changes to the scopes (an assignment ending a narrowing) are
  // undone.
  private void Speculate(Action check)
  {
    var scopes = _scopes.Select(scope => new Dictionary<string, Variable>(scope)).ToList();
    var diagnostics = _diagnostics;
    var counts = (_symbols.Count, _nativeCalls.Count, _nativeCallSites.Count, _functionCallSites.Count,
      _functionCalls.Count, _stages.Count, _locals.Count, _warnings.Count, _declared.Count,
      _inferredReturns?.Count ?? 0);
    var resultOperators = new Dictionary<Expression, bool>(_resultOperators, ReferenceEqualityComparer.Instance);
    var traitTargets = new Dictionary<Expression, TraitTarget>(_traitTargets, ReferenceEqualityComparer.Instance);
    var traitDictionaries = new Dictionary<CallExpression, IReadOnlyList<DictionarySource>>(_traitDictionaries,
      ReferenceEqualityComparer.Instance);
    var breaks = _loopBreaks.TryPeek(out var loopBreaks) ? loopBreaks : null;
    var breakCount = breaks?.Count ?? 0;
    _diagnostics = new DiagnosticBag();
    try
    {
      check();
    }
    finally
    {
      _diagnostics = diagnostics;
      Restore(_resultOperators, resultOperators);
      Restore(_traitTargets, traitTargets);
      Restore(_traitDictionaries, traitDictionaries);
      if (breaks is not null)
      {
        Truncate(breaks, breakCount);
      }

      for (var i = 0; i < scopes.Count; i++)
      {
        _scopes[i].Clear();
        foreach (var (name, variable) in scopes[i])
        {
          _scopes[i][name] = variable;
        }
      }

      Truncate(_symbols, counts.Item1);
      Truncate(_nativeCalls, counts.Item2);
      Truncate(_nativeCallSites, counts.Item3);
      Truncate(_functionCallSites, counts.Item4);
      Truncate(_functionCalls, counts.Item5);
      Truncate(_stages, counts.Item6);
      Truncate(_locals, counts.Item7);
      Truncate(_warnings, counts.Item8);
      Truncate(_declared, counts.Item9);
      if (_inferredReturns is not null)
      {
        Truncate(_inferredReturns, counts.Item10);
      }
    }
  }

  private static void Truncate<T>(List<T> list, int count) => list.RemoveRange(count, list.Count - count);

  private static void Restore<TKey, TValue>(Dictionary<TKey, TValue> records, Dictionary<TKey, TValue> saved)
    where TKey : notnull
  {
    records.Clear();
    foreach (var (key, value) in saved)
    {
      records[key] = value;
    }
  }

  // After an assignment of a value that may be none, a narrowed name is its
  // original variable again.
  private void EndNarrowing(string name, Variable narrowed)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var found) && ReferenceEquals(found, narrowed))
      {
        _scopes[i][name] = narrowed.NarrowedFrom!;
        return;
      }
    }
  }

  // A statement `if c { … }` whose branch never finishes means c is false
  // from here on (an else that never finishes, that it is true), so the
  // rest of the block sees the names it narrows. At the top level they are
  // narrowed in the globals themselves, until the top-level code ends
  // (RestoreGlobals), since functions may run before the guard.
  private void ApplyGuard(Statement statement)
  {
    if (statement is not ExpressionStatement { Expression: var expression }
        || Unparenthesized(expression) is not IfExpression guard
        || !_ifEnds.TryGetValue(guard, out var ends))
    {
      return;
    }

    // A binding if's condition is a value, not a test.
    if (guard.Bind is not null)
    {
      return;
    }

    var narrowings = ends.ThenNever ? Narrowings(guard.Condition, whenTrue: false)
      : ends.ElseNever ? Narrowings(guard.Condition, whenTrue: true)
      : [];

    // The branch that goes on may have assigned the name since the test
    // (`if x != none { none => x } else { return 0 }`).
    var goesOn = ends.ThenNever ? (object?)guard.Else : guard.Then;
    var assigned = goesOn is null ? [] : AssignedNames(goesOn).ToHashSet();
    foreach (var (name, narrowed) in narrowings.Where(n => !assigned.Contains(Root(n.Name))))
    {
      _scopes[^1][name] = narrowed;
    }
  }

  // After the top-level code: the globals as declared, for the bodies of
  // functions, which may run before any guard.
  private void RestoreGlobals()
  {
    foreach (var (name, variable) in Globals.ToList())
    {
      if (name.Contains('.'))
      {
        Globals.Remove(name);
      }
      else if (variable.NarrowedFrom is { } original)
      {
        Globals[name] = original;
      }
    }
  }

  private static HashSet<string> AssignedInFunctions(ProgramNode program)
  {
    var names = new HashSet<string>();
    IEnumerable<BlockExpression> bodies =
    [
      .. program.Functions.Select(f => f.Body),
      .. program.Impls.SelectMany(i => i.Functions).Select(f => f.Body),
      .. program.Traits.SelectMany(t => t.Functions).Select(f => f.Default?.Body).OfType<BlockExpression>(),
    ];
    foreach (var body in bodies)
    {
      names.UnionWith(AssignedNames(body));
    }

    // Lambdas and local functions in top-level code run when they are
    // called, which may be after a check.
    foreach (var statement in program.Statements)
    {
      foreach (var node in Descendants(statement))
      {
        switch (node)
        {
          case LambdaExpression lambda:
            names.UnionWith(AssignedNames(lambda.Body));
            break;
          case LocalFunctionStatement local:
            names.UnionWith(AssignedNames(local.Function.Body));
            break;
        }
      }
    }

    return names;
  }

  private static IEnumerable<string> AssignedNames(object node) =>
    Descendants(node).SelectMany(n => n switch
    {
      AssignStatement a => [a.Name],
      TupleAssignStatement t => PatternNames(t.Targets),
      _ => Enumerable.Empty<string>(),
    });

  // The names a tuple pattern binds or assigns, nested ones included.
  private static IEnumerable<string> PatternNames(Pattern pattern) =>
    pattern switch
    {
      BindingPattern binding => [binding.Name],
      TuplePattern tuple => tuple.Elements.SelectMany(PatternNames),
      _ => [],
    };

  // The node and everything inside it, each before what is inside it and
  // in the order written (internal for the tests of the types the checker
  // records). One walk with a stack, rather than an iterator for each node
  // that passes on everything below it: the checker walks whole bodies with
  // it several times, on every change in an editor.
  internal static IEnumerable<object> Descendants(object node)
  {
    var pending = new Stack<object>();
    var children = new List<object>();
    pending.Push(node);
    while (pending.TryPop(out var current))
    {
      yield return current;
      children.Clear();
      children.AddRange(Children(current));
      for (var i = children.Count - 1; i >= 0; i--)
      {
        pending.Push(children[i]);
      }
    }
  }

  internal static IEnumerable<object> Children(object node)
  {
    switch (node)
    {
      case ExpressionStatement s:
        return [s.Expression];
      case BindStatement s:
        return [s.Value];
      case AssignStatement s:
        return [s.Value];
      case TupleBindStatement s:
        return [s.Value];
      case TupleAssignStatement s:
        return [s.Value];
      case TupleExpression e:
        return e.Elements;
      case FanOutExpression e:
        return [e.Value, .. e.Stages];
      case WhileStatement s:
        return [s.Condition, s.Body];
      case LocalFunctionStatement s:
        return [s.Function.Body];
      case BreakStatement { Value: { } value }:
        return [value];
      case ReturnStatement { Value: { } value }:
        return [value];
      case BinaryExpression e:
        return [e.Left, e.Right];
      case UnaryExpression e:
        return [e.Operand];
      case CallExpression e:
        return [e.Callee, .. e.Arguments];
      case NamedArgumentExpression e:
        return [e.Value];
      case SpreadExpression e:
        return [e.Value];
      case ComptimeExpression e:
        return [e.Inner];
      case WithExpression e:
        return [e.Target, .. e.Arguments];
      case FieldExpression e:
        return [e.Target];
      case RangeExpression e:
        return [e.Start, e.End];
      case EndlessRangeExpression e:
        return [e.Start];
      case ListLiteralExpression e:
        return e.Elements;
      case MapLiteralExpression e:
        return e.Entries.SelectMany(entry => new object[] { entry.Key, entry.Value });
      case IfExpression e:
        return e.Else is null ? [e.Condition, e.Then] : [e.Condition, e.Then, e.Else];
      case ForExpression e:
        return [e.Iterable, e.Body];
      case ThenExpression e:
        return [e.Value, e.Body];
      case BlockExpression e:
        return e.Statements;
      case ParenthesizedExpression e:
        return [e.Inner];
      case LambdaExpression e:
        return [e.Body];
      case InterpolatedStringExpression e:
        return e.Parts;
      case OptionalPipeExpression e:
        return [e.Value, e.Stage];
      case PlaceholderPipeExpression e:
        return [e.Value, e.Stage];
      case JumpExpression e:
        return [e.Jump];
      case MatchExpression e:
        return [e.Value, .. e.Arms.Select(arm => arm.Body)];
      case TryExpression e:
        return [e.Operand];
      default:
        return [];
    }
  }
}

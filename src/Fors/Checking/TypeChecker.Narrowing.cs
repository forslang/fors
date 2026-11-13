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
internal partial class TypeChecker
{
  // Names assigned with `=>` inside any function's or lambda's body.
  private HashSet<string>? _assignedInFunctions;

  // For guards: whether each if's branches never finish.
  private readonly Dictionary<IfExpression, (bool ThenNever, bool ElseNever)> _ifEnds =
    new(ReferenceEqualityComparer.Instance);

  private List<(string Name, Variable Narrowed)> Narrowings(Expression condition, bool whenTrue)
  {
    var result = new List<(string Name, Variable Narrowed)>();
    CollectNarrowings(condition, whenTrue, result);
    return result;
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
      case BinaryExpression { Operator: BinaryOperator.And } when whenTrue:
      case BinaryExpression { Operator: BinaryOperator.Or } when !whenTrue:
      {
        var both = (BinaryExpression)condition;
        CollectNarrowings(both.Left, whenTrue, result);
        CollectNarrowings(both.Right, whenTrue, result);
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
        if (name is not null && notNone && Lookup(name.Name) is { Type: OptionalTypeSymbol optional } variable
            && CanNarrow(name.Name, variable))
        {
          var original = variable.NarrowedFrom ?? variable;
          result.Add((name.Name, original with { Type = optional.Inner, NarrowedFrom = original }));
        }

        break;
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
    _diagnostics = new DiagnosticBag();
    try
    {
      check();
    }
    finally
    {
      _diagnostics = diagnostics;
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
  // rest of the block sees the names it narrows.
  private void ApplyGuard(Statement statement)
  {
    if (statement is not ExpressionStatement { Expression: var expression }
        || Unparenthesized(expression) is not IfExpression guard
        || !_ifEnds.TryGetValue(guard, out var ends))
    {
      return;
    }

    var narrowings = ends.ThenNever ? Narrowings(guard.Condition, whenTrue: false)
      : ends.ElseNever ? Narrowings(guard.Condition, whenTrue: true)
      : [];
    foreach (var (name, narrowed) in narrowings)
    {
      _scopes[^1][name] = narrowed;
    }
  }

  private static HashSet<string> AssignedInFunctions(ProgramNode program)
  {
    var names = new HashSet<string>();
    foreach (var function in program.Functions)
    {
      names.UnionWith(AssignedNames(function.Body));
    }

    foreach (var statement in program.Statements)
    {
      foreach (var lambda in Lambdas(statement))
      {
        names.UnionWith(AssignedNames(lambda.Body));
      }
    }

    return names;
  }

  private static IEnumerable<LambdaExpression> Lambdas(object node) =>
    Descendants(node).OfType<LambdaExpression>();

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

  // The node and everything inside it.
  private static IEnumerable<object> Descendants(object node)
  {
    yield return node;
    foreach (var child in Children(node))
    {
      foreach (var descendant in Descendants(child))
      {
        yield return descendant;
      }
    }
  }

  private static IEnumerable<object> Children(object node)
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
      case FieldExpression e:
        return [e.Target];
      case RangeExpression e:
        return [e.Start, e.End];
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

using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Handing a variable's reference over instead of copying it, so a value
// nothing else holds can be changed in place (a function owns the arguments
// it is given, Perceus-style). A read normally retains the value, leaving
// one reference with the variable and one with whoever takes it; a read
// that hands over takes the variable's own reference and leaves the
// variable empty (null, or zero), which releasing ignores. That is safe
// where nothing can read the variable afterwards:
// (a) the last read of a local in its function, unless a loop the local
//     lives outside of runs the read again; reads in different branches of
//     one `if` or `match` don't follow each other, and nothing outside code
//     that leaves the function (a `return`'s value, or a block ending in
//     `return`) follows a read inside it, which a loop then can't run
//     again either: `if … { return m >> set(k, v) }`, then `m >> set(k, w)`
//     hands m over in both;
// (b) the last read of x to run in `… => x`, whose old value is replaced
//     right after; for a top-level variable only when the value calls
//     nothing but the standard library, which can't read the program's
//     globals;
// (c) the last read of x in a statement whose block assigns x again in a
//     later statement (`… => x`), when nothing between mentions x or can
//     jump away (and, for a top-level variable, calls nothing but the
//     standard library): the value x held is dead from that read on, so a
//     loop keeping its state in a mut variable changes it in place:
//     `state >> maps.pop(k) -> (v, rest)`, …, `rest >> set(k, w) => state`.
internal sealed partial class LlvmEmitter
{
  // The reads of the function being written that are the last of their
  // local, by reference, each with whether the function returns right
  // after it (so no loop runs it again).
  private Dictionary<NameExpression, bool> _lastUses = new(ReferenceEqualityComparer.Instance);

  // For each loop being written around the code, how many scopes were open
  // where it starts: a local of an earlier scope lives outside it.
  private List<int> _repeats = [];

  // The read an assignment's value hands over, while the value is written.
  private readonly HashSet<NameExpression> _replaced = new(ReferenceEqualityComparer.Instance);

  // The reads of the function being written that a later statement of
  // their block overwrites (rule (c)), each with whether it may hand a
  // top-level variable over too.
  private Dictionary<NameExpression, bool> _overwritten = new(ReferenceEqualityComparer.Instance);

  // Works out which reads of the code (a function's body, or main's
  // statements) hand their variable over.
  private void FindMoves(IReadOnlyList<object> roots)
  {
    _lastUses = LastUses(roots);
    _overwritten = OverwrittenReads(roots);
    if (DebugInfo)
    {
      // With debug information, a last read that only looks at the value
      // (a field read, a `for`'s list, a comparison, an interpolation)
      // leaves it with the variable, for a debugger to show, rather than
      // hand it over, which there would only free it sooner. Elsewhere it
      // still hands over: a call may change the value in place.
      var (_, parents) = EvaluationOrder(roots);
      foreach (var read in _lastUses.Keys.Where(read => OnlyLookedAt(read, parents)).ToList())
      {
        _lastUses.Remove(read);
      }
    }
  }

  // Whether what reads the value only looks at it, never keeping it or
  // changing it: a field read's target, a `for`'s list, a comparison's
  // operand, an interpolation's part.
  private static bool OnlyLookedAt(NameExpression read, Dictionary<object, object> parents)
  {
    object node = read;
    while (parents.TryGetValue(node, out var parent) && parent is ParenthesizedExpression)
    {
      node = parent;
    }

    return parents.TryGetValue(node, out var above) && above switch
    {
      FieldExpression field => ReferenceEquals(field.Target, node),
      ForExpression loop => ReferenceEquals(loop.Iterable, node),
      BinaryExpression { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Less
        or BinaryOperator.Greater or BinaryOperator.LessEqual or BinaryOperator.GreaterEqual } => true,
      InterpolatedStringExpression => true,
      _ => false,
    };
  }

  // Rule (c): for each statement `… => x` (or `… => (x, …)`), the last read
  // of x in an earlier statement of the same block, when nothing between
  // that read and the assignment mentions or binds x, or can jump out of
  // the block (`break`, `return`, `?`, …) and leave x empty while it is
  // still used.
  private Dictionary<NameExpression, bool> OverwrittenReads(IReadOnlyList<object> roots)
  {
    var found = new Dictionary<NameExpression, bool>(ReferenceEqualityComparer.Instance);
    var blocks = new List<IReadOnlyList<Statement>>();
    if (roots.All(root => root is Statement))
    {
      blocks.Add(roots.Cast<Statement>().ToList());
    }

    foreach (var node in roots.SelectMany(Within))
    {
      if (node is BlockExpression block)
      {
        blocks.Add(block.Statements);
      }
    }

    foreach (var block in blocks)
    {
      for (var j = 1; j < block.Count; j++)
      {
        var (value, names) = block[j] switch
        {
          AssignStatement { Fields: null or { Count: 0 } } a => (a.Value, [a.Name]),
          TupleAssignStatement t => (t.Value, PatternNames(t.Targets).ToList()),
          _ => ((Expression?)null, new List<string>()),
        };
        if (value is null || Jumps(value))
        {
          continue;
        }

        foreach (var name in names)
        {
          if (Within(value).Any(n => Mentions(n, name)))
          {
            continue;
          }

          for (var i = j - 1; i >= 0; i--)
          {
            var statement = block[i];
            if (Binds(statement, name))
            {
              break;
            }

            var (order, parents) = EvaluationOrder([statement]);
            var mentions = order.Keys.Where(n => Mentions(n, name)).ToList();
            if (mentions.Count == 0)
            {
              if (Jumps(statement))
              {
                break;
              }

              continue;
            }

            if (mentions.MaxBy(n => order[n]) is NameExpression read
                && !Above(read, parents).Any(n => n is LambdaExpression or LocalFunctionStatement
                                                    or ForExpression or WhileStatement)
                && !order.Keys.Any(n => order[n] > order[read] && IsJump(n)
                                        && !Above(n, parents).Any(a => a is LambdaExpression
                                                                       or LocalFunctionStatement)))
            {
              var between = block.Skip(i).Take(j - i).Cast<object>().Append(value);
              found[read] = CallsOnlyStandardLibrary(between.SelectMany(Within).ToList());
            }

            break;
          }
        }
      }
    }

    return found;

    static bool Mentions(object node, string name) => node switch
    {
      NameExpression e => e.Name == name,
      AssignStatement a => a.Name == name,
      TupleAssignStatement t => PatternNames(t.Targets).Contains(name),
      _ => false,
    };

    static bool Binds(Statement statement, string name) => statement switch
    {
      BindStatement b => b.Name == name,
      TupleBindStatement t => PatternNames(t.Pattern).Contains(name),
      LocalFunctionStatement f => f.Function.Name == name,
      _ => false,
    };

    // whether code may leave the block early (a jump inside a lambda or
    // local function leaves only it)
    static bool Jumps(object node) => Outside(node).Any(IsJump);

    static bool IsJump(object node) => node is BreakStatement or ContinueStatement or ReturnStatement
      or JumpExpression or TryExpression;

    static IEnumerable<object> Outside(object node)
    {
      yield return node;
      if (node is LambdaExpression or LocalFunctionStatement)
      {
        yield break;
      }

      foreach (var child in TypeChecker.Children(node))
      {
        foreach (var inner in Outside(child))
        {
          yield return inner;
        }
      }
    }

    static IEnumerable<object> Above(object node, Dictionary<object, object> parents)
    {
      for (var at = node; parents.TryGetValue(at, out var parent); at = parent)
      {
        yield return parent;
      }
    }
  }

  // A node and everything inside it.
  private static IEnumerable<object> Within(object node)
  {
    var stack = new Stack<object>([node]);
    while (stack.Count > 0)
    {
      var at = stack.Pop();
      yield return at;
      foreach (var child in TypeChecker.Children(at))
      {
        stack.Push(child);
      }
    }
  }

  private static IEnumerable<string> PatternNames(Pattern pattern) => pattern switch
  {
    BindingPattern b => [b.Name],
    TuplePattern t => t.Elements.SelectMany(PatternNames),
    _ => [],
  };

  // The last reads in the code of a function (or of main): those that no
  // other mention of the name can follow. Mentions are ordered as they run,
  // which is the tree's own order (a call's callee before its arguments, a
  // condition before its branches), not their place in the text: in
  // `x >> run >> run` the run written last is the outer call's, which runs
  // first.
  private static Dictionary<NameExpression, bool> LastUses(IEnumerable<object> roots)
  {
    var (order, parents) = EvaluationOrder(roots);
    var mentions = new Dictionary<string, List<(object Node, int At)>>();
    foreach (var (node, at) in order)
    {
      var name = node switch
      {
        NameExpression read => read.Name,
        // `v => p.x` reads p too, after its value
        AssignStatement { Fields.Count: > 0 } assign => assign.Name,
        _ => null,
      };
      if (name is null)
      {
        continue;
      }

      if (!mentions.TryGetValue(name, out var list))
      {
        list = [];
        mentions[name] = list;
      }

      list.Add((node, at));
    }

    var last = new Dictionary<NameExpression, bool>(ReferenceEqualityComparer.Instance);
    foreach (var occurrences in mentions.Values)
    {
      foreach (var (node, at) in occurrences)
      {
        if (node is not NameExpression read)
        {
          continue;
        }

        var (leaving, once) = Leaving(read, parents);
        if (occurrences.All(other => ReferenceEquals(other.Node, node) || other.At < at
                                     || Exclusive(node, other.Node, parents)
                                     || (leaving is not null && !Inside(other.Node, leaving, parents))))
        {
          last[read] = once;
        }
      }
    }

    return last;
  }

  // The outermost code around the read that always leaves the function once
  // the read has run (a `return`'s value, or a block whose last statement
  // returns; null when there is none), and whether the read then runs only
  // once: no loop lies between it and the innermost such code, which a
  // loop around that code can't run again. A lambda's or a local
  // function's `return` leaves only it, so the search stops there.
  private static (object? Region, bool Once) Leaving(object read, Dictionary<object, object> parents)
  {
    object? found = null;
    var looped = false;
    var once = false;
    for (var node = read; parents.TryGetValue(node, out var parent); node = parent)
    {
      switch (parent)
      {
        case LambdaExpression or LocalFunctionStatement or FunctionDeclaration:
          return (found, once);
        case ForExpression or WhileStatement:
          looped = true;
          break;
        case ReturnStatement or JumpExpression { Jump: ReturnStatement }:
        case BlockExpression
        {
          Statements: [.., ReturnStatement or ExpressionStatement { Expression: JumpExpression { Jump: ReturnStatement } }],
        }:
          once = found is null ? !looped : once;
          found = parent;
          break;
      }
    }

    return (found, once);
  }

  // Whether the node lies inside (or is) the region.
  private static bool Inside(object node, object region, Dictionary<object, object> parents)
  {
    for (var at = node; ; at = parents[at])
    {
      if (ReferenceEquals(at, region))
      {
        return true;
      }

      if (!parents.ContainsKey(at))
      {
        return false;
      }
    }
  }

  // Each node with when it runs, counted in the order the emitter writes
  // the code (a node before its children, each child in order; an
  // assignment to a field path after its value), and each node's parent.
  private static (Dictionary<object, int> Order, Dictionary<object, object> Parents) EvaluationOrder(
    IEnumerable<object> roots)
  {
    var order = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
    var parents = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
    var next = 0;
    var stack = new Stack<(object Node, bool Done)>(roots.Reverse().Select(root => (root, false)));
    while (stack.Count > 0)
    {
      var (node, done) = stack.Pop();
      if (done)
      {
        order[node] = next++;
        continue;
      }

      if (node is AssignStatement { Fields.Count: > 0 })
      {
        stack.Push((node, true));
      }
      else
      {
        order[node] = next++;
      }

      foreach (var child in TypeChecker.Children(node).Reverse())
      {
        parents[child] = node;
        stack.Push((child, false));
      }
    }

    return (order, parents);
  }

  // Whether two nodes lie in different branches of one `if` or `match`, so
  // never both run.
  private static bool Exclusive(object a, object b, Dictionary<object, object> parents)
  {
    // a's ancestors, each with the child of it on the way to a
    var above = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
    for (var node = a; parents.TryGetValue(node, out var parent); node = parent)
    {
      above[parent] = node;
    }

    for (var node = b; parents.TryGetValue(node, out var parent); node = parent)
    {
      if (!above.TryGetValue(parent, out var towardA))
      {
        continue;
      }

      return parent switch
      {
        IfExpression e => !ReferenceEquals(towardA, node) && !ReferenceEquals(towardA, e.Condition)
                                                          && !ReferenceEquals(node, e.Condition),
        MatchExpression e => !ReferenceEquals(towardA, node) && !ReferenceEquals(towardA, e.Value)
                                                             && !ReferenceEquals(node, e.Value),
        _ => false,
      };
    }

    return false;
  }

  // A read that hands its variable's reference over, or null for one that
  // copies it (retains), as reads otherwise do.
  private V? Moved(NameExpression e)
  {
    var replaced = _replaced.Contains(e);
    var overwritten = _overwritten.TryGetValue(e, out var anyVariable);
    var leaves = false;
    if (!replaced && !overwritten && !_lastUses.TryGetValue(e, out leaves))
    {
      return null;
    }

    Variable? variable = null;
    var scope = -1;
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(e.Name, out var found))
      {
        (variable, scope) = (found, i);
        break;
      }
    }

    if (variable is null && (replaced || (overwritten && anyVariable)))
    {
      variable = _globals.GetValueOrDefault(e.Name);
    }

    if (variable is null || !variable.Owned || !IsCounted(variable.Type)
        || (!replaced && !overwritten && !leaves && _repeats.Count > 0 && scope < _repeats.Max()))
    {
      return null;
    }

    var value = Load(variable, retain: false);
    Emit($"store {Ir(variable.Type)} {Zero(variable.Type)}, ptr {variable.Pointer}");
    return value;
  }

  // The read of x in `… => x` that may hand x over, or null: the last one
  // to run, so in `m >> set(k, (m >> get_or(k, 0)) + 1) => m` the one
  // get_or uses up, leaving set the only holder. None when a read lies in
  // a lambda (which could run, or copy the variable, while it is empty),
  // the last one runs in a loop, or the value can jump away (`?? break`,
  // `?`).
  private NameExpression? ReplacedRead(AssignStatement s)
  {
    var (order, parents) = EvaluationOrder([s.Value]);
    var nodes = order.Keys.ToList();
    var reads = nodes.OfType<NameExpression>().Where(n => n.Name == s.Name).ToList();
    if (reads.Count == 0 || nodes.Any(n => n is JumpExpression or TryExpression)
                         || reads.Any(read => Above(read).Any(n => n is LambdaExpression or LocalFunctionStatement)))
    {
      return null;
    }

    var last = reads.MaxBy(read => order[read])!;
    if (Above(last).Any(n => n is ForExpression or WhileStatement))
    {
      return null;
    }

    var chosen = last;
    if (LookupLocal(s.Name) is not null)
    {
      return chosen;
    }

    // a top-level variable: nothing the value calls may read it while it is
    // empty
    return CallsOnlyStandardLibrary(nodes) ? chosen : null;

    // the nodes above one, inside the value
    IEnumerable<object> Above(object node)
    {
      for (var at = node; parents.TryGetValue(at, out var parent); at = parent)
      {
        yield return parent;
      }
    }
  }

  // Whether the code calls nothing but the standard library, which can't
  // read the program's globals, and passes on no function but lambdas
  // written there; making a struct or a case reads nothing either.
  private bool CallsOnlyStandardLibrary(IReadOnlyList<object> nodes)
  {
    var calls = nodes.OfType<CallExpression>().Where(c => Creation(c) is null).ToList();
    if (calls.Any(c => !inputs.Natives.ContainsKey(c) || inputs.TraitTargets.ContainsKey(c.Callee)))
    {
      return false;
    }

    var callees = calls.Select(c => (object)c.Callee).ToHashSet(ReferenceEqualityComparer.Instance);
    return !nodes.OfType<Expression>().Any(n => n is NameExpression or FieldExpression && !callees.Contains(n)
                                                && TypeOf(n) is FunctionTypeSymbol);
  }
}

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
//     one `if` or `match` don't follow each other;
// (b) the last read of x to run in `… => x`, whose old value is replaced
//     right after; for a top-level variable only when the value calls
//     nothing but the standard library, which can't read the program's
//     globals.
internal sealed partial class LlvmEmitter
{
  // The reads of the function being written that are the last of their
  // local, by reference.
  private HashSet<NameExpression> _lastUses = new(ReferenceEqualityComparer.Instance);

  // For each loop being written around the code, how many scopes were open
  // where it starts: a local of an earlier scope lives outside it.
  private List<int> _repeats = [];

  // The read an assignment's value hands over, while the value is written.
  private readonly HashSet<NameExpression> _replaced = new(ReferenceEqualityComparer.Instance);

  // The last reads in the code of a function (or of main): those that no
  // other mention of the name can follow. Mentions are ordered as they run,
  // which is the tree's own order (a call's callee before its arguments, a
  // condition before its branches), not their place in the text: in
  // `x >> run >> run` the run written last is the outer call's, which runs
  // first.
  private static HashSet<NameExpression> LastUses(IEnumerable<object> roots)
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

    var last = new HashSet<NameExpression>(ReferenceEqualityComparer.Instance);
    foreach (var occurrences in mentions.Values)
    {
      foreach (var (node, at) in occurrences)
      {
        if (node is NameExpression read
            && occurrences.All(other => ReferenceEquals(other.Node, node) || other.At < at
                                        || Exclusive(node, other.Node, parents)))
        {
          last.Add(read);
        }
      }
    }

    return last;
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
    if (!replaced && !_lastUses.Contains(e))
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

    if (variable is null && replaced)
    {
      variable = _globals.GetValueOrDefault(e.Name);
    }

    if (variable is null || !variable.Owned || !IsCounted(variable.Type)
        || (!replaced && _repeats.Count > 0 && scope < _repeats.Max()))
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
    // empty, so it may call only the standard library, and pass on no
    // function but lambdas written there
    var calls = nodes.OfType<CallExpression>().ToList();
    if (calls.Any(c => !inputs.Natives.ContainsKey(c) || inputs.TraitTargets.ContainsKey(c.Callee)))
    {
      return null;
    }

    var callees = calls.Select(c => (object)c.Callee).ToHashSet(ReferenceEqualityComparer.Instance);
    return nodes.OfType<Expression>().Any(n => n is NameExpression or FieldExpression && !callees.Contains(n)
                                               && TypeOf(n) is FunctionTypeSymbol)
      ? null
      : chosen;

    // the nodes above one, inside the value
    IEnumerable<object> Above(object node)
    {
      for (var at = node; parents.TryGetValue(at, out var parent); at = parent)
      {
        yield return parent;
      }
    }
  }
}

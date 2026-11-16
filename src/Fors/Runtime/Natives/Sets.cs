using System.Collections.Immutable;

namespace Fors.Runtime.Natives;

// std.sets: making sets and combining them. Growing, shrinking, asking and
// counting are the prelude's push, remove, has and length.
internal static class Sets
{
  private const string Module = Modules.Sets;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("from_list", 1, (_, arguments) => FromList(arguments[0])),

    Native("to_list", 1, (_, arguments) => Value.List([.. arguments[0].AsSet])),

    Native("union", 2, (_, arguments) => Value.Set(arguments[0].AsSet.Union(arguments[1].AsSet))),

    Native("intersection", 2, (_, arguments) => Value.Set(arguments[0].AsSet.Intersect(arguments[1].AsSet))),

    Native("difference", 2, (_, arguments) => Value.Set(arguments[0].AsSet.Except(arguments[1].AsSet))),

    Native("is_subset", 2, (_, arguments) => Value.Bool(arguments[0].AsSet.IsSubsetOf(arguments[1].AsSet))),

    // The set is kept in order, so its ends cost O(log n): with `remove`, a
    // set of (cost, item) tuples is a priority queue.
    Native("min", 1, (_, arguments) => arguments[0].AsSet is { Count: > 0 } items ? items.Min : Value.None),

    Native("max", 1, (_, arguments) => arguments[0].AsSet is { Count: > 0 } items ? items.Max : Value.None),
  ];

  // A set of the list's items, each once; also the prelude's Set(items).
  internal static Value FromList(Value list)
  {
    var items = list.AsList.ToArray();
    foreach (var item in items)
    {
      MapKeyComparer.EnsureKey(item);
    }

    return Value.Set(ValueSet.From(items));
  }

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}

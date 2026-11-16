using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Fors.Runtime;

// A persistent B+ tree of keys in MapKeyComparer's order, with a value for
// each key (a map's) or without (a set's): every change makes a new tree that
// shares all but the path it changed with the old one, which stays as it
// was. Leaves hold up to MaxEntries keys, in order; an inner node holds up to
// MaxEntries children and each child's smallest key. A tree of thousands of
// keys is three levels deep, so a change copies three small arrays, where
// .NET's AVL trees allocate a node per level (about 13 for 5,000 keys).
// Nodes are never merged when they shrink, only dropped once empty.
internal static class SortedTree
{
  public const int MaxEntries = 32;

  // How full the leaves of a tree built from sorted keys are, leaving room
  // for a few keys before a leaf splits.
  private const int BuiltEntries = 24;

  public abstract class Node
  {
    public abstract Value FirstKey { get; }
  }

  public sealed class Leaf(Value[] keys, Value[]? values) : Node
  {
    public readonly Value[] Keys = keys;

    // null in a set's tree
    public readonly Value[]? Values = values;

    public override Value FirstKey => Keys[0];
  }

  public sealed class Inner(Value[] firsts, Node[] children) : Node
  {
    public readonly Value[] Firsts = firsts;

    public readonly Node[] Children = children;

    public override Value FirstKey => Firsts[0];
  }

  private static int Compare(Value x, Value y) => MapKeyComparer.Instance.Compare(x, y);

  // The key's place in the leaf, or its complement (~place) where it would go.
  public static int Search(Value[] keys, Value key)
  {
    int low = 0, high = keys.Length - 1;
    while (low <= high)
    {
      var middle = (low + high) >>> 1;
      var comparison = Compare(keys[middle], key);
      if (comparison == 0)
      {
        return middle;
      }

      if (comparison < 0)
      {
        low = middle + 1;
      }
      else
      {
        high = middle - 1;
      }
    }

    return ~low;
  }

  // The child whose keys the key belongs among: the last one whose smallest
  // key isn't greater than it, or the first.
  private static int FindChild(Inner inner, Value key)
  {
    int low = 1, high = inner.Firsts.Length - 1, found = 0;
    while (low <= high)
    {
      var middle = (low + high) >>> 1;
      if (Compare(inner.Firsts[middle], key) <= 0)
      {
        found = middle;
        low = middle + 1;
      }
      else
      {
        high = middle - 1;
      }
    }

    return found;
  }

  public static Leaf? FindLeaf(Node? node, Value key)
  {
    while (node is Inner inner)
    {
      node = inner.Children[FindChild(inner, key)];
    }

    return (Leaf?)node;
  }

  // The tree with the key in it, with value for a map's tree; replace says
  // whether a key already there gets the new value (a map's set) or stays as
  // it was (a set's push, a literal's first key). added tells whether the key
  // is new.
  public static Node Set(Node? root, Value key, Value value, bool hasValues, bool replace, out bool added)
  {
    added = false;
    if (root is null)
    {
      added = true;
      return new Leaf([key], hasValues ? [value] : null);
    }

    var (node, split) = SetIn(root, key, value, hasValues, replace, ref added);
    return split is null ? node : new Inner([node.FirstKey, split.FirstKey], [node, split]);
  }

  private static (Node Node, Node? Split) SetIn(Node node, Value key, Value value, bool hasValues, bool replace,
    ref bool added)
  {
    if (node is Leaf leaf)
    {
      var place = Search(leaf.Keys, key);
      if (place >= 0)
      {
        if (!hasValues || !replace)
        {
          return (leaf, null);
        }

        // the key too, which may be an equal one written differently (-0.0 for 0.0)
        return (new Leaf(Replaced(leaf.Keys, place, key), Replaced(leaf.Values!, place, value)), null);
      }

      added = true;
      var keys = Inserted(leaf.Keys, ~place, key);
      var values = hasValues ? Inserted(leaf.Values!, ~place, value) : null;
      if (keys.Length <= MaxEntries)
      {
        return (new Leaf(keys, values), null);
      }

      var half = keys.Length / 2;
      return (new Leaf(keys[..half], values?[..half]), new Leaf(keys[half..], values?[half..]));
    }

    var inner = (Inner)node;
    var child = FindChild(inner, key);
    var (changed, newChild) = SetIn(inner.Children[child], key, value, hasValues, replace, ref added);
    if (ReferenceEquals(changed, inner.Children[child]) && newChild is null)
    {
      return (inner, null);
    }

    var children = Replaced(inner.Children, child, changed);
    var firsts = Replaced(inner.Firsts, child, changed.FirstKey);
    if (newChild is not null)
    {
      children = Inserted(children, child + 1, newChild);
      firsts = Inserted(firsts, child + 1, newChild.FirstKey);
    }

    if (children.Length <= MaxEntries)
    {
      return (new Inner(firsts, children), null);
    }

    var middle = children.Length / 2;
    return (new Inner(firsts[..middle], children[..middle]), new Inner(firsts[middle..], children[middle..]));
  }

  // The tree without the key (null once it is empty); the same tree when the
  // key wasn't in it.
  public static Node? Remove(Node? root, Value key, out bool removed)
  {
    removed = false;
    if (root is null)
    {
      return null;
    }

    var node = RemoveFrom(root, key, ref removed);
    while (node is Inner { Children.Length: 1 } single)
    {
      node = single.Children[0];
    }

    return node;
  }

  private static Node? RemoveFrom(Node node, Value key, ref bool removed)
  {
    if (node is Leaf leaf)
    {
      var place = Search(leaf.Keys, key);
      if (place < 0)
      {
        return leaf;
      }

      removed = true;
      return leaf.Keys.Length == 1
        ? null
        : new Leaf(Removed(leaf.Keys, place), leaf.Values is null ? null : Removed(leaf.Values, place));
    }

    var inner = (Inner)node;
    var child = FindChild(inner, key);
    var changed = RemoveFrom(inner.Children[child], key, ref removed);
    if (ReferenceEquals(changed, inner.Children[child]))
    {
      return inner;
    }

    if (changed is null)
    {
      return inner.Children.Length == 1
        ? null
        : new Inner(Removed(inner.Firsts, child), Removed(inner.Children, child));
    }

    return new Inner(Replaced(inner.Firsts, child, changed.FirstKey), Replaced(inner.Children, child, changed));
  }

  // A tree of keys already sorted and without duplicates.
  public static Node? FromSorted(Value[] keys, Value[]? values)
  {
    if (keys.Length == 0)
    {
      return null;
    }

    var level = new List<Node>();
    for (var start = 0; start < keys.Length; start += BuiltEntries)
    {
      var end = Math.Min(start + BuiltEntries, keys.Length);
      level.Add(new Leaf(keys[start..end], values?[start..end]));
    }

    while (level.Count > 1)
    {
      var above = new List<Node>();
      for (var start = 0; start < level.Count; start += BuiltEntries)
      {
        var children = level.GetRange(start, Math.Min(BuiltEntries, level.Count - start)).ToArray();
        above.Add(new Inner([.. children.Select(c => c.FirstKey)], children));
      }

      level = above;
    }

    return level[0];
  }

  public static Leaf? First(Node? node)
  {
    while (node is Inner inner)
    {
      node = inner.Children[0];
    }

    return (Leaf?)node;
  }

  public static Leaf? Last(Node? node)
  {
    while (node is Inner inner)
    {
      node = inner.Children[^1];
    }

    return (Leaf?)node;
  }

  // The leaves from the smallest keys to the largest.
  public static IEnumerable<Leaf> Leaves(Node? node)
  {
    if (node is null)
    {
      yield break;
    }

    var stack = new Stack<(Inner Node, int Next)>();
    while (true)
    {
      while (node is Inner inner)
      {
        stack.Push((inner, 1));
        node = inner.Children[0];
      }

      yield return (Leaf)node!;
      while (true)
      {
        if (stack.Count == 0)
        {
          yield break;
        }

        var (parent, next) = stack.Pop();
        if (next < parent.Children.Length)
        {
          stack.Push((parent, next + 1));
          node = parent.Children[next];
          break;
        }
      }
    }
  }

  private static T[] Inserted<T>(T[] items, int place, T item)
  {
    var result = new T[items.Length + 1];
    Array.Copy(items, result, place);
    result[place] = item;
    Array.Copy(items, place, result, place + 1, items.Length - place);
    return result;
  }

  private static T[] Replaced<T>(T[] items, int place, T item)
  {
    var result = (T[])items.Clone();
    result[place] = item;
    return result;
  }

  private static T[] Removed<T>(T[] items, int place)
  {
    var result = new T[items.Length - 1];
    Array.Copy(items, result, place);
    Array.Copy(items, place + 1, result, place, items.Length - place - 1);
    return result;
  }
}

// A map's entries, in key order, never changed after it is made.
internal sealed class ValueMap : IEnumerable<KeyValuePair<Value, Value>>
{
  private readonly SortedTree.Node? _root;

  private ValueMap(SortedTree.Node? root, int count)
  {
    _root = root;
    Count = count;
  }

  public static readonly ValueMap Empty = new(null, 0);

  public int Count { get; }

  public bool IsEmpty => Count == 0;

  public bool TryGetValue(Value key, out Value value)
  {
    var leaf = SortedTree.FindLeaf(_root, key);
    if (leaf is not null)
    {
      var place = SortedTree.Search(leaf.Keys, key);
      if (place >= 0)
      {
        value = leaf.Values![place];
        return true;
      }
    }

    value = default;
    return false;
  }

  public bool ContainsKey(Value key) => TryGetValue(key, out _);

  public Value this[Value key] =>
    TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"no key {key}");

  // The map with the key set to value, added or replaced.
  public ValueMap SetItem(Value key, Value value)
  {
    var root = SortedTree.Set(_root, key, value, true, true, out var added);
    return new ValueMap(root, added ? Count + 1 : Count);
  }

  public ValueMap Add(Value key, Value value) =>
    TryAdd(key, value) ?? throw new ArgumentException($"the key {key} is already in the map");

  // The map with the key added, or null when it is already there.
  public ValueMap? TryAdd(Value key, Value value)
  {
    var root = SortedTree.Set(_root, key, value, true, false, out var added);
    return added ? new ValueMap(root, Count + 1) : null;
  }

  public ValueMap Remove(Value key)
  {
    var root = SortedTree.Remove(_root, key, out var removed);
    return removed ? new ValueMap(root, Count - 1) : this;
  }

  public IEnumerable<Value> Keys => this.Select(entry => entry.Key);

  public IEnumerable<Value> Values => this.Select(entry => entry.Value);

  public IEnumerator<KeyValuePair<Value, Value>> GetEnumerator()
  {
    foreach (var leaf in SortedTree.Leaves(_root))
    {
      for (var i = 0; i < leaf.Keys.Length; i++)
      {
        yield return new KeyValuePair<Value, Value>(leaf.Keys[i], leaf.Values![i]);
      }
    }
  }

  IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

// A set's items, in key order, never changed after it is made.
internal sealed class ValueSet : IEnumerable<Value>
{
  private readonly SortedTree.Node? _root;

  private ValueSet(SortedTree.Node? root, int count)
  {
    _root = root;
    Count = count;
  }

  public static readonly ValueSet Empty = new(null, 0);

  public int Count { get; }

  public bool Contains(Value item)
  {
    var leaf = SortedTree.FindLeaf(_root, item);
    return leaf is not null && SortedTree.Search(leaf.Keys, item) >= 0;
  }

  // The set with the item in it; the same set when it already was.
  public ValueSet Add(Value item)
  {
    var root = SortedTree.Set(_root, item, default, false, false, out var added);
    return added ? new ValueSet(root, Count + 1) : this;
  }

  public ValueSet Remove(Value item)
  {
    var root = SortedTree.Remove(_root, item, out var removed);
    return removed ? new ValueSet(root, Count - 1) : this;
  }

  [MemberNotNullWhen(false, nameof(_root))]
  private bool IsEmpty => _root is null;

  public Value Min => IsEmpty ? throw new InvalidOperationException("the set is empty") : SortedTree.First(_root)!.Keys[0];

  public Value Max => IsEmpty ? throw new InvalidOperationException("the set is empty") : SortedTree.Last(_root)!.Keys[^1];

  // A set of items in any order, duplicates allowed.
  public static ValueSet From(IEnumerable<Value> items)
  {
    var sorted = items.ToArray();
    Array.Sort(sorted, MapKeyComparer.Instance);
    var distinct = new List<Value>(sorted.Length);
    foreach (var item in sorted)
    {
      if (distinct.Count == 0 || MapKeyComparer.Instance.Compare(distinct[^1], item) != 0)
      {
        distinct.Add(item);
      }
    }

    return FromSorted([.. distinct]);
  }

  private static ValueSet FromSorted(Value[] items) => new(SortedTree.FromSorted(items, null), items.Length);

  // The three below walk both sets side by side, in order, once.
  public ValueSet Union(ValueSet other) => FromSorted([.. Merge(other, keepLeft: true, keepBoth: true, keepRight: true)]);

  public ValueSet Intersect(ValueSet other) => FromSorted([.. Merge(other, keepLeft: false, keepBoth: true, keepRight: false)]);

  public ValueSet Except(ValueSet other) => FromSorted([.. Merge(other, keepLeft: true, keepBoth: false, keepRight: false)]);

  public bool IsSubsetOf(ValueSet other) => Count <= other.Count && this.All(other.Contains);

  private IEnumerable<Value> Merge(ValueSet other, bool keepLeft, bool keepBoth, bool keepRight)
  {
    using var left = GetEnumerator();
    using var right = other.GetEnumerator();
    var hasLeft = left.MoveNext();
    var hasRight = right.MoveNext();
    while (hasLeft || hasRight)
    {
      var comparison = !hasLeft ? 1 : !hasRight ? -1 : MapKeyComparer.Instance.Compare(left.Current, right.Current);
      if (comparison < 0)
      {
        if (keepLeft)
        {
          yield return left.Current;
        }

        hasLeft = left.MoveNext();
      }
      else if (comparison > 0)
      {
        if (keepRight)
        {
          yield return right.Current;
        }

        hasRight = right.MoveNext();
      }
      else
      {
        if (keepBoth)
        {
          yield return left.Current;
        }

        hasLeft = left.MoveNext();
        hasRight = right.MoveNext();
      }
    }
  }

  public IEnumerator<Value> GetEnumerator()
  {
    foreach (var leaf in SortedTree.Leaves(_root))
    {
      foreach (var key in leaf.Keys)
      {
        yield return key;
      }
    }
  }

  IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

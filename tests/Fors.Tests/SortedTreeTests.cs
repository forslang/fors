using Fors.Runtime;

namespace Fors.Tests;

// The persistent B+ tree under maps and sets, checked against .NET's sorted
// collections with the same comparer: random changes on trees big enough to
// be several levels deep, and every older version left as it was.
public class SortedTreeTests
{
  private static Value I(long n) => Value.Int(n);

  private static Value Key(int n) => n % 3 == 0 ? Value.String($"k{n}") : Value.Int(n);

  private static void AssertSame(SortedDictionary<Value, Value> expected, ValueMap actual)
  {
    Assert.Equal(expected.Count, actual.Count);
    Assert.Equal(expected.ToArray(), actual.ToArray());
  }

  private static void AssertSame(SortedSet<Value> expected, ValueSet actual)
  {
    Assert.Equal(expected.Count, actual.Count);
    Assert.Equal(expected.ToArray(), actual.ToArray());
    if (expected.Count > 0)
    {
      Assert.Equal(expected.Min, actual.Min);
      Assert.Equal(expected.Max, actual.Max);
    }
  }

  [Theory]
  [InlineData(1, 50)]
  [InlineData(2, 2_000)]
  [InlineData(3, 20_000)]
  public void AMap_AgreesWithASortedDictionary_AndKeepsEveryVersion(int seed, int steps)
  {
    var random = new Random(seed);
    var expected = new SortedDictionary<Value, Value>(MapKeyComparer.Instance);
    var map = ValueMap.Empty;
    var versions = new List<(ValueMap Map, KeyValuePair<Value, Value>[] Entries)>();
    for (var step = 0; step < steps; step++)
    {
      var key = Key(random.Next(steps));
      if (random.Next(4) == 0)
      {
        expected.Remove(key);
        map = map.Remove(key);
      }
      else
      {
        expected[key] = I(step);
        map = map.SetItem(key, I(step));
      }

      Assert.Equal(expected.TryGetValue(key, out var value), map.TryGetValue(key, out var found));
      Assert.Equal(value, found);
      if (step % (steps / 10) == 0)
      {
        versions.Add((map, expected.ToArray()));
      }
    }

    AssertSame(expected, map);
    foreach (var (version, entries) in versions)
    {
      Assert.Equal(entries, version.ToArray());
    }
  }

  [Theory]
  [InlineData(4, 3_000)]
  [InlineData(5, 30_000)]
  public void ASet_AgreesWithASortedSet_AndKeepsEveryVersion(int seed, int steps)
  {
    var random = new Random(seed);
    var expected = new SortedSet<Value>(MapKeyComparer.Instance);
    var set = ValueSet.Empty;
    var versions = new List<(ValueSet Set, Value[] Items)>();
    for (var step = 0; step < steps; step++)
    {
      var item = Key(random.Next(steps / 2));
      if (random.Next(3) == 0)
      {
        expected.Remove(item);
        set = set.Remove(item);
      }
      else
      {
        expected.Add(item);
        set = set.Add(item);
      }

      Assert.Equal(expected.Contains(item), set.Contains(item));
      if (step % (steps / 10) == 0)
      {
        versions.Add((set, expected.ToArray()));
      }
    }

    AssertSame(expected, set);
    foreach (var (version, items) in versions)
    {
      Assert.Equal(items, version.ToArray());
    }
  }

  [Fact]
  public void RemovingEverything_InAnyOrder_LeavesAnEmptyTree()
  {
    foreach (var seed in new[] { 1, 2, 3 })
    {
      var keys = Enumerable.Range(0, 5_000).Select(n => I(n)).ToArray();
      var map = keys.Aggregate(ValueMap.Empty, (m, k) => m.SetItem(k, k));
      new Random(seed).Shuffle(keys);
      foreach (var key in keys)
      {
        map = map.Remove(key);
        Assert.False(map.ContainsKey(key));
      }

      Assert.Equal(0, map.Count);
      Assert.True(map.IsEmpty);
      Assert.Empty(map);
    }
  }

  [Fact]
  public void AQueueOfSmallestFirst_TakesItemsInOrder()
  {
    var random = new Random(7);
    var expected = new SortedSet<Value>(MapKeyComparer.Instance);
    var frontier = ValueSet.Empty;
    for (var round = 0; round < 20_000; round++)
    {
      var item = Value.Tuple([I(random.Next(1000)), I(random.Next(1000))]);
      expected.Add(item);
      frontier = frontier.Add(item);
      if (round % 3 == 0)
      {
        Assert.Equal(expected.Min, frontier.Min);
        frontier = frontier.Remove(frontier.Min);
        expected.Remove(expected.Min);
      }
    }

    AssertSame(expected, frontier);
  }

  [Fact]
  public void Removing_AMissingKey_GivesTheSameMapOrSet()
  {
    var map = ValueMap.Empty.SetItem(I(1), I(1));
    var set = ValueSet.Empty.Add(I(1));

    Assert.Same(map, map.Remove(I(2)));
    Assert.Same(set, set.Remove(I(2)));
    Assert.Same(set, set.Add(I(1)));
  }

  [Fact]
  public void Adding_AKeyThatIsThere_IsRefusedByTryAdd_AndReplacedBySetItem()
  {
    var map = ValueMap.Empty.SetItem(I(1), I(10));

    Assert.Null(map.TryAdd(I(1), I(20)));
    Assert.Equal(I(20), map.SetItem(I(1), I(20))[I(1)]);
    Assert.Equal(I(10), map[I(1)]);
  }

  [Theory]
  [InlineData(0, 0)]
  [InlineData(10, 0)]
  [InlineData(0, 10)]
  [InlineData(500, 700)]
  [InlineData(3_000, 2_000)]
  public void SetOperations_AgreeWithSortedSets(int leftSize, int rightSize)
  {
    var random = new Random(leftSize + rightSize);
    var left = Enumerable.Range(0, leftSize).Select(_ => Key(random.Next(2 * (leftSize + rightSize + 1)))).ToList();
    var right = Enumerable.Range(0, rightSize).Select(_ => Key(random.Next(2 * (leftSize + rightSize + 1)))).ToList();
    var a = ValueSet.From(left);
    var b = ValueSet.From(right);
    var expectedA = new SortedSet<Value>(left, MapKeyComparer.Instance);
    var expectedB = new SortedSet<Value>(right, MapKeyComparer.Instance);

    AssertSame(expectedA, a);
    AssertSame(new SortedSet<Value>(expectedA.Union(expectedB), MapKeyComparer.Instance), a.Union(b));
    AssertSame(new SortedSet<Value>(expectedA.Intersect(expectedB), MapKeyComparer.Instance), a.Intersect(b));
    AssertSame(new SortedSet<Value>(expectedA.Except(expectedB), MapKeyComparer.Instance), a.Except(b));
    Assert.Equal(expectedA.IsSubsetOf(expectedB), a.IsSubsetOf(b));
    Assert.True(a.Intersect(b).IsSubsetOf(a));
    Assert.True(a.IsSubsetOf(a.Union(b)));
  }

  [Fact]
  public void ASetBuiltAtOnce_StillTakesChanges()
  {
    var set = ValueSet.From(Enumerable.Range(0, 1_000).Select(n => I(2 * n)));

    var changed = Enumerable.Range(0, 1_000).Aggregate(set, (s, n) => s.Add(I(2 * n + 1)));

    Assert.Equal(Enumerable.Range(0, 2_000).Select(n => I(n)), changed);
    Assert.Equal(1_000, set.Count);
  }
}

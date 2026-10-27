using System.Diagnostics;
using Fors.Runtime;

namespace Fors.Tests;

// MapKeyComparer puts every value that can be a map key in one fixed
// order: by kind first (int, string, bool, none, range, list, map), then
// by value within a kind. It must agree with Equals and be a proper total
// order, or a sorted dictionary loses or confuses keys.
public class MapKeyComparerTests
{
  private static readonly MapKeyComparer Comparer = MapKeyComparer.Instance;

  private static Value S(string text) => Value.String(text);

  private static Value I(int number) => Value.Int(number);

  private static Value L(params Value[] items) => Value.List(items);

  private static Value Map(params (Value Key, Value Value)[] entries)
  {
    var dictionary = Value.EmptyMap.AsMap;
    foreach (var (key, value) in entries)
    {
      dictionary = dictionary.Add(key, value);
    }

    return Value.Map(dictionary);
  }

  // Every key in its expected place: each value comes strictly before the
  // next one.
  private static Value[] InOrder() =>
  [
    I(int.MinValue),
    I(-1),
    I(0),
    I(2),
    I(10),
    I(int.MaxValue),
    S(""),
    S("A"),
    S("B"),
    S("Z"),
    S("a"),
    S("ab"),
    S("b"),
    S("z"),
    S("é"),
    S("👋"),
    Value.Bool(false),
    Value.Bool(true),
    Value.None,
    Value.Range(-5, 0),
    Value.Range(0, 0),
    Value.Range(0, 3),
    Value.Range(1, 1),
    Value.Range(1, 4),
    L(),
    L(I(1)),
    L(I(1), I(1)),
    L(I(1), I(2)),
    L(I(1), S("a")),
    L(I(2)),
    L(S("a")),
    L(L()),
    L(L(I(1))),
    Value.EmptyMap,
    Map((I(1), I(9))),
    Map((S("a"), I(1))),
    Map((S("a"), I(1)), (S("b"), I(0))),
    Map((S("a"), I(2))),
    Map((S("a"), S("1"))),
    Map((S("b"), I(0))),
  ];

  private static int Sign(int comparison) => Math.Sign(comparison);

  [Fact]
  public void Instance_IsTheOnlyOne()
  {
    Assert.Same(MapKeyComparer.Instance, Comparer);
  }

  [Fact]
  public void Keys_AreInTheirExpectedOrder()
  {
    var keys = InOrder();

    for (var i = 0; i + 1 < keys.Length; i++)
    {
      Assert.True(Comparer.Compare(keys[i], keys[i + 1]) < 0, $"{keys[i]} should come before {keys[i + 1]}");
    }
  }

  [Fact]
  public void Sorting_ShuffledKeys_GivesTheExpectedOrder()
  {
    var keys = InOrder();
    var shuffled = keys.OrderBy(key => key.ToString().GetHashCode(StringComparison.Ordinal)).ToList();

    shuffled.Sort(Comparer);

    Assert.Equal(keys, shuffled);
  }

  // Compare must be a total order: 0 exactly for equal values, the sign
  // flipped when the arguments are swapped, and transitive.
  [Fact]
  public void EveryPair_ComparesConsistentlyWithEquals()
  {
    var keys = InOrder();

    for (var i = 0; i < keys.Length; i++)
    {
      for (var j = 0; j < keys.Length; j++)
      {
        var forward = Comparer.Compare(keys[i], keys[j]);
        var backward = Comparer.Compare(keys[j], keys[i]);

        Assert.Equal(Sign(i.CompareTo(j)), Sign(forward));
        Assert.Equal(-Sign(forward), Sign(backward));
        Assert.Equal(forward == 0, keys[i].Equals(keys[j]));
      }
    }
  }

  [Fact]
  public void EqualValuesMadeSeparately_CompareAsEqual()
  {
    Assert.Equal(0, Comparer.Compare(S(new string(['a', 'b'])), S("ab")));
    Assert.Equal(0, Comparer.Compare(L(I(1), L(S("x"))), L(I(1), L(S("x")))));
    Assert.Equal(0, Comparer.Compare(Value.Range(1, 4), Value.Range(1, 4)));
    Assert.Equal(0, Comparer.Compare(Map((S("b"), I(2)), (S("a"), I(1))), Map((S("a"), I(1)), (S("b"), I(2)))));
    Assert.Equal(0, Comparer.Compare(Value.None, default));
  }

  // Comparing by subtracting would overflow here and give the wrong sign.
  [Fact]
  public void ExtremeInts_CompareWithoutOverflow()
  {
    Assert.True(Comparer.Compare(I(int.MaxValue), I(-1)) > 0);
    Assert.True(Comparer.Compare(I(int.MinValue), I(1)) < 0);
    Assert.True(Comparer.Compare(I(int.MinValue), I(int.MaxValue)) < 0);
  }

  // Ordinal: by UTF-16 code units, so capital letters come before small
  // ones, and a precomposed é differs from e followed by a combining accent.
  [Fact]
  public void Strings_CompareOrdinally()
  {
    Assert.True(Comparer.Compare(S("Z"), S("a")) < 0);
    Assert.True(Comparer.Compare(S("a"), S("aa")) < 0);
    Assert.NotEqual(0, Comparer.Compare(S("é"), S("é")));
  }

  [Fact]
  public void Ranges_CompareByTheirBounds_NotTheirItems()
  {
    Assert.NotEqual(0, Comparer.Compare(Value.Range(5, 1), Value.Range(3, 0)));
    Assert.True(Comparer.Compare(Value.Range(1, 3), Value.Range(1, 4)) < 0);
    Assert.True(Comparer.Compare(Value.Range(1, 9), Value.Range(2, 3)) < 0);
  }

  [Fact]
  public void Lists_CompareItemByItem_ThenByLength()
  {
    Assert.True(Comparer.Compare(L(I(3), I(4)), L(I(3), I(5))) < 0);
    Assert.True(Comparer.Compare(L(I(3), I(4), I(0)), L(I(3), I(5))) < 0);
    Assert.True(Comparer.Compare(L(I(1)), L(I(1), I(0))) < 0);
    Assert.True(Comparer.Compare(L(I(1), I(0)), L(I(1))) > 0);
  }

  [Fact]
  public void Maps_CompareEntryByEntry_KeyThenValue_ThenByCount()
  {
    Assert.True(Comparer.Compare(Map((S("a"), I(9))), Map((S("b"), I(1)))) < 0);
    Assert.True(Comparer.Compare(Map((S("a"), I(1))), Map((S("a"), I(2)))) < 0);
    Assert.True(Comparer.Compare(Map((S("a"), I(1))), Map((S("a"), I(1)), (S("b"), I(2)))) < 0);
    Assert.True(Comparer.Compare(Value.EmptyMap, Map((I(0), I(0)))) < 0);
  }

  // A kind that can't be a key is a bug wherever it shows up: MakeMap and
  // set check keys before they reach the comparer.
  public static TheoryData<string> NotKeys => ["function", "native function", "buffer"];

  [Theory]
  [MemberData(nameof(NotKeys))]
  public void AValueThatCantBeAKey_IsABug(string kind)
  {
    var value = kind switch
    {
      "function" => Value.Function(new FunctionObject("f", 0, new Fors.Bytecode.Chunk())),
      "native function" => Value.NativeFunction(Builtins.Functions[0]),
      _ => Value.Buffer(),
    };

    Assert.Throws<UnreachableException>(() => Comparer.Compare(value, I(1)));
    Assert.Throws<UnreachableException>(() => Comparer.Compare(I(1), value));
    Assert.Throws<UnreachableException>(() => Comparer.Compare(value, value));
  }

  // The comparer is what places and finds keys in a map, so lookups must
  // work with keys made separately from the ones stored.
  [Fact]
  public void AMap_FindsKeysMadeSeparately()
  {
    var map = Map((L(I(3), I(4)), S("grid")), (S("name"), S("Fors")), (Value.Range(0, 3), S("range")));

    Assert.Equal(S("grid"), map.AsMap[L(I(3), I(4))]);
    Assert.Equal(S("Fors"), map.AsMap[S(new string(['n', 'a', 'm', 'e']))]);
    Assert.Equal(S("range"), map.AsMap[Value.Range(0, 3)]);
    Assert.False(map.AsMap.ContainsKey(L(I(4), I(3))));
  }

  [Fact]
  public void AMap_KeepsEqualKeysAsOne()
  {
    var map = Map((L(I(1)), I(1))).AsMap.SetItem(L(I(1)), I(2));

    Assert.Single(map);
    Assert.Equal(I(2), map[L(I(1))]);
  }
}

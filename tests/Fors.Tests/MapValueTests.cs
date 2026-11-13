using System.Collections.Immutable;
using System.Diagnostics;
using Fors.Runtime;

namespace Fors.Tests;

// Map values: a sorted, immutable dictionary from Value to Value behind a
// Value of kind map, always built from the empty map so every map uses
// MapKeyComparer.
public class MapValueTests
{
  private static Value Map(params (Value Key, Value Value)[] entries)
  {
    var dictionary = Value.EmptyMap.AsMap;
    foreach (var (key, value) in entries)
    {
      dictionary = dictionary.Add(key, value);
    }

    return Value.Map(dictionary);
  }

  private static Value S(string text) => Value.String(text);

  private static Value I(int number) => Value.Int(number);

  private static Value NewFunction(string name) =>
    Value.Function(new FunctionObject(name, 0, new Fors.Bytecode.Chunk()));

  [Fact]
  public void EmptyMap_IsAnEmptyMap()
  {
    Assert.Equal(ValueKind.Map, Value.EmptyMap.Kind);
    Assert.True(Value.EmptyMap.IsMap);
    Assert.True(Value.EmptyMap.AsMap.IsEmpty);
  }

  [Fact]
  public void Map_GivesBackItsEntries()
  {
    var map = Map((S("a"), I(1)), (S("b"), I(2)));

    Assert.Equal(ValueKind.Map, map.Kind);
    Assert.Equal(2, map.AsMap.Count);
    Assert.Equal(I(1), map.AsMap[S("a")]);
    Assert.Equal(I(2), map.AsMap[S("b")]);
  }

  [Fact]
  public void Map_IsNamedMap()
  {
    Assert.Equal("map", ValueKind.Map.Name());
  }

  [Fact]
  public void OnlyAMap_IsAMap()
  {
    Assert.False(Value.None.IsMap);
    Assert.False(Value.List([]).IsMap);
    Assert.False(Value.String("[:]").IsMap);
    Assert.False(Value.EmptyMap.IsList);
  }

  [Fact]
  public void AsMap_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected map, found int", Assert.Throws<RuntimeError>(() => I(1).AsMap).Message);
    Assert.Equal("expected map, found list", Assert.Throws<RuntimeError>(() => Value.List([]).AsMap).Message);
  }

  [Fact]
  public void OtherAsX_OnAMap_NameTheMap()
  {
    Assert.Equal("expected int, found map", Assert.Throws<RuntimeError>(() => Value.EmptyMap.AsInt).Message);
    Assert.Equal("expected list, found map", Assert.Throws<RuntimeError>(() => Value.EmptyMap.AsList.Length).Message);
  }

  // A dictionary made without MapKeyComparer would fall back to a default
  // comparer that Value doesn't support, so the factory refuses it at once.
  [Fact]
  public void Map_OfADictionaryWithAnotherComparer_IsABug()
  {
    var withoutComparer = ImmutableSortedDictionary<Value, Value>.Empty;
    var withOtherComparer = ImmutableSortedDictionary.Create<Value, Value>(Comparer<Value>.Create((_, _) => 0));

    Assert.Throws<UnreachableException>(() => Value.Map(withoutComparer));
    Assert.Throws<UnreachableException>(() => Value.Map(withOtherComparer));
  }

  [Fact]
  public void Changing_AMapsDictionary_LeavesTheMapAlone()
  {
    var map = Map((S("a"), I(1)));

    var changed = Value.Map(map.AsMap.SetItem(S("a"), I(2)).Add(S("b"), I(3)));

    Assert.Equal(I(1), map.AsMap[S("a")]);
    Assert.Single(map.AsMap);
    Assert.Equal(2, changed.AsMap.Count);
  }

  [Fact]
  public void Maps_WithTheSameEntriesInAnyOrder_AreEqual()
  {
    var ab = Map((S("a"), I(1)), (S("b"), I(2)));
    var ba = Map((S("b"), I(2)), (S("a"), I(1)));

    Assert.True(ab.Equals(ba));
    Assert.True(ab == ba);
    Assert.False(ab != ba);
    Assert.Equal(ab.GetHashCode(), ba.GetHashCode());
  }

  [Fact]
  public void EmptyMaps_AreEqual()
  {
    Assert.Equal(Value.EmptyMap, Map());
    Assert.Equal(Value.EmptyMap.GetHashCode(), Map().GetHashCode());
  }

  public static TheoryData<string, string> DifferentMaps => new()
  {
    { "another value", "a=2" },
    { "another key", "c=1" },
    { "an extra entry", "a=1,b=2" },
    { "no entries", "" },
    { "a value of another kind", "a=\"1\"" },
  };

  [Theory]
  [MemberData(nameof(DifferentMaps))]
  public void MapsThatDiffer_AreNotEqual(string difference, string entries)
  {
    var original = Map((S("a"), I(1)));
    var other = Map([.. entries.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Entry)]);

    Assert.False(original.Equals(other), difference);
    Assert.False(other.Equals(original), difference);

    static (Value, Value) Entry(string entry)
    {
      var parts = entry.Split('=');
      var value = parts[1].StartsWith('"') ? S(parts[1].Trim('"')) : I(int.Parse(parts[1]));
      return (S(parts[0]), value);
    }
  }

  [Fact]
  public void AMap_IsNeverEqualToAListOrAnotherKind()
  {
    Assert.NotEqual(Value.EmptyMap, Value.List([]));
    Assert.NotEqual(Map((I(1), I(2))), Value.List([Value.List([I(1), I(2)])]));
    Assert.NotEqual(Value.EmptyMap, Value.None);
  }

  // Map values may be functions, which compare by identity; Equals must
  // handle them, unlike the key comparer, which never sees one.
  [Fact]
  public void FunctionValues_AreComparedByIdentity()
  {
    var f = NewFunction("f");
    var print = Value.NativeFunction(Builtins.Functions[0]);

    Assert.Equal(Map((S("f"), f), (S("p"), print)), Map((S("p"), print), (S("f"), f)));
    Assert.NotEqual(Map((S("f"), f)), Map((S("f"), NewFunction("f"))));
  }

  [Fact]
  public void NestedMaps_AreComparedAndHashedByContent()
  {
    var inner = Map((I(1), S("one")));
    var nested = Map((S("inner"), inner), (S("list"), Value.List([inner])));
    var copy = Map((S("list"), Value.List([Map((I(1), S("one")))])), (S("inner"), Map((I(1), S("one")))));

    Assert.Equal(nested, copy);
    Assert.Equal(nested.GetHashCode(), copy.GetHashCode());
    Assert.NotEqual(nested, Map((S("inner"), inner), (S("list"), Value.List([Value.EmptyMap]))));
  }

  [Fact]
  public void ListsOfMaps_AreComparedByTheirMaps()
  {
    Assert.Equal(Value.List([Map((S("a"), I(1)))]), Value.List([Map((S("a"), I(1)))]));
    Assert.NotEqual(Value.List([Map((S("a"), I(1)))]), Value.List([Map((S("a"), I(2)))]));
  }

  [Fact]
  public void Maps_WorkAsDictionaryKeys()
  {
    var seen = new Dictionary<Value, int>
    {
      [Map((S("a"), I(1)), (S("b"), I(2)))] = 1,
      [Value.EmptyMap] = 2,
    };

    Assert.Equal(1, seen[Map((S("b"), I(2)), (S("a"), I(1)))]);
    Assert.Equal(2, seen[Map()]);
    Assert.False(seen.ContainsKey(Map((S("a"), I(1)))));
  }

  [Fact]
  public void EmptyMap_PrintsAsAnEmptyMapLiteral()
  {
    Assert.Equal("[:]", Value.EmptyMap.ToString());
  }

  [Fact]
  public void Map_PrintsItsEntriesInKeyOrder()
  {
    Assert.Equal("[\"a\": 1, \"b\": 2, \"c\": 3]", Map((S("c"), I(3)), (S("a"), I(1)), (S("b"), I(2))).ToString());
    Assert.Equal("[1: 10, 2: 20, 10: 100]", Map((I(10), I(100)), (I(2), I(20)), (I(1), I(10))).ToString());
  }

  // Keys of different kinds print in the order of their kinds: ints first.
  [Fact]
  public void KeysOfDifferentKinds_PrintInKindOrder()
  {
    var map = Map((Value.Bool(true), I(3)), (S("a"), I(2)), (I(1), I(1)), (Value.None, I(4)));

    Assert.Equal("[1: 1, \"a\": 2, true: 3, none: 4]", map.ToString());
  }

  [Fact]
  public void StringKeysAndValues_PrintQuotedAndEscaped()
  {
    var map = Map((S("say \"hi\""), S("a\nb")), (S("tab"), S("\t")));

    Assert.Equal("[\"say \\\"hi\\\"\": \"a\\nb\", \"tab\": \"\\t\"]", map.ToString());
  }

  [Fact]
  public void NestedValues_PrintAsWritten()
  {
    var map = Map(
      (Value.List([I(3), I(4)]), S("x")),
      (S("m"), Map((S("k"), Value.List([S("v")])))),
      (S("r"), Value.Range(1, 4)),
      (S("e"), Value.EmptyMap));

    Assert.Equal("[\"e\": [:], \"m\": [\"k\": [\"v\"]], \"r\": 1..4, [3, 4]: \"x\"]", map.ToString());
  }

  [Fact]
  public void MapInAList_PrintsAsAMap()
  {
    Assert.Equal("[[:], [\"a\": 1]]", Value.List([Value.EmptyMap, Map((S("a"), I(1)))]).ToString());
  }

  [Fact]
  public void MapsPrint_TheSameWhateverTheInsertionOrder()
  {
    var entries = Enumerable.Range(0, 50).Select(i => (I(i * 7 % 50), S($"v{i}"))).ToArray();

    Assert.Equal(Map(entries).ToString(), Map([.. entries.Reverse()]).ToString());
  }
}

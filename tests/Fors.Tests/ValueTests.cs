using System.Globalization;
using Fors.Runtime;

namespace Fors.Tests;

// ValueKind is internal, so theories pass kinds by name (nameof) and parse
// them, as in LexerTests.
public class ValueTests
{
  private static Value[] Samples() =>
  [
    Value.None,
    Value.Int(0),
    Value.Int(5),
    Value.Int(-5),
    Value.String(""),
    Value.String("Fizz"),
    Value.Bool(true),
    Value.Bool(false),
    Value.List([]),
    Value.List([Value.Int(1)]),
    Value.List([Value.String("1")]),
    Value.List([Value.Int(1), Value.Int(2)]),
    Value.List([Value.Int(2), Value.Int(1)]),
    Value.List([Value.List([Value.Int(1)])]),
    Value.Range(1, 3),
    Value.Range(1, 4),
    Value.Range(0, 3),
    Value.Range(0, 0),
  ];

  [Fact]
  public void EachFactory_CreatesItsOwnKind()
  {
    Assert.Equal(ValueKind.None, Value.None.Kind);
    Assert.Equal(ValueKind.Int, Value.Int(5).Kind);
    Assert.Equal(ValueKind.String, Value.String("Fizz").Kind);
    Assert.Equal(ValueKind.Bool, Value.Bool(true).Kind);
    Assert.Equal(ValueKind.Bool, Value.Bool(false).Kind);
    Assert.Equal(ValueKind.List, Value.List([]).Kind);
    Assert.Equal(ValueKind.Range, Value.Range(1, 3).Kind);
  }

  // A value is a number and a reference, its kind worked out from the
  // reference, so arrays of values stay small.
  [Fact]
  public void AValue_Is16Bytes()
  {
    Assert.Equal(16, System.Runtime.CompilerServices.Unsafe.SizeOf<Value>());
  }

  // Every kind, from its factory, and the check for it agrees.
  [Fact]
  public void EveryKind_IsToldFromItsReference()
  {
    var shape = new StructShape("P", ["x"]);
    var caseShape = new EnumCaseShape("Shape", "Circle", 0, 1);
    var cases = new (Value Value, ValueKind Kind, bool Checked)[]
    {
      (Value.None, ValueKind.None, Value.None.IsNone),
      (default, ValueKind.None, default(Value).IsNone),
      (Value.Int(-3), ValueKind.Int, Value.Int(-3).IsInt),
      (Value.Float(0.5), ValueKind.Float, Value.Float(0.5).IsFloat),
      (Value.Bool(true), ValueKind.Bool, Value.Bool(true).IsBool),
      (Value.String("a"), ValueKind.String, Value.String("a").IsString),
      (Value.List([Value.Int(1)]), ValueKind.List, Value.List([]).IsList),
      (Value.Tuple([Value.Int(1), Value.None]), ValueKind.Tuple, Value.Tuple([Value.Int(1), Value.None]).IsTuple),
      (Value.Range(1, 3), ValueKind.Range, Value.Range(1, 3).IsRange),
      (Value.EmptyMap, ValueKind.Map, Value.EmptyMap.IsMap),
      (Value.EmptySet, ValueKind.Set, Value.EmptySet.IsSet),
      (Value.Buffer(), ValueKind.Buffer, Value.Buffer().IsBuffer),
      (Value.Struct(shape, [Value.Int(1)]), ValueKind.Struct, Value.Struct(shape, [Value.Int(1)]).IsStruct),
      (Value.Variant(caseShape, [Value.Int(2)]), ValueKind.Variant, Value.Variant(caseShape, [Value.Int(2)]).IsVariant),
      (Value.EnumCase(caseShape), ValueKind.EnumCase, true),
      (Value.StructCreation(new StructCreation(shape, [0])), ValueKind.StructCreation, true),
    };

    foreach (var (value, kind, isChecked) in cases)
    {
      Assert.Equal(kind, value.Kind);
      Assert.True(isChecked, kind.ToString());
    }
  }

  // Ints, floats and bools keep their payload in the same number, so values
  // of different kinds with the same bits must still differ.
  [Fact]
  public void SameBits_OfDifferentKinds_AreDifferentValues()
  {
    Assert.NotEqual(Value.Int(1), Value.Bool(true));
    Assert.NotEqual(Value.Int(0), Value.Bool(false));
    Assert.NotEqual(Value.Int(0), Value.Float(0.0));
    Assert.NotEqual(Value.Int(0), Value.None);
    Assert.False(Value.Int(1).BothIntsOrBools(Value.Bool(true)));
    Assert.True(Value.Int(1).BothIntsOrBools(Value.Int(2)));
    Assert.True(Value.Bool(true).BothIntsOrBools(Value.Bool(false)));
    Assert.False(Value.Float(1.0).BothIntsOrBools(Value.Float(1.0)));
  }

  // A zeroed Value (an empty stack slot) is none, not the integer 0.
  [Fact]
  public void DefaultValue_IsNone()
  {
    Assert.True(default(Value).IsNone);
    Assert.Equal(Value.None, default);
    var stack = new Value[1];
    Assert.True(stack[0].IsNone);
  }

  [Fact]
  public void EachKind_AnswersOnlyItsOwnCheck()
  {
    Assert.Equal((true, false, false, false, false), Checks(Value.None));
    Assert.Equal((false, true, false, false, false), Checks(Value.Int(1)));
    Assert.Equal((false, false, true, false, false), Checks(Value.String("a")));
    Assert.Equal((false, false, false, true, false), Checks(Value.Bool(true)));
    Assert.Equal((false, false, false, false, true), Checks(Value.List([])));

    static (bool, bool, bool, bool, bool) Checks(Value v) => (v.IsNone, v.IsInt, v.IsString, v.IsBool, v.IsList);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(42)]
  [InlineData(-7)]
  [InlineData(int.MaxValue)]
  [InlineData(int.MinValue)]
  public void Int_GivesBackItsNumber(int number)
  {
    Assert.Equal(number, Value.Int(number).AsInt);
  }

  [Theory]
  [InlineData("")]
  [InlineData("Fizz")]
  [InlineData("a # b")]
  public void String_GivesBackItsText(string text)
  {
    Assert.Equal(text, Value.String(text).AsString);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Bool_GivesBackItsValue(bool value)
  {
    Assert.Equal(value, Value.Bool(value).AsBool);
  }

  [Fact]
  public void AsInt_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected int, found string", Assert.Throws<RuntimeError>(() => Value.String("5").AsInt).Message);
    Assert.Equal("expected int, found bool", Assert.Throws<RuntimeError>(() => Value.Bool(true).AsInt).Message);
    Assert.Equal("expected int, found none", Assert.Throws<RuntimeError>(() => Value.None.AsInt).Message);
  }

  [Fact]
  public void AsString_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected string, found int", Assert.Throws<RuntimeError>(() => Value.Int(5).AsString).Message);
    Assert.Equal("expected string, found none", Assert.Throws<RuntimeError>(() => Value.None.AsString).Message);
  }

  // A bool is stored as 1 or 0, but an int is never a bool.
  [Fact]
  public void AsBool_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected bool, found int", Assert.Throws<RuntimeError>(() => Value.Int(1).AsBool).Message);
    Assert.Equal("expected bool, found string", Assert.Throws<RuntimeError>(() => Value.String("true").AsBool).Message);
    Assert.Equal("expected bool, found none", Assert.Throws<RuntimeError>(() => Value.None.AsBool).Message);
  }

  [Theory]
  [InlineData(nameof(ValueKind.None), "none")]
  [InlineData(nameof(ValueKind.Int), "int")]
  [InlineData(nameof(ValueKind.String), "string")]
  [InlineData(nameof(ValueKind.Bool), "bool")]
  [InlineData(nameof(ValueKind.List), "list")]
  public void Kind_IsNamedAsInFors(string kind, string expected)
  {
    Assert.Equal(expected, Enum.Parse<ValueKind>(kind).Name());
  }

  [Fact]
  public void EveryKind_HasAForsName()
  {
    foreach (var kind in Enum.GetValues<ValueKind>())
    {
      Assert.Equal(kind.Name(), kind.Name().ToLowerInvariant());
    }
  }

  [Fact]
  public void SameKindAndPayload_AreEqual()
  {
    Assert.Equal(Value.Int(5), Value.Int(5));
    Assert.Equal(Value.Bool(true), Value.Bool(true));
    Assert.Equal(Value.None, Value.None);
    Assert.True(Value.Int(5) == Value.Int(5));
    Assert.False(Value.Int(5) != Value.Int(5));
  }

  // Two different string objects with the same text are equal: strings
  // compare by content, not by reference.
  [Fact]
  public void Strings_AreComparedByContent()
  {
    var a = new string(['F', 'i', 'z', 'z']);
    var b = new string(['F', 'i', 'z', 'z']);
    Assert.False(ReferenceEquals(a, b));

    Assert.Equal(Value.String(a), Value.String(b));
    Assert.Equal(Value.String(a).GetHashCode(), Value.String(b).GetHashCode());
  }

  [Fact]
  public void DifferentPayloads_AreNotEqual()
  {
    Assert.NotEqual(Value.Int(5), Value.Int(6));
    Assert.NotEqual(Value.String("a"), Value.String("b"));
    Assert.NotEqual(Value.Bool(true), Value.Bool(false));
    Assert.True(Value.Int(5) != Value.Int(6));
  }

  // The same payload in a different kind is a different value: 1 is not
  // true, 0 is not none and "1" is not 1.
  [Fact]
  public void DifferentKinds_AreNeverEqual()
  {
    Assert.NotEqual(Value.Int(1), Value.Bool(true));
    Assert.NotEqual(Value.Int(0), Value.Bool(false));
    Assert.NotEqual(Value.Int(0), Value.None);
    Assert.NotEqual(Value.String("1"), Value.Int(1));
    Assert.NotEqual(Value.String(""), Value.None);
  }

  [Fact]
  public void EveryPairOfSamples_IsEqualOnlyToItself()
  {
    var samples = Samples();
    for (var i = 0; i < samples.Length; i++)
    {
      for (var j = 0; j < samples.Length; j++)
      {
        Assert.Equal(i == j, samples[i].Equals(samples[j]));
        Assert.Equal(i == j, samples[i] == samples[j]);
      }
    }
  }

  [Fact]
  public void EqualValues_HaveEqualHashes()
  {
    foreach (var value in Samples())
    {
      Assert.Equal(value.GetHashCode(), Copy(value).GetHashCode());
    }

    static Value Copy(Value v) => v.Kind switch
    {
      ValueKind.Int => Value.Int(v.AsInt),
      ValueKind.String => Value.String(new string(v.AsString.ToCharArray())),
      ValueKind.Bool => Value.Bool(v.AsBool),
      ValueKind.List => Value.List([.. v.AsList.ToArray().Select(Copy)]),
      ValueKind.Range => Value.Range(v.AsRange.Start, v.AsRange.End),
      _ => Value.None,
    };
  }

  // Maps will use values as keys, which needs Equals and GetHashCode to
  // agree.
  [Fact]
  public void Values_WorkAsDictionaryKeys()
  {
    var counts = new Dictionary<Value, int>
    {
      [Value.String("a")] = 1,
      [Value.Int(1)] = 2,
      [Value.Bool(true)] = 3,
      [Value.None] = 4,
      [Value.List([Value.Int(1), Value.String("a")])] = 5,
    };

    Assert.Equal(1, counts[Value.String(new string(['a']))]);
    Assert.Equal(2, counts[Value.Int(1)]);
    Assert.Equal(3, counts[Value.Bool(true)]);
    Assert.Equal(4, counts[default]);
    Assert.Equal(5, counts[Value.List([Value.Int(1), Value.String(new string(['a']))])]);
    Assert.Equal(5, counts.Count);
  }

  [Fact]
  public void Equals_WithAnObject_IsTrueOnlyForAnEqualValue()
  {
    Assert.True(Value.Int(5).Equals((object)Value.Int(5)));
    Assert.False(Value.Int(5).Equals((object)Value.Int(6)));
    Assert.False(Value.Int(5).Equals((object)5));
    Assert.False(Value.String("a").Equals((object)"a"));
    Assert.False(Value.None.Equals(null));
  }

  [Fact]
  public void List_GivesBackItsItemsInOrder()
  {
    var list = Value.List([Value.Int(1), Value.String("a"), Value.None]);

    Assert.Equal([Value.Int(1), Value.String("a"), Value.None], list.AsList.ToArray());
  }

  [Fact]
  public void EmptyList_HasNoItems()
  {
    Assert.Equal(0, Value.List([]).AsList.Length);
  }

  [Fact]
  public void AsList_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected list, found int", Assert.Throws<RuntimeError>(() => Value.Int(1).AsList.Length).Message);
    Assert.Equal("expected list, found string", Assert.Throws<RuntimeError>(() => Value.String("[]").AsList.Length).Message);
    Assert.Equal("expected list, found none", Assert.Throws<RuntimeError>(() => Value.None.AsList.Length).Message);
  }

  [Fact]
  public void OtherAsX_OnAList_NameTheList()
  {
    Assert.Equal("expected int, found list", Assert.Throws<RuntimeError>(() => Value.List([]).AsInt).Message);
    Assert.Equal("expected bool, found list", Assert.Throws<RuntimeError>(() => Value.List([]).AsBool).Message);
  }

  // Lists compare by their items, not by reference: two lists built
  // separately with equal items are equal, and so are their hashes.
  [Fact]
  public void Lists_AreComparedByTheirItems()
  {
    var a = Value.List([Value.Int(1), Value.String("a"), Value.List([Value.Bool(true)])]);
    var b = Value.List([Value.Int(1), Value.String(new string(['a'])), Value.List([Value.Bool(true)])]);

    Assert.Equal(a, b);
    Assert.True(a == b);
    Assert.Equal(a.GetHashCode(), b.GetHashCode());
  }

  [Theory]
  [InlineData(new[] { 1, 2 }, new[] { 1, 2, 3 })]
  [InlineData(new[] { 1, 2, 3 }, new[] { 1, 2 })]
  [InlineData(new int[0], new[] { 1 })]
  [InlineData(new[] { 1, 2 }, new[] { 1, 3 })]
  public void ListsOfDifferentLengthsOrItems_AreNotEqual(int[] left, int[] right)
  {
    Assert.NotEqual(Ints(left), Ints(right));

    static Value Ints(int[] numbers) => Value.List([.. numbers.Select(n => Value.Int(n))]);
  }

  // A list holding none is not the empty list, and a list of one item is
  // not the item.
  [Fact]
  public void List_IsNotEqualToWhatItHolds()
  {
    Assert.NotEqual(Value.List([Value.None]), Value.List([]));
    Assert.NotEqual(Value.List([Value.Int(1)]), Value.Int(1));
    Assert.NotEqual(Value.List([]), Value.None);
  }

  [Fact]
  public void EqualListsWithDifferentArrays_HaveEqualHashes()
  {
    Value[] items = [Value.Int(1), Value.Int(2)];

    Assert.Equal(Value.List(items).GetHashCode(), Value.List([Value.Int(1), Value.Int(2)]).GetHashCode());
  }

  // Inside a list strings are quoted, so ["a, b"] and ["a", "b"] print
  // differently; on their own they still print without quotes.
  [Fact]
  public void List_PrintsItsItemsWithStringsQuoted()
  {
    Assert.Equal("[]", Value.List([]).ToString());
    Assert.Equal("[1]", Value.List([Value.Int(1)]).ToString());
    Assert.Equal("[1, 2, 3]", Value.List([Value.Int(1), Value.Int(2), Value.Int(3)]).ToString());
    Assert.Equal("[\"a\", \"b\"]", Value.List([Value.String("a"), Value.String("b")]).ToString());
    Assert.Equal("[\"a, b\"]", Value.List([Value.String("a, b")]).ToString());
    Assert.Equal("[\"\"]", Value.List([Value.String("")]).ToString());
    Assert.Equal("[true, none]", Value.List([Value.Bool(true), Value.None]).ToString());
  }

  [Fact]
  public void NestedList_PrintsItsInnerStringsQuoted()
  {
    var nested = Value.List([Value.List([Value.String("a")]), Value.List([]), Value.Int(1)]);

    Assert.Equal("[[\"a\"], [], 1]", nested.ToString());
  }

  // Inside a list, a string is written the way it would be typed in Fors:
  // the characters that have escapes are escaped again, so the output can
  // be pasted back as code and a stray \r from a file shows.
  [Theory]
  [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
  [InlineData("a\nb", "\"a\\nb\"")]
  [InlineData("a\tb", "\"a\\tb\"")]
  [InlineData("3\r", "\"3\\r\"")]
  [InlineData("a\\b", "\"a\\\\b\"")]
  [InlineData("\\n", "\"\\\\n\"")]
  [InlineData("\\\"", "\"\\\\\\\"\"")]
  [InlineData("\r\n", "\"\\r\\n\"")]
  [InlineData("👋 é", "\"👋 é\"")]
  [InlineData("{x}", "\"\\{x}\"")]
  public void StringInAList_IsEscaped(string text, string expected)
  {
    Assert.Equal($"[{expected}]", Value.List([Value.String(text)]).ToString());
    Assert.Equal(expected, Value.QuotedIfString(Value.String(text)));
  }

  [Theory]
  [InlineData("a\nb")]
  [InlineData("say \"hi\"")]
  [InlineData("a\tb\r")]
  [InlineData("a\\b")]
  public void StringOnItsOwn_PrintsUnescaped(string text)
  {
    Assert.Equal(text, Value.String(text).ToString());
  }

  [Fact]
  public void QuotedIfString_LeavesOtherKindsAlone()
  {
    Assert.Equal("5", Value.QuotedIfString(Value.Int(5)));
    Assert.Equal("none", Value.QuotedIfString(Value.None));
    Assert.Equal("[\"a\\n\"]", Value.QuotedIfString(Value.List([Value.String("a\n")])));
  }

  // Strings print without quotes, as print should show them.
  [Theory]
  [InlineData("Fizz", "Fizz")]
  [InlineData("", "")]
  [InlineData("\"quoted\"", "\"quoted\"")]
  public void String_PrintsItsTextWithoutQuotes(string text, string expected)
  {
    Assert.Equal(expected, Value.String(text).ToString());
  }

  [Fact]
  public void OtherKinds_PrintAsWrittenInFors()
  {
    Assert.Equal("5", Value.Int(5).ToString());
    Assert.Equal("0", Value.Int(0).ToString());
    Assert.Equal("true", Value.Bool(true).ToString());
    Assert.Equal("false", Value.Bool(false).ToString());
    Assert.Equal("none", Value.None.ToString());
    Assert.Equal("none", default(Value).ToString());
  }

  // Swedish formatting writes negative numbers with U+2212; output must
  // not depend on the machine's culture.
  [Fact]
  public void NegativeInt_PrintsWithAnAsciiMinusInAnyCulture()
  {
    var original = CultureInfo.CurrentCulture;
    try
    {
      foreach (var culture in new[] { "sv-SE", "en-US", "de-DE", "fa-IR" })
      {
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        Assert.Equal("-5", Value.Int(-5).ToString());
        Assert.Equal("-9223372036854775808", Value.Int(long.MinValue).ToString());
      }
    }
    finally
    {
      CultureInfo.CurrentCulture = original;
    }
  }

  [Fact]
  public void Range_GivesBackItsBounds()
  {
    var range = Value.Range(2, 5).AsRange;

    Assert.Equal(2, range.Start);
    Assert.Equal(5, range.End);
  }

  [Fact]
  public void Range_AnswersOnlyItsOwnCheck()
  {
    var range = Value.Range(1, 3);

    Assert.True(range.IsRange);
    Assert.False(range.IsList);
    Assert.False(range.IsInt);
    Assert.False(Value.List([]).IsRange);
  }

  // A range stores both bounds, so two ranges built separately are equal
  // when their bounds are, and so are their hashes.
  [Fact]
  public void Ranges_AreComparedByTheirBounds()
  {
    Assert.Equal(Value.Range(1, 3), Value.Range(1, 3));
    Assert.Equal(Value.Range(1, 3).GetHashCode(), Value.Range(1, 3).GetHashCode());
    Assert.NotEqual(Value.Range(1, 3), Value.Range(1, 4));
  }

  // Equality is by bounds, not by items: two empty ranges with different
  // bounds are not equal (as in Rust, unlike Python).
  [Fact]
  public void EmptyRangesWithDifferentBounds_AreNotEqual()
  {
    Assert.NotEqual(Value.Range(5, 1), Value.Range(3, 0));
  }

  [Fact]
  public void Range_IsNotEqualToAListOfTheSameItems()
  {
    Assert.NotEqual(Value.Range(1, 3), Value.List([Value.Int(1), Value.Int(2)]));
  }

  [Theory]
  [InlineData(1, 4, "1..4")]
  [InlineData(0, 0, "0..0")]
  [InlineData(-2, 3, "-2..3")]
  [InlineData(5, 1, "5..1")]
  public void Range_PrintsItsBoundsWithAnExclusiveEnd(int start, int end, string expected)
  {
    Assert.Equal(expected, Value.Range(start, end).ToString());
  }

  [Fact]
  public void RangeInAList_PrintsWithoutQuotes()
  {
    Assert.Equal("[1..3, 5..7]", Value.List([Value.Range(1, 3), Value.Range(5, 7)]).ToString());
  }

  [Fact]
  public void NegativeRange_PrintsWithAnAsciiMinusInAnyCulture()
  {
    var original = CultureInfo.CurrentCulture;
    try
    {
      CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
      Assert.Equal("-5..-1", Value.Range(-5, -1).ToString());
    }
    finally
    {
      CultureInfo.CurrentCulture = original;
    }
  }

  [Fact]
  public void AsRange_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected range, found int", Assert.Throws<RuntimeError>(() => Value.Int(1).AsRange).Message);
    Assert.Equal("expected range, found list", Assert.Throws<RuntimeError>(() => Value.List([]).AsRange).Message);
    Assert.Equal("expected list, found range", Assert.Throws<RuntimeError>(() => Value.Range(1, 3).AsList.Length).Message);
  }

  private static FunctionObject NewFunction(string name, int arity = 0) => new(name, arity, new Fors.Bytecode.Chunk());

  [Fact]
  public void Function_GivesBackTheSameObject()
  {
    var function = NewFunction("f", 2);
    var value = Value.Function(function);

    Assert.Equal(ValueKind.Function, value.Kind);
    Assert.True(value.IsFunction);
    Assert.Same(function, value.AsFunction);
  }

  // Functions compare by identity: the same object is equal to itself,
  // two different objects are not, even with the same name and arity.
  [Fact]
  public void Functions_AreComparedByIdentity()
  {
    var function = NewFunction("f");

    Assert.Equal(Value.Function(function), Value.Function(function));
    Assert.Equal(Value.Function(function).GetHashCode(), Value.Function(function).GetHashCode());
    Assert.NotEqual(Value.Function(function), Value.Function(NewFunction("f")));
  }

  [Fact]
  public void Function_IsNotEqualToOtherKinds()
  {
    var function = Value.Function(NewFunction("f"));

    Assert.NotEqual(Value.None, function);
    Assert.NotEqual(Value.String("f"), function);
    Assert.NotEqual(Value.String("<fn f>"), function);
  }

  [Fact]
  public void Function_PrintsItsName()
  {
    Assert.Equal("<fn double>", Value.Function(NewFunction("double", 1)).ToString());
  }

  [Fact]
  public void AsFunction_OnAnotherKind_IsARuntimeErrorNamingBothTypes()
  {
    Assert.Equal("expected function, found int", Assert.Throws<RuntimeError>(() => Value.Int(1).AsFunction).Message);
    Assert.Equal("expected int, found function", Assert.Throws<RuntimeError>(() => Value.Function(NewFunction("f")).AsInt).Message);
  }

  private static NativeFunctionObject NewNative(string name) => new(name, 1, (_, _) => Value.None);

  [Fact]
  public void NativeFunction_GivesBackTheSameObject()
  {
    var native = NewNative("f");
    var value = Value.NativeFunction(native);

    Assert.Equal(ValueKind.NativeFunction, value.Kind);
    Assert.True(value.IsNativeFunction);
    Assert.False(value.IsFunction);
    Assert.Same(native, value.AsNativeFunction);
  }

  // To a Fors program a native is a function like any other, so its
  // type name is the same; only its printed form tells them apart.
  [Fact]
  public void NativeFunction_IsNamedFunction()
  {
    Assert.Equal(ValueKind.Function.Name(), ValueKind.NativeFunction.Name());
    Assert.Equal("expected int, found function", Assert.Throws<RuntimeError>(() => Value.NativeFunction(NewNative("f")).AsInt).Message);
  }

  [Fact]
  public void NativeFunction_PrintsItsName()
  {
    Assert.Equal("<native fn print>", Value.NativeFunction(NewNative("print")).ToString());
  }

  [Fact]
  public void NativeFunctions_AreComparedByIdentity()
  {
    var native = NewNative("f");

    Assert.Equal(Value.NativeFunction(native), Value.NativeFunction(native));
    Assert.Equal(Value.NativeFunction(native).GetHashCode(), Value.NativeFunction(native).GetHashCode());
    Assert.NotEqual(Value.NativeFunction(native), Value.NativeFunction(NewNative("f")));
  }

  // A native and a function are different kinds, even with the same name.
  [Fact]
  public void NativeFunction_IsNotEqualToAFunction()
  {
    Assert.NotEqual(Value.Function(NewFunction("f")), Value.NativeFunction(NewNative("f")));
  }

  // Only the VM asks for a native, after checking the kind, so anything
  // else is a bug in the VM rather than in the program.
  [Fact]
  public void AsNativeFunction_OnAnotherKind_IsAVmBug()
  {
    Assert.Throws<System.Diagnostics.UnreachableException>(() => Value.Function(NewFunction("f")).AsNativeFunction);
  }
}

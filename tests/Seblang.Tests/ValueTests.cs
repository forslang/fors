using System.Globalization;
using Seblang.Runtime;

namespace Seblang.Tests;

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
  ];

  [Fact]
  public void EachFactory_CreatesItsOwnKind()
  {
    Assert.Equal(ValueKind.None, Value.None.Kind);
    Assert.Equal(ValueKind.Int, Value.Int(5).Kind);
    Assert.Equal(ValueKind.String, Value.String("Fizz").Kind);
    Assert.Equal(ValueKind.Bool, Value.Bool(true).Kind);
    Assert.Equal(ValueKind.Bool, Value.Bool(false).Kind);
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
    Assert.Equal((true, false, false, false), Checks(Value.None));
    Assert.Equal((false, true, false, false), Checks(Value.Int(1)));
    Assert.Equal((false, false, true, false), Checks(Value.String("a")));
    Assert.Equal((false, false, false, true), Checks(Value.Bool(true)));

    static (bool, bool, bool, bool) Checks(Value v) => (v.IsNone, v.IsInt, v.IsString, v.IsBool);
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
  public void Kind_IsNamedAsInSeblang(string kind, string expected)
  {
    Assert.Equal(expected, Enum.Parse<ValueKind>(kind).Name());
  }

  [Fact]
  public void EveryKind_HasASeblangName()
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
    };

    Assert.Equal(1, counts[Value.String(new string(['a']))]);
    Assert.Equal(2, counts[Value.Int(1)]);
    Assert.Equal(3, counts[Value.Bool(true)]);
    Assert.Equal(4, counts[default]);
    Assert.Equal(4, counts.Count);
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
  public void OtherKinds_PrintAsWrittenInSeblang()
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
        Assert.Equal("-2147483648", Value.Int(int.MinValue).ToString());
      }
    }
    finally
    {
      CultureInfo.CurrentCulture = original;
    }
  }
}

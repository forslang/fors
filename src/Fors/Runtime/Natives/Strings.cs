using System.Globalization;
using System.Text;

namespace Fors.Runtime.Natives;

internal static class Strings
{
  private const string Module = Modules.Strings;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("chars", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      var characters = new Value[CodePoints(text)];
      var i = 0;
      foreach (var rune in text.EnumerateRunes())
      {
        characters[i++] = Character(rune);
      }

      return Value.List(characters);
    }),

    Native("lines", 1, (_, arguments) =>
    {
      using var reader = new StringReader(arguments[0].AsString);
      var list = new List<Value>();
      while (reader.ReadLine() is { } line)
      {
        list.Add(Value.String(line));
      }

      return Value.List([.. list]);
    }),

    Native("split", 2, (_, arguments) =>
    {
      var source = arguments[0].AsString;
      var separator = arguments[1].AsString;
      if (separator.Length == 0)
      {
        throw new RuntimeError($"the separator can't be empty (use '{Module}.chars' to split into characters)");
      }

      return Value.List([.. source.Split(separator).Select(Value.String)]);
    }),

    // The three questions about a part of a text compare ordinally, as
    // strings compare everywhere else; an empty part is always there.
    Native("starts_with", 2, (_, arguments) =>
      Value.Bool(arguments[0].AsString.StartsWith(arguments[1].AsString, StringComparison.Ordinal))),

    Native("ends_with", 2, (_, arguments) =>
      Value.Bool(arguments[0].AsString.EndsWith(arguments[1].AsString, StringComparison.Ordinal))),

    Native("contains", 2, (_, arguments) =>
      Value.Bool(arguments[0].AsString.Contains(arguments[1].AsString, StringComparison.Ordinal))),

    Native("trim", 1, (_, arguments) => Value.String(arguments[0].AsString.Trim())),

    Native("join", 2, (_, arguments) =>
    {
      var items = arguments[0].AsList;
      var separator = arguments[1].AsString;
      var parts = new string[items.Length];
      for (var i = 0; i < items.Length; i++)
      {
        parts[i] = items[i].AsString;
      }

      return Value.String(string.Join(separator, parts));
    }),

    Native("replace", 3, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      var old = arguments[1].AsString;
      if (old.Length == 0)
      {
        throw new RuntimeError("the text to replace can't be empty");
      }

      return Value.String(text.Replace(old, arguments[2].AsString, StringComparison.Ordinal));
    }),

    // Invariant, so a program does the same on every machine (Turkish
    // rules would turn "i" into "İ").
    Native("upper", 1, (_, arguments) => Value.String(arguments[0].AsString.ToUpperInvariant())),

    Native("lower", 1, (_, arguments) => Value.String(arguments[0].AsString.ToLowerInvariant())),

    Native("trim_start", 1, (_, arguments) => Value.String(arguments[0].AsString.TrimStart())),

    Native("trim_end", 1, (_, arguments) => Value.String(arguments[0].AsString.TrimEnd())),

    // A position in characters (code points), as length, chars and slice
    // count, not in .NET's UTF-16 units.
    Native("index_of", 2, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      var index = text.IndexOf(arguments[1].AsString, StringComparison.Ordinal);
      return index < 0 ? Value.None : Value.Int(CodePoints(text.AsSpan(0, index)));
    }),

    Native("count", 2, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      var part = arguments[1].AsString;
      if (part.Length == 0)
      {
        throw new RuntimeError("the text to count can't be empty");
      }

      var count = 0;
      var at = text.IndexOf(part, StringComparison.Ordinal);
      while (at >= 0)
      {
        count++;
        at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal);
      }

      return Value.Int(count);
    }),

    Native("ints", 1, (_, arguments) => Value.List([.. Ints(arguments[0].AsString)])),

    Native("is_digit", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      return Value.Bool(text.Length > 0 && !text.AsSpan().ContainsAnyExceptInRange('0', '9'));
    }),

    Native("is_letter", 1, (_, arguments) => Value.Bool(Every(arguments[0].AsString, static rune => Rune.IsLetter(rune)))),

    Native("is_space", 1, (_, arguments) => Value.Bool(Every(arguments[0].AsString, static rune => Rune.IsWhiteSpace(rune)))),

    Native("code", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      var runes = text.EnumerateRunes();
      if (!runes.MoveNext() || runes.Current.Utf16SequenceLength != text.Length)
      {
        throw new RuntimeError($"expected one character, found {Value.QuotedIfString(arguments[0])}");
      }

      return Value.Int(runes.Current.Value);
    }),

    Native("from_code", 1, (_, arguments) =>
    {
      var code = arguments[0].AsInt;
      return code is >= 0 and <= 0x10FFFF && Rune.IsValid((int)code)
        ? Character(new Rune((int)code))
        : throw new RuntimeError($"{code} is not a character's code");
    }),
  ];

  // The same count as EnumerateRunes (a lone surrogate counts as one): the
  // UTF-16 length less one for each surrogate pair. Text without surrogates,
  // the usual case, is answered by one vectorized search.
  internal static int CodePoints(ReadOnlySpan<char> text)
  {
    var first = text.IndexOfAnyInRange('\uD800', '\uDFFF');
    if (first < 0)
    {
      return text.Length;
    }

    var count = text.Length;
    for (var i = first; i + 1 < text.Length; i++)
    {
      if (char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1]))
      {
        count--;
        i++;
      }
    }

    return count;
  }

  // One shared string per ASCII character, so splitting text into its
  // characters makes a new string only for the others.
  private static readonly Value[] AsciiCharacters =
    [.. Enumerable.Range(0, 128).Select(code => Value.String(((char)code).ToString()))];

  private static Value Character(Rune rune) =>
    rune.Value < AsciiCharacters.Length ? AsciiCharacters[rune.Value] : Value.String(rune.ToString());

  private static bool Every(string text, Func<Rune, bool> test)
  {
    if (text.Length == 0)
    {
      return false;
    }

    foreach (var rune in text.EnumerateRunes())
    {
      if (!test(rune))
      {
        return false;
      }
    }

    return true;
  }

  // Every whole number written in the text, in order: runs of the digits 0
  // to 9, negative when a "-" comes right before them.
  private static IEnumerable<Value> Ints(string text)
  {
    var i = 0;
    while (i < text.Length)
    {
      if (!char.IsAsciiDigit(text[i]))
      {
        i++;
        continue;
      }

      var start = i > 0 && text[i - 1] == '-' ? i - 1 : i;
      while (i < text.Length && char.IsAsciiDigit(text[i]))
      {
        i++;
      }

      var number = text[start..i];
      yield return long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
        ? Value.Int(value)
        : throw new RuntimeError($"{number} is too large for an int");
    }
  }

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}

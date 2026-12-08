using System.Diagnostics;
using System.Globalization;

namespace Fors.Runtime.Natives;

internal static class Prelude
{
  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    new("print", 1, (context, arguments) =>
    {
      context.Output.Write(ValueText.Of(arguments[0]));
      context.Output.Write('\n');
      return Value.None;
    }),

    new("write", 1, (context, arguments) =>
    {
      context.Output.Write(ValueText.Of(arguments[0]));
      return Value.None;
    }),

    new("length", 1, (_, arguments) =>
    {
      var value = arguments[0];
      return value.Kind switch
      {
        ValueKind.List => Value.Int(value.AsList.Length),
        ValueKind.Range => Value.Int(Math.Max(0, checked(value.AsRange.End - value.AsRange.Start))),
        ValueKind.String => Value.Int(Strings.CodePoints(value.AsString)),
        ValueKind.Map => Value.Int(value.AsMap.Count),
        ValueKind.Set => Value.Int(value.AsSet.Count),
        ValueKind.Bytes => Value.Int(value.AsBytes.Length),
        _ => throw new RuntimeError($"expected string, list, map, range, set or bytes, found {value.Kind.Name()}")
      };
    }),

    new("string", 1, (_, arguments) => Value.String(ValueText.Of(arguments[0]))),

    // The type's name makes one, as string and int convert, and as a set
    // prints: Set([1, 2]).
    new("Set", 1, (_, arguments) => Sets.FromList(arguments[0])),

    // Text's UTF-8, or a list of ints each from 0 to 255; bytes print as
    // `bytes([104, 105])`.
    new("bytes", 1, (_, arguments) =>
    {
      var value = arguments[0];
      if (value.IsString)
      {
        return Value.Bytes(System.Text.Encoding.UTF8.GetBytes(value.AsString));
      }

      var items = value.AsList;
      var data = new byte[items.Length];
      for (var i = 0; i < items.Length; i++)
      {
        var number = items[i].AsInt;
        data[i] = number is >= 0 and <= 255
          ? (byte)number
          : throw new RuntimeError($"{number} is not a byte (bytes are from 0 to 255)");
      }

      return Value.Bytes(data);
    }),

    new("int", 1, (_, arguments) =>
    {
      var value = arguments[0];
      if (value.Kind is not ValueKind.Int and not ValueKind.String and not ValueKind.Float)
      {
        throw new RuntimeError($"expected string, int or float, found {value.Kind.Name()}");
      }

      if (value.Kind is ValueKind.Int)
      {
        return value;
      }

      // Toward zero, as int division does; only a number an int can hold.
      if (value.Kind is ValueKind.Float)
      {
        var number = Math.Truncate(value.AsFloat);
        return number is >= -9223372036854775808.0 and < 9223372036854775808.0
          ? Value.Int((long)number)
          : throw new RuntimeError($"can't convert {value} to int");
      }

      return long.TryParse(value.AsString, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var num)
        ? Value.Int(num)
        : throw new RuntimeError($"can't convert \"{value.AsString}\" to int");
    }),

    // `int` without the error: Ok(number), or Err saying why not.
    new("parse_int", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
        ? Results.Ok(Value.Int(number))
        : Results.Err(Value.String($"can't convert \"{text}\" to int"));
    }),

    new("float", 1, (_, arguments) =>
    {
      var value = arguments[0];
      return value.Kind switch
      {
        ValueKind.Float => value,
        ValueKind.Int => Value.Float(value.AsInt),
        ValueKind.String => Floats.TryParse(value.AsString, out var number)
          ? Value.Float(number)
          : throw new RuntimeError($"can't convert \"{value.AsString}\" to float"),
        _ => throw new RuntimeError($"expected string, int or float, found {value.Kind.Name()}"),
      };
    }),

    // `float` without the error: Ok(number), or Err saying why not.
    new("parse_float", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      return Floats.TryParse(text, out var number)
        ? Results.Ok(Value.Float(number))
        : Results.Err(Value.String($"can't convert \"{text}\" to float"));
    }),

    new("get", 2, (_, arguments) =>
    {
      var value = arguments[0];
      if (value.Kind is ValueKind.String)
      {
        throw new RuntimeError(
          $"expected list, map, range or bytes, found {value.Kind.Name()} (use '{Modules.Strings}.chars' first)");
      }

      if (value.Kind is not ValueKind.List and not ValueKind.Range and not ValueKind.Map and not ValueKind.Bytes)
      {
        throw new RuntimeError($"expected list, map, range or bytes, found {value.Kind.Name()}");
      }

      var indexer = arguments[1];
      switch (value.Kind)
      {
        case ValueKind.Bytes:
        {
          var index = indexer.AsInt;
          var bytes = value.AsBytes;
          return index < 0 || index >= bytes.Length ? Value.None : Value.Int(bytes[(int)index]);
        }
        case ValueKind.List:
        {
          // An index outside the list is none, not an error: get gives an
          // optional, so the program decides what a missing item means.
          var index = indexer.AsInt;
          var list = value.AsList;
          return index < 0 || index >= list.Length ? Value.None : list[(int)index];
        }
        case ValueKind.Range:
        {
          var index = indexer.AsInt;
          var range = value.AsRange;
          var rangeLength = Math.Max(0, checked(range.End - range.Start));
          return index < 0 || index >= rangeLength ? Value.None : Value.Int(checked(range.Start + index));
        }
        case ValueKind.Map:
        {
          // A value that can't be a key (a function) is never in a map.
          if (!MapKeyComparer.CanBeKey(indexer))
          {
            return Value.None;
          }

          return value.AsMap.TryGetValue(indexer, out var found) ? found : Value.None;
        }
        default:
          throw new UnreachableException($"expected list, map or range, found {value.Kind.Name()}");
      }
    }),

    new("get_or", 3, (_, arguments) =>
    {
      var collection = arguments[0];
      var indexer = arguments[1];
      var fallback = arguments[2];

      if (collection.Kind is ValueKind.String)
      {
        throw new RuntimeError(
          $"expected list, map or range, found {collection.Kind.Name()} (use '{Modules.Strings}.chars' first)");
      }

      if (collection.Kind is not ValueKind.List and not ValueKind.Range and not ValueKind.Map)
      {
        throw new RuntimeError($"expected list, map or range, found {collection.Kind.Name()}");
      }

      switch (collection.Kind)
      {
        case ValueKind.List:
        {
          var index = indexer.AsInt;
          var list = collection.AsList;
          if (index < 0 || index >= list.Length)
          {
            return fallback;
          }

          return list[(int)index];
        }
        case ValueKind.Range:
        {
          var index = indexer.AsInt;
          var range = collection.AsRange;
          var rangeLength = Math.Max(0, checked(range.End - range.Start));
          if (index < 0 || index >= rangeLength)
          {
            return fallback;
          }

          return Value.Int(checked(range.Start + index));
        }
        case ValueKind.Map:
        {
          if (!MapKeyComparer.CanBeKey(indexer))
          {
            return fallback;
          }

          return collection.AsMap.TryGetValue(indexer, out var found) ? found : fallback;
        }
        default:
          throw new UnreachableException($"expected list, map or range, found {collection.Kind.Name()}");
      }
    }),

    new("last", 1, (_, arguments) =>
    {
      var collection = arguments[0];
      switch (collection.Kind)
      {
        case ValueKind.List:
        {
          var list = collection.AsList;
          return list.Length == 0 ? Value.None : list[^1];
        }
        case ValueKind.Range:
        {
          var range = collection.AsRange;
          return range.End <= range.Start ? Value.None : Value.Int(range.End - 1);
        }
        case ValueKind.String:
          throw new RuntimeError(
            $"expected list or range, found {collection.Kind.Name()} (use '{Modules.Strings}.chars' first)");
        default:
          throw new RuntimeError($"expected list or range, found {collection.Kind.Name()}");
      }
    }),

    // Positions past the end are left out and an empty or backwards range
    // gives nothing, as in Gleam, Elixir and Python; a negative start is more
    // often a bug (an `i - 1` at 0) than a request, so it is an error.
    new("slice", 2, (_, arguments) =>
    {
      var collection = arguments[0];
      if (collection.Kind is not ValueKind.String and not ValueKind.List and not ValueKind.Bytes)
      {
        throw new RuntimeError($"expected string, list or bytes, found {collection.Kind.Name()}");
      }

      var range = arguments[1].AsRange;
      if (range.Start < 0)
      {
        throw new RuntimeError($"a slice can't start at {range.Start} (positions count from 0)");
      }

      if (collection.IsBytes)
      {
        var end = Math.Min(range.End, collection.AsBytes.Length);
        return range.Start >= end ? Value.Bytes([]) : Value.BytesSlice(collection, (int)range.Start, (int)end);
      }

      if (collection.IsList)
      {
        // compared as longs: an end far below 0 cut to 32 bits could wrap
        var end = Math.Min(range.End, collection.AsList.Length);
        return range.Start >= end ? Value.List([]) : Value.Slice(collection, (int)range.Start, (int)end);
      }

      // Code points, the unit of chars and length.
      var text = new System.Text.StringBuilder();
      var position = 0;
      foreach (var rune in collection.AsString.EnumerateRunes())
      {
        if (position >= range.End)
        {
          break;
        }

        if (position >= range.Start)
        {
          text.Append(rune.ToString());
        }

        position++;
      }

      return Value.String(text.ToString());
    }),

    new("has", 2, (_, arguments) =>
    {
      var collection = arguments[0];
      var item = arguments[1];

      switch (collection.Kind)
      {
        case ValueKind.Map:
        {
          if (!MapKeyComparer.CanBeKey(item))
          {
            return Value.Bool(false);
          }

          return Value.Bool(collection.AsMap.ContainsKey(item));
        }
        // What can't be a key is never in a set.
        case ValueKind.Set:
          return Value.Bool(MapKeyComparer.CanBeKey(item) && collection.AsSet.Contains(item));
        case ValueKind.List:
        {
          var list = collection.AsList;
          return Value.Bool(list.Contains(item));
        }
        case ValueKind.Range:
        {
          var range = collection.AsRange;
          if (!item.IsInt)
          {
            return Value.Bool(false);
          }

          var index = item.AsInt;
          return Value.Bool(range.Start <= index && index < range.End);
        }
        default:
          throw new RuntimeError($"expected list, map, range or set, found {collection.Kind.Name()}");
      }
    }),

    new("set", 3, (_, arguments) =>
    {
      var collection = arguments[0];
      var indexer = arguments[1];
      var value = arguments[2];

      if (collection.IsMap)
      {
        MapKeyComparer.EnsureKey(indexer);
        return Value.Map(collection.AsMap.SetItem(indexer, value));
      }

      if (collection.Kind is not ValueKind.List)
      {
        throw new RuntimeError($"expected list or map, found {collection.Kind.Name()}");
      }

      var list = collection.AsList;
      var index = indexer.AsInt;
      if (index < 0 || index >= list.Length)
      {
        var itemsStr = list.Length == 1 ? "item" : "items";
        throw new RuntimeError($"index {index} is out of range for a list of {list.Length} {itemsStr}");
      }

      var newList = new Value[list.Length];
      list.CopyTo(newList);
      newList[index] = value;
      return Value.List(newList);
    }),

    new("push", 2, (_, arguments) =>
    {
      // A set gets the item once; one already there leaves it as it was.
      if (arguments[0].IsSet)
      {
        MapKeyComparer.EnsureKey(arguments[1]);
        return Value.Set(arguments[0].AsSet.Add(arguments[1]));
      }

      // in place when nothing has been added to the list since it was made
      return arguments[0].IsList
        ? Value.Append(arguments[0], [arguments[1]])
        : throw new RuntimeError($"expected list or set, found {arguments[0].Kind.Name()}");
    }),

    new("remove", 2, (_, arguments) =>
    {
      var key = arguments[1];
      if (arguments[0].IsSet)
      {
        return MapKeyComparer.CanBeKey(key) ? Value.Set(arguments[0].AsSet.Remove(key)) : arguments[0];
      }

      var map = arguments[0].IsMap
        ? arguments[0].AsMap
        : throw new RuntimeError($"expected map or set, found {arguments[0].Kind.Name()}");
      if (!MapKeyComparer.CanBeKey(key))
      {
        return arguments[0];
      }

      return Value.Map(map.Remove(key));
    }),

    new("dbg", 1, (context, arguments) =>
    {
      var value = arguments[0];
      context.Debug.Write($"{context.Call.End.Line}:{context.Call.End.Column}: {Value.QuotedIfString(value)}\n");
      return value;
    }),

    // The value, or a runtime error with the program's own message when it
    // is none: for a value the program knows is there. A Result gives its
    // Ok's value, or stops with the message and the Err's error after it.
    new("expect", 2, (_, arguments) =>
    {
      if (arguments[0].IsVariant && arguments[0].AsVariant is { Shape: { EnumName: "Result" } shape } variant)
      {
        return shape.Name == Results.ErrShape.Name
          ? throw new RuntimeError($"{arguments[1].AsString}: {ValueText.Of(variant.Values[0])}")
          : variant.Values[0];
      }

      return arguments[0].IsNone ? throw new RuntimeError(arguments[1].AsString) : arguments[0];
    }),

    new("assert", 1, (_, arguments) =>
      arguments[0].AsBool ? Value.None : throw new AssertionFailure("assert failed")),

    new("assert_eq", 2, (_, arguments) => arguments[0] == arguments[1]
      ? Value.None
      : throw new AssertionFailure("assert_eq failed", Value.QuotedIfString(arguments[1]),
        Value.QuotedIfString(arguments[0]))),

    new("todo", 1, (_, arguments) =>
      throw new RuntimeError($"not implemented yet: {arguments[0].AsString}")),

    new("exit", 1, (_, arguments) => throw new ProgramExit(arguments[0].AsInt is >= int.MinValue and <= int.MaxValue and var code
      ? (int)code
      : throw new RuntimeError($"an exit code must fit in 32 bits, found {arguments[0].AsInt}"))),

    // The order `<` uses, as -1, 0 or 1, for writing orders by hand.
    new("compare", 2, (_, arguments) => Value.Int(Math.Sign(Lists.Compare(arguments[0], arguments[1])))),
  ];
}

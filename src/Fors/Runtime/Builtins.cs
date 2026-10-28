using System.Diagnostics;
using System.Globalization;

namespace Fors.Runtime;

internal static class Builtins
{
  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    new("print", 1, (output, arguments) =>
    {
      output.Write(arguments[0].ToString());
      output.Write('\n');
      return Value.None;
    }),

    new("write", 1, (output, arguments) =>
    {
      output.Write(arguments[0].ToString());
      return Value.None;
    }),

    new("length", 1, (_, arguments) =>
    {
      var value = arguments[0];
      return value.Kind switch
      {
        ValueKind.List => Value.Int(value.AsList.Length),
        ValueKind.Range => Value.Int(Math.Max(0, checked(value.AsRange.End - value.AsRange.Start))),
        ValueKind.String => Value.Int(value.AsString.EnumerateRunes().Count()),
        ValueKind.Map => Value.Int(value.AsMap.Count),
        _ => throw new RuntimeError($"expected string, list, map or range, found {value.Kind.Name()}")
      };
    }),

    new("string", 1, (_, arguments) => Value.String(arguments[0].ToString())),

    new("int", 1, (_, arguments) =>
    {
      var value = arguments[0];
      if (value.Kind is not ValueKind.Int and not ValueKind.String)
      {
        throw new RuntimeError($"expected string or int, found {value.Kind.Name()}");
      }

      if (value.Kind is ValueKind.Int)
      {
        return value;
      }

      return int.TryParse(value.AsString, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var num)
        ? Value.Int(num)
        : throw new RuntimeError($"can't convert \"{value.AsString}\" to int");
    }),

    new("chars", 1, (_, arguments) =>
    {
      var value = arguments[0].AsString;
      return Value.List([.. value.EnumerateRunes().Select(x => Value.String(x.ToString()))]);
    }),

    new("get", 2, (_, arguments) =>
    {
      var value = arguments[0];
      if (value.Kind is ValueKind.String)
      {
        throw new RuntimeError($"expected list, map or range, found {value.Kind.Name()} (use 'chars' first)");
      }

      if (value.Kind is not ValueKind.List and not ValueKind.Range and not ValueKind.Map)
      {
        throw new RuntimeError($"expected list, map or range, found {value.Kind.Name()}");
      }

      var indexer = arguments[1];
      switch (value.Kind)
      {
        case ValueKind.List:
        {
          var index = indexer.AsInt;
          var list = value.AsList;
          if (index < 0 || index >= list.Length)
          {
            var itemsStr = list.Length == 1 ? "item" : "items";
            throw new RuntimeError($"index {index} is out of range for a list of {list.Length} {itemsStr}");
          }

          return list[index];
        }
        case ValueKind.Range:
        {
          var index = indexer.AsInt;
          var range = value.AsRange;
          var rangeLength = Math.Max(0, checked(range.End - range.Start));
          if (index < 0 || index >= rangeLength)
          {
            var itemsStr = rangeLength == 1 ? "item" : "items";
            throw new RuntimeError($"index {index} is out of range for a range of {rangeLength} {itemsStr}");
          }

          return Value.Int(checked(range.Start + index));
        }
        case ValueKind.Map:
        {
          MapKeyComparer.EnsureKey(indexer);

          var map = value.AsMap;
          if (!map.TryGetValue(indexer, out var found))
          {
            throw new RuntimeError($"key {Value.QuotedIfString(indexer)} not found");
          }

          return found;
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
        throw new RuntimeError($"expected list, map or range, found {collection.Kind.Name()} (use 'chars' first)");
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

          return list[index];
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

          var map = collection.AsMap;
          return map.GetValueOrDefault(indexer, fallback);
        }
        default:
          throw new UnreachableException($"expected list, map or range, found {collection.Kind.Name()}");
      }
    }),

    new("read_file", 1, (_, arguments) =>
    {
      var filepath = arguments[0].AsString;
      return Value.String(ReadFile(filepath));
    }),

    new("lines", 1, (_, arguments) =>
    {
      using var reader = new StringReader(arguments[0].AsString);
      var list = new List<Value>();
      while (reader.ReadLine() is { } line)
      {
        list.Add(Value.String(line));
      }

      return Value.List([.. list]);
    }),

    new("split", 2, (_, arguments) =>
    {
      var source = arguments[0].AsString;
      var separator = arguments[1].AsString;
      if (separator.Length == 0)
      {
        throw new RuntimeError("the separator can't be empty (use 'chars' to split into characters)");
      }

      return Value.List([.. source.Split(separator).Select(Value.String)]);
    }),

    new("trim", 1, (_, arguments) => Value.String(arguments[0].AsString.Trim())),

    new("words", 1, (_, arguments) =>
    {
      var words = arguments[0].AsString.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
      return Value.List([.. words.Select(Value.String)]);
    }),

    new("push", 2, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var value = arguments[1];
      return Value.List([.. list, value]);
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
          throw new RuntimeError($"expected list, map or range, found {collection.Kind.Name()}");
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

    new("remove", 2, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      var key = arguments[1];
      if (!MapKeyComparer.CanBeKey(key))
      {
        return arguments[0];
      }

      return Value.Map(map.Remove(key));
    }),

    new("keys", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      return Value.List([.. map.Keys]);
    }),

    new("values", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      return Value.List([.. map.Values]);
    }),

    new("entries", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      var pairs = map.Select(entry => Value.List([entry.Key, entry.Value]));
      return Value.List([.. pairs]);
    }),
  ];

  private static string ReadFile(string filepath)
  {
    if (Directory.Exists(filepath))
    {
      throw new RuntimeError($"\"{filepath}\" is a directory, not a file");
    }

    try
    {
      return File.ReadAllText(filepath);
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      throw new RuntimeError($"\"{filepath}\" not found");
    }
    catch (UnauthorizedAccessException)
    {
      throw new RuntimeError($"can't read \"{filepath}\": permission denied");
    }
    catch (IOException ex)
    {
      throw new RuntimeError($"can't read \"{filepath}\": {ex.Message}");
    }
    catch (ArgumentException)
    {
      throw new RuntimeError($"can't read \"{filepath}\": invalid path");
    }
  }
}

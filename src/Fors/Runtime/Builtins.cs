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
        _ => throw new RuntimeError($"expected string, list or range, found {value.Kind.Name()}")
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
        throw new RuntimeError($"expected list or range, found {value.Kind.Name()} (use 'chars' first)");
      }

      if (value.Kind is not ValueKind.List and not ValueKind.Range)
      {
        throw new RuntimeError($"expected list or range, found {value.Kind.Name()}");
      }

      var index = arguments[1].AsInt;
      switch (value.Kind)
      {
        case ValueKind.List:
        {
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
          var range = value.AsRange;
          var rangeLength = Math.Max(0, checked(range.End - range.Start));
          if (index < 0 || index >= rangeLength)
          {
            var itemsStr = rangeLength == 1 ? "item" : "items";
            throw new RuntimeError($"index {index} is out of range for a range of {rangeLength} {itemsStr}");
          }

          return Value.Int(checked(range.Start + index));
        }
        default:
          throw new UnreachableException($"expected list or range, found {value.Kind.Name()}");
      }
    }),

    new("read_file", 1, (_, arguments) =>
    {
      var filepath = arguments[0].AsString;
      return Value.String(ReadFile(filepath));
    })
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

using System.Globalization;

namespace Seblang.Runtime;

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
    })
  ];
}

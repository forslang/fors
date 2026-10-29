namespace Fors.Runtime.Natives;

internal static class Strings
{
  private const string Module = Modules.Strings;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("chars", 1, (_, arguments) =>
    {
      var value = arguments[0].AsString;
      return Value.List([.. value.EnumerateRunes().Select(x => Value.String(x.ToString()))]);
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

    Native("trim", 1, (_, arguments) => Value.String(arguments[0].AsString.Trim())),

    Native("words", 1, (_, arguments) =>
    {
      var words = arguments[0].AsString.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
      return Value.List([.. words.Select(Value.String)]);
    }),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}

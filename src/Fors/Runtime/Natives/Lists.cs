namespace Fors.Runtime.Natives;

internal static class Lists
{
  private const string Module = Modules.Lists;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("sort", 1, (output, arguments) =>
    {
      var list = arguments[0].AsList;
      if (list.Length <= 1)
      {
        return arguments[0];
      }

      foreach (var value in list.Skip(1))
      {
        _ = Compare(list[0], value);
      }

      var sorted = list.ToArray();
      sorted.Sort(Compare);

      return Value.List(sorted);
    }),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }

  private static int Compare(Value a, Value b)
  {
    return (a.Kind, b.Kind) switch
    {
      (ValueKind.Int, ValueKind.Int) => a.AsInt.CompareTo(b.AsInt),
      (ValueKind.String, ValueKind.String) => string.CompareOrdinal(a.AsString, b.AsString),
      _ when a.Kind == b.Kind => throw new RuntimeError($"can't order {a.Kind.Name()} values"),
      _ => throw new RuntimeError($"can't compare {a.Kind.Name()} with {b.Kind.Name()}")
    };
  }
}

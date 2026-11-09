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

    Native("min", 1, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      if (list.Length == 0)
      {
        throw new RuntimeError("min of an empty list");
      }

      var best = list[0];
      foreach (var value in list.Skip(1))
      {
        if (Compare(best, value) > 0)
        {
          best = value;
        }
      }

      return best;
    }),

    Native("max", 1, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      if (list.Length == 0)
      {
        throw new RuntimeError("max of an empty list");
      }

      var best = list[0];
      foreach (var value in list.Skip(1))
      {
        if (Compare(best, value) < 0)
        {
          best = value;
        }
      }

      return best;
    }),

    Native("sum", 1, (_, arguments) =>
    {
      var collection = arguments[0];
      switch (collection.Kind)
      {
        case ValueKind.List:
        {
          var list = collection.AsList;
          return Value.Int(list.Select(x => x.AsInt).Sum());
        }
        case ValueKind.Range:
        {
          var range = collection.AsRange;
          if (range.End <= range.Start)
          {
            return Value.Int(0);
          }

          var count = (long)range.End - range.Start;
          long start = range.Start;
          long end = range.End - 1;
          var sum = count * (start + end) / 2;
          return Value.Int(checked((int)sum));
        }
        default:
          throw new RuntimeError($"expected list or range, found {collection.Kind.Name()}");
      }
    }),

    Native("reverse", 1, (_, arguments) =>
    {
      var reversed = arguments[0].AsList.ToArray();
      Array.Reverse(reversed);
      return Value.List(reversed);
    })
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

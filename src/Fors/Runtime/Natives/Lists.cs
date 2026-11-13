using System.Collections.Immutable;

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

      foreach (var value in list[1..])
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
        return Value.None;
      }

      var best = list[0];
      foreach (var value in list[1..])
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
        return Value.None;
      }

      var best = list[0];
      foreach (var value in list[1..])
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
          var sum = 0L;
          foreach (var item in collection.AsList)
          {
            sum = checked(sum + item.AsInt);
          }

          return Value.Int(sum);
        }
        case ValueKind.Range:
        {
          var range = collection.AsRange;
          if (range.End <= range.Start)
          {
            return Value.Int(0);
          }

          // In 128 bits, so only a sum that doesn't fit an int is an overflow.
          var count = (Int128)range.End - range.Start;
          var sum = count * ((Int128)range.Start + range.End - 1) / 2;
          return Value.Int(checked((long)sum));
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

  // sort's order: ints by size, strings by character codes, and tuples
  // item by item, the first difference deciding. Anything else is an error,
  // as is a pair of values of different kinds. A tuple's items are all
  // compared, also after the first difference, so comparing every item with
  // the first before sorting finds any that can't be ordered (Array.Sort
  // would wrap an exception thrown while sorting).
  internal static int Compare(Value a, Value b)
  {
    return (a.Kind, b.Kind) switch
    {
      (ValueKind.Int, ValueKind.Int) => a.AsInt.CompareTo(b.AsInt),
      (ValueKind.String, ValueKind.String) => string.CompareOrdinal(a.AsString, b.AsString),
      (ValueKind.Tuple, ValueKind.Tuple) => CompareTuples(a.AsTuple, b.AsTuple),
      _ when a.Kind == b.Kind => throw new RuntimeError($"can't order {a.Kind.Name()} values"),
      _ => throw new RuntimeError($"can't compare {a.Kind.Name()} with {b.Kind.Name()}")
    };
  }

  private static int CompareTuples(ImmutableArray<Value> a, ImmutableArray<Value> b)
  {
    if (a.Length != b.Length)
    {
      throw new RuntimeError($"can't compare a tuple of {a.Length} items with one of {b.Length}");
    }

    var result = 0;
    for (var i = 0; i < a.Length; i++)
    {
      var item = Compare(a[i], b[i]);
      if (result == 0)
      {
        result = item;
      }
    }

    return result;
  }
}

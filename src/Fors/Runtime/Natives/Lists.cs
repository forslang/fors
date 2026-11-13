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
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }

  // The order of everything Ordered, for `<` and its kind, sort, min and
  // max: ints and floats by size, strings by character codes, false before
  // true, and tuples, lists, structs and enum values item by item, the
  // first difference deciding (a shorter list first; an enum's earlier case
  // first). Anything else is an error, as is a pair of values of different
  // kinds. Items are all compared, also after the first difference, so
  // comparing every item with the first before sorting finds any that can't
  // be ordered (Array.Sort would wrap an exception thrown while sorting).
  internal static int Compare(Value a, Value b)
  {
    return (a.Kind, b.Kind) switch
    {
      (ValueKind.Int, ValueKind.Int) => a.AsInt.CompareTo(b.AsInt),
      (ValueKind.Float, ValueKind.Float) => Floats.Compare(a.AsFloat, b.AsFloat),
      (ValueKind.String, ValueKind.String) => string.CompareOrdinal(a.AsString, b.AsString),
      (ValueKind.Bool, ValueKind.Bool) => a.AsBool.CompareTo(b.AsBool),
      (ValueKind.Tuple, ValueKind.Tuple) when a.AsTuple.Length != b.AsTuple.Length =>
        throw new RuntimeError($"can't compare a tuple of {a.AsTuple.Length} items with one of {b.AsTuple.Length}"),
      (ValueKind.Tuple, ValueKind.Tuple) => CompareItems(a.AsTuple.AsSpan(), b.AsTuple.AsSpan()),
      (ValueKind.List, ValueKind.List) => CompareItems(a.AsList, b.AsList),
      (ValueKind.Struct, ValueKind.Struct) when a.AsStruct.Shape.Name == b.AsStruct.Shape.Name =>
        CompareItems(a.AsStruct.CopyFields(), b.AsStruct.CopyFields()),
      (ValueKind.Variant, ValueKind.Variant) when a.AsVariant.Shape.EnumName == b.AsVariant.Shape.EnumName =>
        CompareVariants(a.AsVariant, b.AsVariant),
      (ValueKind.Struct, ValueKind.Struct) =>
        throw new RuntimeError($"can't compare {a.AsStruct.Shape.Name} with {b.AsStruct.Shape.Name}"),
      (ValueKind.Variant, ValueKind.Variant) =>
        throw new RuntimeError($"can't compare {a.AsVariant.Shape.EnumName} with {b.AsVariant.Shape.EnumName}"),
      _ when a.Kind == b.Kind => throw new RuntimeError($"can't order {a.Kind.Name()} values"),
      _ => throw new RuntimeError($"can't compare {a.Kind.Name()} with {b.Kind.Name()}")
    };
  }

  // Item by item, then a shorter one first.
  private static int CompareItems(ReadOnlySpan<Value> a, ReadOnlySpan<Value> b)
  {
    var result = 0;
    var length = Math.Min(a.Length, b.Length);
    for (var i = 0; i < length; i++)
    {
      var item = Compare(a[i], b[i]);
      if (result == 0)
      {
        result = item;
      }
    }

    return result != 0 ? result : a.Length.CompareTo(b.Length);
  }

  // By the cases' order, then a case's values.
  private static int CompareVariants(VariantObject a, VariantObject b) =>
    a.Shape.Index != b.Shape.Index
      ? a.Shape.Index.CompareTo(b.Shape.Index)
      : CompareItems([.. a.Values], [.. b.Values]);
}

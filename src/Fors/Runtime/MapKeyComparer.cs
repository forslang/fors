using System.Diagnostics;

namespace Fors.Runtime;

internal sealed class MapKeyComparer : IComparer<Value>
{
  public static readonly MapKeyComparer Instance = new();

  private MapKeyComparer()
  {
  }

  public int Compare(Value x, Value y)
  {
    // the keys most maps and sets hold, before the general order
    if (x.IsInt)
    {
      if (y.IsInt)
      {
        return x.UncheckedInt.CompareTo(y.UncheckedInt);
      }
    }
    else if (x.IsString && y.IsString)
    {
      return TextOrder.Compare(x.AsString, y.AsString);
    }

    // A value holding others is compared part by part, in order, with a list
    // of what is still to compare rather than by recursion, so its depth
    // costs memory, not stack: each pair of values, and after a pair's
    // parts, how their counts compare (a shorter one first).
    Stack<Step>? pending = null;
    var step = new Step(x, y);
    while (true)
    {
      var result = step.Tail is { } tail ? tail : CompareShallow(step.X, step.Y, ref pending);
      if (result != 0)
      {
        return result;
      }

      if (pending is null || !pending.TryPop(out step))
      {
        return 0;
      }
    }
  }

  // A pair of values to compare, or (Tail) a comparison already worked out
  // that decides only if everything before it was equal.
  private readonly record struct Step(Value X, Value Y, int? Tail = null);

  // The pair in itself (kind, plain value, name, case), the pairs of what it
  // holds put on pending in order, then their counts, and 0 when only those
  // can decide.
  private static int CompareShallow(Value x, Value y, ref Stack<Step>? pending)
  {
    var kind = x.Kind;
    var yKind = y.Kind;
    if (kind != yKind)
    {
      return Rank(kind).CompareTo(Rank(yKind));
    }

    switch (kind)
    {
      case ValueKind.Int:
        return x.AsInt.CompareTo(y.AsInt);
      case ValueKind.Float:
        return Floats.Compare(x.AsFloat, y.AsFloat);
      case ValueKind.String:
        return TextOrder.Compare(x.AsString, y.AsString);
      case ValueKind.Bytes:
        return x.AsBytes.SequenceCompareTo(y.AsBytes);
      case ValueKind.Bool:
        return x.AsBool.CompareTo(y.AsBool);
      case ValueKind.None:
        return 0;
      case ValueKind.Range:
      {
        var xRange = x.AsRange;
        var yRange = y.AsRange;
        var startCompare = xRange.Start.CompareTo(yRange.Start);
        return startCompare == 0 ? xRange.End.CompareTo(yRange.End) : startCompare;
      }
      case ValueKind.List:
        return CompareItems(x.AsList, y.AsList, ref pending);
      case ValueKind.Tuple:
        return CompareItems(x.AsTuple.AsSpan(), y.AsTuple.AsSpan(), ref pending);
      case ValueKind.Set:
        return CompareItems([.. x.AsSet], [.. y.AsSet], ref pending);
      case ValueKind.Map:
      {
        // entry by entry, the key then the value
        Value[] xs = [.. x.AsMap.SelectMany(e => new[] { e.Key, e.Value })];
        Value[] ys = [.. y.AsMap.SelectMany(e => new[] { e.Key, e.Value })];
        return CompareItems(xs, ys, ref pending);
      }
      case ValueKind.Struct:
      {
        var xStruct = x.AsStruct;
        var yStruct = y.AsStruct;
        var nameCompare = string.CompareOrdinal(xStruct.Shape.Name, yStruct.Shape.Name);
        if (nameCompare != 0)
        {
          return nameCompare;
        }

        // An order written by hand first, the fields then telling apart
        // values it finds as large, so they stay different keys.
        return HandOrders.Compare(x, y) is { } hand and not 0
          ? hand
          : CompareItems([.. xStruct.Fields], [.. yStruct.Fields], ref pending);
      }
      case ValueKind.Variant:
      {
        // In declaration order, as the cases are written.
        var xVariant = x.AsVariant;
        var yVariant = y.AsVariant;
        var shapeCompare = string.CompareOrdinal(xVariant.Shape.EnumName, yVariant.Shape.EnumName);
        if (shapeCompare == 0 && HandOrders.Compare(x, y) is { } hand and not 0)
        {
          return hand;
        }

        if (shapeCompare == 0)
        {
          shapeCompare = xVariant.Shape.Index.CompareTo(yVariant.Shape.Index);
        }

        if (shapeCompare == 0)
        {
          shapeCompare = string.CompareOrdinal(xVariant.Shape.Name, yVariant.Shape.Name);
        }

        return shapeCompare != 0
          ? shapeCompare
          : CompareItems([.. xVariant.Values], [.. yVariant.Values], ref pending);
      }
      default:
        throw new UnreachableException($"unhandled value kind {kind}");
    }
  }

  // Item by item, then a shorter one first. Two ints or two texts (a grid
  // position) are compared at once; from the first item holding others, the
  // rest go on the list, with the counts after them.
  private static int CompareItems(ReadOnlySpan<Value> xs, ReadOnlySpan<Value> ys, ref Stack<Step>? pending)
  {
    var length = Math.Min(xs.Length, ys.Length);
    for (var i = 0; i < length; i++)
    {
      Value x = xs[i], y = ys[i];
      int item;
      if (x.IsInt && y.IsInt)
      {
        item = x.UncheckedInt.CompareTo(y.UncheckedInt);
      }
      else if (x.IsString && y.IsString)
      {
        item = TextOrder.Compare(x.AsString, y.AsString);
      }
      else if (IsPlain(x) && IsPlain(y))
      {
        item = CompareShallow(x, y, ref pending);
      }
      else
      {
        pending ??= new Stack<Step>();
        pending.Push(new Step(default, default, xs.Length.CompareTo(ys.Length)));
        for (var j = length - 1; j >= i; j--)
        {
          pending.Push(new Step(xs[j], ys[j]));
        }

        return 0;
      }

      if (item != 0)
      {
        return item;
      }
    }

    return xs.Length.CompareTo(ys.Length);
  }

  private static bool IsPlain(Value value) => value.Kind is ValueKind.Int or ValueKind.Float or ValueKind.String
    or ValueKind.Bool or ValueKind.None or ValueKind.Bytes;

  private static int Rank(ValueKind kind)
  {
    return kind switch
    {
      ValueKind.Int => 0,
      ValueKind.String => 1,
      ValueKind.Bool => 2,
      ValueKind.None => 3,
      ValueKind.Range => 4,
      ValueKind.List => 5,
      ValueKind.Map => 6,
      ValueKind.Struct => 7,
      ValueKind.Variant => 8,
      ValueKind.Tuple => 9,
      ValueKind.Float => 10,
      ValueKind.Set => 11,
      ValueKind.Bytes => 12,
      _ => throw new UnreachableException($"unhandled value kind {kind}")
    };
  }

  // Whether the value can be a key: everything but functions, at any depth,
  // walked with a list rather than by recursion.
  internal static bool CanBeKey(Value key)
  {
    var pending = new Stack<Value>();
    pending.Push(key);
    while (pending.TryPop(out var value))
    {
      switch (value.Kind)
      {
        case ValueKind.Int or ValueKind.Float or ValueKind.Bool or ValueKind.String or ValueKind.Range
          or ValueKind.None or ValueKind.Bytes:
          break;
        // Only what can be a key gets into a set.
        case ValueKind.Set:
          break;
        case ValueKind.List:
          foreach (var item in value.AsList)
          {
            pending.Push(item);
          }

          break;
        case ValueKind.Tuple:
          foreach (var item in value.AsTuple)
          {
            pending.Push(item);
          }

          break;
        case ValueKind.Map:
          foreach (var (entryKey, entryValue) in value.AsMap)
          {
            pending.Push(entryKey);
            pending.Push(entryValue);
          }

          break;
        case ValueKind.Struct:
          foreach (var field in value.AsStruct.Fields)
          {
            pending.Push(field);
          }

          break;
        case ValueKind.Variant:
          foreach (var item in value.AsVariant.Values)
          {
            pending.Push(item);
          }

          break;
        default:
          return false;
      }
    }

    return true;
  }

  internal static void EnsureKey(Value key)
  {
    if (!CanBeKey(key))
    {
      throw new RuntimeError($"can't use {key} as a map key");
    }
  }
}

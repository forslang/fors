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
    // the keys most maps and sets hold, before the general order; each
    // check is one comparison of references, while working out a kind
    // checks the reference's type, so each value's kind is worked out once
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

    var kind = x.Kind;
    var yKind = y.Kind;
    if (kind != yKind)
    {
      return Rank(kind).CompareTo(Rank(yKind));
    }

    x.EnsureStackFor();
    switch (kind)
    {
      case ValueKind.Int:
        return x.AsInt.CompareTo(y.AsInt);
      case ValueKind.Float:
        return Floats.Compare(x.AsFloat, y.AsFloat);
      case ValueKind.String:
        return TextOrder.Compare(x.AsString, y.AsString);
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
      {
        var xList = x.AsList;
        var yList = y.AsList;
        var minLength = Math.Min(xList.Length, yList.Length);
        for (var i = 0; i < minLength; i++)
        {
          var comparison = Compare(xList[i], yList[i]);
          if (comparison != 0)
          {
            return comparison;
          }
        }

        return xList.Length.CompareTo(yList.Length);
      }
      case ValueKind.Tuple:
      {
        // Item by item, a shorter one first; tuples of one type have one length.
        var xTuple = x.AsTuple;
        var yTuple = y.AsTuple;
        var length = Math.Min(xTuple.Length, yTuple.Length);
        for (var i = 0; i < length; i++)
        {
          var comparison = Compare(xTuple[i], yTuple[i]);
          if (comparison != 0)
          {
            return comparison;
          }
        }

        return xTuple.Length.CompareTo(yTuple.Length);
      }
      case ValueKind.Set:
      {
        // Item by item in their order, a smaller one first when one holds
        // the start of the other.
        var xSet = x.AsSet;
        var ySet = y.AsSet;
        foreach (var (xItem, yItem) in xSet.Zip(ySet))
        {
          var comparison = Compare(xItem, yItem);
          if (comparison != 0)
          {
            return comparison;
          }
        }

        return xSet.Count.CompareTo(ySet.Count);
      }
      case ValueKind.Map:
      {
        var xMap = x.AsMap;
        var yMap = y.AsMap;
        foreach (var (xEntry, yEntry) in xMap.Zip(yMap))
        {
          var keyCompare = Compare(xEntry.Key, yEntry.Key);
          if (keyCompare != 0)
          {
            return keyCompare;
          }

          var valueCompare = Compare(xEntry.Value, yEntry.Value);
          if (valueCompare != 0)
          {
            return valueCompare;
          }
        }

        return xMap.Count.CompareTo(yMap.Count);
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

        foreach (var (xField, yField) in xStruct.Fields.Zip(yStruct.Fields))
        {
          var fieldCompare = Compare(xField, yField);
          if (fieldCompare != 0)
          {
            return fieldCompare;
          }
        }

        return xStruct.Fields.Count.CompareTo(yStruct.Fields.Count);
      }
      case ValueKind.Variant:
      {
        // In declaration order, as the cases are written.
        var xVariant = x.AsVariant;
        var yVariant = y.AsVariant;
        var shapeCompare = string.CompareOrdinal(xVariant.Shape.EnumName, yVariant.Shape.EnumName);
        if (shapeCompare == 0)
        {
          shapeCompare = xVariant.Shape.Index.CompareTo(yVariant.Shape.Index);
        }

        if (shapeCompare == 0)
        {
          shapeCompare = string.CompareOrdinal(xVariant.Shape.Name, yVariant.Shape.Name);
        }

        if (shapeCompare != 0)
        {
          return shapeCompare;
        }

        foreach (var (xValue, yValue) in xVariant.Values.Zip(yVariant.Values))
        {
          var valueCompare = Compare(xValue, yValue);
          if (valueCompare != 0)
          {
            return valueCompare;
          }
        }

        return xVariant.Values.Count.CompareTo(yVariant.Values.Count);
      }
      default:
        throw new UnreachableException($"unhandled value kind {kind}");
    }
  }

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
      _ => throw new UnreachableException($"unhandled value kind {kind}")
    };
  }

  internal static bool CanBeKey(Value key)
  {
    key.EnsureStackFor();
    return key.Kind switch
    {
      ValueKind.Int => true,
      ValueKind.Float => true,
      ValueKind.Bool => true,
      ValueKind.String => true,
      ValueKind.List => key.AsList.ToArray().All(CanBeKey),
      ValueKind.Range => true,
      ValueKind.Map => key.AsMap.All(entry => CanBeKey(entry.Key) && CanBeKey(entry.Value)),
      ValueKind.None => true,
      ValueKind.Struct => key.AsStruct.Fields.All(CanBeKey),
      ValueKind.Variant => key.AsVariant.Values.All(CanBeKey),
      ValueKind.Tuple => key.AsTuple.All(CanBeKey),
      // Only what can be a key gets into a set.
      ValueKind.Set => true,
      _ => false,
    };
  }

  internal static void EnsureKey(Value key)
  {
    if (!CanBeKey(key))
    {
      throw new RuntimeError($"can't use {key} as a map key");
    }
  }
}

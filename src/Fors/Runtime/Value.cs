using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Fors.Runtime;

internal readonly struct Value : IEquatable<Value>
{
  private static readonly ImmutableSortedDictionary<Value, Value> EmptyDictionary =
    ImmutableSortedDictionary.Create<Value, Value>(MapKeyComparer.Instance);

  private readonly ValueKind _kind;

  private readonly long _number;

  private readonly object? _ref;

  private Value(ValueKind kind, long number, object? reference)
  {
    _kind = kind;
    _number = number;
    _ref = reference;
  }

  public static readonly Value None = new(ValueKind.None, 0, null);

  public ValueKind Kind => _kind;

  public bool IsInt => _kind is ValueKind.Int;

  public bool IsFloat => _kind is ValueKind.Float;

  public bool IsString => _kind is ValueKind.String;

  public bool IsBool => _kind is ValueKind.Bool;

  public bool IsNone => _kind is ValueKind.None;

  public bool IsList => _kind is ValueKind.List;

  public bool IsRange => _kind is ValueKind.Range;

  public bool IsMap => _kind is ValueKind.Map;

  public bool IsSet => _kind is ValueKind.Set;

  public bool IsFunction => _kind is ValueKind.Function;

  public bool IsNativeFunction => _kind is ValueKind.NativeFunction;

  public bool IsBuffer => _kind is ValueKind.Buffer;

  public bool IsStruct => _kind is ValueKind.Struct;

  public StructObject AsStruct =>
    IsStruct ? (StructObject)_ref! : throw new RuntimeError($"expected struct, found {_kind.Name()}");

  public bool IsVariant => _kind is ValueKind.Variant;

  public VariantObject AsVariant =>
    IsVariant ? (VariantObject)_ref! : throw new RuntimeError($"expected enum, found {_kind.Name()}");

  public EnumCaseShape AsEnumCase => _kind is ValueKind.EnumCase
    ? (EnumCaseShape)_ref!
    : throw new UnreachableException($"expected enum case, found {_kind.Name()}");

  public StructCreation AsStructCreation => _kind is ValueKind.StructCreation
    ? (StructCreation)_ref!
    : throw new UnreachableException($"expected struct creation, found {_kind.Name()}");

  public long AsInt => IsInt ? _number : throw new RuntimeError($"expected int, found {_kind.Name()}");

  public double AsFloat =>
    IsFloat ? BitConverter.Int64BitsToDouble(_number) : throw new RuntimeError($"expected float, found {_kind.Name()}");

  public string AsString => IsString ? (string)_ref! : throw new RuntimeError($"expected string, found {_kind.Name()}");

  public bool AsBool => IsBool ? _number != 0 : throw new RuntimeError($"expected bool, found {_kind.Name()}");

  public RangeBounds AsRange =>
    IsRange ? (RangeBounds)_ref! : throw new RuntimeError($"expected range, found {_kind.Name()}");

  public ImmutableSortedDictionary<Value, Value> AsMap =>
    IsMap
      ? (ImmutableSortedDictionary<Value, Value>)_ref!
      : throw new RuntimeError($"expected map, found {_kind.Name()}");

  public ImmutableSortedSet<Value> AsSet =>
    IsSet ? (ImmutableSortedSet<Value>)_ref! : throw new RuntimeError($"expected set, found {_kind.Name()}");

  public FunctionObject AsFunction =>
    IsFunction ? (FunctionObject)_ref! : throw new RuntimeError($"expected function, found {_kind.Name()}");

  public List<Value> AsBuffer =>
    IsBuffer ? (List<Value>)_ref! : throw new UnreachableException($"expected buffer, found {_kind.Name()}");

  public NativeFunctionObject AsNativeFunction => IsNativeFunction
    ? (NativeFunctionObject)_ref!
    : throw new UnreachableException($"expected function, found {_kind.Name()}");

  // The list's items: its length's worth of its storage.
  public ReadOnlySpan<Value> AsList => IsList
    ? ((ListStorage)_ref!).Items.AsSpan(0, (int)_number)
    : throw new RuntimeError($"expected list, found {_kind.Name()}");

  public bool IsTuple => _kind is ValueKind.Tuple;

  public ImmutableArray<Value> AsTuple => IsTuple
    ? ImmutableCollectionsMarshal.AsImmutableArray((Value[])_ref!)
    : throw new RuntimeError($"expected tuple, found {_kind.Name()}");

  public static Value Int(long number) => new(ValueKind.Int, number, null);

  public static Value Float(double number) => new(ValueKind.Float, BitConverter.DoubleToInt64Bits(number), null);

  public static Value String(string text) => new(ValueKind.String, 0, text);

  public static Value Bool(bool value) => new(ValueKind.Bool, value ? 1 : 0, null);

  // Takes the array over: nothing may change it afterwards.
  public static Value List(Value[] values) => new(ValueKind.List, values.Length, new ListStorage(values, values.Length));

  // The list with the items added at its end. It writes them into the
  // list's own storage when nobody has added to it yet and there is room,
  // so adding to a list one item at a time is cheap; otherwise it copies
  // into new storage with room to grow (see ListStorage).
  public static Value Append(Value list, ReadOnlySpan<Value> items)
  {
    var storage = list.IsList
      ? (ListStorage)list._ref!
      : throw new RuntimeError($"expected list, found {list._kind.Name()}");
    var length = (int)list._number;
    var newLength = checked(length + items.Length);
    if (length == storage.Used && newLength <= storage.Items.Length)
    {
      items.CopyTo(storage.Items.AsSpan(length));
      storage.Used = newLength;
      return new Value(ValueKind.List, newLength, storage);
    }

    var grown = new Value[Math.Max(newLength, Math.Max(4, length * 2))];
    storage.Items.AsSpan(0, length).CopyTo(grown);
    items.CopyTo(grown.AsSpan(length));
    return new Value(ValueKind.List, newLength, new ListStorage(grown, newLength));
  }

  // Takes the array over: nothing may change it afterwards.
  public static Value Tuple(Value[] items) => new(ValueKind.Tuple, 0, items);

  public static Value Range(long start, long end) => new(ValueKind.Range, 0, new RangeBounds(start, end));

  public static Value Map(ImmutableSortedDictionary<Value, Value> dictionary)
  {
    if (!ReferenceEquals(dictionary.KeyComparer, MapKeyComparer.Instance))
    {
      throw new UnreachableException("a map's dictionary must use MapKeyComparer (build it from EmptyDictionary)");
    }

    return new Value(ValueKind.Map, 0, dictionary);
  }

  public static readonly Value EmptyMap = Map(EmptyDictionary);

  // A set's items are kept by the map keys' order, so a set prints and
  // loops the same every run and only holds what can be a map key.
  public static Value Set(ImmutableSortedSet<Value> items)
  {
    if (!ReferenceEquals(items.KeyComparer, MapKeyComparer.Instance))
    {
      throw new UnreachableException("a set must use MapKeyComparer (build it from EmptySet)");
    }

    return new Value(ValueKind.Set, 0, items);
  }

  public static readonly Value EmptySet = Set(ImmutableSortedSet.Create<Value>(MapKeyComparer.Instance));

  public static Value Function(FunctionObject func) => new(ValueKind.Function, 0, func);

  public static Value NativeFunction(NativeFunctionObject native) => new(ValueKind.NativeFunction, 0, native);

  public static Value Buffer() => new(ValueKind.Buffer, 0, new List<Value>());

  public static Value Struct(StructShape shape, Value[] fields) => new(ValueKind.Struct, 0, new StructObject(shape, fields));

  public static Value StructCreation(StructCreation creation) => new(ValueKind.StructCreation, 0, creation);

  public static Value Variant(EnumCaseShape shape, Value[] values) =>
    new(ValueKind.Variant, 0, new VariantObject(shape, values));

  public static Value EnumCase(EnumCaseShape shape) => new(ValueKind.EnumCase, 0, shape);

  public bool Equals(Value other)
  {
    if (_kind != other._kind)
    {
      return false;
    }

    return _kind switch
    {
      ValueKind.Int or ValueKind.Bool => _number == other._number,
      ValueKind.Float => Floats.Compare(AsFloat, other.AsFloat) == 0,
      ValueKind.String => _ref!.Equals(other._ref),
      ValueKind.List => AsList.SequenceEqual(other.AsList),
      ValueKind.Tuple => AsTuple.SequenceEqual(other.AsTuple),
      ValueKind.Map => MapEquals(other),
      ValueKind.Set => AsSet.Count == other.AsSet.Count && AsSet.SequenceEqual(other.AsSet),
      ValueKind.Range => AsRange.Equals(other.AsRange),
      ValueKind.Function or ValueKind.NativeFunction => ReferenceEquals(_ref, other._ref),
      ValueKind.Struct => AsStruct.Shape.Name == other.AsStruct.Shape.Name
                          && AsStruct.Fields.SequenceEqual(other.AsStruct.Fields),
      ValueKind.StructCreation => ReferenceEquals(_ref, other._ref),
      ValueKind.Variant => AsVariant.Shape.IsSameCase(other.AsVariant.Shape)
                           && AsVariant.Values.SequenceEqual(other.AsVariant.Values),
      ValueKind.EnumCase => ReferenceEquals(_ref, other._ref),
      ValueKind.None => true,
      _ => throw new UnreachableException($"unhandled value kind: '{_kind.Name()}'")
    };
  }

  private bool MapEquals(Value other)
  {
    var thisMap = AsMap;
    var otherMap = other.AsMap;

    if (thisMap.Count != otherMap.Count)
    {
      return false;
    }

    foreach (var (thisEntry, otherEntry) in thisMap.Zip(otherMap))
    {
      if (thisEntry.Key != otherEntry.Key)
      {
        return false;
      }

      if (thisEntry.Value != otherEntry.Value)
      {
        return false;
      }
    }

    return true;
  }

  public static bool operator ==(Value a, Value b)
  {
    return a.Equals(b);
  }

  public static bool operator !=(Value a, Value b)
  {
    return !a.Equals(b);
  }

  public override bool Equals([NotNullWhen(true)] object? obj)
  {
    return obj is Value v && Equals(v);
  }

  public override int GetHashCode()
  {
    switch (_kind)
    {
      case ValueKind.List:
      {
        var hash = new HashCode();
        foreach (var item in AsList)
        {
          hash.Add(item);
        }

        return hash.ToHashCode();
      }
      case ValueKind.Tuple:
      {
        var hash = new HashCode();
        hash.Add(ValueKind.Tuple);
        foreach (var item in AsTuple)
        {
          hash.Add(item);
        }

        return hash.ToHashCode();
      }
      case ValueKind.Map:
      {
        var hash = new HashCode();
        foreach (var (key, value) in AsMap)
        {
          hash.Add(key);
          hash.Add(value);
        }

        return hash.ToHashCode();
      }
      case ValueKind.Set:
      {
        var hash = new HashCode();
        hash.Add(ValueKind.Set);
        foreach (var item in AsSet)
        {
          hash.Add(item);
        }

        return hash.ToHashCode();
      }
      case ValueKind.Range:
        return AsRange.GetHashCode();
      case ValueKind.Float:
        return HashCode.Combine(ValueKind.Float, Floats.Hash(AsFloat));
      case ValueKind.Struct:
      {
        var hash = new HashCode();
        hash.Add(AsStruct.Shape.Name);
        foreach (var field in AsStruct.Fields)
        {
          hash.Add(field);
        }

        return hash.ToHashCode();
      }
      case ValueKind.Variant:
      {
        var hash = new HashCode();
        hash.Add(AsVariant.Shape.EnumName);
        hash.Add(AsVariant.Shape.Name);
        foreach (var value in AsVariant.Values)
        {
          hash.Add(value);
        }

        return hash.ToHashCode();
      }
      default:
        return HashCode.Combine(_kind, _number, _ref);
    }
  }

  public override string ToString()
  {
    return _kind switch
    {
      ValueKind.Int => _number.ToString(CultureInfo.InvariantCulture),
      ValueKind.Float => Floats.Format(AsFloat),
      ValueKind.String => (string)_ref!,
      ValueKind.Bool => _number != 0 ? "true" : "false",
      ValueKind.List => $"[{string.Join(", ", AsList.ToArray().Select(QuotedIfString))}]",
      ValueKind.Tuple => $"({string.Join(", ", AsTuple.Select(QuotedIfString))})",
      ValueKind.Range =>
        $"{AsRange.Start.ToString(CultureInfo.InvariantCulture)}..{AsRange.End.ToString(CultureInfo.InvariantCulture)}",
      ValueKind.Map => AsMap.IsEmpty
        ? "[:]"
        : $"[{string.Join(", ", AsMap.Select(entry => $"{QuotedIfString(entry.Key)}: {QuotedIfString(entry.Value)}"))}]",
      ValueKind.Set => $"Set([{string.Join(", ", AsSet.Select(QuotedIfString))}])",
      ValueKind.Function => $"<fn {AsFunction.Name}>",
      ValueKind.NativeFunction => $"<native fn {AsNativeFunction.FullPath}>",
      // As it is written, so it can be pasted back as code.
      ValueKind.Struct => StructText(AsStruct),
      ValueKind.StructCreation => $"<struct {AsStructCreation.Shape.Name}>",
      ValueKind.Variant => VariantText(AsVariant),
      ValueKind.EnumCase => $"<case {AsEnumCase.EnumName}.{AsEnumCase.Name}>",
      ValueKind.None => "none",
      _ => throw new UnreachableException($"unhandled value kind: '{_kind.Name()}'")
    };
  }

  private static string StructText(StructObject value) =>
    $"{value.Shape.Name}({string.Join(", ",
      value.Shape.FieldNames.Select((name, i) => $"{name}: {QuotedIfString(value.Fields[i])}"))})";

  private static string VariantText(VariantObject value) => value.Values.Count == 0
    ? value.Shape.Name
    : value.Shape.ValueNames is { } names && names.Count == value.Values.Count
      ? $"{value.Shape.Name}({string.Join(", ", value.Values.Select((v, i) => $"{names[i]}: {QuotedIfString(v)}"))})"
      : $"{value.Shape.Name}({string.Join(", ", value.Values.Select(QuotedIfString))})";

  internal static string QuotedIfString(Value value)
  {
    if (value.IsString)
    {
      var escaped = value.AsString
        .Replace("\\", @"\\")
        .Replace("\"", "\\\"")
        .Replace("\n", @"\n")
        .Replace("\r", @"\r")
        .Replace("\t", @"\t")
        .Replace("{", @"\{");
      return $"\"{escaped}\"";
    }

    return value.ToString();
  }
}

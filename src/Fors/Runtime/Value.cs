using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Runtime.InteropServices;

namespace Fors.Runtime;

// A value is 16 bytes: a 64-bit number and a reference. The kind isn't
// stored; it comes from the reference. An int, a float or a bool refers to
// a marker object for its kind (so checking for one is one comparison of
// references) and keeps its payload in the number; none refers to nothing,
// so a zeroed value, such as an empty stack slot, is none; anything else
// refers to its object, whose type is its kind. A list also keeps where it
// starts in its storage and its length in the number.
internal readonly struct Value : IEquatable<Value>
{
  private readonly long _number;

  private readonly object? _ref;

  private Value(long number, object? reference)
  {
    _number = number;
    _ref = reference;
  }

  // The markers of the kinds whose payload is the number, in a class of
  // their own that nothing else is set up in, so the native build can make
  // them when it compiles and a check for an int needs no check that they
  // exist yet.
  private sealed class KindTag(ValueKind kind)
  {
    public ValueKind Kind { get; } = kind;
  }

  private static class Tags
  {
    public static readonly KindTag Int = new(ValueKind.Int);

    public static readonly KindTag Float = new(ValueKind.Float);

    public static readonly KindTag Bool = new(ValueKind.Bool);
  }

  private static KindTag IntTag => Tags.Int;

  private static KindTag FloatTag => Tags.Float;

  private static KindTag BoolTag => Tags.Bool;

  public static readonly Value None = new(0, null);

  public ValueKind Kind => _ref switch
  {
    null => ValueKind.None,
    KindTag tag => tag.Kind,
    string => ValueKind.String,
    ListStorage => ValueKind.List,
    Value[] _ => ValueKind.Tuple,
    StructObject => ValueKind.Struct,
    VariantObject => ValueKind.Variant,
    ValueMap => ValueKind.Map,
    ValueSet => ValueKind.Set,
    byte[] => ValueKind.Bytes,
    Handle => ValueKind.Handle,
    RangeBounds => ValueKind.Range,
    FunctionObject => ValueKind.Function,
    NativeFunctionObject => ValueKind.NativeFunction,
    ValueBuffer => ValueKind.Buffer,
    Fors.Runtime.StructCreation => ValueKind.StructCreation,
    EnumCaseShape => ValueKind.EnumCase,
    _ => throw new UnreachableException($"a value refers to a {_ref.GetType().Name}"),
  };

  public bool IsInt => ReferenceEquals(_ref, IntTag);

  public bool IsFloat => ReferenceEquals(_ref, FloatTag);

  public bool IsString => _ref is string;

  public bool IsBool => ReferenceEquals(_ref, BoolTag);

  public bool IsNone => _ref is null;

  public bool IsList => _ref is ListStorage;

  public bool IsRange => _ref is RangeBounds;

  public bool IsMap => _ref is ValueMap;

  public bool IsSet => _ref is ValueSet;

  public bool IsBytes => _ref is byte[];

  public bool IsFunction => _ref is FunctionObject;

  public bool IsHandle => _ref is Handle;

  public Handle AsHandle =>
    _ref as Handle ?? throw new RuntimeError($"expected handle, found {Kind.Name()}");

  public static Value FromHandle(Handle handle) => new(0, handle);

  public bool IsNativeFunction => _ref is NativeFunctionObject;

  public bool IsBuffer => _ref is ValueBuffer;

  // Both ints or both bools, which compare by their numbers alone.
  public bool BothIntsOrBools(Value other) =>
    ReferenceEquals(_ref, other._ref) && (ReferenceEquals(_ref, IntTag) || ReferenceEquals(_ref, BoolTag));

  public bool IsStruct => _ref is StructObject;

  public StructObject AsStruct =>
    IsStruct ? (StructObject)_ref! : throw new RuntimeError($"expected struct, found {Kind.Name()}");

  public bool IsVariant => _ref is VariantObject;

  public VariantObject AsVariant =>
    IsVariant ? (VariantObject)_ref! : throw new RuntimeError($"expected enum, found {Kind.Name()}");

  public EnumCaseShape AsEnumCase => _ref is EnumCaseShape
    ? (EnumCaseShape)_ref!
    : throw new UnreachableException($"expected enum case, found {Kind.Name()}");

  public StructCreation AsStructCreation => _ref is Fors.Runtime.StructCreation
    ? (StructCreation)_ref!
    : throw new UnreachableException($"expected struct creation, found {Kind.Name()}");

  public long AsInt => IsInt ? _number : throw new RuntimeError($"expected int, found {Kind.Name()}");

  // An int's number without the check, for the VM's fast paths, which have
  // checked IsInt already.
  public long UncheckedInt => _number;

  public double AsFloat =>
    IsFloat ? BitConverter.Int64BitsToDouble(_number) : throw new RuntimeError($"expected float, found {Kind.Name()}");

  public string AsString => IsString ? (string)_ref! : throw new RuntimeError($"expected string, found {Kind.Name()}");

  public bool AsBool => IsBool ? _number != 0 : throw new RuntimeError($"expected bool, found {Kind.Name()}");

  public RangeBounds AsRange =>
    IsRange ? (RangeBounds)_ref! : throw new RuntimeError($"expected range, found {Kind.Name()}");

  public ValueMap AsMap =>
    IsMap ? (ValueMap)_ref! : throw new RuntimeError($"expected map, found {Kind.Name()}");

  public ValueSet AsSet =>
    IsSet ? (ValueSet)_ref! : throw new RuntimeError($"expected set, found {Kind.Name()}");

  public FunctionObject AsFunction =>
    IsFunction ? (FunctionObject)_ref! : throw new RuntimeError($"expected function, found {Kind.Name()}");

  // The function, or null for any other value: one check, for the VM's
  // calls.
  public FunctionObject? FunctionOrNull => _ref as FunctionObject;

  public List<Value> AsBuffer =>
    IsBuffer ? (List<Value>)_ref! : throw new UnreachableException($"expected buffer, found {Kind.Name()}");

  public NativeFunctionObject AsNativeFunction => IsNativeFunction
    ? (NativeFunctionObject)_ref!
    : throw new UnreachableException($"expected function, found {Kind.Name()}");

  // The list's items: its length's worth of its storage, from its start.
  public ReadOnlySpan<Value> AsList => IsList
    ? ((ListStorage)_ref!).Items.AsSpan(ListStart, ListLength)
    : throw new RuntimeError($"expected list, found {Kind.Name()}");

  // The bytes, from their start in the array they share.
  public ReadOnlySpan<byte> AsBytes => IsBytes
    ? ((byte[])_ref!).AsSpan(ListStart, ListLength)
    : throw new RuntimeError($"expected bytes, found {Kind.Name()}");

  // Takes the array over: nothing may change it afterwards.
  public static Value Bytes(byte[] data) => new((uint)data.Length, data);

  // The bytes from start to end (exclusive, both inside), sharing the array.
  public static Value BytesSlice(Value bytes, int start, int end) =>
    start >= end ? Bytes([]) : new(((long)(bytes.ListStart + start) << 32) | (uint)(end - start), bytes._ref);

  // A list keeps where it starts in its storage and its length in the
  // number, the start in the high 32 bits, so a slice shares its storage
  // and costs nothing (no list holds more than about 2 billion items).
  private int ListStart => (int)(_number >>> 32);

  private int ListLength => (int)_number;

  private static Value ListView(ListStorage storage, int start, int length) =>
    new(((long)start << 32) | (uint)length, storage);

  public bool IsTuple => _ref is Value[];

  public ImmutableArray<Value> AsTuple => IsTuple
    ? ImmutableCollectionsMarshal.AsImmutableArray((Value[])_ref!)
    : throw new RuntimeError($"expected tuple, found {Kind.Name()}");

  public static Value Int(long number) => new(number, IntTag);

  public static Value Float(double number) => new(BitConverter.DoubleToInt64Bits(number), FloatTag);

  public static Value String(string text) => new(0, text);

  public static Value Bool(bool value) => new(value ? 1 : 0, BoolTag);

  // Takes the array over: nothing may change it afterwards.
  public static Value List(Value[] values) => ListView(new ListStorage(values, values.Length), 0, values.Length);

  // The list with the items added at its end. It writes them into the
  // list's own storage when nobody has added after its end yet and there is
  // room, so adding to a list one item at a time is cheap; otherwise it
  // copies its items (only its own, so a list taken from the end of a long
  // one leaves the rest behind) into new storage with room to grow (see
  // ListStorage).
  public static Value Append(Value list, ReadOnlySpan<Value> items)
  {
    var storage = list.IsList
      ? (ListStorage)list._ref!
      : throw new RuntimeError($"expected list, found {list.Kind.Name()}");
    var start = list.ListStart;
    var length = list.ListLength;
    var end = start + length;
    var newLength = checked(length + items.Length);
    if (end == storage.Used && checked(end + items.Length) <= storage.Items.Length)
    {
      items.CopyTo(storage.Items.AsSpan(end));
      storage.Used = end + items.Length;
      return ListView(storage, start, newLength);
    }

    var grown = new Value[Math.Max(newLength, Math.Max(4, length * 2))];
    storage.Items.AsSpan(start, length).CopyTo(grown);
    items.CopyTo(grown.AsSpan(length));
    return ListView(new ListStorage(grown, newLength), 0, newLength);
  }

  // The items from start to end (exclusive, both inside the list), sharing
  // the list's storage, so taking items off the front is cheap: a list used
  // as a queue is `queue >> lists.drop(1)`. The storage stays alive as long
  // as any list of it does, as a slice keeps its array in Go.
  public static Value Slice(Value list, int start, int end)
  {
    if (start >= end)
    {
      return List([]);
    }

    var storage = (ListStorage)list._ref!;
    return ListView(storage, list.ListStart + start, end - start);
  }

  // Takes the array over: nothing may change it afterwards.
  public static Value Tuple(Value[] items) => new(0, items);

  public static Value Range(long start, long end) => new(0, new RangeBounds(start, end));

  public static Value Map(ValueMap entries) => new(0, entries);

  public static readonly Value EmptyMap = Map(ValueMap.Empty);

  // A set's items are kept by the map keys' order, so a set prints and
  // loops the same every run and only holds what can be a map key.
  public static Value Set(ValueSet items) => new(0, items);

  public static readonly Value EmptySet = Set(ValueSet.Empty);

  public static Value Function(FunctionObject func) => new(0, func);

  public static Value NativeFunction(NativeFunctionObject native) => new(0, native);

  public static Value Buffer() => new(0, new ValueBuffer());

  public static Value Struct(StructShape shape, Value[] fields) => new(0, new StructObject(shape, fields));

  public static Value StructCreation(StructCreation creation) => new(0, creation);

  public static Value Variant(EnumCaseShape shape, Value[] values) =>
    new(0, new VariantObject(shape, values));

  public static Value EnumCase(EnumCaseShape shape) => new(0, shape);

  // Lists, tuples, maps, sets, structs and enum values may hold one another
  // to any depth (a linked list as an enum), so equality, hashing and
  // printing walk them with a list of the work still to do rather than by
  // recursion: a value's depth costs memory, never the thread's stack. Plain
  // values (ints, floats, bools, text, none) never need the list.

  // A value with nothing inside it to walk.
  private static bool IsPlain(object? reference) => reference is null or KindTag or string or byte[];

  public bool Equals(Value other)
  {
    if (_ref is KindTag tag)
    {
      return ReferenceEquals(tag, other._ref)
             && (tag != FloatTag ? _number == other._number : Floats.Compare(AsFloat, other.AsFloat) == 0);
    }

    if (_ref is string text)
    {
      return other._ref is string otherText && string.Equals(text, otherText);
    }

    if (_ref is null)
    {
      return other._ref is null;
    }

    if (_ref is byte[])
    {
      return other._ref is byte[] && AsBytes.SequenceEqual(other.AsBytes);
    }

    // the same object (a list also the same part of its storage)
    if (ReferenceEquals(_ref, other._ref) && _number == other._number)
    {
      return true;
    }

    Stack<(Value, Value)>? pending = null;
    var (x, y) = (this, other);
    while (true)
    {
      if (!EqualsShallow(x, y, ref pending))
      {
        return false;
      }

      if (pending is null || !pending.TryPop(out var next))
      {
        return true;
      }

      (x, y) = next;
    }
  }

  // Whether x and y agree in themselves (kind, count, name), the pairs of
  // values they hold put on pending (plain ones compared at once).
  private static bool EqualsShallow(Value x, Value y, ref Stack<(Value, Value)>? pending)
  {
    if (IsPlain(x._ref))
    {
      return x.Equals(y);
    }

    if (IsPlain(y._ref))
    {
      return false;
    }

    if (ReferenceEquals(x._ref, y._ref) && x._number == y._number)
    {
      return true;
    }

    switch (x._ref)
    {
      case ListStorage when y.IsList:
        return EqualsItems(x.AsList, y.AsList, ref pending);
      case Value[] when y.IsTuple:
        return EqualsItems(x.AsTuple.AsSpan(), y.AsTuple.AsSpan(), ref pending);
      case StructObject a when y._ref is StructObject b:
        return a.Shape.Name == b.Shape.Name && EqualsItems([.. a.Fields], [.. b.Fields], ref pending);
      case VariantObject a when y._ref is VariantObject b:
        return a.Shape.IsSameCase(b.Shape) && EqualsItems([.. a.Values], [.. b.Values], ref pending);
      case ValueMap a when y._ref is ValueMap b:
      {
        if (a.Count != b.Count)
        {
          return false;
        }

        foreach (var (first, second) in a.Zip(b))
        {
          if (!EqualsLater(first.Key, second.Key, ref pending) || !EqualsLater(first.Value, second.Value, ref pending))
          {
            return false;
          }
        }

        return true;
      }
      case ValueSet a when y._ref is ValueSet b:
        return a.Count == b.Count && EqualsItems([.. a], [.. b], ref pending);
      case RangeBounds a when y._ref is RangeBounds b:
        return a.Equals(b);
      // functions, a struct's creation and an enum's case: the same object
      case FunctionObject or NativeFunctionObject or Fors.Runtime.StructCreation or EnumCaseShape or Handle:
        return false;
      case ListStorage or Value[] or StructObject or VariantObject or ValueMap or ValueSet or RangeBounds:
        return false;
      default:
        throw new UnreachableException($"unhandled value kind: '{x.Kind.Name()}'");
    }
  }

  private static bool EqualsItems(ReadOnlySpan<Value> a, ReadOnlySpan<Value> b, ref Stack<(Value, Value)>? pending)
  {
    if (a.Length != b.Length)
    {
      return false;
    }

    for (var i = 0; i < a.Length; i++)
    {
      if (!EqualsLater(a[i], b[i], ref pending))
      {
        return false;
      }
    }

    return true;
  }

  // Plain values compared now, others put on the list for later.
  private static bool EqualsLater(Value a, Value b, ref Stack<(Value, Value)>? pending)
  {
    if (IsPlain(a._ref) || IsPlain(b._ref))
    {
      return a.Equals(b);
    }

    (pending ??= new Stack<(Value, Value)>()).Push((a, b));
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

  // Each part of the value in turn, with the kinds and counts of what holds
  // them, so equal values give equal hashes.
  public override int GetHashCode()
  {
    if (IsPlain(_ref))
    {
      return PlainHash(this);
    }

    var hash = new HashCode();
    var pending = new Stack<Value>();
    pending.Push(this);
    while (pending.TryPop(out var value))
    {
      switch (value._ref)
      {
        case null or KindTag or string or byte[]:
          hash.Add(PlainHash(value));
          break;
        case ListStorage:
          AddItems(ref hash, ValueKind.List, value.AsList, pending);
          break;
        case Value[]:
          AddItems(ref hash, ValueKind.Tuple, value.AsTuple.AsSpan(), pending);
          break;
        case ValueMap map:
          hash.Add(ValueKind.Map);
          hash.Add(map.Count);
          foreach (var (key, item) in map)
          {
            pending.Push(key);
            pending.Push(item);
          }

          break;
        case ValueSet set:
          AddItems(ref hash, ValueKind.Set, [.. set], pending);
          break;
        case RangeBounds range:
          hash.Add(range);
          break;
        case StructObject structure:
          hash.Add(structure.Shape.Name);
          AddItems(ref hash, ValueKind.Struct, [.. structure.Fields], pending);
          break;
        case VariantObject variant:
          hash.Add(variant.Shape.EnumName);
          hash.Add(variant.Shape.Name);
          AddItems(ref hash, ValueKind.Variant, [.. variant.Values], pending);
          break;
        default:
          // functions and the like: by identity
          hash.Add(value._ref);
          break;
      }
    }

    return hash.ToHashCode();
  }

  private static int PlainHash(Value value) => value._ref switch
  {
    null => 0,
    string text => text.GetHashCode(),
    byte[] => BytesHash(value.AsBytes),
    KindTag tag when tag == FloatTag => HashCode.Combine(ValueKind.Float, Floats.Hash(value.AsFloat)),
    KindTag tag => HashCode.Combine(tag.Kind, value._number),
    _ => throw new UnreachableException("not a plain value"),
  };

  private static int BytesHash(ReadOnlySpan<byte> bytes)
  {
    var hash = new HashCode();
    hash.Add(ValueKind.Bytes);
    hash.AddBytes(bytes);
    return hash.ToHashCode();
  }

  private static void AddItems(ref HashCode hash, ValueKind kind, ReadOnlySpan<Value> items, Stack<Value> pending)
  {
    hash.Add(kind);
    hash.Add(items.Length);
    foreach (var item in items)
    {
      pending.Push(item);
    }
  }

  public override string ToString()
  {
    if (_ref is string plain)
    {
      return plain;
    }

    var text = new StringBuilder();
    Write(text);
    return text.ToString();
  }

  // What is still to write: a value (quoted when it stands inside another,
  // so its strings show as code) or a piece of text.
  private readonly record struct Piece(Value Value, bool Quoted, string? Text = null);

  // Into one builder, the pieces still to write on a list, so a value
  // nested n deep prints in time proportional to its length and on any stack.
  // With a limit, it stops once the text is longer than that, for what
  // shows only the start of a value (a trace line).
  private void Write(StringBuilder text, int limit = int.MaxValue)
  {
    var pending = new Stack<Piece>();
    pending.Push(new Piece(this, false));
    while (text.Length <= limit && pending.TryPop(out var piece))
    {
      if (piece.Text is { } literal)
      {
        text.Append(literal);
      }
      else if (piece.Quoted && piece.Value.IsString)
      {
        text.Append(QuotedIfString(piece.Value, limit));
      }
      else
      {
        WriteShallow(piece.Value, text, pending, limit == int.MaxValue ? limit : limit + 1);
      }
    }
  }

  // The value's own text, and the pieces of what it holds put on pending, in
  // the reverse of their order (the list is taken from its end).
  // most is how many items of a list, map, set or bytes are written at
  // most: one character each at least, so a written start longer than the
  // limit Write stops at needs no more.
  private static void WriteShallow(Value value, StringBuilder text, Stack<Piece> pending, int most = int.MaxValue)
  {
    switch (value.Kind)
    {
      case ValueKind.Int:
        text.Append(value._number.ToString(CultureInfo.InvariantCulture));
        break;
      case ValueKind.Float:
        text.Append(Floats.Format(value.AsFloat));
        break;
      case ValueKind.String:
        text.Append((string)value._ref!);
        break;
      case ValueKind.Bool:
        text.Append(value._number != 0 ? "true" : "false");
        break;
      case ValueKind.List:
        text.Append('[');
        PushItems(pending, value.AsList, "]", most);
        break;
      case ValueKind.Tuple:
        text.Append('(');
        PushItems(pending, value.AsTuple.AsSpan(), ")");
        break;
      case ValueKind.Range:
        // a range without an end (`slice(2..)`) ends at the largest int
        text.Append(value.AsRange.Start.ToString(CultureInfo.InvariantCulture)).Append("..");
        if (value.AsRange.End != long.MaxValue)
        {
          text.Append(value.AsRange.End.ToString(CultureInfo.InvariantCulture));
        }

        break;
      case ValueKind.Map when value.AsMap.IsEmpty:
        text.Append("[:]");
        break;
      case ValueKind.Map:
      {
        text.Append('[');
        var entries = most == int.MaxValue ? value.AsMap.ToArray() : value.AsMap.Take(most).ToArray();
        pending.Push(new Piece(None, false, "]"));
        for (var i = entries.Length - 1; i >= 0; i--)
        {
          pending.Push(new Piece(entries[i].Value, true));
          pending.Push(new Piece(None, false, ": "));
          pending.Push(new Piece(entries[i].Key, true));
          if (i > 0)
          {
            pending.Push(new Piece(None, false, ", "));
          }
        }

        break;
      }
      case ValueKind.Set:
        text.Append("Set([");
        PushItems(pending, [.. value.AsSet.Take(most)], "])");
        break;
      // as code that makes them again
      case ValueKind.Bytes:
      {
        text.Append("bytes([");
        var bytes = value.AsBytes;
        for (var i = 0; i < Math.Min(bytes.Length, most); i++)
        {
          text.Append(i == 0 ? "" : ", ").Append(bytes[i]);
        }

        text.Append("])");
        break;
      }
      case ValueKind.Function:
        text.Append("<fn ").Append(value.AsFunction.Name).Append('>');
        break;
      case ValueKind.NativeFunction:
        text.Append("<native fn ").Append(value.AsNativeFunction.FullPath).Append('>');
        break;
      case ValueKind.Handle:
        text.Append('<').Append(value.AsHandle.Kind).Append('>');
        break;
      // As it is written, so it can be pasted back as code.
      case ValueKind.Struct:
      {
        var structure = value.AsStruct;
        text.Append(structure.Shape.Name).Append('(');
        pending.Push(new Piece(None, false, ")"));
        for (var i = structure.Fields.Count - 1; i >= 0; i--)
        {
          pending.Push(new Piece(structure.Fields[i], true));
          pending.Push(new Piece(None, false, $"{(i > 0 ? ", " : "")}{structure.Shape.FieldNames[i]}: "));
        }

        break;
      }
      case ValueKind.StructCreation:
        text.Append("<struct ").Append(value.AsStructCreation.Shape.Name).Append('>');
        break;
      case ValueKind.Variant:
      {
        var variant = value.AsVariant;
        text.Append(variant.Shape.Name);
        if (variant.Values.Count == 0)
        {
          break;
        }

        var names = variant.Shape.ValueNames is { } n && n.Count == variant.Values.Count ? n : null;
        text.Append('(');
        pending.Push(new Piece(None, false, ")"));
        for (var i = variant.Values.Count - 1; i >= 0; i--)
        {
          pending.Push(new Piece(variant.Values[i], true));
          var prefix = (i > 0 ? ", " : "") + (names is not null ? $"{names[i]}: " : "");
          if (prefix != "")
          {
            pending.Push(new Piece(None, false, prefix));
          }
        }

        break;
      }
      case ValueKind.EnumCase:
        text.Append("<case ").Append(value.AsEnumCase.EnumName).Append('.').Append(value.AsEnumCase.Name).Append('>');
        break;
      case ValueKind.None:
        text.Append("none");
        break;
      default:
        throw new UnreachableException($"unhandled value kind: '{value.Kind.Name()}'");
    }
  }

  // Items separated by ", ", then the closing text, as pieces to write.
  private static void PushItems(Stack<Piece> pending, ReadOnlySpan<Value> items, string closing,
    int most = int.MaxValue)
  {
    items = items[..Math.Min(items.Length, most)];
    pending.Push(new Piece(None, false, closing));
    for (var i = items.Length - 1; i >= 0; i--)
    {
      pending.Push(new Piece(items[i], true));
      if (i > 0)
      {
        pending.Push(new Piece(None, false, ", "));
      }
    }
  }

  // With a limit, possibly only the start of the text, but always more than
  // limit characters of it when the whole is longer.
  internal static string QuotedIfString(Value value, int limit = int.MaxValue)
  {
    if (value.IsString)
    {
      var whole = value.AsString;
      // escaping only lengthens it
      var cut = whole.Length > limit;
      var escaped = (cut ? whole[..(limit + 1)] : whole)
        .Replace("\\", @"\\")
        .Replace("\"", "\\\"")
        .Replace("\n", @"\n")
        .Replace("\r", @"\r")
        .Replace("\t", @"\t")
        .Replace("{", @"\{");
      return cut ? $"\"{escaped}" : $"\"{escaped}\"";
    }

    if (limit == int.MaxValue)
    {
      return value.ToString();
    }

    var text = new StringBuilder();
    value.Write(text, limit);
    return text.ToString();
  }
}

// A for loop's list being collected; sealed so checking for one is cheap.
internal sealed class ValueBuffer : List<Value>;

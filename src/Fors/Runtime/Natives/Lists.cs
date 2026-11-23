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
      try
      {
        sorted.Sort(Compare);
      }
      catch (InvalidOperationException e) when (e.InnerException is RuntimeError or InsufficientExecutionStackException)
      {
        // Array.Sort wraps what the comparison throws; the check above
        // compares with the first item only, so a pair deeper in the list
        // (`[[], [1], ["a"]]`) can still fail here.
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
      }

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
    // two ints or two texts, what most sorts compare, before working out
    // the kinds (a check of each value's type)
    if (a.IsInt && b.IsInt)
    {
      return a.UncheckedInt.CompareTo(b.UncheckedInt);
    }

    if (a.IsString && b.IsString)
    {
      return TextOrder.Compare(a.AsString, b.AsString);
    }

    // Values holding others are walked with a list of what is still to
    // compare rather than by recursion, so their depth costs memory, not
    // stack. The pairs are visited in the order recursion would visit them
    // (each item in full before the next, a container's count after its
    // items), every one of them, and the first difference met decides.
    Stack<Step>? pending = null;
    var result = 0;
    var step = new Step(a, b);
    while (true)
    {
      var found = step.Tail ?? CompareShallow(step.A, step.B, ref pending);
      if (result == 0)
      {
        result = found;
      }

      if (pending is null || !pending.TryPop(out step))
      {
        return result;
      }
    }
  }

  // A pair to compare, or (Tail) a container's counts compared, which count
  // only when its items were all equal.
  private readonly record struct Step(Value A, Value B, int? Tail = null);

  // A pair in itself: a plain value's order, or a container's items put on
  // pending (and 0 for now). A container's items must all be compared, so
  // its count comparison goes after them.
  private static int CompareShallow(Value a, Value b, ref Stack<Step>? pending)
  {
    return (a.Kind, b.Kind) switch
    {
      (ValueKind.Int, ValueKind.Int) => a.AsInt.CompareTo(b.AsInt),
      (ValueKind.Float, ValueKind.Float) => Floats.Compare(a.AsFloat, b.AsFloat),
      (ValueKind.String, ValueKind.String) => TextOrder.Compare(a.AsString, b.AsString),
      (ValueKind.Bytes, ValueKind.Bytes) => Math.Sign(a.AsBytes.SequenceCompareTo(b.AsBytes)),
      (ValueKind.Bool, ValueKind.Bool) => a.AsBool.CompareTo(b.AsBool),
      (ValueKind.Tuple, ValueKind.Tuple) when a.AsTuple.Length != b.AsTuple.Length =>
        throw new RuntimeError($"can't compare a tuple of {a.AsTuple.Length} items with one of {b.AsTuple.Length}"),
      (ValueKind.Tuple, ValueKind.Tuple) => CompareItems(a.AsTuple.AsSpan(), b.AsTuple.AsSpan(), ref pending),
      (ValueKind.List, ValueKind.List) => CompareItems(a.AsList, b.AsList, ref pending),
      (ValueKind.Set, ValueKind.Set) => CompareItems([.. a.AsSet], [.. b.AsSet], ref pending),
      // an order written by hand, else field by field
      (ValueKind.Struct, ValueKind.Struct) when a.AsStruct.Shape.Name == b.AsStruct.Shape.Name =>
        HandOrders.Compare(a, b) ?? CompareItems(a.AsStruct.CopyFields(), b.AsStruct.CopyFields(), ref pending),
      // an order written by hand, else by the cases' order, then a case's values
      (ValueKind.Variant, ValueKind.Variant) when a.AsVariant.Shape.EnumName == b.AsVariant.Shape.EnumName =>
        HandOrders.Compare(a, b) ?? (a.AsVariant.Shape.Index != b.AsVariant.Shape.Index
          ? a.AsVariant.Shape.Index.CompareTo(b.AsVariant.Shape.Index)
          : CompareItems([.. a.AsVariant.Values], [.. b.AsVariant.Values], ref pending)),
      (ValueKind.Struct, ValueKind.Struct) =>
        throw new RuntimeError($"can't compare {a.AsStruct.Shape.Name} with {b.AsStruct.Shape.Name}"),
      (ValueKind.Variant, ValueKind.Variant) =>
        throw new RuntimeError($"can't compare {a.AsVariant.Shape.EnumName} with {b.AsVariant.Shape.EnumName}"),
      _ when a.Kind == b.Kind => throw new RuntimeError($"can't order {a.Kind.Name()} values"),
      _ => throw new RuntimeError($"can't compare {a.Kind.Name()} with {b.Kind.Name()}")
    };
  }

  // Item by item, then a shorter one first. Items that hold nothing (a
  // pair of ints) are compared at once, needing no list.
  private static int CompareItems(ReadOnlySpan<Value> a, ReadOnlySpan<Value> b, ref Stack<Step>? pending)
  {
    var length = Math.Min(a.Length, b.Length);
    var allPlain = true;
    for (var i = 0; i < length && allPlain; i++)
    {
      allPlain = IsPlain(a[i]) && IsPlain(b[i]);
    }

    if (allPlain)
    {
      var result = 0;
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

    pending ??= new Stack<Step>();
    pending.Push(new Step(default, default, a.Length.CompareTo(b.Length)));
    for (var i = length - 1; i >= 0; i--)
    {
      pending.Push(new Step(a[i], b[i]));
    }

    return 0;
  }

  private static bool IsPlain(Value value) =>
    value.IsInt || value.IsString
                || value.Kind is ValueKind.Float or ValueKind.Bool or ValueKind.None;
}

namespace Fors.Runtime.Natives;

// std.seqs' sources and stages in C#. A sequence is the std.seqs struct Seq,
// whose one field `pull` gives the next item and the rest, or none at the
// end; each of these makes a Seq whose pull is a native closing over what it
// reads, calling the sequences it reads and the functions it was given
// through the VM (NativeContext.Run). Each is as lazy as the Fors version it
// replaced: nothing runs until an item is asked for. Their checks (a
// negative amount) are in std.seqs, written in Fors.
internal static class SeqStages
{
  // The shape of std.seqs' Seq: values are told apart by the struct's name
  // and fields, so this one is the same as the one compiled from it.
  private static readonly StructShape Shape = new("Seq", ["pull"]);

  public static Value Empty() => Make("empty", (_, _) => Value.None);

  public static Value From(Value list) => FromIndex(list, 0);

  private static Value FromIndex(Value list, int index) =>
    Make("from", (_, _) => index < list.AsList.Length ? Pair(list.AsList[index], FromIndex(list, index + 1)) : Value.None);

  public static Value CountFrom(long start) =>
    Make("count_from", (_, _) => Pair(Value.Int(start), CountFrom(checked(start + 1))));

  public static Value Repeat(Value value)
  {
    var sequence = Value.None;
    sequence = Make("repeat", (_, _) => Pair(value, sequence));
    return sequence;
  }

  public static Value Iterate(Value start, Value next) =>
    Make("iterate", (_, _) => Pair(start, IterateAfter(start, next)));

  private static Value IterateAfter(Value current, Value next) =>
    Make("iterate", (context, _) =>
    {
      var value = context.Run(next, current);
      return Pair(value, IterateAfter(value, next));
    });

  public static Value Unfold(Value state, Value step) =>
    Make("unfold", (context, _) =>
    {
      var stepped = context.Run(step, state);
      if (stepped.IsNone)
      {
        return Value.None;
      }

      var (item, nextState) = Split(stepped);
      return Pair(item, Unfold(nextState, step));
    });

  public static Value Concat(Value first, Value second) =>
    Make("concat", (context, _) =>
    {
      var pulled = Pull(context, first);
      if (pulled.IsNone)
      {
        return Pull(context, second);
      }

      var (item, rest) = Split(pulled);
      return Pair(item, Concat(rest, second));
    });

  public static Value Map(Value items, Value run) =>
    Make("map", (context, _) =>
    {
      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      return Pair(context.Run(run, item), Map(rest, run));
    });

  public static Value Filter(Value items, Value keep) =>
    Make("filter", (context, _) =>
    {
      var rest = items;
      while (true)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          return Value.None;
        }

        (var item, rest) = Split(pulled);
        if (context.Run(keep, item).AsBool)
        {
          return Pair(item, Filter(rest, keep));
        }
      }
    });

  public static Value Take(Value items, long amount) =>
    Make("take", (context, _) =>
    {
      if (amount == 0)
      {
        return Value.None;
      }

      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      return Pair(item, Take(rest, amount - 1));
    });

  public static Value TakeWhile(Value items, Value keep) =>
    Make("take_while", (context, _) =>
    {
      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      return context.Run(keep, item).AsBool ? Pair(item, TakeWhile(rest, keep)) : Value.None;
    });

  public static Value Drop(Value items, long amount) =>
    Make("drop", (context, _) =>
    {
      var rest = items;
      for (var dropped = 0L; dropped < amount; dropped++)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          return Value.None;
        }

        rest = Split(pulled).Remaining;
      }

      return Pull(context, rest);
    });

  public static Value DropWhile(Value items, Value skip) =>
    Make("drop_while", (context, _) =>
    {
      var rest = items;
      while (true)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          return Value.None;
        }

        var (item, next) = Split(pulled);
        if (!context.Run(skip, item).AsBool)
        {
          return pulled;
        }

        rest = next;
      }
    });

  public static Value Enumerate(Value items, long index) =>
    Make("enumerate", (context, _) =>
    {
      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      return Pair(Value.Tuple([Value.Int(index), item]), Enumerate(rest, index + 1));
    });

  public static Value Zip(Value left, Value right) =>
    Make("zip", (context, _) =>
    {
      var fromLeft = Pull(context, left);
      if (fromLeft.IsNone)
      {
        return Value.None;
      }

      var fromRight = Pull(context, right);
      if (fromRight.IsNone)
      {
        return Value.None;
      }

      var (a, leftRest) = Split(fromLeft);
      var (b, rightRest) = Split(fromRight);
      return Pair(Value.Tuple([a, b]), Zip(leftRest, rightRest));
    });

  // A loop over the items whose sequences are empty, so a long run of them
  // doesn't deepen the stack.
  public static Value FlatMap(Value items, Value run) =>
    Make("flat_map", (context, _) =>
    {
      var rest = items;
      while (true)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          return Value.None;
        }

        (var item, rest) = Split(pulled);
        var inner = Pull(context, context.Run(run, item));
        if (!inner.IsNone)
        {
          var (first, innerRest) = Split(inner);
          return Pair(first, Concat(innerRest, FlatMap(rest, run)));
        }
      }
    });

  public static Value Chunks(Value items, long size) =>
    Make("chunks", (context, _) =>
    {
      var chunk = new List<Value>();
      var rest = items;
      while (chunk.Count < size)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          break;
        }

        (var item, rest) = Split(pulled);
        chunk.Add(item);
      }

      return chunk.Count == 0 ? Value.None : Pair(Value.List([.. chunk]), Chunks(rest, size));
    });

  public static Value Windows(Value items, long size) =>
    Make("windows", (context, _) =>
    {
      var window = new List<Value>();
      var rest = items;
      while (window.Count < size)
      {
        var pulled = Pull(context, rest);
        if (pulled.IsNone)
        {
          return Value.None;
        }

        (var item, rest) = Split(pulled);
        window.Add(item);
      }

      var first = window.ToArray();
      return Pair(Value.List(first), WindowsAfter(first, rest));
    });

  private static Value WindowsAfter(Value[] window, Value items) =>
    Make("windows", (context, _) =>
    {
      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      Value[] next = [.. window.AsSpan(1), item];
      return Pair(Value.List(next), WindowsAfter(next, rest));
    });

  public static Value Scan(Value items, Value start, Value combine) =>
    Make("scan", (context, _) =>
    {
      var pulled = Pull(context, items);
      if (pulled.IsNone)
      {
        return Value.None;
      }

      var (item, rest) = Split(pulled);
      var value = context.Run(combine, start, item);
      return Pair(value, Scan(rest, value, combine));
    });

  // All the items, as a list; never ends for an endless sequence.
  public static Value ToList(NativeContext context, Value items)
  {
    var list = new List<Value>();
    var rest = items;
    while (true)
    {
      var pulled = Pull(context, rest);
      if (pulled.IsNone)
      {
        return Value.List([.. list]);
      }

      (var item, rest) = Split(pulled);
      list.Add(item);
    }
  }

  private static Value Make(string name, NativeBody pull) =>
    Value.Struct(Shape, [Value.NativeFunction(new NativeFunctionObject(name, 0, pull, Module))]);

  private const string Module = Modules.Root + ".seqs";

  // The next item and the rest of a sequence, or none.
  private static Value Pull(NativeContext context, Value items) =>
    context.Run(items.AsStruct.Fields[items.AsStruct.Shape.IndexOf("pull")]);

  private static Value Pair(Value item, Value rest) => Value.Tuple([item, rest]);

  private static (Value Item, Value Remaining) Split(Value pulled)
  {
    var pair = pulled.AsTuple;
    return (pair[0], pair[1]);
  }
}

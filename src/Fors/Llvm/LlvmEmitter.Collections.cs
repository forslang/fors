using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Maps, sets and the natives the standard library's own functions lean on.
// A map (its entries, each a `(key, value)` tuple) and a set (its items) are
// held in the runtime's trees (tree.rs): items in key order, in sorted
// chunks, so finding, adding and removing a key is O(log n), in place when
// nothing else holds the tree. Keys are compared through the key type's key
// order (SlotKeyCompare). Code that reads a map's or a set's items in order
// (`entries`, `to_list`, a `for` over a set, printing a map) reads a list the
// tree makes of them (TreeList).
internal sealed partial class LlvmEmitter
{
  // `["a": 1, "b": 2]`: from an empty map, each entry set in its place.
  private V EmitMap(MapLiteralExpression e)
  {
    if (TypeOf(e) is not MapTypeSymbol type)
    {
      return Unsupported("this map", e.Span);
    }

    var entryType = (TupleTypeSymbol)((ListTypeSymbol)Underlying(type)).Element;
    var empty = Temp();
    Emit($"{empty} = call ptr @fors_tree_new(ptr {Desc(entryType)})");
    var map = new V(empty, type);
    // keys that are all plain literals were compared when compiling
    var checkKeys = !e.Entries.All(entry => entry.Key is IntLiteralExpression or FloatLiteralExpression
      or StringLiteralExpression or BoolLiteralExpression or NoneLiteralExpression);
    foreach (var entry in e.Entries)
    {
      var key = Coerce(EmitExpression(entry.Key), type.Key, entry.Key.Span);
      var value = Coerce(EmitExpression(entry.Value), type.Value, entry.Value.Span);
      if (IsDead(key) || IsDead(value))
      {
        return V.Never;
      }

      EnsureKey(key, e.Span);
      if (checkKeys && !ReferenceEquals(entry, e.Entries[0]))
      {
        EnsureNewKey(map, key, e.Span);
      }

      map = TreeSet(map, TupleOf([key, value], entryType), replace: true);
    }

    return map;
  }

  // A key a map literal already holds is a runtime error, as on the VM,
  // naming the key written first.
  private void EnsureNewKey(V map, V key, Span span)
  {
    Retain(key);
    var item = TreeFind(map, key, span);
    var found = Temp();
    Emit($"{found} = icmp ne ptr {item}, null");
    FailWithIf(found, b =>
    {
      WriteBytes(b, "duplicate key ");
      Write(b, LoadItem(item, KeyOf(map.Type)));
      WriteBytes(b, " in map literal");
    }, span);
  }

  // The type of a map's keys or a set's items.
  private static TypeSymbol KeyOf(TypeSymbol type) => Stripped(type) switch
  {
    MapTypeSymbol map => map.Key,
    SetTypeSymbol set => set.Element,
    _ => throw new InvalidOperationException($"{type} is no map or set"),
  };

  // The type of a map's entries or a set's items, as the tree holds them.
  private static TypeSymbol ItemOf(TypeSymbol type) => ((ListTypeSymbol)Underlying(Stripped(type))).Element;

  // The address of the item of a map or set whose key is `key`, or null;
  // the key is released after, the tree kept.
  private string TreeFind(V tree, V key, Span span)
  {
    var converted = Coerce(key, KeyOf(tree.Type), span);
    var slot = Spill(converted);
    var item = Temp();
    Emit($"{item} = call ptr @fors_tree_find(ptr {tree.Ir}, ptr {slot}, ptr {SlotKeyCompare(KeyOf(tree.Type))})");
    CheckFailing();
    Release(converted);
    return item;
  }

  // The map or set (taken over) with the item (taken over) put in its place:
  // replacing one of the same key (a map's set), or not (a set's push).
  private V TreeSet(V tree, V item, bool replace)
  {
    var slot = Spill(item);
    var result = Temp();
    Emit($"{result} = call ptr @fors_tree_set_owned(ptr {tree.Ir}, ptr {slot}, " +
         $"ptr {SlotKeyCompare(KeyOf(tree.Type))}, i1 {(replace ? "1" : "0")})");
    CheckFailing();
    return new V(result, tree.Type);
  }

  // The map or set (taken over) without the item whose key is `key` (released
  // after).
  private V TreeRemove(V tree, V key, Span span)
  {
    var converted = Coerce(key, KeyOf(tree.Type), span);
    var slot = Spill(converted);
    var result = Temp();
    Emit($"{result} = call ptr @fors_tree_remove_owned(ptr {tree.Ir}, ptr {slot}, " +
         $"ptr {SlotKeyCompare(KeyOf(tree.Type))})");
    CheckFailing();
    Release(converted);
    return new V(result, tree.Type);
  }

  // A map's entries or a set's items as a new list, in order; the tree kept.
  private V TreeList(V tree)
  {
    var list = Temp();
    Emit($"{list} = call ptr @fors_tree_to_list(ptr {tree.Ir})");
    return new V(list, Underlying(Stripped(tree.Type)));
  }

  // A map or set of a list's items (taken over), which are in key order,
  // each key once.
  private V TreeOfSorted(V list, TypeSymbol type)
  {
    var tree = Temp();
    Emit($"{tree} = call ptr @fors_tree_from_sorted_owned(ptr {list.Ir})");
    return new V(tree, type);
  }

  // A map's or a set's item at the address (null for none), as an optional:
  // the value for a map's entry, the item itself for a set's. The tree is
  // released after.
  private V TreeItem(V tree, string item, TypeSymbol? resultType, Span span)
  {
    var element = Stripped(tree.Type) is MapTypeSymbol map ? map.Value : KeyOf(tree.Type);
    // a map or set of a type nothing told: natively only an empty one has
    // items of it, so the item is none
    if ((resultType as OptionalTypeSymbol ?? TypeSymbol.Optional(element)) is not OptionalTypeSymbol type)
    {
      Release(tree);
      return V.None;
    }

    var present = Temp();
    Emit($"{present} = icmp ne ptr {item}, null");
    var result = Branch(present, type, () =>
    {
      if (Stripped(tree.Type) is not MapTypeSymbol)
      {
        return LoadItem(item, element);
      }

      var address = Temp();
      Emit($"{address} = getelementptr inbounds {Ir(ItemOf(tree.Type))}, ptr {item}, i32 0, i32 1");
      return LoadItem(address, element);
    }, () => new V(Zero(type), type), span);
    Release(tree);
    return result;
  }

  // A function of std.system written in Fors, compiled in for the types
  // given; the arguments are released after.
  private V CallSystem(string name, IReadOnlyList<V> arguments, TypeSymbol? result, Span span)
  {
    if (name is "map_find" or "set_find" && arguments is [var list, var key])
    {
      return Search(list, key, name == "map_find", span);
    }

    var declaration = inputs.Standard[("std.system", name)];
    var saved = _siblings;
    var function = Instance(declaration, [.. arguments.Select(a => a.Type)], result);
    _siblings = saved;
    return CallFunction(function, arguments, span);
  }

  // std.system's map_find or set_find, which the runtime's binary search
  // does (see Search): "map_find", "set_find", or null for any other.
  private string? SearchOf(FunctionDeclaration declaration) =>
    inputs.Standard.TryGetValue(("std.system", "map_find"), out var mapFind) && ReferenceEquals(declaration, mapFind)
      ? "map_find"
      : inputs.Standard.TryGetValue(("std.system", "set_find"), out var setFind) && ReferenceEquals(declaration, setFind)
        ? "set_find"
        : null;

  // std.system's map_find and set_find, in the runtime (fors_list_search):
  // a binary search comparing a key in place with each entry's (the start
  // of a map's entry, or a set's item) through the key type's key order,
  // with no reference taken per step. Both arguments are released after.
  private V Search(V list, V key, bool map, Span span)
  {
    if (list.Type is not ListTypeSymbol { Element: var element }
        || map && element is not TupleTypeSymbol { Elements.Count: 2 })
    {
      return Unsupported("this search", span);
    }

    var keyType = map ? ((TupleTypeSymbol)element).Elements[0] : element;
    var converted = Coerce(key, keyType, span);
    var slot = Spill(converted);
    var found = Temp();
    Emit($"{found} = call i64 @fors_list_search(ptr {list.Ir}, ptr {slot}, ptr {SlotKeyCompare(keyType)})");
    CheckFailing();
    Release(list);
    Release(converted);
    return new V(found, TypeSymbol.Int);
  }

  // Functions compare by identity, so nothing holding one can be a map key
  // or a set's item: as on the VM, putting one in is a runtime error. Its
  // type says so (a none or an empty list of them, which the VM takes, is
  // refused too).
  private void EnsureKey(V key, Span span)
  {
    if (HoldsFunction(key.Type, []))
    {
      FailWithIf("true", b =>
      {
        WriteBytes(b, "can't use ");
        Write(b, key);
        WriteBytes(b, " as a map key");
      }, span);
    }
  }

  // The same for a list's first item, when it has one.
  private void EnsureKeys(V list, Span span)
  {
    if (list.Type is not ListTypeSymbol { Element: var element } || !HoldsFunction(element, []))
    {
      return;
    }

    var some = Temp();
    Emit($"{some} = icmp sgt i64 {LengthOf(list.Ir)}, 0");
    FailWithIf(some, b =>
    {
      WriteBytes(b, "can't use ");
      Write(b, LoadItem(ItemAddress(list.Ir, "0", element), element));
      WriteBytes(b, " as a map key");
    }, span);
  }

  private static bool HoldsFunction(TypeSymbol type, HashSet<object> seen) => type switch
  {
    FunctionTypeSymbol => true,
    ListTypeSymbol t => HoldsFunction(t.Element, seen),
    SetTypeSymbol t => HoldsFunction(t.Element, seen),
    MapTypeSymbol t => HoldsFunction(t.Key, seen) || HoldsFunction(t.Value, seen),
    OptionalTypeSymbol t => HoldsFunction(t.Inner, seen),
    TupleTypeSymbol t => t.Elements.Any(e => HoldsFunction(e, seen)),
    StructTypeSymbol t => seen.Add(t.Definition) && t.Fields.Any(f => HoldsFunction(f.Type, seen)),
    EnumTypeSymbol t => seen.Add(t.Definition)
                        && t.Definition.Cases.Any(c => t.ValueTypes(c).Any(v => HoldsFunction(v, seen))),
    _ => false,
  };

  // The natives for maps and sets, and those the standard library's
  // functions use; null for any other.
  private V? EmitCollectionBuiltin(string name, List<V> arguments, CallExpression e, TypeSymbol? resultType)
  {
    var span = e.Span;
    switch (name, arguments)
    {
      // maps
      case ("get", [{ Type: MapTypeSymbol } map, var key]):
        return TreeItem(map, TreeFind(map, key, span), resultType, span);
      case ("get_or", [{ Type: MapTypeSymbol map } entries, var key, var fallback]):
        return OrFallback(TreeItem(entries, TreeFind(entries, key, span), TypeSymbol.Optional(map.Value), span),
          fallback, resultType ?? map.Value, span);
      case ("has", [{ Type: MapTypeSymbol or SetTypeSymbol } tree, var key]):
      {
        var item = TreeFind(tree, key, span);
        var found = Temp();
        Emit($"{found} = icmp ne ptr {item}, null");
        Release(tree);
        return new V(found, TypeSymbol.Bool);
      }
      case ("set", [{ Type: MapTypeSymbol type } map, var key, var value]):
      {
        EnsureKey(key, span);
        var entry = TupleOf([Coerce(key, type.Key, span), Coerce(value, type.Value, span)],
          (TupleTypeSymbol)ItemOf(type));
        return TreeSet(map, entry, replace: true);
      }
      case ("remove", [{ Type: MapTypeSymbol or SetTypeSymbol } tree, var key]):
        return TreeRemove(tree, key, span);
      case ("length", [{ Type: MapTypeSymbol or SetTypeSymbol } collection]):
      {
        var length = LengthOf(collection.Ir);
        Release(collection);
        return new V(length, TypeSymbol.Int);
      }
      case ("std.maps.entries" or "std.sets.to_list", [{ Type: MapTypeSymbol or SetTypeSymbol } tree]):
      {
        var list = TreeList(tree);
        Release(tree);
        return list;
      }

      // sets
      case ("Set" or "std.sets.from_list", [{ Type: ListTypeSymbol list } items]):
      {
        EnsureKeys(items, span);
        var set = Temp();
        Emit($"{set} = call ptr @fors_tree_from_list(ptr {items.Ir}, ptr {Desc(list.Element)}, " +
             $"ptr {SlotKeyCompare(list.Element)})");
        CheckFailing();
        Release(items);
        return new V(set, new SetTypeSymbol(list.Element));
      }
      case ("push", [{ Type: SetTypeSymbol type } set, var item]):
        EnsureKey(item, span);
        return TreeSet(set, Coerce(item, type.Element, span), replace: false);
      case ("std.sets.union" or "std.sets.intersection" or "std.sets.difference" or "std.sets.is_subset",
        [{ Type: SetTypeSymbol type } set, var given]):
      {
        var other = Coerce(given, type, span);
        var compare = SlotKeyCompare(type.Element);
        var result = Temp();
        Emit(name switch
        {
          "std.sets.union" => $"{result} = call ptr @fors_tree_union(ptr {set.Ir}, ptr {other.Ir}, ptr {compare})",
          "std.sets.is_subset" =>
            $"{result} = call zeroext i1 @fors_tree_is_subset(ptr {set.Ir}, ptr {other.Ir}, ptr {compare})",
          _ => $"{result} = call ptr @fors_tree_filter(ptr {set.Ir}, ptr {other.Ir}, ptr {compare}, " +
               $"i1 {(name == "std.sets.intersection" ? "1" : "0")})",
        });
        CheckFailing();
        Release(set);
        Release(other);
        return new V(result, name == "std.sets.is_subset" ? TypeSymbol.Bool : type);
      }
      case ("std.sets.min" or "std.sets.max", [{ Type: SetTypeSymbol } set]):
      {
        var item = Temp();
        Emit($"{item} = call ptr @fors_tree_{(name == "std.sets.min" ? "first" : "last")}(ptr {set.Ir})");
        return TreeItem(set, item, resultType, span);
      }

      // lists
      case ("has", [{ Type: ListTypeSymbol } list, var item]):
        return CallSystem("list_has", [list, item], TypeSymbol.Bool, span);
      case ("set", [{ Type: ListTypeSymbol type } list, var index, var item]) when index.Type == TypeSymbol.Int:
        return CallSystem("list_set", [list, index, item], type, span);
      case ("get_or", [{ Type: ListTypeSymbol listType } list, var index, var fallback]) when index.Type == TypeSymbol.Int:
        return OrFallback(ItemAt(list, listType, index.Ir, TypeSymbol.Optional(listType.Element), span), fallback,
          resultType ?? listType.Element, span);
      case ("get_or", [var range, var index, var fallback])
        when range.Type == TypeSymbol.Range && index.Type == TypeSymbol.Int:
        return OrFallback(RangeItem(range, index.Ir), fallback, resultType ?? TypeSymbol.Int, span);
      case ("slice", [{ Type: ListTypeSymbol type } list, var range]) when range.Type == TypeSymbol.Range:
      {
        var start = ExtractItem(range, 0);
        var end = ExtractItem(range, 1);
        var negative = Temp();
        Emit($"{negative} = icmp slt i64 {start.Ir}, 0");
        var fail = NewLabel("slice.fail");
        var ok = NewLabel("slice.ok");
        Terminate($"br i1 {negative}, label %{fail}, label %{ok}");
        StartBlock(fail);
        var message = Temp();
        var builder = Temp();
        Emit($"{builder} = call ptr @fors_builder_new()");
        WriteBytes(builder, "a slice can't start at ");
        Emit($"call void @fors_write_int(ptr {builder}, i64 {start.Ir})");
        WriteBytes(builder, " (positions count from 0)");
        Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
        FailWith(message, span, list);
        StartBlock(ok);
        // the list is taken over, so one nothing else holds is cut in place
        var sliced = Temp();
        Emit($"{sliced} = call ptr @fors_list_slice_owned(ptr {list.Ir}, i64 {start.Ir}, i64 {end.Ir}, " +
             $"ptr {Desc(type.Element)})");
        return new V(sliced, type);
      }
      case ("has", [var range, var number]) when range.Type == TypeSymbol.Range && number.Type == TypeSymbol.Int:
      {
        var start = ExtractItem(range, 0);
        var end = ExtractItem(range, 1);
        var above = Temp();
        Emit($"{above} = icmp sge i64 {number.Ir}, {start.Ir}");
        var below = Temp();
        Emit($"{below} = icmp slt i64 {number.Ir}, {end.Ir}");
        var inside = Temp();
        Emit($"{inside} = and i1 {above}, {below}");
        return new V(inside, TypeSymbol.Bool);
      }

      // in the runtime, through the items' compare (in place when nothing
      // else holds the list)
      case ("std.lists.sort", [{ Type: ListTypeSymbol type } list]):
      {
        var sorted = Temp();
        Emit($"{sorted} = call ptr @fors_list_sort_owned(ptr {list.Ir}, ptr {Desc(type.Element)})");
        CheckFailing(new V(sorted, type));
        return new V(sorted, type);
      }
      case ("std.lists.min" or "std.lists.max", [{ Type: ListTypeSymbol } list]):
        return CallSystem($"list_{name[(name.LastIndexOf('.') + 1)..]}", [list], resultType, span);

      // what the standard library's functions use
      case ("std.system.item", [{ Type: ListTypeSymbol type } list, var index]):
      {
        var item = LoadItem(ItemAddress(list.Ir, index.Ir, type.Element), type.Element);
        Release(list);
        return item;
      }
      case ("compare" or "std.system.compare" or "std.system.key_compare", [var left, var right]):
      {
        var other = Coerce(right, left.Type, span);
        var order = name == "std.system.key_compare" ? KeyCompare(left, other) : Compare(left, other);
        Release(left);
        Release(other);
        return new V(order, TypeSymbol.Int);
      }
      case ("std.system.fail", [var message]):
        FailWith(message.Ir, span);
        return V.Never;
      // std.panics.resume: the runtime finds the file's number by its name
      case ("std.system.resume", [var message, var file, var line, var column]):
        Emit($"call void @fors_resume(ptr {message.Ir}, ptr {file.Ir}, i64 {line.Ir}, i64 {column.Ir})");
        AfterFail([]);
        return V.Never;
      case ("todo", [var message]):
      {
        var builder = Temp();
        Emit($"{builder} = call ptr @fors_builder_new()");
        WriteBytes(builder, "not implemented yet: ");
        Emit($"call void @fors_write_text(ptr {builder}, ptr {message.Ir})");
        var text = Temp();
        Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
        FailWith(text, span, message);
        return V.Never;
      }
      // a Result: its Ok's value, or the message and the error after it
      case ("expect", [var result, var message]) when IsResult(result.Type):
        return Branch(IsOk(result), resultType ?? ((EnumTypeSymbol)result.Type).TypeArguments[0], () =>
        {
          Release(message);
          return CaseValue(result, 0);
        }, () =>
        {
          var builder = Temp();
          Emit($"{builder} = call ptr @fors_builder_new()");
          Emit($"call void @fors_write_text(ptr {builder}, ptr {message.Ir})");
          WriteBytes(builder, ": ");
          var error = CaseValue(result, 1);
          if (error.Type == TypeSymbol.String)
          {
            Emit($"call void @fors_write_text(ptr {builder}, ptr {error.Ir})");
          }
          else
          {
            Write(builder, error);
          }

          Release(error);
          var text = Temp();
          Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
          FailWith(text, span, message);
          return V.Never;
        }, span);
      case ("expect", [{ Type: OptionalTypeSymbol } value, var message]):
        return Branch(IsPresent(value), resultType ?? Unwrap(value).Type, () =>
        {
          Release(message);
          return Unwrap(value);
        }, () =>
        {
          FailWith(message.Ir, span);
          return V.Never;
        }, span);
      // a value that can only be none (an item of a list nothing types)
      case ("expect", [var value, var message]) when IsVoid(value.Type) || value.Type == TypeSymbol.Unknown:
        Discard(value);
        FailWith(message.Ir, span);
        return V.Never;
    }

    return null;
  }

  // An optional's value, or the fallback (already worked out) when none;
  // the one not given is released.
  private V OrFallback(V optional, V fallback, TypeSymbol type, Span span) =>
    optional.Type is not OptionalTypeSymbol
      // none (an item of a type nothing told)
      ? Coerce(fallback, type, span)
      : Branch(IsPresent(optional), type, () =>
    {
      Release(fallback);
      return Unwrap(optional);
    }, () => fallback, span);

  // Whether a find gave an index (an item there) rather than a place.
  private V Found(V index)
  {
    var found = Temp();
    Emit($"{found} = icmp sge i64 {index.Ir}, 0");
    return new V(found, TypeSymbol.Bool);
  }

  // A runtime error with a message the program made.
  private void FailWith(string text, Span span, params V[] holding)
  {
    var (file, line, column, endLine, endColumn) = ErrorPosition(span);
    Emit($"call void @fors_fail_text(ptr {text}, i64 {file}, i64 {line}, i64 {column}, i64 {endLine}, " +
         $"i64 {endColumn})");
    AfterFail(holding);
  }
}

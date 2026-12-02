using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Maps, sets and the natives the standard library's own functions lean on.
// A map is held as its entries in key order and a set as its items in
// order, lists underneath (Underlying); what is done to them is written in
// Fors, in std.system (map_find, map_set, set_add, …), compiled into the
// program as any standard function is.
internal sealed partial class LlvmEmitter
{
  // `["a": 1, "b": 2]`: from an empty list, each entry set in its place.
  private V EmitMap(MapLiteralExpression e)
  {
    if (TypeOf(e) is not MapTypeSymbol type)
    {
      return Unsupported("this map", e.Span);
    }

    var entries = (ListTypeSymbol)Underlying(type);
    var empty = Temp();
    Emit($"{empty} = call ptr @fors_list_new(ptr {Desc(entries.Element)}, i64 0)");
    var map = new V(empty, entries);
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
        EnsureNewKey(map, key, entries, e.Span);
      }

      map = CallSystem("map_set", [map, key, value], entries, entry.Span);
    }

    return map with { Type = type };
  }

  // A key a map literal already holds is a runtime error, as on the VM,
  // naming the key written first.
  private void EnsureNewKey(V map, V key, ListTypeSymbol entries, Span span)
  {
    Retain(map);
    Retain(key);
    var at = CallSystem("map_find", [map, key], TypeSymbol.Int, span);
    FailWithIf(Found(at).Ir, b =>
    {
      WriteBytes(b, "duplicate key ");
      var entry = LoadItem(ItemAddress(map.Ir, at.Ir, entries.Element), entries.Element);
      Write(b, ExtractItem(entry, 0));
      WriteBytes(b, " in map literal");
    }, span);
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

  // A map or set as the list it is held as.
  private static V AsList(V value) => value with { Type = Underlying(value.Type) };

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
        return CallSystem("map_get", [AsList(map), key], resultType, span);
      case ("get_or", [{ Type: MapTypeSymbol map } entries, var key, var fallback]):
        return OrFallback(CallSystem("map_get", [AsList(entries), key], TypeSymbol.Optional(map.Value), span),
          fallback, resultType ?? map.Value, span);
      case ("has", [{ Type: MapTypeSymbol } map, var key]):
        return Found(CallSystem("map_find", [AsList(map), key], TypeSymbol.Int, span));
      case ("set", [{ Type: MapTypeSymbol type } map, var key, var value]):
        EnsureKey(key, span);
        return CallSystem("map_set", [AsList(map), key, value], Underlying(type), span) with { Type = type };
      case ("remove", [{ Type: MapTypeSymbol type } map, var key]):
        return CallSystem("map_remove", [AsList(map), key], Underlying(type), span) with { Type = type };
      case ("length", [{ Type: MapTypeSymbol or SetTypeSymbol } collection]):
      {
        var length = LengthOf(collection.Ir);
        Release(collection);
        return new V(length, TypeSymbol.Int);
      }
      case ("std.maps.entries", [{ Type: MapTypeSymbol } map]):
        return AsList(map);

      // sets
      case ("Set" or "std.sets.from_list", [{ Type: ListTypeSymbol list } items]):
      {
        var type = new SetTypeSymbol(list.Element);
        EnsureKeys(items, span);
        return CallSystem("set_from_list", [items], Underlying(type), span) with { Type = type };
      }
      case ("std.sets.to_list", [{ Type: SetTypeSymbol } set]):
        return AsList(set);
      case ("has", [{ Type: SetTypeSymbol } set, var item]):
        return Found(CallSystem("set_find", [AsList(set), item], TypeSymbol.Int, span));
      case ("push", [{ Type: SetTypeSymbol type } set, var item]):
        EnsureKey(item, span);
        return CallSystem("set_add", [AsList(set), item], Underlying(type), span) with { Type = type };
      case ("remove", [{ Type: SetTypeSymbol type } set, var item]):
        return CallSystem("set_remove", [AsList(set), item], Underlying(type), span) with { Type = type };
      case ("std.sets.union" or "std.sets.intersection" or "std.sets.difference",
        [{ Type: SetTypeSymbol type } set, var other]):
        return CallSystem($"set_{name[(name.LastIndexOf('.') + 1)..]}", [AsList(set), AsList(other)], Underlying(type),
          span) with { Type = type };
      case ("std.sets.is_subset", [{ Type: SetTypeSymbol } set, var other]):
        return CallSystem("set_is_subset", [AsList(set), AsList(other)], TypeSymbol.Bool, span);
      case ("std.sets.min", [{ Type: SetTypeSymbol type } set]):
        return ItemAt(AsList(set), (ListTypeSymbol)Underlying(type), "0", resultType, span);
      case ("std.sets.max", [{ Type: SetTypeSymbol type } set]):
      {
        var length = LengthOf(set.Ir);
        var index = Temp();
        Emit($"{index} = sub i64 {length}, 1");
        return ItemAt(AsList(set), (ListTypeSymbol)Underlying(type), index, resultType, span);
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

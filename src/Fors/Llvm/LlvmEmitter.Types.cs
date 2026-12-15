using System.Globalization;
using System.Text;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// How a value of each type is held, how it is converted where another type
// is wanted, and the small functions written once per type for what depends
// on it: retaining and releasing what it holds, `==`, ordering, and writing
// it as text. A container's items are handled by the runtime through a
// descriptor of their type (`@desc.<id>`), whose functions take the address of
// a value.
internal sealed partial class LlvmEmitter
{
  private readonly Dictionary<TypeSymbol, string> _typeIds = [];
  private readonly Dictionary<TypeSymbol, string> _typeKeys = [];
  private readonly Dictionary<string, TypeSymbol> _keyedTypes = [];
  private readonly HashSet<string> _made = [];
  private readonly StringBuilder _typeDefinitions = new();
  private readonly StringBuilder _helpers = new();

  // A type's part of the names of what is written for it (`@desc.<id>`,
  // `@release.<id>`): a token of its key, the same in every build.
  private string TypeId(TypeSymbol type)
  {
    if (!_typeIds.TryGetValue(type, out var id))
    {
      id = Token($"type {TypeKey(type)}");
      _typeIds[type] = id;
    }

    return id;
  }

  // A type written out, a struct or an enum with the file it is declared
  // in (two modules may each have a Point); two types written alike (two
  // structs of one name in one file) each a number of their own.
  private string TypeKey(TypeSymbol type)
  {
    if (_typeKeys.TryGetValue(type, out var key))
    {
      return key;
    }

    string Arguments(IEnumerable<TypeSymbol> types) => string.Join(", ", types.Select(TypeKey));
    string Declared(Span span) => $"{span.Start.File}#{span.Start.Derived}";
    key = type switch
    {
      StructTypeSymbol s => $"struct {s.Name} {Declared(s.Declaration.Span)}[{Arguments(s.TypeArguments)}]",
      EnumTypeSymbol e => $"enum {e.Name} {Declared(e.Definition.Declaration.Span)}[{Arguments(e.TypeArguments)}]",
      ListTypeSymbol l => $"[{TypeKey(l.Element)}]",
      SetTypeSymbol s => $"set[{TypeKey(s.Element)}]",
      MapTypeSymbol m => $"[{TypeKey(m.Key)}: {TypeKey(m.Value)}]",
      OptionalTypeSymbol o => $"{TypeKey(o.Inner)}?",
      TupleTypeSymbol t => $"({Arguments(t.Elements)})",
      FunctionTypeSymbol f => $"fn({Arguments(f.Parameters)}): {TypeKey(f.ReturnType)}",
      _ => $"{type.GetType().Name} {type}",
    };
    var written = key;
    for (var n = 1; _keyedTypes.TryGetValue(key, out var other) && other != type; n++)
    {
      key = $"{written}#{n}";
    }

    _keyedTypes[key] = type;
    _typeKeys[type] = key;
    return key;
  }

  // How values are held

  private static bool IsVoid(TypeSymbol type) =>
    type == TypeSymbol.None || type == TypeSymbol.Unknown || type == TypeSymbol.Never
    || type is OptionalTypeSymbol o && IsVoid(o.Inner);

  // Held by a pointer to a block of their own.
  private static bool IsPointer(TypeSymbol type) =>
    type == TypeSymbol.String || type == TypeSymbol.Bytes || type == TypeSymbol.Handle
    || type is ListTypeSymbol or StructTypeSymbol or EnumTypeSymbol or FunctionTypeSymbol or MapTypeSymbol
      or SetTypeSymbol;

  // A map is held as its entries in key order, a set as its items in order:
  // lists underneath.
  private static TypeSymbol Underlying(TypeSymbol type) => type switch
  {
    MapTypeSymbol map => new ListTypeSymbol(new TupleTypeSymbol([map.Key, map.Value])),
    SetTypeSymbol set => new ListTypeSymbol(set.Element),
    _ => type,
  };

  // Holding something reference counted.
  private static bool IsCounted(TypeSymbol type) => type switch
  {
    _ when IsPointer(type) => true,
    TupleTypeSymbol t => t.Elements.Any(IsCounted),
    OptionalTypeSymbol o => IsCounted(o.Inner),
    _ => false,
  };

  private static bool HasUnknown(TypeSymbol type) => type switch
  {
    _ when type == TypeSymbol.Unknown => true,
    ListTypeSymbol t => HasUnknown(t.Element),
    SetTypeSymbol t => HasUnknown(t.Element),
    MapTypeSymbol t => HasUnknown(t.Key) || HasUnknown(t.Value),
    OptionalTypeSymbol t => HasUnknown(t.Inner),
    TupleTypeSymbol t => t.Elements.Any(HasUnknown),
    FunctionTypeSymbol t => t.Parameters.Any(HasUnknown) || HasUnknown(t.ReturnType),
    _ => false,
  };

  private string Ir(TypeSymbol type) => type switch
  {
    _ when type == TypeSymbol.Int => "i64",
    _ when type == TypeSymbol.Float => "double",
    _ when type == TypeSymbol.Range => "{ i64, i64 }",
    _ when IsPointer(type) => "ptr",
    TupleTypeSymbol t => $"{{ {string.Join(", ", t.Elements.Select(Ir))} }}",
    OptionalTypeSymbol o when IsVoid(o.Inner) => "i1",
    OptionalTypeSymbol o when IsPointer(o.Inner) => "ptr",
    OptionalTypeSymbol o => $"{{ i1, {Ir(o.Inner)} }}",
    _ => "i1",
  };

  private string ReturnIr(TypeSymbol type) => IsVoid(type) ? "void" : Ir(type);

  private string Zero(TypeSymbol type) => Ir(type) switch
  {
    "i64" => "0",
    "double" => "0.0",
    "i1" => "false",
    "ptr" => "null",
    _ => "zeroinitializer",
  };

  // The size and alignment LLVM gives a value of the type in memory.
  private (int Size, int Align) Layout(TypeSymbol type) => type switch
  {
    _ when Ir(type) == "i1" => (1, 1),
    TupleTypeSymbol t => Layout(t.Elements),
    _ when type == TypeSymbol.Range => (16, 8),
    OptionalTypeSymbol o when !IsPointer(o.Inner) => Layout([TypeSymbol.Bool, o.Inner]),
    _ when Ir(type) == "ptr" => (PointerSize, PointerSize),
    _ => (8, 8),
  };

  // A C struct's layout: each field at the next offset its alignment allows.
  private (int Size, int Align) Layout(IEnumerable<TypeSymbol> fields)
  {
    var size = 0;
    var align = 1;
    foreach (var field in fields)
    {
      var (fieldSize, fieldAlign) = Layout(field);
      size = (size + fieldAlign - 1) / fieldAlign * fieldAlign + fieldSize;
      align = Math.Max(align, fieldAlign);
    }

    return ((size + align - 1) / align * align, align);
  }

  // Conversions

  // The value as the type wanted, which the checker said it fits: an int
  // into an int?, an optional read where it was narrowed, an empty list into
  // a list of something.
  private V Coerce(V value, TypeSymbol to, Span span)
  {
    if (IsDead(value))
    {
      return V.Never;
    }

    var from = value.Type;

    // native code can't hold a value as unknown (a variable declared
    // `: unknown` on purpose): the VM runs such a program
    if (to == TypeSymbol.Unknown && from != TypeSymbol.Unknown && !IsUnknownOptional(from))
    {
      Discard(value);
      return Unsupported($"this {from} as unknown", span);
    }

    if (from == to || Compatible(from, to))
    {
      // the type that tells more, when only one has unknowns in it
      return value with { Type = HasUnknown(to) && !HasUnknown(from) && to != TypeSymbol.Unknown ? from : to };
    }

    // a range given where a list is wanted: the list of its ints
    if (from == TypeSymbol.Range && to is ListTypeSymbol { Element: var element } && element == TypeSymbol.Int)
    {
      var start = Temp();
      Emit($"{start} = extractvalue {{ i64, i64 }} {value.Ir}, 0");
      var end = Temp();
      Emit($"{end} = extractvalue {{ i64, i64 }} {value.Ir}, 1");
      var list = Temp();
      Emit($"{list} = call ptr @fors_list_of_range(ptr {Desc(TypeSymbol.Int)}, i64 {start}, i64 {end})");
      return new V(list, to);
    }

    if (IsVoid(to) && IsVoid(from))
    {
      return new V("false", to);
    }

    if (to is OptionalTypeSymbol optional)
    {
      if (IsVoid(from))
      {
        return new V(Zero(to), to);
      }

      if (from is OptionalTypeSymbol inner)
      {
        // an optional of one type as an optional of another: each case
        return MapOptional(value, inner, optional, span);
      }

      return Wrap(Coerce(value, optional.Inner, span), optional);
    }

    if (from is OptionalTypeSymbol narrowed)
    {
      return Coerce(Unwrap(value), to, span) is var unwrapped && narrowed.Inner == to ? unwrapped : unwrapped;
    }

    if (from is TupleTypeSymbol fromTuple && to is TupleTypeSymbol toTuple
                                         && fromTuple.Elements.Count == toTuple.Elements.Count)
    {
      var result = Zero(to);
      for (var i = 0; i < toTuple.Elements.Count; i++)
      {
        var item = Coerce(ExtractItem(value, i), toTuple.Elements[i], span);
        var next = Temp();
        Emit($"{next} = insertvalue {Ir(to)} {result}, {Ir(toTuple.Elements[i])} {item.Ir}, {i}");
        result = next;
      }

      return new V(result, to);
    }

    // a function as one of another type (`fn(v: int?) { v }` where an
    // `fn(none): int?` goes): a block of its own around it, whose code
    // converts what it is given and what it gives
    if (from is FunctionTypeSymbol fromFunction && to is FunctionTypeSymbol toFunction
        && fromFunction.Parameters.Count == toFunction.Parameters.Count
        && !HasUnknown(fromFunction) && !HasUnknown(toFunction))
    {
      return ConvertFunction(value, fromFunction, toFunction, span);
    }

    // an enum value as one of the same enum with other type arguments
    // (`Ok(none)` where a `Result[Request?, string]` goes): the same case,
    // each of its values converted
    if (from is EnumTypeSymbol fromEnum && to is EnumTypeSymbol toEnum
        && ReferenceEquals(fromEnum.Definition, toEnum.Definition) && !HasUnknown(to))
    {
      var converted = Temp();
      Emit($"{converted} = call ptr {ConvertEnum(fromEnum, toEnum, span)}(ptr {value.Ir})");
      Release(value);
      return new V(converted, to);
    }

    // a list, map or set of one type as one of another (`[1]` as an `[int?]`
    // beside `[1, none]`): a new one, each item converted; maps and sets
    // are held as lists, their order unchanged by converting
    if (Underlying(from) is ListTypeSymbol fromList && Underlying(to) is ListTypeSymbol toList
        && !HasUnknown(toList.Element)
        && (from, to) is (ListTypeSymbol, ListTypeSymbol) or (MapTypeSymbol, MapTypeSymbol) or (SetTypeSymbol, SetTypeSymbol))
    {
      // a map's or a set's items as a list, converted, then a tree again
      var items = from is ListTypeSymbol ? value : TreeList(value);
      var converted = Temp();
      Emit($"{converted} = call ptr {ConvertList(fromList, toList, span)}(ptr {items.Ir})");
      Release(value);
      if (from is ListTypeSymbol)
      {
        return new V(converted, to);
      }

      Release(items);
      return TreeOfSorted(new V(converted, toList), to);
    }

    Discard(value);
    return Unsupported($"this {from} as {to}", span);
  }

  // An optional of a type nothing tells (`[] >> get(0)`), which is as
  // unknown as unknown itself.
  private static bool IsUnknownOptional(TypeSymbol type) =>
    type is OptionalTypeSymbol optional && optional.Inner == TypeSymbol.Unknown;

  // A function making the same case of the other enum type, each value
  // converted; a case whose values' types nothing tells holds none, so
  // never comes.
  private string ConvertEnum(EnumTypeSymbol from, EnumTypeSymbol to, Span span) =>
    Helper($"convert.{TypeId(from)}", to, "ptr", "ptr %a", () =>
    {
      var value = new V("%a", from);
      var tag = CaseOf(value);
      var cases = from.Definition.Cases;
      var labels = cases.Select(c => NewLabel($"case.{c.Index}")).ToList();
      var other = NewLabel("other");
      Terminate($"switch i64 {tag}, label %{other} [{string.Join(" ", cases.Select((c, i) => $"i64 {c.Index}, label %{labels[i]}"))}]");
      for (var i = 0; i < cases.Count; i++)
      {
        StartBlock(labels[i]);
        var info = cases[i];
        var fromTypes = from.ValueTypes(info);
        if (fromTypes.Any(HasUnknown))
        {
          Terminate("unreachable");
          continue;
        }

        if (fromTypes.Count == 0)
        {
          Terminate($"ret ptr {CaseConstant(to, info).Ir}");
          continue;
        }

        var toTypes = to.ValueTypes(info);
        var values = fromTypes.Select((_, at) => Coerce(LoadCaseValue(value, from, info, at), toTypes[at], span)).ToList();
        Terminate($"ret ptr {MakeCase(to, info, values).Ir}");
      }

      StartBlock(other);
      Terminate("unreachable");
    });

  // A function making a new list of each item of one converted.
  private string ConvertList(ListTypeSymbol from, ListTypeSymbol to, Span span) =>
    Helper($"convert.{TypeId(from)}", to, "ptr", "ptr %a", () =>
    {
      // items of a type nothing tells don't exist: such a list is empty
      if (from.Element == TypeSymbol.Unknown)
      {
        var empty = Temp();
        Emit($"{empty} = call ptr @fors_list_new(ptr {Desc(to.Element)}, i64 0)");
        Terminate($"ret ptr {empty}");
        return;
      }

      var length = LengthOf("%a");
      var list = Temp();
      Emit($"{list} = call ptr @fors_list_new(ptr {Desc(to.Element)}, i64 {length})");
      var counter = "%i";
      _f.Allocas.Append("  %i = alloca i64\n");
      Emit($"store i64 0, ptr {counter}");
      var test = NewLabel("convert.test");
      var body = NewLabel("convert.body");
      var done = NewLabel("convert.done");
      Terminate($"br label %{test}");
      StartBlock(test);
      var index = Temp();
      Emit($"{index} = load i64, ptr {counter}");
      var more = Temp();
      Emit($"{more} = icmp slt i64 {index}, {length}");
      Terminate($"br i1 {more}, label %{body}, label %{done}");
      StartBlock(body);
      var item = LoadItem(ItemAddress("%a", index, from.Element), from.Element);
      var converted = Coerce(item, to.Element, span);
      Emit($"store {Ir(to.Element)} {converted.Ir}, ptr {ItemAddress(list, index, to.Element)}");
      var next = Temp();
      Emit($"{next} = add i64 {index}, 1");
      Emit($"store i64 {next}, ptr {counter}");
      Terminate($"br label %{test}");
      StartBlock(done);
      Terminate($"ret ptr {list}");
    });

  // Whether values of the two types are held alike, so one serves as the
  // other unchanged: the same type, or one whose unknowns (an empty list's
  // items) the other says.
  private bool Compatible(TypeSymbol a, TypeSymbol b)
  {
    if (a == b || a == TypeSymbol.Unknown || b == TypeSymbol.Unknown)
    {
      return Ir(a) == Ir(b) || a == TypeSymbol.Unknown && IsPointer(b) || b == TypeSymbol.Unknown && IsPointer(a);
    }

    // a pointer and its optional are the same pointer
    if (a is OptionalTypeSymbol oa && IsPointer(oa.Inner))
    {
      return Compatible(oa.Inner, b is OptionalTypeSymbol ob1 && IsPointer(ob1.Inner) ? ob1.Inner : b);
    }

    if (b is OptionalTypeSymbol ob && IsPointer(ob.Inner))
    {
      return Compatible(a, ob.Inner);
    }

    return (a, b) switch
    {
      (ListTypeSymbol x, ListTypeSymbol y) => Compatible(x.Element, y.Element),
      (SetTypeSymbol x, SetTypeSymbol y) => Compatible(x.Element, y.Element),
      (MapTypeSymbol x, MapTypeSymbol y) => Compatible(x.Key, y.Key) && Compatible(x.Value, y.Value),
      (OptionalTypeSymbol x, OptionalTypeSymbol y) => Compatible(x.Inner, y.Inner),
      (TupleTypeSymbol x, TupleTypeSymbol y) =>
        x.Elements.Count == y.Elements.Count && x.Elements.Zip(y.Elements).All(p => Compatible(p.First, p.Second)),
      (StructTypeSymbol x, StructTypeSymbol y) => ReferenceEquals(x.Definition.Declaration, y.Definition.Declaration)
                                                  && x.TypeArguments.Zip(y.TypeArguments)
                                                    .All(p => CompatibleArgument(p.First, p.Second)),
      (EnumTypeSymbol x, EnumTypeSymbol y) => ReferenceEquals(x.Definition.Declaration, y.Definition.Declaration)
                                              && x.TypeArguments.Zip(y.TypeArguments)
                                                .All(p => CompatibleArgument(p.First, p.Second)),
      // a function is its block whatever its types, and where one side
      // doesn't tell them (a name the checker typed without context, `(show)`)
      // the other's are the ones it is called with
      (FunctionTypeSymbol x, FunctionTypeSymbol y) =>
        x.Parameters.Count == y.Parameters.Count
        && x.Parameters.Append(x.ReturnType).Zip(y.Parameters.Append(y.ReturnType))
          .All(p => CompatibleArgument(p.First, p.Second)),
      _ => false,
    };
  }

  // A type argument nothing told the checker (the T of an `Err("x")`) holds
  // no value in the block, so the block is the same whatever it is.
  private bool CompatibleArgument(TypeSymbol a, TypeSymbol b) =>
    a == TypeSymbol.Unknown || b == TypeSymbol.Unknown || Compatible(a, b);

  private V MapOptional(V value, OptionalTypeSymbol from, OptionalTypeSymbol to, Span span)
  {
    var present = IsPresent(value);
    var some = NewLabel("opt.some");
    var none = NewLabel("opt.none");
    var end = NewLabel("opt.end");
    Terminate($"br i1 {present}, label %{some}, label %{none}");
    StartBlock(some);
    var converted = Wrap(Coerce(Unwrap(value), to.Inner, span), to);
    var someEnd = _f.Label;
    StartBlock(none, jumpTo: end);
    StartBlock(end);
    var result = Temp();
    Emit($"{result} = phi {Ir(to)} [ {converted.Ir}, %{someEnd} ], [ {Zero(to)}, %{none} ]");
    return new V(result, to);
  }

  // A value as an optional that has it.
  private V Wrap(V value, OptionalTypeSymbol optional)
  {
    if (IsDead(value))
    {
      return V.Never;
    }

    if (IsVoid(optional.Inner))
    {
      return new V("true", optional);
    }

    if (IsPointer(optional.Inner))
    {
      return value with { Type = optional };
    }

    var type = Ir(optional);
    var flagged = Temp();
    Emit($"{flagged} = insertvalue {type} zeroinitializer, i1 true, 0");
    var wrapped = Temp();
    Emit($"{wrapped} = insertvalue {type} {flagged}, {Ir(optional.Inner)} {value.Ir}, 1");
    return new V(wrapped, optional);
  }

  // An optional's value, which the caller knows is there.
  private V Unwrap(V value)
  {
    // a T? whose T is none is just none (generic code copied for none),
    // which is never present, so this is only reached in code that never runs
    if (value.Type is not OptionalTypeSymbol { Inner: var inner })
    {
      return value;
    }

    if (IsVoid(inner))
    {
      return new V("false", inner);
    }

    if (IsPointer(inner))
    {
      return value with { Type = inner };
    }

    var unwrapped = Temp();
    Emit($"{unwrapped} = extractvalue {Ir(value.Type)} {value.Ir}, 1");
    return new V(unwrapped, inner);
  }

  // Whether an optional has a value.
  private string IsPresent(V value)
  {
    // none itself, or a value of a type nothing told, which only none is
    if (value.Type is not OptionalTypeSymbol { Inner: var inner })
    {
      return IsVoid(value.Type) ? "false" : "true";
    }

    var present = Temp();
    if (IsVoid(inner))
    {
      return value.Ir;
    }

    Emit(IsPointer(inner)
      ? $"{present} = icmp ne ptr {value.Ir}, null"
      : $"{present} = extractvalue {Ir(value.Type)} {value.Ir}, 0");
    return present;
  }

  // A tuple's (or a range's) item, borrowed from the tuple.
  private V ExtractItem(V tuple, int index)
  {
    var type = tuple.Type is TupleTypeSymbol t ? t.Elements[index] : TypeSymbol.Int;
    var item = Temp();
    Emit($"{item} = extractvalue {Ir(tuple.Type)} {tuple.Ir}, {index}");
    return new V(item, type);
  }

  // Reference counting

  private void Retain(V value)
  {
    var type = value.Type;
    if (!IsCounted(type) || value.Ir.StartsWith("@text.", StringComparison.Ordinal) || value.Ir == "null")
    {
      return;
    }

    if (Stripped(type) is MapTypeSymbol or SetTypeSymbol)
    {
      Emit($"call void @fors_tree_retain(ptr {value.Ir})");
      return;
    }

    switch (Underlying(Stripped(type)))
    {
      // bytes have text's block
      case var t when t == TypeSymbol.String || t == TypeSymbol.Bytes:
        Emit($"call void @fors_text_retain(ptr {value.Ir})");
        return;
      case ListTypeSymbol:
        Emit($"call void @fors_list_retain(ptr {value.Ir})");
        return;
      case StructTypeSymbol or EnumTypeSymbol or FunctionTypeSymbol:
        Emit($"call void @fors_object_retain(ptr {value.Ir})");
        return;
      case var t when t == TypeSymbol.Handle:
        Emit($"call void @fors_handle_retain(ptr {value.Ir})");
        return;
    }

    var name = Helper("retain", type, "void", $"{Ir(type)} %v", () =>
    {
      var v = new V("%v", type);
      ForEachPart(v, Retain);
      Terminate("ret void");
    });
    Emit($"call void {name}({Ir(type)} {value.Ir})");
  }

  private void Release(V value)
  {
    var type = value.Type;
    if (!IsCounted(type) || value.Ir.StartsWith("@text.", StringComparison.Ordinal) || value.Ir == "null")
    {
      return;
    }

    if (Stripped(type) is MapTypeSymbol or SetTypeSymbol)
    {
      Emit($"call void @fors_tree_release(ptr {value.Ir})");
      return;
    }

    switch (Underlying(Stripped(type)))
    {
      case var t when t == TypeSymbol.String || t == TypeSymbol.Bytes:
        Emit($"call void @fors_text_release(ptr {value.Ir})");
        return;
      case ListTypeSymbol:
        Emit($"call void @fors_list_release(ptr {value.Ir})");
        return;
      case StructTypeSymbol s:
        Emit($"call void {ReleaseObject(s)}(ptr {value.Ir})");
        return;
      case EnumTypeSymbol e:
        Emit($"call void {ReleaseObject(e)}(ptr {value.Ir})");
        return;
      case FunctionTypeSymbol:
        Emit($"call void {ReleaseClosure()}(ptr {value.Ir})");
        return;
      case var t when t == TypeSymbol.Handle:
        Emit($"call void @fors_handle_release(ptr {value.Ir})");
        return;
    }

    var name = Helper("release", type, "void", $"{Ir(type)} %v", () =>
    {
      var v = new V("%v", type);
      ForEachPart(v, Release);
      Terminate("ret void");
    });
    Emit($"call void {name}({Ir(type)} {value.Ir})");
  }

  // A pointer type's optional is held as the pointer itself.
  private static TypeSymbol Stripped(TypeSymbol type) =>
    type is OptionalTypeSymbol o && IsPointer(o.Inner) ? o.Inner : type;

  // Calls `use` on each counted part of a tuple or an optional held by
  // value (an optional's value only when it has one).
  private void ForEachPart(V value, Action<V> use)
  {
    switch (value.Type)
    {
      case TupleTypeSymbol tuple:
        for (var i = 0; i < tuple.Elements.Count; i++)
        {
          if (IsCounted(tuple.Elements[i]))
          {
            use(ExtractItem(value, i));
          }
        }

        break;
      case OptionalTypeSymbol:
      {
        var present = IsPresent(value);
        var some = NewLabel("some");
        var end = NewLabel("end");
        Terminate($"br i1 {present}, label %{some}, label %{end}");
        StartBlock(some);
        use(Unwrap(value));
        StartBlock(end);
        break;
      }
    }
  }

  // The function releasing a struct or an enum value: when the last
  // reference goes, what it holds goes, then its block.
  private string ReleaseObject(TypeSymbol type) =>
    Helper("release", type, "void", "ptr %o", () =>
    {
      var last = Temp();
      Emit($"{last} = call zeroext i1 @fors_object_release(ptr %o)");
      var free = NewLabel("free");
      var done = NewLabel("done");
      Terminate($"br i1 {last}, label %{free}, label %{done}");
      StartBlock(free);
      var o = new V("%o", type);
      if (type is StructTypeSymbol structType)
      {
        var fields = structType.Fields.ToList();
        for (var i = 0; i < fields.Count; i++)
        {
          if (IsCounted(fields[i].Type))
          {
            Release(LoadField(o, i, retain: false));
          }
        }

        Emit($"call void @fors_free(ptr %o, i64 {ObjectSize(structType)})");
      }
      else
      {
        var enumType = (EnumTypeSymbol)type;
        ForEachCase(o, enumType, (info, values) =>
        {
          for (var i = 0; i < values.Count; i++)
          {
            if (IsCounted(values[i]))
            {
              Release(LoadCaseValue(o, enumType, info, i, retain: false));
            }
          }
        });
        Emit($"call void @fors_free(ptr %o, i64 {ObjectSize(enumType)})");
      }

      Terminate($"br label %{done}");
      StartBlock(done);
      Terminate("ret void");
    });

  // Comparing

  // a == b, for two values of one type; neither is released.
  private string Equal(V a, V b)
  {
    var type = Underlying(a.Type);
    var result = Temp();
    if (a.Type is MapTypeSymbol or SetTypeSymbol)
    {
      Emit($"{result} = call zeroext i1 @fors_tree_equal(ptr {a.Ir}, ptr {b.Ir})");
      return result;
    }

    switch (type)
    {
      case var _ when IsVoid(type):
        return "true";
      case var _ when type == TypeSymbol.Int || type == TypeSymbol.Bool:
        Emit($"{result} = icmp eq {Ir(type)} {a.Ir}, {b.Ir}");
        return result;
      case var _ when type == TypeSymbol.String || type == TypeSymbol.Bytes:
        Emit($"{result} = call zeroext i1 @fors_text_equal(ptr {a.Ir}, ptr {b.Ir})");
        return result;
      case ListTypeSymbol:
        Emit($"{result} = call zeroext i1 @fors_list_equal(ptr {a.Ir}, ptr {b.Ir})");
        return result;
      case FunctionTypeSymbol:
      case var _ when type == TypeSymbol.Handle:
        // the same function, task, scope or channel
        Emit($"{result} = icmp eq ptr {a.Ir}, {b.Ir}");
        return result;
    }

    // as their order says, which for floats is the total order (nan equals
    // nan, -0.0 equals 0.0); anything else part by part
    if (type == TypeSymbol.Float)
    {
      var order = Compare(a, b);
      Emit($"{result} = icmp eq i64 {order}, 0");
      return result;
    }

    var name = Helper("equal", type, "i1", $"{Ir(type)} %a, {Ir(type)} %b", () =>
    {
      var equal = Temp();
      Emit($"{equal} = call i64 {CompareFunction(type, Comparison.Same)}({Ir(type)} %a, {Ir(type)} %b)");
      var zero = Temp();
      Emit($"{zero} = icmp eq i64 {equal}, 0");
      Terminate($"ret i1 {zero}");
    });
    Emit($"{result} = call i1 {name}({Ir(type)} {a.Ir}, {Ir(type)} {b.Ir})");
    return result;
  }

  // The order of two values of one type, -1, 0 or 1: ints and bools as
  // numbers, floats in their total order (-inf … inf, then nan), text by code
  // point, lists item by item, tuples and structs part by part, enum values
  // by case and then their values, and an optional's none after any value.
  private string Compare(V a, V b)
  {
    var type = Underlying(a.Type);
    var result = Temp();
    if (a.Type is MapTypeSymbol or SetTypeSymbol)
    {
      Emit($"{result} = call i64 @fors_tree_compare(ptr {a.Ir}, ptr {b.Ir})");
      CheckFailing();
      return result;
    }

    switch (type)
    {
      case var _ when IsVoid(type):
        return "0";
      case var _ when type == TypeSymbol.Int || type == TypeSymbol.Bool:
      {
        var signed = type == TypeSymbol.Int ? "s" : "u";
        var greater = Temp();
        Emit($"{greater} = icmp {signed}gt {Ir(type)} {a.Ir}, {b.Ir}");
        var less = Temp();
        Emit($"{less} = icmp {signed}lt {Ir(type)} {a.Ir}, {b.Ir}");
        var up = Temp();
        Emit($"{up} = zext i1 {greater} to i64");
        var down = Temp();
        Emit($"{down} = zext i1 {less} to i64");
        Emit($"{result} = sub i64 {up}, {down}");
        return result;
      }
      // byte by byte, which for text is the order of its code points
      case var _ when type == TypeSymbol.String || type == TypeSymbol.Bytes:
        Emit($"{result} = call i64 @fors_text_compare(ptr {a.Ir}, ptr {b.Ir})");
        return result;
      case ListTypeSymbol:
        Emit($"{result} = call i64 @fors_list_compare(ptr {a.Ir}, ptr {b.Ir})");
        CheckFailing();
        return result;
    }

    Emit($"{result} = call i64 {CompareFunction(type, Comparison.Order)}({Ir(type)} {a.Ir}, {Ir(type)} {b.Ir})");
    CheckFailing();
    return result;
  }

  // What a compare function gives: the order (`<`, sort), equality (0 when
  // equal, 1 when not: struct fields and enum values are compared by `==`,
  // which every type has, rather than ordered), or the order of map keys and
  // set items, which as on the VM is the order with a hand-written order's
  // ties broken by the fields, so keys it finds as large stay apart.
  private enum Comparison { Order, Same, Key }

  // The order of two map keys or set items (see Comparison.Key); the same
  // as Compare unless the type holds a value with a hand-written order.
  private string KeyCompare(V a, V b)
  {
    var type = Underlying(a.Type);
    if (!HoldsHandOrder(type, []))
    {
      return Compare(a, b);
    }

    var result = Temp();
    Emit($"{result} = call i64 {CompareFunction(type, Comparison.Key)}({Ir(type)} {a.Ir}, {Ir(type)} {b.Ir})");
    CheckFailing();
    return result;
  }

  private bool HoldsHandOrder(TypeSymbol type, HashSet<object> seen) => type switch
  {
    StructTypeSymbol or EnumTypeSymbol when HandOrder(type) is not null => true,
    TupleTypeSymbol t => t.Elements.Any(e => HoldsHandOrder(e, seen)),
    OptionalTypeSymbol t => HoldsHandOrder(t.Inner, seen),
    StructTypeSymbol t => seen.Add(t.Definition) && t.Fields.Any(f => HoldsHandOrder(f.Type, seen)),
    EnumTypeSymbol t => seen.Add(t.Definition)
                        && t.Definition.Cases.Any(c => t.ValueTypes(c).Any(v => HoldsHandOrder(v, seen))),
    _ => false,
  };

  // The function comparing two values of a type held by value or in a
  // block of its own, as `comparison` says.
  private string CompareFunction(TypeSymbol type, Comparison comparison) =>
    Helper(comparison switch { Comparison.Same => "same", Comparison.Key => "key", _ => "compare" }, type, "i64",
      $"{Ir(type)} %a, {Ir(type)} %b", () =>
    {
      var equality = comparison == Comparison.Same;
      var a = new V("%a", type);
      var b = new V("%b", type);
      if (type == TypeSymbol.Float)
      {
        CompareFloats();
        return;
      }

      switch (type)
      {
        case TupleTypeSymbol tuple:
          CompareParts(Enumerable.Range(0, tuple.Elements.Count)
            .Select(i => (Func<(V, V)>)(() => (ExtractItem(a, i), ExtractItem(b, i)))), comparison);
          return;
        case var _ when type == TypeSymbol.Range:
          CompareParts([() => (ExtractItem(a, 0), ExtractItem(b, 0)), () => (ExtractItem(a, 1), ExtractItem(b, 1))],
            comparison);
          return;
        case OptionalTypeSymbol:
        {
          // none after any value
          var aHas = IsPresent(a);
          var bHas = IsPresent(b);
          var both = NewLabel("both");
          var other = NewLabel("other");
          var both1 = Temp();
          Emit($"{both1} = and i1 {aHas}, {bHas}");
          Terminate($"br i1 {both1}, label %{both}, label %{other}");
          StartBlock(both);
          Terminate($"ret i64 {Order(Unwrap(a), Unwrap(b), comparison)}");
          StartBlock(other);
          var aBit = Temp();
          Emit($"{aBit} = zext i1 {aHas} to i64");
          var bBit = Temp();
          Emit($"{bBit} = zext i1 {bHas} to i64");
          var difference = Temp();
          Emit($"{difference} = sub i64 {bBit}, {aBit}");
          Terminate($"ret i64 {difference}");
          return;
        }
        case StructTypeSymbol or EnumTypeSymbol when !equality && HandOrder(type) is { } handOrder:
        {
          // the program's own order: its compare's sign
          // it owns what it is given, while the two here are only lent
          var function = Instance(handOrder, [type, type], TypeSymbol.Int);
          Retain(new V("%a", type));
          Retain(new V("%b", type));
          var order = Temp();
          Emit($"{order} = call i64 {function.Symbol}({Ir(type)} %a, {Ir(type)} %b)");
          if (comparison == Comparison.Order)
          {
            Terminate($"ret i64 {Sign(order)}");
            return;
          }

          // as a key: a tie is broken by the fields, below
          var tie = Temp();
          Emit($"{tie} = icmp eq i64 {order}, 0");
          var fields = NewLabel("fields");
          var decided = NewLabel("decided");
          Terminate($"br i1 {tie}, label %{fields}, label %{decided}");
          StartBlock(decided);
          Terminate($"ret i64 {Sign(order)}");
          StartBlock(fields);
          CompareStructurally(a, b, type, comparison);
          return;
        }
        case StructTypeSymbol or EnumTypeSymbol:
          CompareStructurally(a, b, type, comparison);
          return;
        default:
          Terminate("ret i64 0");
          return;
      }
    });

  // In a compare function: a struct field by field, an enum value by its
  // case and then its values.
  private void CompareStructurally(V a, V b, TypeSymbol type, Comparison comparison)
  {
    switch (type)
    {
      case StructTypeSymbol structType:
      {
        SameObject(a, b);
        var count = structType.Fields.Count();
        CompareParts(Enumerable.Range(0, count)
          .Select(i => (Func<(V, V)>)(() => (LoadField(a, i, retain: false), LoadField(b, i, retain: false)))),
          comparison);
        return;
      }
      case EnumTypeSymbol enumType:
      {
        SameObject(a, b);
        var aCase = CaseOf(a);
        var bCase = CaseOf(b);
        var sameCase = Temp();
        Emit($"{sameCase} = icmp eq i64 {aCase}, {bCase}");
        var values = NewLabel("values");
        var cases = NewLabel("cases");
        Terminate($"br i1 {sameCase}, label %{values}, label %{cases}");
        StartBlock(cases);
        Terminate($"ret i64 {Compare(new V(aCase, TypeSymbol.Int), new V(bCase, TypeSymbol.Int))}");
        StartBlock(values);
        ForEachCase(a, enumType, (info, valueTypes) =>
          CompareParts(Enumerable.Range(0, valueTypes.Count).Select(i => (Func<(V, V)>)(() =>
            (LoadCaseValue(a, enumType, info, i, retain: false), LoadCaseValue(b, enumType, info, i, retain: false)))),
            comparison, returnAtEnd: false));
        Terminate("ret i64 0");
        return;
      }
    }
  }

  // -1, 0 or 1 as the number is negative, zero or positive.
  private string Sign(string number)
  {
    var positive = Temp();
    Emit($"{positive} = icmp sgt i64 {number}, 0");
    var negative = Temp();
    Emit($"{negative} = icmp slt i64 {number}, 0");
    var up = Temp();
    Emit($"{up} = zext i1 {positive} to i64");
    var down = Temp();
    Emit($"{down} = zext i1 {negative} to i64");
    var sign = Temp();
    Emit($"{sign} = sub i64 {up}, {down}");
    return sign;
  }

  // In a compare function: the same block compares as equal at once.
  private void SameObject(V a, V b)
  {
    var same = Temp();
    Emit($"{same} = icmp eq ptr {a.Ir}, {b.Ir}");
    var equal = NewLabel("same");
    var differ = NewLabel("differ");
    Terminate($"br i1 {same}, label %{equal}, label %{differ}");
    StartBlock(equal);
    Terminate("ret i64 0");
    StartBlock(differ);
  }

  // In a compare function: each pair in turn, returning at the first that
  // differs (and 0 at the end, unless returnAtEnd is false).
  private void CompareParts(IEnumerable<Func<(V, V)>> pairs, Comparison comparison, bool returnAtEnd = true)
  {
    foreach (var pair in pairs)
    {
      var (x, y) = pair();
      var order = Order(x, y, comparison);
      var differs = Temp();
      Emit($"{differs} = icmp ne i64 {order}, 0");
      var stop = NewLabel("stop");
      var next = NewLabel("next");
      Terminate($"br i1 {differs}, label %{stop}, label %{next}");
      StartBlock(stop);
      Terminate($"ret i64 {order}");
      StartBlock(next);
    }

    if (returnAtEnd)
    {
      Terminate("ret i64 0");
    }
  }

  // Two parts' order, or for equality 0 when equal and 1 when not.
  private string Order(V x, V y, Comparison comparison)
  {
    if (comparison != Comparison.Same)
    {
      return comparison == Comparison.Key ? KeyCompare(x, y) : Compare(x, y);
    }

    var equal = Equal(x, y);
    var order = Temp();
    Emit($"{order} = select i1 {equal}, i64 0, i64 1");
    return order;
  }

  // In a compare function of floats: the total order, nan last.
  private void CompareFloats()
  {
    var less = Temp();
    Emit($"{less} = fcmp olt double %a, %b");
    var greater = Temp();
    Emit($"{greater} = fcmp ogt double %a, %b");
    var equal = Temp();
    Emit($"{equal} = fcmp oeq double %a, %b");
    var aNan = Temp();
    Emit($"{aNan} = fcmp uno double %a, %a");
    var bNan = Temp();
    Emit($"{bNan} = fcmp uno double %b, %b");
    var bothNan = Temp();
    Emit($"{bothNan} = and i1 {aNan}, {bNan}");
    var same = Temp();
    Emit($"{same} = or i1 {equal}, {bothNan}");
    // a nan is after anything else: a after b when a is nan, before when b is
    var after = Temp();
    Emit($"{after} = or i1 {greater}, {aNan}");
    var up = Temp();
    Emit($"{up} = select i1 {after}, i64 1, i64 -1");
    var down = Temp();
    Emit($"{down} = select i1 {less}, i64 -1, i64 {up}");
    var result = Temp();
    Emit($"{result} = select i1 {same}, i64 0, i64 {down}");
    Terminate($"ret i64 {result}");
  }

  // Writing as text

  // Writes a value as it shows inside a list: text quoted, anything else as
  // `print` shows it. The value isn't released.
  private void Write(string builder, V value)
  {
    var type = value.Type;
    switch (type)
    {
      case var _ when IsVoid(type):
        WriteBytes(builder, "none");
        return;
      case var _ when type == TypeSymbol.Int:
        Emit($"call void @fors_write_int(ptr {builder}, i64 {value.Ir})");
        return;
      case var _ when type == TypeSymbol.Float:
        Emit($"call void @fors_write_float(ptr {builder}, double {value.Ir})");
        return;
      case var _ when type == TypeSymbol.Bool:
        Emit($"call void @fors_write_bool(ptr {builder}, i1 zeroext {value.Ir})");
        return;
      case var _ when type == TypeSymbol.String:
        Emit($"call void @fors_write_quoted(ptr {builder}, ptr {value.Ir})");
        return;
      case var _ when type == TypeSymbol.Bytes:
        Emit($"call void @fors_write_byte_list(ptr {builder}, ptr {value.Ir})");
        return;
      case ListTypeSymbol:
        Emit($"call void @fors_list_write(ptr {builder}, ptr {value.Ir})");
        return;
      case FunctionTypeSymbol:
        WriteFunction(builder, value);
        return;
      case var _ when type == TypeSymbol.Handle:
        Emit($"call void @fors_handle_write(ptr {builder}, ptr {value.Ir})");
        return;
      case SetTypeSymbol:
        WriteBytes(builder, "Set(");
        Emit($"call void @fors_tree_write(ptr {builder}, ptr {value.Ir})");
        WriteBytes(builder, ")");
        return;
    }

    var name = Helper("write", type, "void", $"ptr %builder, {Ir(type)} %v", () =>
    {
      var v = new V("%v", type);
      switch (type)
      {
        case TupleTypeSymbol tuple:
          WriteBytes("%builder", "(");
          for (var i = 0; i < tuple.Elements.Count; i++)
          {
            if (i > 0)
            {
              WriteBytes("%builder", ", ");
            }

            Write("%builder", ExtractItem(v, i));
          }

          WriteBytes("%builder", ")");
          break;
        case var _ when type == TypeSymbol.Range:
        {
          // `3..` for a range without an end (the largest int), as the VM writes it
          Emit($"call void @fors_write_int(ptr %builder, i64 {ExtractItem(v, 0).Ir})");
          WriteBytes("%builder", "..");
          var rangeEnd = ExtractItem(v, 1);
          var open = Temp();
          Emit($"{open} = icmp eq i64 {rangeEnd.Ir}, {long.MaxValue}");
          var bounded = NewLabel("bounded");
          var written = NewLabel("written");
          Terminate($"br i1 {open}, label %{written}, label %{bounded}");
          StartBlock(bounded);
          Emit($"call void @fors_write_int(ptr %builder, i64 {rangeEnd.Ir})");
          Terminate($"br label %{written}");
          StartBlock(written);
          break;
        }
        case OptionalTypeSymbol:
        {
          var present = IsPresent(v);
          var some = NewLabel("some");
          var none = NewLabel("none");
          var end = NewLabel("end");
          Terminate($"br i1 {present}, label %{some}, label %{none}");
          StartBlock(some);
          Write("%builder", Unwrap(v));
          StartBlock(none, jumpTo: end);
          WriteBytes("%builder", "none");
          StartBlock(end);
          break;
        }
        case MapTypeSymbol map:
        {
          // `["a": 1, "b": 2]`, or `[:]` when empty
          var entry = new TupleTypeSymbol([map.Key, map.Value]);
          var entries = TreeList(v);
          var length = LengthOf(entries.Ir);
          var empty = Temp();
          Emit($"{empty} = icmp eq i64 {length}, 0");
          var none = NewLabel("empty");
          var some = NewLabel("entries");
          var end = NewLabel("end");
          Terminate($"br i1 {empty}, label %{none}, label %{some}");
          StartBlock(none);
          WriteBytes("%builder", "[:]");
          Terminate($"br label %{end}");
          StartBlock(some);
          WriteBytes("%builder", "[");
          var counter = Alloca("i64", "i");
          Emit($"store i64 0, ptr {counter}");
          var loop = NewLabel("loop");
          var body = NewLabel("body");
          var done = NewLabel("done");
          StartBlock(loop);
          var index = Temp();
          Emit($"{index} = load i64, ptr {counter}");
          var more = Temp();
          Emit($"{more} = icmp slt i64 {index}, {length}");
          // a builder for a trace line's start stops early
          var full = Temp();
          Emit($"{full} = call zeroext i1 @fors_builder_full(ptr %builder)");
          var open = Temp();
          Emit($"{open} = xor i1 {full}, true");
          var go = Temp();
          Emit($"{go} = and i1 {more}, {open}");
          Terminate($"br i1 {go}, label %{body}, label %{done}");
          StartBlock(body);
          var first = Temp();
          Emit($"{first} = icmp eq i64 {index}, 0");
          var comma = NewLabel("comma");
          var item = NewLabel("item");
          Terminate($"br i1 {first}, label %{item}, label %{comma}");
          StartBlock(comma);
          WriteBytes("%builder", ", ");
          StartBlock(item);
          var address = ItemAddress(entries.Ir, index, entry);
          var pair = Temp();
          Emit($"{pair} = load {Ir(entry)}, ptr {address}");
          var pairValue = new V(pair, entry);
          Write("%builder", ExtractItem(pairValue, 0));
          WriteBytes("%builder", ": ");
          Write("%builder", ExtractItem(pairValue, 1));
          var next = Temp();
          Emit($"{next} = add i64 {index}, 1");
          Emit($"store i64 {next}, ptr {counter}");
          Terminate($"br label %{loop}");
          StartBlock(done);
          WriteBytes("%builder", "]");
          StartBlock(end);
          Release(entries);
          break;
        }
        case StructTypeSymbol structType:
        {
          WriteBytes("%builder", $"{structType.Name}(");
          var fields = structType.Fields.ToList();
          for (var i = 0; i < fields.Count; i++)
          {
            WriteBytes("%builder", $"{(i > 0 ? ", " : "")}{fields[i].Name}: ");
            Write("%builder", LoadField(v, i, retain: false));
          }

          WriteBytes("%builder", ")");
          break;
        }
        case EnumTypeSymbol enumType:
          ForEachCase(v, enumType, (info, values) =>
          {
            WriteBytes("%builder", info.Name);
            if (values.Count == 0)
            {
              return;
            }

            var names = info.Declaration.ValueNames;
            WriteBytes("%builder", "(");
            for (var i = 0; i < values.Count; i++)
            {
              var prefix = (i > 0 ? ", " : "") + (names is not null ? $"{names[i].Text}: " : "");
              if (prefix != "")
              {
                WriteBytes("%builder", prefix);
              }

              Write("%builder", LoadCaseValue(v, enumType, info, i, retain: false));
            }

            WriteBytes("%builder", ")");
          });
          break;
      }

      Terminate("ret void");
    });
    Emit($"call void {name}(ptr {builder}, {Ir(type)} {value.Ir})");
  }

  private void WriteBytes(string builder, string text)
  {
    var (name, length) = String(text);
    Emit($"call void @fors_write_bytes(ptr {builder}, ptr {name}, i64 {length})");
  }

  // A value as text, as `string` shows it, taking the value's reference:
  // text as it is, anything else written by a builder.
  private V AsText(V value)
  {
    if (value.Type == TypeSymbol.String)
    {
      return value;
    }

    // an optional's text is its value's, which for text is the text itself
    if (value.Type is OptionalTypeSymbol { Inner: var inner } && inner == TypeSymbol.String)
    {
      return Branch(IsPresent(value), TypeSymbol.String, () => Unwrap(value),
        () => new V(Text("none"), TypeSymbol.String), default!);
    }

    var builder = Temp();
    Emit($"{builder} = call ptr @fors_builder_new()");
    Write(builder, value);
    Release(value);
    var text = Temp();
    Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
    return new V(text, TypeSymbol.String);
  }

  // Descriptors

  // A list's items' descriptor: their size, and the functions retaining,
  // releasing, comparing and writing one, each taking its address.
  private string Desc(TypeSymbol type)
  {
    var id = TypeId(type);
    var name = $"@desc.{id}";
    if (!_made.Add(name))
    {
      return name;
    }

    var ir = Ir(type);
    var retain = Helper("slot.retain", type, "void", "ptr %s", () =>
    {
      Retain(LoadSlot(type));
      Terminate("ret void");
    });
    var release = Helper("slot.release", type, "void", "ptr %s", () =>
    {
      Release(LoadSlot(type));
      Terminate("ret void");
    });
    var equal = Helper("slot.equal", type, "zeroext i1", "ptr %s, ptr %t", () =>
    {
      Terminate($"ret i1 {Equal(LoadSlot(type), LoadSlot(type, "%t"))}");
    });
    var compare = Helper("slot.compare", type, "i64", "ptr %s, ptr %t", () =>
    {
      Terminate($"ret i64 {Compare(LoadSlot(type), LoadSlot(type, "%t"))}");
    });
    var write = Helper("slot.write", type, "void", "ptr %builder, ptr %s", () =>
    {
      Write("%builder", LoadSlot(type));
      Terminate("ret void");
    });
    var share = SlotShare(type);
    _helpers.Append($"; {name}: {type}\n{name} = internal constant %desc {{ i64 {Layout(type).Size}, "
                    + $"ptr {retain}, ptr {release}, ptr {equal}, ptr {compare}, ptr {write}, ptr {share} }}\n\n");
    _ = ir;
    return name;
  }

  // The key order of two values at two addresses (see Comparison.Key), for
  // the runtime's binary search over maps and sets.
  private string SlotKeyCompare(TypeSymbol type) =>
    Helper("slot.key", type, "i64", "ptr %s, ptr %t", () =>
    {
      Terminate($"ret i64 {KeyCompare(LoadSlot(type), LoadSlot(type, "%t"))}");
    });

  private V LoadSlot(TypeSymbol type, string slot = "%s")
  {
    var value = Temp();
    Emit($"{value} = load {Ir(type)}, ptr {slot}");
    return new V(value, type);
  }

  // A function written once per type: `op.N`, made the first time it is
  // asked for, its body written by `write` in a function of its own.
  private string Helper(string op, TypeSymbol type, string returns, string parameters, Action write)
  {
    var name = $"@{op}.{TypeId(type)}";
    if (!_made.Add(name))
    {
      return name;
    }

    var saved = _f;
    _f = new Body { Checks = Recovering, ReturnIr = returns };
    write();
    _helpers.Append($"; {type}\ndefine internal {returns} {name}({parameters}) {{\nentry:\n{BodyText()}}}\n\n");
    _f = saved;
    return name;
  }

  // Lists

  private string ItemAddress(string list, string index, TypeSymbol element)
  {
    var items = Temp();
    Emit($"{items} = getelementptr inbounds i8, ptr {list}, i64 32");
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {Ir(element)}, ptr {items}, i64 {index}");
    return address;
  }

  private string LengthOf(string list)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds %list, ptr {list}, i64 0, i32 1");
    var length = Temp();
    Emit($"{length} = load i64, ptr {address}");
    return length;
  }

  // An item taken out of a list: a reference of its own.
  private V LoadItem(string address, TypeSymbol element)
  {
    var value = Temp();
    Emit($"{value} = load {Ir(element)}, ptr {address}");
    var item = new V(value, element);
    Retain(item);
    return item;
  }

  // Structs and enums

  // A struct's block: its count, then its fields.
  private string StructIr(StructTypeSymbol type)
  {
    var name = $"%struct.{TypeId(type)}";
    if (_made.Add(name))
    {
      var fields = string.Concat(type.Fields.Select(f => $", {Ir(f.Type)}"));
      _typeDefinitions.Append($"; {type}\n{name} = type {{ i64{fields} }}\n");
    }

    return name;
  }

  private int ObjectSize(StructTypeSymbol type) => Layout([TypeSymbol.Int, .. type.Fields.Select(f => f.Type)]).Size;

  // An enum case's block: the count, the case's number, then its values.
  private string CaseIr(EnumTypeSymbol type, EnumCaseInfo info)
  {
    var name = $"%case.{TypeId(type)}.{info.Index}";
    if (_made.Add(name))
    {
      var values = string.Concat(type.ValueTypes(info).Select(t => $", {Ir(t)}"));
      _typeDefinitions.Append($"; {type}.{info.Name}\n{name} = type {{ i64, i64{values} }}\n");
    }

    return name;
  }

  // The block every case of the enum fits in.
  private int ObjectSize(EnumTypeSymbol type) =>
    type.Definition.Cases.Max(c => Layout([TypeSymbol.Int, TypeSymbol.Int, .. type.ValueTypes(c)]).Size);

  private V LoadField(V structValue, int index, bool retain = true)
  {
    var type = (StructTypeSymbol)Stripped(structValue.Type);
    var fieldType = type.Fields.ElementAt(index).Type;
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {StructIr(type)}, ptr {structValue.Ir}, i32 0, i32 {index + 1}");
    var value = Temp();
    Emit($"{value} = load {Ir(fieldType)}, ptr {address}");
    var field = new V(value, fieldType);
    if (retain)
    {
      Retain(field);
    }

    return field;
  }

  private string CaseOf(V enumValue)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {{ i64, i64 }}, ptr {enumValue.Ir}, i32 0, i32 1");
    var value = Temp();
    Emit($"{value} = load i64, ptr {address}");
    return value;
  }

  private V LoadCaseValue(V enumValue, EnumTypeSymbol type, EnumCaseInfo info, int index, bool retain = true)
  {
    var valueType = type.ValueTypes(info)[index];
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {CaseIr(type, info)}, ptr {enumValue.Ir}, i32 0, i32 {index + 2}");
    var value = Temp();
    Emit($"{value} = load {Ir(valueType)}, ptr {address}");
    var loaded = new V(value, valueType);
    if (retain)
    {
      Retain(loaded);
    }

    return loaded;
  }

  // Runs `each` for the enum value's case, in a block of that case's own;
  // all of them go on after.
  private void ForEachCase(V enumValue, EnumTypeSymbol type, Action<EnumCaseInfo, IReadOnlyList<TypeSymbol>> each)
  {
    var tag = CaseOf(enumValue);
    var end = NewLabel("cases.end");
    var labels = type.Definition.Cases.Select(c => NewLabel($"case.{c.Index}")).ToList();
    var branches = string.Join(" ", type.Definition.Cases.Select((c, i) => $"i64 {c.Index}, label %{labels[i]}"));
    Terminate($"switch i64 {tag}, label %{end} [ {branches} ]");
    foreach (var (info, i) in type.Definition.Cases.Select((c, i) => (c, i)))
    {
      StartBlock(labels[i], jumpTo: end);
      each(info, type.ValueTypes(info));
    }

    StartBlock(end);
  }

  // Arithmetic

  // Checked arithmetic: LLVM's overflow intrinsics, failing as the VM does.
  private string Checked(string operation, string left, string right, Span span)
  {
    var pair = Temp();
    Emit($"{pair} = call {{ i64, i1 }} @llvm.{operation}.with.overflow.i64(i64 {left}, i64 {right})");
    var value = Temp();
    Emit($"{value} = extractvalue {{ i64, i1 }} {pair}, 0");
    var overflowed = Temp();
    Emit($"{overflowed} = extractvalue {{ i64, i1 }} {pair}, 1");
    FailIf(overflowed, "integer overflow", span);
    return value;
  }

  // Division and remainder: by zero, and the smallest int by -1, are the
  // VM's errors.
  private string Divide(string operation, string left, string right, Span span)
  {
    var byZero = Temp();
    Emit($"{byZero} = icmp eq i64 {right}, 0");
    FailIf(byZero, "division by zero", span);
    var smallest = Temp();
    Emit($"{smallest} = icmp eq i64 {left}, {long.MinValue.ToString(CultureInfo.InvariantCulture)}");
    var minusOne = Temp();
    Emit($"{minusOne} = icmp eq i64 {right}, -1");
    var both = Temp();
    Emit($"{both} = and i1 {smallest}, {minusOne}");
    FailIf(both, "integer overflow", span);
    var value = Temp();
    Emit($"{value} = {operation} i64 {left}, {right}");
    return value;
  }

  private void FailIf(string condition, string message, Span span, params V[] holding)
  {
    var fail = NewLabel("fail");
    var ok = NewLabel("ok");
    Terminate($"br i1 {condition}, label %{fail}, label %{ok}");
    StartBlock(fail);
    Fail(message, span, holding);
    StartBlock(ok);
  }

  private void Fail(string message, Span span, params V[] holding)
  {
    var (name, length) = String(message);
    var (file, line, column, endLine, endColumn) = ErrorPosition(span);
    Emit($"call void @fors_fail(ptr {name}, i64 {length}, i64 {file}, i64 {line}, i64 {column}, " +
         $"i64 {endLine}, i64 {endColumn})");
    AfterFail(holding);
  }
}

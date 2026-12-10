using System.Globalization;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Tuples, structs, enum values and `match`.
internal sealed partial class LlvmEmitter
{
  // `(a, b)`: each item as the tuple's item type, side by side.
  private V EmitTuple(TupleExpression e)
  {
    if (TypeOf(e) is not TupleTypeSymbol type)
    {
      return Unsupported("this tuple", e.Span);
    }

    var tuple = Zero(type);
    for (var i = 0; i < e.Elements.Count; i++)
    {
      var item = Coerce(EmitExpression(e.Elements[i]), type.Elements[i], e.Elements[i].Span);
      if (IsDead(item))
      {
        return V.Never;
      }

      var next = Temp();
      Emit($"{next} = insertvalue {Ir(type)} {tuple}, {Ir(type.Elements[i])} {item.Ir}, {i}");
      tuple = next;
    }

    return new V(tuple, type);
  }

  // `pair.0` and `p.x`: a tuple's item or a struct's field, a reference of
  // its own; the tuple or struct is released after.
  private V EmitField(FieldExpression e)
  {
    var target = EmitExpression(e.Target);
    if (IsDead(target))
    {
      return V.Never;
    }

    V field;
    switch (target.Type)
    {
      case TupleTypeSymbol when int.TryParse(e.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var index):
        field = ExtractItem(target, index);
        Retain(field);
        break;
      case StructTypeSymbol structType when FieldIndex(structType, e.Name) is var index and >= 0:
        field = LoadField(target, index);
        break;
      default:
        Discard(target);
        return Unsupported("this field", e.Span);
    }

    Release(target);
    return field;
  }

  private static int FieldIndex(StructTypeSymbol type, string name) =>
    type.Fields.Select((f, i) => (f, i)).FirstOrDefault(p => p.f.Name == name, (null!, -1)).Item2;

  // `Point(x: 1, y: 2)`: a new block, its count 1, each field the value
  // given for it (run in the order written) or its default.
  private V EmitStruct(StructTypeSymbol type, IReadOnlyList<Expression> arguments, Span span)
  {
    var fields = type.Fields.ToList();
    var values = new V?[fields.Count];
    foreach (var argument in arguments)
    {
      if (argument is not NamedArgumentExpression named || FieldIndex(type, named.Name) is not (var index and >= 0))
      {
        return Unsupported("this argument", argument.Span);
      }

      var value = Coerce(EmitExpression(named.Value), fields[index].Type, named.Value.Span);
      if (IsDead(value))
      {
        return V.Never;
      }

      values[index] = value;
    }

    for (var i = 0; i < fields.Count; i++)
    {
      if (values[i] is not null)
      {
        continue;
      }

      var declaration = type.Declaration.Fields.FirstOrDefault(f => f.Name == fields[i].Name);
      if (declaration?.Default is not { } fallback)
      {
        return Unsupported("a struct missing a field", span);
      }

      // a generic struct's default is typed with its type parameters
      // (`all: [T] = []`), which are this struct's type arguments here
      var saved = _bindings;
      if (type.TypeArguments.Count > 0)
      {
        _bindings = new Dictionary<string, TypeSymbol>(saved.Concat(type.Bindings)
          .GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value));
      }

      var value = BytesLiterals.ValueOf(fallback) is { } data
        ? new V(BytesConstant(data), TypeSymbol.Bytes)
        : Coerce(EmitExpression(fallback), fields[i].Type, span);
      _bindings = saved;
      if (IsDead(value))
      {
        return V.Never;
      }

      values[i] = value;
    }

    return MakeStruct(type, [.. values.Select(v => v!.Value)]);
  }

  private V MakeStruct(StructTypeSymbol type, IReadOnlyList<V> values)
  {
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 {ObjectSize(type)})");
    Emit($"store i64 1, ptr {block}");
    for (var i = 0; i < values.Count; i++)
    {
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {StructIr(type)}, ptr {block}, i32 0, i32 {i + 1}");
      Emit($"store {Ir(values[i].Type)} {values[i].Ir}, ptr {address}");
    }

    return new V(block, type);
  }

  // `p with(x: 1)`: a new struct, each field the value given for it or p's.
  private V EmitWith(WithExpression e)
  {
    var target = EmitExpression(e.Target);
    if (IsDead(target))
    {
      return V.Never;
    }

    if (target.Type is not StructTypeSymbol type)
    {
      Discard(target);
      return Unsupported("this with", e.Span);
    }

    var replaced = new Dictionary<int, V>();
    foreach (var argument in e.Arguments)
    {
      if (argument is not NamedArgumentExpression named || FieldIndex(type, named.Name) is not (var index and >= 0))
      {
        return Unsupported("this argument", argument.Span);
      }

      var value = Coerce(EmitExpression(named.Value), type.Fields.ElementAt(index).Type, named.Value.Span);
      if (IsDead(value))
      {
        return V.Never;
      }

      replaced[index] = value;
    }

    return Replace(target, replaced);
  }

  // A copy of a struct (taken over) with some fields replaced.
  private V Replace(V target, Dictionary<int, V> replaced)
  {
    var type = (StructTypeSymbol)target.Type;
    var count = type.Fields.Count();
    var values = Enumerable.Range(0, count)
      .Select(i => replaced.TryGetValue(i, out var value) ? value : LoadField(target, i)).ToList();
    var made = MakeStruct(type, values);
    Release(target);
    return made;
  }

  // `v => p.pos.x`: p with its pos replaced by pos with its x replaced.
  private V WithPath(V current, IReadOnlyList<string> path, int at, V value, Span span)
  {
    if (current.Type is not StructTypeSymbol type || FieldIndex(type, path[at]) is not (var index and >= 0))
    {
      Discard(current);
      Discard(value);
      return Unsupported("this field", span);
    }

    var fieldType = type.Fields.ElementAt(index).Type;
    var replacement = at == path.Count - 1
      ? Coerce(value, fieldType, span)
      : WithPath(LoadField(current, index), path, at + 1, value, span);
    return IsDead(replacement) ? V.Never : Replace(current, new Dictionary<int, V> { [index] = replacement });
  }

  // Enums

  private static EnumCaseInfo? FindCase(EnumTypeSymbol type, string name) =>
    HiddenTypeNames.Find(name) is EnumCaseInfo hidden
      ? type.Definition.Cases.FirstOrDefault(c => c.Index == hidden.Index && hidden.Enum.Declaration == type.Definition.Declaration)
      : type.Definition.Cases.FirstOrDefault(c => c.Name == name[(name.LastIndexOf('.') + 1)..]);

  // `Circle(2)`, `Rect(width: 3, height: 4)` or `Red`: a case without values
  // is a constant, one with values a new block holding them.
  private V EmitCase(EnumTypeSymbol type, EnumCaseInfo info, IReadOnlyList<Expression> arguments, Span span)
  {
    var valueTypes = type.ValueTypes(info);
    if (valueTypes.Count == 0)
    {
      return CaseConstant(type, info);
    }

    var values = new V?[valueTypes.Count];
    for (var i = 0; i < arguments.Count; i++)
    {
      var (index, expression) = arguments[i] is NamedArgumentExpression named
        ? (info.Declaration.ValueNames?.ToList().FindIndex(n => n.Text == named.Name) ?? -1, named.Value)
        : (i, arguments[i]);
      if (index < 0 || index >= values.Length)
      {
        return Unsupported("this argument", arguments[i].Span);
      }

      var value = Coerce(EmitExpression(expression), valueTypes[index], expression.Span);
      if (IsDead(value))
      {
        return V.Never;
      }

      values[index] = value;
    }

    if (values.Any(v => v is null))
    {
      return Unsupported("this case", span);
    }

    return MakeCase(type, info, [.. values.Select(v => v!.Value)]);
  }

  // A case without values: a constant, never freed (its count is -1).
  private V CaseConstant(EnumTypeSymbol type, EnumCaseInfo info)
  {
    var name = $"@case.{TypeId(type)}.{info.Index}";
    if (_made.Add(name))
    {
      _globalDefinitions.Append($"{name} = internal global {{ i64, i64 }} {{ i64 -1, i64 {info.Index} }}\n");
    }

    return new V(name, type);
  }

  // A new block for a case with values.
  private V MakeCase(EnumTypeSymbol type, EnumCaseInfo info, IReadOnlyList<V> values)
  {
    if (values.Any(IsDead))
    {
      return V.Never;
    }

    var valueTypes = type.ValueTypes(info);
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 {ObjectSize(type)})");
    Emit($"store i64 1, ptr {block}");
    var caseIr = CaseIr(type, info);
    var tag = Temp();
    Emit($"{tag} = getelementptr inbounds {caseIr}, ptr {block}, i32 0, i32 1");
    Emit($"store i64 {info.Index}, ptr {tag}");
    for (var i = 0; i < values.Count; i++)
    {
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {caseIr}, ptr {block}, i32 0, i32 {i + 2}");
      Emit($"store {Ir(valueTypes[i])} {values[i].Ir}, ptr {address}");
    }

    return new V(block, type);
  }

  // `value >> match { pattern { … } … }`: each arm's pattern tested in turn,
  // the first that fits binding its names and giving the match's value. The
  // value is held in a hidden variable until the match ends.
  private V EmitMatch(MatchExpression e)
  {
    var value = EmitExpression(e.Value);
    if (IsDead(value))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? TypeSymbol.None;
    PushScope();
    var held = Local("match", value.Type);
    Store(held, value);
    var end = NewLabel("match.end");
    var ways = new List<(V, string, bool)>();
    foreach (var arm in e.Arms)
    {
      var next = NewLabel("arm.next");
      PushScope();
      _blockDepth++;
      MatchArm(value, OrPatterns.Expand(arm.Pattern), next);
      var result = DiscardIfVoid(EmitBlock(arm.Body, used: !IsVoid(type)), type);
      result = Coerce(result, type, arm.Body.Span);
      _blockDepth--;
      PopScope();
      ways.Add((result, _f.Label, !IsDead(result)));
      if (!_f.Terminated)
      {
        Terminate($"br label %{end}");
      }

      StartBlock(next);
    }

    // the checker made sure an arm fits every value
    Terminate("unreachable");
    StartBlock(end);
    var joined = Join(type, [.. ways]);
    if (IsDead(joined))
    {
      _scopes.RemoveAt(_scopes.Count - 1);
      _owned.RemoveAt(_owned.Count - 1);
      return V.Never;
    }

    PopScope();
    return joined;
  }

  // An arm's patterns, its `|`s spread out, tested in turn: the first that
  // fits binds the arm's names and goes on to the body, which comes next;
  // when none does, it branches to `next`. The first pattern makes the
  // names' variables, the others store into them.
  private void MatchArm(V value, IReadOnlyList<Pattern> patterns, string next)
  {
    if (patterns.Count == 1)
    {
      Test(value, patterns[0], next);
      Bind(value, patterns[0]);
      return;
    }

    var body = NewLabel("arm.body");
    for (var i = 0; i < patterns.Count; i++)
    {
      var last = i == patterns.Count - 1;
      var fail = last ? next : NewLabel("arm.or");
      Test(value, patterns[i], fail);
      if (i == 0)
      {
        var before = new HashSet<string>(_scopes[^1].Keys);
        Bind(value, patterns[0]);
        _bindInto = _scopes[^1].Where(v => !before.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value);
      }
      else
      {
        Bind(value, patterns[i]);
      }

      Terminate($"br label %{body}");
      if (!last)
      {
        StartBlock(fail);
      }
    }

    _bindInto = null;
    StartBlock(body);
  }

  // While an arm's later patterns are bound: the variables its first
  // pattern made, which they store into.
  private Dictionary<string, Variable>? _bindInto;

  // Branches to `fail` unless the value fits the pattern. The value is
  // only looked at, never released.
  private void Test(V value, Pattern pattern, string fail)
  {
    switch (pattern)
    {
      case WildcardPattern or BindingPattern:
        return;
      case LiteralPattern { Value: NoneLiteralExpression } when value.Type is OptionalTypeSymbol:
      {
        var present = IsPresent(value);
        Expect(Not(present), fail);
        return;
      }
      case LiteralPattern { Value: NoneLiteralExpression }:
        return;
    }

    if (value.Type is OptionalTypeSymbol)
    {
      Expect(IsPresent(value), fail);
      Test(Unwrap(value), pattern, fail);
      return;
    }

    switch (pattern)
    {
      case LiteralPattern literal:
      {
        var expected = Coerce(EmitExpression(literal.Value), value.Type, literal.Span);
        Expect(Equal(value, expected), fail);
        return;
      }
      case TuplePattern tuple:
        for (var i = 0; i < tuple.Elements.Count; i++)
        {
          Test(ExtractItem(value, i), tuple.Elements[i], fail);
        }

        return;
      case ListPattern list when value.Type is ListTypeSymbol listType:
      {
        // exactly as many items as patterns, or at least as many with a `..`
        var length = LengthOf(value.Ir);
        var fits = Temp();
        Emit($"{fits} = icmp {(list.Rest is null ? "eq" : "sge")} i64 {length}, {list.Prefix.Count + list.Suffix.Count}");
        Expect(fits, fail);
        foreach (var (item, index) in ListItemPlaces(list, length))
        {
          Test(PeekItem(value.Ir, index, listType.Element), item, fail);
        }

        return;
      }
      case CasePattern casePattern when value.Type is EnumTypeSymbol enumType
                                        && FindCase(enumType, casePattern.Name) is { } info:
      {
        var tag = CaseOf(value);
        var same = Temp();
        Emit($"{same} = icmp eq i64 {tag}, {info.Index}");
        Expect(same, fail);
        var parts = Parts(casePattern, info);
        for (var i = 0; i < parts.Count; i++)
        {
          Test(LoadCaseValue(value, enumType, info, i, retain: false), parts[i], fail);
        }

        return;
      }
      default:
        Unsupported("this pattern", pattern.Span);
        return;
    }
  }

  // Each item pattern of a list pattern with the index it looks at: those
  // before a `..` from the start, those after it from the end.
  private IEnumerable<(Pattern Item, string Index)> ListItemPlaces(ListPattern list, string length)
  {
    for (var i = 0; i < list.Prefix.Count; i++)
    {
      yield return (list.Prefix[i], i.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    for (var i = 0; i < list.Suffix.Count; i++)
    {
      var index = Temp();
      Emit($"{index} = sub i64 {length}, {list.Suffix.Count - i}");
      yield return (list.Suffix[i], index);
    }
  }

  // An item read where it is, not a reference of its own.
  private V PeekItem(string list, string index, TypeSymbol element)
  {
    var value = Temp();
    Emit($"{value} = load {Ir(element)}, ptr {ItemAddress(list, index, element)}");
    return new V(value, element);
  }

  // A case pattern's patterns, one per value in the case's order.
  private static IReadOnlyList<Pattern> Parts(CasePattern pattern, EnumCaseInfo info) =>
    CasePatterns.ByPosition(pattern, info.Declaration) ?? pattern.Arguments ?? [];

  // Binds the pattern's names, each to a reference of its own to its part
  // of the value, which fits the pattern.
  private void Bind(V value, Pattern pattern)
  {
    switch (pattern)
    {
      case BindingPattern binding:
      {
        var target = _bindInto?.GetValueOrDefault(binding.Name);
        var type = target?.Type ?? Declared(binding.Span) ?? value.Type;
        Retain(value);
        Store(target ?? Local(binding.Name, type), Coerce(value, type, binding.Span));
        return;
      }
      case WildcardPattern or LiteralPattern:
        return;
    }

    if (value.Type is OptionalTypeSymbol)
    {
      Bind(Unwrap(value), pattern);
      return;
    }

    switch (pattern)
    {
      case TuplePattern tuple:
        for (var i = 0; i < tuple.Elements.Count; i++)
        {
          Bind(ExtractItem(value, i), tuple.Elements[i]);
        }

        return;
      case ListPattern list when value.Type is ListTypeSymbol listType:
      {
        var length = LengthOf(value.Ir);
        foreach (var (item, index) in ListItemPlaces(list, length).ToList())
        {
          Bind(PeekItem(value.Ir, index, listType.Element), item);
        }

        // `..rest`: a new list of the items between
        if (list.Rest is { Name: { } name } rest)
        {
          var end = Temp();
          Emit($"{end} = sub i64 {length}, {list.Suffix.Count}");
          var sliced = Temp();
          Emit($"{sliced} = call ptr @fors_list_slice(ptr {value.Ir}, i64 {list.Prefix.Count}, i64 {end}, " +
               $"ptr {Desc(listType.Element)})");
          var target = _bindInto?.GetValueOrDefault(name);
          var type = target?.Type ?? Declared(rest.NameSpan) ?? value.Type;
          Store(target ?? Local(name, type), Coerce(new V(sliced, listType), type, rest.NameSpan));
        }

        return;
      }
      case CasePattern casePattern when value.Type is EnumTypeSymbol enumType
                                        && FindCase(enumType, casePattern.Name) is { } info:
      {
        var parts = Parts(casePattern, info);
        for (var i = 0; i < parts.Count; i++)
        {
          Bind(LoadCaseValue(value, enumType, info, i, retain: false), parts[i]);
        }

        return;
      }
    }
  }

  // Goes on when the condition holds, to `fail` when not.
  private void Expect(string condition, string fail)
  {
    var ok = NewLabel("fits");
    Terminate($"br i1 {condition}, label %{ok}, label %{fail}");
    StartBlock(ok);
  }

  private string Not(string condition)
  {
    var value = Temp();
    Emit($"{value} = xor i1 {condition}, true");
    return value;
  }
}

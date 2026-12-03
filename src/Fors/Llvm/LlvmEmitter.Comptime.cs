using System.Globalization;
using Fors.Checking;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Llvm;

// `comptime E`: its value, worked out while compiling on the VM (see
// Pipeline.Comptime), written as code that makes it, part by part, from the
// value and the checker's type of it. Maps and sets come in the VM's key
// order, which is the native one, so their entries go straight in.
internal sealed partial class LlvmEmitter
{
  private V EmitComptime(ComptimeExpression e)
  {
    if (!ComptimeValues.TryGet(e, out var value))
    {
      return Unsupported("comptime", e.Span);
    }

    return TypeOf(e) is { } type && Constant(value, type, e.Span) is { } made
      ? made
      : Unsupported("this comptime value", e.Span);
  }

  private V? Constant(Value value, TypeSymbol type, Span span)
  {
    switch (type)
    {
      case OptionalTypeSymbol optional:
        if (value.IsNone)
        {
          return Coerce(V.None, optional, span);
        }

        return Constant(value, optional.Inner, span) is { } inner ? Coerce(inner, optional, span) : null;
      case var t when t == TypeSymbol.Int:
        return new V(value.AsInt.ToString(CultureInfo.InvariantCulture), TypeSymbol.Int);
      case var t when t == TypeSymbol.Float:
        return new V($"0x{BitConverter.DoubleToInt64Bits(value.AsFloat):X16}", TypeSymbol.Float);
      case var t when t == TypeSymbol.Bool:
        return new V(value.AsBool ? "true" : "false", TypeSymbol.Bool);
      case var t when t == TypeSymbol.None:
        return V.None;
      case var t when t == TypeSymbol.String:
        return new V(Text(value.AsString), TypeSymbol.String);
      case var t when t == TypeSymbol.Bytes:
        return new V(BytesConstant(value.AsBytes.ToArray()), TypeSymbol.Bytes);
      case var t when t == TypeSymbol.Range:
      {
        var bounds = value.AsRange;
        var first = Temp();
        Emit($"{first} = insertvalue {Ir(type)} {Zero(type)}, i64 {bounds.Start}, 0");
        var both = Temp();
        Emit($"{both} = insertvalue {Ir(type)} {first}, i64 {bounds.End}, 1");
        return new V(both, type);
      }
      case ListTypeSymbol list:
      {
        var items = new List<V>();
        foreach (var item in value.AsList.ToArray())
        {
          if (Constant(item, list.Element, span) is not { } made)
          {
            return null;
          }

          items.Add(made);
        }

        return ListOf(items, list);
      }
      case SetTypeSymbol set:
      {
        var items = new List<V>();
        foreach (var item in value.AsSet)
        {
          if (Constant(item, set.Element, span) is not { } made)
          {
            return null;
          }

          items.Add(made);
        }

        return TreeOfSorted(ListOf(items, (ListTypeSymbol)Underlying(set)), set);
      }
      case MapTypeSymbol map:
      {
        var entryType = (TupleTypeSymbol)((ListTypeSymbol)Underlying(map)).Element;
        var entries = new List<V>();
        foreach (var (key, item) in value.AsMap)
        {
          if (Constant(key, map.Key, span) is not { } k || Constant(item, map.Value, span) is not { } v)
          {
            return null;
          }

          entries.Add(TupleOf([k, v], entryType));
        }

        return TreeOfSorted(ListOf(entries, (ListTypeSymbol)Underlying(map)), map);
      }
      case TupleTypeSymbol tuple:
      {
        var items = value.AsTuple;
        var made = new List<V>();
        for (var i = 0; i < tuple.Elements.Count; i++)
        {
          if (Constant(items[i], tuple.Elements[i], span) is not { } item)
          {
            return null;
          }

          made.Add(item);
        }

        return TupleOf(made, tuple);
      }
      case StructTypeSymbol structType:
      {
        var made = value.AsStruct;
        var fields = new List<V>();
        foreach (var field in structType.Fields)
        {
          var index = made.Shape.FieldNames.ToList().IndexOf(field.Name);
          if (index < 0 || Constant(made.Fields[index], field.Type, span) is not { } fieldValue)
          {
            return null;
          }

          fields.Add(fieldValue);
        }

        return MakeStruct(structType, fields);
      }
      case FunctionTypeSymbol functionType:
        return FunctionConstant(value, functionType, span);
      case EnumTypeSymbol enumType:
      {
        var variant = value.AsVariant;
        if (FindCase(enumType, variant.Shape.Name) is not { } info)
        {
          return null;
        }

        var valueTypes = enumType.ValueTypes(info);
        if (valueTypes.Count == 0)
        {
          return CaseConstant(enumType, info);
        }

        var values = new List<V>();
        for (var i = 0; i < valueTypes.Count; i++)
        {
          if (Constant(variant.Values[i], valueTypes[i], span) is not { } item)
          {
            return null;
          }

          values.Add(item);
        }

        return MakeCase(enumType, info, values);
      }
      default:
        return null;
    }
  }

  // A function a comptime value holds: one of the program's own functions
  // by its declaration, or a lambda written in the same file made again
  // here, the values it copied bound around it as locals.
  private V? FunctionConstant(Value value, FunctionTypeSymbol type, Span span)
  {
    if (!value.IsFunction)
    {
      return null;
    }

    var function = value.AsFunction;
    switch (function.Origin)
    {
      case FunctionDeclaration declaration when declaration.TypeParameters.Count == 0
                                                && inputs.Signatures.ContainsKey(TypeChecker.AsCompiled(declaration)):
        return FunctionValue(declaration.Name,
          Instance(TypeChecker.AsCompiled(declaration), type.Parameters, type.ReturnType));
      case LambdaExpression lambda when lambda.Span.Start.File == span.Start.File
                                        && function.CaptureNames.Count == function.Captures.Count:
      {
        var used = TypeChecker.Descendants(lambda.Body).OfType<NameExpression>().ToList();
        PushScope();
        for (var i = 0; i < function.CaptureNames.Count; i++)
        {
          var name = function.CaptureNames[i];
          if (used.FirstOrDefault(n => n.Name == name) is not { } use || TypeOf(use) is not { } capturedType
              || Constant(function.Captures[i], capturedType, span) is not { } captured)
          {
            PopScope();
            return null;
          }

          Store(Local(name, capturedType), captured);
        }

        var made = EmitClosure(lambda.Parameters, lambda.Body, type, self: null);
        PopScope();
        return made;
      }
      default:
        return null;
    }
  }

  private V ListOf(IReadOnlyList<V> items, ListTypeSymbol type)
  {
    var list = Temp();
    Emit($"{list} = call ptr @fors_list_new(ptr {Desc(type.Element)}, i64 {items.Count})");
    for (var i = 0; i < items.Count; i++)
    {
      var address = ItemAddress(list, i.ToString(CultureInfo.InvariantCulture), type.Element);
      Emit($"store {Ir(type.Element)} {items[i].Ir}, ptr {address}");
    }

    return new V(list, type);
  }

  private V TupleOf(IReadOnlyList<V> items, TupleTypeSymbol type)
  {
    var tuple = Zero(type);
    for (var i = 0; i < items.Count; i++)
    {
      var next = Temp();
      Emit($"{next} = insertvalue {Ir(type)} {tuple}, {Ir(type.Elements[i])} {items[i].Ir}, {i}");
      tuple = next;
    }

    return new V(tuple, type);
  }
}

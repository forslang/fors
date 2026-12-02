using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// A struct's field defaults, worked out to values once, by the file that
// declares the struct. A default is a value built only from values (the
// type checker sees to that), so it can be: making it again where the
// struct is made, possibly in another file, would look its names (another
// struct, a case) up where they may not be visible. Values never change,
// so every struct made shares them.
internal partial class Compiler
{
  // Every struct of this file gets its defaults, its own and those of the
  // structs they make.
  private void WorkOutDefaults()
  {
    foreach (var declaration in _program!.Structs.Where(s => s.Name != ""))
    {
      if (_structs.TryGetValue(declaration.Name, out var compiled) && ReferenceEquals(compiled.Declaration, declaration))
      {
        Fill(compiled, []);
      }
    }
  }

  private void Fill(CompiledStruct compiled, HashSet<CompiledStruct> making)
  {
    if (compiled.Filled || !making.Add(compiled))
    {
      return;
    }

    foreach (var field in compiled.Declaration.Fields)
    {
      if (field.Default is { } value && Constant(value, making) is { } constant)
      {
        compiled.Constants[field.Name] = constant;
      }
    }

    making.Remove(compiled);
    compiled.Filled = true;
  }

  // The value an expression built only from values stands for; null for
  // anything else (which the type checker has reported).
  private Value? Constant(Expression expression, HashSet<CompiledStruct> making)
  {
    if (BytesLiterals.ValueOf(expression) is { } data)
    {
      return Value.Bytes(data);
    }

    switch (expression)
    {
      case IntLiteralExpression e:
        return Value.Int(e.Value);
      case FloatLiteralExpression e:
        return Value.Float(e.Value);
      case StringLiteralExpression e:
        return Value.String(e.Value);
      case BoolLiteralExpression e:
        return Value.Bool(e.Value);
      case NoneLiteralExpression:
        return Value.None;
      case UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression e }:
        return Value.Int(unchecked(-e.Value));
      case UnaryExpression { Operator: UnaryOperator.Negate, Operand: FloatLiteralExpression e }:
        return Value.Float(-e.Value);
      case ParenthesizedExpression e:
        return Constant(e.Inner, making);
      case ListLiteralExpression e:
        return All(e.Elements, making) is { } items ? Value.List(items) : null;
      case TupleExpression e:
        return All(e.Elements, making) is { } elements ? Value.Tuple(elements) : null;
      case MapLiteralExpression e:
      {
        var map = ValueMap.Empty;
        foreach (var entry in e.Entries)
        {
          if (Constant(entry.Key, making) is not { } key || Constant(entry.Value, making) is not { } value
                                                          || !MapKeyComparer.CanBeKey(key)
                                                          || map.TryAdd(key, value) is not { } added)
          {
            return null;
          }

          map = added;
        }

        return Value.Map(map);
      }
      case CallExpression e when StructCreatedBy(e) is { } created:
        return StructConstant(e, created, making);
      case CallExpression e when TryGetPath(e.Callee, out var path) && _cases.TryGetValue(path, out var compiled):
        return CaseConstant(e.Arguments, compiled.Shape, making);
      case NameExpression or FieldExpression when TryGetPath(expression, out var path)
                                                 && _cases.TryGetValue(path, out var compiled)
                                                 && compiled.Shape.Arity == 0:
        return Value.Variant(compiled.Shape, []);
      default:
        return null;
    }
  }

  private Value[]? All(IReadOnlyList<Expression> expressions, HashSet<CompiledStruct> making)
  {
    var values = new Value[expressions.Count];
    for (var i = 0; i < values.Length; i++)
    {
      if (Constant(expressions[i], making) is not { } value)
      {
        return null;
      }

      values[i] = value;
    }

    return values;
  }

  // A struct with the fields given and the defaults of the others.
  private Value? StructConstant(CallExpression e, CompiledStruct created, HashSet<CompiledStruct> making)
  {
    Fill(created, making);
    var fields = new Value[created.Shape.FieldNames.Count];
    for (var i = 0; i < fields.Length; i++)
    {
      var name = created.Shape.FieldNames[i];
      var given = e.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == name);
      Value? value = given is not null
        ? Constant(given.Value, making)
        : created.Constants.TryGetValue(name, out var fallback) ? fallback : null;
      if (value is null)
      {
        return null;
      }

      fields[i] = value.Value;
    }

    return Value.Struct(created.Shape, fields);
  }

  // A case with its values, written in order or by name.
  private Value? CaseConstant(IReadOnlyList<Expression> arguments, EnumCaseShape shape, HashSet<CompiledStruct> making)
  {
    if (arguments.Count != shape.Arity)
    {
      return null;
    }

    var values = new Value[shape.Arity];
    for (var i = 0; i < arguments.Count; i++)
    {
      var (place, value) = arguments[i] is NamedArgumentExpression named
        ? (shape.ValueNames?.ToList().IndexOf(named.Name) ?? -1, named.Value)
        : (i, arguments[i]);
      if (place < 0 || Constant(value, making) is not { } constant)
      {
        return null;
      }

      values[place] = constant;
    }

    return Value.Variant(shape, values);
  }
}

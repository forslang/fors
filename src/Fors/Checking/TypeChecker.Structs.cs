using Fors.Syntax;

namespace Fors.Checking;

// Structs: `struct Point { x: int, y: int = 0 }` declares a type with named
// fields, `Point(x: 1)` creates one (every field by name, a missing one
// only if it has a default), `p.x` reads a field, `p with(x: 2)` gives a
// copy with fields changed, and `v => p.x` changes a mut variable's field.
internal partial class TypeChecker
{
  private readonly Dictionary<string, StructTypeSymbol> _structs = [];

  internal IReadOnlyCollection<StructTypeSymbol> Structs => _structs.Values;

  // Every struct first, so a field (or a function) can name any of them, in
  // any order; then their fields.
  private void RegisterStructs()
  {
    foreach (var declaration in _program.Structs)
    {
      if (declaration.Name == "")
      {
        continue;
      }

      if (!char.IsUpper(declaration.Name[0]))
      {
        _diagnostics.Report($"a struct's name starts with a capital letter: '{declaration.Name}'",
          declaration.NameSpan, hint: $"write '{char.ToUpperInvariant(declaration.Name[0])}{declaration.Name[1..]}'");
      }

      if (!_structs.TryAdd(declaration.Name, new StructTypeSymbol(declaration.Name, declaration)))
      {
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(_structs[declaration.Name].Declaration.NameSpan, "first defined here")]);
        continue;
      }

      Record(declaration.NameSpan, declaration.Name, StructVariable(_structs[declaration.Name]));
    }

    foreach (var structType in _structs.Values)
    {
      foreach (var field in structType.Declaration.Fields)
      {
        if (field.Name == "")
        {
          continue;
        }

        var type = TypeSymbol.FromNode(field.Type, NoTypeParameters, _diagnostics, _structs);
        if (structType.Field(field.Name) is { } earlier)
        {
          _diagnostics.Report($"'{field.Name}' is already a field of {structType.Name}", field.NameSpan,
            related: [new DiagnosticLabel(earlier.NameSpan, "first declared here")]);
          continue;
        }

        if (field.Default is { } value)
        {
          if (!IsLiteral(value))
          {
            _diagnostics.Report("a field's default must be a literal value", value.Span);
          }

          Expect(type, CheckExpression(value, type), value.Span);
        }

        var structField = new StructField(field.Name, type, field.Default is not null, field.NameSpan);
        structType.Fields.Add(structField);
        Record(field.NameSpan, field.Name, FieldVariable(structField));
      }
    }
  }

  // A literal, a negative number, or a list or map of them: what a default
  // may be, since it is part of the type's description, not code to run.
  private static bool IsLiteral(Expression expression) => expression switch
  {
    IntLiteralExpression or StringLiteralExpression or BoolLiteralExpression or NoneLiteralExpression => true,
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression } => true,
    ParenthesizedExpression e => IsLiteral(e.Inner),
    ListLiteralExpression e => e.Elements.All(IsLiteral),
    MapLiteralExpression e => e.Entries.All(entry => IsLiteral(entry.Key) && IsLiteral(entry.Value)),
    _ => false,
  };

  private static Variable StructVariable(StructTypeSymbol structType) =>
    new(structType, false, SymbolKind.Struct, structType.Declaration.NameSpan);

  private static Variable FieldVariable(StructField field) =>
    new(field.Type, false, SymbolKind.Field, field.NameSpan);

  // The struct a call creates: `Point(…)` where Point is a struct and no
  // local or function of that name hides it.
  private StructTypeSymbol? StructCreatedBy(CallExpression e) =>
    e.Callee is NameExpression name && Lookup(name.Name) is null ? _structs.GetValueOrDefault(name.Name) : null;

  private TypeSymbol CheckStructCreation(CallExpression e, StructTypeSymbol structType)
  {
    Record(e.Callee.Span, structType.Name, StructVariable(structType));
    var given = CheckFieldArguments(structType, e.Arguments);

    // With positional arguments, which are already reported, the fields they
    // were meant for would only show up again as missing.
    var missing = structType.Fields.Where(f => !f.HasDefault && !given.Contains(f.Name)).Select(f => $"'{f.Name}'")
      .ToList();
    if (missing.Count > 0 && e.Arguments.All(a => a is NamedArgumentExpression))
    {
      var fields = missing.Count == 1 ? $"field {missing[0]}" : $"fields {string.Join(", ", missing[..^1])} and {missing[^1]}";
      _diagnostics.Report($"{structType.Name} is missing {fields}", e.Span,
        related: [new DiagnosticLabel(structType.Declaration.NameSpan, $"{structType.Name} is declared here")]);
    }

    return structType;
  }

  // `name: value` arguments for a struct's fields: each a field of it, once,
  // with a value of its type. Gives the names given.
  private HashSet<string> CheckFieldArguments(StructTypeSymbol structType, IReadOnlyList<Expression> arguments)
  {
    var given = new HashSet<string>();
    foreach (var argument in arguments)
    {
      if (argument is not NamedArgumentExpression named)
      {
        _diagnostics.Report($"write the field's name: {structType.Name}(field: value)", argument.Span);
        CheckExpression(argument);
        continue;
      }

      if (structType.Field(named.Name) is not { } field)
      {
        _diagnostics.Report($"{structType.Name} has no field '{named.Name}'", named.NameSpan);
        CheckExpression(named.Value);
        continue;
      }

      if (!given.Add(named.Name))
      {
        _diagnostics.Report($"'{named.Name}' is given twice", named.NameSpan);
      }

      Record(named.NameSpan, named.Name, FieldVariable(field));
      Expect(field.Type, CheckExpression(named.Value, field.Type), named.Value.Span);
    }

    return given;
  }

  // `p.x`: the field's type; anything but a struct has no fields.
  private TypeSymbol CheckFieldAccess(FieldExpression e)
  {
    var targetType = CheckExpression(e.Target);
    var nameSpan = CalleeNameSpan(e) ?? e.Span;
    switch (targetType)
    {
      case StructTypeSymbol structType when structType.Field(e.Name) is { } field:
        Record(nameSpan, e.Name, FieldVariable(field));
        return field.Type;
      case StructTypeSymbol structType:
        if (e.Name != "")
        {
          _diagnostics.Report($"{structType.Name} has no field '{e.Name}'", nameSpan);
        }

        return TypeSymbol.Unknown;
      case OptionalTypeSymbol { Inner: StructTypeSymbol optional }:
        _diagnostics.Report($"can't read '{e.Name}' of a {optional.Name}? that may be none", e.Target.Span,
          hint: "check it with 'if x != none' or use '?>>'");
        return TypeSymbol.Unknown;
      case var other when other != TypeSymbol.Unknown && other != TypeSymbol.Never && e.Name != "":
        _diagnostics.Report($"{other} has no fields", nameSpan);
        return TypeSymbol.Unknown;
      default:
        return TypeSymbol.Unknown;
    }
  }

  private TypeSymbol CheckWith(WithExpression e)
  {
    var targetType = CheckExpression(e.Target);
    if (targetType is StructTypeSymbol structType)
    {
      CheckFieldArguments(structType, e.Arguments);
      return structType;
    }

    if (targetType != TypeSymbol.Unknown && targetType != TypeSymbol.Never)
    {
      _diagnostics.Report($"expected a struct, found {targetType}", e.Target.Span);
    }

    foreach (var argument in e.Arguments)
    {
      CheckExpression(argument is NamedArgumentExpression named ? named.Value : argument);
    }

    return targetType;
  }

  // `value => p.pos.x`: the field at the end of the path, through structs.
  private TypeSymbol? FieldPathType(TypeSymbol variableType, IReadOnlyList<(string Name, Span Span)> fields)
  {
    var type = variableType;
    foreach (var (name, span) in fields)
    {
      if (type is StructTypeSymbol structType && structType.Field(name) is { } field)
      {
        Record(span, name, FieldVariable(field));
        type = field.Type;
        continue;
      }

      if (type is StructTypeSymbol other)
      {
        _diagnostics.Report($"{other.Name} has no field '{name}'", span);
      }
      else if (type != TypeSymbol.Unknown)
      {
        _diagnostics.Report($"{type} has no fields", span);
      }

      return null;
    }

    return type;
  }
}

using Fors.Syntax;

namespace Fors.Checking;

// Attributes: `@Range(min: 13)` before a declaration is a value of the
// struct it names, checked as that struct's creation, and holding only
// values (literals, lists, maps, tuples, structs and cases), since it is
// read while compiling, before anything runs.
internal partial class TypeChecker
{
  private void CheckAllAttributes()
  {
    foreach (var declaration in _program.Structs)
    {
      CheckAttributes(declaration.Attributes);
      foreach (var field in declaration.Fields.Where(f => f.Attributes.Count > 0))
      {
        CheckAttributes(field.Attributes);
      }
    }

    foreach (var declaration in _program.Enums)
    {
      CheckAttributes(declaration.Attributes);
      foreach (var @case in declaration.Cases)
      {
        CheckAttributes(@case.Attributes);
      }
    }

    foreach (var function in _program.Functions)
    {
      CheckFunctionAttributes(function);
    }

    foreach (var native in _program.NativeFunctions)
    {
      CheckAttributes(native.Attributes);
      CheckParameterAttributes(native.Parameters);
    }

    foreach (var trait in _program.Traits)
    {
      CheckAttributes(trait.Attributes);
      foreach (var function in trait.Functions)
      {
        CheckAttributes(function.Attributes);
        CheckParameterAttributes(function.Parameters);
      }
    }

    foreach (var impl in _program.Impls)
    {
      CheckAttributes(impl.Attributes);
      foreach (var function in impl.Functions)
      {
        CheckFunctionAttributes(function);
      }
    }

    foreach (var alias in _program.TypeAliases)
    {
      CheckAttributes(alias.Attributes);
    }

    foreach (var test in _program.Tests)
    {
      CheckAttributes(test.Attributes);
    }
  }

  private void CheckFunctionAttributes(FunctionDeclaration function)
  {
    CheckAttributes(function.Attributes);
    CheckParameterAttributes(function.Parameters);
  }

  private void CheckParameterAttributes(IReadOnlyList<ParameterDeclaration> parameters)
  {
    foreach (var parameter in parameters)
    {
      CheckAttributes(parameter.Attributes);
    }
  }

  private void CheckAttributes(IReadOnlyList<AttributeNode> attributes)
  {
    foreach (var attribute in attributes)
    {
      CheckAttribute(attribute);
    }
  }

  // The attribute as the creation of its struct, `Range(min: 13)`.
  private void CheckAttribute(AttributeNode attribute)
  {
    if (_structs.GetValueOrDefault(attribute.Name) is not { } definition)
    {
      if (_enumTypes.ContainsKey(attribute.Name) || _typeAliases.ContainsKey(attribute.Name))
      {
        _diagnostics.Report($"'{attribute.Name}' isn't a struct, so it can't be an attribute", attribute.NameSpan);
      }
      else
      {
        _diagnostics.Report($"unknown attribute '{attribute.Name}'", attribute.NameSpan,
          hint: $"an attribute is a struct: declare struct {attribute.Name.Split('.')[^1]} {{ … }}");
      }

      foreach (var argument in attribute.Arguments)
      {
        CheckExpression(argument is NamedArgumentExpression named ? named.Value : argument);
      }

      return;
    }

    foreach (var argument in attribute.Arguments)
    {
      ReportNotAValue(argument is NamedArgumentExpression named ? named.Value : argument);
    }

    AttributeStructs.AddOrUpdate(attribute, definition);

    CheckStructCreation(new CallExpression(Callee(attribute.Name, attribute.NameSpan), attribute.Arguments,
      attribute.Span), definition);

    // a case holding no values given to a field is known while compiling,
    // so code reading the attribute (std.reflect.attribute) can use it
    foreach (var argument in attribute.Arguments.OfType<NamedArgumentExpression>())
    {
      if (argument.Value is NameExpression or FieldExpression && CalleeName(argument.Value) is { } name
          && _caseTable.GetValueOrDefault(name) is { Types.Count: 0 } info)
      {
        AttributeCases.AddOrUpdate(argument.Value, info);
      }
    }
  }

  // `json.Key` as the expression naming it, each part at its place.
  private static Expression Callee(string name, Span span)
  {
    var parts = name.Split('.');
    var start = span.Start;
    Expression? callee = null;
    foreach (var part in parts)
    {
      var end = start with { Index = start.Index + part.Length, Column = start.Column + part.Length };
      var partSpan = new Span(start, end);
      callee = callee is null
        ? new NameExpression(part, partSpan)
        : new FieldExpression(callee, part, new Span(callee.Span.Start, end));
      start = end with { Index = end.Index + 1, Column = end.Column + 1 };
    }

    return callee!;
  }

  // An attribute holds values only: anything that would have to run first
  // is an error.
  private void ReportNotAValue(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression or FloatLiteralExpression or BoolLiteralExpression or NoneLiteralExpression
        or StringLiteralExpression:
      case UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression or FloatLiteralExpression }:
      case NameExpression { Name: var name } when char.IsUpper(name[0]):
      case FieldExpression { Name: var field } when field.Length > 0 && char.IsUpper(field[0]):
        return;
      case ParenthesizedExpression e:
        ReportNotAValue(e.Inner);
        return;
      case ListLiteralExpression e:
        foreach (var element in e.Elements)
        {
          ReportNotAValue(element);
        }

        return;
      case TupleExpression e:
        foreach (var element in e.Elements)
        {
          ReportNotAValue(element);
        }

        return;
      case MapLiteralExpression e:
        foreach (var entry in e.Entries)
        {
          ReportNotAValue(entry.Key);
          ReportNotAValue(entry.Value);
        }

        return;
      case CallExpression { Callee: NameExpression or FieldExpression } e
        when CalleeName(e.Callee) is { } callee && char.IsUpper(callee.Split('.')[^1][0]):
        foreach (var argument in e.Arguments)
        {
          ReportNotAValue(argument is NamedArgumentExpression named ? named.Value : argument);
        }

        return;
      default:
        _diagnostics.Report("an attribute holds only values (text, numbers, lists, maps, tuples, structs and cases)",
          expression.Span);
        return;
    }
  }
}

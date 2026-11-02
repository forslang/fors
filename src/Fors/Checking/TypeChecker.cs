using Fors.Syntax;

namespace Fors.Checking;

internal class TypeChecker(ProgramNode program, DiagnosticBag diagnostics)
{
  private sealed record Variable(TypeSymbol Type, bool Mutable);

  private readonly ProgramNode _program = program;

  private readonly DiagnosticBag _diagnostics = diagnostics;

  // The first scope holds the globals; each block, function body and loop
  // variable pushes one more.
  private readonly List<Dictionary<string, Variable>> _scopes = [[]];

  public void Check()
  {
    var functionTypes = new List<FunctionTypeSymbol>();
    foreach (var function in _program.Functions)
    {
      var type = FunctionType(function.Parameters, function.ReturnType, TypeParameterNames(function.TypeParameters));
      functionTypes.Add(type);
      Globals[function.Name] = new Variable(type, false);
    }

    foreach (var statement in _program.Statements)
    {
      CheckStatement(statement);
    }

    for (var i = 0; i < _program.Functions.Count; i++)
    {
      var function = _program.Functions[i];
      CheckFunctionBody(function.Parameters, functionTypes[i], function.Body);
    }
  }

  private Dictionary<string, Variable> Globals => _scopes[0];

  private void CheckStatement(Statement statement)
  {
    switch (statement)
    {
      case ExpressionStatement s:
        CheckExpression(s.Expression);
        break;
      case BindStatement s:
        Declare(s.Name, CheckExpression(s.Value), s.Mutable);
        break;
      case AssignStatement s:
        CheckExpression(s.Value);
        break;
      case WhileStatement s:
        CheckExpression(s.Condition);
        CheckExpression(s.Body);
        break;
      case BreakStatement s:
        if (s.Value is not null)
        {
          CheckExpression(s.Value);
        }

        break;
      case ContinueStatement:
        break;
    }
  }

  private TypeSymbol CheckExpression(Expression expression)
  {
    switch (expression)
    {
      case NameExpression e:
        return Lookup(e.Name)?.Type ?? TypeSymbol.Unknown;
      case ParenthesizedExpression e:
        return CheckExpression(e.Inner);
      case UnaryExpression e:
        CheckExpression(e.Operand);
        return TypeSymbol.Unknown;
      case BinaryExpression e:
        CheckExpression(e.Left);
        CheckExpression(e.Right);
        return TypeSymbol.Unknown;
      case RangeExpression e:
        CheckExpression(e.Start);
        CheckExpression(e.End);
        return TypeSymbol.Unknown;
      case ListLiteralExpression e:
        foreach (var element in e.Elements)
        {
          CheckExpression(element);
        }

        return TypeSymbol.Unknown;
      case MapLiteralExpression e:
        foreach (var entry in e.Entries)
        {
          CheckExpression(entry.Key);
          CheckExpression(entry.Value);
        }

        return TypeSymbol.Unknown;
      case CallExpression e:
        CheckExpression(e.Callee);
        foreach (var argument in e.Arguments)
        {
          CheckExpression(argument);
        }

        return TypeSymbol.Unknown;
      case FieldExpression e:
        CheckExpression(e.Target);
        return TypeSymbol.Unknown;
      case IfExpression e:
        CheckExpression(e.Condition);
        CheckExpression(e.Then);
        if (e.Else is not null)
        {
          CheckExpression(e.Else);
        }

        return TypeSymbol.Unknown;
      case BlockExpression e:
        return CheckBlock(e);
      case ForExpression e:
        CheckExpression(e.Iterable);
        CheckInScope(e.Variable, TypeSymbol.Unknown, e.Body);
        return TypeSymbol.Unknown;
      case ThenExpression e:
        CheckInScope(e.Variable, CheckExpression(e.Value), e.Body);
        return TypeSymbol.Unknown;
      case LambdaExpression e:
        var type = FunctionType(e.Parameters, e.ReturnType, new HashSet<string>());
        CheckFunctionBody(e.Parameters, type, e.Body);
        return type;
      default:
        return TypeSymbol.Unknown;
    }
  }

  private TypeSymbol CheckBlock(BlockExpression block)
  {
    _scopes.Add([]);
    var type = TypeSymbol.None;
    foreach (var statement in block.Statements)
    {
      if (statement is ExpressionStatement s)
      {
        type = CheckExpression(s.Expression);
      }
      else
      {
        CheckStatement(statement);
        type = TypeSymbol.None;
      }
    }

    _scopes.RemoveAt(_scopes.Count - 1);
    return type;
  }

  // Checks the body with one variable around it, as for and then have.
  private void CheckInScope(string name, TypeSymbol type, BlockExpression body)
  {
    _scopes.Add(new Dictionary<string, Variable> { [name] = new Variable(type, false) });
    CheckExpression(body);
    _scopes.RemoveAt(_scopes.Count - 1);
  }

  private void CheckFunctionBody(IReadOnlyList<ParameterDeclaration> parameters, FunctionTypeSymbol type,
    BlockExpression body)
  {
    var scope = new Dictionary<string, Variable>();
    for (var i = 0; i < parameters.Count; i++)
    {
      scope[parameters[i].Name] = new Variable(type.Parameters[i], false);
    }

    _scopes.Add(scope);
    CheckExpression(body);
    _scopes.RemoveAt(_scopes.Count - 1);
  }

  private FunctionTypeSymbol FunctionType(IReadOnlyList<ParameterDeclaration> parameters, TypeNode? returnType,
    IReadOnlySet<string> typeParameters)
  {
    return new FunctionTypeSymbol(
      [.. parameters.Select(p => TypeSymbol.FromNode(p.Type, typeParameters, _diagnostics))],
      returnType is null ? TypeSymbol.None : TypeSymbol.FromNode(returnType, typeParameters, _diagnostics));
  }

  private static HashSet<string> TypeParameterNames(IReadOnlyList<TypeParameter> typeParameters)
  {
    return [.. typeParameters.Select(p => p.Name)];
  }

  private void Declare(string name, TypeSymbol type, bool mutable)
  {
    _scopes[^1][name] = new Variable(type, mutable);
  }

  private Variable? Lookup(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var variable))
      {
        return variable;
      }
    }

    return null;
  }
}

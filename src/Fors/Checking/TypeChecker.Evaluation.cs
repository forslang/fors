using Fors.Syntax;

namespace Fors.Checking;

internal partial class TypeChecker
{
  // For the debugger: checks an expression typed while the program is
  // paused, after the whole program was checked, as if it stood where the
  // program is paused: the frame's locals, with the types given, over the
  // program's globals. Its errors go to the bag given, not the program's.
  // A top-level variable's type, as the program's end sees it.
  internal TypeSymbol? GlobalType(string name) =>
    Globals.TryGetValue(name, out var variable) && variable.Function is null ? variable.Type : null;

  internal TypeSymbol CheckEvaluation(Expression expression, IReadOnlyList<(string Name, TypeSymbol Type)> locals,
    DiagnosticBag diagnostics)
  {
    var saved = (_diagnostics, _returnType, _inferredReturns, _typeParameters);
    _diagnostics = diagnostics;
    _returnType = null;
    _inferredReturns = null;
    _typeParameters = NoTypeParameters;
    var scope = new Dictionary<string, Variable>();
    foreach (var (name, type) in locals)
    {
      scope[name] = new Variable(type, Mutable: false);
    }

    PushScope(scope, expression.Span.End);
    try
    {
      return CheckExpression(expression);
    }
    finally
    {
      PopScope();
      (_diagnostics, _returnType, _inferredReturns, _typeParameters) = saved;
    }
  }
}

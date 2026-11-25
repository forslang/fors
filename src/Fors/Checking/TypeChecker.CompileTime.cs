using Fors.Syntax;

namespace Fors.Checking;

// `comptime E`: E is worked out while compiling (see Pipeline.Comptime), so
// it may only use what exists then: functions, natives, types, literals,
// values bound from other comptime expressions, and what it declares
// itself. Its value becomes a constant of the program, so it can't be a
// function (yet).
internal partial class TypeChecker
{
  // While a comptime expression is checked: how many scopes were open
  // outside it (names in those are the program's, not known while
  // compiling); -1 outside one.
  private int _comptimeScope = -1;

  private readonly HashSet<string> _comptimeGlobals = [];

  private readonly List<ComptimeExpression> _comptimeExpressions = [];

  private readonly HashSet<ComptimeExpression> _comptimeSeen = new(ReferenceEqualityComparer.Instance);

  // The file's comptime expressions (not those inside others), in the order
  // they were checked.
  internal IReadOnlyList<ComptimeExpression> ComptimeExpressions => _comptimeExpressions;

  private TypeSymbol CheckComptime(ComptimeExpression e)
  {
    var outer = _comptimeScope;
    if (outer < 0)
    {
      _comptimeScope = _scopes.Count;
    }

    var type = CheckExpression(e.Inner);
    _comptimeScope = outer;
    if (outer < 0 && _comptimeSeen.Add(e))
    {
      _comptimeExpressions.Add(e);
      if (Unkeepable(Resolve(type)) is { } what)
      {
        _diagnostics.Report($"a comptime value can't hold {what} (yet)", e.Span,
          hint: "work out data while compiling: numbers, text, lists, maps, sets, tuples, structs and enums");
      }
    }

    return type;
  }

  // What in a type can't become a constant of the program.
  private static string? Unkeepable(TypeSymbol type) => type switch
  {
    FunctionTypeSymbol => "a function",
    _ when type == TypeSymbol.Handle => "a task or channel",
    _ when type == TypeSymbol.Bytes => "bytes",
    ListTypeSymbol t => Unkeepable(t.Element),
    SetTypeSymbol t => Unkeepable(t.Element),
    MapTypeSymbol t => Unkeepable(t.Key) ?? Unkeepable(t.Value),
    OptionalTypeSymbol t => Unkeepable(t.Inner),
    TupleTypeSymbol t => t.Elements.Select(Unkeepable).FirstOrDefault(w => w is not null),
    StructTypeSymbol t => t.Fields.Select(f => Unkeepable(f.Type)).FirstOrDefault(w => w is not null),
    _ => null,
  };

  private void ReportIfNotComptime(string name, Variable variable, Span span)
  {
    if (_comptimeScope < 0)
    {
      return;
    }

    var index = _scopes.FindLastIndex(scope => scope.ContainsKey(name));
    var known = index >= _comptimeScope
                || index == 0 && (variable.Kind == SymbolKind.Function || variable.Declarations is not null
                                  || variable.TraitFunction is not null || _comptimeGlobals.Contains(name));
    if (!known)
    {
      _diagnostics.Report($"'{name}' isn't known while compiling", span,
        hint: "a comptime expression can use functions, types, literals and other comptime values");
    }
  }
}

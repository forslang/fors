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

  // A module's top-level values are there while compiling (a module only
  // declares); the program's own top-level code isn't run then.
  internal bool IsModuleFile { get; init; }

  // The functions each comptime expression names, and the program's own
  // top-level values each function reads (with where), to find a value a
  // comptime expression would reach through the functions it calls.
  private readonly Dictionary<ComptimeExpression, HashSet<Variable>> _comptimeReaches = new(ReferenceEqualityComparer.Instance);

  private HashSet<Variable>? _comptimeReached;

  private readonly Dictionary<Variable, List<(string Name, Span Span)>> _globalReads = new(ReferenceEqualityComparer.Instance);

  private void RecordGlobalRead(string name, Variable variable, Span span)
  {
    if (_currentFunction is null || IsModuleFile || variable.Kind != SymbolKind.Variable
        || variable.Definition is not { Start.File: null } || _comptimeGlobals.Contains(name)
        || _scopes.FindLastIndex(scope => scope.ContainsKey(name)) != 0)
    {
      return;
    }

    if (!_globalReads.TryGetValue(_currentFunction, out var reads))
    {
      _globalReads[_currentFunction] = reads = [];
    }

    reads.Add((name, span));
  }

  // Once every function is checked: a comptime expression whose functions
  // read one of the program's top-level values, which has none yet.
  private void CheckComptimeReads()
  {
    foreach (var (expression, named) in _comptimeReaches)
    {
      var work = new Queue<Variable>(named);
      var seen = new HashSet<Variable>(named, ReferenceEqualityComparer.Instance);
      while (work.TryDequeue(out var function))
      {
        if (_globalReads.TryGetValue(function, out var reads) && reads.Count > 0)
        {
          var (name, span) = reads[0];
          _diagnostics.Report(
            $"'{function.Function?.Name}' reads '{name}', which only has a value when the program runs",
            expression.Span, hint: $"work it out while compiling too: comptime … -> {name}",
            related: [new DiagnosticLabel(span, $"'{name}' is read here")]);
          break;
        }

        foreach (var called in _functionReads.GetValueOrDefault(function) ?? [])
        {
          if (seen.Add(called))
          {
            work.Enqueue(called);
          }
        }
      }
    }
  }

  private TypeSymbol CheckComptime(ComptimeExpression e)
  {
    var outer = _comptimeScope;
    var reached = _comptimeReached;
    if (outer < 0)
    {
      _comptimeScope = _scopes.Count;
      _comptimeReached = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
    }

    var type = CheckExpression(e.Inner);
    _comptimeScope = outer;
    if (outer < 0)
    {
      _comptimeReaches[e] = _comptimeReached!;
      _comptimeReached = reached;
    }

    if (outer < 0 && _comptimeSeen.Add(e))
    {
      _comptimeExpressions.Add(e);
      if (Unkeepable(Resolve(type)) is { } what)
      {
        _diagnostics.Report($"a comptime value can't hold {what} (yet)", e.Span,
          hint: "work out data while compiling: numbers, text, lists, maps, sets, tuples, structs, enums and functions");
      }
    }

    return type;
  }

  // What in a type can't become a constant of the program.
  private static string? Unkeepable(TypeSymbol type) => type switch
  {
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

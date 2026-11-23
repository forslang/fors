using Fors.Syntax;

namespace Fors.Checking;

// A handler std.http serves may not change a mut global: requests would
// share it, which tasks serving them side by side later couldn't allow;
// state goes from request to request through http.serve_state instead.
// The handler passed to serve or serve_state is a lambda or one of the
// file's functions; its code, and that of every function of the file it
// calls (followed through the symbols recorded at their names), is looked
// at once the file is checked, and an `=>` there to a mut global is an
// error. (A module's values are never mut, so only the file's own globals
// matter.)
internal partial class TypeChecker
{
  // The handlers given to serve and serve_state, with the call.
  private readonly List<(Expression Handler, CallExpression Call)> _served = [];

  private void RecordServed(CallExpression e, Variable? callee)
  {
    if (callee is null)
    {
      return;
    }

    var at = ReferenceEquals(callee, _moduleNatives.GetValueOrDefault("std.http.serve")) ? 1
      : ReferenceEquals(callee, _moduleNatives.GetValueOrDefault("std.http.serve_state")) ? 2
      : -1;
    if (at >= 0 && at < e.Arguments.Count)
    {
      _served.Add((Unparenthesized(e.Arguments[at]), e));
    }
  }

  private void CheckHandlersKeepNoState()
  {
    if (_served.Count == 0)
    {
      return;
    }

    var symbols = new Dictionary<Span, CheckedSymbol>();
    foreach (var symbol in _symbols)
    {
      symbols.TryAdd(symbol.Span, symbol);
    }

    var reported = new HashSet<Span>();
    foreach (var (handler, call) in _served)
    {
      var visited = new HashSet<FunctionDeclaration>(ReferenceEqualityComparer.Instance);
      var bodies = new Stack<object>();
      bodies.Push(handler);
      while (bodies.TryPop(out var body))
      {
        foreach (var node in Descendants(body))
        {
          switch (node)
          {
            case NameExpression name when symbols.TryGetValue(name.Span, out var symbol)
                                          && symbol.Function is { } function
                                          && _program.Functions.Any(f => ReferenceEquals(f, function))
                                          && visited.Add(function):
              bodies.Push(function.Body);
              break;
            case AssignStatement assign:
              ReportIfMutGlobal(assign.Name, assign.NameSpan, call, symbols, reported);
              break;
            case TupleAssignStatement assign:
              foreach (var target in TargetNames(assign.Targets))
              {
                ReportIfMutGlobal(target.Name, target.Span, call, symbols, reported);
              }

              break;
          }
        }
      }
    }
  }

  private static IEnumerable<BindingPattern> TargetNames(Pattern pattern) => pattern switch
  {
    BindingPattern binding => [binding],
    TuplePattern tuple => tuple.Elements.SelectMany(TargetNames),
    _ => [],
  };

  private void ReportIfMutGlobal(string name, Span span, CallExpression call, Dictionary<Span, CheckedSymbol> symbols,
    HashSet<Span> reported)
  {
    if (symbols.TryGetValue(span, out var symbol)
        && Globals.TryGetValue(name, out var global)
        && global is { Mutable: true, Definition: { } definition }
        && symbol.Definition == definition
        && reported.Add(span))
    {
      _diagnostics.Report($"a handler can't change the mut global '{name}': requests would share it", span,
        hint: "carry it from request to request with http.serve_state",
        related: [new DiagnosticLabel(call.Span, "the handler is served here")]);
    }
  }
}

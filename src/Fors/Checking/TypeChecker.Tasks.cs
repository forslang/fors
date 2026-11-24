using Fors.Syntax;

namespace Fors.Checking;

// Tasks run side by side, so a task can't use the program's mut globals,
// the one state they could otherwise share: neither read nor change them.
// That makes data races impossible with no locks in the language. (A
// module's values are never mut, so only the file's own globals matter.)
//
// The checker can't know every function a task will run, since function
// values travel (as arguments, in structs, in messages), so in a program
// that runs tasks the rule covers all the code a task could reach: every
// lambda and every function used as a value, the bodies of impls (reached
// through traits) and of trait defaults, and every function of the file
// they call. Only top-level code, and functions it calls by name, may use
// mut globals there. Code given straight to a call that starts a task
// (tasks.spawn, map, both, timeout, http.serve, serve_state) is reported
// as running as a task, anything else as code a task could call.
internal partial class TypeChecker
{
  // Where each call that starts tasks takes its work: the arguments' places.
  private static readonly Dictionary<string, int[]> TaskStarts = new()
  {
    ["std.tasks.spawn"] = [1],
    ["std.tasks.both"] = [0, 1],
    ["std.tasks.map"] = [1],
    ["std.tasks.timeout"] = [1],
    ["std.http.serve"] = [1],
    ["std.http.serve_state"] = [2],
  };

  // The work given to calls that start tasks, with the call.
  private readonly List<(Expression Work, CallExpression Call)> _taskStarts = [];

  private void RecordTaskStart(CallExpression e, Variable? callee)
  {
    if (callee is null)
    {
      return;
    }

    foreach (var (path, places) in TaskStarts)
    {
      if (!ReferenceEquals(callee, _moduleNatives.GetValueOrDefault(path)))
      {
        continue;
      }

      foreach (var place in places)
      {
        if (place < e.Arguments.Count)
        {
          _taskStarts.Add((Unparenthesized(e.Arguments[place]), e));
        }
      }
    }
  }

  private void CheckTasksKeepNoState()
  {
    var runsTasks = _imports.ContainsKey("std.tasks") || _taskStarts.Count > 0;
    if (!runsTasks || !Globals.Values.Any(g => g is { Mutable: true, Definition: not null }))
    {
      return;
    }

    var symbols = new Dictionary<Span, CheckedSymbol>();
    foreach (var symbol in _symbols)
    {
      symbols.TryAdd(symbol.Span, symbol);
    }

    var reported = new HashSet<Span>();

    // First the code given straight to a call starting a task, so it gets
    // the clearer message.
    foreach (var (work, call) in _taskStarts)
    {
      if (BodyOf(work, symbols) is { } body)
      {
        Walk(body, new DiagnosticLabel(work.Span, WorkLabel(work)), true, symbols, reported);
      }
    }

    foreach (var (root, label) in CodeTasksCouldRun(symbols))
    {
      Walk(root, label, false, symbols, reported);
    }
  }

  private static string WorkLabel(Expression work) =>
    work is NameExpression name ? $"'{name.Name}' runs as a task here" : "this runs as a task here";

  // The code an expression given as work runs: a lambda's, or a function's
  // of this file; null for anything else (a variable, a parameter), which
  // CodeTasksCouldRun covers.
  private object? BodyOf(Expression work, Dictionary<Span, CheckedSymbol> symbols) => work switch
  {
    LambdaExpression lambda => lambda,
    NameExpression name when symbols.TryGetValue(name.Span, out var symbol) && symbol.Function is { } function
      => function.Body,
    _ => null,
  };

  // Every lambda, every function of the file used as a value, and the
  // bodies of impls and trait defaults, each with a label saying why.
  private IEnumerable<(object Root, DiagnosticLabel Label)> CodeTasksCouldRun(Dictionary<Span, CheckedSymbol> symbols)
  {
    var everything = new List<object>(_program.Statements);
    everything.AddRange(_program.Functions.Select(f => f.Body));
    everything.AddRange(_program.Impls.SelectMany(i => i.Functions).Select(f => f.Body));
    everything.AddRange(_program.Traits.SelectMany(t => t.Functions).Select(f => f.Default?.Body).OfType<object>());
    everything.AddRange(_program.Tests.Select(t => t.Body));

    var callees = new HashSet<NameExpression>(ReferenceEqualityComparer.Instance);
    var nodes = everything.SelectMany(Descendants).ToList();
    foreach (var node in nodes)
    {
      if (node is CallExpression { Callee: var callee } && Unparenthesized(callee) is NameExpression name)
      {
        callees.Add(name);
      }
    }

    foreach (var node in nodes)
    {
      switch (node)
      {
        case LambdaExpression lambda:
          yield return (lambda, new DiagnosticLabel(lambda.Span, "a task could call this lambda"));
          break;
        case NameExpression name when !callees.Contains(name)
                                      && symbols.TryGetValue(name.Span, out var symbol)
                                      && symbol.Function is { } function:
          yield return (function.Body, new DiagnosticLabel(name.Span, $"'{name.Name}' is a value here, which a task could call"));
          break;
      }
    }

    foreach (var function in _program.Impls.SelectMany(i => i.Functions))
    {
      yield return (function.Body, new DiagnosticLabel(function.NameSpan, "a task could call this through its trait"));
    }

    foreach (var function in _program.Traits.SelectMany(t => t.Functions).Select(f => f.Default).OfType<FunctionDeclaration>())
    {
      yield return (function.Body, new DiagnosticLabel(function.NameSpan, "a task could call this through its trait"));
    }
  }

  // Reports every use of a mut global in the code, and in the functions of
  // the file it calls.
  private void Walk(object root, DiagnosticLabel label, bool runsAsTask, Dictionary<Span, CheckedSymbol> symbols,
    HashSet<Span> reported)
  {
    var visited = new HashSet<FunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var bodies = new Stack<object>();
    bodies.Push(root);
    while (bodies.TryPop(out var body))
    {
      foreach (var node in Descendants(body))
      {
        switch (node)
        {
          case NameExpression name when symbols.TryGetValue(name.Span, out var symbol):
            if (symbol.Function is { } function && visited.Add(function))
            {
              bodies.Push(function.Body);
            }

            ReportIfMutGlobal(name.Name, name.Span, symbols, label, runsAsTask, reported);
            break;
          case AssignStatement assign:
            ReportIfMutGlobal(assign.Name, assign.NameSpan, symbols, label, runsAsTask, reported);
            break;
          case TupleAssignStatement assign:
            foreach (var target in TargetNames(assign.Targets))
            {
              ReportIfMutGlobal(target.Name, target.Span, symbols, label, runsAsTask, reported);
            }

            break;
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

  private void ReportIfMutGlobal(string name, Span span, Dictionary<Span, CheckedSymbol> symbols,
    DiagnosticLabel label, bool runsAsTask, HashSet<Span> reported)
  {
    if (!symbols.TryGetValue(span, out var symbol)
        || !Globals.TryGetValue(name, out var global)
        || global is not { Mutable: true, Definition: { } definition }
        || symbol.Definition != definition
        || !reported.Add(span))
    {
      return;
    }

    var message = runsAsTask
      ? $"a task can't use the mut global '{name}'"
      : $"this program runs tasks, so code a task could run can't use the mut global '{name}'";
    _diagnostics.Report(message, span,
      hint: "pass the value in, or keep the state in a task of its own, as http.serve_state does for a server",
      related: [label, new DiagnosticLabel(definition, $"'{name}' is bound here")],
      notes: ["tasks run at the same time, so they can't share a variable that changes"]);
  }
}

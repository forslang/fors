using System.Runtime.CompilerServices;
using Fors.Bytecode;
using Fors.Checking;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors;

// `comptime E`: worked out while compiling. Once the program is checked,
// it is compiled one more time without its top-level code, each comptime
// expression bound to a hidden global (`comptime·3`), and a top-level
// `comptime f() -> table` kept as a bind so later ones can use `table`.
// That runs on the VM here, with only computing and reading allowed; the
// hidden globals are read back, and the final compile has each value as a
// constant (both backends: ComptimeValues). A runtime error while
// compiling is a compile error; what it prints is a note.
public static partial class Pipeline
{
  private static readonly TimeSpan ComptimeLimit = TimeSpan.FromSeconds(30);

  private const char Marker = '\u0001';

  private static ProgramNode ComptimeProgram(TypeChecker checker, IReadOnlyDictionary<ComptimeExpression, int> ids)
  {
    var program = checker.Program;
    var statements = new List<Statement>();
    var bound = new HashSet<ComptimeExpression>(ReferenceEqualityComparer.Instance);
    // a marker in the output before each, so what it prints is told apart
    // (`write` being the prelude's, unless the file has its own)
    var marked = !program.Functions.Any(f => f.Name == "write");
    void Mark(int id, Span span)
    {
      if (marked)
      {
        statements.Add(new ExpressionStatement(new CallExpression(new NameExpression("write", span),
          [new StringLiteralExpression($"{Marker}{id}{Marker}", span)], span), span));
      }
    }

    foreach (var statement in program.Statements)
    {
      if (statement is BindStatement { Value: ComptimeExpression value } bind && ids.TryGetValue(value, out var id))
      {
        Mark(id, value.Span);
        statements.Add(bind);
        statements.Add(new BindStatement(new NameExpression(bind.Name, bind.NameSpan), $"comptime·{id}", value.Span,
          false, value.Span));
        bound.Add(value);
      }
    }

    foreach (var expression in checker.ComptimeExpressions.Where(e => !bound.Contains(e)))
    {
      Mark(ids[expression], expression.Span);
      statements.Add(new BindStatement(expression, $"comptime·{ids[expression]}", expression.Span, false,
        expression.Span));
    }

    return program with { Statements = statements };
  }

  private static void RunComptime(IReadOnlyList<ComptimeExpression> expressions, DiagnosticBag bag,
    List<Diagnostic> found, Func<Chunk> compile)
  {
    var chunk = compile();
    if (bag.Any())
    {
      return;
    }

    var output = new StringWriter { NewLine = "\n" };
    Diagnostic? failure = null;
    VirtualMachine? vm = null;
    var thread = new Thread(() =>
    {
      vm = new VirtualMachine(chunk, output, output, TextReader.Null, []) { CompileTime = true };
      failure = vm.Run();
    }, 256 * 1024 * 1024) { IsBackground = true };
    thread.Start();
    if (!thread.Join(ComptimeLimit))
    {
      bag.Report($"working this out while compiling took longer than {ComptimeLimit.TotalSeconds:0} seconds",
        expressions[0].Span);
      return;
    }

    if (failure is not null)
    {
      bag.Report(failure.Message, failure.Span, hint: failure.Hint, notes: ["while compiling a comptime expression"]);
      return;
    }

    if (vm!.ExitCode is not null)
    {
      return;
    }

    // each comptime expression's output, after its marker
    var pieces = output.ToString().Split(Marker);
    var printed = new Dictionary<int, string> { [0] = pieces[0] };
    for (var i = 1; i + 1 < pieces.Length; i += 2)
    {
      if (int.TryParse(pieces[i], out var id))
      {
        printed[id] = printed.GetValueOrDefault(id, "") + pieces[i + 1];
      }
    }

    foreach (var (id, text) in printed.Where(p => p.Value.Length > 0))
    {
      found.Add(new Diagnostic("printed while compiling", expressions[id].Span,
        Notes: [.. text.TrimEnd('\n').Split('\n')], Severity: DiagnosticSeverity.Warning));
    }

    // the hidden globals' slots (other keys may repeat: each module has its
    // own copies of the standard functions it uses)
    var slots = chunk.GlobalKeys.Where(k => k.Value.Contains("value:comptime·", StringComparison.Ordinal))
      .ToDictionary(k => k.Value, k => k.Key);
    for (var i = 0; i < expressions.Count; i++)
    {
      var key = slots.Keys.FirstOrDefault(k => k.EndsWith($"value:comptime·{i}#1", StringComparison.Ordinal));
      if (key is not null)
      {
        ComptimeValues.Set(expressions[i], vm.Globals[slots[key]]);
      }
    }
  }
}

// What each comptime expression was worked out to, for the compilers.
internal static class ComptimeValues
{
  private static readonly ConditionalWeakTable<ComptimeExpression, StrongBox<Value>> Values = new();

  public static void Set(ComptimeExpression expression, Value value) =>
    Values.AddOrUpdate(expression, new StrongBox<Value>(value));

  public static bool TryGet(ComptimeExpression expression, out Value value)
  {
    if (Values.TryGetValue(expression, out var box))
    {
      value = box.Value;
      return true;
    }

    value = default;
    return false;
  }
}

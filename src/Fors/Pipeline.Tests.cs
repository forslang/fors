using Fors.Bytecode;
using Fors.Runtime;

namespace Fors;

// One test's result. Failure is null when it passed; Expected and Actual are
// the values of a failed assert_eq, as print shows them; Output is what the
// test printed (and what dbg wrote).
public sealed record TestResult(
  string Name,
  Span Span,
  Diagnostic? Failure,
  string? Expected,
  string? Actual,
  string Output)
{
  public bool Passed => Failure is null;
}

// A file's tests: none run when it has errors (Diagnostics).
public sealed record TestRunResult(
  IReadOnlyList<Diagnostic> Diagnostics,
  IReadOnlyList<Diagnostic> Warnings,
  IReadOnlyList<TestResult> Tests);

public static partial class Pipeline
{
  // Whether the file declares tests; it is only parsed, so a file without
  // any is never compiled by `fors test`.
  public static bool HasTests(string source) => Parse(source).Program.Tests.Count > 0;

  // The names of the file's tests, in order; it is only parsed.
  public static IReadOnlyList<string> TestNames(string source) => [.. Parse(source).Program.Tests.Select(t => t.Name)];

  // Runs the file's tests, each on its own: the code before the top-level
  // statements runs first (the modules' code, the functions being set up),
  // then the test, so tests never see the top-level code and never see each
  // other's changes. A failure stops only its own test. only picks the
  // tests to run by name (all of them without it).
  public static TestRunResult Test(string source, string? path = null, Func<string, bool>? only = null)
  {
    if (!TryCompile(source, SourceKind.Program, path, null, out var chunk, out var diagnostics, out var warnings))
    {
      return new TestRunResult(diagnostics, warnings, []);
    }

    var results = new List<TestResult>();
    foreach (var test in chunk.Tests.Where(t => only?.Invoke(t.Name) ?? true))
    {
      var output = new StringWriter { NewLine = "\n" };
      var vm = new VirtualMachine(TestEntry(chunk, test), output, output, TextReader.Null);
      var failure = vm.Run();
      if (failure is null && vm.ExitCode is { } code)
      {
        failure = new Diagnostic($"the test called exit({code})", test.Span);
      }

      results.Add(new TestResult(test.Name, test.Span, failure, vm.Assertion?.Expected, vm.Assertion?.Actual,
        output.ToString()));
    }

    return new TestRunResult([], warnings, results);
  }

  // A chunk that runs the program's code up to its statements, then calls
  // the test: the same instructions and constants, so slots and jumps keep
  // their meaning.
  private static Chunk TestEntry(Chunk program, CompiledTest test)
  {
    var entry = new Chunk
    {
      GlobalCount = program.GlobalCount,
      ProjectFolder = program.ProjectFolder,
      SourcePath = program.SourcePath,
      Configuration = program.Configuration,
    };
    for (var i = 0; i < program.StatementsStart; i++)
    {
      var instruction = program.Instructions[i];
      entry.Add(instruction.Op, program.Spans[i], instruction.Operand);
    }

    foreach (var constant in program.Constants)
    {
      entry.AddConstant(constant);
    }

    var function = entry.AddConstant(Value.Function(test.Function));
    entry.Add(OpCode.Constant, test.Span, function);
    entry.Add(OpCode.Call, test.Span, 0);
    entry.Add(OpCode.Pop, test.Span);
    return entry;
  }
}

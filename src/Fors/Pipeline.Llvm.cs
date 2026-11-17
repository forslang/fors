using Fors.Checking;
using Fors.Llvm;
using Fors.Syntax;

namespace Fors;

// The program as textual LLVM IR (the native backend, still experimental),
// or the diagnostics of compiling it: the usual errors first, then what
// --experimental-llvm doesn't support.
public sealed record LlvmResult(string Text, IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<Diagnostic> Warnings);

public static partial class Pipeline
{
  // sourceName is the source's path, as given, which runtime errors name.
  public static LlvmResult EmitLlvm(string source, string sourceName)
  {
    var (program, types, warnings, diagnostics) = CheckProgram(source, sourceName);
    if (program is null || types is null)
    {
      return new LlvmResult("", diagnostics ?? [], warnings);
    }

    var bag = new DiagnosticBag();
    var text = new LlvmEmitter(sourceName, types, bag).Emit(program);
    return text is null
      ? new LlvmResult("", [.. bag.OrderBy(d => d.Span.Start.Index)], warnings)
      : new LlvmResult(text, [], warnings);
  }

  // The program as the checker checked it, with the type it found for each
  // expression; or the diagnostics of compiling it as usual, when it doesn't
  // compile.
  internal static (ProgramNode? Program, IReadOnlyDictionary<Expression, TypeSymbol>? Types,
    IReadOnlyList<Diagnostic> Warnings, IReadOnlyList<Diagnostic>? Diagnostics) CheckProgram(string source,
      string? path)
  {
    ProgramNode? program = null;
    IReadOnlyDictionary<Expression, TypeSymbol>? types = null;
    if (!TryCompile(source, SourceKind.Program, path, null, out _, out var diagnostics, out var warnings,
          onChecked: (checkedProgram, checker) => (program, types) = (checkedProgram, checker.ExpressionTypes)))
    {
      return (null, null, warnings, diagnostics);
    }

    return (program, types, warnings, null);
  }
}

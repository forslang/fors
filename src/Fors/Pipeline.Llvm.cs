using Fors.Llvm;

namespace Fors;

// The program as textual LLVM IR (the LLVM experiment), or the diagnostics
// of compiling it: the usual errors first, then what --experimental-llvm doesn't support.
public sealed record LlvmResult(string Text, IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<Diagnostic> Warnings);

public static partial class Pipeline
{
  // sourceName is the source's path, as given, which runtime errors name.
  public static LlvmResult EmitLlvm(string source, string sourceName)
  {
    if (!TryCompile(source, SourceKind.Program, sourceName, null, out _, out var diagnostics, out var warnings))
    {
      return new LlvmResult("", diagnostics, warnings);
    }

    var bag = new DiagnosticBag();
    var text = new LlvmEmitter(sourceName, bag).Emit(Parse(source).Program);
    return text is null
      ? new LlvmResult("", [.. bag.OrderBy(d => d.Span.Start.Index)], warnings)
      : new LlvmResult(text, [], warnings);
  }
}

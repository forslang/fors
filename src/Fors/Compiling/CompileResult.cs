using Fors.Bytecode;

namespace Fors.Compiling;

// Diagnostics are the errors, which stop the program; Warnings never do.
// The disassembly is written out when asked for (`fors run --bytecode`, and
// tests), not on every compile: the editor compiles on every change.
public sealed record CompileResult(IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<Diagnostic> Warnings)
{
  private readonly Chunk? _chunk;

  private string? _disassembly;

  internal CompileResult(Chunk chunk, IReadOnlyList<Diagnostic> warnings) : this([], warnings)
  {
    _chunk = chunk;
  }

  // The bytecode as text, "" when the program doesn't compile.
  public string Disassembly => _disassembly ??= _chunk is null ? "" : Disassembler.Disassemble(_chunk);
}

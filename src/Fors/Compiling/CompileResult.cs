namespace Fors.Compiling;

// Diagnostics are the errors, which stop the program; Warnings never do.
public record CompileResult(string Disassembly, IReadOnlyList<Diagnostic> Diagnostics,
  IReadOnlyList<Diagnostic> Warnings);

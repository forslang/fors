namespace Seblang.Compiling;

public record CompileResult(string Disassembly, IReadOnlyList<Diagnostic> Diagnostics);

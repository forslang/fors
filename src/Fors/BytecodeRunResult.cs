namespace Fors;

public record BytecodeRunResult(string? FileError, string? SourceName, IReadOnlyList<Diagnostic> Diagnostics);

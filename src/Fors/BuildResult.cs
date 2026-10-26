namespace Fors;

public record BuildResult(byte[] Bytes, IReadOnlyList<Diagnostic> Diagnostics);

namespace Fors;

// Diagnostics are the errors, which leave no bytes; Warnings never do.
public record BuildResult(byte[] Bytes, IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<Diagnostic> Warnings);

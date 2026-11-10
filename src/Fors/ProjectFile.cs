namespace Fors;

// What a project file (`fors.project`) says, or what is wrong with it:
// Name and Version are null when Diagnostics has errors.
public sealed record ProjectFile(string? Name, string? Version, IReadOnlyList<Diagnostic> Diagnostics);

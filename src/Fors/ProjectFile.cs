namespace Fors;

// What a project file (`fors.project`) says, or what is wrong with it:
// Name, Version and Main are null when Diagnostics has errors. Main is the
// main file's path relative to the project file.
public sealed record ProjectFile(string? Name, string? Version, IReadOnlyList<Diagnostic> Diagnostics)
{
  public string? Main { get; init; }
}

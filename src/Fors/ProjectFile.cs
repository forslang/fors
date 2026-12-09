namespace Fors;

// What a project file (`fors.project`) says, or what is wrong with it:
// Name, Version and Main are null when Diagnostics has errors. Main is the
// main file's path relative to the project file, Lib the file other
// projects get with `use pkg.<name>`.
public sealed record ProjectFile(string? Name, string? Version, IReadOnlyList<Diagnostic> Diagnostics)
{
  public string? Main { get; init; }
  public string Lib { get; init; } = "lib.fors";
  public IReadOnlyList<DependencyInfo> Dependencies { get; init; } = [];
  public IReadOnlyList<ProgramInfo> Programs { get; init; } = [];

  // What `fors run` sets in the program's environment: the files to read
  // (relative to the project file) and the values committed in the file.
  public IReadOnlyList<string> EnvFiles { get; init; } = [".env"];
  public IReadOnlyDictionary<string, string> RunEnv { get; init; } = new Dictionary<string, string>();
}

// A package a project uses, by the name its code uses it under (`use
// pkg.png`): a Git repository at a version, or a folder relative to the
// project file.
public sealed record DependencyInfo(string Name, string? Git, string? Version, string? Path);

// A program the project builds besides its main one: its name (the folder
// it is built into, build/<configuration>/<name>), its file relative to the
// project file, and its target, "native" or "wasm".
public sealed record ProgramInfo(string Name, string Main, string Target);

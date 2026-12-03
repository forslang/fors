using Fors.Cli.Commands;

namespace Fors.Cli;

// A project's other programs (`programs:` in its fors.project), each built
// into a folder of its own, build/<configuration>/<name>: a native one as
// <name> there, a wasm one as <name>.wasm with its loader <name>.mjs, its
// IR and stamp beside the folder, since a server may serve the folder.
// `fors build` builds them with the main program, `fors run` before running
// it; like the main program, only what changed is built again.
public static class ProjectPrograms
{
  // Set for a `fors run` the watcher starts, which built them already.
  public const string BuiltVariable = "FORS_PROGRAMS_BUILT";

  // When `path` is the main file of a project with other programs, builds
  // them; true when there is nothing to build or all of them built. With
  // `say`, each one built says so, as `fors build` does.
  public static bool BuildFor(string path, NativeConfiguration configuration, ErrorFormat format, bool say = false)
  {
    if (Environment.GetEnvironmentVariable(BuiltVariable) is "1")
    {
      return true;
    }

    if (!ProjectCheck.TryRead(path, format, out var project))
    {
      return false;
    }

    if (project is not { } found || found.File.Programs.Count == 0 || !IsMain(path, found))
    {
      return true;
    }

    return Build(found.Root, found.File, configuration, format, say);
  }

  public static bool Build(string root, ProjectFile project, NativeConfiguration configuration, ErrorFormat format,
    bool say)
  {
    foreach (var program in project.Programs)
    {
      var timer = System.Diagnostics.Stopwatch.StartNew();
      var path = Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.Combine(root, program.Main));
      if (!File.Exists(path))
      {
        ConsoleWriter.Fail($"the program '{program.Name}' has no {program.Main}");
        return false;
      }

      if (!Source.TryRead(path, out var source, out var error))
      {
        ConsoleWriter.Fail(error);
        return false;
      }

      var name = ConfigurationOption.Name(configuration);
      var folder = Path.GetRelativePath(Directory.GetCurrentDirectory(),
        Pipeline.ProgramFolder(root, name, program.Name));
      string? built;
      if (program.Target == "wasm")
      {
        built = WasmBuild.TryBuild(path, source, Path.Combine(folder, program.Name), true, format, configuration,
          ir: folder + ".ll");
      }
      else
      {
        var native = NativeBuild.TryBuild(path, source, Path.Combine(folder, program.Name), true, format, configuration);
        if (native.Fallback is { } reason)
        {
          ConsoleWriter.Fail($"can't build the program '{program.Name}': {reason}");
          return false;
        }

        built = native.Executable;
      }

      if (built is null)
      {
        return false;
      }

      if (say)
      {
        timer.Stop();
        ConsoleWriter.WriteBuildSuccess(path, built, timer.Elapsed);
      }
    }

    return true;
  }

  // Whether the file is the project's main file, ignoring case except on
  // Linux, as the file systems do.
  private static bool IsMain(string path, (string Root, ProjectFile File) project) =>
    project.File.Main is { } main
    && string.Equals(Path.GetFullPath(path), Path.GetFullPath(Path.Combine(project.Root, main)),
      OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}

namespace Fors.Cli;

// A file inside a project (a folder with a `fors.project` above it) only
// runs or builds when the project file is right, so a broken one is seen.
// Without a file, `run` and `build` start from the project's main file.
public static class ProjectCheck
{
  public static bool IsValid(string sourcePath, ErrorFormat format)
  {
    if (Pipeline.FindProject(sourcePath) is not { } projectPath)
    {
      return true;
    }

    // Shown like the source path was given: absolute, or from the folder
    // fors runs in.
    var shown = Path.IsPathFullyQualified(sourcePath) ? projectPath : Relative(projectPath);
    return Read(projectPath, shown, format) is not null;
  }

  // The main file of the project around the current folder, as a path
  // from it, with the project's name; null (after saying why) when there
  // is no project, its file is broken, or its main file doesn't exist.
  public static (string Path, string Name)? FindMain(ErrorFormat format)
  {
    var here = Path.Combine(Directory.GetCurrentDirectory(), FileExtensions.Source);
    if (Pipeline.FindProject(here) is not { } projectPath)
    {
      ConsoleWriter.Fail($"no file given, and no {Pipeline.ProjectFileName} here or above to find a main file in");
      return null;
    }

    if (Read(projectPath, Relative(projectPath), format) is not { Main: { } main, Name: { } name })
    {
      return null;
    }

    var mainPath = Path.Combine(Path.GetDirectoryName(projectPath)!, main);
    if (!File.Exists(mainPath))
    {
      ConsoleWriter.Fail($"this project has no {main}: run a file (fors run day1{FileExtensions.Source}), "
                         + $"or name one with main: in {Relative(projectPath)}");
      return null;
    }

    return (Relative(mainPath), name);
  }

  private static ProjectFile? Read(string projectPath, string shown, ErrorFormat format)
  {
    if (!Source.TryRead(projectPath, out var text, out var error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    var project = Pipeline.ReadProject(text);
    if (project.Diagnostics.Count == 0)
    {
      return project;
    }

    DiagnosticsReporter.Report(project.Diagnostics, shown, text, format);
    return null;
  }

  private static string Relative(string path) => Path.GetRelativePath(Directory.GetCurrentDirectory(), path);
}

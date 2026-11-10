namespace Fors.Cli;

// A file inside a project (a folder with a `fors.project` above it) only
// runs or builds when the project file is right, so a broken one is seen.
public static class ProjectCheck
{
  public static bool IsValid(string sourcePath, ErrorFormat format)
  {
    if (Pipeline.FindProject(sourcePath) is not { } projectPath)
    {
      return true;
    }

    if (!Source.TryRead(projectPath, out var text, out var error))
    {
      ConsoleWriter.Fail(error);
      return false;
    }

    var project = Pipeline.ReadProject(text);
    if (project.Diagnostics.Count == 0)
    {
      return true;
    }

    // Shown like the source path was given: absolute, or from the folder
    // fors runs in.
    var shown = Path.IsPathFullyQualified(sourcePath)
      ? projectPath
      : Path.GetRelativePath(Directory.GetCurrentDirectory(), projectPath);
    DiagnosticsReporter.Report(project.Diagnostics, shown, text, format);
    return false;
  }
}

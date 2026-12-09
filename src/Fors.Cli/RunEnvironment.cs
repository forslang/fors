namespace Fors.Cli;

// The variables `fors run` adds to a program's environment, for
// development: fors.project's `run_env`, then each of its `env_files` (or
// the file `--env-file` names instead), a later one winning over an earlier
// one. A variable the real environment already has wins over all of them,
// as the program reads it (natively the child process's environment only
// gains names it lacks; on the VM they are read after the real ones).
// `fors build` and `fors test` never read them.
public static class RunEnvironment
{
  // The variables, and every file looked at (to watch them), or null after
  // showing the errors: a malformed line, or an `--env-file` that isn't there.
  public static (Dictionary<string, string> Values, IReadOnlyList<string> Files)? Load(string sourcePath,
    string? envFile, ErrorFormat format)
  {
    if (!ProjectCheck.TryRead(sourcePath, format, out var project, fetch: false))
    {
      return null;
    }

    var values = new Dictionary<string, string>(
      OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    var root = project?.Root ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
    foreach (var (name, value) in project?.File.RunEnv ?? new Dictionary<string, string>())
    {
      values[name] = value;
    }

    var files = envFile is not null
      ? [Path.GetFullPath(envFile)]
      : (project?.File.EnvFiles ?? [".env"]).Select(file => Path.GetFullPath(file, root)).ToList();
    var ok = true;
    foreach (var file in files)
    {
      if (!File.Exists(file))
      {
        if (envFile is not null)
        {
          ConsoleWriter.Fail($"there is no env file at '{envFile}'");
          ok = false;
        }

        continue;
      }

      if (!Source.TryRead(file, out var text, out var error))
      {
        ConsoleWriter.Fail(error);
        ok = false;
        continue;
      }

      var parsed = DotEnv.Parse(text);
      if (parsed.Diagnostics.Count > 0)
      {
        var shown = Path.IsPathFullyQualified(sourcePath) ? file : Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
        DiagnosticsReporter.Report(parsed.Diagnostics, shown, text, format);
        ok = false;
        continue;
      }

      foreach (var (name, value) in parsed.Values)
      {
        values[name] = value;
      }
    }

    return ok ? (values, files) : null;
  }
}

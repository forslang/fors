using Fors.Syntax;

namespace Fors.Cli.Commands;

// `fors new demo --template <source>`: a project made from a template a
// package ships. A template is a folder under the package's `templates/`,
// a working project of its own (so the package can build and test it),
// usually using the package by a path back to it (`Dependency(path:
// "../..")`). Making a project copies it, names it, and points that
// dependency at where the package came from: the repository at its latest
// version, or the folder. `<source>#name` picks one of several templates.
public static class Templates
{
  // Never copied: what building, fetching and version control leave.
  private static readonly HashSet<string> Skipped =
    [BuildCommand.BuildFolder, "bin", "obj", "node_modules", Pipeline.LockFileName];

  public static int Make(string name, string folder, string source)
  {
    var hash = source.LastIndexOf('#');
    var (from, chosen) = hash > 0 ? (source[..hash], source[(hash + 1)..]) : (source, null);

    if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
    {
      return ConsoleWriter.Fail($"'{folder}' already exists and isn't empty: a template makes a new project");
    }

    string package;
    string dependency;
    try
    {
      if (Directory.Exists(from))
      {
        package = Path.GetFullPath(from);
        var relative = Path.GetRelativePath(Path.GetFullPath(folder), package).Replace(Path.DirectorySeparatorChar, '/');
        dependency = $"Dependency(path: {Quoted(relative)})";
      }
      else
      {
        var (checkout, version) = Packages.Checkout(from, Console.Out);
        package = checkout;
        dependency = $"Dependency(git: {Quoted(from)}, version: {Quoted(version.ToString())})";
      }
    }
    catch (Packages.FetchError error)
    {
      return ConsoleWriter.Fail(error.Message);
    }

    var templates = Path.Combine(package, "templates");
    var names = Directory.Exists(templates)
      ? Directory.EnumerateDirectories(templates).Select(Path.GetFileName).OfType<string>().Order().ToList()
      : [];
    if (names.Count == 0)
    {
      return ConsoleWriter.Fail($"{from} has no templates (folders under templates/)");
    }

    var picked = chosen ?? (names.Count == 1 ? names[0] : names.Contains("app") ? "app" : null);
    if (picked is null || !names.Contains(picked))
    {
      var list = string.Join(", ", names);
      return ConsoleWriter.Fail(picked is null
        ? $"{from} has several templates: pick one with {from}#name ({list})"
        : $"{from} has no template '{picked}' (it has {list})");
    }

    var template = Path.Combine(templates, picked);
    try
    {
      Copy(template, folder);
      var projectPath = Path.Combine(folder, Pipeline.ProjectFileName);
      var text = File.Exists(projectPath) ? File.ReadAllText(projectPath) : $"Project(name: \"{name}\")\n";
      var edited = Rewritten(text, name, template, package, dependency);
      File.WriteAllText(projectPath, Pipeline.Format(edited) is { Formatted: true } formatted ? formatted.Text : edited);

      var gitignore = Path.Combine(folder, ".gitignore");
      if (!File.Exists(gitignore))
      {
        File.WriteAllText(gitignore, NewCommand.GitIgnore);
      }
    }
    catch (UnauthorizedAccessException)
    {
      return ConsoleWriter.Fail($"can't write to '{folder}': permission denied");
    }
    catch (IOException ex)
    {
      return ConsoleWriter.Fail($"can't write to '{folder}': {ex.Message}");
    }

    ConsoleWriter.WriteCreated(name, folder, []);
    return ExitCode.Success;
  }

  // The template's project file named `name`, its dependencies by a path
  // to the package pointing where the package came from.
  private static string Rewritten(string text, string name, string template, string package, string dependency)
  {
    var parsed = Pipeline.Parse(text);
    if (parsed.Program.Statements is not [ExpressionStatement { Expression: CallExpression call }])
    {
      return text;
    }

    var changes = new List<(Span Span, string Text)>();
    var nameArgument = call.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "name");
    if (nameArgument is not null)
    {
      changes.Add((nameArgument.Value.Span, Quoted(name)));
    }

    if (call.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "dependencies")
        is { Value: MapLiteralExpression map })
    {
      foreach (var entry in map.Entries)
      {
        if (entry.Value is CallExpression dependencyCall
            && dependencyCall.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "path")
              is { Value: StringLiteralExpression path }
            && SameFolder(Path.GetFullPath(Path.Combine(template, path.Value)), package))
        {
          changes.Add((entry.Value.Span, dependency));
        }
      }
    }

    foreach (var (span, replacement) in changes.OrderByDescending(c => c.Span.Start.Index))
    {
      text = text[..span.Start.Index] + replacement + text[span.End.Index..];
    }

    return text;
  }

  private static bool SameFolder(string a, string b) =>
    string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
      OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

  private static void Copy(string from, string to)
  {
    Directory.CreateDirectory(to);
    foreach (var file in Directory.EnumerateFiles(from))
    {
      var fileName = Path.GetFileName(file);
      if (!Skipped.Contains(fileName))
      {
        File.Copy(file, Path.Combine(to, fileName));
      }
    }

    foreach (var directory in Directory.EnumerateDirectories(from))
    {
      var directoryName = Path.GetFileName(directory);
      var link = new DirectoryInfo(directory).LinkTarget is not null;
      if (!link && !directoryName.StartsWith('.') && !Skipped.Contains(directoryName))
      {
        Copy(directory, Path.Combine(to, directoryName));
      }
    }
  }

  private static string Quoted(string text) =>
    $"\"{text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("{", "\\{")}\"";
}

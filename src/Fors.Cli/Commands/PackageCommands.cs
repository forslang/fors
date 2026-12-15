using System.CommandLine;
using Fors.Syntax;

namespace Fors.Cli.Commands;

// `fors fetch`: fetches the packages of the project around the current
// folder as fors.lock says (choosing and locking any new ones), so a
// deleted .fors folder comes back exactly as it was.
public class FetchCommand : Command
{
  public FetchCommand() : base("fetch", "fetches the project's packages, as fors.lock says")
  {
    SetAction(_ => PackageCommands.Here() is var (root, project) && Packages.Fetch(root, project, Console.Out)
      ? ExitCode.Success
      : ExitCode.Failure);
  }
}

// `fors update [names…]`: moves the project's Git dependencies (the named
// ones, or all) to their repositories' latest versions in fors.project,
// then fetches, as `go get -u` does.
public class UpdateCommand : Command
{
  private readonly Argument<string[]> _names = new("names")
  {
    Description = "the packages to update (all when left out)",
    Arity = ArgumentArity.ZeroOrMore,
  };

  public UpdateCommand() : base("update", "moves the project's packages to their latest versions")
  {
    Add(_names);
    SetAction(Run);
  }

  private int Run(ParseResult result)
  {
    if (PackageCommands.Here() is var (root, project))
    {
      return Update(root, project, result.GetValue(_names) ?? []);
    }

    // outside a project, the update meant may be fors's own
    if (Pipeline.FindProject(Path.Combine(Directory.GetCurrentDirectory(), FileExtensions.Source)) is null)
    {
      ConsoleWriter.WriteNote("`fors self update` updates fors itself");
    }

    return ExitCode.Failure;
  }

  public static int Update(string root, ProjectFile project, string[] names)
  {
    {
      if (names.FirstOrDefault(n => project.Dependencies.All(d => d.Name != n)) is { } unknown)
      {
        return ConsoleWriter.Fail($"this project has no dependency named '{unknown}'");
      }

      var projectPath = Path.Combine(root, Pipeline.ProjectFileName);
      var text = File.ReadAllText(projectPath);
      var changed = 0;
      try
      {
        foreach (var dependency in project.Dependencies.Where(d =>
                   d.Git is not null && (names.Length == 0 || names.Contains(d.Name))))
        {
          var current = PackageVersion.Parse(dependency.Version!)!;
          if (Packages.LatestVersion(dependency.Git!) is not { } latest || latest.CompareTo(current) <= 0)
          {
            continue;
          }

          if (PackageCommands.WithVersion(text, dependency.Name, latest.ToString()) is not { } edited)
          {
            return ConsoleWriter.Fail($"can't change {dependency.Name}'s version in {Pipeline.ProjectFileName}");
          }

          text = edited;
          changed++;
          ConsoleWriter.WriteStatus(Console.Out, "updated", $"{dependency.Name} {current} → {latest}");
        }
      }
      catch (Packages.FetchError error)
      {
        return ConsoleWriter.Fail(error.Message);
      }

      if (changed == 0)
      {
        Console.Out.WriteLine(names.Length == 1
          ? $"{names[0]} is at its latest version"
          : "every package is at its latest version");
      }
      else
      {
        File.WriteAllText(projectPath, text);
        project = Pipeline.ReadProject(text);
      }

      return Packages.Fetch(root, project, Console.Out) ? ExitCode.Success : ExitCode.Failure;
    }
  }
}

// `fors remove <names…>`: takes packages out of fors.project, then
// fetches, which removes them from .fors/packages and fors.lock.
public class RemoveCommand : Command
{
  private readonly Argument<string[]> _names = new("names")
  {
    Description = "the packages to remove",
    Arity = ArgumentArity.OneOrMore,
  };

  public RemoveCommand() : base("remove", "takes packages out of the project")
  {
    Add(_names);
    SetAction(result => PackageCommands.Here() is var (root, project)
      ? Remove(root, project, result.GetValue(_names) ?? [])
      : ExitCode.Failure);
  }

  public static int Remove(string root, ProjectFile project, string[] names)
  {
    if (names.FirstOrDefault(n => project.Dependencies.All(d => d.Name != n)) is { } unknown)
    {
      return ConsoleWriter.Fail($"this project has no dependency named '{unknown}'");
    }

    var projectPath = Path.Combine(root, Pipeline.ProjectFileName);
    var text = File.ReadAllText(projectPath);
    foreach (var name in names.Distinct())
    {
      if (PackageCommands.WithoutDependency(text, name) is not { } edited)
      {
        return ConsoleWriter.Fail($"can't take {name} out of {Pipeline.ProjectFileName}");
      }

      text = edited;
    }

    File.WriteAllText(projectPath, text);
    var updated = Pipeline.ReadProject(text);
    return updated.Diagnostics.Count == 0 && Packages.Fetch(root, updated, Console.Out)
      ? ExitCode.Success
      : ExitCode.Failure;
  }
}

// `fors add <repository or folder>`: adds a dependency to fors.project
// and fetches it. A repository gets its latest version tag unless
// --version says otherwise; the name is the package's own (from its
// project file), unless --name gives another.
public class AddCommand : Command
{
  private readonly Argument<string> _source = new("source")
  {
    Description = "a Git repository (https://github.com/someone/fors-png) or a folder holding the package",
  };

  private readonly Option<string> _name = new("--name")
  {
    Description = "the name to use it under (use pkg.<name>); the package's own name if left out",
  };

  private readonly Option<string> _version = new("--version")
  {
    Description = "the version to use, such as 1.2.0; the latest tag if left out",
  };

  public AddCommand() : base("add", "adds a package to the project and fetches it")
  {
    Add(_source);
    Add(_name);
    Add(_version);
    SetAction(Run);
  }

  private int Run(ParseResult result) =>
    PackageCommands.Here() is var (root, project)
      ? Add(root, project, result.GetRequiredValue(_source), result.GetValue(_name), result.GetValue(_version))
      : ExitCode.Failure;

  // A relative folder is from the current folder, as on the command line.
  public static int Add(string root, ProjectFile project, string source, string? given, string? versionText)
  {
    if (given is not null && !Pipeline.IsPackageName(given))
    {
      return ConsoleWriter.Fail($"'{given}' can't be a package's name: use letters, digits and '_', "
                                + "starting with a letter");
    }

    string name;
    string entry;
    try
    {
      if (Directory.Exists(source))
      {
        if (versionText is not null)
        {
          return ConsoleWriter.Fail("a package in a folder is used as it is, so it takes no --version");
        }

        var folder = Path.GetFullPath(source);
        name = given ?? Packages.NameIn(folder) ?? Packages.NameFromUrl(folder);
        var relative = Path.GetRelativePath(root, folder).Replace(Path.DirectorySeparatorChar, '/');
        entry = $"Dependency(path: {Quoted(relative)})";
      }
      else
      {
        PackageVersion? version = null;
        if (versionText is { } text && (version = PackageVersion.Parse(text)) is null)
        {
          return ConsoleWriter.Fail($"'{text}' isn't a version: write it as 1.0.0");
        }

        var (chosen, own) = Packages.Probe(source, version, Console.Out);
        name = given ?? own ?? Packages.NameFromUrl(source);
        entry = $"Dependency(git: {Quoted(source)}, version: {Quoted(chosen.ToString())})";
      }
    }
    catch (Packages.FetchError error)
    {
      return ConsoleWriter.Fail(error.Message);
    }

    if (!Pipeline.IsPackageName(name))
    {
      return ConsoleWriter.Fail($"'{name}' can't be a package's name; give one with --name");
    }

    if (project.Dependencies.Any(d => d.Name == name))
    {
      return ConsoleWriter.Fail($"this project uses a package named '{name}' already; "
                                + "give this one another name with --name, or change it in "
                                + Pipeline.ProjectFileName);
    }

    var projectPath = Path.Combine(root, Pipeline.ProjectFileName);
    var text0 = File.ReadAllText(projectPath);
    if (PackageCommands.WithDependency(text0, name, entry) is not { } edited)
    {
      return ConsoleWriter.Fail($"can't add to the dependencies in {Pipeline.ProjectFileName}: "
                                + "write them as a map, dependencies: [\"name\": Dependency(…)]");
    }

    File.WriteAllText(projectPath, edited);
    ConsoleWriter.WriteStatus(Console.Out, "added", $"{name} to {Pipeline.ProjectFileName}: use it with 'use pkg.{name}'");
    var updated = Pipeline.ReadProject(edited);
    return updated.Diagnostics.Count == 0 && Packages.Fetch(root, updated, Console.Out)
      ? ExitCode.Success
      : ExitCode.Failure;
  }

  private static string Quoted(string text) =>
    $"\"{text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("{", "\\{")}\"";
}

public static class PackageCommands
{
  // The project around the current folder, read and checked, not fetched;
  // null after saying why.
  public static (string Root, ProjectFile File)? Here()
  {
    var here = Path.Combine(Directory.GetCurrentDirectory(), FileExtensions.Source);
    if (Pipeline.FindProject(here) is null)
    {
      ConsoleWriter.Fail($"no {Pipeline.ProjectFileName} here or above: packages belong to a project "
                         + "(make one with fors new)");
      return null;
    }

    return ProjectCheck.TryRead(here, ErrorFormat.Frame, out var project, fetch: false) ? project : null;
  }

  public static IReadOnlySet<string> Locked(string root)
  {
    var file = Path.Combine(root, Pipeline.LockFileName);
    return File.Exists(file)
      ? (Pipeline.ReadLock(File.ReadAllText(file)) ?? []).Select(p => p.Name).ToHashSet()
      : new HashSet<string>();
  }

  // The project file's text with `"name": entry` added to its
  // dependencies (made when there are none), then formatted; null when
  // they aren't written as a map.
  public static string? WithDependency(string text, string name, string entry)
  {
    var parsed = Pipeline.Parse(text);
    if (parsed.Program.Statements is not [ExpressionStatement { Expression: CallExpression call }])
    {
      return null;
    }

    var line = $"\"{name}\": {entry},";
    var dependencies = call.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "dependencies");
    string edited;
    if (dependencies is null && call.Span.Start.Line == call.Span.End.Line)
    {
      // a one-line Project(…) becomes one argument per line
      var arguments = call.Arguments.Select(a => $"{Text(text, a.Span)},\n");
      edited = $"{text[..call.Span.Start.Index]}Project(\n{string.Concat(arguments)}dependencies: [\n{line}\n],\n)"
               + text[call.Span.End.Index..];
    }
    else if (dependencies is null)
    {
      // before the call's `)`, after a comma when it has arguments
      var close = call.Span.End.Index - 1;
      var before = text[..close].TrimEnd();
      var comma = call.Arguments.Count == 0 || before.EndsWith(',') ? "" : ",";
      edited = $"{before}{comma}\ndependencies: [\n{line}\n],\n{text[close..]}";
    }
    else if (dependencies.Value is MapLiteralExpression map)
    {
      if (map.Entries.Count == 0)
      {
        edited = $"{text[..map.Span.Start.Index]}[\n{line}\n]{text[map.Span.End.Index..]}";
      }
      else
      {
        var end = map.Entries[^1].Value.Span.End.Index;
        var rest = text[end..];
        var skip = rest.Length - rest.TrimStart().Length;
        if (skip < rest.Length && rest[skip] == ',')
        {
          end += skip + 1;
        }
        else
        {
          line = $",\n{line}";
        }

        edited = $"{text[..end]}\n{line}{text[end..]}";
      }
    }
    else
    {
      return null;
    }

    var formatted = Pipeline.Format(edited);
    return formatted.Diagnostics.Count == 0 ? formatted.Text : edited;
  }

  // The project file's text without the dependency `name`, and without
  // `dependencies` at all when it was the last one; formatted.
  public static string? WithoutDependency(string text, string name)
  {
    var parsed = Pipeline.Parse(text);
    if (parsed.Program.Statements is not [ExpressionStatement { Expression: CallExpression call }]
        || call.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "dependencies") is not
          { Value: MapLiteralExpression map } dependencies
        || map.Entries.FirstOrDefault(e => e.Key is StringLiteralExpression { Value: var key } && key == name) is not
          { } entry)
    {
      return null;
    }

    var edited = map.Entries.Count == 1
      ? Cut(text, dependencies.Span.Start.Index, dependencies.Span.End.Index)
      : Cut(text, entry.Key.Span.Start.Index, entry.Value.Span.End.Index);
    var formatted = Pipeline.Format(edited);
    return formatted.Diagnostics.Count == 0 ? formatted.Text : edited;
  }

  // The text without what lies from `start` to `end`, with the comma after
  // it, and its whole line when nothing else is on it; otherwise the comma
  // before it when it was the last item.
  private static string Cut(string text, int start, int end)
  {
    var after = end;
    while (after < text.Length && text[after] is ' ' or '\t')
    {
      after++;
    }

    var comma = after < text.Length && text[after] == ',';
    if (comma)
    {
      end = after + 1;
    }

    var lineStart = start;
    while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t')
    {
      lineStart--;
    }

    var lineEnd = end;
    while (lineEnd < text.Length && text[lineEnd] is ' ' or '\t')
    {
      lineEnd++;
    }

    var alone = (lineStart == 0 || text[lineStart - 1] == '\n')
                && (lineEnd == text.Length || text[lineEnd] is '\n' or '\r');
    if (alone)
    {
      if (lineEnd < text.Length && text[lineEnd] == '\r')
      {
        lineEnd++;
      }

      if (lineEnd < text.Length && text[lineEnd] == '\n')
      {
        lineEnd++;
      }

      return text[..lineStart] + text[lineEnd..];
    }

    if (!comma)
    {
      // the last item on a line of several: the comma before it goes too
      var before = start;
      while (before > 0 && char.IsWhiteSpace(text[before - 1]))
      {
        before--;
      }

      if (before > 0 && text[before - 1] == ',')
      {
        start = before - 1;
      }
    }

    return text[..start] + text[end..];
  }

  // The project file's text with the dependency `name`'s version changed.
  public static string? WithVersion(string text, string name, string version)
  {
    var parsed = Pipeline.Parse(text);
    if (parsed.Program.Statements is not [ExpressionStatement { Expression: CallExpression call }]
        || call.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "dependencies")
          ?.Value is not MapLiteralExpression map
        || map.Entries.FirstOrDefault(e => e.Key is StringLiteralExpression { Value: var key } && key == name)
          ?.Value is not CallExpression dependency
        || dependency.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == "version")
          ?.Value is not StringLiteralExpression old)
    {
      return null;
    }

    return $"{text[..old.Span.Start.Index]}\"{version}\"{text[old.Span.End.Index..]}";
  }

  private static string Text(string text, Span span) => text[span.Start.Index..span.End.Index];
}

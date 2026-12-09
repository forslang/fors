using System.CommandLine;
using System.CommandLine.Parsing;

namespace Fors.Cli.Commands;

// `fors new demo`: a folder with a project file, a main file that prints a
// greeting and a .gitignore, so `fors run` works in it at once. Given a
// path instead of a name (`fors new .`, `fors new ../tools`), it makes that
// folder a project named after it. In a folder that holds files already it
// only adds the ones missing, as `cargo init` does: it never overwrites a
// file, and a folder that is a project already is left alone. With
// --template, the project is a copy of a template a package ships (see
// Templates).
public class NewCommand : Command
{
  private readonly Argument<string> _name = new("name")
  {
    Description = "the project's name, also the folder made for it; or a folder, such as '.', named after it",
  };

  private readonly Option<string> _output = new("--output", "-o")
  {
    Description = "the folder to make the project in (a new folder named after it if left out)",
  };

  private readonly Option<string> _template = new("--template", "-t")
  {
    Description = "a package to make the project from one of its templates: a Git repository or a folder, "
                  + "with #name for one of several (https://github.com/someone/fors-web#app)",
  };

  // What a new project's .gitignore holds.
  public const string GitIgnore =
    $"# Built programs\n/{BuildCommand.BuildFolder}/\n# Fetched packages (fors.lock says which)\n/.fors/\n# Local environment variables, which may hold secrets (fors run reads them)\n.env\n";

  public NewCommand() : base("new", "makes a new project")
  {
    Add(_name);
    Add(_output);
    Add(_template);
    SetAction(Run);

    Validators.Add(NameValidator);
  }

  private int Run(ParseResult result)
  {
    var argument = result.GetRequiredValue(_name);
    var (name, folder) = IsPath(argument) ? (FolderName(argument), argument) : (argument, result.GetValue(_output) ?? argument);
    if (string.IsNullOrWhiteSpace(folder) || folder.Contains('\0'))
    {
      return ConsoleWriter.Fail($"'{folder}' is not a path");
    }

    if (File.Exists(folder))
    {
      return ConsoleWriter.Fail($"'{folder}' is a file, not a folder");
    }

    if (File.Exists(Path.Combine(folder, Pipeline.ProjectFileName)))
    {
      return ConsoleWriter.Fail($"'{folder}' is a project already: it has a {Pipeline.ProjectFileName}");
    }

    if (result.GetValue(_template) is { } template)
    {
      return Templates.Make(name, folder, template);
    }

    (string Name, string Text)[] files =
    [
      (Pipeline.ProjectFileName, $"Project(name: \"{name}\")\n"),
      ("main.fors", $"# {name}: run it with `fors run`.\n\n\"Hello from {name}!\" >> print\n"),
      (".gitignore", GitIgnore),
    ];

    var kept = new List<string>();
    try
    {
      Directory.CreateDirectory(folder);
      foreach (var (file, text) in files)
      {
        var path = Path.Combine(folder, file);
        if (File.Exists(path) || Directory.Exists(path))
        {
          kept.Add(file);
          continue;
        }

        File.WriteAllText(path, text);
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

    ConsoleWriter.WriteCreated(name, folder, kept);
    return ExitCode.Success;
  }

  // `.`, `..` or anything with a separator is a folder, not a name.
  private static bool IsPath(string argument) =>
    argument is "." or ".." || argument.Contains('/') || argument.Contains('\\');

  // The name of the folder a path ends in, `.` being the current one's.
  private static string FolderName(string path) =>
    Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));

  private static bool IsValidName(string name) => Pipeline.IsProjectName(name);

  // The name is also the built file's name, so it stays a plain word; a
  // folder given instead lends its name, which must be one too.
  private void NameValidator(CommandResult result)
  {
    var argument = result.GetValue(_name);
    if (argument is null)
    {
      return;
    }

    if (!IsPath(argument))
    {
      if (!IsValidName(argument))
      {
        result.AddError(
          $"'{argument}' can't be a project's name: use letters, digits, '_' and '-', starting with a letter");
      }

      return;
    }

    if (result.GetValue(_output) is not null)
    {
      result.AddError($"'{argument}' is a folder: with -o, give the project's name (fors new <name> -o {argument})");
      return;
    }

    var name = FolderName(argument);
    if (!IsValidName(name))
    {
      result.AddError($"the folder's name '{name}' can't be a project's name: use letters, digits, '_' and '-', "
                      + $"starting with a letter, or name it with 'fors new <name> -o {argument}'");
    }
  }
}

using System.CommandLine;
using System.CommandLine.Parsing;

namespace Fors.Cli.Commands;

// `fors new demo`: a folder with a project file, a main file that prints a
// greeting and a .gitignore, so `fors run` works in it at once. It never
// writes into a folder that already holds something.
public class NewCommand : Command
{
  private readonly Argument<string> _name = new("name")
  {
    Description = "the project's name, also the folder made for it",
  };

  private readonly Option<string> _output = new("--output", "-o")
  {
    Description = "the folder to make the project in (a new folder named after it if left out)",
  };

  public NewCommand() : base("new", "makes a new project")
  {
    Add(_name);
    Add(_output);
    SetAction(Run);

    Validators.Add(NameValidator);
  }

  private int Run(ParseResult result)
  {
    var name = result.GetRequiredValue(_name);
    var folder = result.GetValue(_output) ?? name;

    if (File.Exists(folder))
    {
      return ConsoleWriter.Fail($"'{folder}' is a file, not a folder");
    }

    if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
    {
      return ConsoleWriter.Fail($"'{folder}' already exists and isn't empty");
    }

    (string Name, string Text)[] files =
    [
      (Pipeline.ProjectFileName, $"Project(name: \"{name}\")\n"),
      ("main.fors", $"# {name}: run it with `fors run`.\n\n\"Hello from {name}!\" >> print\n"),
      (".gitignore", $"# Built programs\n/{BuildCommand.BuildFolder}/\n*{FileExtensions.Compiled}\n"),
    ];

    try
    {
      Directory.CreateDirectory(folder);
      foreach (var (file, text) in files)
      {
        File.WriteAllText(Path.Combine(folder, file), text);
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

    ConsoleWriter.WriteCreated(name, folder);
    return ExitCode.Success;
  }

  // The name is also the built file's name, so it stays a plain word.
  private void NameValidator(CommandResult result)
  {
    var name = result.GetValue(_name);
    if (name is null)
    {
      return;
    }

    if (name.Length == 0 || !char.IsAsciiLetter(name[0])
                         || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
    {
      result.AddError($"'{name}' can't be a project's name: use letters, digits, '_' and '-', starting with a letter");
    }
  }
}

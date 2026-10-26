using System.CommandLine;
using System.CommandLine.Parsing;

namespace Fors.Cli.Commands;

public class BuildCommand : Command
{
  private readonly Argument<string> _file = new("file")
    { Description = $"the {FileExtensions.Source} file to build" };

  private readonly Option<string> _output = new("--out", "-o")
  {
    Description = $"output path for the {FileExtensions.Compiled} file",
  };

  public BuildCommand() : base("build", $"builds a {FileExtensions.Source} file")
  {
    Add(_file);
    Add(_output);
    SetAction(Run);

    Validators.Add(FileValidator);
  }

  private int Run(ParseResult result)
  {
    var path = result.GetRequiredValue(_file);
    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleErrors.Fail(error);
    }

    var output = result.GetValue(_output) ?? Path.ChangeExtension(path, FileExtensions.Compiled);
    if (Directory.Exists(output))
    {
      return ConsoleErrors.Fail($"'{output}' is a directory, not a file");
    }

    var build = Pipeline.Build(source, path);
    if (build.Diagnostics.Any())
    {
      DiagnosticsReporter.Report(build.Diagnostics, path);
      return ExitCode.Failure;
    }

    try
    {
      File.WriteAllBytes(output, build.Bytes);
      return ExitCode.Success;
    }
    catch (UnauthorizedAccessException)
    {
      return ConsoleErrors.Fail($"can't write to '{output}': permission denied");
    }
    catch (DirectoryNotFoundException)
    {
      return ConsoleErrors.Fail($"can't write to '{output}': directory not found");
    }
    catch (IOException ex)
    {
      return ConsoleErrors.Fail($"can't write to '{output}': {ex.Message}");
    }
  }

  private void FileValidator(CommandResult result)
  {
    var path = result.GetValue(_file);
    if (path is null)
    {
      return;
    }

    if (!path.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase))
    {
      result.AddError($"'{path}' is not a {FileExtensions.Source} file");
    }
  }
}

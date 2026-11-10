using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;

namespace Fors.Cli.Commands;

public class BuildCommand : Command
{
  private readonly Argument<string> _file = new("file")
  {
    Description = $"the {FileExtensions.Source} file to build (the project's main file if left out)",
    Arity = ArgumentArity.ZeroOrOne,
  };

  private readonly Option<string> _output = new("--out", "-o")
  {
    Description = $"output path for the {FileExtensions.Compiled} file",
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  public BuildCommand() : base("build", $"builds a {FileExtensions.Source} file")
  {
    Add(_file);
    Add(_output);
    Add(_errorFormat);
    SetAction(Run);

    Validators.Add(FileValidator);
  }

  private int Run(ParseResult result)
  {
    var timer = Stopwatch.StartNew();
    var format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));

    // Without a file, the project's main file, built to a file named after
    // the project.
    var path = result.GetValue(_file);
    string? defaultOutput = null;
    if (path is null)
    {
      if (ProjectCheck.FindMain(format) is not { } main)
      {
        return ExitCode.Failure;
      }

      path = main.Path;
      defaultOutput = Path.Combine(Path.GetDirectoryName(path) ?? "", main.Name + FileExtensions.Compiled);
    }

    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    var output = result.GetValue(_output) ?? defaultOutput ?? Path.ChangeExtension(path, FileExtensions.Compiled);
    if (Directory.Exists(output))
    {
      return ConsoleWriter.Fail($"'{output}' is a directory, not a file");
    }

    if (!ProjectCheck.IsValid(path, format))
    {
      return ExitCode.Failure;
    }

    var build = Pipeline.Build(source, path);
    if (build.Diagnostics.Any() || build.Warnings.Any())
    {
      DiagnosticsReporter.Report([.. build.Diagnostics.Concat(build.Warnings).OrderBy(d => d.Span.Start.Index)], path,
        source, format);
    }

    if (build.Diagnostics.Any())
    {
      return ExitCode.Failure;
    }

    try
    {
      File.WriteAllBytes(output, build.Bytes);
      timer.Stop();
      ConsoleWriter.WriteBuildSuccess(path, output, timer.Elapsed);
      return ExitCode.Success;
    }
    catch (UnauthorizedAccessException)
    {
      return ConsoleWriter.Fail($"can't write to '{output}': permission denied");
    }
    catch (DirectoryNotFoundException)
    {
      return ConsoleWriter.Fail($"can't write to '{output}': directory not found");
    }
    catch (IOException ex)
    {
      return ConsoleWriter.Fail($"can't write to '{output}': {ex.Message}");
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

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;

namespace Fors.Cli.Commands;

public class BuildCommand : Command
{
  private readonly Argument<string> _file = new("file")
    { Description = $"the {FileExtensions.Source} file to build" };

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
    var path = result.GetRequiredValue(_file);
    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    var output = result.GetValue(_output) ?? Path.ChangeExtension(path, FileExtensions.Compiled);
    if (Directory.Exists(output))
    {
      return ConsoleWriter.Fail($"'{output}' is a directory, not a file");
    }

    var format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));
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

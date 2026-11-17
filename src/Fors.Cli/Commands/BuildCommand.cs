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

  // The LLVM experiment: an executable through LLVM and the Rust runtime.
  private readonly Option<bool> _llvm = new("--llvm")
  {
    Description = "builds an executable through LLVM (an experiment: ints, bools and functions only)",
    Hidden = true,
  };

  public BuildCommand() : base("build", $"builds a {FileExtensions.Source} file")
  {
    Add(_file);
    Add(_output);
    Add(_errorFormat);
    Add(_llvm);
    SetAction(Run);

    Validators.Add(FileValidator);
  }

  // Inside a project, built files go into its build folder: the main file
  // as `build/<project name>.istapp`, any other at its path inside the
  // project, so two files of one name can't clash. Outside a project, next
  // to the source. `-o` writes exactly where it says and creates no folder.
  private int Run(ParseResult result)
  {
    var timer = Stopwatch.StartNew();
    var format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));

    // Without a file, the project's main file.
    var path = result.GetValue(_file);
    if (path is null)
    {
      if (ProjectCheck.FindMain(format) is not { } main)
      {
        return ExitCode.Failure;
      }

      path = main.Path;
    }

    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    if (!ProjectCheck.TryRead(path, format, out var project))
    {
      return ExitCode.Failure;
    }

    if (result.GetValue(_llvm))
    {
      return NativeBuild.Build(path, source, result.GetValue(_output), format, timer);
    }

    var output = result.GetValue(_output);
    var createFolder = false;
    if (output is null && project is { } found)
    {
      output = InBuildFolder(path, found.Root, found.File);
      createFolder = true;

      // Another file named like the project would be built over the main
      // file's build/<name>.istapp.
      if (found.File is { Main: { } main, Name: { } name }
          && !SamePath(path, Path.Combine(found.Root, main))
          && SamePath(output, Path.Combine(found.Root, BuildFolder, name + FileExtensions.Compiled)))
      {
        return ConsoleWriter.Fail(
          $"'{path}' would be built over the main file's {BuildFolder}/{name}{FileExtensions.Compiled}; "
          + "name the output with -o");
      }
    }

    output ??= Path.ChangeExtension(path, FileExtensions.Compiled);
    if (Directory.Exists(output))
    {
      return ConsoleWriter.Fail($"'{output}' is a directory, not a file");
    }

    // A built program written over a source file would destroy it.
    if (output.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(output) == "fors.project"
        || SamePath(output, path))
    {
      return ConsoleWriter.Fail(
        $"won't write the built program over '{output}', a source file; give -o a {FileExtensions.Compiled} file");
    }

    var build = Pipeline.Build(source, path);
    if (build.Diagnostics.Any() || build.Warnings.Any())
    {
      DiagnosticsReporter.Report([.. DiagnosticsReporter.InOrder(build.Diagnostics.Concat(build.Warnings))], path,
        source, format);
    }

    if (build.Diagnostics.Any())
    {
      return ExitCode.Failure;
    }

    try
    {
      if (createFolder)
      {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
      }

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

  // One file, ignoring case except on Linux, as the file systems do.
  private static bool SamePath(string a, string b) =>
    string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
      OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

  // Where a project's file is built to, as a path from the current folder.
  private static string InBuildFolder(string path, string root, ProjectFile project)
  {
    var full = Path.GetFullPath(path);
    var buildFolder = Path.Combine(root, BuildFolder);
    var isMain = project.Main is { } main && project.Name is not null
                 && SamePath(full, Path.Combine(root, main));
    var built = isMain
      ? Path.Combine(buildFolder, project.Name + FileExtensions.Compiled)
      : Path.Combine(buildFolder, Path.ChangeExtension(Path.GetRelativePath(root, full), FileExtensions.Compiled));
    return Path.GetRelativePath(Directory.GetCurrentDirectory(), built);
  }

  // The folder at a project's root that its built files go into.
  public const string BuildFolder = "build";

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

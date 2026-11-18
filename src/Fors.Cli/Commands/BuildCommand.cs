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
    Description = $"output path for the executable (or with --vm, the {FileExtensions.Compiled} file)",
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  private readonly Option<string> _configuration = ConfigurationOption.Create(NativeConfiguration.Debug);

  // A native executable, through LLVM and the Rust runtime; with --vm, a
  // .istapp for the VM.
  private readonly Option<bool> _vm =
    ConfigurationOption.CreateVm($"build a {FileExtensions.Compiled} file for the VM instead of an executable");

  public BuildCommand() : base("build", $"builds a {FileExtensions.Source} file into an executable")
  {
    Add(_file);
    Add(_output);
    Add(_errorFormat);
    Add(_vm);
    Add(_configuration);
    SetAction(Run);

    Validators.Add(FileValidator);
  }

  // Inside a project, built files go into its build folder: the main file
  // as `build/<project name>.istapp`, any other at its path inside the
  // project, so two files of one name can't clash. Outside a project, next
  // to the source. `-o` writes exactly where it says and creates no folder.
  // An executable goes to the same places, without the .istapp, in the
  // folder of its configuration (build/debug/<project name>, .exe on
  // Windows, and its .ll beside it).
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

    // An executable has no extension (NativeBuild adds .exe on Windows); a
    // build for the VM is a .istapp.
    var native = !result.GetValue(_vm);
    var configuration = ConfigurationOption.Parse(result.GetValue(_configuration));
    var extension = native ? "" : FileExtensions.Compiled;
    var output = result.GetValue(_output);
    var createFolder = false;
    if (output is null && project is { } found)
    {
      output = OutputFor(path, found, extension, out var clash, native ? configuration : null);
      createFolder = true;
      if (clash is not null)
      {
        return ConsoleWriter.Fail(clash);
      }
    }

    if (native)
    {
      return NativeBuild.Build(path, source, output, createFolder, format, configuration, timer);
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

  // Where a project's file is built to (a native build in the folder of
  // its configuration, build/debug or build/release); with a reason in
  // clash when another file named like the project would be built over the
  // main file's build/<name>.istapp (or its executable).
  internal static string OutputFor(string path, (string Root, ProjectFile File) project, string extension,
    out string? clash, NativeConfiguration? configuration = null)
  {
    var folder = configuration is { } chosen
      ? Path.Combine(BuildFolder, ConfigurationOption.Name(chosen))
      : BuildFolder;
    var output = InBuildFolder(path, project.Root, project.File, extension, folder);
    var shown = folder.Replace('\\', '/');
    clash = project.File is { Main: { } main, Name: { } name }
            && !SamePath(path, Path.Combine(project.Root, main))
            && SamePath(output, Path.Combine(project.Root, folder, name + extension))
      ? $"'{path}' would be built over the main file's {shown}/{name}{extension}; name the output with -o"
      : null;
    return output;
  }

  // Where a project's file is built to, as a path from the current folder.
  private static string InBuildFolder(string path, string root, ProjectFile project, string extension, string folder)
  {
    var full = Path.GetFullPath(path);
    var buildFolder = Path.Combine(root, folder);
    var isMain = project.Main is { } main && project.Name is not null
                 && SamePath(full, Path.Combine(root, main));
    var built = isMain
      ? Path.Combine(buildFolder, project.Name + extension)
      : Path.Combine(buildFolder,
        Path.ChangeExtension(Path.GetRelativePath(root, full), extension.Length > 0 ? extension : null));
    return Path.GetRelativePath(Directory.GetCurrentDirectory(), built);
  }

  // The folder at a project's root that its built files go into.
  public const string BuildFolder = "build";

  private void FileValidator(CommandResult result)
  {
    if (ConfigurationOption.Misplaced(result, _configuration, _vm) is { } misplaced)
    {
      result.AddError(misplaced);
      return;
    }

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

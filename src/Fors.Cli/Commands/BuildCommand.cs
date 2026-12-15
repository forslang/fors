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
    Description = "output path for the executable",
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  private readonly Option<string> _configuration = ConfigurationOption.Create(NativeConfiguration.Debug);

  private readonly Option<bool> _rebuild = RebuildOption.Create();

  private readonly Option<string> _target = ConfigurationOption.CreateTarget();

  public BuildCommand() : base("build", $"builds a {FileExtensions.Source} file into an executable")
  {
    Add(_file);
    Add(_output);
    Add(_errorFormat);
    Add(_configuration);
    Add(_rebuild);
    Add(_target);
    SetAction(Run);

    Validators.Add(FileValidator);
  }

  // A native executable, through LLVM and the Rust runtime. Inside a
  // project it goes into the build folder of its configuration: the main
  // file as `build/debug/<project name>` (.exe on Windows, its .ll beside
  // it), any other at its path inside the project, so two files of one name
  // can't clash. Outside a project, next to the source. `-o` writes exactly
  // where it says and creates no folder.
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

    var configuration = ConfigurationOption.Parse(result.GetValue(_configuration));
    RebuildOption.Apply(result.GetValue(_rebuild));
    Pipeline.BuildConfiguration = ConfigurationOption.Name(configuration);
    var output = result.GetValue(_output);
    var createFolder = false;
    if (output is null && project is { } found)
    {
      output = OutputFor(path, found, configuration, out var clash);
      createFolder = true;
      if (clash is not null)
      {
        return ConsoleWriter.Fail(clash);
      }
    }

    // An executable written over a source file would destroy it.
    if (output is not null && (output.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase)
                               || Path.GetFileName(output) == "fors.project"))
    {
      return ConsoleWriter.Fail($"won't write the built program over '{output}', a source file");
    }

    if (output is not null && Directory.Exists(output))
    {
      return ConsoleWriter.Fail($"'{output}' is a directory, not a file");
    }

    // the project's other programs first, when this is its main file
    if (!ProjectPrograms.BuildFor(path, configuration, format, say: true))
    {
      return ExitCode.Failure;
    }

    timer.Restart();
    return result.GetValue(_target) == "wasm"
      ? WasmBuild.Build(path, source, output, createFolder, format, configuration, timer)
      : NativeBuild.Build(path, source, output, createFolder, format, configuration, timer);
  }

  // One file, ignoring case except on Linux, as the file systems do.
  private static bool SamePath(string a, string b) =>
    string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
      OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

  // Where a project's file is built to, in the folder of its configuration
  // (build/debug or build/release); with a reason in clash when another
  // file named like the project would be built over the main file's
  // executable.
  internal static string OutputFor(string path, (string Root, ProjectFile File) project,
    NativeConfiguration configuration, out string? clash)
  {
    var folder = Path.Combine(BuildFolder, ConfigurationOption.Name(configuration));
    var output = InBuildFolder(path, project.Root, project.File, folder);
    var shown = folder.Replace('\\', '/');
    clash = project.File is { Main: { } main, Name: { } name }
            && !SamePath(path, Path.Combine(project.Root, main))
            && SamePath(output, Path.Combine(project.Root, folder, name))
      ? $"'{path}' would be built over the main file's {shown}/{name}; name the output with -o"
      : null;
    return output;
  }

  // Where a project's file is built to, as a path from the current folder.
  private static string InBuildFolder(string path, string root, ProjectFile project, string folder)
  {
    var full = Path.GetFullPath(path);
    var buildFolder = Path.Combine(root, folder);
    var isMain = project.Main is { } main && project.Name is not null
                 && SamePath(full, Path.Combine(root, main));
    var built = isMain
      ? Path.Combine(buildFolder, project.Name!)
      : Path.Combine(buildFolder, Path.ChangeExtension(Path.GetRelativePath(root, full), null));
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

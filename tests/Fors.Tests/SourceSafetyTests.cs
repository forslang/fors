using System.Text;
using Fors.Cli;
using Fors.Cli.Commands;

namespace Fors.Tests;

// build and fmt never destroy a source file.
public sealed class SourceSafetyTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public SourceSafetyTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static int Invoke(params string[] args)
  {
    var result = new ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  [Theory]
  [InlineData("prog.fors", "prog.fors")]
  [InlineData("prog.fors", "other.fors")]
  [InlineData("prog.fors", "OTHER.FORS")]
  [InlineData("prog.fors", "fors.project")]
  public void Build_WontWriteOverASourceFile(string source, string output)
  {
    var path = Path.Combine(_folder, source);
    var target = Path.Combine(_folder, output);
    File.WriteAllText(path, "1 -> _x");
    if (target != path)
    {
      File.WriteAllText(target, "kept");
    }

    var before = File.ReadAllBytes(target);

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", path, "-o", target));
    Assert.Equal(before, File.ReadAllBytes(target));
  }

  [Fact]
  public void Fmt_LeavesAFileThatIsntUtf8_AsItWas()
  {
    var path = Path.Combine(_folder, "latin1.fors");
    byte[] bytes = [.. "# caf"u8, 0xE9, .. "\n1   >> print\n"u8];
    File.WriteAllBytes(path, bytes);

    Assert.Equal(ExitCode.Failure, Invoke("fmt", path));
    Assert.Equal(bytes, File.ReadAllBytes(path));
  }

  [Fact]
  public void Fmt_StillFormatsUtf8_WithAByteOrderMark()
  {
    var path = Path.Combine(_folder, "bom.fors");
    byte[] bytes = [.. Encoding.UTF8.Preamble, .. "# café\n1   >> print\n"u8];
    File.WriteAllBytes(path, bytes);

    Assert.Equal(ExitCode.Success, Invoke("fmt", path));
    Assert.Equal([.. Encoding.UTF8.Preamble, .. "# café\n1 >> print\n"u8], File.ReadAllBytes(path));
  }

  // A project's name names its built file, so it is a plain word.
  [Theory]
  [InlineData("a/../../b", "'a/../../b' can't be a project's name")]
  [InlineData("../x", "'../x' can't be a project's name")]
  [InlineData("", "'' can't be a project's name")]
  public void AProjectsName_IsAPlainWord(string name, string message)
  {
    var project = Pipeline.ReadProject($"Project(name: \"{name}\")");

    Assert.StartsWith(message, Assert.Single(project.Diagnostics).Message);
  }

  [Fact]
  public void Build_WithABadProjectName_FailsWithoutWriting()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"a/../../b\")");
    var main = Path.Combine(_folder, "main.fors");
    File.WriteAllText(main, "1 -> _x");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", main));
    Assert.False(Directory.Exists(Path.Combine(_folder, "build")));
  }

  [Theory]
  [InlineData("enum E { A }\nProject(name: \"p\")")]
  [InlineData("trait T { fn f(v: Self): int }\nProject(name: \"p\")")]
  public void AProjectFile_HoldsNoDeclarations(string source)
  {
    Assert.Equal("a project file holds only a Project(…)", Assert.Single(Pipeline.ReadProject(source).Diagnostics).Message);
  }

  [Fact]
  public void AnEmptyMainFile_IsAnError()
  {
    Assert.StartsWith("the main file can't be empty",
      Assert.Single(Pipeline.ReadProject("Project(name: \"p\", main: \"\")").Diagnostics).Message);
  }

  [Fact]
  public void RunningAnEmptyPath_IsAnError()
  {
    Assert.Equal(ExitCode.Failure, Invoke("run", Path.Combine(_folder, "a\0b.fors")));
  }

  [Fact]
  public void NewIntoAnEmptyFolderName_IsAnError()
  {
    Assert.Equal(ExitCode.Failure, Invoke("new", "demo", "-o", " "));
  }

  [Fact]
  public void Fmt_SkipsAFolderItCantRead_AndFails()
  {
    if (OperatingSystem.IsWindows() || Environment.UserName == "root")
    {
      return;
    }

    var locked = Directory.CreateDirectory(Path.Combine(_folder, "locked"));
    File.WriteAllText(Path.Combine(_folder, "ok.fors"), "1   >> print\n");
    File.SetUnixFileMode(locked.FullName, UnixFileMode.None);
    try
    {
      Assert.Equal(ExitCode.Failure, Invoke("fmt", _folder));
      Assert.Equal("1 >> print\n", File.ReadAllText(Path.Combine(_folder, "ok.fors")));
    }
    finally
    {
      File.SetUnixFileMode(locked.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
  }

  // A file named like the project would be built over the main file's.
  [Fact]
  public void Build_RefusesAFileThatWouldBuildOverTheMainFile()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"tools\")");
    File.WriteAllText(Path.Combine(_folder, "main.fors"), "1 -> _x");
    var tools = Path.Combine(_folder, "tools.fors");
    File.WriteAllText(tools, "2 -> _y");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", Path.Combine(_folder, "main.fors")));
    var built = File.ReadAllBytes(Path.Combine(_folder, "build", "tools.istapp"));
    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", tools));
    Assert.Equal(built, File.ReadAllBytes(Path.Combine(_folder, "build", "tools.istapp")));
  }
}

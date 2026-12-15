using Fors.Cli;
using Fors.Cli.Commands;

namespace Fors.Tests;

// Runs the build and run commands on real files in a fresh temporary
// folder, which is removed afterwards. Errors go to the console's error
// stream; these tests only look at the exit code and the files left
// behind. The programs print nothing, so the test output stays clean.
public sealed class CommandRunTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public CommandRunTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private string InFolder(string name) => Path.Combine(_folder, name);

  private string WriteSource(string name, string source)
  {
    var path = InFolder(name);
    File.WriteAllText(path, source);
    return path;
  }

  private static int Invoke(params string[] args)
  {
    var result = new ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  private string WriteProject(string name)
  {
    File.WriteAllText(InFolder("fors.project"), $"Project(name: \"{name}\")");
    WriteSource("main.fors", "1 -> x");
    return InFolder("main.fors");
  }

  // `fors new`: a project file, a main file and a .gitignore, ready to run.
  [Fact]
  public void New_MakesAProjectThatRuns()
  {
    var folder = InFolder("demo");

    Assert.Equal(ExitCode.Success, Invoke("new", "demo", "-o", folder));

    Assert.Equal([".gitignore", "fors.project", "main.fors"],
      Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    var project = Pipeline.ReadProject(File.ReadAllText(Path.Combine(folder, "fors.project")));
    Assert.Empty(project.Diagnostics);
    Assert.Equal("demo", project.Name);
    Assert.Equal("main.fors", project.Main);
    var output = new StringWriter { NewLine = "\n" };
    var main = Path.Combine(folder, "main.fors");
    Assert.Empty(Pipeline.Run(File.ReadAllText(main), output, path: main));
    Assert.Equal("Hello from demo!\n", output.ToString());
    Assert.Equal("# Built programs\n/build/\n# Fetched packages (fors.lock says which)\n/.fors/\n# Local environment variables, which may hold secrets (fors run reads them)\n.env\n",
      File.ReadAllText(Path.Combine(folder, ".gitignore")));
  }

  [Fact]
  public void New_MakesTheFolderAndItsParents()
  {
    var folder = InFolder(Path.Combine("tools", "calc"));

    Assert.Equal(ExitCode.Success, Invoke("new", "calc", "-o", folder));
    Assert.True(File.Exists(Path.Combine(folder, "main.fors")));
  }

  [Fact]
  public void New_UsesAnEmptyFolderThatExists()
  {
    var folder = InFolder("empty");
    Directory.CreateDirectory(folder);

    Assert.Equal(ExitCode.Success, Invoke("new", "empty", "-o", folder));
    Assert.True(File.Exists(Path.Combine(folder, "fors.project")));
  }

  [Fact]
  public void New_InAFolderWithFiles_AddsOnlyTheMissingOnes()
  {
    var folder = InFolder("taken");
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(folder, "main.fors"), "mine");
    File.WriteAllText(Path.Combine(folder, "notes.txt"), "notes");

    Assert.Equal(ExitCode.Success, Invoke("new", "taken", "-o", folder));
    Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "main.fors")));
    Assert.Equal("notes", File.ReadAllText(Path.Combine(folder, "notes.txt")));
    Assert.Equal("Project(name: \"taken\")\n", File.ReadAllText(Path.Combine(folder, "fors.project")));
    Assert.True(File.Exists(Path.Combine(folder, ".gitignore")));
  }

  [Fact]
  public void New_LeavesAProjectAlone()
  {
    var folder = InFolder("done");
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(folder, "fors.project"), "Project(name: \"other\")");

    Assert.Equal(ExitCode.Failure, Invoke("new", "done", "-o", folder));
    Assert.Equal("Project(name: \"other\")", File.ReadAllText(Path.Combine(folder, "fors.project")));
    Assert.False(File.Exists(Path.Combine(folder, "main.fors")));
  }

  [Fact]
  public void New_WithAPath_NamesTheProjectAfterTheFolder()
  {
    var folder = InFolder(Path.Combine("tools", "calc"));

    Assert.Equal(ExitCode.Success, Invoke("new", folder + Path.DirectorySeparatorChar));
    Assert.Equal("Project(name: \"calc\")\n", File.ReadAllText(Path.Combine(folder, "fors.project")));
  }

  [Fact]
  public void New_RefusesAFile()
  {
    var file = WriteSource("taken.fors", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("new", "taken", "-o", file));
  }

  // A program that stops with `exit` makes run exit with its code.
  [Fact]
  public void Run_ExitsWithTheCodeTheProgramGaveExit()
  {
    var source = WriteSource("prog.fors", "5 >> exit");

    Assert.Equal(5, Invoke("run", "--vm", source));
  }

  // `run --no-build` runs the executable the last build left, as it is;
  // with none, it fails.
  [Fact]
  public void RunWithNoBuild_RunsTheLastBuild_WithoutBuilding()
  {
    if (NativeBuild.Unavailable() is not null)
    {
      return;
    }

    WriteProject("site");
    var main = WriteSource("main.fors", "3 >> exit");
    Assert.Equal(ExitCode.Failure, Invoke("run", "--no-build", main));

    Assert.Equal(3, Invoke("run", main));
    WriteSource("main.fors", "4 >> exit");
    Assert.Equal(3, Invoke("run", "--no-build", main));
    Assert.Equal(4, Invoke("run", main));
  }

  // `--rebuild` compiles everything again, though nothing changed; without
  // it, nothing is.
  [Fact]
  public void BuildWithRebuild_CompilesAgain()
  {
    if (NativeBuild.Unavailable() is not null)
    {
      return;
    }

    var main = WriteProject("site");
    var ir = Path.Combine(_folder, "build", "debug", "site.ll");
    Assert.Equal(ExitCode.Success, Invoke("build", main));
    var built = File.GetLastWriteTimeUtc(ir);

    Assert.Equal(ExitCode.Success, Invoke("build", main));
    Assert.Equal(built, File.GetLastWriteTimeUtc(ir));
    Assert.Equal(ExitCode.Success, Invoke("build", "--rebuild", main));
    Assert.NotEqual(built, File.GetLastWriteTimeUtc(ir));
  }

  [Fact]
  public void NoBuild_WithAnOptionThatBuilds_IsAnError()
  {
    var source = WriteSource("prog.fors", "1 -> x");
    Assert.Empty(new ForsCommand().Parse(["run", "--no-build", source]).Errors);
    Assert.NotEmpty(new ForsCommand().Parse(["run", "--no-build", "--rebuild", source]).Errors);
    Assert.NotEmpty(new ForsCommand().Parse(["run", "--no-build", "--watch", source]).Errors);
  }

  // A project's other programs are built into folders of their own with
  // its main program, and before `run` runs it (on the VM too); `run` of
  // another file builds only that file.
  [Fact]
  public void AProjectsPrograms_AreBuiltWithItsMainProgram()
  {
    if (NativeBuild.Unavailable() is not null)
    {
      return;
    }

    File.WriteAllText(InFolder("fors.project"),
      "Project(name: \"site\", programs: [\"tool\": Program(main: \"tool.fors\")])");
    var main = WriteSource("main.fors", "1 -> x");
    WriteSource("tool.fors", "2 -> y");
    var other = WriteSource("other.fors", "3 -> z");
    var tool = NativeBuild.ExecutableName(Path.Combine(_folder, "build", "debug", "tool", "tool"));
    var released = NativeBuild.ExecutableName(Path.Combine(_folder, "build", "release", "tool", "tool"));

    Assert.Equal(ExitCode.Success, Invoke("run", "--vm", other));
    Assert.False(File.Exists(tool));

    Assert.Equal(ExitCode.Success, Invoke("run", "--vm", main));
    Assert.True(File.Exists(tool));

    Assert.Equal(ExitCode.Success, Invoke("build", main, "-c", "release"));
    Assert.True(File.Exists(released));
    Assert.True(File.Exists(NativeBuild.ExecutableName(Path.Combine(_folder, "build", "release", "site"))));
  }

  [Fact]
  public void AProgramWithoutItsFile_FailsTheBuild()
  {
    File.WriteAllText(InFolder("fors.project"),
      "Project(name: \"site\", programs: [\"tool\": Program(main: \"missing.fors\")])");
    var main = WriteSource("main.fors", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("run", "--vm", main));
  }

  [Fact]
  public void Build_OfAMissingFile_Fails()
  {
    Assert.Equal(ExitCode.Failure, Invoke("build", InFolder("missing.fors")));
  }

  [Fact]
  public void Build_IntoAFolder_Fails()
  {
    var source = WriteSource("prog.fors", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("build", source, "-o", _folder));
  }

  [Fact]
  public void Run_ASourceFile_Succeeds()
  {
    var source = WriteSource("prog.fors", "1 -> x");

    // natively, or without what that needs, failing (the VM only when asked)
    Assert.Equal(NativeBuild.Unavailable() is null ? ExitCode.Success : ExitCode.Failure, Invoke("run", source));
    Assert.Equal(ExitCode.Success, Invoke("run", "--vm", source));
  }

  // `fors setup` succeeds where native builds work.
  [Fact]
  public void Setup_SucceedsWhereNativeBuildsWork()
  {
    if (NativeBuild.Unavailable() is not null)
    {
      return;
    }

    Assert.Equal(ExitCode.Success, Invoke("setup"));
  }

  // The package manager's command for clang, by the distribution, or what
  // it is like.
  [Theory]
  [InlineData("ID=ubuntu\nID_LIKE=debian\n", false, "sudo apt install clang libc6-dev")]
  [InlineData("ID=debian\n", true, "sudo apt install clang libc6-dev lld")]
  [InlineData("NAME=\"Fedora Linux\"\nID=fedora\n", true, "sudo dnf install clang lld")]
  [InlineData("ID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"\n", false, "sudo dnf install clang")]
  [InlineData("ID=endeavouros\nID_LIKE=arch\n", false, "sudo pacman -S clang")]
  [InlineData("ID=\"opensuse-tumbleweed\"\nID_LIKE=\"opensuse suse\"\n", false, "sudo zypper install clang")]
  [InlineData("ID=alpine\n", false, "sudo apk add clang musl-dev")]
  [InlineData("ID=nixos\n", true, "install clang and lld with your system's package manager")]
  [InlineData("", false, "install clang with your system's package manager")]
  public void Setup_NamesThePackageManagersCommand(string osRelease, bool wasm, string expected)
  {
    Assert.Equal(expected, SetupCommand.LinuxCommand(osRelease, wasm));
  }

  // The option for the VM isn't offered, but is there.
  [Fact]
  public void TheVmOption_IsHidden()
  {
    Assert.All(new ForsCommand().Subcommands.SelectMany(c => c.Options).Where(o => o.Name == "--vm"),
      option => Assert.True(option.Hidden));
  }

  [Fact]
  public void Run_ASourceFileWithErrors_Fails()
  {
    var source = WriteSource("prog.fors", "x");

    Assert.Equal(ExitCode.Failure, Invoke("run", source));
  }

  // fmt formats the files and folders given, or the current folder's
  // through the path given here; --check only says whether they are.

  [Fact]
  public void Fmt_FormatsAFileInPlace()
  {
    var file = WriteSource("a.fors", "1+2 -> x");

    Assert.Equal(ExitCode.Success, Invoke("fmt", file));
    Assert.Equal("1 + 2 -> x\n", File.ReadAllText(file));
  }

  [Fact]
  public void Fmt_GoesIntoFolders_ButNotBuildOrHiddenOnes()
  {
    WriteProject("demo");
    Directory.CreateDirectory(InFolder("lib"));
    Directory.CreateDirectory(InFolder("build"));
    Directory.CreateDirectory(InFolder(".hidden"));
    var inLib = WriteSource(Path.Combine("lib", "x.fors"), "1+1 -> y");
    var inBuild = WriteSource(Path.Combine("build", "x.fors"), "1+1 -> y");
    var hidden = WriteSource(Path.Combine(".hidden", "x.fors"), "1+1 -> y");
    File.WriteAllText(InFolder("fors.project"), "Project( name:\"demo\" )");

    Assert.Equal(ExitCode.Success, Invoke("fmt", _folder));
    Assert.Equal("1 + 1 -> y\n", File.ReadAllText(inLib));
    Assert.Equal("Project(name: \"demo\")\n", File.ReadAllText(InFolder("fors.project")));
    Assert.Equal("1+1 -> y", File.ReadAllText(inBuild));
    Assert.Equal("1+1 -> y", File.ReadAllText(hidden));
  }

  [Fact]
  public void FmtCheck_FailsForAFileNotFormatted_AndWritesNothing()
  {
    var file = WriteSource("a.fors", "1+2 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("fmt", "--check", file));
    Assert.Equal("1+2 -> x", File.ReadAllText(file));
  }

  [Fact]
  public void FmtCheck_SucceedsForFormattedFiles()
  {
    var file = WriteSource("a.fors", "1 + 2 -> x\n");

    Assert.Equal(ExitCode.Success, Invoke("fmt", "--check", file));
  }

  [Fact]
  public void Fmt_LeavesAFileWithErrorsAlone_AndFails()
  {
    var broken = WriteSource("a.fors", "1 +   )");
    var fine = WriteSource("b.fors", "1+2 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("fmt", _folder));
    Assert.Equal("1 +   )", File.ReadAllText(broken));
    Assert.Equal("1 + 2 -> x\n", File.ReadAllText(fine));
  }

  [Fact]
  public void Fmt_KeepsAByteOrderMark()
  {
    var file = InFolder("a.fors");
    File.WriteAllText(file, "1+2 -> x", new System.Text.UTF8Encoding(true));

    Assert.Equal(ExitCode.Success, Invoke("fmt", file));
    Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(file)[..3]);
  }

  [Fact]
  public void Fmt_OfAPathThatIsNotThere_Fails()
  {
    Assert.Equal(ExitCode.Failure, Invoke("fmt", InFolder("missing.fors")));
  }
}

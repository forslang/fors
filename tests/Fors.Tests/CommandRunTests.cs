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

  // Inside a project, built files go into its build folder: the main file
  // as build/<project name>.istapp, any other at its path inside the project.

  private string WriteProject(string name)
  {
    File.WriteAllText(InFolder("fors.project"), $"Project(name: \"{name}\")");
    WriteSource("main.fors", "1 -> x");
    return InFolder("main.fors");
  }

  [Fact]
  public void Build_InAProject_WritesTheMainFileAsTheProjectsName()
  {
    var main = WriteProject("demo");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", main));
    Assert.True(File.Exists(InFolder(Path.Combine("build", "demo.istapp"))));
    Assert.False(File.Exists(InFolder("main.istapp")));
  }

  [Fact]
  public void Build_InAProject_WritesAnotherFileAtItsPathInsideTheBuildFolder()
  {
    WriteProject("demo");
    Directory.CreateDirectory(InFolder("tools"));
    var tool = WriteSource(Path.Combine("tools", "gen.fors"), "2 -> y");
    var day = WriteSource("day1.fors", "3 -> z");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", tool));
    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", day));
    Assert.True(File.Exists(InFolder(Path.Combine("build", "tools", "gen.istapp"))));
    Assert.True(File.Exists(InFolder(Path.Combine("build", "day1.istapp"))));
  }

  [Fact]
  public void Build_InAProject_WritesWhatPipelineBuildGives()
  {
    var main = WriteProject("demo");

    Invoke("build", "--vm", main);

    Assert.Equal(Pipeline.Build(File.ReadAllText(main), main).Bytes,
      File.ReadAllBytes(InFolder(Path.Combine("build", "demo.istapp"))));
  }

  [Fact]
  public void Build_InAProject_WithAnOutputPath_WritesThere()
  {
    var main = WriteProject("demo");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", main, "-o", InFolder("elsewhere.istapp")));
    Assert.True(File.Exists(InFolder("elsewhere.istapp")));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void Build_InAProject_WithErrors_MakesNoBuildFolder()
  {
    WriteProject("demo");
    var broken = WriteSource("broken.fors", "1 +");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", broken));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void Build_InAProject_RunsFromTheBuildFolder()
  {
    var main = WriteProject("demo");
    File.WriteAllText(main, "fn f(): int { 3 }\nf() >> exit");

    Invoke("build", "--vm", main);

    Assert.Equal(3, Invoke("run", InFolder(Path.Combine("build", "demo.istapp"))));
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
    Assert.Equal("# Built programs\n/build/\n*.istapp\n", File.ReadAllText(Path.Combine(folder, ".gitignore")));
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

  // A program that stops with `exit` makes run exit with its code, from
  // source and from a built file alike.
  [Fact]
  public void Run_ExitsWithTheCodeTheProgramGaveExit()
  {
    var source = WriteSource("prog.fors", "5 >> exit");

    Assert.Equal(5, Invoke("run", source));
    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", source));
    Assert.Equal(5, Invoke("run", InFolder("prog.istapp")));
  }

  [Fact]
  public void Build_WritesTheCompiledFileNextToTheSource()
  {
    var source = WriteSource("prog.fors", "1 + 2 -> x");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", source));
    Assert.True(File.Exists(InFolder("prog.istapp")));
  }

  [Fact]
  public void Build_WritesWhatPipelineBuildGives()
  {
    var source = WriteSource("prog.fors", "fn f(n: int): int { n * 2 }\nf(21) -> x");

    Invoke("build", "--vm", source);

    Assert.Equal(
      Pipeline.Build(File.ReadAllText(source), source).Bytes,
      File.ReadAllBytes(InFolder("prog.istapp")));
  }

  [Theory]
  [InlineData("--out")]
  [InlineData("-o")]
  public void Build_WritesToTheOutputPathGiven(string option)
  {
    var source = WriteSource("prog.fors", "1 -> x");
    var output = InFolder("other.istapp");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", source, option, output));
    Assert.True(File.Exists(output));
    Assert.False(File.Exists(InFolder("prog.istapp")));
  }

  [Fact]
  public void Build_ReplacesAnOlderCompiledFile()
  {
    var source = WriteSource("prog.fors", "1 -> x");
    File.WriteAllText(InFolder("prog.istapp"), "old");

    Assert.Equal(ExitCode.Success, Invoke("build", "--vm", source));
    Assert.NotEqual("old", File.ReadAllText(InFolder("prog.istapp")));
  }

  [Theory]
  [InlineData("1 +")]
  [InlineData("x >> print")]
  public void Build_WithErrors_WritesNothing(string program)
  {
    var source = WriteSource("broken.fors", program);

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", source));
    Assert.False(File.Exists(InFolder("broken.istapp")));
  }

  [Fact]
  public void Build_WithErrors_LeavesAnOlderCompiledFileAlone()
  {
    var source = WriteSource("prog.fors", "1 +");
    File.WriteAllText(InFolder("prog.istapp"), "old");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", source));
    Assert.Equal("old", File.ReadAllText(InFolder("prog.istapp")));
  }

  [Fact]
  public void Build_OfAMissingFile_Fails()
  {
    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", InFolder("missing.fors")));
  }

  [Fact]
  public void Build_IntoAFolder_Fails()
  {
    var source = WriteSource("prog.fors", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", source, "-o", _folder));
  }

  [Fact]
  public void Build_IntoAMissingFolder_FailsAndCreatesNoFolder()
  {
    var source = WriteSource("prog.fors", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--vm", source, "-o", InFolder(Path.Combine("nope", "x.istapp"))));
    Assert.False(Directory.Exists(InFolder("nope")));
  }

  [Fact]
  public void Run_ABuiltFile_Succeeds()
  {
    var source = WriteSource("prog.fors", "fn f(n: int): int { n * 2 }\nf(21) -> x");
    Invoke("build", "--vm", source);

    Assert.Equal(ExitCode.Success, Invoke("run", InFolder("prog.istapp")));
  }

  [Fact]
  public void Run_ABuiltFileWithARuntimeError_Fails()
  {
    var source = WriteSource("prog.fors", "1 / 0 -> x");
    Invoke("build", "--vm", source);

    Assert.Equal(ExitCode.Failure, Invoke("run", InFolder("prog.istapp")));
  }

  [Fact]
  public void Run_AFileThatIsNotBytecode_Fails()
  {
    var path = WriteSource("fake.istapp", "1 -> x");

    Assert.Equal(ExitCode.Failure, Invoke("run", path));
  }

  [Fact]
  public void Run_AMissingCompiledFile_Fails()
  {
    Assert.Equal(ExitCode.Failure, Invoke("run", InFolder("missing.istapp")));
  }

  [Fact]
  public void Run_ASourceFile_Succeeds()
  {
    var source = WriteSource("prog.fors", "1 -> x");

    Assert.Equal(ExitCode.Success, Invoke("run", source));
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

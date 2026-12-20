namespace Fors.Tests;

// std.project.path: a path from the project's folder (or the program's own
// without a project), decided when the program is compiled.
public sealed class ProjectPathTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-path-{Guid.NewGuid():N}");

  public ProjectPathTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private string Write(string name, string source)
  {
    var path = Path.Combine(_folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, source);
    return path;
  }

  private static string Runs(string path)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(File.ReadAllText(path), output, path: path));
    return output.ToString();
  }

  private const string PrintPath = "use std.project\n\"day1.input\" >> project.path >> print\n";

  [Fact]
  public void InAProject_PathsStartAtTheProjectsFolder()
  {
    Write("fors.project", "Project(name: \"p\")\n");
    var day = Write("days/day1.fors", PrintPath);

    Assert.Equal(Path.Combine(_folder, "day1.input") + "\n", Runs(day));
  }

  [Fact]
  public void WithoutAProject_PathsStartAtTheProgramsFolder()
  {
    var day = Write("days/day1.fors", PrintPath);

    Assert.Equal(Path.Combine(_folder, "days", "day1.input") + "\n", Runs(day));
  }

  [Fact]
  public void InAModule_PathsStartAtTheProgramsProject()
  {
    Write("fors.project", "Project(name: \"p\")\n");
    Write("utils.fors", "use std.project\npub fn input(day: int): string { \"day{day}.input\" >> project.path }\n");
    var day = Write("days/day1.fors", "use utils\n1 >> utils.input >> print\n");

    Assert.Equal(Path.Combine(_folder, "day1.input") + "\n", Runs(day));
  }

  [Fact]
  public void APathIsNormalized_AndAnAbsoluteOneKept()
  {
    var main = Write("main.fors", "use std.project\n\"a/../b.txt\" >> project.path >> print\n\"/x/y\" >> project.path >> print\n");

    // on Windows, /x/y is on the drive of the program's folder
    Assert.Equal($"{Path.Combine(_folder, "b.txt")}\n{Path.GetFullPath("/x/y", _folder)}\n", Runs(main));
  }

  [Fact]
  public void ReadingThroughIt_WorksFromAnyFolder()
  {
    Write("fors.project", "Project(name: \"p\")\n");
    Write("day1.input", "a\nb\n");
    var day = Write("days/day1.fors",
      "use std.project\nuse std.io.files\n\"day1.input\" >> project.path >> files.read ?? \"\" >> print\n");

    Assert.Equal("a\nb\n\n", Runs(day));
  }

  [Fact]
  public void WithoutAFile_PathsStartAtTheCurrentFolder()
  {
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(PrintPath, output));
    Assert.Equal(Path.GetFullPath("day1.input") + "\n", output.ToString());
  }

  [Fact]
  public void Here_StartsAtTheFolderOfTheFileItIsWrittenIn()
  {
    Write("fors.project", "Project(name: \"p\")\n");
    Write("lib/files.fors", """
      use std.project
      pub fn data(): string { "data.txt" >> project.here }
      """);
    var day = Write("days/day1.fors", """
      use lib.files
      use std.project
      files.data() >> print
      "x.txt" >> project.here >> print
      """);

    Assert.Equal($"{Path.Combine(_folder, "lib", "data.txt")}\n{Path.Combine(_folder, "days", "x.txt")}\n",
      Runs(day));
  }

  [Fact]
  public void Here_CanReadAFileWhileCompiling()
  {
    Write("lib/data.bin", "abc");
    Write("lib/files.fors", """
      use std.io.files
      use std.project
      pub fn data(): bytes { comptime ("data.bin" >> project.here >> files.read_bytes ?? bytes("")) }
      """);
    var main = Write("main.fors", "use lib.files\nfiles.data() >> print\n");

    Assert.Equal("bytes([97, 98, 99])\n", Runs(main));
  }

  // A comptime expression in a module doesn't keep the main file's
  // functions from reading its top-level values when it runs.
  [Fact]
  public void AModulesComptime_LeavesTheMainFilesValuesAlone()
  {
    Write("lib/files.fors", "pub fn size(): int { comptime [1, 2, 3] >> length }\n");
    var main = Write("main.fors", """
      use lib.files
      10 -> limit
      0 -> mut count
      fn more(): int {
        count + 1 => count
        files.size() + limit + count
      }
      more() >> print
      """);

    Assert.Equal("14\n", Runs(main));
  }

  [Fact]
  public void ProgramsAreBuiltIntoTheConfigurationsFolder()
  {
    Write("fors.project", "Project(name: \"p\", programs: [\"app\": Program(main: \"app.fors\")])\n");
    var main = Write("main.fors", """
      use std.project
      project.configuration() >> print
      "app" >> project.built >> print
      """);

    Assert.Equal($"debug\n{Path.Combine(_folder, "build", "debug", "app")}\n", Runs(main));
  }

  [Fact]
  public void ItTakesAString()
  {
    var error = Assert.Single(Pipeline.Compile("use std.project\n1 >> project.path\n").Diagnostics);

    Assert.Equal("expected string, found int", error.Message);
  }
}

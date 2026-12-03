namespace Fors.Tests;

// The project file, `fors.project`: one `Project(…)` written with values
// only, checked against the standard library's Project struct. A file
// inside the folder (or below) belongs to the project.
public class ProjectFileTests
{
  private static (string Message, string Covered)[] Errors(string source)
  {
    var project = Pipeline.ReadProject(source);
    return [.. project.Diagnostics.Select(d => (d.Message, source[d.Span.Start.Index..d.Span.End.Index]))];
  }

  [Theory]
  [InlineData("Project(name: \"aoc_2023\")", "aoc_2023", "0.1.0")]
  [InlineData("# a comment\nProject(\n  name: \"aoc\",\n  version: \"2.0.0\",\n)\n", "aoc", "2.0.0")]
  [InlineData("Project(version: \"1\", name: \"x\")", "x", "1")]
  public void AProjectFile_GivesItsNameAndVersion(string source, string name, string version)
  {
    var project = Pipeline.ReadProject(source);

    Assert.Empty(project.Diagnostics);
    Assert.Equal((name, version), (project.Name, project.Version));
  }

  [Theory]
  [InlineData("Project(name: \"a\")", "main.fors")]
  [InlineData("Project(name: \"a\", main: \"src/start.fors\")", "src/start.fors")]
  public void AProjectFile_NamesItsMainFile(string source, string main)
  {
    Assert.Equal(main, Pipeline.ReadProject(source).Main);
  }

  [Theory]
  [InlineData("Project(nam: \"x\")", "Project has no field 'nam'", "nam")]
  [InlineData("Project(name: 5)", "expected string, found int", "5")]
  [InlineData("Project(version: \"1\")", "Project is missing field 'name'", "Project(version: \"1\")")]
  [InlineData("Project(name: \"a\" ++ \"b\")",
    "a project file holds only values (text, numbers, lists, maps and structs)", "\"a\" ++ \"b\"")]
  [InlineData("Project(name: other)", "a project file holds only values (text, numbers, lists, maps and structs)",
    "other")]
  [InlineData("Project(name: Thing(x: 1))", "unknown struct 'Thing'", "Thing")]
  [InlineData("", "a project file holds a Project(…), such as Project(name: \"my_project\")", "")]
  [InlineData("Project(name: \"a\")\n5 -> x", "a project file holds one Project(…) and nothing else", "5 -> x")]
  [InlineData("Thing(name: \"a\")", "a project file holds a Project(…), such as Project(name: \"my_project\")",
    "Thing(name: \"a\")")]
  [InlineData("5 -> x", "a project file holds a Project(…), such as Project(name: \"my_project\")", "5 -> x")]
  [InlineData("fn f() { }\nProject(name: \"a\")", "a project file holds only a Project(…)", "fn f() { }")]
  [InlineData("Project(name: \"a\"", "expected ')'", "")]
  public void ABrokenProjectFile_IsReported(string source, string message, string covered)
  {
    var project = Pipeline.ReadProject(source);

    Assert.Contains((message, covered), Errors(source));
    Assert.Null(project.Name);
  }

  [Fact]
  public void AProjectFile_ListsItsOtherPrograms()
  {
    var project = Pipeline.ReadProject("""
      Project(
        name: "site",
        programs: [
          "app": Program(main: "app.fors", target: "wasm"),
          "tool": Program(main: "tools/tool.fors"),
        ],
      )
      """);

    Assert.Empty(project.Diagnostics);
    Assert.Equal(
      [new ProgramInfo("app", "app.fors", "wasm"), new ProgramInfo("tool", "tools/tool.fors", "native")],
      project.Programs.OrderBy(p => p.Name));
    Assert.Empty(Pipeline.ReadProject("Project(name: \"a\")").Programs);
  }

  [Theory]
  [InlineData("\"site\": Program(main: \"a.fors\")", "'site' is the project's own name, which its main program is built under",
    "\"site\"")]
  [InlineData("\"x y\": Program(main: \"a.fors\")",
    "'x y' can't be a program's name: use letters, digits, '_' and '-', starting with a letter", "\"x y\"")]
  [InlineData("\"app\": Program(main: \"\")", "a program's main file can't be empty", "Program(main: \"\")")]
  [InlineData("\"app\": Program(main: \"a.fors\", target: \"js\")", "'js' isn't a target",
    "Program(main: \"a.fors\", target: \"js\")")]
  [InlineData("\"app\": Program(target: \"wasm\")", "Program is missing field 'main'", "Program(target: \"wasm\")")]
  public void ABrokenProgram_IsReported(string entry, string message, string covered)
  {
    var source = $"Project(name: \"site\", programs: [{entry}])";

    Assert.Contains((message, covered), Errors(source));
  }

  // The errors carry no places in the standard library's file.
  [Fact]
  public void ProjectErrors_HaveNoRelatedPlaces()
  {
    Assert.All(Pipeline.ReadProject("Project(version: \"1\")").Diagnostics, d => Assert.Empty(d.RelatedLabels));
  }

  [Fact]
  public void FindProject_WalksUpToTheNearestProjectFile()
  {
    var root = Directory.CreateTempSubdirectory("fors-project-");
    try
    {
      var nested = Directory.CreateDirectory(Path.Combine(root.FullName, "a", "b"));
      var main = Path.Combine(nested.FullName, "main.fors");
      File.WriteAllText(main, "");

      Assert.Null(Pipeline.FindProject(main) is { } found && found.StartsWith(root.FullName) ? found : null);

      var projectFile = Path.Combine(root.FullName, "fors.project");
      File.WriteAllText(projectFile, "Project(name: \"x\")");
      Assert.Equal(projectFile, Pipeline.FindProject(main));

      var inner = Path.Combine(root.FullName, "a", "fors.project");
      File.WriteAllText(inner, "Project(name: \"y\")");
      Assert.Equal(inner, Pipeline.FindProject(main));
    }
    finally
    {
      root.Delete(recursive: true);
    }
  }
}

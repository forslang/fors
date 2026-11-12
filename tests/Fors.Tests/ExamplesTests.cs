using System.Runtime.CompilerServices;

namespace Fors.Tests;

// Every program in examples/ and its folders must lex and parse without
// diagnostics, so a parser change that breaks one of them shows up here.
// scratch.fors is a local scratch file and is skipped.
//
// An example with a .out file next to it (fizzbuzz_while.fors and
// fizzbuzz_while.out) must also run without errors and print exactly that
// text. These expected-output tests stand in for a reference
// implementation: every back end has to give the same output. An example
// that can't run yet simply has no .out file. In a project folder, the .out
// sits next to the file that runs (calculator/main.out), and the example
// runs from its path, so its modules are found as `fors run` finds them.
public class ExamplesTests
{
  private static string ExamplesDirectory([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "examples"));

  public static TheoryData<string> Examples()
  {
    var data = new TheoryData<string>();
    foreach (var name in Find("*.fors"))
    {
      if (name != "scratch.fors")
      {
        data.Add(name);
      }
    }

    return data;
  }

  // Paths from examples/, with '/' between folders on every system.
  private static IEnumerable<string> Find(string pattern) =>
    Directory.EnumerateFiles(ExamplesDirectory(), pattern, SearchOption.AllDirectories)
      .Select(path => Path.GetRelativePath(ExamplesDirectory(), path).Replace('\\', '/'))
      .Order(StringComparer.Ordinal);

  private static string FullPath(string name) => Path.Combine(ExamplesDirectory(), name);

  private static IEnumerable<string> RunnableExampleNames() =>
    Find("*.out").Select(name => Path.ChangeExtension(name, ".fors"));

  public static TheoryData<string> RunnableExamples() => new(RunnableExampleNames());

  // Line endings are normalised, so a checkout with Windows line endings
  // still compares equal.
  private static string ReadExample(string name) =>
    File.ReadAllText(FullPath(name)).ReplaceLineEndings("\n");

  [Theory]
  [MemberData(nameof(Examples))]
  public void Example_ParsesWithoutDiagnostics(string name)
  {
    var source = File.ReadAllText(FullPath(name));

    Assert.Empty(Pipeline.Parse(source).Diagnostics);
  }

  [Fact]
  public void FizzBuzz_HasBothFunctionsAndBothLoops()
  {
    var source = File.ReadAllText(FullPath("fizzbuzz.fors"));

    var program = Pipeline.Parse(source).Program;

    Assert.Equal(["fizz_buzz", "fizz_buzz_alt"], program.Functions.Select(f => f.Name));
    Assert.Equal(2, program.Statements.Count);
  }

  [Theory]
  [MemberData(nameof(RunnableExamples))]
  public void Example_PrintsItsExpectedOutput(string name)
  {
    var output = new StringWriter { NewLine = "\n" };

    var diagnostics = Pipeline.Run(ReadExample(name), output, path: FullPath(name));

    Assert.Empty(diagnostics);
    Assert.Equal(ReadExample(Path.ChangeExtension(name, ".out")), output.ToString());
  }

  // Built into an .istapp file's bytes and run from those, an example
  // must print the same.
  [Theory]
  [MemberData(nameof(RunnableExamples))]
  public void Example_PrintsItsExpectedOutput_WhenBuiltFirst(string name)
  {
    var output = new StringWriter { NewLine = "\n" };
    var build = Pipeline.Build(ReadExample(name), FullPath(name));
    Assert.Empty(build.Diagnostics);

    var result = Pipeline.RunBytecode(build.Bytes, output);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal(ReadExample(Path.ChangeExtension(name, ".out")), output.ToString());
  }

  // A .out file without its program would silently test nothing.
  [Fact]
  public void EveryExpectedOutput_HasItsExample()
  {
    foreach (var name in RunnableExampleNames())
    {
      Assert.True(File.Exists(FullPath(name)), $"{name} is missing");
    }
  }

  [Fact]
  public void AProjectExample_IsRun()
  {
    Assert.Contains("calculator/main.fors", RunnableExampleNames());
  }

  [Fact]
  public void AtLeastOneExample_IsRun()
  {
    Assert.NotEmpty(RunnableExampleNames());
  }
}

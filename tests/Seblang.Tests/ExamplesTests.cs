using System.Runtime.CompilerServices;

namespace Seblang.Tests;

// Every program in examples/ must lex and parse without diagnostics, so a
// parser change that breaks one of them shows up here. scratch.sl is a
// local scratch file and is skipped.
public class ExamplesTests
{
  private static string ExamplesDirectory([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "examples"));

  public static TheoryData<string> Examples()
  {
    var data = new TheoryData<string>();
    foreach (var path in Directory.EnumerateFiles(ExamplesDirectory(), "*.sl").Order())
    {
      var name = Path.GetFileName(path);
      if (name != "scratch.sl")
      {
        data.Add(name);
      }
    }

    return data;
  }

  [Theory]
  [MemberData(nameof(Examples))]
  public void Example_ParsesWithoutDiagnostics(string name)
  {
    var source = File.ReadAllText(Path.Combine(ExamplesDirectory(), name));

    Assert.Empty(Pipeline.Parse(source).Diagnostics);
  }

  [Fact]
  public void FizzBuzz_HasBothFunctionsAndBothLoops()
  {
    var source = File.ReadAllText(Path.Combine(ExamplesDirectory(), "fizzbuzz.sl"));

    var program = Pipeline.Parse(source).Program;

    Assert.Equal(["fizz_buzz", "fizz_buzz_alt"], program.Functions.Select(f => f.Name));
    Assert.Equal(2, program.Statements.Count);
  }
}

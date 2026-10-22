using System.Runtime.CompilerServices;
using Seblang.Lexing;
using Seblang.Parsing;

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
    var diagnostics = new DiagnosticBag();

    var tokens = Terminators.Insert(new Lexer(source, diagnostics).Tokenize().Tokens);
    new Parser(tokens, diagnostics).Parse();

    Assert.Empty(diagnostics);
  }

  [Fact]
  public void FizzBuzz_HasBothFunctionsAndBothLoops()
  {
    var source = File.ReadAllText(Path.Combine(ExamplesDirectory(), "fizzbuzz.sl"));
    var diagnostics = new DiagnosticBag();

    var tokens = Terminators.Insert(new Lexer(source, diagnostics).Tokenize().Tokens);
    var program = new Parser(tokens, diagnostics).Parse();

    Assert.Equal(["fizz_buzz", "fizz_buzz_alt"], program.Functions.Select(f => f.Name));
    Assert.Equal(2, program.Statements.Count);
  }
}

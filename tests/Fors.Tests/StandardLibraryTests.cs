using Fors.Parsing;
using Fors.Runtime;

namespace Fors.Tests;

// The standard library's declaration files, Std/*.fors next to the binary:
// one file per module (prelude.fors for the prelude), holding a documented
// native fn for every native the runtime has. The runtime keeps the natives'
// names and arities in C#, so these tests keep both sides in step: every
// native is declared in its module's file, nothing else is, and every
// declaration takes as many parameters as the native. A native that takes
// several kinds of value has one declaration per kind.
public class StandardLibraryTests
{
  private static string StdDirectory => Path.Combine(AppContext.BaseDirectory, "Std");

  // The file a module's natives are declared in: prelude.fors for the
  // prelude, otherwise the module's last name (std.strings is strings.fors).
  private static string FileFor(string? module) =>
    module is null ? "prelude.fors" : $"{module[(module.LastIndexOf('.') + 1)..]}.fors";

  private static IEnumerable<string> ExpectedFiles() =>
    Builtins.Functions.Select(f => FileFor(f.Module)).Distinct().Order();

  public static TheoryData<string> Files() => new(ExpectedFiles());

  private static ParseResult ParseFile(string file) =>
    Pipeline.Parse(File.ReadAllText(Path.Combine(StdDirectory, file)));

  private static IEnumerable<NativeFunctionObject> NativesOf(string file) =>
    Builtins.Functions.Where(f => FileFor(f.Module) == file);

  [Fact]
  public void TheFiles_AreCopiedNextToTheBinary()
  {
    Assert.True(Directory.Exists(StdDirectory), $"no standard library folder at {StdDirectory}");
  }

  // One file per module, and no file for a module that doesn't exist.
  [Fact]
  public void ThereIsOneFilePerModule()
  {
    var files = Directory.EnumerateFiles(StdDirectory, "*.fors").Select(Path.GetFileName).Order();

    Assert.Equal(ExpectedFiles(), files);
  }

  [Theory]
  [MemberData(nameof(Files))]
  public void EachFile_ParsesWithoutErrors(string file)
  {
    var diagnostics = ParseFile(file).Diagnostics;

    Assert.True(
      diagnostics.Count == 0,
      string.Join("\n", diagnostics.Select(d => $"{file}:{d.Span.Start.Line}:{d.Span.Start.Column}: {d.Message}")));
  }

  [Theory]
  [MemberData(nameof(Files))]
  public void EachFile_HoldsOnlyNativeDeclarations(string file)
  {
    var program = ParseFile(file).Program;

    Assert.Empty(program.Uses);
    Assert.Empty(program.Functions);
    Assert.Empty(program.Statements);
    Assert.NotEmpty(program.NativeFunctions);
  }

  // Every native of the module is declared, and nothing else is.
  [Theory]
  [MemberData(nameof(Files))]
  public void EachFile_DeclaresExactlyTheNativesOfItsModule(string file)
  {
    var declared = ParseFile(file).Program.NativeFunctions.Select(n => n.Name).Distinct().Order();

    Assert.Equal(NativesOf(file).Select(f => f.Name).Order(), declared);
  }

  // A native with several declarations (one per kind of value it takes) has
  // the same arity in each, since it is one function at runtime.
  [Theory]
  [MemberData(nameof(Files))]
  public void EveryDeclaration_TakesAsManyParametersAsTheNative(string file)
  {
    var arities = NativesOf(file).ToDictionary(f => f.Name, f => f.Arity);

    foreach (var declaration in ParseFile(file).Program.NativeFunctions)
    {
      Assert.True(
        arities.TryGetValue(declaration.Name, out var arity) && declaration.Parameters.Count == arity,
        $"{file}:{declaration.Span.Start.Line}: '{declaration.Name}' takes {declaration.Parameters.Count} "
        + $"parameters, but the native takes {(arities.TryGetValue(declaration.Name, out var a) ? a : "none")}");
    }
  }

  // Documentation is the comment lines directly above a declaration.
  [Theory]
  [MemberData(nameof(Files))]
  public void EveryDeclaration_HasADocComment(string file)
  {
    var result = ParseFile(file);
    var commentLines = result.Comments.Select(c => c.Span.Start.Line).ToHashSet();

    foreach (var declaration in result.Program.NativeFunctions)
    {
      Assert.True(
        commentLines.Contains(declaration.Span.Start.Line - 1),
        $"{file}:{declaration.Span.Start.Line}: '{declaration.Name}' has no comment directly above it");
    }
  }

  // Parameter names show in hover and signature help, so none is missing.
  [Theory]
  [MemberData(nameof(Files))]
  public void EveryParameter_HasADistinctName(string file)
  {
    foreach (var declaration in ParseFile(file).Program.NativeFunctions)
    {
      var names = declaration.Parameters.Select(p => p.Name).ToList();

      Assert.Equal(names.Distinct(), names);
    }
  }
}

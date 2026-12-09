using Fors.Parsing;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Tests;

// The standard library's declaration files, Std/*.fors next to the binary:
// one file per module (prelude.fors for the prelude), holding a documented
// native fn for every native the runtime has, and documented functions
// written in Fors with their bodies (std.lists.map). The runtime keeps the natives'
// names and arities in C#, so these tests keep both sides in step: every
// native is declared in its module's file, nothing else is, and every
// declaration takes as many parameters as the native. A native that takes
// several kinds of value has one declaration per kind.
public class StandardLibraryTests
{
  private static string StdDirectory => Path.Combine(AppContext.BaseDirectory, "Std");

  // The file a module's natives are declared in: prelude.fors for the
  // prelude, otherwise the module's path after std, a folder per name before
  // the last (std.strings is strings.fors, std.time.dates time/dates.fors).
  private static string FileFor(string? module) =>
    module is null ? "prelude.fors" : $"{module[(module.IndexOf('.') + 1)..].Replace('.', '/')}.fors";

  // A file for each module with natives, and for each written only in Fors
  // (std.env), which the loader finds as modules.
  private static IEnumerable<string> ExpectedFiles() =>
    Builtins.Functions.Select(f => FileFor(f.Module))
      .Concat(Pipeline.Modules.Where(m => !m.IsNamespace).Select(m => FileFor(m.Path)))
      .Distinct().Order();

  public static TheoryData<string> Files() => new(ExpectedFiles());

  private static bool IsModuleFile(ProgramNode program) =>
    program.Functions.Any(f => f.IsPublic) || program.Structs.Any(d => d.IsPublic) || program.Enums.Any(d => d.IsPublic);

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
    var files = Directory.EnumerateFiles(StdDirectory, "*.fors", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(StdDirectory, f).Replace('\\', '/')).Order();

    Assert.Equal(ExpectedFiles().Order(), files);
  }

  // std.project holds the project file's struct next to its path native.
  private const string ProjectFile = "project.fors";

  [Fact]
  public void TheProjectFile_DeclaresTheProjectStruct()
  {
    var result = ParseFile(ProjectFile);
    Assert.Equal(["Project", "Program", "Dependency"], result.Program.Structs.Select(s => s.Name));
    var project = result.Program.Structs[0];

    Assert.Empty(result.Diagnostics);
    Assert.Equal(["name", "version", "main", "lib", "dependencies", "programs", "env_files", "run_env"], project.Fields.Select(f => f.Name));
    Assert.Equal(["git", "version", "path"], result.Program.Structs[2].Fields.Select(f => f.Name));
    Assert.Equal(["main", "target"], result.Program.Structs[1].Fields.Select(f => f.Name));
    Assert.Empty(Pipeline.Compile(File.ReadAllText(Path.Combine(StdDirectory, ProjectFile)), SourceKind.StandardLibrary)
      .Diagnostics);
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
  public void EachFile_HoldsOnlyDeclarations(string file)
  {
    var program = ParseFile(file).Program;

    Assert.True(program.NativeFunctions.Count + program.Functions.Count > 0);

    // A module (with `pub`) may also bind values, as the program's own
    // modules do; it declares no natives.
    if (IsModuleFile(program))
    {
      // It may use other standard modules (std.time.dates uses none,
      // std.time.date_times uses dates and times), never a file of its own.
      Assert.All(program.Uses, u => Assert.Equal("std", u.Path[0].Text));
      Assert.All(program.Statements, s => Assert.IsType<BindStatement>(s));
      Assert.Empty(program.NativeFunctions);
    }
    else
    {
      Assert.Empty(program.Uses);
      Assert.Empty(program.Statements);
    }
  }

  // Function bodies are checked and compiled as the standard library, where
  // native declarations are allowed.
  [Theory]
  [MemberData(nameof(Files))]
  public void EachFile_CompilesWithoutErrors(string file)
  {
    var path = Path.Combine(StdDirectory, file);
    var diagnostics = Pipeline.Compile(File.ReadAllText(path), SourceKind.StandardLibrary, path).Diagnostics;

    Assert.True(
      diagnostics.Count == 0,
      string.Join("\n", diagnostics.Select(d => $"{file}:{d.Span.Start.Line}:{d.Span.Start.Column}: {d.Message}")));
  }

  // A function written in Fors is one name of the module, so it can't share
  // a name with a native.
  [Theory]
  [MemberData(nameof(Files))]
  public void NoFunction_HasANativesName(string file)
  {
    var natives = NativesOf(file).Select(f => f.Name).ToHashSet();

    Assert.All(ParseFile(file).Program.Functions, f => Assert.DoesNotContain(f.Name, natives));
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

    // A file written as a module (with `pub`) documents what it gives; its
    // private helpers need no comment.
    var isModule = IsModuleFile(result.Program);
    var declarations = result.Program.NativeFunctions.Select(n => (n.Name, n.Span))
      .Concat(result.Program.Functions.Where(f => !isModule || f.IsPublic).Select(f => (f.Name, f.Span)))
      .Concat(result.Program.Structs.Where(d => isModule && d.IsPublic).Select(d => (d.Name, d.Span)))
      .Concat(result.Program.Enums.Where(d => isModule && d.IsPublic).Select(d => (d.Name, d.Span)));
    foreach (var (name, span) in declarations)
    {
      Assert.True(
        commentLines.Contains(span.Start.Line - 1),
        $"{file}:{span.Start.Line}: '{name}' has no comment directly above it");
    }
  }

  // Parameter names show in hover and signature help, so none is missing.
  [Theory]
  [MemberData(nameof(Files))]
  public void EveryParameter_HasADistinctName(string file)
  {
    var program = ParseFile(file).Program;
    foreach (var parameters in program.NativeFunctions.Select(n => n.Parameters)
               .Concat(program.Functions.Select(f => f.Parameters)))
    {
      var names = parameters.Select(p => p.Name).ToList();

      Assert.Equal(names.Distinct(), names);
    }
  }
}

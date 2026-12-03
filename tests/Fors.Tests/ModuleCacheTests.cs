namespace Fors.Tests;

// The editor keeps checked modules between checks (ModuleCache): a check
// using it must give exactly what a check from scratch gives, through any
// sequence of edits to the main file and its modules. Each test walks
// through edits and compares the two at every step.
public sealed class ModuleCacheTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-cache-{Guid.NewGuid():N}");
  private readonly ModuleCache _cache = new();

  // The modules' texts as the editor has them (unsaved), by file.
  private readonly Dictionary<string, string> _open = [];

  public ModuleCacheTests() => Directory.CreateDirectory(_folder);

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Main => Path.Combine(_folder, "main.fors");

  // A module as it is on disk and in the editor (where it may differ).
  private void Module(string name, string text)
  {
    var file = Path.Combine(_folder, name);
    if (!File.Exists(file))
    {
      File.WriteAllText(file, text);
    }

    _open[file] = text;
  }

  private string? ReadOpen(string file) => _open.GetValueOrDefault(file);

  // Checks the main file with the cache and from scratch, requires the same
  // results, and gives how many modules the cache used again.
  private int Step(string main)
  {
    File.WriteAllText(Main, main);
    var (compiled, analysis) = Pipeline.CompileAndAnalyze(main, SourceKind.Program, Main, ReadOpen, _cache);
    var (fresh, freshAnalysis) = Pipeline.CompileAndAnalyze(main, SourceKind.Program, Main, ReadOpen);

    // the modules were found (a check stopping at the load says nothing)
    Assert.DoesNotContain(fresh.Diagnostics, d => d.Message.StartsWith("there is no", StringComparison.Ordinal));
    Assert.Equal(Shown(fresh.Diagnostics), Shown(compiled.Diagnostics));
    Assert.Equal(Shown(fresh.Warnings), Shown(compiled.Warnings));
    Assert.Equal(fresh.Disassembly, compiled.Disassembly);
    Assert.Equal(freshAnalysis.Symbols, analysis.Symbols);
    Assert.Equal(freshAnalysis.Locals, analysis.Locals);
    Assert.Equal(freshAnalysis.Stages, analysis.Stages);
    Assert.Equal(freshAnalysis.BindHints, analysis.BindHints);
    Assert.Equal(freshAnalysis.Highlights, analysis.Highlights);
    Assert.Equal(freshAnalysis.NativeCalls, analysis.NativeCalls);
    Assert.Equal(freshAnalysis.Outline.Select(o => o.Name), analysis.Outline.Select(o => o.Name));
    Assert.Equal(freshAnalysis.ModuleMembers.Select(m => (m.Prefix, m.Name)),
      analysis.ModuleMembers.Select(m => (m.Prefix, m.Name)));
    return _cache.LastReused;
  }

  private static IEnumerable<string> Shown(IEnumerable<Diagnostic> diagnostics) =>
    diagnostics.Select(d => $"{d.File}:{d.Span.Start.Line}:{d.Span.Start.Column}: {d.MessageWithHint}");

  [Fact]
  public void AnUnchangedModule_IsUsedAgain_AndAChangedOneIsNot()
  {
    Module("shapes.fors", "pub struct Point { x: int, y: int }\npub fn sum(p: Point): int { p.x + p.y }\n");
    Assert.Equal(0, Step("use shapes\nshapes.Point(x: 1, y: 2) >> shapes.sum >> print\n"));
    Assert.Equal(1, Step("use shapes\nshapes.Point(x: 3, y: 4) >> shapes.sum >> print\n"));
    Assert.Equal(1, Step("use shapes\nshapes.Point(x: 3, y: \"a\") >> shapes.sum >> print\n"));

    Module("shapes.fors", "pub struct Point { x: int, y: int, z: int = 0 }\npub fn sum(p: Point): int { p.x + p.y + p.z }\n");
    Assert.Equal(0, Step("use shapes\nshapes.Point(x: 3, y: 4, z: 5) >> shapes.sum >> print\n"));
    Assert.Equal(1, Step("use shapes\nshapes.Point(x: 3, y: 4, zz: 5) >> shapes.sum >> print\n"));
  }

  [Fact]
  public void AModuleUsingAChangedOne_IsCheckedAgain()
  {
    Module("base.fors", "pub fn one(): int { 1 }\n");
    Module("middle.fors", "use base\npub fn two(): int { base.one() + 1 }\n");
    Step("use middle\nmiddle.two() >> print\n");
    Assert.Equal(2, Step("use middle\nmiddle.two() + 1 >> print\n"));

    Module("base.fors", "pub fn one(): string { \"one\" }\n");
    Assert.Equal(0, Step("use middle\nmiddle.two() >> print\n"));
    Assert.Equal(2, Step("use middle\nmiddle.two() >> print\n\n"));
  }

  // The main file deriving a module's trait has the module make copies for
  // its types: that module (and those using it) can't be kept as checked.
  [Fact]
  public void DerivingInTheMainFile_ChecksTheModuleAfresh()
  {
    const string person = "use std.json\nstruct Person: json.Jsonable { name: string }\n";
    Assert.Equal(0, Step("use std.json\n1 >> print\n"));
    Assert.True(Step("use std.json\n2 >> print\n") > 0);

    // the main file starts deriving: what was kept is written into, so it
    // is checked afresh
    Step(person + "Person(name: \"a\") >> json.encode >> print\n");
    Step(person + "Person(name: \"b\") >> json.encode >> print\n");
    Step("use std.json\nstruct Person: json.Jsonable { name: string, age: int = 0 }\n"
         + "Person(name: \"b\", age: 3) >> json.encode >> print\n");

    // and stops: nothing of the old copies is left
    Step("use std.json\nstruct Person { name: string }\nPerson(name: \"b\") >> json.encode >> print\n");
    Assert.True(Step("use std.json\n3 >> print\n") > 0);
  }

  // A module deriving another's trait: both are kept while neither changes.
  [Fact]
  public void AModuleDerivingAnothersTrait_IsKeptWithIt()
  {
    Module("people.fors", "use std.json\npub struct Person: json.Jsonable { name: string }\n");
    Step("use people\nuse std.json\npeople.Person(name: \"a\") >> json.encode >> print\n");
    var reused = Step("use people\nuse std.json\npeople.Person(name: \"b\") >> json.encode >> print\n");
    Assert.True(reused > 1);

    Module("people.fors", "use std.json\npub struct Person: json.Jsonable { name: string, age: int = 1 }\n");
    Step("use people\nuse std.json\npeople.Person(name: \"b\") >> json.encode >> print\n");
    Module("people.fors", "use std.json\npub struct Person { name: string }\n");
    Step("use people\nuse std.json\npeople.Person(name: \"b\") >> json.encode >> print\n");
    Assert.True(Step("use people\nuse std.json\n1 >> print\n") > 1);
  }

  // An impl for a built-in type, on a module's trait: gone when the main
  // file drops it.
  [Fact]
  public void AnImplForABuiltInType_DoesntOutliveTheFileWritingIt()
  {
    Module("shows.fors", "pub trait Show { fn show(value: Self): string }\npub fn shown[T: Show](v: T): string { v >> show }\n");
    Step("use shows\nuse shows.{Show}\n1 >> shows.shown >> print\n");
    Step("use shows\nuse shows.{Show}\nimpl Show for int { fn show(value: int): string { \"int\" } }\n"
         + "1 >> shows.shown >> print\n");
    Step("use shows\nuse shows.{Show}\n1 >> shows.shown >> print\n");
    Step("use shows\nuse shows.{Show}\nimpl Show for int { fn show(value: int): string { \"i\" } }\n"
         + "1 >> shows.shown >> print\n");
  }

  // A module function reading its types while compiling, called with the
  // main file's types as they change.
  [Fact]
  public void CopiesForTheMainFilesTypes_FollowItsEdits()
  {
    Module("reflect.fors",
      "use std.reflect\npub fn names[T](value: T): [string] { std.reflect.fields(T) >> for f { std.reflect.name(f) } }\n");
    Step("use reflect\nstruct P { a: int }\nP(a: 1) >> reflect.names >> print\n");
    Step("use reflect\nstruct P { a: int, b: int }\nP(a: 1, b: 2) >> reflect.names >> print\n");
    Step("use reflect\n1 >> print\n");
    Assert.True(Step("use reflect\n2 >> print\n") > 0);
  }

  // A module's own errors are shown each time, kept or not.
  [Fact]
  public void AModulesErrors_AreReportedEachTime()
  {
    Module("broken.fors", "pub fn f(): int { \"no\" }\n");
    Step("use broken\nbroken.f() >> print\n");
    Assert.Equal(1, Step("use broken\nbroken.f() >> print\n\n"));
    Module("broken.fors", "pub fn f(): int { 1 }\n");
    Step("use broken\nbroken.f() >> print\n");
  }

  // Every example program, checked twice with the cache (the second time
  // edited) and from scratch.
  [Theory]
  [MemberData(nameof(ExamplesTests.Examples), MemberType = typeof(ExamplesTests))]
  public void EveryExample_IsCheckedAsFromScratch(string name)
  {
    var path = Path.GetFullPath(Path.Combine(ExamplesFolder(), name));
    var source = File.ReadAllText(path);
    foreach (var text in new[] { source, source + "\n", source + "\n# edited\n" })
    {
      var (compiled, analysis) = Pipeline.CompileAndAnalyze(text, SourceKind.Program, path, null, _cache);
      var (fresh, freshAnalysis) = Pipeline.CompileAndAnalyze(text, SourceKind.Program, path);
      Assert.Equal(Shown(fresh.Diagnostics), Shown(compiled.Diagnostics));
      Assert.Equal(Shown(fresh.Warnings), Shown(compiled.Warnings));
      Assert.Equal(fresh.Disassembly, compiled.Disassembly);
      Assert.Equal(freshAnalysis.Symbols, analysis.Symbols);
      Assert.Equal(freshAnalysis.Highlights, analysis.Highlights);
    }
  }

  private static string ExamplesFolder([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "examples"));

  // The standard library's modules, several layers of them, and a file
  // that doesn't parse in between.
  [Fact]
  public void StandardModules_AreKept()
  {
    const string program = "use std.http\nuse std.json\nhttp.request(http.Get, \"/a\") >> then r { r.path } >> print\n";
    Step(program);
    var reused = Step(program + "\n");
    Assert.True(reused > 3);
    Step("use std.http\nhttp.request(http.Get, \n");
    Assert.True(Step(program) > 3);
  }
}

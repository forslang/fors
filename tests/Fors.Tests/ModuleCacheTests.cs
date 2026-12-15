using System.Reflection;
using System.Runtime.CompilerServices;
using Fors.Checking;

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
  // its types: they go into a fork of the module for that check, so the
  // module is kept as it was checked.
  [Fact]
  public void DerivingInTheMainFile_KeepsTheModule()
  {
    const string person = "use std.json\nstruct Person: json.Jsonable { name: string }\n";
    Assert.Equal(0, Step("use std.json\n1 >> print\n"));
    var all = Step("use std.json\n2 >> print\n");
    Assert.True(all > 0);

    Assert.Equal(all, Step(person + "Person(name: \"a\") >> json.encode >> print\n"));
    Assert.Equal(all, Step(person + "Person(name: \"b\") >> json.encode >> print\n"));
    Assert.Equal(all, Step("use std.json\nstruct Person: json.Jsonable { name: string, age: int = 0 }\n"
                           + "Person(name: \"b\", age: 3) >> json.encode >> print\n"));

    // and stops: nothing of the old copies is left
    Assert.Equal(all,
      Step("use std.json\nstruct Person { name: string }\nPerson(name: \"b\") >> json.encode >> print\n"));
    Assert.Equal(all, Step("use std.json\n3 >> print\n"));
  }

  // A fork of a checker (see TypeChecker.Fork) shares no table with it, at
  // any depth, apart from what the checker only reads.
  [Fact]
  public void AFork_SharesNoTableWithItsChecker()
  {
    Module("people.fors", "use std.json\npub struct Person: json.Jsonable { name: string }\n");
    Step("use people\nuse std.json\npeople.Person(name: \"a\") >> json.encode >> print\n");
    var checker = _cache.Entries["std.json"].Checker;
    var fork = checker.Fork(new DiagnosticBag());
    string[] shared =
      ["_imports", "_natives", "_program", "_prelude", "_preludeEnums", "_typeParameters", "_topLevel", "_forks"];
    var fields = typeof(TypeChecker).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    Assert.True(fields.Length > 100);
    foreach (var field in fields.Where(f => !shared.Contains(f.Name)))
    {
      var original = field.GetValue(checker);
      if (original is null || !IsTable(original))
      {
        continue;
      }

      var copied = field.GetValue(fork)!;
      Assert.False(ReferenceEquals(original, copied), $"{field.Name} is shared");
      var inside = new HashSet<object>(Tables(original), ReferenceEqualityComparer.Instance);
      var leaked = Tables(copied).FirstOrDefault(inside.Contains);
      Assert.True(leaked is null, $"{field.Name} shares a {leaked?.GetType().Name} inside it");
    }
  }

  // what changes when written into: collections (and the checker's tables)
  private static bool IsTable(object value) =>
    value is not Array and not string
    && (value is System.Collections.ICollection
        || value.GetType().GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>)));

  // the tables held inside a table: its items', its values' and their
  // parts'
  private static IEnumerable<object> Tables(object table)
  {
    foreach (var item in (System.Collections.IEnumerable)table)
    {
      foreach (var part in Parts(item))
      {
        if (part is not null && IsTable(part))
        {
          yield return part;
        }
      }
    }

    static IEnumerable<object?> Parts(object? item)
    {
      if (item is null)
      {
        yield break;
      }

      var type = item.GetType();
      if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
      {
        yield return type.GetProperty("Key")!.GetValue(item);
        foreach (var part in Parts(type.GetProperty("Value")!.GetValue(item)))
        {
          yield return part;
        }
      }
      else if (item is ITuple tuple)
      {
        for (var i = 0; i < tuple.Length; i++)
        {
          yield return tuple[i];
        }
      }
      else
      {
        yield return item;
      }
    }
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

  // An impl for a built-in type, on a module's trait: taken off once the
  // check is done, so the module is kept and the impl gone when the main
  // file drops it.
  [Fact]
  public void AnImplForABuiltInType_DoesntOutliveTheFileWritingIt()
  {
    Module("shows.fors", "pub trait Show { fn show(value: Self): string }\npub fn shown[T: Show](v: T): string { v >> show }\n");
    Step("use shows\nuse shows.{Show}\n1 >> shows.shown >> print\n");
    Assert.Equal(1, Step("use shows\nuse shows.{Show}\nimpl Show for int { fn show(value: int): string { \"int\" } }\n"
                         + "1 >> shows.shown >> print\n"));
    Assert.Equal(1, Step("use shows\nuse shows.{Show}\n1 >> shows.shown >> print\n"));
    Assert.Equal(1, Step("use shows\nuse shows.{Show}\nimpl Show for int { fn show(value: int): string { \"i\" } }\n"
                         + "1 >> shows.shown >> print\n"));
  }

  // A module function reading its types while compiling, called with the
  // main file's types as they change.
  [Fact]
  public void CopiesForTheMainFilesTypes_FollowItsEdits()
  {
    Module("reflect.fors",
      "use std.reflect\npub fn names[T](value: T): [string] { std.reflect.fields(T) >> for f { std.reflect.name(f) } }\n");
    Step("use reflect\nstruct P { a: int }\nP(a: 1) >> reflect.names >> print\n");
    Assert.True(Step("use reflect\nstruct P { a: int, b: int }\nP(a: 1, b: 2) >> reflect.names >> print\n") > 0);
    Assert.True(Step("use reflect\n1 >> print\n") > 0);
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

  // A native build with the cache (`fors run --watch` keeps one) emits
  // exactly what one from scratch does: the modules it keeps hold the types
  // the backend compiles with, and what the main file asks a module for
  // goes into a fork of it, which is what gets compiled. Gives how many
  // modules it used again.
  private int NativeStep(string main)
  {
    File.WriteAllText(Main, main);
    var cached = Pipeline.EmitLlvm(main, Main, debugInfo: true, cache: _cache);
    var fresh = Pipeline.EmitLlvm(main, Main, debugInfo: true);
    Assert.Empty(fresh.Diagnostics);
    Assert.Empty(cached.Diagnostics);
    Assert.Equal(Shown(fresh.Warnings), Shown(cached.Warnings));
    Assert.Equal(fresh.Text, cached.Text);
    return _cache.LastReused;
  }

  // A module written as it is on disk, which a native build reads.
  private void Saved(string name, string text) => File.WriteAllText(Path.Combine(_folder, name), text);

  [Fact]
  public void ANativeBuild_UsingTheCache_EmitsWhatOneFromScratchDoes()
  {
    Saved("shapes.fors", "pub struct Point { x: int, y: int }\npub fn sum(p: Point): int { p.x + p.y }\n");
    Saved("reflect.fors",
      "use std.reflect\npub fn names[T](value: T): [string] { std.reflect.fields(T) >> for f { std.reflect.name(f) } }\n");
    Saved("people.fors", "use std.json\npub struct Person: json.Jsonable { name: string }\n");
    const string uses = "use shapes\nuse reflect\nuse people\nuse std.json\n";
    const string body = "shapes.Point(x: 1, y: 2) >> shapes.sum >> print\npeople.Person(name: \"a\") >> json.encode >> print\n";
    Assert.Equal(0, NativeStep(uses + body));
    var all = NativeStep(uses + body + "\n");
    Assert.True(all > 3);

    // the main file's own types, which modules make copies for
    const string own = "struct Q: json.Jsonable { a: int, b: [string] }\n";
    Assert.Equal(all, NativeStep(uses + own + body + "Q(a: 1, b: []) >> reflect.names >> print\nQ(a: 2, b: [\"x\"]) >> json.encode >> print\n"));
    Assert.Equal(all, NativeStep(uses + own.Replace("a: int", "a: int, c: bool = true") + body
                                 + "Q(a: 1, b: []) >> reflect.names >> print\n"));
    Assert.Equal(all, NativeStep(uses + body));

    // a module changed, and what uses it checked again
    Saved("shapes.fors", "pub struct Point { x: int, y: int, z: int = 3 }\npub fn sum(p: Point): int { p.x + p.y + p.z }\n");
    Assert.True(NativeStep(uses + body) < all);
    Saved("people.fors", "use std.json\npub struct Person: json.Jsonable { name: string, age: int = 4 }\n");
    NativeStep(uses + body);
    Assert.Equal(all, NativeStep(uses + body + "\n"));
  }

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

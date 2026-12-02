using Fors.Syntax;

namespace Fors.Tests;

// `pub use`: a module passes on names it brings in, so the files that use
// it get them as its own: functions, values, structs, enums and the
// standard library's functions, under their own names or their renames.
public sealed class PubUseTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-pub-use-{Guid.NewGuid():N}");

  public PubUseTests()
  {
    Directory.CreateDirectory(_folder);
    Write("shared/text.fors", """
      pub fn shout(t: string): string { t ++ "!" }
      pub struct Note { text: string }
      pub enum Mood { Happy, Sad }
      3 -> pub limit
      fn secret(): int { 1 }
      """);
    Write("utils.fors", """
      # Everything in one place.
      pub use shared.text.{shout, Note, Mood, limit}
      pub use shared.text.shout -> yell
      pub use std.strings.trim
      pub fn twice(n: int): int { n * 2 }
      """);
  }

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private void Write(string name, string source)
  {
    var path = Path.Combine(_folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, source);
  }

  private (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, path: path);
    return (output.ToString(), errors);
  }

  private string Runs(string source)
  {
    var (output, errors) = Run(source);
    Assert.Empty(errors);
    return output;
  }

  [Theory]
  [InlineData("pub use common.report", "(pub use common.report)")]
  [InlineData("pub use common.{a, b -> c}", "(pub use common (a (b -> c)))")]
  [InlineData("pub use common.report -> r", "(pub use common.report -> r)")]
  public void PubUse_Parses(string source, string printed)
  {
    Assert.Equal(printed, Printer.Print(Pipeline.Parse(source).Program));
  }

  [Fact]
  public void PubUse_InABlock_IsAnError()
  {
    Assert.Contains("'pub' only goes on a module's top-level names",
      Pipeline.Parse("fn f() {\n  pub use common.report\n}").Diagnostics.Select(d => d.Message));
  }

  [Fact]
  public void ReExportedFunctions_AreTheModulesOwn()
  {
    Assert.Equal("hi!\nhey!\nx\n6\n",
      Runs("use utils\nuse utils.yell\n\"hi\" >> utils.shout >> print\n\"hey\" >> yell >> print\n\" x \" >> utils.trim >> print\n3 >> utils.twice >> print"));
  }

  [Fact]
  public void ReExportedValuesStructsAndEnums_AreTheModulesOwn()
  {
    const string source = """
      use utils
      use utils.Note
      utils.limit >> print
      Note(text: "n") >> print
      utils.Note(text: "m").text >> print
      utils.Sad >> match { utils.Happy { "happy" } utils.Sad { "sad" } } >> print
      """;

    Assert.Equal("3\nNote(text: \"n\")\nm\nsad\n", Runs(source));
  }

  [Fact]
  public void AReExport_CanBeReExportedAgain()
  {
    Write("all.fors", "pub use utils.{shout -> loud, twice}");

    Assert.Equal("a!\n4\n", Runs("use all\n\"a\" >> all.loud >> print\n2 >> all.twice >> print"));
  }

  // A folder of the program's own is a namespace too: a list after it uses
  // each module in it.
  [Fact]
  public void AListAfterAFolder_UsesEachModule()
  {
    Assert.Equal("hi!\n", Runs("use shared.{text -> t}\n\"hi\" >> t.shout >> print"));
  }

  [Fact]
  public void ANameNotPassedOn_StaysPrivate()
  {
    var (_, errors) = Run("use utils\nutils.secret() >> print");

    Assert.Equal("'utils' has no member 'secret'", Assert.Single(errors).Message);
  }

  [Fact]
  public void PubUseOfAWholeModule_PassesItOnAsASubmodule()
  {
    Write("whole.fors", "pub use shared.text");

    var (output, errors) = Run("use whole\nuse whole.text.shout\nwhole.text.shout(\"a\") >> print\nshout(\"b\") >> print");

    Assert.Empty(errors);
    Assert.Equal("a!\nb!\n", output);
  }

  [Fact]
  public void APubUse_IsNeverUnused()
  {
    var path = Path.Combine(_folder, "utils.fors");

    Assert.DoesNotContain(Pipeline.Compile(File.ReadAllText(path), path: path).Warnings, w => w.File is null);
  }

  [Fact]
  public void HoverAndGoToDefinition_FollowAReExport_ToItsDeclaration()
  {
    var path = Path.Combine(_folder, "main.fors");
    const string source = "use utils\n\"a\" >> utils.shout >> print";

    var symbol = Pipeline.Analyze(source, path).Symbols.Single(s => s.Name == "shout");

    Assert.Equal(Path.Combine(_folder, "shared", "text.fors"), symbol.Definition.Start.File);
    Assert.Equal("pub fn shout(t: string): string", symbol.Detail);
  }

  [Fact]
  public void CompletionAfterTheModule_OffersItsReExports()
  {
    var path = Path.Combine(_folder, "main.fors");

    var members = Pipeline.Analyze("use utils\nutils.", path).ModuleMembers.Select(m => m.Name).Order(StringComparer.Ordinal);

    Assert.Equal(["Happy", "Mood", "Note", "Sad", "limit", "shout", "trim", "twice", "yell"], members);
  }

  // A trait passes on with its functions, renamed or not; files that use the
  // module call them, require the trait and implement it.
  [Theory]
  [InlineData("pub use shared.shapes.{Show, Point}", "Show")]
  [InlineData("pub use shared.shapes.Show -> Display\npub use shared.shapes.Point", "Display")]
  public void ATrait_PassesOnWithItsFunctions(string reexport, string trait)
  {
    Write("shared/shapes.fors", """
      pub trait Show {
        fn show(value: Self): string
        fn shout(value: Self): string { (value >> show) ++ "!" }
      }
      pub struct Point { x: int }
      impl Show for Point {
        fn show(p: Point): string { "P{p.x}" }
      }
      """);
    Write("geometry.fors", reexport);
    var main = $$"""
      use geometry
      use geometry.{{trait}}
      struct Pet { name: string }
      impl {{trait}} for Pet {
        fn show(p: Pet): string { p.name }
      }
      fn all[T: {{trait}}](xs: [T]): [string] { xs >> std.lists.map(fn(x) { x >> shout }) }
      geometry.Point(x: 1) >> show >> print
      Pet(name: "Rex") >> geometry.shout >> print
      [Pet(name: "Ada")] >> all >> print
      """;

    Assert.Equal("P1\nRex!\n[\"Ada!\"]\n", Runs(main));
  }
}

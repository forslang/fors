namespace Fors.Tests;

// Two types that read the same, a Point from one module and one from
// another or this file, are written with where they come from in a
// message, so it never says `expected Point, found Point`.
public sealed class SameNamedTypeTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-names-{Guid.NewGuid():N}");

  public SameNamedTypeTests()
  {
    Directory.CreateDirectory(_folder);
    File.WriteAllText(Path.Combine(_folder, "common.fors"),
      "pub struct Point { x: int }\npub enum Shade { Dark, Light }\npub fn origin(): Point { Point(x: 0) }");
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), "pub struct Point { x: int }\npub enum Shade { Dark }");
  }

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string[] Errors(string source)
  {
    var path = Path.Combine(_folder, "main.fors");
    return [.. Pipeline.Compile("use common\nuse shapes\n" + source, path: path).Diagnostics.Select(d => d.Message)];
  }

  [Theory]
  [InlineData("fn f(p: common.Point): int { p.x }\nshapes.Point(x: 1) >> f >> print", "expected common.Point, found shapes.Point")]
  [InlineData("struct Point { x: int }\nfn f(p: common.Point): int { p.x }\nPoint(x: 1) >> f >> print", "expected common.Point, found Point")]
  [InlineData("[shapes.Point(x: 1)] -> mut ps\n[common.origin()] => ps\nps >> print", "expected [shapes.Point], found [common.Point]")]
  [InlineData("fn f(s: common.Shade) { }\nshapes.Dark >> f", "expected common.Shade, found shapes.Shade")]
  [InlineData("struct Point { x: int }\nif true { common.origin() } else { Point(x: 2) } >> print",
    "'if' and 'else' have different types: common.Point and Point")]
  public void SameNamedTypes_AreToldApart(string source, string message)
  {
    Assert.Contains(message, Errors(source));
  }

  [Fact]
  public void TypesThatReadDifferently_StayPlain()
  {
    Assert.Contains("expected Point, found int", Errors("fn f(p: common.Point) { }\n1 >> f"));
    Assert.Contains("expected int, found string", Errors("fn f(n: int) { }\n\"a\" >> f"));
  }
}

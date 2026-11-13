namespace Fors.Tests;

// A trait's function may have a body, which an impl leaving the function
// out gets: it is checked once as `fn shout[Self: Show](value: Self)`, so
// its calls to the trait's functions go to the impl it runs for, overrides
// included.
public sealed class TraitDefaultTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-defaults-{Guid.NewGuid():N}");

  private const string Show = """
    trait Show {
      fn show(value: Self): string
      fn shout(value: Self): string { (value >> show) ++ "!" }
      fn twice(value: Self): [string] { [value >> shout, value >> show] }
    }
    struct Point { x: int }
    impl Show for Point {
      fn show(p: Point): string { "P{p.x}" }
    }
    impl Show for int {
      fn show(n: int): string { "#{n}" }
      fn shout(n: int): string { "loud {n}" }
    }

    """;

  public TraitDefaultTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source,
    string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output, path: path);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source, string? path = null)
  {
    var (output, diagnostics) = RunWithDiagnostics(source, path);
    Assert.Empty(diagnostics);
    return output;
  }

  [Theory]
  [InlineData("Point(x: 1) >> shout >> print", "P1!")]
  [InlineData("Point(x: 2) >> twice >> print", "[\"P2!\", \"P2\"]")]
  // int writes its own shout, which the default twice then calls
  [InlineData("5 >> shout >> print", "loud 5")]
  [InlineData("5 >> twice >> print", "[\"loud 5\", \"#5\"]")]
  [InlineData("[Point(x: 3)] >> std.lists.map(shout) >> print", "[\"P3!\"]")]
  public void AnImplLeavingAFunctionOut_GetsTheDefault(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(Show + code));
  }

  [Fact]
  public void AGenericFunction_CallsTheDefaultThroughItsDictionary()
  {
    const string code = """
      fn all[T: Show](xs: [T]): [string] { xs >> std.lists.map(fn(x) { x >> shout }) }
      [Point(x: 1)] >> all >> print
      [7] >> all >> print
      """;

    Assert.Equal("[\"P1!\"]\n[\"loud 7\"]\n", Run(Show + code));
  }

  [Fact]
  public void ADefaultBody_IsChecked()
  {
    var (_, diagnostics) = RunWithDiagnostics("trait Show {\n  fn show(value: Self): string\n  fn bad(value: Self): int { value >> show }\n}");

    Assert.Equal("expected int, found string", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void ADefaultBody_CanNameSelf()
  {
    const string code = """
      trait Pair {
        fn first(value: Self): int
        fn both(value: Self): (int, int) {
          value -> copy: Self
          (copy >> first, copy >> first)
        }
      }
      impl Pair for int { fn first(n: int): int { n } }
      4 >> both >> print
      """;

    Assert.Equal("(4, 4)\n", Run(code));
  }

  [Fact]
  public void AFunctionWithoutADefault_IsStillMissing()
  {
    var (_, diagnostics) = RunWithDiagnostics(Show + "struct Q {}\nimpl Show for Q {}");

    Assert.Equal("impl Show for Q is missing 'show'", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Defaults_WorkAcrossModules()
  {
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), """
      pub trait Show {
        fn show(value: Self): string
        fn shout(value: Self): string { (value >> show) ++ "!" }
      }
      pub struct Point { x: int }
      impl Show for Point {
        fn show(p: Point): string { "P{p.x}" }
      }
      pub fn loud[T: Show](x: T): string { x >> shout }
      """);
    const string main = """
      use shapes
      use shapes.Show
      struct Pet { name: string }
      impl Show for Pet {
        fn show(p: Pet): string { p.name }
      }
      Pet(name: "Rex") >> shout >> print
      shapes.Point(x: 1) >> shout >> print
      Pet(name: "Ada") >> shapes.loud >> print
      """;
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, main);

    Assert.Equal("Rex!\nP1!\nAda!\n", Run(main, path));
  }

  [Fact]
  public void Defaults_SurviveABuiltFile()
  {
    var built = Pipeline.Build(Show + "Point(x: 9) >> twice >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("[\"P9!\", \"P9\"]\n", output.ToString());
  }

  [Fact]
  public void HoverAtACallToADefault_ShowsItForTheType()
  {
    var source = Show + "Point(x: 1) >> shout -> loud";
    var at = source.LastIndexOf("shout", StringComparison.Ordinal);
    var symbol = Pipeline.Analyze(source).Symbols.Last(s => s.Span.Start.Index <= at && at < s.Span.End.Index);

    Assert.Equal("fn shout(value: Point): string", symbol.Detail);
  }
}

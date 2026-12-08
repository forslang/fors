namespace Fors.Tests;

// Traits across files: a module's pub trait and its functions are used
// like its other pub names, impls in any file register on the trait, and a
// generic function with traits keeps them when called from another file.
// An impl lives in the file of its trait or of its type (the orphan rule).
public sealed class TraitModuleTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-traits-{Guid.NewGuid():N}");

  private const string Shapes = """
    pub trait Show {
      fn show(value: Self): string
    }
    pub struct Point { x: int, y: int }
    impl Show for Point {
      fn show(p: Point): string { "({p.x}, {p.y})" }
    }
    pub fn all[T: Show](items: [T]): string {
      items >> std.lists.map(fn(x) { x >> show }) >> std.strings.join(" ")
    }
    """;

  public TraitModuleTests()
  {
    Directory.CreateDirectory(_folder);
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), Shapes);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private (string Output, IReadOnlyList<Diagnostic> Errors) Run(string main)
  {
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, main);
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(main, output, path: path);
    return (output.ToString(), errors);
  }

  private string Runs(string main)
  {
    var (output, errors) = Run(main);
    Assert.Empty(errors);
    return output;
  }

  [Theory]
  [InlineData("use shapes\nshapes.Point(x: 1, y: 2) >> shapes.show >> print")]
  [InlineData("use shapes.{Show, Point}\nPoint(x: 1, y: 2) >> show >> print")]
  [InlineData("use shapes.Show\nuse shapes.Point\nPoint(x: 1, y: 2) >> show >> print")]
  [InlineData("use shapes.{show, Point}\nPoint(x: 1, y: 2) >> show >> print")]
  [InlineData("use shapes.{show -> describe, Point}\nPoint(x: 1, y: 2) >> describe >> print")]
  public void AModulesTrait_IsUsedLikeItsOtherNames(string main)
  {
    Assert.Equal("(1, 2)\n", Runs(main));
  }

  [Fact]
  public void AnImplInTheProgram_ForAModulesTrait()
  {
    const string main = """
      use shapes
      use shapes.Show
      struct Pet { name: string }
      impl Show for Pet {
        fn show(p: Pet): string { "pet {p.name}" }
      }
      Pet(name: "Rex") >> show >> print
      [Pet(name: "A"), Pet(name: "B")] >> shapes.all >> print
      fn loud[T: shapes.Show](x: T): string { (x >> show) ++ "!" }
      Pet(name: "C") >> loud >> print
      shapes.Point(x: 0, y: 1) >> loud >> print
      """;

    Assert.Equal("pet Rex\npet A pet B\npet C!\n(0, 1)!\n", Runs(main));
  }

  [Fact]
  public void AnImplInTheProgram_ForItsOwnTraitAndAModulesType()
  {
    const string main = """
      use shapes.Point
      trait Area { fn area(value: Self): int }
      impl Area for Point {
        fn area(p: Point): int { p.x * p.y }
      }
      Point(x: 2, y: 3) >> area >> print
      """;

    Assert.Equal("6\n", Runs(main));
  }

  // Neither Show nor Point is declared in main.fors.
  [Fact]
  public void AnImplElsewhere_BreaksTheOrphanRule()
  {
    const string main = """
      use shapes.{Show, Point}
      impl Show for int {
        fn show(n: int): string { "x" }
      }
      """;

    var error = Assert.Single(Run(main).Errors);

    Assert.Equal("impl Show for int must be next to Show or int", error.Message);
  }

  [Fact]
  public void APrivateTrait_IsntUsable()
  {
    File.WriteAllText(Path.Combine(_folder, "hidden.fors"), "trait Secret { fn secret(value: Self): int }\n");

    var errors = Run("use hidden\nfn f[T: hidden.Secret](x: T) {}").Errors;

    Assert.Contains(errors, e => e.Message == "unknown trait 'hidden.Secret'");
  }

  // A trait shared by modules: each implements it for its own types, and
  // the program uses it for all of them.
  [Fact]
  public void ATraitSharedByModules_WorksForEachOnesTypes()
  {
    File.WriteAllText(Path.Combine(_folder, "category.fors"), """
      use shapes.Show
      pub enum Category { Food, Travel }
      impl Show for Category {
        fn show(c: Category): string { c >> match { Food { "food" } Travel { "travel" } } }
      }
      """);
    const string main = """
      use shapes
      use category.Category
      [Food, Travel] >> shapes.all >> print
      [shapes.Point(x: 1, y: 2)] >> shapes.all >> print
      Travel >> shapes.show >> print
      """;

    Assert.Equal("food travel\n(1, 2)\ntravel\n", Runs(main));
  }

  // When the checker can't tell which `shapes.show` is meant, that is the
  // one error: the compiler doesn't add that the module has no such member.
  [Fact]
  public void AnUnresolvedTraitFunctionThroughItsModule_IsOneError()
  {
    var errors = Run("use shapes\nfn(x: unknown) { x >> shapes.show }(1) -> _s").Errors;

    Assert.Equal(["can't tell which 'show' this is: the type it is for isn't known"], errors.Select(e => e.Message));
  }

  // A module's pub trait is among its names for completion, and its trait's
  // functions are described by their signatures there.
  [Fact]
  public void AModulesTraitAndItsFunctions_AreItsNames()
  {
    var path = Path.Combine(_folder, "main.fors");
    const string main = "use shapes\nuse shapes.Show\n";
    File.WriteAllText(path, main);
    var analysis = Pipeline.Analyze(main, path);

    Assert.Contains(analysis.ModuleMembers, m => m is { Prefix: "shapes", Name: "Show", Kind: SymbolKind.Trait });
    Assert.Contains(analysis.ModuleMembers,
      m => m is { Prefix: "shapes", Name: "show", Detail: "fn show(value: Self): string" });
    Assert.Contains(analysis.Traits, t => t.Name == "Show");
    Assert.Contains(analysis.TraitFunctions, f => f.Name == "show");
  }

  // A trait named on a `use` line is the trait there: hover, go-to-definition
  // and its colour.
  [Fact]
  public void ATraitOnAUseLine_IsTheTrait()
  {
    var path = Path.Combine(_folder, "main.fors");
    const string main = "use shapes.Show\nuse shapes.{Show -> S, Point}\n";
    File.WriteAllText(path, main);
    var analysis = Pipeline.Analyze(main, path);
    string At(Span span) => main[span.Start.Index..span.End.Index];

    Assert.Equal(["Show", "Show", "S"],
      analysis.Highlights.Where(h => h.Kind == HighlightKind.Trait).Select(h => At(h.Span)));
    Assert.Contains(analysis.Symbols, s => s is { Name: "Show", Kind: SymbolKind.Trait });
  }

  // A module the file only takes names from has its names listed by its
  // path, for completion inside `use shapes.{`.
  [Fact]
  public void AModuleUsedThroughAList_ListsItsNames()
  {
    var path = Path.Combine(_folder, "main.fors");
    const string main = "use shapes.{Show, }\n";
    File.WriteAllText(path, main);
    var analysis = Pipeline.Analyze(main, path);

    Assert.Equal(["all", "Point", "show", "Show"],
      analysis.ModuleMembers.Where(m => m.Module == "shapes").Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase));
    Assert.All(analysis.ModuleMembers.Where(m => m.Module == "shapes"), m => Assert.Equal("", m.Prefix));
  }

  // A trait's function whose Self only its return type tells, used as a
  // value where a function is wanted: through the module, or brought in.
  private const string Makers = """
    pub struct Box[T] { item: T }
    pub trait Make { fn made(): Box[Self] }
    pub fn use_it[T](make: fn(): Box[T]): T { make().item }
    """;

  [Theory]
  [InlineData("use makers\nfn go(): A { makers.use_it(makers.made) }")]
  [InlineData("use makers\nuse makers.{made}\nfn go(): A { makers.use_it(made) }")]
  public void ATraitFunctionFromAModule_IsAValue(string start)
  {
    File.WriteAllText(Path.Combine(_folder, "makers.fors"), Makers);
    var (output, errors) = Run(start + """

      struct A { s: string }
      impl makers.Make for A { fn made(): makers.Box[A] { makers.Box(item: A(s: "a")) } }
      go() >> print
      """);
    Assert.Empty(errors);
    Assert.Equal("A(s: \"a\")\n", output);
    var path = Path.Combine(_folder, "main.fors");
    Assert.Empty(Pipeline.Compile(File.ReadAllText(path), path: path).Warnings);
  }

  // A type missing a trait a reflecting function needs is one error, at
  // the argument it comes from, not again from inside the function's copy;
  // its hint names types that have the trait.
  [Fact]
  public void AMissingTraitOfAReflectingFunction_IsOneErrorAtItsArgument()
  {
    const string source = """
      use std.sqlite
      struct Row { n: int }
      sqlite.open(":memory:")? -> db
      db >> sqlite.query_one("select ? as n", [1]) -> _r: Result[Row?, sqlite.SqlError]
      """;
    var error = Assert.Single(Pipeline.Compile(source).Diagnostics);

    Assert.Equal("[int] doesn't implement Bindable, which 'query_one' needs", error.Message);
    Assert.Equal("[1]", source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.StartsWith("only the module declaring Bindable or [int] can implement it, so use a type that has it: int, float,",
      error.Hint);
  }
}

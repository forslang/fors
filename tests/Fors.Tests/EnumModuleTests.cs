namespace Fors.Tests;

// Enums across files: a module's `pub enum` is used through the module's
// name (`shapes.Shape`, `shapes.Circle(2)`, also in patterns), or brought
// in by name (`use shapes.Shape`), which brings its cases in bare, as they
// are used in their own file. Each test writes its files to a fresh folder.
public sealed class EnumModuleTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-enum-modules-{Guid.NewGuid():N}");

  private const string Shapes = """
    pub enum Shape { Circle(int), Rect(int, int), Empty }
    enum Hidden { A }

    pub fn area(s: Shape): int {
      s >> match { Circle(r) { r * r * 3 } Rect(w, h) { w * h } Empty { 0 } }
    }
    """;

  public EnumModuleTests()
  {
    Directory.CreateDirectory(_folder);
    Write("shapes.fors", Shapes);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private void Write(string name, string source) => File.WriteAllText(Path.Combine(_folder, name), source);

  private (string Output, IReadOnlyList<Diagnostic> Errors) Run(string name)
  {
    var path = Path.Combine(_folder, name);
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(File.ReadAllText(path), output, path: path);
    return (output.ToString(), errors);
  }

  private string Runs(string name)
  {
    var (output, errors) = Run(name);
    Assert.Empty(errors);
    return output;
  }

  private IReadOnlyList<Diagnostic> Warnings(string name)
  {
    var path = Path.Combine(_folder, name);
    return Pipeline.Compile(File.ReadAllText(path), path: path).Warnings;
  }

  [Fact]
  public void AWholeModulesEnum_IsUsedThroughItsName()
  {
    Write("main.fors", """
      use shapes

      fn radius(s: shapes.Shape): int {
        s >> match { shapes.Circle(r) { r } _ { 0 } }
      }

      [shapes.Circle(2), shapes.Empty] -> xs
      xs >> for s { s >> shapes.area } >> print
      xs >> for s { s >> radius } >> print
      """);

    Assert.Equal("[12, 0]\n[2, 0]\n", Runs("main.fors"));
  }

  [Fact]
  public void AnEnumBroughtInByName_BringsItsCasesBare()
  {
    Write("main.fors", """
      use shapes.{Shape, area}

      fn width(s: Shape): int {
        s >> match { Circle(r) { r * 2 } Rect(w, _) { w } Empty { 0 } }
      }

      [Circle(2), Rect(1, 2)] -> xs
      xs >> for s { s >> width } >> print
      xs >> for s { s >> area } >> print
      """);

    Assert.Equal("[4, 1]\n[12, 2]\n", Runs("main.fors"));
  }

  [Fact]
  public void CasesFromAModule_AreTheSameValues()
  {
    Write("main.fors", "use shapes.Shape\nuse shapes -> s\n(Circle(1) == s.Circle(1)) >> print\n");

    Assert.Equal("true\n", Runs("main.fors"));
  }

  [Fact]
  public void AMatchOnAModulesEnum_MustCoverItsCases()
  {
    Write("main.fors", "use shapes.Shape\nCircle(1) >> match { Circle(r) { r } } -> r\nr >> print\n");

    var (_, errors) = Run("main.fors");

    Assert.Equal("this match doesn't cover Rect(_, _) and Empty", Assert.Single(errors).Message);
  }

  [Fact]
  public void APrivateEnum_CantBeUsed()
  {
    Write("main.fors", "use shapes.Hidden\n5 >> print\n");

    var (_, errors) = Run("main.fors");

    Assert.Equal("'Hidden' is private in shapes", Assert.Single(errors).Message);
  }

  [Fact]
  public void AnUnusedEnumUse_IsWarnedAbout_ButACaseOrATypeCounts()
  {
    Write("unused.fors", "use shapes.Shape\n5 >> print\n");
    Write("by_case.fors", "use shapes.Shape\nEmpty >> print\n");
    Write("by_type.fors", "use shapes.Shape\nfn f(s: Shape) { s >> print }\nf(Empty)\n");
    Write("by_path.fors", "use shapes\nshapes.Empty >> print\n");

    Assert.Equal("'Shape' is never used", Assert.Single(Warnings("unused.fors")).Message);
    Assert.Empty(Warnings("by_case.fors"));
    Assert.Empty(Warnings("by_type.fors"));
    Assert.Empty(Warnings("by_path.fors"));
  }

  [Fact]
  public void AnEnumName_IsNoValue()
  {
    Write("main.fors", "enum Color { Red }\nColor >> print\n");

    var (_, errors) = Run("main.fors");

    Assert.Equal("'Color' is an enum, not a value (use one of its cases)", Assert.Single(errors).MessageWithHint);
  }

  [Fact]
  public void ABuiltFile_CarriesAModulesEnum()
  {
    Write("main.fors", "use shapes.{Shape, area}\n[Circle(1), Rect(2, 2)] >> for s { s >> area } >> print\n");
    var path = Path.Combine(_folder, "main.fors");
    var built = Pipeline.Build(File.ReadAllText(path), path);
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal("[3, 4]\n", output.ToString());
  }

  // The prelude's Result is one type in every file, so a Result from a
  // module fits one the program declares (each file's checker used to make
  // its own copy, giving "expected Result[int, string], found Result[int,
  // string]").
  [Fact]
  public void APreludeResultFromAModule_IsTheSameTypeAsTheProgramsOwn()
  {
    Write("lexer.fors", """
      pub fn count(text: string): Result[int, string] {
        if text == "" { return Err("empty") }
        Ok(text >> length)
      }
      """);
    Write("main.fors", """
      use lexer.count

      fn doubled(text: string): Result[int, string] {
        text >> count ?>> then n { n * 2 }
      }

      fn passed_on(text: string): Result[int, string] { text >> count }

      ["abc", ""] >> for t {
        t >> doubled >> match { Ok(n) { n >> string } Err(message) { message } }
      } >> print
      "ab" >> passed_on >> match { Ok(n) { n } Err(_) { 0 } } >> print
      """);

    Assert.Equal("[\"6\", \"empty\"]\n2\n", Runs("main.fors"));
  }
}

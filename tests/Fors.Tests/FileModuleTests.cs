namespace Fors.Tests;

// The program's own modules: `use common` loads common.fors from the
// module root (the project's folder, or the program's own), and only its
// pub names can be used. Each test writes its files to a fresh folder.
public sealed class FileModuleTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-modules-{Guid.NewGuid():N}");

  public FileModuleTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private string Write(string name, string source)
  {
    var path = Path.Combine(_folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, source);
    return path;
  }

  // Runs the file named, giving its output and its errors.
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

  private Diagnostic Fails(string name)
  {
    var (_, errors) = Run(name);
    return Assert.Single(errors);
  }

  private IReadOnlyList<Diagnostic> Warnings(string name)
  {
    var path = Path.Combine(_folder, name);
    return Pipeline.Compile(File.ReadAllText(path), path: path).Warnings;
  }

  private string FileIn(string name) => Path.Combine(_folder, name);

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  [Fact]
  public void AWholeModule_IsUsedThroughItsName()
  {
    Write("common.fors", "pub fn double(n: int): int { n * 2 }\n");
    Write("main.fors", "use common\n5 >> common.double >> print\n");

    Assert.Equal("10\n", Runs("main.fors"));
  }

  [Fact]
  public void Members_CanBeBroughtInByName_AndRenamed()
  {
    Write("common.fors", "pub fn double(n: int): int { n * 2 }\npub fn triple(n: int): int { n * 3 }\n");
    Write("main.fors", """
      use common.double
      use common.{triple -> thrice}
      use common -> c
      1 >> double >> thrice >> c.double >> print
      """);

    Assert.Equal("12\n", Runs("main.fors"));
  }

  [Fact]
  public void PubValues_AreBoundOnce_BeforeTheProgramRuns()
  {
    Write("common.fors", """
      fn square(n: int): int { n * n }
      7 -> pub limit
      limit >> square -> pub area
      """);
    Write("main.fors", "use common.{limit, area}\nlimit + area >> print\n");

    Assert.Equal("56\n", Runs("main.fors"));
  }

  [Fact]
  public void AModule_CanUseAnotherModule_InAFolder()
  {
    Write("shared/text.fors", "pub fn shout(s: string): string { s ++ \"!\" }\n");
    Write("common.fors", "use shared.text\npub fn greet(name: string): string { \"hi \" ++ name >> text.shout }\n");
    Write("main.fors", "use common\n\"you\" >> common.greet >> print\n");

    Assert.Equal("hi you!\n", Runs("main.fors"));
  }

  [Fact]
  public void AModuleUsedTwice_IsLoadedOnce()
  {
    Write("base.fors", "pub fn one(): int { 1 }\n");
    Write("left.fors", "use base\npub fn two(): int { base.one() + 1 }\n");
    Write("right.fors", "use base\npub fn three(): int { base.one() + 2 }\n");
    Write("main.fors", "use left\nuse right\nleft.two() + right.three() >> print\n");

    Assert.Equal("5\n", Runs("main.fors"));
  }

  [Fact]
  public void PubStructs_AreUsedByPath_OrByName()
  {
    Write("geometry.fors", "pub struct Point { x: int, y: int = 0 }\n");
    Write("main.fors", """
      use geometry
      use geometry.Point
      Point(x: 1) >> print
      geometry.Point(x: 2, y: 3).y >> print
      fn flip(p: geometry.Point): Point { Point(x: p.y, y: p.x) }
      Point(x: 4) >> flip >> print
      """);

    Assert.Equal("Point(x: 1, y: 0)\n3\nPoint(x: 0, y: 4)\n", Runs("main.fors"));
  }

  [Fact]
  public void TwoModules_EachWithAPoint_HaveDifferentTypes()
  {
    Write("a.fors", "pub struct Point { x: int }\n");
    Write("b.fors", "pub struct Point { x: int }\n");
    Write("main.fors", "use a\nuse b\nfn f(p: a.Point): int { p.x }\nb.Point(x: 1) >> f >> print\n");

    var error = Fails("main.fors");

    Assert.Equal("expected a.Point, found b.Point", error.Message);
    Assert.Null(error.File);
  }

  [Fact]
  public void APrivateFunction_CantBeUsed()
  {
    var common = Write("common.fors", "fn helper(): int { 1 }\npub fn one(): int { helper() }\n");
    var main = Write("main.fors", "use common.helper\nhelper() >> print\n");

    var (_, errors) = Run("main.fors");

    var error = errors[0];
    Assert.Equal("'helper' is private in common", error.Message);
    Assert.Equal("mark it 'pub' in common", error.Hint);
    Assert.Equal("helper", Text(File.ReadAllText(main), error.Span));
    var declared = Assert.Single(error.RelatedLabels);
    Assert.Equal(common, declared.Span.Start.File);
    Assert.Equal("helper", Text(File.ReadAllText(common), declared.Span));
  }

  [Fact]
  public void APrivateValue_CantBeReadThroughThePath()
  {
    Write("common.fors", "3 -> secret\npub fn show(): int { secret }\n");
    Write("main.fors", "use common\ncommon.secret >> print\n");

    Assert.Equal("'secret' is private in common", Fails("main.fors").Message);
  }

  [Fact]
  public void AStructUsedAsAValue_SaysHowToCreateOne()
  {
    Write("geometry.fors", "pub struct Point { x: int }\n");
    Write("main.fors", "use geometry\ngeometry.Point -> p\n");

    var error = Fails("main.fors");

    Assert.Equal("'geometry.Point' is a struct, not a value", error.Message);
  }

  [Fact]
  public void AMissingModule_SaysWhereItWasLookedFor()
  {
    Write("main.fors", "use commn\n");

    var error = Fails("main.fors");

    Assert.Equal("'commn' is not a module", error.Message);
    Assert.Equal($"there is no commn.fors in {_folder}", error.Hint);
  }

  [Fact]
  public void AModuleWithoutUse_IsNotDefined_WithAHint()
  {
    Write("common.fors", "pub fn one(): int { 1 }\npub fn two(): int { 2 }\n");
    Write("main.fors", "use common.one\none() + common.two() >> print\n");

    var error = Fails("main.fors");

    Assert.Equal("'common' is not defined", error.Message);
    Assert.Equal("add 'use common' to use the module", error.Hint);
  }

  [Fact]
  public void ACycle_IsAnError_WhereItCloses()
  {
    var a = Write("a.fors", "use b\npub fn f(): int { 1 }\n");
    Write("b.fors", "use a\npub fn g(): int { 2 }\n");
    Write("main.fors", "use a\n");

    var error = Fails("main.fors");

    Assert.Equal("import cycle: a → b → a", error.Message);
    Assert.Equal(FileIn("b.fors"), error.File);
    Assert.NotEqual(a, error.File);
  }

  [Fact]
  public void AModuleUsingTheProgram_IsACycle()
  {
    Write("common.fors", "use main\npub fn f(): int { 1 }\n");
    Write("main.fors", "use common\n");

    Assert.Equal("import cycle: main → common → main", Fails("main.fors").Message);
  }

  [Theory]
  [InlineData("\"hi\" >> print\n", "a module only declares: functions, structs, uses and values bound with '->'")]
  [InlineData("while false { }\n", "a module only declares: functions, structs, uses and values bound with '->'")]
  [InlineData("5 -> mut n\n", "a module's values can't be mut")]
  public void AModule_OnlyDeclares(string line, string message)
  {
    var common = Write("common.fors", "pub fn f(): int { 1 }\n" + line);
    Write("main.fors", "use common\n");

    var error = Fails("main.fors");

    Assert.Equal(message, error.Message);
    Assert.Equal(common, error.File);
    Assert.Equal(2, error.Span.Start.Line);
  }

  [Fact]
  public void AnErrorInAModule_IsReportedInItsFile()
  {
    var common = Write("common.fors", "pub fn f(): int { 1 + \"a\" }\n");
    Write("main.fors", "use common\ncommon.f() >> print\n");

    var error = Fails("main.fors");

    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal(common, error.File);
    Assert.Equal("\"a\"", Text(File.ReadAllText(common), error.Span));
  }

  [Fact]
  public void AParseErrorInAModule_IsReportedInItsFile()
  {
    var common = Write("common.fors", "pub fn f(): int { 1 + }\n");
    Write("main.fors", "use common\n");

    Assert.Equal(common, Fails("main.fors").File);
  }

  [Fact]
  public void ARuntimeErrorInAModule_PointsAtTheModule()
  {
    var common = Write("common.fors", "pub fn f(): int { 1 / 0 }\n");
    Write("main.fors", "use common\ncommon.f() >> print\n");

    var error = Fails("main.fors");

    Assert.Equal("division by zero", error.Message);
    Assert.Equal(common, error.File);
  }

  [Fact]
  public void ABuiltFile_CarriesItsModules()
  {
    var common = Write("common.fors", "pub fn f(): int { 10 / 0 }\npub fn g(): int { 4 }\n");
    var main = Write("main.fors", "use common\ncommon.g() >> print\ncommon.f() >> print\n");
    var build = Pipeline.Build(File.ReadAllText(main), main);
    File.Delete(common);

    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(build.Bytes, output);

    Assert.Equal("4\n", output.ToString());
    Assert.Equal(common, Assert.Single(result.Diagnostics).File);
  }

  [Fact]
  public void TheRoot_IsTheProjectsFolder()
  {
    Write("fors.project", "Project(name: \"p\")\n");
    Write("common.fors", "pub fn f(): int { 7 }\n");
    Write("days/day1.fors", "use common\ncommon.f() >> print\n");

    Assert.Equal("7\n", Runs("days/day1.fors"));
  }

  [Fact]
  public void WithoutAProject_TheRootIsTheProgramsFolder()
  {
    Write("days/common.fors", "pub fn f(): int { 8 }\n");
    Write("days/day1.fors", "use common\ncommon.f() >> print\n");

    Assert.Equal("8\n", Runs("days/day1.fors"));
  }

  [Fact]
  public void AModulesNames_StayInsideIt()
  {
    Write("common.fors", "fn helper(): int { 1 }\n2 -> base\npub fn f(): int { helper() + base }\n");
    Write("main.fors", "use common\nfn helper(): int { 10 }\n20 -> base\ncommon.f() + helper() + base >> print\n");

    Assert.Equal("33\n", Runs("main.fors"));
  }

  [Fact]
  public void AModulesName_CantBeBoundAgain()
  {
    Write("common.fors", "pub fn f(): int { 1 }\n");
    Write("main.fors", "use common\n1 -> common\n");

    Assert.Equal("'common' is already defined", Fails("main.fors").Message);
  }

  [Fact]
  public void GenericFunctions_KeepTheirTypes_AcrossModules()
  {
    Write("lists.fors", "pub fn first[T](items: [T]): T? { items >> get(0) }\n");
    Write("main.fors", "use lists\n[1, 2] >> lists.first ?? 0 >> then n { n + 1 } >> print\n[\"a\"] >> lists.first -> s\ns + 1 >> print\n");

    var error = Fails("main.fors");

    Assert.Equal("expected int, found string?", error.Message);
  }

  [Fact]
  public void PubNames_AreNeverUnused_ButPrivateOnesAre()
  {
    Write("common.fors", "fn unused(): int { 1 }\nfn helper(): int { 2 }\npub fn f(): int { helper() }\n3 -> pub limit\n");
    Write("main.fors", "use common\ncommon.f() >> print\n");

    var warning = Assert.Single(Warnings("main.fors"));

    Assert.Equal("'unused' is never used", warning.Message);
    Assert.Equal(FileIn("common.fors"), warning.File);
  }

  [Fact]
  public void AnUnusedUse_IsWarnedAbout_ButAStructInATypeCounts()
  {
    Write("geometry.fors", "pub struct Point { x: int }\npub fn origin(): int { 0 }\n");
    Write("main.fors", "use geometry\nuse geometry.origin\nfn f(p: geometry.Point): int { p.x }\nf -> _g\n");

    var warning = Assert.Single(Warnings("main.fors"));

    Assert.Equal("'origin' is never used", warning.Message);
  }

  [Fact]
  public void AnEditorsText_IsReadInsteadOfTheDisk()
  {
    // On disk there is no g yet; the editor's unsaved text has one.
    var common = Write("common.fors", "pub fn f(): int { 1 }\n");
    var main = Write("main.fors", "use common\ncommon.g() >> print\n");

    var fromDisk = Pipeline.Compile(File.ReadAllText(main), path: main);
    var fromEditor = Pipeline.Compile(File.ReadAllText(main), path: main,
      readFile: file => file == common ? "pub fn g(): int { 2 }\n" : null);

    Assert.Equal("'common' has no member 'g'", Assert.Single(fromDisk.Diagnostics).Message);
    Assert.Empty(fromEditor.Diagnostics);
  }

  [Fact]
  public void WithoutAPath_AModuleIsNotFound()
  {
    var output = new StringWriter();

    var error = Assert.Single(Pipeline.Run("use common\n", output));

    Assert.Equal("'common' is not a module", error.Message);
    Assert.Null(error.Hint);
  }
}

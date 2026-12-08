namespace Fors.Tests;

// Diagnostic.Fixes: edits attached where a problem is found, which the
// editor offers as quick fixes. Each one is applied to the source here and
// must give a program without that problem.
public class QuickFixTests
{
  private static IReadOnlyList<Diagnostic> Problems(string source)
  {
    var result = Pipeline.Compile(source);
    return [.. result.Diagnostics, .. result.Warnings];
  }

  private static Diagnostic ProblemWith(string source, string message) =>
    Assert.Single(Problems(source), d => d.Message == message);

  private static string Apply(string source, DiagnosticFix fix)
  {
    var text = source;
    foreach (var change in fix.Changes.OrderByDescending(c => c.Span.Start.Index))
    {
      text = text[..change.Span.Start.Index] + change.NewText + text[change.Span.End.Index..];
    }

    return text;
  }

  private static string Fixed(string source, string message, string title)
  {
    var fix = Assert.Single(ProblemWith(source, message).FixList, f => f.Title == title);
    var text = Apply(source, fix);
    Assert.DoesNotContain(Problems(text), d => d.Message == message);
    return text;
  }

  // A use listing several modules of a namespace is one line: a new use goes
  // before it, never inside its braces.
  [Fact]
  public void AModulesUse_GoesBeforeAUseListingSeveralModules()
  {
    const string source = "use std.time.{date_times, timestamps}\n\nconsole.read_line() -> _line\ntimestamps.now() >> timestamps.to_local >> date_times.format >> print";

    Assert.Equal("use std.io.console\nuse std.time.{date_times, timestamps}\n\nconsole.read_line() -> _line\ntimestamps.now() >> timestamps.to_local >> date_times.format >> print",
      Fixed(source, "'console' is not defined", "Add 'use std.io.console'"));
  }

  [Fact]
  public void ANameFromAModule_CanBeWrittenInFull()
  {
    Assert.Equal("\"a\" >> std.strings.lines -> ls\nls >> print",
      Fixed("\"a\" >> lines -> ls\nls >> print", "'lines' is not defined", "Write 'std.strings.lines'"));
  }

  [Fact]
  public void ANameFromAModule_CanBeBroughtInWithAUse_BeforeTheFirstLineOfCode()
  {
    Assert.Equal("# Lines.\n\nuse std.strings.lines\n\n\"a\" >> lines -> ls\nls >> print",
      Fixed("# Lines.\n\n\"a\" >> lines -> ls\nls >> print", "'lines' is not defined", "Add 'use std.strings.lines'"));
  }

  [Fact]
  public void ANameFromAModule_CanBeBroughtInWithAUse_BeforeTheOtherUses()
  {
    Assert.Equal("use std.strings.lines\nuse std.lists\n\"a\" >> lines >> lists.sort -> ls\nls >> print",
      Fixed("use std.lists\n\"a\" >> lines >> lists.sort -> ls\nls >> print", "'lines' is not defined",
        "Add 'use std.strings.lines'"));
  }

  [Fact]
  public void AStandardModuleWithoutItsUse_CanBeBroughtIn()
  {
    const string source = "\"Hello\" >> strings.chars >> print";
    var problem = ProblemWith(source, "'strings' is not defined");

    Assert.Equal("add 'use std.strings' to use the module", problem.Hint);
    Assert.Equal(["Add 'use std.strings'", "Write 'std.strings'"], problem.FixList.Select(f => f.Title));
    Assert.Equal("use std.strings\n\n\"Hello\" >> strings.chars >> print",
      Fixed(source, "'strings' is not defined", "Add 'use std.strings'"));
    Assert.Equal("\"Hello\" >> std.strings.chars >> print",
      Fixed(source, "'strings' is not defined", "Write 'std.strings'"));
  }

  [Fact]
  public void AStandardModuleUsedUnderAnotherName_IsWrittenWithIt()
  {
    const string source = "use std.strings -> s\n\"a\" >> strings.trim >> print";

    Assert.Equal("use std.strings -> s\n\"a\" >> s.trim >> print",
      Fixed(source, "'strings' is not defined", "Write 's'"));
  }

  [Fact]
  public void AModuleOfTheProgramsOwn_CanBeBroughtIn()
  {
    var folder = Directory.CreateTempSubdirectory("fors-fix-").FullName;
    try
    {
      File.WriteAllText(Path.Combine(folder, "common.fors"), "pub fn twice(n: int): int { n * 2 }");
      var main = Path.Combine(folder, "main.fors");
      const string source = "use common.twice\n5 >> common.twice >> print";

      var problem = Assert.Single(Pipeline.Compile(source, path: main).Diagnostics);

      Assert.Equal("'common' is not defined", problem.Message);
      Assert.Equal(["Add 'use common'"], problem.FixList.Select(f => f.Title));
      Assert.Empty(Pipeline.Compile(Apply(source, problem.FixList[0]), path: main).Diagnostics);
    }
    finally
    {
      Directory.Delete(folder, true);
    }
  }

  [Fact]
  public void ANameInAFunction_GetsTheFixesToo()
  {
    const string source = "fn f(t: string): [string] { t >> lines }\n\"a\" >> f >> print";

    Assert.Equal(["Write 'std.strings.lines'", "Add 'use std.strings.lines'"],
      ProblemWith(source, "'lines' is not defined").FixList.Select(f => f.Title));
  }

  [Fact]
  public void ANameInSeveralModules_GetsAFixForEach()
  {
    Assert.Equal(
      [
        "Write 'std.lists.max'", "Add 'use std.lists.max'", "Write 'std.math.max'", "Add 'use std.math.max'",
        "Write 'std.sets.max'", "Add 'use std.sets.max'",
      ],
      ProblemWith("[1] >> max >> print", "'max' is not defined").FixList.Select(f => f.Title));
  }

  [Fact]
  public void ANameNoModuleHas_GetsNoFix()
  {
    Assert.Empty(ProblemWith("nothing_like_it >> print", "'nothing_like_it' is not defined").FixList);
  }

  [Theory]
  [InlineData("0 -> n\nn + 1 => n\nn >> print", "0 -> mut n\nn + 1 => n\nn >> print")]
  [InlineData("fn f() {\n  0 -> n\n  n + 1 => n\n  n >> print\n}\nf()", "fn f() {\n  0 -> mut n\n  n + 1 => n\n  n >> print\n}\nf()")]
  public void ABindAssignedLater_CanBeMadeMutable(string source, string fixedSource)
  {
    Assert.Equal(fixedSource, Fixed(source, "'n' is not mutable", "Make 'n' mutable"));
  }

  [Fact]
  public void AParameterAssigned_GetsNoFix()
  {
    Assert.Empty(ProblemWith("fn f(n: int) { n + 1 => n }\n1 >> f", "'n' is not mutable").FixList);
  }

  [Theory]
  [InlineData("fn f(x: int) { 1 >> print }\n1 >> f", "'x' is never used", "fn f(_x: int) { 1 >> print }\n1 >> f")]
  [InlineData("fn g() {\n  0 -> mut t\n  1 => t\n}\ng()", "'t' is assigned but never read",
    "fn g() {\n  0 -> mut _t\n  1 => _t\n}\ng()")]
  [InlineData("fn helper() { }\n1 >> print", "'helper' is never used", "fn _helper() { }\n1 >> print")]
  public void AnUnusedName_CanBePrefixedWithAnUnderscore(string source, string message, string fixedSource)
  {
    var name = message.Split('\'')[1];

    Assert.Equal(fixedSource, Fixed(source, message, $"Rename to '_{name}'"));
  }

  [Theory]
  [InlineData("if true { 1 } else if false { 2 } else { 3 } -> x\nx >> print",
    "if true { 1 } else false { 2 } else { 3 } -> x\nx >> print")]
  [InlineData("if true { 1 } else if\nfalse { 2 } -> x", "if true { 1 } else \nfalse { 2 } -> x")]
  public void ElseIf_CanLoseItsIf(string source, string fixedSource)
  {
    var fix = Assert.Single(ProblemWith(source, "write 'else x {', not 'else if x {'").FixList);

    Assert.Equal("Remove 'if'", fix.Title);
    Assert.Equal(fixedSource, Apply(source, fix));
  }

  [Fact]
  public void AThrownAwayResult_CanBeDroppedOnPurpose()
  {
    Assert.Equal("fn f(): int {\n  \"1\" >> parse_int -> _\n  2\n}\nf() >> print",
      Fixed("fn f(): int {\n  \"1\" >> parse_int\n  2\n}\nf() >> print", "this Result[int, string] is thrown away",
        "Drop it with '-> _'"));
  }

  // A match that misses cases: an arm for each, with a todo body, or a `_`
  // arm for the rest.

  private const string Shapes = "enum Shape { Circle(int), Rect(int, int), Empty }\n";

  [Fact]
  public void AMatchesMissingArms_AreAdded_UnderItsArms()
  {
    const string source = Shapes + "fn area(s: Shape): int {\n  s >> match {\n    Circle(r) { r }\n  }\n}\n";

    Assert.Equal(Shapes + "fn area(s: Shape): int {\n  s >> match {\n    Circle(r) { r }\n"
      + "    Rect(_, _) { \"write this arm\" >> todo }\n    Empty { \"write this arm\" >> todo }\n  }\n}\n",
      Fixed(source, "this match doesn't cover Rect(_, _) and Empty", "Add the missing arms"));
  }

  [Fact]
  public void AnEmptyMatch_GetsItsArmsOnLinesOfTheirOwn()
  {
    const string source = Shapes + "fn area(s: Shape): int {\n  s >> match {}\n}\n";

    Assert.Equal(Shapes + "fn area(s: Shape): int {\n  s >> match {\n"
      + "    Circle(_) { \"write this arm\" >> todo }\n    Rect(_, _) { \"write this arm\" >> todo }\n"
      + "    Empty { \"write this arm\" >> todo }\n  }\n}\n",
      Fixed(source, "this match doesn't cover Circle(_), Rect(_, _) and Empty", "Add the missing arms"));
  }

  [Fact]
  public void AMatchWhoseBraceHasALineOfItsOwn_GetsTheArmsAboveIt()
  {
    const string source = Shapes + "fn area(s: Shape): int {\n  s >> match {\n  }\n}\n";

    Assert.Equal(Shapes + "fn area(s: Shape): int {\n  s >> match {\n    _ { \"write this arm\" >> todo }\n  }\n}\n",
      Fixed(source, "this match doesn't cover Circle(_), Rect(_, _) and Empty", "Add a '_' arm for the rest"));
  }

  [Fact]
  public void AOneLineMatch_GetsItsArmsOnTheSameLine()
  {
    const string source = "fn f(b: bool): int { b >> match { true { 1 } } }\n";

    Assert.Equal("fn f(b: bool): int { b >> match { true { 1 } false { \"write this arm\" >> todo } } }\n",
      Fixed(source, "this match doesn't cover false", "Add an arm for false"));
  }

  [Fact]
  public void AMatchMissingEveryInt_OnlyGetsAWildcard()
  {
    var problem = ProblemWith("fn f(n: int): int { n >> match { 1 { 1 } } }\n", "this match doesn't cover every int");

    Assert.Equal(["Add a '_' arm for the rest"], problem.FixList.Select(f => f.Title));
  }

  // A typo: the close names, as fixes.

  [Theory]
  [InlineData("\"a\" >> pirnt", "'pirnt' is not defined", "Change to 'print'", "\"a\" >> print")]
  [InlineData("5 -> count\ncuont + 1 >> print", "'cuont' is not defined", "Change to 'count'", "5 -> count\ncount + 1 >> print")]
  [InlineData("struct P { name: string }\nP(name: \"a\") -> p\np.nmae >> print", "P has no field 'nmae'", "Change to 'name'",
    "struct P { name: string }\nP(name: \"a\") -> p\np.name >> print")]
  [InlineData("struct P { name: string }\nP(nmae: \"a\") >> print", "P has no field 'nmae'", "Change to 'name'",
    "struct P { name: string }\nP(name: \"a\") >> print")]
  [InlineData("fn f(s: strng): string { s }\n\"a\" >> f >> print", "unknown type 'strng'", "Change to 'string'",
    "fn f(s: string): string { s }\n\"a\" >> f >> print")]
  [InlineData("use std.strings\n\"a,b\" >> strings.splitt(\",\") >> print", "'strings' has no member 'splitt'",
    "Change to 'split'", "use std.strings\n\"a,b\" >> strings.split(\",\") >> print")]
  [InlineData("use std.strings.{splitt}\n\"a\" >> print", "'std.strings' has no member 'splitt'", "Change to 'split'",
    "use std.strings.{split}\n\"a\" >> print")]
  public void ATypo_IsChangedToACloseName(string source, string message, string title, string expected)
  {
    Assert.Equal(expected, Fixed(source, message, title));
  }

  [Fact]
  public void AShortName_GetsNoGuess()
  {
    Assert.Empty(ProblemWith("5 -> xs\nx >> print", "'x' is not defined").FixList);
  }

  // What a struct, a case or an impl is missing, added with todo bodies.

  [Theory]
  [InlineData("struct P { x: int, y: int, z: int = 0 }\nP(x: 1) >> print", "P is missing field 'y'",
    "Add the missing field", "struct P { x: int, y: int, z: int = 0 }\nP(x: 1, y: \"y\" >> todo) >> print")]
  [InlineData("struct P { x: int, y: int }\nP() >> print", "P is missing fields 'x' and 'y'",
    "Add the missing fields", "struct P { x: int, y: int }\nP(x: \"x\" >> todo, y: \"y\" >> todo) >> print")]
  [InlineData("enum S { C(x: int, y: int) }\nC(x: 1) >> print", "C is missing 'y'",
    "Add the missing value", "enum S { C(x: int, y: int) }\nC(x: 1, y: \"y\" >> todo) >> print")]
  public void WhatACreationMisses_IsAdded(string source, string message, string title, string expected)
  {
    Assert.Equal(expected, Fixed(source, message, title));
  }

  private const string ShowTrait = "trait Show {\n  fn show(value: Self): string\n  fn twice(value: Self, n: int): [Self]\n}\nstruct P { x: int }\n";

  [Fact]
  public void AnImplsMissingFunctions_AreAddedForItsType()
  {
    Assert.Equal(ShowTrait + "impl Show for P {\n  fn show(value: P): string { \"show\" >> todo }\n"
      + "  fn twice(value: P, n: int): [P] { \"twice\" >> todo }\n}\n",
      Fixed(ShowTrait + "impl Show for P {}\n", "impl Show for P is missing 'show' and 'twice'", "Add the missing functions"));
  }

  [Fact]
  public void AnImplsMissingFunction_GoesAfterItsOthers()
  {
    Assert.Equal(ShowTrait + "impl Show for P {\n  fn show(value: P): string { \"p\" }\n"
      + "  fn twice(value: P, n: int): [P] { \"twice\" >> todo }\n}\n",
      Fixed(ShowTrait + "impl Show for P {\n  fn show(value: P): string { \"p\" }\n}\n",
        "impl Show for P is missing 'twice'", "Add 'twice'"));
  }

  [Fact]
  public void AnOrderWithoutCompare_GetsIt()
  {
    const string source = "struct C { rank: int }\nimpl Ordered for C {\n}\n";

    Assert.Equal("struct C { rank: int }\nimpl Ordered for C {\n  fn compare(a: C, b: C): int { \"compare\" >> todo }\n}\n",
      Fixed(source, "impl Ordered for C is missing 'compare'", "Add 'compare'"));
  }

  // A trait a type parameter or a type of the file lacks.

  private const string Show = "trait Show { fn show(value: Self): string }\n";

  [Theory]
  [InlineData("fn f[T](x: T): string { x >> show }\n", "'T' doesn't have Show", "fn f[T: Show](x: T): string { x >> show }\n")]
  [InlineData("trait Other { fn other(value: Self): int }\nfn f[T: Other](x: T): string { x >> show }\n", "'T' doesn't have Show",
    "trait Other { fn other(value: Self): int }\nfn f[T: Other + Show](x: T): string { x >> show }\n")]
  [InlineData("fn g[T: Show](x: T): string { x >> show }\nfn f[T](x: T): string { x >> g }\n", "'T' doesn't have Show, which 'g' needs",
    "fn g[T: Show](x: T): string { x >> show }\nfn f[T: Show](x: T): string { x >> g }\n")]
  public void ATypeParameter_IsMadeToRequireTheTrait(string tail, string message, string expected)
  {
    Assert.Equal(Show + expected, Fixed(Show + tail, message, "Require Show of 'T'"));
  }

  [Fact]
  public void ATypeOfTheFile_GetsAnImplWritten()
  {
    const string source = Show + "struct P { x: int }\nP(x: 1) >> show >> print\n";

    Assert.Equal(Show + "struct P { x: int }\n\nimpl Show for P {\n  fn show(value: P): string { \"show\" >> todo }\n}\n"
      + "P(x: 1) >> show >> print\n", Fixed(source, "P doesn't implement Show", "Write impl Show for P"));
  }

  [Fact]
  public void ATraitWithDefaults_IsDerived()
  {
    const string trait = "trait Hello { fn hello(value: Self): string { \"hi\" } }\n";

    Assert.Equal(trait + "struct P: Hello { x: int }\nP(x: 1) >> hello >> print\n",
      Fixed(trait + "struct P { x: int }\nP(x: 1) >> hello >> print\n", "P doesn't implement Hello", "Derive Hello"));
  }

  [Theory]
  [InlineData("struct P { x: int }\n", "struct P: Ordered { x: int }\n")]
  [InlineData("enum P { A, B }\n", "enum P: Ordered { A, B }\n")]
  public void AnUnorderedTypeOfTheFile_DerivesOrdered(string declaration, string expected)
  {
    var use = declaration.StartsWith("struct") ? "[P(x: 1)] >> std.lists.sort >> print\n" : "[A] >> std.lists.sort >> print\n";

    Assert.Equal(expected + use, Fixed(declaration + use, "P isn't ordered, which 'sort' needs", "Derive Ordered"));
  }

  // A value of another type, when a conversion gives the one wanted.

  [Theory]
  [InlineData("fn f(n: int): string { n * 2 }", "expected string, found int", "Turn it into text with string(…)",
    "fn f(n: int): string { string(n * 2) }")]
  [InlineData("fn f(n: int): float { n }", "expected float, found int", "Turn it into a float with float(…)",
    "fn f(n: int): float { float(n) }")]
  [InlineData("fn f(n: float): int { n }", "expected int, found float", "Turn it into an int with int(…), dropping the fraction",
    "fn f(n: float): int { int(n) }")]
  [InlineData("fn f(s: string): int { s }", "expected int, found string", "Read it as an int with int(…)",
    "fn f(s: string): int { int(s) }")]
  [InlineData("fn f(xs: [int]): int { xs >> get(0) }", "expected int, found int?", "Fall back to 0 when it is none",
    "fn f(xs: [int]): int { xs >> get(0) ?? 0 }")]
  [InlineData("fn f(xs: [int]): int { xs >> get(0) }", "expected int, found int?", "Stop the program when it is none, with expect(…)",
    "fn f(xs: [int]): int { expect(xs >> get(0), \"a value\") }")]
  public void AConversion_GivesTheTypeWanted(string source, string message, string title, string expected)
  {
    Assert.Equal(expected + "\n1 -> _x", Fixed(source + "\n1 -> _x", message, title));
  }

  // A type or trait of a module the file doesn't use: written through the
  // module with its use, brought in by name, or written in full; and one of
  // a module the file uses, written through it.
  [Theory]
  [InlineData("Add 'use std.http' and write 'http.Request'",
    "use std.http\n\nfn route(req: http.Request): int { 1 }\nroute >> print")]
  [InlineData("Add 'use std.http.Request'",
    "use std.http.Request\n\nfn route(req: Request): int { 1 }\nroute >> print")]
  [InlineData("Write 'std.http.Request'", "fn route(req: std.http.Request): int { 1 }\nroute >> print")]
  public void ATypeOfAnUnusedModule_IsFixed(string title, string expected)
  {
    Assert.Equal(expected,
      Fixed("fn route(req: Request): int { 1 }\nroute >> print", "unknown type 'Request'", title));
  }

  [Fact]
  public void ATypeOfAModuleTheFileUses_IsWrittenThroughIt()
  {
    Assert.Equal("use std.http\nfn route(req: http.Request): int { 1 }\nroute >> print",
      Fixed("use std.http\nfn route(req: Request): int { 1 }\nroute >> print", "unknown type 'Request'",
        "Write 'http.Request'"));
  }

  [Fact]
  public void ATraitOfAnUnusedModule_IsFixed()
  {
    Assert.Equal("use std.json\n\nstruct Home: json.Jsonable {\n  message: string\n}\nHome(message: \"a\") >> print",
      Fixed("struct Home: Jsonable {\n  message: string\n}\nHome(message: \"a\") >> print", "unknown trait 'Jsonable'",
        "Add 'use std.json' and write 'json.Jsonable'"));
  }

  // A name a module the file uses whole has is written through it: `Get`
  // after `use std.http` is `http.Get`, `trim` after `use std.strings -> s`
  // is `s.trim`.
  [Theory]
  [InlineData("use std.http\nhttp.request(Get, \"/\") >> print", "'Get' is not defined", "Write 'http.Get'",
    "use std.http\nhttp.request(http.Get, \"/\") >> print")]
  [InlineData("use std.strings -> s\n\" a\" >> trim >> print", "'trim' is not defined", "Write 's.trim'",
    "use std.strings -> s\n\" a\" >> s.trim >> print")]
  public void ANameOfAModuleUsedWhole_IsWrittenThroughIt(string source, string message, string title, string expected)
  {
    Assert.Equal(expected, Fixed(source, message, title));
  }
}

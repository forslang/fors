namespace Fors.Tests;

// Structs: `struct Point { x: int, y: int = 0 }` declares a record of named
// fields; `Point(x: 1)` creates one (every field by name, defaults filled
// in), `p.x` reads a field, `p with(x: 2)` or `p >> with(x: 2)` gives a copy
// with fields changed, and on a mut variable `v => p.x` changes a field.
// Values compare by their fields and print as written.
public class StructTests
{
  private const string Point = "struct Point { x: int, y: int = 0 }\n";

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(Pipeline.Compile(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static string Printed(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    return Fors.Syntax.Printer.Print(parsed.Program).Trim();
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  // Parsing

  [Theory]
  [InlineData("struct Point { x: int, y: int }", "(struct Point ((x int) (y int)))")]
  [InlineData("struct Point {\n  x: int\n  y: int = 0\n}", "(struct Point ((x int) (y int 0)))")]
  [InlineData("struct Point { x: int, }", "(struct Point ((x int)))")]
  [InlineData("struct Empty { }", "(struct Empty ())")]
  [InlineData("Point(x: 1, y: 2)", "(call Point (x: 1) (y: 2))")]
  [InlineData("p.x", "(. p x)")]
  [InlineData("p with(x: 1)", "(with p (x: 1))")]
  [InlineData("p >> with(x: 1) >> f", "(call f (with p (x: 1)))")]
  [InlineData("p.x + 1 => p.x", "(=> (+ (. p x) 1) p.x)")]
  [InlineData("v => p.pos.x", "(=> v p.pos.x)")]
  public void StructSyntax_Parses(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Fact]
  public void AStructInABlock_IsAnError()
  {
    Assert.Contains(Pipeline.Parse("{ struct P { x: int } }").Diagnostics,
      d => d.Message == "structs can only be declared at the top level");
  }

  // Running

  [Theory]
  [InlineData("Point(x: 1, y: 2) >> print", "Point(x: 1, y: 2)")]
  [InlineData("Point(y: 2, x: 1) >> print", "Point(x: 1, y: 2)")]
  [InlineData("Point(x: 3) >> print", "Point(x: 3, y: 0)")]
  [InlineData("Point(x: 1, y: 2).x + Point(x: 1, y: 2).y >> print", "3")]
  [InlineData("Point(x: 1) with(y: 5) >> print", "Point(x: 1, y: 5)")]
  [InlineData("Point(x: 1) >> with(x: 7, y: 8) >> print", "Point(x: 7, y: 8)")]
  [InlineData("(Point(x: 1) == Point(x: 1, y: 0)) >> print", "true")]
  [InlineData("(Point(x: 1) == Point(x: 2)) >> print", "false")]
  [InlineData("[Point(x: 1), Point(x: 2)] >> print", "[Point(x: 1, y: 0), Point(x: 2, y: 0)]")]
  [InlineData("[Point(x: 1): \"a\"] >> get(Point(x: 1)) ?? \"?\" >> print", "a")]
  [InlineData("\"{Point(x: 4)}\" >> print", "Point(x: 4, y: 0)")]
  public void Structs_Run(string source, string expected)
  {
    Assert.Equal($"{expected}\n", Run(Point + source));
  }

  [Fact]
  public void AStructPrints_WithStringsQuoted()
  {
    Assert.Equal("Named(name: \"a b\", tags: [\"x\"])\n",
      Run("struct Named { name: string, tags: [string] = [] }\nNamed(name: \"a b\", tags: [\"x\"]) >> print"));
  }

  [Fact]
  public void FieldsRun_InTheOrderTheyAreWritten()
  {
    const string source = Point + """
      fn loud(label: string, n: int): int {
        label >> print
        n
      }
      Point(y: loud("y", 2), x: loud("x", 1)) >> print
      """;

    Assert.Equal("y\nx\nPoint(x: 1, y: 2)\n", Run(source));
  }

  [Fact]
  public void AFieldOfAMutVariable_CanBeAssigned()
  {
    const string source = """
      struct Point { x: int, y: int = 0 }
      struct Robot { name: string, pos: Point, history: [Point] = [] }
      Robot(name: "r2", pos: Point(x: 1)) -> mut r
      r -> before
      r.pos.x + 10 => r.pos.x
      r.history >> push(r.pos) => r.history
      r >> print
      before >> print
      """;

    Assert.Equal(
      "Robot(name: \"r2\", pos: Point(x: 11, y: 0), history: [Point(x: 11, y: 0)])\n"
      + "Robot(name: \"r2\", pos: Point(x: 1, y: 0), history: [])\n",
      Run(source));
  }

  [Fact]
  public void Structs_WorkInFunctionsLambdasAndLoops()
  {
    const string source = Point + """
      fn dist(a: Point, b: Point): int { std.math.abs(a.x - b.x) + std.math.abs(a.y - b.y) }
      dist(Point(x: 0), Point(x: 3, y: 4)) >> print
      [1, 2] >> std.lists.map(fn(n) { Point(x: n) }) >> std.lists.map(fn(p) { p.x * 10 }) >> print
      none -> maybe: Point?
      maybe ?>> then q { q.x } ?? -1 >> print
      fn move(p: Point): Point { p with(x: p.x + 1) }
      Point(x: 1) >> move >> move >> print
      """;

    Assert.Equal("7\n[10, 20]\n-1\nPoint(x: 3, y: 0)\n", Run(source));
  }

  [Fact]
  public void AStruct_CanHoldItsOwnTypeThroughAnOptional()
  {
    const string source = """
      struct Node { value: int, next: Node? = none }
      Node(value: 1, next: Node(value: 2)) -> list
      list.next ?>> then n { n.value } ?? 0 >> print
      """;

    Assert.Equal("2\n", Run(source));
  }

  [Fact]
  public void AStruct_RunsFromABuiltFile()
  {
    var built = Pipeline.Build(Point + "Point(x: 1) with(y: 2) -> p\np.y >> print\np >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("2\nPoint(x: 1, y: 2)\n", output.ToString());
  }

  // Types

  [Theory]
  [InlineData("Point(x: 1) -> r", "Point")]
  [InlineData("Point(x: 1).x -> r", "int")]
  [InlineData("Point(x: 1) with(y: 3) -> r", "Point")]
  [InlineData("[Point(x: 1)] -> r", "[Point]")]
  [InlineData("[Point(x: 1)] >> get(0) -> r", "Point?")]
  public void AStruct_HasItsOwnType(string source, string type)
  {
    Assert.Empty(Pipeline.Compile(Point + source).Diagnostics);
    Assert.Equal(type, TypeOf(Point + source, "r"));
  }

  [Theory]
  [InlineData("Point(x: 1, y: 2)")]
  [InlineData("Point(x: 1)")]
  [InlineData("none -> p: Point?\nif p != none { p.x } else { 0 }")]
  public void WellTypedStructs_AreClean(string source)
  {
    Assert.Empty(Pipeline.Compile(Point + source).Diagnostics);
  }

  [Theory]
  [InlineData("struct point { x: int }", "a struct's name starts with a capital letter: 'point'", "point")]
  [InlineData("struct P { x: int, x: string }", "'x' is already a field of P", "x")]
  [InlineData("struct P { x: int = 1 + 1 }", "a field's default must be a literal value", "1 + 1")]
  [InlineData("struct P { x: int = \"a\" }", "expected int, found string", "\"a\"")]
  [InlineData("struct P { x: Nope }", "unknown type 'Nope'", "Nope")]
  [InlineData("struct P { x: int }\nstruct P { y: int }", "'P' is already defined", "P")]
  [InlineData("struct P { x: int }\nfn P(): int { 1 }", "'P' is already defined", "P")]
  public void ABadDeclaration_IsAnError(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  [Theory]
  [InlineData("Point(y: 1) -> _p", "Point is missing field 'x'", "Point(y: 1)")]
  [InlineData("Point(x: 1, z: 3) -> _p", "Point has no field 'z'", "z")]
  [InlineData("Point(x: 1, x: 2) -> _p", "'x' is given twice", "x")]
  [InlineData("Point(x: \"a\") -> _p", "expected int, found string", "\"a\"")]
  [InlineData("Point(x: 1).z", "Point has no field 'z'", "z")]
  [InlineData("Point(x: 1) with(z: 1) -> _p", "Point has no field 'z'", "z")]
  [InlineData("Point(x: 1) with(x: \"a\") -> _p", "expected int, found string", "\"a\"")]
  [InlineData("5 with(x: 1) -> _p", "expected a struct, found int", "5")]
  [InlineData("Point(x: 1) -> p\np.x + 1 => p.x", "'p' is not mutable", "p.x + 1 => p.x")]
  [InlineData("Point(x: 1) -> mut p\n\"a\" => p.x", "expected int, found string", "\"a\"")]
  [InlineData("Point(x: 1) -> mut p\n1 => p.z", "Point has no field 'z'", "z")]
  [InlineData("Point >> print", "'Point' is a struct, not a value", "Point")]
  [InlineData("none -> p: Point?\np.x", "can't read 'x' of a Point? that may be none", "p")]
  [InlineData("print(x: 1)", "a named argument creates a struct: only a struct takes one", "x")]
  public void AWrongUse_IsAnError(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(Point + source));
  }

  // Positional arguments are reported once each, without also counting the
  // fields as missing.
  [Fact]
  public void PositionalArguments_AreReportedOnce()
  {
    var errors = Pipeline.Compile(Point + "Point(1, 2) -> _p").Diagnostics;

    Assert.Equal(2, errors.Count);
    Assert.All(errors, e => Assert.Equal("write the field's name: Point(field: value)", e.Message));
  }

  // The editor

  [Fact]
  public void HoverOnAStruct_ShowsItsDeclaration()
  {
    const string source = Point + "Point(x: 1) -> p";
    var symbol = Pipeline.Analyze(source).Symbols.Last(s => s.Name == "Point");

    Assert.Equal("struct Point { x: int, y: int = 0 }", symbol.Detail);
    Assert.Equal(SymbolKind.Struct, symbol.Kind);
    Assert.Equal("Point", source[symbol.Definition.Start.Index..symbol.Definition.End.Index]);
    Assert.Equal((1, 8), (symbol.Definition.Start.Line, symbol.Definition.Start.Column));
  }

  [Fact]
  public void HoverOnAField_ShowsItsTypeAndGoesToTheDeclaration()
  {
    const string source = Point + "Point(x: 1) -> p\np.y >> print";
    var symbol = Pipeline.Analyze(source).Symbols.Last(s => s.Name == "y");

    Assert.Equal(("y: int", SymbolKind.Field), (symbol.Detail, symbol.Kind));
    Assert.Equal("y", source[symbol.Definition.Start.Index..symbol.Definition.End.Index]);
    Assert.Equal(1, symbol.Definition.Start.Line);
  }

  [Fact]
  public void AnalysisListsTheStructsFields()
  {
    var info = Assert.Single(Pipeline.Analyze(Point).Structs);

    Assert.Equal("Point", info.Name);
    Assert.Equal(["x: int", "y: int"], info.Fields.Select(f => f.Detail));
  }

  // Generic structs: `struct LogLine[T] { value: T }`, created without type
  // arguments (the fields decide them) and written with them in types.

  private const string LogLine = "struct LogLine[T] {\n  value: T\n  log_level: string = \"info\"\n}\n";

  [Theory]
  [InlineData("struct Box[T] { value: T }", "(struct Box [T] ((value T)))")]
  [InlineData("struct Pair[A, B] { first: A, second: B }", "(struct Pair [A B] ((first A) (second B)))")]
  [InlineData("fn f(b: Box[int]): int { 1 }", "(fn f ((b Box[int])) int (block 1))")]
  [InlineData("fn f(b: [Pair[int, string]?]) { }", "(fn f ((b [Pair[int, string]?])) none (block))")]
  public void GenericStructSyntax_Parses(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Theory]
  [InlineData("LogLine(value: 5) -> r", "LogLine[int]")]
  [InlineData("LogLine(value: \"x\", log_level: \"warn\") -> r", "LogLine[string]")]
  [InlineData("LogLine(value: 5).value -> r", "int")]
  [InlineData("LogLine(value: [1]).value -> r", "[int]")]
  [InlineData("LogLine(value: 5) with(value: 6) -> r", "LogLine[int]")]
  [InlineData("LogLine(value: []) -> r", "LogLine[[unknown]]")]
  [InlineData("fn first[T](lines: [LogLine[T]]): T? { lines >> get(0) ?>> then l { l.value } }\n[LogLine(value: 2)] >> first -> r",
    "int?")]
  public void AGenericStruct_GetsItsTypeArgumentsFromItsFields(string source, string type)
  {
    Assert.Empty(Pipeline.Compile(LogLine + source).Diagnostics);
    Assert.Equal(type, TypeOf(LogLine + source, "r"));
  }

  [Theory]
  [InlineData("LogLine(value: 5) with(value: \"a\") -> _x", "expected int, found string", "\"a\"")]
  [InlineData("fn f(l: LogLine): int { 1 }", "'LogLine' takes 1 type argument: LogLine[T]", "LogLine")]
  [InlineData("fn f(l: LogLine[int, int]): int { 1 }", "'LogLine' takes 1 type argument: LogLine[T]",
    "LogLine[int, int]")]
  [InlineData("struct P { x: int }\nfn f(p: P[int]): int { 1 }", "'P' takes no type arguments", "P[int]")]
  [InlineData("fn f(l: LogLine[string]): int { 1 }\nLogLine(value: 5) >> f", "expected LogLine[string], found LogLine[int]",
    "LogLine(value: 5)")]
  [InlineData("struct B[T] { v: T = 5 }", "expected T, found int", "5")]
  [InlineData("fn f[T](l: LogLine[T]): int { l.value + 1 }", "expected int, found T", "l.value")]
  public void AGenericStruct_IsTypeChecked(string source, string message, string covered)
  {
    var error = Assert.Single(Pipeline.Compile(LogLine + source).Diagnostics);

    Assert.Equal((message, covered), (error.Message, (LogLine + source)[error.Span.Start.Index..error.Span.End.Index]));
  }

  [Fact]
  public void GenericStructs_Run()
  {
    const string source = LogLine + """
      struct Pair[A, B] { first: A, second: B }
      fn values[T](lines: [LogLine[T]]): [T] { lines >> for l { l.value } }
      fn show(line: LogLine[string]): string { "[{line.log_level}] {line.value}" }
      [LogLine(value: 5), LogLine(value: 7)] >> values >> std.lists.sum >> print
      LogLine(value: "x", log_level: "warn") >> show >> print
      Pair(first: 1, second: "one") -> p
      p.second >> print
      p >> print
      """;

    Assert.Equal("12\n[warn] x\none\nPair(first: 1, second: \"one\")\n", Run(source));
  }

  [Fact]
  public void HoverOnAGenericStruct_ShowsItsDeclaration()
  {
    var symbol = Pipeline.Analyze(LogLine + "LogLine(value: 1) -> _l").Symbols
      .First(s => s.Name == "LogLine" && s.Span == s.Definition);

    Assert.Equal(LogLine.TrimEnd(), symbol.Detail);
    Assert.Equal("LogLine[T]", symbol.Type);
  }

  // At a creation, a generic struct shows the type arguments it got.
  [Fact]
  public void HoverAtAGenericCreation_ShowsItsTypeArguments()
  {
    const string source = "struct LogLine[T] {\n  value: T?\n  log_level: string = \"info\"\n}\n"
                          + "fn double(n: int): int { n * 2 }\n"
                          + "2 >> double >> LogLine(value: _, log_level: \"info\") -> _line";
    var symbol = Pipeline.Analyze(source).Symbols.Last(s => s.Name == "LogLine");

    Assert.Equal("LogLine[int] {\n  value: int?\n  log_level: string = \"info\"\n}", symbol.Detail);
    Assert.Equal("LogLine[int]", symbol.Type);
  }

  // A plain struct, and a generic one nothing decides, show the declaration.
  [Theory]
  [InlineData("struct P { x: int }\nP(x: 1) -> _p", "struct P { x: int }")]
  [InlineData("struct B[T] { v: [T] }\nB(v: []) -> _b", "struct B[T] { v: [T] }")]
  public void HoverAtACreation_OtherwiseShowsTheDeclaration(string source, string detail)
  {
    Assert.Equal(detail, Pipeline.Analyze(source).Symbols.Last(s => s.Kind == SymbolKind.Struct).Detail);
  }
}

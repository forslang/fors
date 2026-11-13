namespace Fors.Tests;

// Enum cases whose values have names, `Rect(width: int, height: int)`:
// created with every value named, in any order, as a struct is; matched by
// naming the values a pattern wants (`Rect(width: w)`, `Rect(width, height)`,
// or `Rect` for none), the rest left out; printed with the names.
public class NamedCaseTests
{
  private const string Shapes = """
    enum Shape {
      Circle(radius: int)
      Rect(width: int, height: int)
      Empty
    }

    """;

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string[] Lines(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(Shapes + source);
    Assert.Empty(diagnostics);
    return output.TrimEnd('\n').Split('\n');
  }

  private static (string Message, string Covered) Error(string source)
  {
    source = Shapes + source;
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("Rect(width: 3, height: 4)", "Rect(width: 3, height: 4)")]
  [InlineData("Rect(height: 4, width: 3)", "Rect(width: 3, height: 4)")]
  [InlineData("Circle(radius: 2)", "Circle(radius: 2)")]
  [InlineData("Empty", "Empty")]
  [InlineData("[Circle(radius: 1), Empty]", "[Circle(radius: 1), Empty]")]
  public void ANamedCase_IsCreatedByName_AndPrintsSo(string expression, string expected)
  {
    Assert.Equal([expected, expected], Lines($"{expression} >> print\n\"{{{expression}}}\" >> print"));
  }

  // Values are worked out in the order written.
  [Fact]
  public void TheValues_RunInTheOrderWritten()
  {
    const string code = """
      fn say(n: int): int {
        n >> print
        n
      }
      Rect(height: say(2), width: say(1)) >> print
      """;

    Assert.Equal(["2", "1", "Rect(width: 1, height: 2)"], Lines(code));
  }

  [Fact]
  public void APattern_NamesTheValuesItWants()
  {
    const string code = """
      fn area(s: Shape): int {
        s >> match {
          Circle(radius: r) { r * r * 3 }
          Rect(width, height) { width * height }
          Empty { 0 }
        }
      }
      fn width(s: Shape): int {
        s >> match {
          Rect(height: 1) { -1 }
          Rect(width: w) { w }
          Rect { 0 }
          _ { 0 }
        }
      }
      Rect(width: 3, height: 4) >> area >> print
      Circle(radius: 2) >> area >> print
      Empty >> area >> print
      Rect(height: 5, width: 7) >> width >> print
      Rect(height: 1, width: 7) >> width >> print
      """;

    Assert.Equal(["12", "12", "0", "7", "-1"], Lines(code));
  }

  [Fact]
  public void ANamedCase_AsAFunction_TakesItsValuesInOrder()
  {
    Assert.Equal(["[Circle(radius: 1), Circle(radius: 2)]"], Lines("[1, 2] >> std.lists.map(Circle) >> print"));
  }

  [Fact]
  public void AGenericNamedCase_InfersItsTypes()
  {
    const string code = """
      enum Tree[T] {
        Node(left: Tree[T], value: T, right: Tree[T])
        Leaf
      }
      fn total(t: Tree[int]): int {
        t >> match {
          Node(left, value, right) { total(left) + value + total(right) }
          Leaf { 0 }
        }
      }
      Node(value: 2, left: Node(left: Leaf, value: 1, right: Leaf), right: Leaf) -> t
      t >> total >> print
      t >> print
      """;

    Assert.Equal(["3", "Node(left: Node(left: Leaf, value: 1, right: Leaf), value: 2, right: Leaf)"], Lines(code));
  }

  [Theory]
  [InlineData("Rect(3, 4) -> _r", "'Rect' names its values: write Rect(width: …, height: …)", "3")]
  [InlineData("Rect(width: 3) -> _r", "Rect is missing 'height'", "Rect(width: 3)")]
  [InlineData("Rect(width: 3, height: 4, depth: 5) -> _r", "'Rect' has no value 'depth'", "depth")]
  [InlineData("Rect(width: 1, width: 2, height: 3) -> _r", "'width' is given twice", "width")]
  [InlineData("Rect(width: \"x\", height: 1) -> _r", "expected int, found string", "\"x\"")]
  [InlineData("enum E { A(int), B }\nA(n: 1) -> _a", "a case's values have no names: write A(value)", "n")]
  public void CreatingANamedCase_IsChecked(string code, string message, string covered)
  {
    Assert.Equal((message, covered), Error(code));
  }

  [Theory]
  [InlineData("Rect(width: w, width: v) { w }\n_ { 0 }", "'width' is matched twice", "width")]
  [InlineData("Rect(depth) { 1 }\n_ { 0 }", "'Rect' has no value 'depth' (name the value it binds: Rect(width: depth))", "depth")]
  [InlineData("Rect(1, 2) { 2 }\n_ { 0 }", "'Rect' names its values: match them by name, as Rect(width: …, height: …)", "1")]
  [InlineData("Rect(width: \"a\") { 2 }\n_ { 0 }", "expected int, found string", "\"a\"")]
  [InlineData("Circle(radius: 1) { 1 }\nRect { 2 }", "this match doesn't cover Circle and Empty (add an arm for each, or '_ { … }' for the rest)", "match")]
  public void ANamedPattern_IsChecked(string arms, string message, string covered)
  {
    var code = $"fn f(s: Shape): int {{\n  s >> match {{\n{arms}\n  }}\n}}\nEmpty >> f >> print";
    var error = Assert.Single(RunWithDiagnostics(Shapes + code).Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    var source = Shapes + code;
    Assert.Equal((message, covered),
      (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]));
  }

  [Fact]
  public void AMissingValue_IsNamedInTheCoverageMessage()
  {
    const string code = """
      fn f(s: Shape): int {
        s >> match {
          Rect(width: 1) { 1 }
          Circle { 2 }
          Empty { 0 }
        }
      }
      """;

    var error = Assert.Single(RunWithDiagnostics(Shapes + code).Diagnostics,
      d => d.Severity == DiagnosticSeverity.Error);
    Assert.StartsWith("this match doesn't cover Rect", error.Message);
  }

  [Fact]
  public void ACase_NamesAllItsValuesOrNone_AndEachOnce()
  {
    var mixed = Assert.Single(Pipeline.Parse("enum E { A(x: int, int) }").Diagnostics);
    var twice = Assert.Single(Pipeline.Parse("enum E { A(x: int, x: int) }").Diagnostics);

    Assert.Equal("a case names all its values or none", mixed.Message);
    Assert.Equal("'x' is named twice in 'A'", twice.Message);
  }

  [Fact]
  public void ANamedCase_Prints()
  {
    var program = Pipeline.Parse("enum Shape { Rect(width: int, height: int), Empty }\nx >> match { Rect(width: w, height) { w } _ { 0 } }").Program;

    Assert.Equal("(enum Shape ((Rect (width int) (height int)) Empty))", Fors.Syntax.Printer.Print(program.Enums[0]));
    Assert.Contains("(Rect width: w height)", Fors.Syntax.Printer.Print(program));
  }

  [Fact]
  public void NamedCases_SurviveABuiltFile()
  {
    var built = Pipeline.Build(
      Shapes + "Rect(height: 4, width: 3) >> match { Rect(width) { width } _ { 0 } } >> print\nRect(width: 1, height: 2) >> print",
      "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("3\nRect(width: 1, height: 2)\n", output.ToString());
  }

  [Fact]
  public void Hover_ShowsTheValuesNames()
  {
    var analysis = Pipeline.Analyze(Shapes + "Rect(width: 1, height: 2) -> _r");

    Assert.Contains(analysis.Symbols, s => s.Name == "Rect" && s.Detail == "Rect(width: int, height: int): Shape");
  }

  [Fact]
  public void TheOutline_ShowsTheValuesNames()
  {
    var shape = Pipeline.Analyze(Shapes).Outline.Single(i => i.Name == "Shape");

    Assert.Equal("(width: int, height: int)", shape.Children.Single(c => c.Name == "Rect").Detail);
  }

  [Fact]
  public void ANamedCase_ThroughAModule()
  {
    var folder = Directory.CreateTempSubdirectory("fors-named-case");
    try
    {
      File.WriteAllText(Path.Combine(folder.FullName, "shapes.fors"),
        "pub enum Shape {\n  Rect(width: int, height: int)\n  Empty\n}\n");
      var main = Path.Combine(folder.FullName, "main.fors");
      const string source = """
        use shapes
        shapes.Rect(height: 2, width: 5) -> r
        r >> match { shapes.Rect(width: w) { w } _ { 0 } } >> print
        r >> print
        """;
      File.WriteAllText(main, source);
      var output = new StringWriter { NewLine = "\n" };

      var diagnostics = Pipeline.Run(source, output, path: main);

      Assert.Empty(diagnostics);
      Assert.Equal("5\nRect(width: 5, height: 2)\n", output.ToString());
    }
    finally
    {
      folder.Delete(recursive: true);
    }
  }
}

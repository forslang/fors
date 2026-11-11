using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Tests;

// Enums at work: creating a case's value (`Circle(2)`, `Red`, `5 >> Ok`),
// printing and comparing them, and `>> match`, which runs the first arm
// whose pattern fits, binding the names in it. The checker gives a generic
// enum its type arguments, makes a match's arms agree on a type and cover
// every value, and warns about an arm that is never reached.
public class EnumTests
{
  private const string Shapes = "enum Shape { Circle(int), Rect(int, int), Empty }\n";

  private const string Results = "enum Result[T, E] { Ok(T), Err(E) }\n";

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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Message, string Covered)[] Errors(string source)
  {
    var compiled = Pipeline.Compile(source);
    return [.. compiled.Diagnostics.Select(d => (d.MessageWithHint, Covered(source, d.Span)))];
  }

  private static (string Message, string Covered) Error(string source) => Assert.Single(Errors(source));

  private static (string Message, string Covered)[] Warnings(string source)
  {
    var compiled = Pipeline.Compile(source);
    Assert.Empty(compiled.Diagnostics);
    return [.. compiled.Warnings.Select(d => (d.Message, Covered(source, d.Span)))];
  }

  private static string TypeOf(string source, string name) =>
    Pipeline.Analyze(source).Symbols.Last(s => s.Name == name).Type;

  [Theory]
  [InlineData("Circle(2) >> print", "Circle(2)")]
  [InlineData("Rect(2, 3) >> print", "Rect(2, 3)")]
  [InlineData("Empty >> print", "Empty")]
  [InlineData("[Circle(1), Empty] >> print", "[Circle(1), Empty]")]
  [InlineData("Circle(2) >> string >> print", "Circle(2)")]
  public void CaseValues_PrintAsWritten(string line, string expected)
  {
    Assert.Equal(expected + "\n", Run(Shapes + line));
  }

  [Fact]
  public void CaseValues_QuoteTheirStrings_SoTheyReadBackAsCode()
  {
    Assert.Equal("Err(\"not \\\"found\\\"\")\n", Run(Results + "Err(\"not \\\"found\\\"\") >> print"));
  }

  [Theory]
  [InlineData("Circle(2) == Circle(2)", "true")]
  [InlineData("Circle(2) == Circle(3)", "false")]
  [InlineData("Rect(1, 2) != Rect(1, 2)", "false")]
  [InlineData("Empty == Empty", "true")]
  [InlineData("Circle(2) == Empty", "false")]
  public void CaseValues_CompareByCaseAndValues(string comparison, string expected)
  {
    Assert.Equal(expected + "\n", Run(Shapes + $"({comparison}) >> print"));
  }

  [Fact]
  public void CaseValues_AreMapKeys_InTheOrderTheCasesAreDeclared()
  {
    Assert.Equal("[Circle(2): \"c\", Circle(9): \"d\", Rect(1, 2): \"a\", Empty: \"b\"]\n",
      Run(Shapes + "[Rect(1, 2): \"a\", Empty: \"b\", Circle(9): \"d\", Circle(2): \"c\"] >> print"));
  }

  [Fact]
  public void APipe_FillsACasesValue()
  {
    Assert.Equal("Ok(5)\n", Run(Results + "5 >> Ok >> print"));
  }

  [Fact]
  public void AMatch_RunsTheArmOfTheCase_WithItsValuesBound()
  {
    const string source = Shapes + """
      fn area(s: Shape): int {
        s >> match {
          Circle(r) { r * r * 3 }
          Rect(w, h) { w * h }
          Empty { 0 }
        }
      }

      [Circle(2), Rect(2, 3), Empty] >> for s { s >> area } >> print
      """;

    Assert.Equal("[12, 6, 0]\n", Run(source));
  }

  [Fact]
  public void ArmsMayStandOnOneLine()
  {
    Assert.Equal("6\n", Run(Shapes + "Rect(2, 3) >> match { Circle(r) { r } Rect(w, h) { w * h } Empty { 0 } } >> print"));
  }

  [Fact]
  public void TheFirstArmThatFits_Runs()
  {
    const string source = Shapes + """
      [Circle(1), Circle(5), Empty] >> for s {
        s >> match {
          Circle(1) { "unit circle" }
          Circle(r) { "circle {r}" }
          _ { "something else" }
        }
      } >> print
      """;

    Assert.Equal("[\"unit circle\", \"circle 5\", \"something else\"]\n", Run(source));
  }

  [Fact]
  public void LiteralPatterns_MatchEqualValues()
  {
    const string source = """
      [0, 1, -2, 7] >> for n {
        n >> match {
          0 { "zero" }
          1 { "one" }
          -2 { "minus two" }
          other { "{other}" }
        }
      } >> print
      ["a", "b"] >> for s { s >> match { "a" { 1 } _ { 2 } } } >> print
      [true, false] >> for b { b >> match { true { "yes" } false { "no" } } } >> print
      """;

    Assert.Equal("[\"zero\", \"one\", \"minus two\", \"7\"]\n[1, 2]\n[\"yes\", \"no\"]\n", Run(source));
  }

  [Fact]
  public void ANoneArm_LeavesTheRestWithTheValueWithoutItsNone()
  {
    const string source = """
      fn first_plus_one(xs: [int]): int {
        xs >> get(0) >> match {
          none { 0 }
          n { n + 1 }
        }
      }

      [[], [4]] >> for xs { xs >> first_plus_one } >> print
      """;

    Assert.Equal("[0, 5]\n", Run(source));
    Assert.Equal("int", TypeOf(source, "n"));
  }

  [Fact]
  public void NestedPatterns_TestTheValuesInside()
  {
    const string source = Shapes + Results + """
      [Ok(Circle(2)), Ok(Empty), Err("bad")] >> for r {
        r >> match {
          Ok(Circle(radius)) { radius }
          Ok(_) { 0 }
          Err(_) { -1 }
        }
      } >> print
      """;

    Assert.Equal("[2, 0, -1]\n", Run(source));
  }

  [Fact]
  public void ArmBodies_SeeLocals_AndJumpOutOfLoopsAndFunctions()
  {
    const string source = Shapes + """
      fn first_circle(shapes: [Shape]): int {
        shapes >> for s {
          s >> match {
            Circle(r) { return r }
            _ { continue }
          }
        }
        -1
      }

      10 -> offset
      [Empty, Rect(1, 1), Circle(7), Circle(8)] -> shapes
      shapes >> first_circle >> print
      shapes >> for s {
        s >> match {
          Rect(w, h) { break w + h + offset }
          _ { 0 }
        }
      } >> print
      """;

    Assert.Equal("7\n[0, 12]\n", Run(source));
  }

  [Fact]
  public void AMatch_IsAValue_ThatCanBeBoundAndPipedOn()
  {
    Assert.Equal("4\n", Run(Shapes + "Circle(2) >> match { Circle(r) { r } _ { 0 } } -> r\nr * 2 >> print"));
    Assert.Equal("2\n", Run(Shapes + "Circle(2) >> match { Circle(r) { r } _ { 0 } } >> string >> print"));
  }

  [Fact]
  public void AnOptionalMatch_IsSkippedForNone()
  {
    const string source = Shapes + """
      none -> mut s: Shape?
      s ?>> match { Circle(r) { r } _ { 0 } } >> print
      Circle(3) => s
      s ?>> match { Circle(r) { r } _ { 0 } } >> print
      """;

    Assert.Equal("none\n3\n", Run(source));
  }

  [Fact]
  public void AValueTheCheckerCouldntType_ThatNoArmFits_StopsTheProgram()
  {
    const string source = Shapes + "none -> mut v\nRect(1, 2) => v\nv >> match { Circle(r) { r } }";
    var (_, diagnostics) = RunWithDiagnostics(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("no arm of the match fits Rect(1, 2)", error.Message);
    Assert.Equal("match", Covered(source, error.Span));
  }

  [Fact]
  public void AGenericEnum_TakesItsTypeArgumentsFromItsValues()
  {
    const string source = Results + """
      Ok(5) -> a
      Err("bad") -> b
      [Ok(1), Err("no")] -> both
      """;

    Assert.Equal("Result[int, unknown]", TypeOf(source, "a"));
    Assert.Equal("Result[unknown, string]", TypeOf(source, "b"));
    Assert.Equal("[Result[int, string]]", TypeOf(source, "both"));
  }

  [Fact]
  public void AGenericEnum_TakesTheRestFromWhereItGoes()
  {
    const string source = Results + """
      fn parse(text: string): Result[int, string] {
        if text == "" { return Err("empty") }
        Ok(text >> int)
      }

      ["", "4"] >> for t {
        t >> parse >> match {
          Ok(n) { n * 2 }
          Err(message) { message >> length }
        }
      } >> print
      Ok(1) -> mut r: Result[int, string]
      Err("x") => r
      """;

    Assert.Equal("[5, 8]\n", Run(source));
    Assert.Equal("Result[int, string]", TypeOf(source, "r"));
  }

  [Fact]
  public void APatternsNames_HaveTheValuesTypes()
  {
    const string source = Results + """
      fn f(r: Result[[int], string]): int {
        r >> match {
          Ok(items) { items >> length }
          Err(message) { message >> length }
        }
      }
      """;

    Assert.Equal("[int]", TypeOf(source, "items"));
    Assert.Equal("string", TypeOf(source, "message"));
  }

  [Fact]
  public void EnumsMayHoldEachOtherAndStructs()
  {
    const string source = """
      struct Point { x: int, y: int }
      enum Tree { Leaf, Node(Tree, int, Tree) }
      enum Place { At(Point), Nowhere }

      fn sum(t: Tree): int {
        t >> match {
          Leaf { 0 }
          Node(left, value, right) { (left >> sum) + value + (right >> sum) }
        }
      }

      Node(Node(Leaf, 1, Leaf), 2, Node(Leaf, 3, Leaf)) >> sum >> print
      At(Point(x: 1, y: 2)) >> print
      """;

    Assert.Equal("6\nAt(Point(x: 1, y: 2))\n", Run(source));
  }

  [Theory]
  [InlineData("Circle(2) >> match { Circle(r) { r } }", "this match doesn't cover Rect(_, _) and Empty "
    + "(add an arm for each, or '_ { … }' for the rest)")]
  [InlineData("Empty >> match { Empty { 0 } Rect(1, _) { 1 } }", "this match doesn't cover Circle(_) and Rect(_, _) "
    + "(add an arm for each, or '_ { … }' for the rest)")]
  [InlineData("Empty >> match { Circle(_) { 0 } Rect(_, _) { 1 } }", "this match doesn't cover Empty "
    + "(add an arm for Empty, or '_ { … }' for the rest)")]
  [InlineData("true >> match { true { 1 } }", "this match doesn't cover false "
    + "(add an arm for false, or '_ { … }' for the rest)")]
  [InlineData("5 >> match { 5 { 1 } }", "this match doesn't cover every int (add a '_ { … }' arm for the rest)")]
  [InlineData("\"a\" >> match { }", "this match doesn't cover every string (add a '_ { … }' arm for the rest)")]
  [InlineData("[1] >> get(0) >> match { 1 { 1 } }",
    "this match doesn't cover none and every int (add a '_ { … }' arm for the rest)")]
  [InlineData("[Empty] >> get(0) >> match { Empty { 1 } }",
    "this match doesn't cover none, Circle(_) and Rect(_, _) (add an arm for each, or '_ { … }' for the rest)")]
  public void AMatch_MustCoverEveryValue(string line, string message)
  {
    var source = Shapes + line;

    Assert.Equal((message, "match"), Error(source));
  }

  [Theory]
  [InlineData("Empty >> match { _ { 0 } }")]
  [InlineData("Empty >> match { s { 0 } }")]
  [InlineData("Empty >> match { Circle(_) { 0 } Rect(w, h) { 1 } Empty { 2 } }")]
  [InlineData("true >> match { false { 0 } true { 1 } }")]
  [InlineData("[1] >> get(0) >> match { none { 0 } n { n } }")]
  public void AMatchThatCoversEveryValue_IsFine(string line)
  {
    Assert.Empty(Errors(Shapes + line + " -> x\nx >> print"));
  }

  [Theory]
  [InlineData("Empty >> match { _ { 0 } Empty { 1 } }", "Empty")]
  [InlineData("Empty >> match { Empty { 0 } Empty { 1 } _ { 2 } }", "Empty")]
  [InlineData("Empty >> match { Circle(r) { r } Circle(_) { 1 } _ { 2 } }", "Circle(_)")]
  [InlineData("5 >> match { 1 { 0 } 1 { 1 } _ { 2 } }", "1")]
  [InlineData("[1] >> get(0) >> match { none { 0 } none { 1 } _ { 2 } }", "none")]
  public void AnArmTheOnesAboveAlreadyCover_IsAWarning(string line, string covered)
  {
    var source = Shapes + line + " -> x\nx >> print";

    Assert.Contains(("this arm is never reached: the arms above already cover what it matches", covered),
      Warnings(source));
  }

  [Fact]
  public void APartlyCoveredCase_StillNeedsAnotherArm()
  {
    Assert.Empty(Warnings(Shapes + "Empty >> match { Circle(1) { 0 } Circle(_) { 1 } _ { 2 } } -> x\nx >> print"));
  }

  [Theory]
  [InlineData("Circle(\"a\") -> c", "expected int, found string", "\"a\"")]
  [InlineData("Rect(1) -> c", "'Rect' takes 2 values, got 1", "Rect(1)")]
  [InlineData("Circle(1, 2) -> c", "'Circle' takes 1 value, got 2", "Circle(1, 2)")]
  [InlineData("Empty(1) -> c", "'Empty' holds no values: write 'Empty'", "Empty(1)")]
  [InlineData("Circle -> c", "'Circle' holds values: create one with Circle(…)", "Circle")]
  [InlineData("Circle(r: 1) -> c", "a case's values have no names: write Circle(value)", "r")]
  [InlineData("Circl(1) -> c", "'Circl' is not defined", "Circl")]
  public void CreatingACase_IsChecked(string line, string message, string covered)
  {
    Assert.Equal((message, covered), Error(Shapes + line + "\nc >> print"));
  }

  [Theory]
  [InlineData("Empty >> match { Circle { 0 } _ { 1 } }", "'Circle' holds 1 value: match it as Circle(_)", "Circle")]
  [InlineData("Empty >> match { Rect(w) { w } _ { 1 } }", "'Rect' holds 2 values, the pattern has 1", "Rect(w)")]
  [InlineData("Empty >> match { Empty(x) { x } _ { 1 } }", "'Empty' holds no values: write 'Empty'", "Empty(x)")]
  [InlineData("Empty >> match { Rect(a, a) { a } _ { 1 } }", "'a' is bound twice in this pattern", "a")]
  [InlineData("Empty >> match { Circle(\"a\") { 0 } _ { 1 } }", "expected int, found string", "\"a\"")]
  [InlineData("Empty >> match { 5 { 0 } _ { 1 } }", "expected Shape, found int", "5")]
  [InlineData("Empty >> match { none { 0 } _ { 1 } }", "expected Shape, found none", "none")]
  [InlineData("5 >> match { Circle(r) { r } _ { 1 } }", "expected int, found Shape", "Circle")]
  [InlineData("Empty >> match { Circl(r) { r } _ { 1 } }", "'Circl' is not a case of any enum", "Circl")]
  public void Patterns_AreChecked(string line, string message, string covered)
  {
    Assert.Equal((message, covered), Error(Shapes + line + " -> x\nx >> print"));
  }

  [Fact]
  public void ArmsOfDifferentTypes_AreAnError_AtTheLaterArm()
  {
    const string source = Shapes + "Empty >> match { Circle(_) { 1 } Rect(_, _) { 2 } Empty { \"none\" } } -> x\nx >> print";
    var error = Assert.Single(Pipeline.Compile(source).Diagnostics);

    Assert.Equal("the arms of a match have different types: int and string", error.Message);
    Assert.Equal("\"none\"", Covered(source, error.Span));
    Assert.Equal("1", Covered(source, Assert.Single(error.RelatedLabels).Span));
  }

  [Fact]
  public void ArmsThatNeverFinish_DontDecideTheType()
  {
    Assert.Equal("int", TypeOf(Shapes + "fn f(s: Shape): int {\n  s >> match { Circle(r) { r } _ { return 0 } } -> n\n  n\n}", "n"));
  }

  [Fact]
  public void ArmsWithNone_MakeTheMatchOptional()
  {
    Assert.Equal("int?", TypeOf(Shapes + "Empty >> match { Circle(r) { r } _ { none } } -> n\nn >> print", "n"));
  }

  [Theory]
  [InlineData("enum shape { A }", "an enum's name starts with a capital letter: 'shape' (write 'Shape')", "shape")]
  [InlineData("enum Shape { circle }", "a case's name starts with a capital letter: 'circle' (write 'Circle')", "circle")]
  [InlineData("enum A { X }\nenum A { Y }", "'A' is already defined", "A")]
  [InlineData("struct A {}\nenum A { Y }", "'A' is already defined", "A")]
  [InlineData("enum A { X }\nenum B { X }", "'X' is already defined", "X")]
  [InlineData("struct X {}\nenum B { X }", "'X' is already defined", "X")]
  [InlineData("enum A { X(Strng) }", "unknown type 'Strng'", "Strng")]
  [InlineData("enum A[T] { X(T) }\nfn f(a: A) {}", "'A' takes 1 type argument: A[T]", "A")]
  public void Declarations_AreChecked(string source, string message, string covered)
  {
    var errors = Errors(source);

    Assert.Contains((message, covered), errors);
  }

  [Theory]
  [InlineData("enum A { Red }\nfn Red() {}", "Red")]
  [InlineData("enum A { Red }\n5 -> Red", "5 -> Red")]
  public void AFunctionOrValue_CantTakeACasesName(string source, string covered)
  {
    Assert.Contains(("'Red' is already defined", covered), Errors(source));
  }

  [Fact]
  public void APatternsNames_WarnWhenUnused()
  {
    Assert.Contains(("'h' is never used", "h"),
      Warnings(Shapes + "Empty >> match { Rect(w, h) { w } _ { 0 } } -> x\nx >> print"));
    Assert.DoesNotContain(Warnings(Shapes + "Empty >> match { Rect(w, _h) { w } _ { 0 } } -> x\nx >> print"),
      w => w.Message.Contains("never used"));
  }

  [Fact]
  public void ABuiltFile_RunsEnumsAndMatches()
  {
    const string source = Shapes + Results + """
      [Ok(Circle(2)), Err("bad"), Ok(Empty)] >> for r {
        r >> match { Ok(Circle(n)) { n } Ok(_) { 0 } Err(_) { -1 } }
      } >> print
      [Rect(1, 2): 1] >> print
      """;
    var built = Pipeline.Build(source, "enums.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal(Run(source), output.ToString());
  }

  [Fact]
  public void TheDisassembly_ShowsTheCases()
  {
    var disassembly = Pipeline.Compile(Shapes + "Circle(2) >> match { Circle(r) { r } _ { 0 } } -> x\nx >> print").Disassembly;

    Assert.Contains("(<case Shape.Circle>)", disassembly);
    Assert.Contains("MakeVariant     size 1", disassembly);
    Assert.Contains("IsCase", disassembly);
    Assert.Contains("GetCaseValue    value 0", disassembly);
  }

  [Fact]
  public void AMatch_IsTracedAsAStage()
  {
    var trace = new StringWriter { NewLine = "\n" };
    Pipeline.Run(Shapes + "Circle(2) >> match { Circle(r) { r } _ { 0 } } -> x\nx >> print", new StringWriter(), trace,
      trace: true);

    Assert.Matches(@"2:14 +>> match +2\n", trace.ToString());
  }

  [Fact]
  public void TheVerifier_RefusesIsCaseOnAnythingButACase()
  {
    var chunk = new Chunk { GlobalCount = Builtins.Functions.Count };
    chunk.AddConstant(Value.String("Circle"));
    chunk.Add(OpCode.IsCase, new Span(new Position(0, 1, 1), new Position(0, 1, 1)));

    Assert.False(ChunkReader.TryRead(ChunkWriter.Write(chunk, "x.fors"), out _, out _, out var error));
    Assert.Equal("the file is damaged", error);
  }
}

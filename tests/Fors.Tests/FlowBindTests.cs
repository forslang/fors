using Fors.Syntax;

namespace Fors.Tests;

// Binding in the middle of a flow: a line such as
// line >> trim -> clean >> split(",") -> parts names a stage and goes on.
// The parser splits it into ordinary statements, the later ones reading the
// bound name, so the compiler sees nothing new.
public class FlowBindTests
{
  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) Parse(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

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

  // The tree

  [Theory]
  [InlineData("a -> x >> f", "(-> a x)\n(call f x)")]
  [InlineData("a >> f -> x >> g(1) -> y", "(-> (call f a) x)\n(-> (call g x 1) y)")]
  [InlineData("a -> mut x >> f -> y", "(-> a mut x)\n(-> (call f x) y)")]
  [InlineData("a -> x >> f -> mut y", "(-> a x)\n(-> (call f x) mut y)")]
  [InlineData("a => x >> f", "(=> a x)\n(call f x)")]
  [InlineData("a => x >> f => y", "(=> a x)\n(=> (call f x) y)")]
  [InlineData("a -> x >> f => y", "(-> a x)\n(=> (call f x) y)")]
  [InlineData("a -> x >> f >> g -> y", "(-> a x)\n(-> (call g (call f x)) y)")]
  [InlineData("a -> x >> f -> y >> g -> z", "(-> a x)\n(-> (call f x) y)\n(-> (call g y) z)")]
  [InlineData("a -> x >> m.f", "(-> a x)\n(call (. m f) x)")]
  [InlineData("a -> x >> for i { i }", "(-> a x)\n(for i x (block i))")]
  [InlineData("a -> x >> then y { y }", "(-> a x)\n(then y x (block y))")]
  public void BindInAFlow_SplitsIntoStatements(string source, string expected)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal(expected, tree);
  }

  // Without a >> after it, a bind ends its statement as before.
  [Theory]
  [InlineData("a -> x", "(-> a x)")]
  [InlineData("a -> mut x", "(-> a mut x)")]
  [InlineData("a => x", "(=> a x)")]
  [InlineData("a -> x\nb >> f", "(-> a x)\n(call f b)")]
  [InlineData("a", "a")]
  public void BindWithoutAPipe_IsOneStatement(string source, string expected)
  {
    Assert.Equal(expected, Parse(source).Tree);
  }

  // A line starting with >> continues the one above, so a flow can name a
  // stage and go on below it.
  [Theory]
  [InlineData("a -> x\n  >> f -> y")]
  [InlineData("a -> x\n\n  >> f -> y")]
  [InlineData("a -> x\n  # a comment\n  >> f -> y")]
  [InlineData("a -> x\r\n  >> f -> y")]
  public void TheNextStage_CanBeOnTheNextLine(string source)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal("(-> a x)\n(-> (call f x) y)", tree);
  }

  [Fact]
  public void BindInABlock_StaysInTheBlock()
  {
    Assert.Equal("(block (-> a x) (call f x))", Parse("{ a -> x >> f }").Tree);
  }

  // Spans: the made-up read of the name sits on the name as written.

  [Fact]
  public void Spans_ShowWhereEachStatementCameFrom()
  {
    const string source = "a >> f -> x >> g(1) -> y";
    var statements = Pipeline.Parse(source).Program.Statements;

    var first = Assert.IsType<BindStatement>(statements[0]);
    var second = Assert.IsType<BindStatement>(statements[1]);
    var call = Assert.IsType<CallExpression>(second.Value);
    var read = Assert.IsType<NameExpression>(call.Arguments[0]);

    Assert.Equal("a >> f -> x", Covered(source, first.Span));
    Assert.Equal("x >> g(1) -> y", Covered(source, second.Span));
    Assert.Equal("x >> g(1)", Covered(source, call.Span));
    Assert.Equal("x", Covered(source, read.Span));
    Assert.Equal(10, read.Span.Start.Index);
  }

  [Fact]
  public void AnExpressionStatementAfterABind_SpansFromTheName()
  {
    const string source = "a -> x >> f";
    var statement = Assert.IsType<ExpressionStatement>(Pipeline.Parse(source).Program.Statements[1]);

    Assert.Equal("x >> f", Covered(source, statement.Span));
  }

  // Errors

  // After a bind only pipe stages may follow: anything looser is left over.
  [Theory]
  [InlineData("a -> x >> f == 3", "==")]
  [InlineData("a -> x >> f + 1", "+")]
  [InlineData("a -> x >> f && b", "&&")]
  [InlineData("a -> x -> y", "->")]
  [InlineData("a -> x => y", "=>")]
  [InlineData("a -> x y", "y")]
  public void AnythingButAPipeAfterABind_IsLeftOver(string source, string found)
  {
    var (_, diagnostics) = Parse(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("expected end of line", error.Message);
    Assert.Equal(found, Covered(source, error.Span));
  }

  [Theory]
  [InlineData("a -> x >>", "expected an expression", "(-> a x)\n(error)")]
  [InlineData("a -> >> f", "expected identifier after '->'", "(-> a <missing>)")]
  [InlineData("a -> mut >> f", "expected identifier after '->'", "(-> a mut <missing>)")]
  [InlineData("a => >> f", "expected identifier after '=>'", "(=> a <missing>)")]
  public void ABrokenStage_GivesOneError(string source, string message, string tree)
  {
    var (actualTree, diagnostics) = Parse(source);

    Assert.Equal(message, Assert.Single(diagnostics).Message);
    Assert.Equal(tree, actualTree);
  }

  [Fact]
  public void AfterABrokenFlow_TheNextLineStillParses()
  {
    var (tree, diagnostics) = Parse("a -> >> f\nb >> g");

    Assert.Single(diagnostics);
    Assert.EndsWith("(call g b)", tree);
  }

  // Running

  [Theory]
  [InlineData("5 -> x >> print", "5\n")]
  [InlineData("5 -> x >> print\nx >> print", "5\n5\n")]
  [InlineData("5 -> x >> string -> s\ns >> print\nx >> print", "5\n5\n")]
  [InlineData("5 -> mut x >> string -> s\nx + 1 => x\nx >> print\ns >> print", "6\n5\n")]
  [InlineData("0 -> mut c\n5 => c >> print\nc >> print", "5\n5\n")]
  [InlineData("1 -> x >> string -> x\nx ++ \"!\" >> print", "1!\n")]
  [InlineData("[1, 2] -> xs >> length -> n\nxs >> push(n) >> print", "[1, 2, 2]\n")]
  [InlineData("[3, 4] -> xs >> for v { v * 2 } -> ys\nxs ++ ys >> print", "[3, 4, 6, 8]\n")]
  [InlineData("4 -> x >> then y { x + y } >> print", "8\n")]
  public void BindInAFlow_Runs(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void TheExampleFromThePlan_Runs()
  {
    const string source = """
      use std.strings.{trim, split}
      "  a,b  " >> trim -> clean >> split(",") -> parts
      clean >> print
      parts >> print
      """;

    Assert.Equal("a,b\n[\"a\", \"b\"]\n", Run(source));
  }

  [Fact]
  public void AFlowOverSeveralLines_Runs()
  {
    const string source = """
      use std.strings.{trim, split}
      "  a,b  " >> trim -> clean
        >> split(",") -> parts
        >> length -> count
      count >> print
      """;

    Assert.Equal("2\n", Run(source));
  }

  // In a block the names are locals, and the block's value is the last stage.
  [Theory]
  [InlineData("{ 5 -> x >> string } >> print", "5\n")]
  [InlineData("{ 5 -> x >> string -> s\nx } >> print", "5\n")]
  [InlineData("if true { 1 -> x >> string } else { \"no\" } >> print", "1\n")]
  public void BindInAFlow_InABlock(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void BindInAFlow_InAFunction()
  {
    const string source = """
      fn f(n: int): string {
        n + 1 -> m >> string -> s
        s ++ "/" ++ (m >> string)
      }
      1 >> f >> print
      """;

    Assert.Equal("2/2\n", Run(source));
  }

  [Fact]
  public void BindInAFlow_InALoop()
  {
    const string source = """
      1..=3 >> for n {
        n * n -> square >> string -> text
        text ++ "=" ++ (square >> string)
      } >> print
      """;

    Assert.Equal("[\"1=1\", \"4=4\", \"9=9\"]\n", Run(source));
  }

  // The bind runs before the next stage, so that stage's function may read
  // the global, while the first stage still runs before the bind.
  [Fact]
  public void AFunctionInALaterStage_SeesTheBoundGlobal()
  {
    const string source = """
      fn add_x(n: int): int { n + x }
      1 -> x >> add_x >> print
      """;

    Assert.Equal("2\n", Run(source));
  }

  [Fact]
  public void AFunctionInTheFirstStage_MayNotReadTheGlobal()
  {
    const string source = """
      fn read_x(): int { x }
      read_x() -> x >> print
      """;

    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.Equal("'read_x' uses 'x', which is bound on line 2", error.Message);
  }

  [Fact]
  public void AssigningToAnImmutableName_IsAnError()
  {
    var error = Assert.Single(RunWithDiagnostics("1 -> x\n2 => x >> print").Diagnostics);

    Assert.Equal("'x' is not mutable", error.Message);
  }

  // Both are true: the assignment and the stage after it each name x.
  [Fact]
  public void AssigningToAnUndefinedName_ReportsTheStageToo()
  {
    var (_, diagnostics) = RunWithDiagnostics("1 => x >> print");

    Assert.Equal(2, diagnostics.Count);
    Assert.All(diagnostics, d => Assert.Equal("'x' is not defined", d.Message));
  }

  // A runtime error in a later stage underlines that stage, from the name.
  [Fact]
  public void ARuntimeErrorInALaterStage_PointsAtIt()
  {
    // The checker can't type a mut variable that starts as none, so the
    // wrong kind is only found when the stage runs.
    const string source = "none -> mut v\n5 => v\nv -> x >> std.strings.chars";

    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.Equal("expected string, found int", error.Message);
    Assert.Equal("x >> std.strings.chars", Covered(source, error.Span));
  }

  [Fact]
  public void ABuiltFile_RunsTheSame()
  {
    const string source = """
      5 -> x >> string -> s
      s >> print
      """;
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(Pipeline.Build(source, "test.fors").Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("5\n", output.ToString());
  }
}

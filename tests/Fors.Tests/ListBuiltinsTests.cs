namespace Fors.Tests;

// The built-ins that work on lists, run as whole programs. Lists are
// values: push returns a new list and never changes the one passed in, so
// a program grows a list by assigning the result back with =>.
public class ListBuiltinsTests
{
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

  private static Diagnostic RunError(string source) =>
    Assert.Single(RunWithDiagnostics(source).Diagnostics);

  [Theory]
  [InlineData("[] >> push(1) >> print", "[1]\n")]
  [InlineData("[1, 2] >> push(3) >> print", "[1, 2, 3]\n")]
  [InlineData("push([1], 2) >> print", "[1, 2]\n")]
  [InlineData("[1] >> push(2) >> push(3) >> print", "[1, 2, 3]\n")]
  [InlineData("[\"a\"] >> push(\"b\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("[1] >> push(none) >> print", "[1, none]\n")]
  [InlineData("[1] >> push(\"two\") >> print", "[1, \"two\"]\n")]
  [InlineData("[] >> push([]) >> print", "[[]]\n")]
  [InlineData("[[1]] >> push([2, 3]) >> print", "[[1], [2, 3]]\n")]
  [InlineData("[] >> push(1..3) >> print", "[1..3]\n")]
  [InlineData("[1, 2] >> push(3) >> length >> print", "3\n")]
  [InlineData("[1, 2] >> push(3) >> get(2) >> print", "3\n")]
  public void Push_AddsTheItemAtTheEnd(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // The list pushed onto never changes, wherever else it is held.
  [Fact]
  public void Push_LeavesTheOriginalListAlone()
  {
    const string source = """
      [1, 2] -> xs
      xs >> push(3) -> ys
      xs >> print
      ys >> print
      """;

    Assert.Equal("[1, 2]\n[1, 2, 3]\n", Run(source));
  }

  [Fact]
  public void PushAndAssign_DoesNotChangeACopy()
  {
    const string source = """
      [1] -> mut xs
      xs -> copy
      xs >> push(2) => xs
      xs >> print
      copy >> print
      """;

    Assert.Equal("[1, 2]\n[1]\n", Run(source));
  }

  // Two pushes onto the same list give two independent lists.
  [Fact]
  public void TwoPushesOntoOneList_AreIndependent()
  {
    const string source = """
      [0] -> base
      base >> push(1) -> a
      base >> push(2) -> b
      a >> print
      b >> print
      base >> print
      """;

    Assert.Equal("[0, 1]\n[0, 2]\n[0]\n", Run(source));
  }

  [Fact]
  public void Push_GrowsAListInAWhileLoop()
  {
    const string source = """
      [] -> mut squares
      1 -> mut i
      while i <= 5 {
        squares >> push(i * i) => squares
        i + 1 => i
      }
      squares >> print
      """;

    Assert.Equal("[1, 4, 9, 16, 25]\n", Run(source));
  }

  // Inside a for, the outer list grows while the for collects its own.
  [Fact]
  public void Push_InsideAFor()
  {
    const string source = """
      [] -> mut evens
      1..=6 >> for n {
        if n % 2 == 0 { evens >> push(n) => evens }
      } -> collected
      evens >> print
      collected >> print
      """;

    Assert.Equal("[2, 4, 6]\n[]\n", Run(source));
  }

  [Fact]
  public void Push_InAFunction()
  {
    const string source = """
      fn twice(xs: [int], x: int): [int] {
        xs >> push(x) >> push(x)
      }
      [1] >> twice(2) >> print
      """;

    Assert.Equal("[1, 2, 2]\n", Run(source));
  }

  [Fact]
  public void Push_ManyItems()
  {
    const string source = """
      [] -> mut xs
      0..2000 >> for i { xs >> push(i) => xs }
      xs >> length >> print
      xs >> get(1999) >> print
      """;

    Assert.Equal("2000\n1999\n", Run(source));
  }

  [Theory]
  [InlineData("(1..3) >> push(4)", "expected list, found range")]
  [InlineData("\"ab\" >> push(\"c\")", "expected list, found string")]
  [InlineData("none >> push(1)", "expected list, found none")]
  [InlineData("5 >> push(1)", "expected list, found int")]
  [InlineData("[1] >> push", "'push' takes 2 arguments, got 1")]
  [InlineData("[1] >> push(2, 3)", "'push' takes 2 arguments, got 3")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void Push_IsAValue()
  {
    Assert.Equal("<native fn push>\n", Run("push >> print"));
    Assert.Equal("[1, 2]\n", Run("push -> add\n[1] >> add(2) >> print"));
  }
}

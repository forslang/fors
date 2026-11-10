using Fors.Checking;

namespace Fors.Tests;

// `return x` leaves a function early with a value, and a bare `return` with
// none. Inside a for or then it leaves the function around them, since those
// are inline blocks. It has the never type, like break and continue.
public class ReturnTests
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

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static Diagnostic[] Check(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new TypeChecker(parsed.Program, Pipeline.NativeDeclarations, diagnostics).Check();
    return [.. diagnostics];
  }

  // Parsing

  [Theory]
  [InlineData("fn f(): int { return 1 }", "(fn f () int (block (return 1)))")]
  [InlineData("fn f() { return }", "(fn f () none (block (return)))")]
  [InlineData("fn f(): int { return 1 + 2 * 3 }", "(fn f () int (block (return (+ 1 (* 2 3)))))")]
  [InlineData("fn f(): [int] { return [1] >> push(2) }", "(fn f () [int] (block (return (call push (list 1) 2))))")]
  [InlineData("fn f() {\n  return\n  1\n}", "(fn f () none (block (return) 1))")]
  public void Return_Parses(string source, string expected)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(expected, Fors.Syntax.Printer.Print(parsed.Program).Trim());
  }

  [Theory]
  [InlineData("fn f() { return -> x }", "expected end of line", "->")]
  [InlineData("fn f() { return => x }", "expected end of line", "=>")]
  public void AnArrowAfterReturn_IsLeftOver(string source, string message, string covered)
  {
    var error = Assert.Single(Pipeline.Parse(source).Diagnostics);

    Assert.Equal((message, covered), (error.Message, source[error.Span.Start.Index..error.Span.End.Index]));
  }

  [Fact]
  public void Return_IsAKeyword()
  {
    Assert.Contains("return", Pipeline.Keywords);
    Assert.NotEmpty(Pipeline.Parse("1 -> return").Diagnostics);
  }

  // Running

  [Fact]
  public void Return_LeavesTheFunctionWithItsValue()
  {
    const string source = """
      fn sign(n: int): string {
        if n < 0 { return "negative" }
        if n == 0 { return "zero" }
        "positive"
      }
      -5 >> sign >> print
      0 >> sign >> print
      7 >> sign >> print
      """;

    Assert.Equal("negative\nzero\npositive\n", Run(source));
  }

  [Fact]
  public void CodeAfterReturn_DoesntRun()
  {
    const string source = """
      fn f(): int {
        "before" >> print
        return 1
        "after" >> print
        2
      }
      f() >> print
      """;

    Assert.Equal("before\n1\n", Run(source));
  }

  // From inside a for, it leaves the function, not just the loop: the
  // search case.
  [Fact]
  public void ReturnInsideAFor_LeavesTheFunction()
  {
    const string source = """
      fn index_of(items: [string], target: string): int {
        0..(items >> length) >> for i {
          if (items >> get(i)) == target { return i }
        }
        -1
      }
      ["a", "b", "c"] >> index_of("b") >> print
      ["a", "b", "c"] >> index_of("z") >> print
      """;

    Assert.Equal("1\n-1\n", Run(source));
  }

  [Fact]
  public void ReturnInsideNestedLoopsAndThen_LeavesTheFunction()
  {
    const string source = """
      fn find(grid: [[int]], target: int): [int] {
        0..(grid >> length) >> for y {
          grid >> get(y) ?? [] >> then row {
            0..(row >> length) >> for x {
              if (row >> get(x)) == target { return [x, y] }
            }
          }
        }
        []
      }
      [[1, 2], [3, 4]] >> find(4) >> print
      [[1, 2], [3, 4]] >> find(9) >> print
      """;

    Assert.Equal("[1, 1]\n[]\n", Run(source));
  }

  // Leaving a loop early many times over must not leave values behind on
  // the stack.
  [Fact]
  public void ReturningFromLoops_KeepsTheStackBalanced()
  {
    const string source = """
      fn first_even(items: [int]): int {
        items >> for n {
          10 -> local
          if n % 2 == 0 { return n + local - 10 }
        }
        0
      }
      0 -> mut total
      0 -> mut i
      while i < 100000 {
        total + ([1, 3, 4, 5] >> first_even) => total
        i + 1 => i
      }
      total >> print
      """;

    Assert.Equal("400000\n", Run(source));
  }

  [Fact]
  public void ABareReturn_GivesNone()
  {
    const string source = """
      fn greet(name: string) {
        if name == "" { return }
        "hi " ++ name >> print
      }
      greet("") >> print
      greet("Sebastian") >> print
      """;

    Assert.Equal("none\nhi Sebastian\nnone\n", Run(source));
  }

  // In a function that returns none, a value given to return is dropped,
  // as the body's last value is; the type checker reports a known one.
  [Fact]
  public void ReturnWithAnUntypedValue_InANoneFunction_GivesNone()
  {
    Assert.Equal("none\n", Run("none -> mut v\nfn f() { return v }\nf() >> print"));
  }

  [Fact]
  public void Return_WorksInRecursion()
  {
    const string source = """
      fn fib(n: int): int {
        if n < 2 { return n }
        fib(n - 1) + fib(n - 2)
      }
      20 >> fib >> print
      """;

    Assert.Equal("6765\n", Run(source));
  }

  [Fact]
  public void Return_WorksFromABuiltFile()
  {
    var built = Pipeline.Build("fn f(n: int): int { if n > 0 { return n } \n0 }\n5 >> f >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("5\n", output.ToString());
  }

  // Errors

  [Theory]
  [InlineData("return 1", "return 1")]
  [InlineData("return", "return")]
  [InlineData("[1] >> for x { return x }", "return x")]
  [InlineData("5 >> then n { return n }", "return n")]
  [InlineData("if true { return }", "return")]
  public void ReturnAtTheTopLevel_IsAnError(string source, string covered)
  {
    Assert.Equal(("'return' must be inside a function", covered), Error(source));
  }

  // The value must fit the function's return type.
  [Theory]
  [InlineData("fn f(): int { return \"a\" }", "expected int, found string", "\"a\"")]
  [InlineData("fn f(): int { return }", "expected int, found none", "return")]
  [InlineData("fn f() { return 5 }", "expected none, found int", "5")]
  [InlineData("fn f(): none { return 5 }", "expected none, found int", "5")]
  [InlineData("fn f(): [int] { [1] >> for x { return [\"a\"] } }", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("fn f[T](x: T): T { return 1 }", "expected T, found int", "1")]
  public void AValueThatDoesntFit_IsATypeError(string source, string message, string covered)
  {
    var error = Assert.Single(Check(source));

    Assert.Equal((message, covered), (error.Message, source[error.Span.Start.Index..error.Span.End.Index]));
  }

  [Theory]
  [InlineData("fn f(): int { return 1 }")]
  [InlineData("fn f() { return }")]
  [InlineData("fn f(): none { return none }")]
  [InlineData("fn f[T](x: T): T { return x }")]
  [InlineData("none -> mut v\nfn f(): int { return v }")]
  public void AValueThatFits_IsClean(string source)
  {
    Assert.Empty(Check(source));
  }

  // It never finishes, so a branch ending in return takes the other's type.
  [Theory]
  [InlineData("fn f(n: int): int { if n < 0 { return 0 } else { n } + 1 }")]
  [InlineData("fn f(xs: [int]): [int] { xs >> for x { if x < 0 { return [] } else { x * 2 } } }")]
  public void Return_HasTheNeverType(string source)
  {
    Assert.Empty(Check(source));
  }

  [Fact]
  public void Return_HasTheNeverType_SoAMismatchStillShows()
  {
    var error = Assert.Single(Check("fn f(n: int): int { (if n < 0 { return 0 } else { n }) ++ \"a\" }"));

    Assert.Equal("expected string or list, found int", error.Message);
  }
}

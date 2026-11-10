namespace Fors.Tests;

// Lambdas, `fn(x: int): int { … }` as a value. A lambda copies the values
// of the locals it uses from around it when it is created (by value, as
// Java's lambdas do), so using a mutable one, or changing one, is an error;
// globals are read when it runs, as in a declared function.
public class LambdaTests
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

  // Without captures

  [Theory]
  [InlineData("fn(x: int): int { x * 2 }(21)", "42")]
  [InlineData("fn(): string { \"hi\" }()", "hi")]
  [InlineData("fn(a: int, b: int): int { a - b }(5, 3)", "2")]
  [InlineData("[1, 2, 3] >> std.lists.map(fn(x: int): int { x * x })", "[1, 4, 9]")]
  [InlineData("[1, 2, 3, 4] >> std.lists.filter(fn(x: int): bool { x > 2 })", "[3, 4]")]
  [InlineData("[\"a\", \"\"] >> std.lists.any(fn(s: string): bool { s == \"\" })", "true")]
  [InlineData("fn(x: int) { x }(1)", "1")]
  [InlineData("fn(x: int): none { x }(1)", "none")]
  public void ALambda_RunsLikeAFunction(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void ALambda_CanBeBoundAndPassedAround()
  {
    const string source = """
      fn(s: string) { "hi " ++ s >> print } -> greet
      greet("you")
      fn twice(run: fn(int): int, x: int): int { x >> run >> run }
      twice(fn(x: int): int { x + 10 }, 1) >> print
      [fn(x: int): int { x + 1 }, fn(x: int): int { x * 10 }] >> for f { f(5) } >> print
      """;

    Assert.Equal("hi you\n21\n[6, 50]\n", Run(source));
  }

  [Fact]
  public void ALambda_PrintsAsOne()
  {
    Assert.Equal("<fn lambda>\n", Run("fn(x: int): int { x } >> print"));
  }

  // Captures

  [Fact]
  public void ALambda_CopiesAParameterFromAroundIt()
  {
    const string source = """
      fn scale(xs: [int], k: int): [int] {
        xs >> std.lists.map(fn(x: int): int { x * k })
      }
      [1, 2] >> scale(10) >> print
      """;

    Assert.Equal("[10, 20]\n", Run(source));
  }

  [Fact]
  public void AReturnedLambda_KeepsWhatItCopied()
  {
    const string source = """
      fn adder(n: int): fn(int): int {
        fn(x: int): int { x + n }
      }
      adder(5) -> add5
      adder(100) -> add100
      add5(1) >> print
      add100(1) >> print
      add5(2) >> print
      """;

    Assert.Equal("6\n101\n7\n", Run(source));
  }

  [Theory]
  [InlineData("[1, 2] >> for i { fn(): int { i * 10 } } >> for f { f() }", "[10, 20]")]
  [InlineData("5 >> then n { fn(x: int): int { x + n } } >> then f { f(1) }", "6")]
  [InlineData("{ \"a\" -> s\n  fn(t: string): string { s ++ t } }(\"b\")", "ab")]
  [InlineData("{ [1, 2] -> xs\n  fn(): int { xs >> length } }()", "2")]
  public void ALambda_CopiesLocalsOfEveryKind(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  // The copy is taken when the lambda is created: a later bind of the
  // same name is a new local the lambda never sees.
  [Fact]
  public void TheCopy_IsTakenWhenTheLambdaIsCreated()
  {
    const string source = """
      {
        1 -> k
        fn(): int { k } -> f
        2 -> k
        [f(), k]
      } >> print
      """;

    Assert.Equal("[1, 2]\n", Run(source));
  }

  // Lambdas inside lambdas copy through every level.
  [Fact]
  public void NestedLambdas_CopyThroughEveryLevel()
  {
    const string source = """
      fn nest(a: int): int {
        fn(b: int): int { fn(c: int): int { a + b + c }(1) }(10)
      }
      nest(100) >> print
      fn make(a: int): fn(int): fn(int): int {
        fn(b: int): fn(int): int { fn(c: int): int { a * 100 + b * 10 + c } }
      }
      make(1)(2)(3) >> print
      """;

    Assert.Equal("111\n123\n", Run(source));
  }

  // A local used twice is copied once.
  [Fact]
  public void ALocalUsedTwice_IsCopiedOnce()
  {
    var disassembly = Pipeline.Compile("{ 3 -> k\n  fn(): int { k * k } }").Disassembly;

    Assert.Contains("MakeClosure     captures 1", disassembly);
    Assert.Equal(2, disassembly.Split("GetCapture      capture 0").Length - 1);
  }

  [Fact]
  public void ALambdaWithoutCaptures_IsAConstant()
  {
    var disassembly = Pipeline.Compile("fn(x: int): int { x } -> f").Disassembly;

    Assert.Contains("(<fn lambda>)", disassembly);
    Assert.Contains("== lambda ==", disassembly);
    Assert.DoesNotContain("MakeClosure", disassembly);
  }

  // Globals aren't copied: they are read when the lambda runs, so a mut
  // global's later value is seen, as in a declared function.
  [Fact]
  public void AGlobal_IsReadWhenTheLambdaRuns()
  {
    Assert.Equal("5\n", Run("0 -> mut g\nfn(): int { g } -> f\n5 => g\nf() >> print"));
  }

  // Two lambdas from one expression are two functions.
  [Fact]
  public void EachLambda_IsItsOwnFunction()
  {
    const string source = """
      [1, 2] >> for i { fn(): int { i } } -> fs
      ((fs >> get(0)) == (fs >> get(1))) >> print
      ((fs >> get(0)) == (fs >> get(0))) >> print
      """;

    Assert.Equal("false\ntrue\n", Run(source));
  }

  // return inside a lambda leaves the lambda.
  [Fact]
  public void ReturnInsideALambda_LeavesTheLambda()
  {
    const string source = """
      fn(x: int): string {
        if x < 0 { return "negative" }
        "fine"
      } -> check
      [-1, 1] >> std.lists.map(check) >> print
      """;

    Assert.Equal("[\"negative\", \"fine\"]\n", Run(source));
  }

  [Fact]
  public void ALambda_RunsFromABuiltFile()
  {
    const string source = "fn adder(n: int): fn(int): int { fn(x: int): int { x + n } }\nadder(2)(3) >> print";
    var built = Pipeline.Build(source, "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("5\n", output.ToString());
  }

  // Making many closures in a loop keeps the stack balanced.
  [Fact]
  public void ManyClosures_KeepTheStackBalanced()
  {
    const string source = """
      0 -> mut total
      0..10000 >> for i {
        fn(x: int): int { x + i } -> f
        f(0) + total => total
      }
      total >> print
      """;

    Assert.Equal("49995000\n", Run(source));
  }

  // Errors

  [Theory]
  [InlineData("fn f(): fn(): int {\n  0 -> mut n\n  fn(): int { n }\n}", "n")]
  [InlineData("{ 0 -> mut n\n  fn(): int { n } }", "n")]
  [InlineData("fn f(): fn(): fn(): int {\n  0 -> mut n\n  fn(): fn(): int { fn(): int { n } }\n}", "n")]
  public void UsingAMutableLocal_IsAnError(string source, string covered)
  {
    Assert.Equal(
      ($"a lambda can't use the mutable 'n' (it copies the values it uses, so it wouldn't see changes)", covered),
      Error(source));
  }

  [Theory]
  [InlineData("fn f(k: int): fn() {\n  fn() { 1 => k }\n}", "1 => k")]
  [InlineData("{ 0 -> mut n\n  fn() { 1 => n } }", "1 => n")]
  public void ChangingALocalFromAround_IsAnError(string source, string covered)
  {
    var (message, actual) = Error(source);

    Assert.Equal(covered, actual);
    Assert.Matches("^a lambda can't change '[kn]', which belongs outside it$", message);
  }

  // A lambda's own locals and parameters are its own: they may be mut, and
  // shadow a name from around it.
  [Fact]
  public void ALambdasOwnLocals_MayBeMutable()
  {
    const string source = """
      fn sum_to(n: int): int {
        0 -> mut total
        fn(limit: int): int {
          0 -> mut total
          0..=limit >> for i { total + i => total }
          total
        }(n)
      }
      4 >> sum_to >> print
      """;

    Assert.Equal("10\n", Run(source));
  }

  [Theory]
  [InlineData("[1] >> for x { fn() { break } }", "'break' must be inside a loop", "break")]
  [InlineData("[1] >> for x { fn() { continue } }", "'continue' must be inside a loop", "continue")]
  public void ALoopAround_IsNotTheLambdas(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  // At the top level, creating a lambda counts as using what it reaches.
  [Fact]
  public void UseBeforeBind_FollowsALambda()
  {
    const string source = "fn later(): int { limit }\nfn(): int { later() } -> f\n1 -> limit";

    Assert.Equal(("'later' uses 'limit', which is bound on line 3", "fn(): int { later() }"), Error(source));
  }

  [Fact]
  public void AGlobalBoundLater_IsNotDefinedInALambda()
  {
    Assert.Equal(("'limit' is not defined", "limit"), Error("fn(): int { limit } -> f\n1 -> limit"));
  }

  [Theory]
  [InlineData("[1] >> std.lists.map(fn(s: string): int { 1 })", "expected fn(int): int, found fn(string): int",
    "fn(s: string): int { 1 }")]
  [InlineData("(fn(x: int): string { \"a\" }(1)) + 1", "expected int, found string", "(fn(x: int): string { \"a\" }(1))")]
  public void Lambdas_AreTypeChecked(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  [Fact]
  public void AWrongArgumentCount_IsARuntimeErrorThroughAnUntypedValue()
  {
    Assert.Equal("'lambda' takes 1 argument, got 2",
      Error("none -> mut f\nfn(x: int): int { x } => f\nf(1, 2)").Message);
  }
}

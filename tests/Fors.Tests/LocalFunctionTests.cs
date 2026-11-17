namespace Fors.Tests;

// A fn inside a block is a local function: seen from its declaration to the
// end of the block, able to call itself, copying the locals around it that
// it uses as a lambda does.
public class LocalFunctionTests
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

  [Fact]
  public void ALocalFunction_CallsItself()
  {
    const string code = """
      fn fib_list(n: int): [int] {
        fn fib(k: int): int { if k < 2 { k } else { fib(k - 1) + fib(k - 2) } }
        0..n >> for i { fib(i) }
      }
      10 >> fib_list >> print
      """;

    Assert.Equal("[0, 1, 1, 2, 3, 5, 8, 13, 21, 34]\n", Run(code));
  }

  // The usual search: a helper over the grid, using what the function
  // around it was given, and a sibling helper.
  [Fact]
  public void ASearch_UsesTheLocalsAroundIt()
  {
    const string code = """
      fn count_reachable(walls: Set[(int, int)], size: int, start: (int, int)): int {
        fn open(p: (int, int)): bool {
          p -> (x, y)
          x >= 0 && y >= 0 && x < size && y < size && !(walls >> has(p))
        }
        fn walk(p: (int, int), seen: Set[(int, int)]): Set[(int, int)] {
          if !(p >> open) || seen >> has(p) { return seen }
          p -> (x, y)
          seen >> push(p) -> mut now
          [(x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)] >> for n { walk(n, now) => now }
          now
        }
        walk(start, Set([])) >> length
      }
      count_reachable(Set([(1, 1)]), 3, (0, 0)) >> print
      count_reachable(Set([(1, 0), (0, 1)]), 3, (0, 0)) >> print
      """;

    Assert.Equal("8\n1\n", Run(code));
  }

  [Theory]
  // passed as a value and called through a lambda inside it
  [InlineData("fn f(k: int): int {\n  fn add(x: int): int { x + k }\n  [1, 2] >> std.lists.map(add) >> std.lists.sum\n}\nf(10) >> print", "23")]
  [InlineData("fn f(): [int] {\n  fn down(n: int): [int] { if n == 0 { [] } else { [n] ++ ([n - 1] >> std.lists.flat_map(fn(m) { down(m) })) } }\n  down(3)\n}\nf() >> print", "[3, 2, 1]")]
  // inside a block at the top level, and inside a loop's body
  [InlineData("{\n  fn sq(n: int): int { n * n }\n  sq(4) >> print\n}", "16")]
  [InlineData("[1, 2] >> for x {\n  fn twice(n: int): int { n * 2 }\n  x >> twice\n} >> print", "[2, 4]")]
  // its own return leaves only it
  [InlineData("fn f(): int {\n  fn g(): int {\n    return 5\n  }\n  g() + 1\n}\nf() >> print", "6")]
  // generic, and using the traits of the function around it
  [InlineData("fn f[T](xs: [T]): [T] {\n  fn both[U](x: U): [U] { [x, x] }\n  xs >> std.lists.flat_map(both)\n}\n[1, 2] >> f >> print", "[1, 1, 2, 2]")]
  [InlineData("fn biggest[T: Ordered](xs: [T]): T? {\n  fn better(a: T, b: T): T { if a > b { a } else { b } }\n  xs >> std.lists.first ?>> better(xs >> last ?? return none)\n}\n[3, 9] >> biggest >> print", "9")]
  public void LocalFunctions_Run(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(code));
  }

  [Theory]
  [InlineData("fn f(): int {\n  0 -> mut n\n  fn g(): int { n }\n  g()\n}", "'g' can't use the mutable 'n'", "n")]
  [InlineData("fn f(): int {\n  0 -> n\n  fn g() { 1 => n }\n  n\n}", "'g' can't change 'n', which belongs outside it", "1 => n")]
  [InlineData("fn f(): int {\n  g()\n  fn g(): int { 1 }\n  g()\n}", "'g' is not defined", "g")]
  [InlineData("fn f() {\n  [1] >> for x {\n    fn g() { break }\n  } -> _xs\n}", "'break' must be inside a loop", "break")]
  [InlineData("fn f() {\n  fn g(): int { \"a\" }\n  g() -> _x\n}", "expected int, found string", "\"a\"")]
  [InlineData("fn f() {\n  pub fn g() {}\n}", "'pub' only goes on a module's top-level names", "pub")]
  public void Mistakes_AreReported(string code, string message, string covered)
  {
    var (actualMessage, actualCovered) = Error(code + "\nf() -> _r");

    Assert.Equal((message, covered), (actualMessage, actualCovered));
  }

  [Fact]
  public void AnUnusedLocalFunction_Warns()
  {
    var warnings = Pipeline.Compile("fn f(): int {\n  fn unused(): int { 1 }\n  2\n}\nf() >> print").Warnings;

    Assert.Equal("'unused' is never used", Assert.Single(warnings).Message);
  }

  [Fact]
  public void ALocalFunction_IsDescribedByItsDeclaration()
  {
    var analysis = Pipeline.Analyze("fn f(): int {\n  fn twice(n: int): int { n * 2 }\n  3 >> twice\n}\nf() >> print");

    var local = Assert.Single(analysis.Locals, l => l.Name == "twice");
    Assert.Equal((SymbolKind.Function, "fn twice(n: int): int"), (local.Kind, local.Detail));
    Assert.Equal("fn twice(n: int): int", analysis.Symbols.Last(s => s.Name == "twice").Detail);
  }

  [Fact]
  public void LocalFunctions_SurviveABuiltFile()
  {
    var built = Pipeline.Build("fn f(): int {\n  fn fact(n: int): int { if n < 2 { 1 } else { n * fact(n - 1) } }\n  fact(5)\n}\nf() >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("120\n", output.ToString());
  }

  // Local functions written one after another, with nothing between them,
  // are a group: each sees the others, so they can call each other.

  [Fact]
  public void AGroup_CallsEachOther_InTailPosition_AsDeepAsItLikes()
  {
    const string code = """
      fn parity(n: int): string {
        fn is_even(k: int): bool { if k == 0 { true } else { is_odd(k - 1) } }
        fn is_odd(k: int): bool { if k == 0 { false } else { is_even(k - 1) } }
        if is_even(n) { "even" } else { "odd" }
      }
      [7 >> parity, 300000 >> parity] >> print
      """;

    Assert.Equal("[\"odd\", \"even\"]\n", Run(code));
  }

  // Each copies the values around it and the others, also from a lambda
  // inside it, and each may be called first.
  [Fact]
  public void AGroupOfThree_CopiesWhatItUses_AndAnyOfItCanStart()
  {
    const string code = """
      fn ring(start: int, steps: int): [string] {
        "a" -> a_name
        "c" -> c_name
        fn a(n: int): [string] { if n == 0 { [] } else { [a_name] ++ b(n - 1) } }
        fn b(n: int): [string] { if n == 0 { [] } else { [n] >> std.lists.map(fn(k: int): [string] { ["b"] ++ c(k - 1) }) >> get(0) ?? [] } }
        fn c(n: int): [string] { if n == 0 { [] } else { [c_name] ++ a(n - 1) } }
        if start == 0 { a(steps) } else { c(steps) }
      }
      ring(0, 5) >> print
      ring(1, 4) >> print
      """;

    Assert.Equal("[\"a\", \"b\", \"c\", \"a\", \"b\"]\n[\"c\", \"a\", \"b\", \"c\"]\n", Run(code));
  }

  [Fact]
  public void AGroupsFunction_IsAValueToo()
  {
    const string code = """
      fn halves(xs: [int]): [int] {
        fn down(n: int): int { if n <= 1 { n } else { up(n / 2) } }
        fn up(n: int): int { down(n) }
        xs >> std.lists.map(down)
      }
      [1, 8, 13] >> halves >> print
      """;

    Assert.Equal("[1, 1, 1]\n", Run(code));
  }

  [Fact]
  public void AGroup_WorksInATopLevelBlock_AndFromABuiltFile()
  {
    const string code = """
      if true {
        fn ping(n: int): int { if n == 0 { 0 } else { 1 + pong(n - 1) } }
        fn pong(n: int): int { if n == 0 { 0 } else { 1 + ping(n - 1) } }
        ping(9) >> print
      }
      """;
    var built = Pipeline.Build(code, "group.fors");
    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes!, output);

    Assert.Equal("9\n", Run(code));
    Assert.Empty(result.Diagnostics);
    Assert.Equal("9\n", output.ToString());
    Assert.Contains("SetCapture", Pipeline.Compile(code).Disassembly);
  }

  // Something between them ends a group: the first can't see what comes
  // after, which may use what is bound in between.
  [Fact]
  public void FunctionsApart_StillCantCallAhead()
  {
    const string code = """
      fn f(): int {
        fn a(): int { b() }
        1 -> x
        fn b(): int { x }
        a()
      }
      f() >> print
      """;

    Assert.Equal(("'b' is not defined", "b"), Error(code));
  }

  [Fact]
  public void TwoOfAGroup_CantShareAName()
  {
    const string code = """
      fn f(): int {
        fn a(): int { 1 }
        fn a(): int { 2 }
        a()
      }
      f() >> print
      """;

    Assert.Equal(("'a' is already defined", "a"), Error(code));
  }
}

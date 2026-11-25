namespace Fors.Tests;

// The prelude's traits. Ordered is had, never implemented: by ints, floats,
// text, bools, and tuples and lists of ordered values, and by a struct or
// enum that derives it (`struct Pos: Ordered`); it allows `<` and its kind.
// Number is ints and floats: a `T: Number` takes arithmetic and zero().
public class OrderedAndNumberTests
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
    return (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private const string Types = """
    struct Pos: Ordered { y: int, x: int }
    enum Dir: Ordered { Up, Down, Left(int) }

    """;

  [Theory]
  [InlineData("\"apple\" < \"banana\"", "true")]
  [InlineData("\"B\" < \"a\"", "true")]
  [InlineData("false < true", "true")]
  [InlineData("(1, \"b\") < (1, \"c\")", "true")]
  [InlineData("[1, 2] > [1]", "true")]
  [InlineData("[2] > [1, 9]", "true")]
  [InlineData("Pos(y: 1, x: 9) < Pos(y: 2, x: 0)", "true")]
  [InlineData("Pos(y: 1, x: 2) >= Pos(y: 1, x: 2)", "true")]
  [InlineData("Up < Down", "true")]
  [InlineData("Down < Left(0)", "true")]
  [InlineData("Left(5) > Left(3)", "true")]
  public void OrderedValues_CompareByTheirOrder(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run(Types + $"({expression}) >> print"));
  }

  [Theory]
  [InlineData("struct Bad: Ordered { f: fn(int): int }",
    "Bad can't derive Ordered: its field 'f' is fn(int): int, which isn't ordered", "f")]
  [InlineData("struct Bad: Ordered { m: [int: int] }",
    "Bad can't derive Ordered: its field 'm' is [int: int], which isn't ordered", "m")]
  [InlineData("enum Bad: Ordered { A(fn(int): int) }",
    "Bad can't derive Ordered: its case 'A' holds fn(int): int, which isn't ordered", "A")]
  [InlineData("trait Show { fn show(v: Self): string }\nstruct P: Show {}",
    "Show can't be derived for P: 'show' has no default body (write impl Show for P by hand)", "Show")]
  [InlineData("struct P { x: int }\nimpl Ordered for P {}",
    "impl Ordered for P is missing 'compare' (fn compare(a: P, b: P): int)",
    "Ordered")]
  [InlineData("struct V { x: int }\nimpl Number for V { fn zero(): V { V(x: 0) } }",
    "Number is only for int and float", "Number")]
  [InlineData("trait Ordered {}", "'Ordered' is the standard library's trait (give yours another name)", "Ordered")]
  public void OrderedAndNumber_HaveTheirRules(string code, string message, string covered)
  {
    Assert.Equal((message, covered), Error(code));
  }

  [Theory]
  [InlineData("struct P { x: int }\n(P(x: 1) < P(x: 2)) >> print", "P isn't ordered (derive it: struct P: Ordered, or write impl Ordered for P)",
    "P(x: 1)")]
  [InlineData("([1: 2] < [1: 2]) >> print",
    "[int: int] isn't ordered (ints, floats, text, bools, and tuples and lists of them are ordered)", "[1: 2]")]
  public void ComparingWhatIsntOrdered_IsAnError(string code, string message, string covered)
  {
    Assert.Equal((message, covered), Error(code));
  }

  // A struct whose fields are its type parameters is ordered when what it
  // holds is.
  [Fact]
  public void AGenericStruct_IsOrderedWhenItsItemsAre()
  {
    const string code = "struct Box[T]: Ordered { value: T }\n";

    Assert.Equal("true\n", Run(code + "(Box(value: 1) < Box(value: 2)) >> print"));
    Assert.Equal(("Box[fn(int): int] isn't ordered (it derives Ordered, but what it holds isn't ordered)",
        "Box(value: f)"),
      Error(code + "fn f(n: int): int { n }\n(Box(value: f) < Box(value: f)) >> print"));
  }

  [Fact]
  public void AGenericFunction_WithOrdered_ComparesItsT()
  {
    const string code = """
      fn biggest[T: Ordered](a: T, b: T): T { if a > b { a } else { b } }
      biggest(1, 2) >> print
      biggest("x", "y") >> print
      biggest(Pos(y: 1, x: 0), Pos(y: 0, x: 9)) >> print
      """;

    Assert.Equal("2\ny\nPos(y: 1, x: 0)\n", Run(Types + code));
  }

  [Fact]
  public void AGenericFunctionWithoutOrdered_CantCompare()
  {
    Assert.Equal(("T isn't ordered (ints, floats, text, bools, and tuples and lists of them are ordered)", "a"),
      Error("fn f[T](a: T, b: T): bool { a < b }"));
  }

  [Fact]
  public void CallingWithAnUnorderedType_IsAnError()
  {
    Assert.Equal(("fn(int): int isn't ordered, which 'biggest' needs "
                  + "(ints, floats, text, bools, and tuples and lists of them are ordered)", "f"),
      Error("fn biggest[T: Ordered](a: T, b: T): T { if a > b { a } else { b } }\nfn f(n: int): int { n }\n"
            + "biggest(f, f) -> _x"));
  }

  [Fact]
  public void ANumber_TakesArithmeticAndZero()
  {
    const string code = """
      fn total[T: Number](xs: [T]): T {
        zero() -> mut sum: T
        xs >> for x { sum + x => sum }
        sum
      }
      fn twice_minus[T: Number](a: T, b: T): T { a * a - b + -b }
      [1, 2, 3] >> total >> print
      [1.5, 2.5] >> total >> print
      twice_minus(3, 1) >> print
      twice_minus(1.5, 0.25) >> print
      """;

    Assert.Equal("6\n4.0\n7\n1.75\n", Run(code));
  }

  // A number of a type nothing tells is an int.
  [Fact]
  public void AnUnknownNumber_IsAnInt()
  {
    const string code = """
      fn total[T: Number](xs: [T]): T {
        zero() -> mut sum: T
        xs >> for x { sum + x => sum }
        sum
      }
      [] -> mut empty
      empty >> total >> print
      """;

    Assert.Equal("0\n", Run(code));
  }

  [Fact]
  public void ANumberAndAnotherType_DontMix()
  {
    Assert.Equal(("expected T, found int", "1"), Error("fn f[T: Number](a: T): T { a + 1 }"));
  }

  [Fact]
  public void ZeroOfAKnownType_IsItsZero()
  {
    Assert.Equal("0\n0.0\n", Run("zero() -> a: int\nzero() -> b: float\na >> print\nb >> print"));
  }

  [Fact]
  public void AProgramsOwnZero_ReplacesThePreludes()
  {
    Assert.Equal("42\n", Run("fn zero(): int { 42 }\nzero() >> print"));
  }

  // The standard library on the traits: sort, min and max take anything
  // ordered, sum any numbers, math's abs, min, max and clamp ints, floats
  // and (for the ordered ones) anything ordered.
  [Fact]
  public void TheLibrary_TakesWhatTheTraitsAllow()
  {
    const string code = """
      use std.lists
      use std.math
      [Pos(y: 2, x: 0), Pos(y: 1, x: 5)] >> lists.sort >> print
      [Down, Up] >> lists.min >> print
      ["b", "a"] >> lists.max >> print
      [1.5, 2.25] >> lists.sum >> print
      [Pos(y: 1, x: 2), Pos(y: 0, x: 9)] >> lists.sort_by(fn(p) { (p.x, p.y) }) >> print
      math.max("pear", "apple") >> print
      -1.5 >> math.abs >> print
      Pos(y: 5, x: 5) >> math.clamp(Pos(y: 0, x: 0), Pos(y: 1, x: 1)) >> print
      fn total[T: Number](xs: [T]): T { xs >> lists.sum }
      [1, 2] >> total >> print
      (1..=10) >> math.sum_range >> print
      """;

    Assert.Equal(
      "[Pos(y: 1, x: 5), Pos(y: 2, x: 0)]\nUp\nb\n3.75\n[Pos(y: 1, x: 2), Pos(y: 0, x: 9)]\npear\n1.5\n"
      + "Pos(y: 1, x: 1)\n3\n55\n",
      Run(Types + code));
  }

  [Fact]
  public void SummingARange_PointsToSumRange()
  {
    var error = Assert.Single(RunWithDiagnostics("(1..=3) >> std.lists.sum >> print").Diagnostics);

    Assert.Equal("expected list, found range (sum a range with std.math.sum_range)", error.MessageWithHint);
  }
}

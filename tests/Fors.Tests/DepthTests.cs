using Fors.Lexing;

namespace Fors.Tests;

// Code nested very deeply, and values nested very deeply, are errors
// rather than .NET stack overflows, which can't be caught and end the
// process. The parser keeps a tree within Parser.MaxDepth (1,000) levels;
// values are walked without recursion, so any depth works on any stack.
public class DepthTests
{
  private const int BigStack = 256 * 1024 * 1024;

  // On a thread with the CLI's stack.
  private static T OnBigStack<T>(Func<T> run, int stackSize = BigStack)
  {
    T result = default!;
    var thread = new Thread(() => result = run(), stackSize);
    thread.Start();
    thread.Join();
    return result;
  }

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) Run(string source, int stackSize = BigStack) =>
    OnBigStack(() =>
    {
      var output = new StringWriter { NewLine = "\n" };
      var diagnostics = Pipeline.Run(source, output);
      return (output.ToString(), diagnostics);
    }, stackSize);

  public static TheoryData<string> TooDeep => new()
  {
    new string('(', 1100) + "1" + new string(')', 1100) + " >> print",
    new string('[', 1100) + "1" + new string(']', 1100) + " >> print",
    "1" + string.Concat(Enumerable.Repeat(" + 1", 1100)) + " >> print",
    "1" + string.Concat(Enumerable.Repeat(" >> string >> int", 600)) + " >> print",
    new string('-', 1100) + "1 >> print",
    "fn f(x: int): int { x }\nf" + string.Concat(Enumerable.Repeat("(1)", 1100)) + " -> y",
    "fn f(x: " + new string('[', 1100) + "int" + new string(']', 1100) + ") {}",
    "if true { 1 }" + string.Concat(Enumerable.Repeat(" else true { 1 }", 1100)) + " else { 2 } >> print",
    // far past the limit, where only the parser's own stack check can stop it
    new string('(', 50000) + "1" + new string(')', 50000),
  };

  [Theory]
  [MemberData(nameof(TooDeep))]
  public void CodeNestedTooDeeply_IsOneError(string source)
  {
    var (_, diagnostics) = Run(source);

    Assert.Equal("this is nested too deeply (more than 1000 levels)", Assert.Single(diagnostics).Message);
  }

  // Even on a 1 MB stack, as a host may give: an error, not a crash.
  [Theory]
  [MemberData(nameof(TooDeep))]
  public void CodeNestedTooDeeply_IsAnErrorOnASmallStack_Too(string source)
  {
    var (_, diagnostics) = Run(source, 1024 * 1024);

    Assert.Contains("nested too deeply", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void CodeWithinTheLimit_Runs()
  {
    var source = new string('(', 900) + "1" + new string(')', 900) + " + "
                 + "1" + string.Concat(Enumerable.Repeat(" + 1", 900)) + " >> print";

    var (output, diagnostics) = Run(source);

    Assert.Empty(diagnostics);
    Assert.Equal("902\n", output);
  }

  // A linked list as an enum, compared, used as a key and printed.
  [Fact]
  public void ALongLinkedList_Works()
  {
    const string code = """
      enum L { Nil, Cons(int, L) }
      Nil -> mut xs: L
      0..50000 >> for i { Cons(i, xs) => xs }
      (xs == xs) >> print
      [xs: 1] >> length >> print
      "{xs}" >> slice(0..10) >> print
      """;

    var (output, diagnostics) = Run(code);

    Assert.Empty(diagnostics);
    Assert.Equal("true\n1\nCons(49999\n", output);
  }

  // Values are walked with a list of work rather than by recursion, so a
  // deep one works on any stack: equality, hashing (a map key), printing,
  // ordering (sort, <, a set) and the key check, on 1 MB, as a host may give.
  [Fact]
  public void AValueNestedDeeply_WorksOnASmallStack()
  {
    const string code = """
      enum L: Ordered { Nil, Cons(int, L) }
      Nil -> mut xs: L
      Nil -> mut ys: L
      0..100000 >> for i { Cons(i, xs) => xs }
      0..100000 >> for i { Cons(i, ys) => ys }
      (xs == ys) >> print
      (xs == Cons(1, ys)) >> print
      [xs: 1] >> has(ys) >> print
      [xs, ys] >> Set >> length >> print
      (xs < Cons(100000, ys)) >> print
      [Cons(5, xs), xs] >> std.lists.sort >> std.lists.first ?>> string ?>> slice(0..12) ?? "" >> print
      "{xs}" >> length >> print
      """;

    var (output, diagnostics) = Run(code, 1024 * 1024);

    Assert.Empty(diagnostics);
    Assert.Equal("true\nfalse\ntrue\n1\ntrue\nCons(5, Cons\n1288893\n", output);
  }

  // Lists in lists, tuples and maps, nested deeply.
  [Fact]
  public void NestedListsTuplesAndMaps_WorkOnASmallStack()
  {
    const string code = """
      [] -> mut deep: [unknown]
      0..20000 >> for i { [(i, ["k": deep])] => deep }
      deep -> copy
      (deep == copy) >> print
      [deep: "x"] >> get(copy) >> print
      "{deep}" >> std.strings.count("k") >> print
      """;

    var (output, diagnostics) = Run(code, 1024 * 1024);

    Assert.Empty(diagnostics);
    Assert.Equal("true\nx\n20000\n", output);
  }

  // A function deep inside is found, so it can't be a key.
  [Fact]
  public void AFunctionDeepInsideAKey_IsStillFound()
  {
    const string code = """
      [] -> mut deep: [unknown]
      0..20000 >> for i { [deep] => deep }
      [[print], deep] -> key
      [key: 1] -> _
      """;

    var (_, diagnostics) = Run(code, 1024 * 1024);

    Assert.StartsWith("can't use", Assert.Single(diagnostics).Message);
  }

  // Array.Sort wraps what the comparison throws; sort's check only compares
  // with the first item, so the pair that can't be ordered comes later.
  [Fact]
  public void SortingItemsThatCantBeOrdered_IsARuntimeError()
  {
    var (_, diagnostics) = Run("fn(a: unknown, b: unknown) { [[], [a], [b]] }(1, \"a\") >> std.lists.sort >> print");

    Assert.Equal("can't compare int with string", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("struct P[T, T] { x: T }\nP(x: 1) -> _p")]
  [InlineData("enum E[T, T] { A(T), B }\nA(1) -> _e")]
  [InlineData("fn f[T, T](x: T): T { x }\nf(1) -> _f")]
  public void ARepeatedTypeParameter_IsAnError(string source)
  {
    var (_, diagnostics) = Run(source);

    Assert.Equal("'T' is a type parameter already", Assert.Single(diagnostics).Message);
    Pipeline.Analyze(source);
  }

  [Theory]
  [InlineData("# a\r# b\n1 >> print\n", new[] { "# a\r# b" })]
  [InlineData("# a\r\n# b\r\n", new[] { "# a", "# b" })]
  [InlineData("# a\n# b", new[] { "# a", "# b" })]
  public void AComment_EndsAtALineBreak(string source, string[] comments)
  {
    var lexed = new Lexer(source, new DiagnosticBag()).Tokenize();

    Assert.Equal(comments, lexed.Comments.Select(c => c.Text));
  }

  [Fact]
  public void TwoCommentsSplitByALoneCarriageReturn_Format()
  {
    var formatted = Pipeline.Format("# a\r# b\n1   >> print\n");

    Assert.Empty(formatted.Diagnostics);
    Assert.Equal("# a\r# b\n1 >> print\n", formatted.Text);
  }
}

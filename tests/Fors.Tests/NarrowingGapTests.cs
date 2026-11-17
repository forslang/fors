namespace Fors.Tests;

// Three gaps closed: a field path is narrowed like a name (`if p.next !=
// none { p.next.value }`), a guard narrows the rest of the top-level code,
// and a flow goes on after taking a tuple apart (`-> (a, b) >> f`).
public class NarrowingGapTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) RunWithErrors(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  private static string Run(string source)
  {
    var (output, errors) = RunWithErrors(source);
    Assert.Empty(errors);
    return output;
  }

  private static IReadOnlyList<string> Errors(string source) =>
    Pipeline.Compile(source).Diagnostics.Select(d => d.Message).ToList();

  private const string Node = "struct Node { value: int, next: Node? = none }\n";

  // Field paths

  [Theory]
  [InlineData("fn f(n: Node): int { if n.next != none { n.next.value } else { 0 } }")]
  [InlineData("fn f(n: Node): int { if n.next == none { 0 } else { n.next.value } }")]
  [InlineData("fn f(n: Node): int { if none != n.next && n.next.value > 0 { n.next.value } else { 0 } }")]
  [InlineData("fn f(n: Node): int { if !(n.next == none) { n.next.value } else { 0 } }")]
  [InlineData("fn f(n: Node): int {\n  if n.next == none { return 0 }\n  n.next.value\n}")]
  [InlineData("fn f(n: Node): int {\n  if n.next == none || n.next.next == none { return 0 }\n  n.next.next.value\n}")]
  public void AFieldPath_IsNarrowed(string function)
  {
    var source = Node + function + "\nNode(value: 1, next: Node(value: 2, next: Node(value: 3))) >> f >> print";

    Assert.Matches("^[23]\n$", Run(source));
  }

  [Fact]
  public void ATuplesItem_IsNarrowed()
  {
    Assert.Equal("3\n", Run("(1, 2) -> pair: (int, int?)\nif pair.1 != none { pair.1 + 1 >> print }"));
  }

  [Fact]
  public void AMutLocalsPath_IsNarrowed_UntilTheLocalChanges()
  {
    const string source = Node + """
      fn walk(start: Node): int {
        start -> mut current
        0 -> mut total
        while current.next != none {
          total + current.value => total
          current.next => current
        }
        total + current.value
      }
      Node(value: 1, next: Node(value: 2, next: Node(value: 3))) >> walk >> print
      """;

    Assert.Equal("6\n", Run(source));
  }

  // Assigning the root, or anything under it, may change the field.
  [Theory]
  [InlineData("n -> mut m\nif m.next != none {\n  Node(value: 1) => m\n  m.next.value\n} else { 0 }")]
  [InlineData("n -> mut m\nif m.next != none {\n  none => m.next\n  m.next.value\n} else { 0 }")]
  [InlineData("n -> mut m\nif m.next != none {\n  (Node(value: 1), 2) => (m, _)\n  m.next.value\n} else { 0 }")]
  [InlineData("n -> mut m\nif m.next == none { return 0 }\nwhile true {\n  Node(value: 1) => m\n  break\n}\nm.next.value")]
  public void AnAssignment_EndsAPathsNarrowing(string body)
  {
    var source = Node + "fn f(n: Node): int {\n" + body + "\n}";

    Assert.Contains("can't read 'value' of a Node? that may be none (check it with 'if x != none' or use '?>>')",
      Pipeline.Compile(source).Diagnostics.Select(d => d.MessageWithHint));
  }

  [Fact]
  public void ARootBoundAgain_IsANewVariable_NotNarrowed()
  {
    const string source = Node + """
      Node(value: 1, next: Node(value: 2)) -> n
      if n.next != none {
        Node(value: 3) -> n
        n.next.value >> print
      }
      """;

    Assert.Contains("can't read 'value' of a Node? that may be none", Errors(source));
  }

  // A lambda may run after a mut global changes, so its paths stay as
  // declared, wherever they are read.
  [Fact]
  public void AMutGlobalsPath_IsNotNarrowed()
  {
    const string source = Node + """
      Node(value: 1, next: Node(value: 2)) -> mut g
      if g.next != none { g.next.value >> print }
      """;

    Assert.Contains("can't read 'value' of a Node? that may be none", Errors(source));
  }

  [Fact]
  public void AnImmutableGlobalsPath_IsNarrowed_AlsoInALambda()
  {
    const string source = Node + """
      Node(value: 1, next: Node(value: 2)) -> g
      if g.next != none {
        fn(): int { g.next.value } -> read
        read() >> print
      }
      """;

    Assert.Equal("2\n", Run(source));
  }

  // Guards at the top level

  [Fact]
  public void ATopLevelGuard_NarrowsTheRestOfTheFile()
  {
    const string source = """
      ["a": 1] >> get("a") -> found
      if found == none { exit(1) }
      found + 1 >> print
      none -> mut later: int?
      5 => later
      if later == none { exit(1) }
      later * 2 >> print
      """;

    Assert.Equal("2\n10\n", Run(source));
  }

  // A function may be called before the guard, so its body sees the
  // global as declared; a lambda made after the guard sees an immutable
  // one narrowed, but not a mut one, which may be none again when it runs.
  [Theory]
  [InlineData("5 -> x: int?\nif x == none { exit(1) }\nfn f(): int { x + 1 }\nf() >> print")]
  [InlineData("5 -> mut x: int?\nif x == none { exit(1) }\nfn(): int { x + 1 } -> f\nf() >> print")]
  [InlineData("5 -> mut x: int?\nif x == none { exit(1) }\nnone => x\nx + 1 >> print")]
  public void ATopLevelGuard_DoesntReachWhereItIsntSure(string source)
  {
    Assert.Contains("expected int, found int?", Errors(source));
  }

  [Fact]
  public void ATopLevelGuard_ReachesALambda_ForAnImmutableGlobal()
  {
    Assert.Equal("6\n", Run("5 -> x: int?\nif x == none { exit(1) }\nfn(): int { x + 1 } -> f\nf() >> print"));
  }

  [Fact]
  public void ATopLevelGuard_EndsWhereTheNameIsBoundAgain()
  {
    const string source = "5 -> x: int?\nif x == none { exit(1) }\nnone -> x: int?\nx + 1 >> print";

    Assert.Contains("expected int, found int?", Errors(source));
  }

  // A tuple taken apart, the flow going on

  [Theory]
  [InlineData("(1, 2) -> (a, b) >> f", "(-> (tuple 1 2) (a b))\n(call f (tuple a b))")]
  [InlineData("x -> mut (a, (b, c)) >> f -> y", "(-> x mut (a (b c)))\n(-> (call f (tuple a (tuple b c))) y)")]
  [InlineData("(b, a) => (a, b) >> g", "(=> (tuple b a) (a b))\n(call g (tuple a b))")]
  [InlineData("p -> (a, b) ?>> f", "(-> p (a b))\n(?>> (tuple a b) (call f _))")]
  public void AFlow_GoesOnAfterATuple(string source, string printed)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(printed, Syntax.Printer.Print(parsed.Program));
  }

  [Fact]
  public void AFlowAfterATuple_Runs()
  {
    const string source = """
      fn sum(p: (int, int)): int { p.0 + p.1 }
      (1, 2) -> (a, b) >> sum -> s
      "{a} {b} {s}" >> print
      (3, 4) -> mut (x, y) >> print
      (y, x) => (x, y) >> print
      """;

    Assert.Equal("1 2 3\n(3, 4)\n(4, 3)\n", Run(source));
  }

  [Fact]
  public void AWildcard_CantLeaveAValueOutOfAFlowThatGoesOn()
  {
    var error = Assert.Single(Pipeline.Parse("(1, 2) -> (a, _) >> print").Diagnostics);

    Assert.Equal("a flow goes on with the names a tuple was taken apart into, so '_' can't leave one out here",
      error.Message);
    Assert.Equal(14, error.Span.Start.Index);
  }
}

namespace Fors.Tests;

// Programs the type checker used to accept that then failed when run (from
// the audit of 2026-11-13): each is now either a compile error or runs
// correctly.
public class SoundnessTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output, path: path);
    return (output.ToString(), diagnostics);
  }

  private static void Rejected(string source, string message)
  {
    var (output, errors) = Run(source);

    Assert.Equal("", output);
    Assert.Contains(errors, d => d.Message == message);
  }

  private static void Runs(string source, string expected)
  {
    var (output, errors) = Run(source);

    Assert.Empty(errors);
    Assert.Equal(expected, output);
  }

  // Narrowing a mut variable ends where something may make it none again.

  [Fact]
  public void ALoopThatMayAssignNone_EndsTheNarrowingAfterIt()
  {
    Rejected("""
      fn f(a: int?): int {
        a -> mut x
        if x == none { return 0 }
        0 -> mut i
        while i < 1 {
          none => x
          i + 1 => i
        }
        x + 1
      }
      f(5) >> print
      """, "expected int, found int?");
  }

  [Fact]
  public void ALoopThatKeepsTheValue_KeepsTheNarrowing()
  {
    Runs("""
      fn f(a: int?): int {
        a -> mut x
        if x == none { return 0 }
        0 -> mut i
        while i < 3 {
          x + 1 => x
          i + 1 => i
        }
        x + 1
      }
      f(5) >> print
      """, "9\n");
  }

  [Fact]
  public void AGuard_DoesntNarrowWhatTheBranchThatGoesOnAssigns()
  {
    Rejected("""
      fn f(a: int?): int {
        a -> mut x
        if x != none { none => x } else { return 0 }
        x + 1
      }
      f(1) >> print
      """, "expected int, found int?");
  }

  [Fact]
  public void AConditionThatAssignsTheName_DoesntNarrowIt()
  {
    Rejected("""
      fn f(a: int?): int {
        a -> mut x
        if x != none && { none => x
          true } { return x + 1 }
        0
      }
      f(1) >> print
      """, "expected int, found int?");
  }

  [Theory]
  // a lambda kept in a struct field
  [InlineData("""
    none -> mut g: int?
    struct H { run: fn(): none }
    H(run: fn() { none => g }) -> h
    5 => g
    if g != none {
      h.run()
      g + 1 >> print
    }
    """)]
  // an impl's function
  [InlineData("""
    none -> mut g: int?
    trait Reset { fn reset(v: Self): none }
    impl Reset for int { fn reset(v: int): none { none => g } }
    5 => g
    if g != none {
      1 >> reset
      g + 1 >> print
    }
    """)]
  // a local function in top-level code
  [InlineData("""
    none -> mut g: int?
    5 => g
    {
      fn clear(): none { none => g }
      if g != none {
        clear()
        g + 1 >> print
      }
    }
    """)]
  public void AMutGlobalAssignedSomewhereThatRunsLater_IsntNarrowed(string source)
  {
    Rejected(source, "expected int, found int?");
  }

  [Fact]
  public void ALambda_SeesANarrowedMutGlobalAsDeclared()
  {
    Rejected("""
      none -> mut g: int?
      5 => g
      if g != none {
        fn(): int { g + 1 } -> f
        none => g
        f() >> print
      }
      """, "expected int, found int?");
  }

  [Fact]
  public void ATypeCheckedAgainForALoop_KeepsOnlyItsRealRecords()
  {
    Runs("""
      fn show[T](v: T): int { 1 }
      fn f(a: Result[int, string]?): int {
        a -> mut x
        if x != none {
          [1, 2] >> for _i {
            x ?>> show -> r
            r >> print
            none => x
          }
        }
        0
      }
      f(Ok(1)) >> print
      """, "1\nnone\n0\n");
  }

  [Fact]
  public void ABreakValuesTypeError_IsReportedOnce()
  {
    var (_, errors) = Run("""
      fn f(a: int?): [int] {
        a -> mut x
        if x == none { return [] }
        [1, 2] >> for i {
          if i > 1 { break "s" }
          none => x
          i
        }
      }
      f(1) >> print
      """);

    Assert.Single(errors, e => e.Message == "expected int, found string");
  }

  // Traits and generics.

  [Fact]
  public void AnImplForOneInstantiation_DoesntServeAnother()
  {
    Rejected("""
      trait Show { fn show(v: Self): string }
      struct Box[T] { v: T }
      impl Show for Box[int] { fn show(b: Box[int]): string { "{b.v + 1}" } }
      Box(v: 1) >> show >> print
      Box(v: "s") >> show >> print
      """, "Box[string] doesn't implement Show");
  }

  [Fact]
  public void EveryInstantiationOfADerivingType_IsCheckedForOrder()
  {
    Rejected("""
      struct Pos[T]: Ordered { x: T }
      fn f(a: int): int { a }
      ((Pos(x: 1), Pos(x: f)) < (Pos(x: 1), Pos(x: f))) >> print
      """, "(Pos[int], Pos[fn(int): int]) isn't ordered");
  }

  [Fact]
  public void ALocalFunctionsCall_CantDecideTheEnclosingTypeParameter()
  {
    Rejected("""
      fn outer[T](x: T): [T] {
        fn g(a: T): [T] { [a, x] }
        g("s")
      }
      outer(1) >> print
      """, "expected T, found string");
  }

  [Fact]
  public void ALocalFunctionsOwnTypeParameters_AreStillInferred()
  {
    Runs("""
      fn outer[T](x: T): [T] {
        fn pair[U](a: U, b: U): [U] { [a, b] }
        pair("s", "t") -> _ignored
        pair(x, x)
      }
      outer(1) >> print
      """, "[1, 1]\n");
  }

  [Fact]
  public void AFallbackForATypeParameter_MustBeOfThatType()
  {
    Rejected("fn f[T](x: T): T { x ?? \"oops\" }\nf(1) >> print", "expected T, found string");
  }

  [Fact]
  public void ATypeParameterStandingForAnOptional_MayBeNone()
  {
    var (output, errors) = Run("""
      fn id[T](v: T): T { v }
      fn g[T](x: T): T? { x ?>> id }
      fn h[T](x: T, y: T): T { x ?? y }
      none -> mut n: int?
      (n >> g) >> print
      h(n, 3) >> print
      """);

    Assert.Empty(errors);
    Assert.Equal("none\n3\n", output);
  }

  [Fact]
  public void OrderedAndNumber_WorkAcrossFiles()
  {
    var folder = Directory.CreateTempSubdirectory("fors-traits");
    try
    {
      File.WriteAllText(Path.Combine(folder.FullName, "a.fors"), """
        pub fn biggest[T: Ordered](items: [T]): T? { items >> std.lists.max }
        pub fn total[T: Number](items: [T]): T { items >> std.lists.sum }
        pub struct P: Ordered { x: int }
        """);
      var main = Path.Combine(folder.FullName, "main.fors");
      const string source = """
        use a
        [2, 1] >> a.biggest >> print
        ["b", "c"] >> a.biggest >> print
        [a.P(x: 1), a.P(x: 3)] >> a.biggest >> print
        [1.5, 2.0] >> a.total >> print
        [] -> mut xs
        xs >> push(3) => xs
        xs >> a.total >> print
        """;
      File.WriteAllText(main, source);

      var (output, errors) = Run(source, main);

      Assert.Empty(errors);
      Assert.Equal("2\nc\nP(x: 3)\n3.5\n3\n", output);
    }
    finally
    {
      folder.Delete(recursive: true);
    }
  }

  // Runtime.

  [Theory]
  [InlineData("""
    fn f(p: (int, int)?): int {
      p >> match {
        (a, b) { a + b }
        none { 0 }
      }
    }
    f((1, 2)) >> print
    f(none) >> print
    """, "3\n0\n")]
  [InlineData("""
    enum W { Wrap((int, int)?) }
    fn g(w: W): int {
      w >> match {
        Wrap((a, b)) { a * b }
        Wrap(none) { -1 }
      }
    }
    Wrap((3, 4)) >> g >> print
    Wrap(none) >> g >> print
    """, "12\n-1\n")]
  [InlineData("""
    fn h(p: (int, (int, int)?)): int {
      p >> match {
        (_, (a, b)) { a + b }
        (n, none) { n }
      }
    }
    h((1, (2, 3))) >> print
    h((9, none)) >> print
    """, "5\n9\n")]
  public void ATuplePattern_FailsOnNone_AndTheNextArmIsTried(string source, string expected)
  {
    Runs(source, expected);
  }

  [Fact]
  public void AFieldAssignmentsValue_RunsBeforeTheVariableIsRead()
  {
    Runs("""
      struct S { a: int, b: int }
      S(a: 0, b: 0) -> mut s
      fn touch(): int {
        5 => s.b
        1
      }
      touch() => s.a
      s >> print
      fn local(): S {
        S(a: 0, b: 0) -> mut t
        9 => t.a
        t
      }
      local() >> print
      """, "S(a: 1, b: 5)\nS(a: 9, b: 0)\n");
  }
}

namespace Fors.Tests;

// Traits checked and compiled: a call to a trait's function goes to the
// impl for the type it was checked with; a generic function with traits
// gets a dictionary of an impl's functions per trait as a hidden parameter,
// which its calls pass; a function taking no value (zero()) takes its type
// from what is expected of it.
public class TraitTests
{
  private const string Show = """
    trait Show {
      fn show(value: Self): string
    }
    struct Point { x: int, y: int }
    impl Show for Point {
      fn show(p: Point): string { "({p.x}, {p.y})" }
    }
    impl Show for int {
      fn show(n: int): string { "#{n}" }
    }

    """;

  private const string Zero = """
    trait Zero {
      fn zero(): Self
      fn plus(a: Self, b: Self): Self
    }
    impl Zero for int {
      fn zero(): int { 0 }
      fn plus(a: int, b: int): int { a + b }
    }
    impl Zero for string {
      fn zero(): string { "" }
      fn plus(a: string, b: string): string { a ++ b }
    }

    """;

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

  private static (string Message, string Covered)[] Errors(string source)
  {
    var (_, diagnostics) = RunWithDiagnostics(source);
    return [.. diagnostics.Select(d => (d.MessageWithHint, source[d.Span.Start.Index..d.Span.End.Index]))];
  }

  private static (string Message, string Covered) Error(string source) => Assert.Single(Errors(source));

  [Theory]
  [InlineData("Point(x: 1, y: 2) >> show >> print", "(1, 2)")]
  [InlineData("show(Point(x: 1, y: 2)) >> print", "(1, 2)")]
  [InlineData("5 >> show >> print", "#5")]
  [InlineData("\"{4 >> show}!\" >> print", "#4!")]
  [InlineData("[1, 2] >> std.lists.map(show) >> print", "[\"#1\", \"#2\"]")]
  [InlineData("[Point(x: 1, y: 2)] >> std.lists.map(show) >> print", "[\"(1, 2)\"]")]
  public void ACall_GoesToTheImplForItsType(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(Show + code));
  }

  [Fact]
  public void AGenericFunction_UsesTheImplOfTheTypeItIsCalledWith()
  {
    const string code = """
      fn print_all[T: Show](items: [T]) {
        items >> for item { item >> show >> print }
      }
      [1, 2] >> print_all
      [Point(x: 3, y: 4)] >> print_all
      """;

    Assert.Equal("#1\n#2\n(3, 4)\n", Run(Show + code));
  }

  // A generic function passes its own dictionary on to another.
  [Fact]
  public void AGenericFunction_PassesItsDictionaryOn()
  {
    const string code = """
      fn twice[U: Show](x: U): string { (x >> show) ++ (x >> show) }
      fn both[T: Show](a: T, b: T): [string] { [a >> twice, b >> twice] }
      both(1, 2) >> print
      both(Point(x: 0, y: 0), Point(x: 1, y: 1)) >> print
      """;

    Assert.Equal("[\"#1#1\", \"#2#2\"]\n[\"(0, 0)(0, 0)\", \"(1, 1)(1, 1)\"]\n", Run(Show + code));
  }

  [Fact]
  public void ALambdaInAGenericFunction_UsesItsDictionary()
  {
    const string code = """
      fn shown[T: Show](items: [T]): [string] {
        items >> std.lists.map(fn(x) { x >> show })
      }
      [7] >> shown >> print
      """;

    Assert.Equal("[\"#7\"]\n", Run(Show + code));
  }

  // zero() takes no value, so its type comes from what is expected of it:
  // a bind's type, a function's return type, a parameter.
  [Fact]
  public void AFunctionWithoutAValue_TakesItsTypeFromWhatIsExpected()
  {
    const string code = """
      fn total[T: Zero](items: [T]): T {
        zero() -> mut sum: T
        items >> for item { plus(sum, item) => sum }
        sum
      }
      fn nothing(): string { zero() }
      [1, 2, 3] >> total >> print
      ["a", "b"] >> total >> print
      zero() -> z: int
      z >> print
      "[{nothing()}]" >> print
      """;

    Assert.Equal("6\nab\n0\n[]\n", Run(Zero + code));
  }

  [Fact]
  public void SeveralTraits_OnOneTypeParameter()
  {
    const string code = """
      impl Show for string {
        fn show(s: string): string { "'{s}'" }
      }
      fn show_total[T: Zero + Show](items: [T]): string {
        zero() -> mut sum: T
        items >> for item { plus(sum, item) => sum }
        sum >> show
      }
      ["a", "b"] >> show_total >> print
      [1, 2] >> show_total >> print
      """;

    Assert.Equal("'ab'\n#3\n", Run(Show + Zero + code));
  }

  [Fact]
  public void ImplsWork_ForEnums()
  {
    const string code = """
      trait Opposite { fn opposite(value: Self): Self }
      enum Dir { Up, Down }
      impl Opposite for Dir {
        fn opposite(d: Dir): Dir { d >> match { Up { Down } Down { Up } } }
      }
      Up >> opposite >> print
      """;

    Assert.Equal("Down\n", Run(code));
  }

  [Fact]
  public void AnImplsFunction_MayUseTheFilesOtherNames()
  {
    const string code = """
      fn wrap(s: string): string { "<{s}>" }
      impl Show for bool {
        fn show(b: bool): string { b >> string >> wrap }
      }
      true >> show >> print
      """;

    Assert.Equal("<true>\n", Run(Show + code));
  }

  [Fact]
  public void Traits_SurviveABuiltFile()
  {
    var built = Pipeline.Build(Show + "fn all[T: Show](xs: [T]) { xs >> for x { x >> show >> print } }\n[1] >> all",
      "prog.fors");
    Assert.Empty(built.Diagnostics);

    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("#1\n", output.ToString());
  }

  [Theory]
  [InlineData("\"a\" >> show", "string doesn't implement Show (write impl Show for string { … })", "show")]
  [InlineData("fn f[T](x: T): string { x >> show }",
    "'T' doesn't have Show (write [T: Show] to require it)", "show")]
  [InlineData("fn f[T: Show](xs: [T]) {}\n[true] >> f",
    "bool doesn't implement Show, which 'f' needs (write impl Show for bool { … })", "[true]")]
  [InlineData("fn f[T: Show](xs: [T]) {}\nfn g[U](xs: [U]) { xs >> f }",
    "'U' doesn't have Show, which 'f' needs (write [U: Show] to require it)", "xs")]
  [InlineData("show -> s",
    "can't tell which 'show' this is (call it in a lambda, fn(x) { x >> show }, or where its type is known)", "show")]
  [InlineData("fn f[T: Show](x: T) {}\nf -> g", "'f' needs traits for its types, so it can only be called "
    + "(wrap it in a lambda: fn(x) { x >> f })", "f")]
  public void UsingATraitWrongly_IsAnError(string code, string message, string covered)
  {
    Assert.Contains((message, covered), Errors(Show + code));
  }

  [Fact]
  public void ATypeNothingTells_IsAnError()
  {
    Assert.Contains(
      ("can't tell which 'zero' this is: the type it is for isn't known "
       + "(give the value a type, such as with a bind's annotation: -> x: Point)", "zero"),
      Errors(Zero + "zero() -> z"));
  }

  [Theory]
  [InlineData("impl Show for Point {}", "impl Show for Point is missing 'show'", "Show")]
  [InlineData("impl Show for Point { fn show(p: Point): int { p.x } }",
    "'show' must be fn(Point): string here, as Show declares it", "show")]
  [InlineData("impl Show for Point {\n  fn show(p: Point): string { \"\" }\n  fn extra(p: Point): int { p.x }\n}",
    "'extra' is not a function of Show", "extra")]
  [InlineData("impl Show for Point {\n  fn show(p: Point): string { \"\" }\n  fn show(p: Point): string { \"\" }\n}",
    "'show' is already defined", "show")]
  [InlineData("impl Shw for Point {}", "unknown trait 'Shw'", "Shw")]
  [InlineData("impl Show for [int] {}", "an impl is for a struct, an enum or a built-in type such as int, not [int]",
    "[int]")]
  [InlineData("impl Show for Nothing {}", "unknown type 'Nothing'", "Nothing")]
  public void AWrongImpl_IsAnError(string impl, string message, string covered)
  {
    const string trait = "trait Show { fn show(value: Self): string }\nstruct Point { x: int }\n";

    Assert.Equal((message, covered), Error(trait + impl));
  }

  [Fact]
  public void ATypeImplementsATraitOnce()
  {
    const string code = """
      trait Show { fn show(value: Self): string }
      impl Show for int { fn show(n: int): string { "a" } }
      impl Show for int { fn show(n: int): string { "b" } }
      """;

    Assert.Equal(("int already implements Show", "Show"), Errors(code)[0]);
  }

  // `fn self_less(): string` could never tell which impl is meant.
  [Fact]
  public void ATraitsFunction_MustUseSelf()
  {
    Assert.Equal(
      ("'name' doesn't use Self, so no type could be told from it (give it a parameter or return type of type Self)",
        "name"),
      Error("trait Named { fn name(): string }"));
  }

  [Theory]
  [InlineData("trait A {}\ntrait A {}", "'A' is already defined", "A")]
  [InlineData("struct A {}\ntrait A {}", "'A' is already defined", "A")]
  [InlineData("trait A { fn go(a: Self) }\nfn go(x: int) {}", "'go' is already defined", "go")]
  [InlineData("fn f[T: Missing](x: T) {}", "unknown trait 'Missing'", "Missing")]
  [InlineData("trait A {}\nstruct P: A {}", "'A' can't be derived (write an impl A for the type instead)", "A")]
  [InlineData("trait A {}\nstruct Box[T: A] { value: T }", "only a function's type parameters can have traits", "A")]
  public void DeclaringTraitsWrongly_IsAnError(string code, string message, string covered)
  {
    Assert.Contains((message, covered), Errors(code));
  }

  // A local or a function of the program's own with a trait function's name
  // is that, not the trait's.
  [Fact]
  public void ALocalWithATraitFunctionsName_IsTheLocal()
  {
    Assert.Equal("3\n", Run(Show + "fn f(show: int): int { show }\n3 >> f >> print"));
  }
}

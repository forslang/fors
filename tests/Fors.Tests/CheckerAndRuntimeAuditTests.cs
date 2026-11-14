using System.Globalization;

namespace Fors.Tests;

// The smaller checker and runtime findings of the audit of 2026-11-13.
public class CheckerAndRuntimeAuditTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, debug: output);
    return (output.ToString(), errors);
  }

  private static void Runs(string source, string expected)
  {
    var (output, errors) = Run(source);

    Assert.Empty(errors);
    Assert.Equal(expected, output);
  }

  private static string Error(string source) => Assert.Single(Run(source).Errors).Message;

  [Fact]
  public void ALambdaInParentheses_GetsItsTypesFromTheCall()
  {
    Runs("[1, 2] >> std.lists.map((fn(x) { x * 2 })) >> print", "[2, 4]\n");
  }

  [Fact]
  public void ATraitsFunctionInParentheses_CanBeCalled()
  {
    Runs("""
      trait Show { fn show(v: Self): string }
      impl Show for int { fn show(n: int): string { "#{n}" } }
      (show)(1) >> print
      """, "#1\n");
  }

  [Fact]
  public void AFunctionWithoutSelf_LearnsItFromAnOptionalOrTheOtherOperand()
  {
    Runs("""
      trait Zero { fn zero(): Self }
      impl Zero for int { fn zero(): int { 0 } }
      zero() -> x: int?
      x >> print
      """, "0\n");
    Runs("""
      fn is_zero[T: Number](a: T): bool { a == zero() }
      (0 >> is_zero) >> print
      (1.5 >> is_zero) >> print
      """, "true\nfalse\n");
  }

  [Theory]
  [InlineData("[[1], [1, none]] -> x\nx >> print", "[[1], [1, none]]\n")]
  [InlineData("[[\"a\": 1], [\"b\": none]] -> x\nx >> print", "[[\"a\": 1], [\"b\": none]]\n")]
  public void Collections_JoinTheirItemsTypes(string source, string expected)
  {
    Runs(source, expected);
  }

  [Theory]
  [InlineData("enum Color { Red, Green }\nfn g(e: Color): int { e >> match { } }", "this match doesn't cover Red and Green")]
  [InlineData("enum S { A(int), B }\nfn g(e: S?): int { e >> match { } }", "this match doesn't cover none, A(_) and B")]
  public void AMatchWithNoArms_NamesWhatItMisses(string source, string message)
  {
    Assert.Equal(message, Error(source));
  }

  [Fact]
  public void AFailedDerive_BlamesOnlyTheFieldThatIsntOrdered()
  {
    Assert.Equal("R can't derive Ordered: its field 'v' is (int, fn(int): int), which isn't ordered",
      Error("struct R: Ordered { next: [R], v: (int, fn(int): int) }"));
  }

  [Fact]
  public void AnUnresolvedPreludeTraitFunction_IsOneError()
  {
    Assert.StartsWith("can't tell which 'zero' this is", Error("zero() >> print"));
  }

  [Fact]
  public void ATraitBroughtInAsOrdered_IsAnError()
  {
    var folder = Directory.CreateTempSubdirectory("fors-ordered");
    try
    {
      File.WriteAllText(Path.Combine(folder.FullName, "shapes.fors"),
        "pub trait Show { fn show(v: Self): string }\nimpl Show for int { fn show(n: int): string { \"#{n}\" } }\n");
      var main = Path.Combine(folder.FullName, "main.fors");
      const string source = "use shapes.{Show -> Ordered}\n1 >> print\n";
      File.WriteAllText(main, source);

      var errors = Pipeline.Run(source, TextWriter.Null, path: main);

      Assert.Equal("'Ordered' is the standard library's trait", Assert.Single(errors).Message);
    }
    finally
    {
      folder.Delete(recursive: true);
    }
  }

  [Fact]
  public void ASliceEndFarBelowZero_IsEmpty()
  {
    Runs("[1, 2, 3, 4, 5, 6] >> slice(0..-4294967291) >> print", "[]\n");
  }

  [Fact]
  public void ACaseAsAFunction_IsOneFunction_InABuiltFileToo()
  {
    const string source = "enum E { A(int), B }\nA -> f\nA -> g\n(f == g) >> print\n([f] >> has(A)) >> print";
    var built = Pipeline.Build(source, "prog.fors");
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("true\ntrue\n", output.ToString());
    Runs(source, "true\ntrue\n");
  }

  [Fact]
  public void DbgInsideAStandardFunction_GivesTheCallsPlace()
  {
    Runs("[1, 2] >> std.lists.map(dbg) >> print", "1:29: 1\n1:29: 2\n[1, 2]\n");
  }

  [Theory]
  [InlineData("1 -> std")]
  [InlineData("fn f(std: int): int { std }")]
  [InlineData("[1] >> for std { std }")]
  public void Std_IsntAName(string source)
  {
    Assert.Equal("'std' is the standard library's root, so it can't be a name", Error(source));
  }

  // Under a culture that writes a minus as U+2212.
  [Fact]
  public void NumbersInRuntimeMessages_DontFollowTheCulture()
  {
    var culture = CultureInfo.CurrentCulture;
    CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
    try
    {
      Assert.Equal("a slice can't start at -1 (positions count from 0)", Error("[1] >> slice(-1..2) >> print"));
    }
    finally
    {
      CultureInfo.CurrentCulture = culture;
    }
  }
}

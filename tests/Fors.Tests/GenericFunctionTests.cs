using Fors.Checking;

namespace Fors.Tests;

// Generics for the program's own functions: a function keeps its type
// parameters, its body treats each one as a type of its own that fits only
// itself, and every call works them out from its arguments, as calls to
// natives do. Used as a value, a generic function has them erased to unknown.
public class GenericFunctionTests
{
  private const string Map = "fn map[T, U](items: [T], run: fn(T): U): [U] { items >> for item { item >> run } }\n";

  private static Diagnostic[] Check(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new TypeChecker(parsed.Program, Pipeline.NativeDeclarations, diagnostics).Check();
    return [.. diagnostics];
  }

  private static void AssertClean(string source)
  {
    Assert.Empty(Check(source));
  }

  // Exactly one error, with its message and the source text it underlines.
  private static void AssertError(string source, string message, string covered)
  {
    var error = Assert.Single(Check(source));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  // Calls: the result has the types the arguments gave, so what comes after
  // a generic call is checked.

  [Theory]
  [InlineData("fn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n([1] >> first) ++ \"a\"",
    "expected string, list or bytes, found int", "([1] >> first)")]
  [InlineData("fn wrap[T](x: T): [T] { [x] }\n(5 >> wrap) ++ [\"a\"]", "expected [int], found [string]", "[\"a\"]")]
  [InlineData(Map + "fn double(n: int): int { n * 2 }\n([1, 2] >> map(double)) ++ [\"a\"]",
    "expected [int], found [string]", "[\"a\"]")]
  [InlineData(Map + "[\"1\"] >> map(int) >> std.strings.trim", "expected string, found [int]",
    "[\"1\"] >> map(int)")]
  [InlineData("fn swap[K, V](m: [K: V]): [V: K] { [:] }\n([1: \"a\"] >> swap) >> get(1)", "expected string, found int",
    "1")]
  public void AGenericCall_HasTheTypesItsArgumentsGave(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Fact]
  public void AGenericCall_FlowsIntoTheNextStage()
  {
    AssertClean(Map + "fn digit(c: string): int { c >> int }\n[\"1\", \"2\"] >> map(digit) >> std.lists.sum -> total\ntotal + 1");
  }

  // The first argument decides what T is, and the others must agree.
  [Theory]
  [InlineData("fn pair[T](a: T, b: T): [T] { [a, b] }\npair(1, \"a\")", "expected int, found string", "\"a\"")]
  [InlineData("fn pair[T](a: T, b: T): [T] { [a, b] }\n1 >> pair(true)", "expected int, found bool", "true")]
  [InlineData("fn add[T](xs: [T], x: T): [T] { xs >> push(x) }\n[\"a\"] >> add(1)", "expected string, found int",
    "1")]
  [InlineData(Map + "fn double(n: int): int { n * 2 }\n[\"a\"] >> map(double)", "expected fn(string): int, found fn(int): int",
    "double")]
  public void ArgumentsThatDisagree_AreErrors(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // An argument the checker can't type pins nothing down, and a T nothing
  // pins down is unknown in the result, which never reports.
  [Theory]
  [InlineData("fn empty[T](): [T] { [] }\nempty() ++ [\"a\"]")]
  [InlineData("none -> mut x\nfn pair[T](a: T, b: T): [T] { [a, b] }\npair(x, 1) ++ [2]")]
  [InlineData("fn pair[T](a: T, b: T): [T] { [a, b] }\npair([], [1]) ++ [[2]]")]
  public void WhatNothingPinsDown_IsUnknown(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void TheWrongNumberOfArguments_IsAnError()
  {
    AssertError("fn pair[T](a: T, b: T): [T] { [a, b] }\npair(1)", "'pair' takes 2 arguments, got 1", "pair(1)");
  }

  // Bodies: a type parameter is a type of its own, so the body can only do
  // what works for every type.

  [Theory]
  [InlineData("fn f[T](x: T): int { x + 1 }", "expected int, found T", "x")]
  [InlineData("fn f[T](x: T): T { x ++ x }", "expected string, list or bytes, found T", "x")]
  [InlineData("fn f[T](x: T): bool { x == 1 }", "expected T, found int", "1")]
  [InlineData("fn f[T](x: T): bool { !x }", "expected bool, found T", "x")]
  [InlineData("fn f[T](x: T): none { x >> for y { y } }", "expected list, range, set, sequence or bytes, found T", "x")]
  [InlineData("fn f[T, U](x: T, y: U): bool { x == y }", "expected T, found U", "y")]
  [InlineData("fn f[T](x: T): none { x >> std.strings.trim }", "expected string, found T", "x")]
  public void ABody_CanOnlyDoWhatWorksForEveryType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("fn f[T](x: T, y: T): bool { x == y }")]
  [InlineData("fn f[T](x: T): [T] { [x, x] }")]
  [InlineData("fn f[T](xs: [T], x: T): [T] { xs >> push(x) }")]
  [InlineData("fn f[T](xs: [T]): int { xs >> length }")]
  [InlineData("fn f[T](x: T): string { x >> string }")]
  [InlineData("fn f[T](x: T): T { x >> dbg }")]
  [InlineData("fn f[T](xs: [T]): [T] { xs >> for x { x } }")]
  [InlineData("fn f[K, V](m: [K: V], k: K, v: V): [K: V] { m >> set(k, v) }")]
  [InlineData("fn f[T](x: T): T { if true { x } else { x } }")]
  public void ABody_MayDoWhatWorksForEveryType(string source)
  {
    AssertClean(source);
  }

  // Calls from inside a generic body: to itself, to another generic
  // function, and through a function-typed parameter.
  [Theory]
  [InlineData("fn count[T](xs: [T], n: int): int { if n == 0 { 0 } else { count(xs, n - 1) + 1 } }")]
  [InlineData("fn wrap[T](x: T): [T] { [x] }\nfn twice[U](x: U): [[U]] { x >> wrap >> wrap }")]
  [InlineData(Map + "fn twice[T](xs: [T], run: fn(T): T): [T] { xs >> map(run) >> map(run) }")]
  public void CallsInsideAGenericBody_AreChecked(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void ACallInsideAGenericBody_KeepsTheCallersTypeParameter()
  {
    AssertError("fn wrap[T](x: T): [T] { [x] }\nfn f[U](x: U): [U] { (x >> wrap) ++ [1] }",
      "expected [U], found [int]", "[1]");
  }

  // As a value where no function type is expected, a generic function's
  // type parameters are holes that how the value is used fills, each use of
  // its name its own, so one function's T never meets another's.
  [Theory]
  [InlineData("fn id[T](x: T): T { x }\nfn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n[id, first]")]
  [InlineData("fn id[T](x: T): T { x }\nid -> f\nid -> g\nf(1) + 1 -> a\ng(\"a\") ++ \"b\" -> b")]
  public void AGenericFunctionAsAValue_TakesItsTypesFromHowItIsUsed(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void AGenericFunctionAsAValue_IsOneFunction()
  {
    AssertError("fn id[T](x: T): T { x }\nid -> f\nf(1) ++ \"a\"", "expected string, list or bytes, found int", "f(1)");
  }

  // Where a function type is expected, it takes its type parameters from
  // there, as a lambda would.
  [Fact]
  public void AGenericFunctionAsAnArgument_TakesItsTypesFromTheParameter()
  {
    AssertError(Map + "fn id[T](x: T): T { x }\n([1, 2] >> map(id)) ++ [\"a\"]", "expected [int], found [string]",
      "[\"a\"]");
  }

  [Fact]
  public void AGenericFunctionAsAValue_IsShownErased()
  {
    var symbol = Pipeline.Analyze("fn id[T](x: T): T { x }\nid -> f").Symbols.Last(s => s.Name == "f");

    Assert.Equal("fn(unknown): unknown", symbol.Type);
  }

  // Running is unchanged: generics are only checked, one compiled function
  // serves every type.
  [Fact]
  public void GenericFunctions_Run()
  {
    const string source = Map + """
      fn first[T](xs: [T]): T { xs >> get(0) >> expect("empty") }
      fn double(n: int): int { n * 2 }
      [1, 2, 3] >> map(double) >> print
      ["7", "8"] >> map(int) >> std.lists.sum >> print
      ["a", "b"] >> first >> print
      [[1], [2]] >> map(first) >> print
      """;

    Assert.Equal("[2, 4, 6]\n15\na\n[1, 2]\n", Run(source));
  }

  // A program's own generic function can name its type parameters in a
  // bind's type and in a lambda inside it, as the standard library does.
  [Fact]
  public void AGenericFunction_CanNameItsTypeParametersInItsBody()
  {
    const string source = """
      fn pairs[T](items: [T]): [[T]] {
        [] -> mut result: [[T]]
        fn(item: T): [T] { [item, item] } -> double
        items >> for item { result >> push(item >> double) => result }
        result
      }
      [1, 2] >> pairs >> print
      """;

    Assert.Equal("[[1, 1], [2, 2]]\n", Run(source));
  }

  [Fact]
  public void ABindsTypeInAGenericFunction_IsChecked()
  {
    Assert.Equal(
      "expected T, found int",
      Assert.Single(Pipeline.Run("fn f[T](x: T): T {\n  1 -> y: T\n  x\n}\nf(1)", new StringWriter())).Message);
  }
}

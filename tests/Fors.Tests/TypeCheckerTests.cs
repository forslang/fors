using Fors.Checking;

namespace Fors.Tests;

// The gradual type checker on its own: what it reports, where, and what it
// leaves alone. Anything it can't type yet is unknown, which never reports,
// so a program it doesn't understand is never rejected. Results of
// expressions are seen through the errors they cause further out, such as
// (1 < 2) + 1, which shows that a comparison gives a bool.
public class TypeCheckerTests
{
  private static Diagnostic[] Check(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    new TypeChecker(parsed.Program, diagnostics).Check();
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

  // Literals and operators that fit

  [Theory]
  [InlineData("1 + 2 * 3 - 4 / 2 % 3")]
  [InlineData("(1 + 2) * 3")]
  [InlineData("1 < 2")]
  [InlineData("1 >= 2 && 3 != 4 || false")]
  [InlineData("\"a\" ++ \"b\" ++ \"c\"")]
  [InlineData("\"a\" == \"b\"")]
  [InlineData("true == false")]
  [InlineData("none == none")]
  [InlineData("(1 < 2) == (3 < 4)")]
  [InlineData("(1 + 2) == 3")]
  public void WellTypedExpressions_AreClean(string source)
  {
    AssertClean(source);
  }

  // Arithmetic and ordering take ints, at the operand that doesn't fit.
  [Theory]
  [InlineData("1 + \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("\"a\" - 1", "expected int, found string", "\"a\"")]
  [InlineData("2 * true", "expected int, found bool", "true")]
  [InlineData("none / 2", "expected int, found none", "none")]
  [InlineData("5 % \"x\"", "expected int, found string", "\"x\"")]
  [InlineData("1 < \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("true > 1", "expected int, found bool", "true")]
  [InlineData("1 <= none", "expected int, found none", "none")]
  [InlineData("\"a\" >= 1", "expected int, found string", "\"a\"")]
  public void ArithmeticAndOrdering_NeedInts(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Strings aren't ordered with < (the VM can't compare them either).
  [Fact]
  public void OrderingStrings_ReportsBothSides()
  {
    var errors = Check("\"a\" < \"b\"");

    Assert.Equal(2, errors.Length);
    Assert.All(errors, e => Assert.Equal("expected int, found string", e.Message));
  }

  [Theory]
  [InlineData("1 && true", "expected bool, found int", "1")]
  [InlineData("true && 5", "expected bool, found int", "5")]
  [InlineData("false || \"x\"", "expected bool, found string", "\"x\"")]
  [InlineData("none || true", "expected bool, found none", "none")]
  public void AndOr_NeedBools(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // The right side of == must fit the left, so values of different kinds
  // can't be compared.
  [Theory]
  [InlineData("1 == \"1\"", "expected int, found string", "\"1\"")]
  [InlineData("\"a\" != 1", "expected string, found int", "1")]
  [InlineData("0 == false", "expected int, found bool", "false")]
  [InlineData("1 == none", "expected int, found none", "none")]
  [InlineData("none == 1", "expected none, found int", "1")]
  public void EqualityAcrossKinds_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // What each operator gives, seen through a second operator.
  [Theory]
  [InlineData("(1 + 2) ++ \"a\"", "expected string or list, found int", "(1 + 2)")]
  [InlineData("(1 < 2) + 1", "expected int, found bool", "(1 < 2)")]
  [InlineData("(1 == 1) + 1", "expected int, found bool", "(1 == 1)")]
  [InlineData("(true && false) + 1", "expected int, found bool", "(true && false)")]
  [InlineData("(\"a\" ++ \"b\") + 1", "expected int, found string", "(\"a\" ++ \"b\")")]
  public void Operators_GiveTheirResultType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // ++

  [Theory]
  [InlineData("\"a\" ++ 1", "expected string, found int", "1")]
  [InlineData("\"a\" ++ none", "expected string, found none", "none")]
  [InlineData("1 ++ \"a\"", "expected string or list, found int", "1")]
  [InlineData("true ++ true", "expected string or list, found bool", "true")]
  [InlineData("none ++ \"a\"", "expected string or list, found none", "none")]
  public void Concat_NeedsTwoStringsOrTwoLists(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("fn f(xs: [int], ys: [int]): none { xs ++ ys }")]
  [InlineData("fn f(xs: [string]): none { xs ++ xs ++ xs }")]
  [InlineData("fn f(xs: [[int]], ys: [[int]]): none { xs ++ ys }")]
  [InlineData("fn f(xs: [int]): none { xs ++ [] }")]
  [InlineData("fn f(xs: [int]): none { xs ++ [\"a\"] }")]
  public void ConcatOfLists_FitsWhenTheItemsDo(string source)
  {
    AssertClean(source);
  }

  [Theory]
  [InlineData("fn f(xs: [int], ys: [string]): none { xs ++ ys }", "expected [int], found [string]", "ys")]
  [InlineData("fn f(xs: [int]): none { xs ++ \"a\" }", "expected [int], found string", "\"a\"")]
  [InlineData("fn f(xs: [int], m: [int: int]): none { xs ++ m }", "expected [int], found [int: int]", "m")]
  public void ConcatOfLists_NeedsTheSameItemType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Fact]
  public void ConcatOfLists_GivesTheListType()
  {
    AssertError("fn f(xs: [int]): none { (xs ++ xs) + 1 }", "expected int, found [int]", "(xs ++ xs)");
  }

  // An unknown left side reports nothing, but a known right side still
  // tells what the result is.
  [Fact]
  public void ConcatWithAnUnknownLeft_TakesTheRightsType()
  {
    AssertError("(unknown_name ++ \"a\") + 1", "expected int, found string", "(unknown_name ++ \"a\")");
  }

  // Gradual: unknown never reports, on either side, or further out.
  [Theory]
  [InlineData("unknown_name + 1")]
  [InlineData("1 + unknown_name")]
  [InlineData("unknown_name ++ 1")]
  [InlineData("unknown_name == 1")]
  [InlineData("1 == unknown_name")]
  [InlineData("unknown_name && true")]
  [InlineData("[1] + 1")]
  [InlineData("[1] ++ [\"a\"]")]
  [InlineData("x -> y\ny + y")]
  [InlineData("print(1) + 1")]
  [InlineData("([1] >> std.lists.sum) + 1")]
  [InlineData("[1, 2] >> for n { n ++ n }")]
  public void WhatIsUnknown_NeverReports(string source)
  {
    AssertClean(source);
  }

  // Only the unknown side is let through: a known operand that doesn't fit
  // is still reported.
  [Theory]
  [InlineData("unknown_name + \"a\"", "\"a\"")]
  [InlineData("[1, 2] >> for n { n + \"a\" }", "\"a\"")]
  public void AKnownOperand_IsStillChecked(string source, string covered)
  {
    AssertError(source, "expected int, found string", covered);
  }

  // Where errors are found

  [Fact]
  public void ErrorsInsideALongerExpression_AreFoundAtTheirOperand()
  {
    AssertError("1 + 2 + \"a\" * 3", "expected int, found string", "\"a\"");
  }

  [Fact]
  public void SeveralErrors_AreAllReported()
  {
    var errors = Check("1 + \"a\"\ntrue && 5\n\"x\" ++ 1");

    Assert.Equal([1, 2, 3], errors.Select(e => e.Span.Start.Line));
  }

  [Fact]
  public void BothOperandsWrong_GiveTwoErrors()
  {
    var errors = Check("\"a\" + true");

    Assert.Equal(["expected int, found string", "expected int, found bool"], errors.Select(e => e.Message));
  }

  [Theory]
  [InlineData("fn f(): int { 1 + \"a\" }")]
  [InlineData("fn f(s: string): int { s * 2 }")]
  [InlineData("fn(x: int): int { x + \"a\" }")]
  [InlineData("{ 1 + \"a\" }")]
  [InlineData("if true { 1 + \"a\" }")]
  [InlineData("if false { 1 } else { 1 + \"a\" }")]
  [InlineData("while false { 1 + \"a\" }")]
  [InlineData("5 >> then n { n + \"a\" }")]
  [InlineData("[1] >> for n { 1 + \"a\" }")]
  public void ErrorsAreFound_InEveryKindOfBody(string source)
  {
    Assert.Single(Check(source));
  }

  // The checker looks at every branch, including one that never runs.
  [Fact]
  public void AnErrorInABranchNotTaken_IsStillReported()
  {
    AssertError("if false { 1 + \"a\" } else { 2 }", "expected int, found string", "\"a\"");
  }

  // Parameters have their declared types.
  [Theory]
  [InlineData("fn f(s: string): int { s * 2 }", "expected int, found string", "s")]
  [InlineData("fn f(b: bool): int { b + 1 }", "expected int, found bool", "b")]
  [InlineData("fn f(n: int): bool { n && true }", "expected bool, found int", "n")]
  [InlineData("fn f(xs: [int]): bool { xs == 1 }", "expected [int], found int", "1")]
  public void Parameters_HaveTheirDeclaredTypes(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A then names the piped value with its type.
  [Fact]
  public void ThenVariable_HasTheValuesType()
  {
    AssertError("\"a\" >> then s { s + 1 }", "expected int, found string", "s");
  }

  // Unary operators

  [Theory]
  [InlineData("-5")]
  [InlineData("--5")]
  [InlineData("-(1 + 2)")]
  [InlineData("!true")]
  [InlineData("!!false")]
  [InlineData("!(1 < 2)")]
  [InlineData("-unknown_name")]
  [InlineData("!unknown_name")]
  public void WellTypedUnaryOperators_AreClean(string source)
  {
    AssertClean(source);
  }

  [Theory]
  [InlineData("-\"a\"", "expected int, found string", "\"a\"")]
  [InlineData("-true", "expected int, found bool", "true")]
  [InlineData("-none", "expected int, found none", "none")]
  [InlineData("!1", "expected bool, found int", "1")]
  [InlineData("!\"x\"", "expected bool, found string", "\"x\"")]
  [InlineData("!none", "expected bool, found none", "none")]
  [InlineData("!(1 + 2)", "expected bool, found int", "(1 + 2)")]
  [InlineData("-(1 < 2)", "expected int, found bool", "(1 < 2)")]
  public void UnaryOperators_NeedTheirOperandsType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("(-5) ++ \"a\"", "expected string or list, found int", "(-5)")]
  [InlineData("(!true) + 1", "expected int, found bool", "(!true)")]
  public void UnaryOperators_GiveTheirResultType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Conditions

  [Theory]
  [InlineData("if 1 { 2 }", "expected bool, found int", "1")]
  [InlineData("if \"yes\" { 2 } else { 3 }", "expected bool, found string", "\"yes\"")]
  [InlineData("if none { 2 }", "expected bool, found none", "none")]
  [InlineData("if true { 1 } else 5 { 2 }", "expected bool, found int", "5")]
  [InlineData("if true { 1 } else false { 2 } else 1 + 1 { 3 }", "expected bool, found int", "1 + 1")]
  [InlineData("while 1 { }", "expected bool, found int", "1")]
  [InlineData("while \"go\" { }", "expected bool, found string", "\"go\"")]
  public void Conditions_MustBeBools(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("if 1 < 2 { 3 }")]
  [InlineData("if true && false { 3 } else !true { 4 } else { 5 }")]
  [InlineData("while 1 > 2 { }")]
  [InlineData("if unknown_name { 1 }")]
  [InlineData("while unknown_name { }")]
  public void BoolAndUnknownConditions_AreClean(string source)
  {
    AssertClean(source);
  }

  // The type an if gives, seen through what it is bound to.

  [Theory]
  [InlineData("if true { 1 } else { 2 } -> n\nn ++ \"x\"", "expected string or list, found int", "n")]
  [InlineData("if true { \"a\" } else { \"b\" } -> s\ns + 1", "expected int, found string", "s")]
  [InlineData("if true { 1 } else false { 2 } else { 3 } -> n\nn ++ \"x\"", "expected string or list, found int", "n")]
  [InlineData("if true { { } } -> n\nn + 1", "expected int, found none", "n")]
  public void AnIfWithBranchesOfOneType_HasThatType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Without an else, a false condition gives none, so a then-branch with a
  // value makes the type unknown (an optional, later), never that value's
  // type: if false { 1 } is none when it runs.
  [Theory]
  [InlineData("if false { 1 } -> n\nn + 1")]
  [InlineData("if false { 1 } -> n\nn ++ \"x\"")]
  [InlineData("(if false { \"a\" }) ++ \"b\"")]
  public void AnIfWithoutAnElse_IsUnknownUnlessItsBranchIsNone(string source)
  {
    AssertClean(source);
  }

  // Branches of different types are allowed while the checker can't tell
  // whether the value is used; the if is then unknown.
  [Theory]
  [InlineData("if true { 1 } else { \"a\" }")]
  [InlineData("if true { 1 } else { \"a\" } -> v\nv + 1")]
  [InlineData("if true { 1 } else { \"a\" } -> v\nv ++ \"b\"")]
  [InlineData("if true { [1] } else { [] } -> v\nv + 1")]
  [InlineData("if true { 1 } else false { \"a\" } else { 2 } -> v\nv + 1")]
  public void AnIfWithBranchesOfDifferentTypes_IsUnknown(string source)
  {
    AssertClean(source);
  }

  // Binds keep the type of their value, so a mistake two lines later is
  // still found.
  [Theory]
  [InlineData("5 -> x\nx + \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("\"a\" -> s\ns * 2", "expected int, found string", "s")]
  [InlineData("1 < 2 -> b\nb + 1", "expected int, found bool", "b")]
  [InlineData("5 -> mut x\n-x ++ \"a\"", "expected string or list, found int", "-x")]
  public void Binds_KeepTheirValuesType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Assigns: the value must fit the variable's type, reported at the value.

  [Theory]
  [InlineData("5 -> mut n\n6 => n")]
  [InlineData("\"a\" -> mut s\ns ++ \"b\" => s")]
  [InlineData("true -> mut b\n1 < 2 => b")]
  [InlineData("5 -> mut n\n-n => n")]
  [InlineData("5 -> mut n\nif n > 3 { 1 } else { 2 } => n")]
  [InlineData("5 -> mut n\nunknown_name => n")]
  [InlineData("[] -> mut words\n[\"a\"] => words")]
  [InlineData("5 -> mut n\nwhile n > 0 { n - 1 => n }")]
  [InlineData("5 -> mut n\nfn f(): none { 6 => n }")]
  public void AssignsThatFit_AreClean(string source)
  {
    AssertClean(source);
  }

  [Theory]
  [InlineData("5 -> mut n\n\"10\" => n", "expected int, found string", "\"10\"")]
  [InlineData("\"a\" -> mut s\n1 => s", "expected string, found int", "1")]
  [InlineData("true -> mut b\n0 => b", "expected bool, found int", "0")]
  [InlineData("1 -> mut x\nnone => x", "expected int, found none", "none")]
  [InlineData("5 -> mut n\n1 < 2 => n", "expected int, found bool", "1 < 2")]
  [InlineData("5 -> mut n\n{ \"a\" } => n", "expected int, found string", "{ \"a\" }")]
  [InlineData("5 -> mut n\nwhile n > 0 { \"x\" => n }", "expected int, found string", "\"x\"")]
  [InlineData("5 -> mut n\nfn f(): none { \"x\" => n }", "expected int, found string", "\"x\"")]
  [InlineData("fn f(p: int): none { { 1 -> mut q\n\"x\" => q } }", "expected int, found string", "\"x\"")]
  public void AssignsThatDontFit_AreReportedAtTheValue(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A variable that doesn't exist is the compiler's to report; the checker
  // stays quiet about it.
  [Fact]
  public void AssignToAnUndefinedName_IsLeftToTheCompiler()
  {
    AssertClean("\"x\" => undefined_name");
  }

  // The checker doesn't look at mut, which the compiler reports, but the
  // value still has to fit, so this line gets both errors.
  [Fact]
  public void AssignToAnImmutableName_IsStillTypeChecked()
  {
    var diagnostics = Pipeline.Run("5 -> n\n\"x\" => n", new StringWriter());

    Assert.Equal(
      ["'n' is not mutable", "expected int, found string"],
      diagnostics.Select(d => d.Message).Order(StringComparer.Ordinal));
  }

  // A mut variable that starts as none is meant to be filled in later, so
  // it is unknown and anything may be assigned; an immutable none stays none.
  [Theory]
  [InlineData("none -> mut best\n5 => best")]
  [InlineData("none -> mut best\n5 => best\n\"a\" => best")]
  [InlineData("none -> mut best\nbest + 1")]
  [InlineData("none -> mut f\nprint => f")]
  public void AMutNone_IsUnknown(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void AnImmutableNone_StaysNone()
  {
    AssertError("none -> nothing\nnothing + 1", "expected int, found none", "nothing");
  }

  // A rebind starts a new variable with the new value's type.
  [Fact]
  public void ARebind_TakesTheNewType()
  {
    AssertClean("5 -> mut x\n\"a\" -> mut x\n\"b\" => x");
  }

  // Through the pipeline

  // A type error is a compile error: nothing runs, as with any other.
  [Fact]
  public void ATypeError_StopsTheProgramFromRunning()
  {
    var output = new StringWriter { NewLine = "\n" };

    var diagnostics = Pipeline.Run("\"before\" >> print\n1 + \"a\"", output);

    Assert.Equal("expected int, found string", Assert.Single(diagnostics).Message);
    Assert.Equal("", output.ToString());
  }

  [Fact]
  public void ATypeError_StopsABuild()
  {
    var result = Pipeline.Build("1 + \"a\"", "test.fors");

    Assert.Single(result.Diagnostics);
    Assert.Empty(result.Bytes);
  }
}

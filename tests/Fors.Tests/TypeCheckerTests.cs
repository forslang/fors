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

  // Arithmetic takes ints (or floats), and ordering two values of one
  // Ordered type, reported at the operand that doesn't fit.
  [Theory]
  [InlineData("1 + \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("\"a\" - 1", "expected int, found string", "\"a\"")]
  [InlineData("2 * true", "expected int, found bool", "true")]
  [InlineData("none / 2", "expected int, found none", "none")]
  [InlineData("5 % \"x\"", "expected int, found string", "\"x\"")]
  [InlineData("1 < \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("true > 1", "expected bool, found int", "1")]
  [InlineData("1 <= none", "expected int, found none", "none")]
  [InlineData("\"a\" >= 1", "expected string, found int", "1")]
  [InlineData("[1] < [\"a\"]", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("print < print", "fn(unknown): none isn't ordered", "print")]
  [InlineData("[1: 2] < [1: 2]", "[int: int] isn't ordered", "[1: 2]")]
  public void ArithmeticAndOrdering_NeedInts(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Anything Ordered compares with <: text by character codes, bools,
  // tuples and lists item by item.
  [Theory]
  [InlineData("\"a\" < \"b\"")]
  [InlineData("false < true")]
  [InlineData("(1, \"b\") <= (1, \"c\")")]
  [InlineData("[1, 2] > [1]")]
  public void OrderedValues_Compare(string source)
  {
    AssertClean(source);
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
  [InlineData("(1 + 2) ++ \"a\"", "expected string, list or bytes, found int", "(1 + 2)")]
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
  [InlineData("1 ++ \"a\"", "expected string, list or bytes, found int", "1")]
  [InlineData("true ++ true", "expected string, list or bytes, found bool", "true")]
  [InlineData("none ++ \"a\"", "expected string, list or bytes, found none", "none")]
  public void Concat_NeedsTwoStringsOrTwoLists(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("fn f(xs: [int], ys: [int]): none { xs ++ ys }")]
  [InlineData("fn f(xs: [string]): none { xs ++ xs ++ xs }")]
  [InlineData("fn f(xs: [[int]], ys: [[int]]): none { xs ++ ys }")]
  [InlineData("fn f(xs: [int]): none { xs ++ [] }")]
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
  [InlineData("x -> y\ny + y")]
  [InlineData("([1] >> std.lists.sum) + 1")]
  [InlineData("unknown_name >> for n { n ++ n }")]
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
  [InlineData("(-5) ++ \"a\"", "expected string, list or bytes, found int", "(-5)")]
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
  [InlineData("if true { 1 } else { 2 } -> n\nn ++ \"x\"", "expected string, list or bytes, found int", "n")]
  [InlineData("if true { \"a\" } else { \"b\" } -> s\ns + 1", "expected int, found string", "s")]
  [InlineData("if true { 1 } else false { 2 } else { 3 } -> n\nn ++ \"x\"", "expected string, list or bytes, found int", "n")]
  [InlineData("if true { { } } -> n\nn + 1", "expected int, found none", "n")]
  public void AnIfWithBranchesOfOneType_HasThatType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Without an else, a false condition gives none, so a then-branch with a
  // value makes the if optional: if false { 1 } is an int?, which an int
  // can't stand in for.
  [Theory]
  [InlineData("if false { 1 } -> n\nn + 1", "expected int, found int?", "n")]
  [InlineData("(if false { \"a\" }) ++ \"b\"", "expected string, list or bytes, found string?", "(if false { \"a\" })")]
  public void AnIfWithoutAnElse_IsOptional(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // An if with an else has one type: both branches must agree (decided
  // 2026-11-03, as in Rust, Gleam and Elm), even when its value is thrown
  // away. The error points at the value the else branch produces.
  [Theory]
  [InlineData("if true { 1 } else { \"a\" }", "string", "int", "\"a\"")]
  [InlineData("if true { \"a\" } else { 1 }", "int", "string", "1")]
  [InlineData("if true { 1 } else { \"a\" } -> v", "string", "int", "\"a\"")]
  [InlineData("if true { 1 } else { true }", "bool", "int", "true")]
  [InlineData("fn f(xs: [int], ys: [string]): none { if true { xs } else { ys } }", "[string]", "[int]", "ys")]
  public void AnIfWithBranchesOfDifferentTypes_IsAnError(string source, string elseType, string thenType, string covered)
  {
    AssertError(source, $"'if' and 'else' have different types: {thenType} and {elseType}", covered);
  }

  // The error underlines the value a block produces, not the whole block,
  // inside nested blocks too.
  [Theory]
  [InlineData("5 -> n\nif n > 10 {\n  \"10\"\n} else {\n  n\n}", "n")]
  [InlineData("if true { 1 } else { 2 -> x\n\"a\" }", "\"a\"")]
  [InlineData("if true { 1 } else { { { \"a\" } } }", "\"a\"")]
  [InlineData("if true { 1 } else { (\"a\") }", "(\"a\")")]
  public void TheError_UnderlinesTheElseBranchsValue(string source, string covered)
  {
    var error = Assert.Single(Check(source));

    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // An else chain is a nested if in the else branch, so a mismatch anywhere
  // in it is found, and the error underlines the rest of the chain.
  [Theory]
  [InlineData("if true { 1 } else false { 2 } else { \"a\" }", "\"a\"")]
  [InlineData("if true { 1 } else false { \"a\" } else { \"b\" }", "false { \"a\" } else { \"b\" }")]
  public void AnElseChain_IsCheckedThroughout(string source, string covered)
  {
    var error = Assert.Single(Check(source));

    Assert.StartsWith("'if' and 'else' have different types", error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // One mistake gives one error: after it the if is unknown, so whatever
  // uses its value doesn't report again.
  [Fact]
  public void AMismatch_DoesntCascade()
  {
    var errors = Check("if true { 1 } else { \"a\" } -> v\nv + 1\nv ++ \"x\"");

    Assert.Single(errors);
  }

  // Unknown on one side, or a list against [], still fits, and the known
  // side gives the type.
  [Theory]
  [InlineData("if true { 1 } else { unknown_name } -> v\nv ++ \"x\"", "expected string, list or bytes, found int")]
  [InlineData("if true { unknown_name } else { 1 } -> v\nv ++ \"x\"", "expected string, list or bytes, found int")]
  public void UnknownInABranch_TakesTheOthersType(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("if true { [1] } else { [] }")]
  [InlineData("fn f(xs: [int]): none { if true { xs } else { [] } -> v }")]
  [InlineData("if true { unknown_name } else { \"a\" }")]
  public void BranchesThatFitEachOther_AreClean(string source)
  {
    AssertClean(source);
  }

  // A branch ending in break or continue never finishes, so it has the never
  // type and the if takes the other branch's type: the usual filter in a
  // for keeps working.
  [Theory]
  [InlineData("[1, -2] >> for x { if x < 0 { continue } else { x * 2 } }")]
  [InlineData("[1, -2] >> for x { if x < 0 { break } else { x * 2 } }")]
  [InlineData("[1, -2] >> for x { if x > 0 { x * 2 } else { continue } }")]
  [InlineData("[1, -2] >> for x { if x < 0 { \"skip\" >> print\ncontinue } else { x } }")]
  [InlineData("0 -> mut i\nwhile true { if i > 3 { break } else { i + 1 => i } }")]
  public void ABranchThatNeverFinishes_Fits(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void ANeverBranch_GivesTheOthersType()
  {
    var error = Assert.Single(Check("[1] >> for x { if x < 0 { continue } else { x * 2 } -> y\ny ++ \"z\" }"));

    Assert.Equal("expected string, list or bytes, found int", error.Message);
  }

  // Only the last statement decides: a break followed by more code is just
  // dead code before the block's real value.
  [Fact]
  public void ABreakFollowedByCode_IsNotNever()
  {
    var error = Assert.Single(Check("[1] >> for x { if x < 0 { break\n\"a\" } else { 1 } }"));

    Assert.Equal("'if' and 'else' have different types: string and int", error.Message);
  }

  // The first program that ran in Fors mixed a string and an int in its
  // else chain; the checker found it, and every branch now gives a string.
  [Fact]
  public void FizzBuzzWithAnIntBranch_IsCaught()
  {
    const string source = """
      1 -> i
      if i % 3 == 0 { "Fizz" }
      else i % 5 == 0 { "Buzz" }
      else { i } >> print
      """;

    var error = Assert.Single(Check(source));

    Assert.Equal("'if' and 'else' have different types: string and int", error.Message);
  }

  // Binds keep the type of their value, so a mistake two lines later is
  // still found.
  [Theory]
  [InlineData("5 -> x\nx + \"a\"", "expected int, found string", "\"a\"")]
  [InlineData("\"a\" -> s\ns * 2", "expected int, found string", "s")]
  [InlineData("1 < 2 -> b\nb + 1", "expected int, found bool", "b")]
  [InlineData("5 -> mut x\n-x ++ \"a\"", "expected string, list or bytes, found int", "-x")]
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

  // A mut variable that starts as none is meant to be filled in later: the
  // first value assigned tells its type (an optional of it), and until then
  // it is free; an immutable none stays none.
  [Theory]
  [InlineData("none -> mut best\n5 => best")]
  [InlineData("none -> mut best\n5 => best\nnone => best")]
  [InlineData("none -> mut best\nbest + 1")]
  [InlineData("none -> mut f\nprint => f")]
  public void AMutNone_TakesItsTypeFromWhatIsAssigned(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void AMutNone_ThenAnotherType_IsAnError()
  {
    AssertError("none -> mut best\n5 => best\n\"a\" => best", "expected int?, found string", "\"a\"");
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

  // for: the variable has the item type, and the for is a list of the
  // body's values.

  [Theory]
  [InlineData("1..=3 >> for i { i ++ \"x\" }", "expected string, list or bytes, found int", "i")]
  [InlineData("0..5 >> for i { !i }", "expected bool, found int", "i")]
  [InlineData("fn f(xs: [string]): none { xs >> for s { s + 1 } }", "expected int, found string", "s")]
  [InlineData("fn f(flags: [bool]): none { flags >> for b { b * 2 } }", "expected int, found bool", "b")]
  [InlineData("fn f(grid: [[int]]): none { grid >> for row { row >> for cell { cell ++ \"x\" } } }",
    "expected string, list or bytes, found int", "cell")]
  [InlineData("fn f(grid: [[int]]): none { grid >> for row { row + 1 } }", "expected int, found [int]", "row")]
  public void ForVariable_HasTheItemType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("0..5 >> for i { i + 1 }")]
  [InlineData("fn f(xs: [string]): none { xs >> for s { s ++ \"!\" } }")]
  [InlineData("unknown_name >> for x { x + 1 }")]
  public void ForOverItsOwnItems_IsClean(string source)
  {
    AssertClean(source);
  }

  // Only lists and ranges can be looped over, as at runtime.
  [Theory]
  [InlineData("\"abc\" >> for c { c }", "expected list, range, set, sequence or bytes, found string", "\"abc\"")]
  [InlineData("5 >> for n { n }", "expected list, range, set, sequence or bytes, found int", "5")]
  [InlineData("true >> for b { b }", "expected list, range, set, sequence or bytes, found bool", "true")]
  [InlineData("none >> for x { x }", "expected list, range, set, sequence or bytes, found none", "none")]
  [InlineData("fn f(m: [string: int]): none { m >> for e { e } }", "expected list, range, set, sequence or bytes, found [string: int]", "m")]
  [InlineData("fn g(): none { }\ng >> for x { x }", "expected list, range, set, sequence or bytes, found fn(): none", "g")]
  public void ForOverSomethingElse_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // After that error the variable is unknown, so the body doesn't report
  // again.
  [Fact]
  public void ForOverSomethingElse_GivesOneError()
  {
    Assert.Single(Check("\"abc\" >> for c { c + 1 }"));
  }

  // A for is always a list of its body's values (decided 2026-11-03: a body
  // giving none skips the round, so the list may be empty, but it is a list).
  [Theory]
  [InlineData("(1..=3 >> for i { i * i }) + 1", "expected int, found [int]")]
  [InlineData("(1..=3 >> for i { unknown_name }) + 1", "expected int, found [unknown]")]
  [InlineData("(1..3 >> for i { }) + 1", "expected int, found [unknown]")]
  [InlineData("(1..3 >> for i { continue }) + 1", "expected int, found [unknown]")]
  [InlineData("(unknown_name >> for i { i }) + 1", "expected int, found [unknown]")]
  public void ForGivesAList(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("1..=3 >> for i { i * 2 } -> squares\nsquares ++ \"a\"", "expected [int], found string", "\"a\"")]
  [InlineData("1..=5 >> for i { if i % 2 == 0 { continue } else { i } } -> odds\nodds ++ \"x\"",
    "expected [int], found string", "\"x\"")]
  [InlineData("1..3 >> for i { i } >> for j { j ++ \"x\" }", "expected string, list or bytes, found int", "j")]
  [InlineData("fn f(xs: [string]): none { xs >> for s { s ++ \"!\" } -> loud\nloud >> for t { t + 1 } }",
    "expected int, found string", "t")]
  public void ForsListType_FlowsOn(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // then: the variable has the value's type, and the then has the body's.
  [Theory]
  [InlineData("(5 >> then n { n * 2 }) ++ \"x\"", "expected string, list or bytes, found int", "(5 >> then n { n * 2 })")]
  [InlineData("\"a\" >> then s { s ++ \"!\" } -> t\nt + 1", "expected int, found string", "t")]
  [InlineData("(5 >> then n { }) + 1", "expected int, found none", "(5 >> then n { })")]
  [InlineData("5 >> then n { n * 2 } >> then m { m ++ \"x\" }", "expected string, list or bytes, found int", "m")]
  public void ThenHasItsBodysType(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Ranges: both bounds are ints, and the range has its own type.

  [Theory]
  [InlineData("\"a\"..3", "expected int, found string", "\"a\"")]
  [InlineData("1..\"3\"", "expected int, found string", "\"3\"")]
  [InlineData("1..=true", "expected int, found bool", "true")]
  [InlineData("none..3", "expected int, found none", "none")]
  [InlineData("[1]..3", "expected int, found [int]", "[1]")]
  public void RangeBounds_MustBeInts(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("(1..3) + 1", "expected int, found range")]
  [InlineData("(1..3) ++ \"a\"", "expected string, list or bytes, found range")]
  [InlineData("(1..3) == [1, 2]", "expected range, found [int]")]
  [InlineData("1..3 -> r\nr == 1", "expected range, found int")]
  public void ARange_HasTheRangeType(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("0..unknown_name")]
  [InlineData("(1..3) == (1..=2)")]
  [InlineData("1..=3 -> r\nr >> for i { i + 1 }")]
  public void RangesThatFit_AreClean(string source)
  {
    AssertClean(source);
  }

  // List literals: the items must fit the first known item's type (a mixed
  // list is an error, decided 2026-11-02), and the list has that item type.

  [Theory]
  [InlineData("[1, \"a\"]", "expected int, found string", "\"a\"")]
  [InlineData("[\"a\", 1]", "expected string, found int", "1")]
  [InlineData("[1, [1]]", "expected int, found [int]", "[1]")]
  [InlineData("[[1], [\"a\"]]", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("[unknown_name, 1, \"a\"]", "expected int, found string", "\"a\"")]
  [InlineData("[1, 2, 3, 4, \"a\"]", "expected int, found string", "\"a\"")]
  public void AMixedList_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Fact]
  public void EveryItemThatDoesntFit_IsReported()
  {
    var errors = Check("[1, \"a\", 2, \"b\"]");

    Assert.Equal(["\"a\"", "\"b\""], errors.Select(e => "[1, \"a\", 2, \"b\"]"[e.Span.Start.Index..e.Span.End.Index]));
  }

  [Theory]
  [InlineData("[1, 2] + 1", "expected int, found [int]")]
  [InlineData("[\"a\"] + 1", "expected int, found [string]")]
  [InlineData("[[1], [2]] + 1", "expected int, found [[int]]")]
  [InlineData("[] + 1", "expected int, found [unknown]")]
  [InlineData("[unknown_name] + 1", "expected int, found [unknown]")]
  [InlineData("[[1], []] + 1", "expected int, found [[int]]")]
  [InlineData("[1] == 1", "expected [int], found int")]
  [InlineData("[1] ++ [\"a\"]", "expected [int], found [string]")]
  [InlineData("fn f(xs: [int]): none { xs ++ [\"a\"] }", "expected [int], found [string]")]
  public void AListLiteral_HasItsItemsType(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("[1, 2, 3]")]
  [InlineData("[]")]
  [InlineData("[[1], [], [2, 3]]")]
  [InlineData("[1, unknown_name, 2]")]
  [InlineData("[1, 2] ++ [3]")]
  [InlineData("[1, 2] ++ []")]
  [InlineData("[1, 2] == [1, 2]")]
  [InlineData("[1 + 2, -3, 4 * 5]")]
  public void ListsOfOneKind_AreClean(string source)
  {
    AssertClean(source);
  }

  // The item type reaches a for over the list, two steps away.
  [Fact]
  public void AListsItemType_ReachesAForOverIt()
  {
    AssertError("[\"1\", \"2\", \"3\"] -> list\nlist >> for x { x * 2 }", "expected int, found string", "x");
  }

  // Map literals: keys of one type and values of one type, each mismatch
  // reported at its own key or value.

  [Theory]
  [InlineData("[1: \"a\", \"b\": \"c\"]", "expected int, found string", "\"b\"")]
  [InlineData("[1: \"a\", 2: 3]", "expected string, found int", "3")]
  [InlineData("[\"x\": [1, 2], \"y\": [:]]", "expected [int], found [unknown: unknown]", "[:]")]
  [InlineData("[unknown_name: 1, \"a\": 2, 3: 4]", "expected string, found int", "3")]
  [InlineData("[1: unknown_name, 2: \"a\", 3: true]", "expected string, found bool", "true")]
  public void AMixedMap_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Fact]
  public void AMismatchedKeyAndValue_AreBothReported()
  {
    var errors = Check("[1: \"a\", \"b\": 2]");

    Assert.Equal(["expected int, found string", "expected string, found int"], errors.Select(e => e.Message));
  }

  [Theory]
  [InlineData("[1: \"a\"] + 1", "expected int, found [int: string]")]
  [InlineData("[:] + 1", "expected int, found [unknown: unknown]")]
  [InlineData("[[1]: [\"k\": true]] + 1", "expected int, found [[int]: [string: bool]]")]
  [InlineData("[\"a\": 1] == [1: \"a\"]", "expected [string: int], found [int: string]")]
  [InlineData("[\"a\": 1] >> for e { e }", "expected list, range, set, sequence or bytes, found [string: int]")]
  public void AMapLiteral_HasItsKeyAndValueTypes(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("[1: \"a\", 2: \"b\"]")]
  [InlineData("[:]")]
  [InlineData("[\"a\": [1], \"b\": []]")]
  [InlineData("[1: unknown_name, unknown_name: \"a\"]")]
  [InlineData("[\"a\": 1] == [\"b\": 2]")]
  [InlineData("[:] -> mut m\n[\"a\": 1] => m")]
  public void MapsOfOneKind_AreClean(string source)
  {
    AssertClean(source);
  }

  // Calls: each argument must fit its parameter, the count must match, and
  // the call has the function's return type.

  private const string Double = "fn double(n: int): int { n * 2 }\n";

  [Theory]
  [InlineData(Double + "double(\"a\")", "expected int, found string", "\"a\"")]
  [InlineData(Double + "\"a\" >> double", "expected int, found string", "\"a\"")]
  [InlineData(Double + "true >> double >> double", "expected int, found bool", "true")]
  [InlineData("fn add(a: int, b: string): none { }\nadd(1, 2)", "expected string, found int", "2")]
  [InlineData("fn add(a: int, b: string): none { }\n1 >> add(true)", "expected string, found bool", "true")]
  [InlineData("fn first(xs: [int]): none { }\n[\"a\"] >> first", "expected [int], found [string]", "[\"a\"]")]
  [InlineData(Double + "double(unknown_name ++ \"x\")", "expected int, found string", "unknown_name ++ \"x\"")]
  public void AnArgumentThatDoesntFit_IsReportedAtTheArgument(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData(Double + "double(1, 2)", "'double' takes 1 argument, got 2", "double(1, 2)")]
  [InlineData(Double + "double()", "'double' takes 1 argument, got 0", "double()")]
  [InlineData(Double + "1 >> double(2)", "'double' takes 1 argument, got 2", "1 >> double(2)")]
  [InlineData("fn add(a: int, b: int): int { a + b }\nadd(1)", "'add' takes 2 arguments, got 1", "add(1)")]
  [InlineData("fn one(): int { 1 }\none(1)", "'one' takes 0 arguments, got 1", "one(1)")]
  [InlineData("(fn(x: int): int { x })(1, 2)", "this function takes 1 argument, got 2", "(fn(x: int): int { x })(1, 2)")]
  public void TheWrongNumberOfArguments_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Arguments are checked whatever the callee is, so errors inside them are
  // found when the count is wrong, the callee is unknown or not a function.
  [Theory]
  [InlineData(Double + "double(1 + \"a\", 2)", 2)]
  [InlineData("print(1 + \"a\")", 1)]
  [InlineData("(1 + \"a\") >> std.strings.trim", 2)]
  [InlineData("unknown_name(1 + \"a\", true && 1)", 2)]
  [InlineData("1 -> f\nf(1 + \"a\")", 2)]
  public void ErrorsInsideArguments_AreAlwaysFound(string source, int errors)
  {
    Assert.Equal(errors, Check(source).Length);
  }

  [Theory]
  [InlineData("1 -> f\nf(2)", "expected function, found int", "f")]
  [InlineData("\"f\" -> s\ns()", "expected function, found string", "s")]
  [InlineData("[1] -> xs\nxs(0)", "expected function, found [int]", "xs")]
  [InlineData("5(1)", "expected function, found int", "5")]
  public void CallingSomethingElse_IsAnError(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData(Double + "(5 >> double) ++ \"x\"", "expected string, list or bytes, found int")]
  [InlineData("fn greet(): string { \"hi\" }\ngreet() + 1", "expected int, found string")]
  [InlineData("fn nothing() { }\nnothing() + 1", "expected int, found none")]
  [InlineData("fn pair(): [int] { [] }\npair() + 1", "expected int, found [int]")]
  [InlineData(Double + "fn show(s: string): none { }\n5 >> double >> show", "expected string, found int")]
  [InlineData(Double + "[1, 2] >> for n { n >> double } -> xs\nxs ++ \"a\"", "expected [int], found string")]
  [InlineData(Double + "5 >> double -> d\nd ++ \"x\"", "expected string, list or bytes, found int")]
  public void ACall_HasTheReturnType(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData(Double + "5 >> double >> double")]
  [InlineData(Double + "double(unknown_name)")]
  [InlineData("fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n10 >> fib")]
  [InlineData("fn even(n: int): bool { if n == 0 { true } else { odd(n - 1) } }\nfn odd(n: int): bool { if n == 0 { false } else { even(n - 1) } }")]
  [InlineData(Double + "unknown_name >> double")]
  public void CallsThatFit_AreClean(string source)
  {
    AssertClean(source);
  }

  // Functions are registered before anything is checked, so a call above
  // the declaration is checked too.
  [Fact]
  public void ACallAboveTheFunction_IsChecked()
  {
    AssertError("double(\"a\")\n" + Double, "expected int, found string", "\"a\"");
  }

  // A function used as a value keeps its type.
  [Theory]
  [InlineData(Double + "double -> f\nf(\"a\")", "expected int, found string", "\"a\"")]
  [InlineData(Double + "fn apply(f: fn(int): int, x: int): int { f(x) }\napply(double, \"a\")", "expected int, found string", "\"a\"")]
  [InlineData("fn apply(f: fn(int): int, x: int): int { f(x) }\napply(5, 1)", "expected fn(int): int, found int", "5")]
  [InlineData("fn g(s: string): int { 1 }\nfn apply(f: fn(int): int): int { 1 }\napply(g)", "expected fn(int): int, found fn(string): int", "g")]
  [InlineData("fn apply(f: fn(int): string): string { f(1) }\nfn h(): none { (apply(fn(x: int): string { \"a\" })) + 1 }", "expected int, found string", "(apply(fn(x: int): string { \"a\" }))")]
  public void FunctionValues_KeepTheirTypes(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A lambda called on the spot is checked like any call.
  [Theory]
  [InlineData("(fn(x: int): int { x * 2 })(\"a\")", "expected int, found string", "\"a\"")]
  [InlineData("(fn(x: int): string { \"a\" })(1) + 1", "expected int, found string", "(fn(x: int): string { \"a\" })(1)")]
  public void ALambdaCalledOnTheSpot_IsChecked(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // Prelude natives: their types come from the declarations in
  // Std/prelude.fors. A type parameter is unknown, and a native with several
  // shapes takes unknown arguments and gives the return type its shapes
  // agree on (unknown when they don't).

  [Theory]
  [InlineData(Double + "[1, 2, 3] -> mut list\nlist >> for n { n >> double >> string } => list", "expected [int], found [string]", "list >> for n { n >> double >> string }")]
  [InlineData(Double + "[1, 2, 3] -> mut list\nlist >> for n { n >> string >> double } => list", "expected int, found string", "n >> string")]
  [InlineData("\"a\" -> name\nname == \"a\" >> print", "expected string, found none", "\"a\" >> print")]
  [InlineData("(1 >> print) + 1", "expected int, found none", "(1 >> print)")]
  [InlineData("(\"x\" >> write >> string) ++ 1", "expected string, found int", "1")]
  [InlineData("([1, 2] >> length) ++ \"a\"", "expected string, list or bytes, found int", "([1, 2] >> length)")]
  [InlineData("(\"5\" >> int) ++ \"a\"", "expected string, list or bytes, found int", "(\"5\" >> int)")]
  [InlineData("([1] >> has(1)) + 1", "expected int, found bool", "([1] >> has(1))")]
  [InlineData("([1] >> push(2)) + 1", "expected int, found [int]", "([1] >> push(2))")]
  public void PreludeNatives_HaveTypes(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("print(1, 2)", "'print' takes 1 argument, got 2", "print(1, 2)")]
  [InlineData("[1] >> length(2)", "'length' takes 1 argument, got 2", "[1] >> length(2)")]
  [InlineData("[1] >> get", "'get' takes 2 arguments, got 1", "[1] >> get")]
  [InlineData("5 >> print(\"a\")", "'print' takes 1 argument, got 2", "5 >> print(\"a\")")]
  public void PreludeNatives_CheckTheirArity(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("([\"a\": 1] >> get(\"a\") ?? 0) + 1")]
  [InlineData("\"5\" >> int >> string >> print")]
  [InlineData("[1, 2] >> length >> print")]
  [InlineData("print -> p\n\"a\" >> p")]
  public void WhatTheNativesDontPinDown_StaysUnknown(string source)
  {
    AssertClean(source);
  }

  // A program's own function, or a top-level variable, with a native's name
  // replaces the native, as in the compiler.
  [Theory]
  [InlineData("fn print(n: int): int { n }\n(5 >> print) + 1")]
  [InlineData("fn length(s: string): string { s }\n(\"a\" >> length) ++ \"b\"")]
  [InlineData("fn print(n: int): int { n }\nprint(1) + 1")]
  public void AFunctionWithANativesName_ReplacesIt(string source)
  {
    AssertClean(source);
  }

  [Fact]
  public void AFunctionWithANativesName_IsCheckedByItsOwnType()
  {
    AssertError("fn print(n: int): int { n }\n\"a\" >> print", "expected int, found string", "\"a\"");
  }

  [Fact]
  public void AVariableWithANativesName_ReplacesIt()
  {
    AssertError("5 -> length\nlength ++ \"a\"", "expected string, list or bytes, found int", "length");
  }

  // Module natives are found by their full path.

  [Theory]
  [InlineData("(\"a,b\" >> std.strings.split(\",\")) + 1", "expected int, found [string]", "(\"a,b\" >> std.strings.split(\",\"))")]
  [InlineData("(-5 >> std.math.abs) ++ \"a\"", "expected string, list or bytes, found int", "(-5 >> std.math.abs)")]
  [InlineData("5 >> std.strings.trim", "expected string, found int", "5")]
  [InlineData("\"a\" >> std.strings.split(1)", "expected string, found int", "1")]
  [InlineData("\"a\" >> std.strings.split", "'std.strings.split' takes 2 arguments, got 1", "\"a\" >> std.strings.split")]
  [InlineData("std.math.clamp(1, 2)", "'std.math.clamp' takes 3 arguments, got 2", "std.math.clamp(1, 2)")]
  [InlineData("[1, 2, 3] -> mut xs\n\"1 2\" >> std.strings.words => xs", "expected [int], found [string]", "\"1 2\" >> std.strings.words")]
  public void ModuleNatives_HaveTypes(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // A path that isn't a native is the compiler's to report; a native with
  // several shapes gives what they agree on, unknown for lists.max.
  [Theory]
  [InlineData("\"a\" >> std.strings.splitt(\",\")")]
  [InlineData("(std.math.sum_range(1..4)) + 1")]
  [InlineData("\"a b\" >> std.strings.words >> for w { w ++ \"!\" }")]
  public void ModulePathsThatDontReport_AreClean(string source)
  {
    AssertClean(source);
  }

  // Names from use: a used module stands for its path, and a used member is
  // a name with the native's type, renamed or not.

  [Theory]
  [InlineData("use std.strings\n5 >> strings.trim", "expected string, found int", "5")]
  [InlineData("use std.strings -> s\n5 >> s.trim", "expected string, found int", "5")]
  [InlineData("use std.strings.split\n\"a\" >> split(1)", "expected string, found int", "1")]
  [InlineData("use std.strings.split -> cut\n\"a\" >> cut(1)", "expected string, found int", "1")]
  [InlineData("use std.strings.{split, trim}\n5 >> trim", "expected string, found int", "5")]
  [InlineData("use std.strings.{split -> cut, trim}\n(\"a\" >> cut(\",\")) + 1", "expected int, found [string]", "(\"a\" >> cut(\",\"))")]
  [InlineData("use std.math\n(-1 >> math.abs) ++ \"a\"", "expected string, list or bytes, found int", "(-1 >> math.abs)")]
  [InlineData("use std.strings.lines -> print\n5 >> print", "expected string, found int", "5")]
  public void UsedNames_HaveTheNativesTypes(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("use std.strings\n\"a\" >> strings.split", "'strings.split' takes 2 arguments, got 1")]
  [InlineData("use std.strings.split -> cut\n\"a\" >> cut", "'cut' takes 2 arguments, got 1")]
  public void UsedNames_CheckTheirArity(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Theory]
  [InlineData("use std.strings\n\"a\" >> strings.splitt(\",\")")]
  [InlineData("use std.strng\n5 >> strng.trim")]
  [InlineData("use std.strings.{splitt}\n5 >> splitt")]
  [InlineData("use std.strings.split -> cut\n5 >> split")]
  [InlineData("use std.strings.split\nfn f(split: int): int { split + 1 }")]
  [InlineData("use std.strings.trim\n[1] >> for trim { trim + 1 }")]
  public void WhatUseDoesntBringIn_StaysQuiet(string source)
  {
    AssertClean(source);
  }

  // Generic natives: a call picks the shape whose first parameter fits the
  // first argument, works out each type parameter from the arguments (the
  // first argument that pins one down wins), checks the arguments against
  // what that gives and has the return type it gives.

  [Theory]
  [InlineData("([1, 2] >> get(0)) ++ \"a\"", "expected string, list or bytes, found int?", "([1, 2] >> get(0))")]
  [InlineData("([\"a\"] >> get(0)) + 1", "expected int, found string?", "([\"a\"] >> get(0))")]
  [InlineData("([\"a\": [1]] >> get(\"a\")) + 1", "expected int, found [int]?", "([\"a\": [1]] >> get(\"a\"))")]
  [InlineData("((1..3) >> get(0)) ++ \"a\"", "expected string, list or bytes, found int?", "((1..3) >> get(0))")]
  [InlineData("([1] >> get_or(5, 0)) ++ \"a\"", "expected string, list or bytes, found int", "([1] >> get_or(5, 0))")]
  [InlineData("(5 >> dbg) ++ \"a\"", "expected string, list or bytes, found int", "(5 >> dbg)")]
  [InlineData("([1, 2] >> std.lists.max) ++ \"a\"", "expected string, list or bytes, found int?", "([1, 2] >> std.lists.max)")]
  [InlineData("([\"b\", \"a\"] >> std.lists.sort) + 1", "expected int, found [string]", "([\"b\", \"a\"] >> std.lists.sort)")]
  [InlineData("([] >> push(1)) + 1", "expected int, found [int]", "([] >> push(1))")]
  [InlineData("([\"a\": 1] >> set(\"b\", 2)) + 1", "expected int, found [string: int]", "([\"a\": 1] >> set(\"b\", 2))")]
  [InlineData("([\"a\": 1] >> std.maps.keys) + 1", "expected int, found [string]", "([\"a\": 1] >> std.maps.keys)")]
  [InlineData("([\"a\": 1] >> std.maps.values) + 1", "expected int, found [int]", "([\"a\": 1] >> std.maps.values)")]
  public void GenericNatives_GiveTheTypeTheirArgumentsPinDown(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  [Theory]
  [InlineData("[1] >> push(\"a\")", "expected int, found string", "\"a\"")]
  [InlineData("[\"a\": 1] >> get(1)", "expected string, found int", "1")]
  [InlineData("[\"a\": 1] >> set(\"b\", \"c\")", "expected int, found string", "\"c\"")]
  [InlineData("[1] >> has(\"a\")", "expected int, found string", "\"a\"")]
  [InlineData("[1] >> get_or(0, \"a\")", "expected int, found string", "\"a\"")]
  [InlineData("[1, 2] -> mut xs\nxs >> push(\"a\") => xs", "expected int, found string", "\"a\"")]
  [InlineData("[1, 2] -> mut xs\n[\"a\"] >> push(\"b\") => xs", "expected [int], found [string]", "[\"a\"] >> push(\"b\")")]
  public void AnArgumentThatDoesntFitWhatTIs_IsReported(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // When no shape takes the first argument, the error lists what would fit,
  // by kind for shapes that take any list or map.
  [Theory]
  [InlineData("5 >> get(0)", "expected list, range, map or bytes, found int", "5")]
  [InlineData("5 >> push(1)", "expected list or set, found int", "5")]
  [InlineData("[1] >> remove(0)", "expected map or set, found [int]", "[1]")]
  [InlineData("true >> length", "expected string, list, range, map, set or bytes, found bool", "true")]
  [InlineData("true >> std.lists.sort", "expected list, found bool", "true")]
  [InlineData("5 >> std.lists.sum", "expected list, found int", "5")]
  [InlineData("true >> int", "expected string, int or float, found bool", "true")]
  public void NoShapeThatFits_IsReportedAtTheFirstArgument(string source, string message, string covered)
  {
    AssertError(source, message, covered);
  }

  // What the arguments don't pin down stays unknown and never reports.
  [Theory]
  [InlineData("unknown_name >> get(0) >> print")]
  [InlineData("(unknown_name >> get(0)) + 1")]
  [InlineData("(unknown_name >> get(0)) ++ \"a\"")]
  [InlineData("[] >> push(unknown_name) >> print")]
  [InlineData("([] >> get(0)) + 1")]
  [InlineData("([] >> get(0)) ++ \"a\"")]
  [InlineData("[[1], []] >> get(1) ?? [] >> push(2) >> print")]
  [InlineData("[1] >> push(unknown_name) >> print")]
  [InlineData("print -> p\n5 >> p")]
  [InlineData("push -> add\n[1] >> add(\"a\")")]
  [InlineData("unknown_name >> get(\"1\") >> print")]
  [InlineData("unknown_name >> get_or(\"a\", 0) >> print")]
  [InlineData("unknown_name >> set(\"k\", true) >> print")]
  public void WhatTheArgumentsDontPinDown_StaysUnknown(string source)
  {
    AssertClean(source);
  }

  // With several shapes and an unknown first argument, no shape is picked,
  // but the return type the shapes agree on still holds.
  [Fact]
  public void AnUnknownFirstArgument_StillGivesTheSharedReturnType()
  {
    AssertError("(unknown_name >> has(\"x\")) + 1", "expected int, found bool", "(unknown_name >> has(\"x\"))");
  }

  // A native used through use keeps its shapes; a function of the program's
  // own with a native's name has none.
  [Theory]
  [InlineData("use std.maps.keys\n([\"a\": 1] >> keys) + 1", "expected int, found [string]")]
  [InlineData("use std.lists\n([\"a\"] >> lists.sort) + 1", "expected int, found [string]")]
  public void UsedGenericNatives_KeepTheirShapes(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Check(source)).Message);
  }

  [Fact]
  public void AFunctionWithAGenericNativesName_IsCheckedByItsOwnType()
  {
    AssertClean("fn get(s: string, n: int): string { s }\n(\"a\" >> get(1)) ++ \"b\"");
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
}

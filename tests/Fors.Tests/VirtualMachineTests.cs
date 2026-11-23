namespace Fors.Tests;

// Programs run end to end through Pipeline.Run, the way the CLI runs them,
// and the tests compare what they print. Output uses "\n" line endings so
// the expected text is the same on every system.
public class VirtualMachineTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  // Runs a program that must not fail and returns what it printed.
  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  // Runs a program that must fail with exactly one error.
  private static Diagnostic RunError(string source) =>
    Assert.Single(RunWithDiagnostics(source).Diagnostics);

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  [Fact]
  public void EmptyProgram_PrintsNothing()
  {
    Assert.Equal("", Run(""));
  }

  [Fact]
  public void ProgramWithoutPrint_PrintsNothing()
  {
    Assert.Equal("", Run("1 + 2\n\"a\" ++ \"b\""));
  }

  [Theory]
  [InlineData("1 + 2 * 3", "7")]
  [InlineData("(1 + 2) * 3", "9")]
  [InlineData("2 * 3 + 4 * 5", "26")]
  [InlineData("10 - 4", "6")]
  [InlineData("4 - 10", "-6")]
  [InlineData("10 - 4 - 3", "3")]
  [InlineData("100 / 10 / 5", "2")]
  [InlineData("7 % 3", "1")]
  [InlineData("-5", "-5")]
  [InlineData("- -5", "5")]
  [InlineData("-(2 + 3)", "-5")]
  [InlineData("0", "0")]
  public void Arithmetic_PrintsTheResult(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  // Division and remainder follow C#: division truncates toward zero, and
  // the remainder takes the sign of the left operand.
  [Theory]
  [InlineData("7 / 2", "3")]
  [InlineData("-7 / 2", "-3")]
  [InlineData("7 / -2", "-3")]
  [InlineData("-7 % 2", "-1")]
  [InlineData("7 % -2", "1")]
  [InlineData("0 / 5", "0")]
  [InlineData("0 % 5", "0")]
  public void Division_TruncatesTowardZero(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  [Theory]
  [InlineData("\"a\" ++ \"b\"", "ab")]
  [InlineData("\"b\" ++ \"a\"", "ba")]
  [InlineData("\"Fizz\" ++ \"Buzz\" ++ \"!\"", "FizzBuzz!")]
  [InlineData("\"\" ++ \"x\"", "x")]
  public void Concat_JoinsLeftThenRight(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  // >> binds tighter than the comparisons, so they need parentheses before
  // being piped into print.
  [Theory]
  [InlineData("1 < 2", "true")]
  [InlineData("2 < 1", "false")]
  [InlineData("2 < 2", "false")]
  [InlineData("2 <= 2", "true")]
  [InlineData("3 > 2", "true")]
  [InlineData("2 > 3", "false")]
  [InlineData("2 >= 2", "true")]
  [InlineData("1 >= 2", "false")]
  [InlineData("1 + 1 == 2", "true")]
  [InlineData("1 != 1", "false")]
  public void Comparison_PrintsABool(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  [Theory]
  [InlineData("\"x\" == \"x\"", "true")]
  [InlineData("\"x\" == \"y\"", "false")]
  [InlineData("\"a\" ++ \"b\" == \"ab\"", "true")]
  [InlineData("true == true", "true")]
  [InlineData("true != false", "true")]
  [InlineData("[1, 2] == [1, 2]", "true")]
  [InlineData("none == none", "true")]
  public void Equality_ComparesValuesOfOneKind(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  // Comparing values of different kinds is a compile error (decided
  // 2026-11-03), as in Rust, Go and Kotlin: the right side must fit the
  // left. Once natives have types, it also catches name == "x" >> print,
  // which compares with print's none.
  [Theory]
  [InlineData("1 == \"1\"", "\"1\"", "expected int, found string")]
  [InlineData("1 != \"1\"", "\"1\"", "expected int, found string")]
  [InlineData("0 == false", "false", "expected int, found bool")]
  [InlineData("1 == none", "none", "expected int, found none")]
  [InlineData("\"none\" == none", "none", "expected string, found none")]
  public void EqualityAcrossKinds_IsACompileError(string expression, string covered, string message)
  {
    var source = $"({expression}) >> print";
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, Covered(source, error.Span));
  }

  [Theory]
  [InlineData("!true", "false")]
  [InlineData("!false", "true")]
  [InlineData("!!true", "true")]
  [InlineData("!(1 < 2)", "false")]
  public void Not_FlipsABool(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void Print_WritesStringsWithoutQuotes()
  {
    Assert.Equal("Fizz\n", Run("\"Fizz\" >> print"));
  }

  [Fact]
  public void Print_OfTheEmptyString_WritesAnEmptyLine()
  {
    Assert.Equal("\n", Run("\"\" >> print"));
  }

  // print pushes none after printing, so its own result can be printed.
  [Fact]
  public void Print_ReturnsNone()
  {
    Assert.Equal("1\nnone\n", Run("1 >> print >> print"));
  }

  [Fact]
  public void Print_BothCallForms_PrintTheSame()
  {
    Assert.Equal("7\n7\n", Run("print(1 + 2 * 3)\n1 + 2 * 3 >> print"));
  }

  [Fact]
  public void Statements_RunInOrder()
  {
    Assert.Equal("1\n2\n3\n", Run("1 >> print\n2 >> print\n3 >> print"));
  }

  // Each statement pops its value, so a long program never fills the stack.
  [Fact]
  public void ManyStatements_KeepTheStackBalanced()
  {
    var source = string.Join("\n", Enumerable.Repeat("1 + 2", 1000)) + "\n\"done\" >> print";

    Assert.Equal("done\n", Run(source));
  }

  [Theory]
  [InlineData("1 + \"a\"", "expected int, found string")]
  [InlineData("\"a\" - 1", "expected int, found string")]
  [InlineData("true * 2", "expected int, found bool")]
  [InlineData("\"a\" ++ 1", "expected string, found int")]
  [InlineData("1 ++ 2", "expected string, list or bytes, found int")]
  [InlineData("true ++ [1]", "expected string, list or bytes, found bool")]
  [InlineData("\"a\" ++ [1]", "expected string, found [int]")]
  [InlineData("[1] ++ \"a\"", "expected [int], found string")]
  [InlineData("[1] + 2", "expected int, found [int]")]
  [InlineData("-\"a\"", "expected int, found string")]
  [InlineData("!1", "expected bool, found int")]
  [InlineData("1 < \"a\"", "expected int, found string")]
  [InlineData("1 + (1 >> print)", "expected int, found none")]
  public void WrongKind_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // The error points at the operation that failed, not just at an operand.
  // The failures are ones the type checker can't see, which only happen
  // while the program runs.
  [Theory]
  [InlineData("9223372036854775807 + 1", "9223372036854775807 + 1")]
  [InlineData("2 * (9223372036854775807 + 1)", "9223372036854775807 + 1")]
  [InlineData("-(-9223372036854775807 - 1) * 2", "-(-9223372036854775807 - 1)")]
  [InlineData("10 / (5 - 5)", "10 / (5 - 5)")]
  public void RuntimeError_SpansTheFailingOperation(string source, string covered)
  {
    Assert.Equal(covered, Covered(source, RunError(source).Span));
  }

  [Fact]
  public void RuntimeError_PointsAtItsLine()
  {
    var error = RunError("1 >> print\n2 >> print\n3 / 0");

    Assert.Equal((3, 1), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Theory]
  [InlineData("5 / 0")]
  [InlineData("5 % 0")]
  [InlineData("0 / 0")]
  [InlineData("5 / (2 - 2)")]
  public void DivisionByZero_IsARuntimeError(string source)
  {
    Assert.Equal("division by zero", RunError(source).Message);
  }

  [Theory]
  [InlineData("9223372036854775807 + 1")]
  [InlineData("-9223372036854775807 - 2")]
  [InlineData("10000000000 * 10000000000")]
  [InlineData("-(-9223372036854775807 - 1)")]
  [InlineData("(-9223372036854775807 - 1) / -1")]
  [InlineData("(-9223372036854775807 - 1) % -1")]
  public void Overflow_IsARuntimeError(string source)
  {
    Assert.Equal("integer overflow", RunError(source).Message);
  }

  [Theory]
  [InlineData("9223372036854775807", "9223372036854775807")]
  [InlineData("-9223372036854775807 - 1", "-9223372036854775808")]
  [InlineData("46340 * 46340", "2147395600")]
  public void LargestAndSmallestInts_StillWork(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  // A runtime error stops the program: what was printed before stays, and
  // nothing after the failing statement runs.
  [Fact]
  public void RuntimeError_StopsTheProgram()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"before\" >> print\n5 / 0 >> print\n\"after\" >> print");

    Assert.Equal("before\n", output);
    Assert.Single(diagnostics);
  }

  [Fact]
  public void RuntimeError_InsideAStatement_StopsBeforeItsPrint()
  {
    var (output, _) = RunWithDiagnostics("1 + \"a\" >> print");

    Assert.Equal("", output);
  }

  // Deeply right-nested expressions keep every left operand on the stack;
  // 300 of them fit easily. Running out of stack is tested with deep
  // recursion, since an expression deep enough would first exhaust the
  // parser's own recursion. It runs on a stack the size the CLI uses: the
  // test runner's own thread may be too small for 300 levels, as on
  // Windows, where compiling them then stops at the depth check instead.
  [Fact]
  public void DeeplyNestedExpression_Runs()
  {
    var source = string.Concat(Enumerable.Repeat("1 + (", 300)) + "1" + new string(')', 300) + " >> print";
    (string Output, IReadOnlyList<Diagnostic> Diagnostics) result = ("", []);
    var thread = new Thread(() => result = RunWithDiagnostics(source), 256 * 1024 * 1024);

    thread.Start();
    thread.Join();

    Assert.Empty(result.Diagnostics);
    Assert.Equal("301\n", result.Output);
  }

  [Fact]
  public void DeepButFittingExpression_Runs()
  {
    var source = string.Concat(Enumerable.Repeat("1 + (", 100)) + "1" + new string(')', 100) + " >> print";

    Assert.Equal("101\n", Run(source));
  }

  [Fact]
  public void CompileError_RunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"first\" >> print\nfoo(1)");

    Assert.Equal("", output);
    Assert.Equal("'foo' is not defined", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void ParseError_RunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"first\" >> print\n1 +");

    Assert.Equal("", output);
    Assert.Contains("expected an expression", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void Variable_HoldsItsValue()
  {
    Assert.Equal("hello, world!\n", Run("\"world\" -> name\n\"hello, \" ++ name ++ \"!\" >> print"));
  }

  [Fact]
  public void Variable_CanBeReadManyTimes()
  {
    Assert.Equal("10\n", Run("5 -> x\nx + x >> print"));
  }

  [Fact]
  public void MutableVariable_CanBeReassigned()
  {
    Assert.Equal("3\n", Run("0 -> mut count\ncount + 1 => count\ncount + 1 => count\ncount + 1 => count\ncount >> print"));
  }

  [Fact]
  public void Reassignment_IsSeenByLaterReads()
  {
    Assert.Equal("1\n2\n", Run("1 -> mut x\nx >> print\n2 => x\nx >> print"));
  }

  // A read copies the value, so binding x to y and then changing x leaves y
  // as it was.
  [Fact]
  public void Reassignment_DoesNotChangeACopyTakenEarlier()
  {
    Assert.Equal("1\n", Run("1 -> mut x\nx -> y\n2 => x\ny >> print"));
  }

  [Fact]
  public void Shadowing_UsesTheOldValueAndThenTheNewOne()
  {
    Assert.Equal("1\n2\n", Run("1 -> x\nx >> print\nx + 1 -> x\nx >> print"));
  }

  [Fact]
  public void Shadowing_CanChangeTheKind()
  {
    Assert.Equal("5\nfive\n", Run("5 -> x\nx >> print\n\"five\" -> x\nx >> print"));
  }

  [Fact]
  public void ManyVariables_DoNotUseTheStack()
  {
    var binds = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"{i} -> v{i}"));

    Assert.Equal("299\n", Run(binds + "\nv299 >> print"));
  }

  [Fact]
  public void NameError_RunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"first\" >> print\n1 -> x\n2 => x");

    Assert.Equal("", output);
    Assert.Equal("'x' is not mutable", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void WrongKindInAVariable_IsARuntimeError()
  {
    Assert.Equal("expected int, found string", RunError("\"a\" -> x\nx + 1").Message);
  }

  // The compiler reports errors in function bodies after the statements;
  // the pipeline still returns the diagnostics in file order.
  [Fact]
  public void CompileErrors_ComeInFileOrder()
  {
    var (_, diagnostics) = RunWithDiagnostics("fn f(): int { y }\nx");

    Assert.Equal([1, 2], diagnostics.Select(d => d.Span.Start.Line));
  }

  [Theory]
  [InlineData("{ 1 + 2 } >> print", "3")]
  [InlineData("{} >> print", "none")]
  [InlineData("{ 1\n2 } >> print", "2")]
  [InlineData("{ { 5 } } >> print", "5")]
  [InlineData("{ \"a\" ++ \"b\" } >> print", "ab")]
  [InlineData("{ 1 } + { 2 } >> print", "3")]
  [InlineData("{ 2 } * { 3 } -> x\nx >> print", "6")]
  public void Block_HasTheValueOfItsLastExpression(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void BlockStatements_RunInOrder()
  {
    Assert.Equal("1\n2\n3\n", Run("{\n  1 >> print\n  2 >> print\n  3 >> print\n}"));
  }

  [Fact]
  public void BlockEndingInAnAssign_IsNoneAndStillAssigns()
  {
    Assert.Equal("none\n3\n", Run("0 -> mut x\n{ 3 => x } >> print\nx >> print"));
  }

  // Every statement but the last is popped, so a long block doesn't fill
  // the 256 stack slots.
  [Fact]
  public void LongBlock_DoesNotGrowTheStack()
  {
    var lines = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"{i}"));

    Assert.Equal("299\n", Run($"{{\n{lines}\n}} >> print"));
  }

  [Fact]
  public void ManyBlockStatements_DoNotGrowTheStack()
  {
    var blocks = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"{{ {i} }}"));

    Assert.Equal("done\n", Run(blocks + "\n\"done\" >> print"));
  }

  [Theory]
  [InlineData("{ 1 -> a\na } >> print", "1")]
  [InlineData("{ 1 -> a\n2 -> b\na + b } >> print", "3")]
  [InlineData("10 + { 1 -> a\n2 -> b\na + b } >> print", "13")]
  [InlineData("{ 1 -> a\na + 1 -> a\na * 10 } >> print", "20")]
  [InlineData("{ 1 -> a\n{ 2 -> b\n{ 3 -> c\na + b + c } } } >> print", "6")]
  [InlineData("{ 1 -> a\n{ 2 -> b }\n3 -> c\na + c } >> print", "4")]
  [InlineData("{ \"a\" -> s\ns ++ \"b\" } >> print", "ab")]
  [InlineData("{ 1 -> a } >> print", "none")]
  public void Local_HoldsItsValueInsideTheBlock(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void MutableLocal_CanBeReassigned()
  {
    Assert.Equal("5\n", Run("{ 0 -> mut n\n5 => n\nn } >> print"));
  }

  [Fact]
  public void InnerBlock_AssignsAnOuterLocal()
  {
    Assert.Equal("7\n", Run("{ 0 -> mut n\n{ 7 => n }\nn } >> print"));
  }

  // A read copies the value, as with globals.
  [Fact]
  public void LocalReassignment_DoesNotChangeACopyTakenEarlier()
  {
    Assert.Equal("1\n", Run("{ 1 -> mut a\na -> b\n2 => a\nb } >> print"));
  }

  [Fact]
  public void Local_ShadowsAGlobalOnlyInsideItsBlock()
  {
    Assert.Equal("2\n1\n", Run("1 -> x\n{ 2 -> x\nx >> print }\nx >> print"));
  }

  [Fact]
  public void SiblingBlocks_EachHaveTheirOwnLocals()
  {
    Assert.Equal("1\n2\n", Run("{ 1 -> a\na } >> print\n{ 2 -> b\nb } >> print"));
  }

  [Fact]
  public void LocalOutsideItsBlock_IsACompileErrorAndRunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"first\" >> print\n{ 1 -> y }\ny >> print");

    Assert.Equal("", output);
    Assert.Equal("'y' is not defined", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("if true { 1 -> a\na * 10 } else { 2 -> b\nb * 100 } >> print", "10")]
  [InlineData("if false { 1 -> a\na * 10 } else { 2 -> b\nb * 100 } >> print", "200")]
  [InlineData("5 + if false { 1 } else false { 2 } else { 3 -> c\nc } >> print", "8")]
  public void LocalsInBranches_HoldTheirValues(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // The body's locals are made and dropped every round.
  [Fact]
  public void LocalsInAWhileBody_AreFreshEveryRound()
  {
    Assert.Equal(
      "0\n10\n20\n",
      Run("0 -> mut i\nwhile i < 3 {\n  i * 10 -> x\n  x >> print\n  i + 1 => i\n}"));
  }

  [Fact]
  public void WhileInsideABlock_CountsWithLocals()
  {
    Assert.Equal(
      "10\n",
      Run("{\n  0 -> mut i\n  0 -> mut sum\n  while i < 5 {\n    sum + i => sum\n    i + 1 => i\n  }\n  sum\n} >> print"));
  }

  // PopUnder drops the body's locals every round, so a long loop that binds
  // doesn't fill the 256 stack slots.
  [Fact]
  public void LongLoopWithLocals_DoesNotGrowTheStack()
  {
    Assert.Equal(
      "100000\n",
      Run("0 -> mut i\nwhile i < 100000 {\n  i -> a\n  a + 1 -> b\n  b => i\n}\ni >> print"));
  }

  [Fact]
  public void ErrorWithALocal_PointsAtTheExpression()
  {
    const string source = "{ 0 -> s\n1 / s }";

    Assert.Equal("1 / s", Covered(source, RunError(source).Span));
  }

  // A runtime error inside a block points at the failing expression.
  [Fact]
  public void ErrorInsideABlock_PointsAtTheExpression()
  {
    const string source = "{\n  1 / 0\n}";

    var error = RunError(source);

    Assert.Equal("1 / 0", Covered(source, error.Span));
  }

  [Theory]
  [InlineData("if true { 1 } else { 2 } >> print", "1")]
  [InlineData("if false { 1 } else { 2 } >> print", "2")]
  [InlineData("if true { 1 } >> print", "1")]
  [InlineData("if false { 1 } >> print", "none")]
  [InlineData("if 1 < 2 { \"yes\" } else { \"no\" } >> print", "yes")]
  [InlineData("if 2 < 1 { \"yes\" } else { \"no\" } >> print", "no")]
  [InlineData("if !false { 1 } else { 2 } >> print", "1")]
  [InlineData("if true { 1 } else { 2 } -> x\nx + 10 >> print", "11")]
  [InlineData("if true { if false { 1 } else { 2 } } else { 3 } >> print", "2")]
  [InlineData("if (if true { false } else { true }) { 1 } else { 2 } >> print", "2")]
  public void If_HasTheValueOfTheBranchTaken(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // The first true condition in a chain wins; later ones aren't checked.
  [Theory]
  [InlineData("if true { 1 } else true { 2 } else { 3 } >> print", "1")]
  [InlineData("if false { 1 } else true { 2 } else true { 3 } >> print", "2")]
  [InlineData("if false { 1 } else false { 2 } else { 3 } >> print", "3")]
  [InlineData("if false { 1 } else false { 2 } >> print", "none")]
  [InlineData("0 -> n\nif n < 0 { \"neg\" } else n == 0 { \"zero\" } else { \"pos\" } >> print", "zero")]
  public void ElseChain_TakesTheFirstTrueBranch(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void OnlyTheBranchTaken_Runs()
  {
    Assert.Equal("then\n", Run("if true { \"then\" >> print } else { \"else\" >> print }"));
    Assert.Equal("else\n", Run("if false { \"then\" >> print } else { \"else\" >> print }"));
  }

  // The untaken branch never runs, so a runtime error in it never happens.
  // A type error is still reported, since the checker looks at every branch.
  [Fact]
  public void ErrorInTheBranchNotTaken_DoesNotHappen()
  {
    Assert.Equal("2\n", Run("if false { 1 / 0 } else { 2 } >> print"));
  }

  [Fact]
  public void AssignInABranch_OnlyHappensWhenTaken()
  {
    Assert.Equal("1\n", Run("0 -> mut x\nif true { 1 => x } else { 2 => x }\nx >> print"));
    Assert.Equal("0\n", Run("0 -> mut x\nif false { 1 => x }\nx >> print"));
  }

  // No truthiness: only a bool can be a condition.
  [Theory]
  [InlineData("if 1 { 2 }", "expected bool, found int")]
  [InlineData("if 0 { 2 }", "expected bool, found int")]
  [InlineData("if \"true\" { 2 }", "expected bool, found string")]
  public void NonBoolCondition_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Theory]
  [InlineData("if 1 + 1 { 2 }", "1 + 1")]
  [InlineData("if false { 1 } else 5 { 2 }", "5")]
  [InlineData("\"a\" -> s\nif s { 1 }", "s")]
  public void NonBoolCondition_PointsAtTheCondition(string source, string condition)
  {
    Assert.Equal(condition, Covered(source, RunError(source).Span));
  }

  // Every if leaves exactly one value, which its statement pops, so many
  // ifs in a row don't fill the stack, whichever branch they take.
  [Theory]
  [InlineData("if true { 1 } else { 2 }")]
  [InlineData("if false { 1 } else { 2 }")]
  [InlineData("if false { 1 }")]
  [InlineData("if false { 1 } else false { 2 }")]
  public void ManyIfs_DoNotGrowTheStack(string statement)
  {
    var ifs = string.Join("\n", Enumerable.Repeat(statement, 300));

    Assert.Equal("done\n", Run(ifs + "\n\"done\" >> print"));
  }

  [Fact]
  public void While_RunsWhileTheConditionHolds()
  {
    Assert.Equal("0\n1\n2\n", Run("0 -> mut i\nwhile i < 3 {\n  i >> print\n  i + 1 => i\n}"));
  }

  // The condition is checked before every round, including the first.
  [Theory]
  [InlineData("while false { \"never\" >> print }")]
  [InlineData("5 -> mut i\nwhile i < 3 {\n  \"never\" >> print\n  i + 1 => i\n}")]
  public void WhileWithAFalseCondition_RunsNoRound(string source)
  {
    Assert.Equal("", Run(source));
  }

  [Fact]
  public void CodeAfterAWhile_Runs()
  {
    Assert.Equal("3\n", Run("0 -> mut i\nwhile i < 3 { i + 1 => i }\ni >> print"));
  }

  // The body's value is popped every round, so a long loop doesn't fill
  // the 256 stack slots, whatever the body ends in.
  [Theory]
  [InlineData("i + 1 => i")]
  [InlineData("i + 1 => i\n  i")]
  [InlineData("i + 1 => i\n  if i > 0 { 1 } else { 2 }")]
  [InlineData("i + 1 => i\n  { { i } }")]
  public void LongLoop_DoesNotGrowTheStack(string body)
  {
    Assert.Equal("100000\n", Run($"0 -> mut i\nwhile i < 100000 {{\n  {body}\n}}\ni >> print"));
  }

  [Fact]
  public void NestedWhile_RunsTheInnerLoopEachRound()
  {
    const string source = """
      1 -> mut i
      0 -> mut j
      while i <= 2 {
        1 => j
        while j <= 3 {
          i * j >> print
          j + 1 => j
        }
        i + 1 => i
      }
      """;

    Assert.Equal("1\n2\n3\n2\n4\n6\n", Run(source));
  }

  // FizzBuzz without && (step 3 adds it next) or calls (step 6).
  [Fact]
  public void FizzBuzz_Runs()
  {
    const string source = """
      1 -> mut i
      15 -> n
      while i <= n {
        if i % 15 == 0 { "FizzBuzz" }
        else i % 3 == 0 { "Fizz" }
        else i % 5 == 0 { "Buzz" }
        else { i >> string } >> print
        i + 1 => i
      }
      """;

    Assert.Equal(
      "1\n2\nFizz\n4\nBuzz\nFizz\n7\n8\nFizz\nBuzz\n11\nFizz\n13\n14\nFizzBuzz\n",
      Run(source));
  }

  [Theory]
  [InlineData("while 1 {}", "1", "expected bool, found int")]
  [InlineData("while 1 + 1 {}", "1 + 1", "expected bool, found int")]
  [InlineData("\"a\" -> s\nwhile s {}", "s", "expected bool, found string")]
  public void NonBoolWhileCondition_IsARuntimeErrorAtTheCondition(string source, string condition, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(condition, Covered(source, error.Span));
  }

  // Where the type checker can't see the type (a mut variable that starts
  // as none is unknown), a condition can still stop being a bool in a later
  // round, and the VM's own check catches it. What was printed before the
  // error stays.
  [Fact]
  public void ConditionThatStopsBeingABool_FailsInThatRound()
  {
    const string source = """
      true -> mut go: unknown
      0 -> mut i
      while go {
        i + 1 => i
        i >> print
        if i == 2 { 0 => go }
      }
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("1\n2\n", output);
    Assert.Equal("expected bool, found int", Assert.Single(diagnostics).Message);
    Assert.Equal("go", Covered(source, diagnostics[0].Span));
  }

  [Fact]
  public void ErrorInALaterRound_PointsAtTheFailingExpression()
  {
    const string source = """
      3 -> mut i
      while i >= 0 {
        10 / i >> print
        i - 1 => i
      }
      """;

    var (output, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("3\n5\n10\n", output);
    Assert.Equal("division by zero", Assert.Single(diagnostics).Message);
    Assert.Equal("10 / i", Covered(source, diagnostics[0].Span));
  }

  // >> binds tighter than && and ||, so the operations are in parentheses
  // before being printed.
  [Theory]
  [InlineData("true && true", "true")]
  [InlineData("true && false", "false")]
  [InlineData("false && true", "false")]
  [InlineData("false && false", "false")]
  [InlineData("true || true", "true")]
  [InlineData("true || false", "true")]
  [InlineData("false || true", "true")]
  [InlineData("false || false", "false")]
  [InlineData("false || true && false", "false")]
  [InlineData("true || false && false", "true")]
  [InlineData("(true || false) && false", "false")]
  [InlineData("!false && 1 < 2", "true")]
  [InlineData("1 > 2 || 2 > 1", "true")]
  public void AndOr_GiveTheRightBool(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  // The right operand never runs when the left one already decides the
  // result, so its error never happens.
  [Theory]
  [InlineData("false && (1 / 0 == 0)", "false")]
  [InlineData("true || (1 / 0 == 0)", "true")]
  public void AndOr_ShortCircuit(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  [Theory]
  [InlineData("true && (1 / 0 == 0)")]
  [InlineData("false || (1 / 0 == 0)")]
  public void AndOr_RunTheRightOperandWhenNeeded(string expression)
  {
    Assert.Equal("division by zero", RunError($"({expression}) >> print").Message);
  }

  // Without parentheses, the print is part of the right operand (>> binds
  // tighter), so the operand is print's none, which the type checker
  // reports before anything runs. Short-circuiting is tested above.
  [Theory]
  [InlineData("false && true >> print", "true >> print")]
  [InlineData("true && true >> print", "true >> print")]
  [InlineData("true || false >> print", "false >> print")]
  [InlineData("false || false >> print", "false >> print")]
  public void PrintInTheRightOperand_IsATypeError(string source, string covered)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal("expected bool, found none", error.Message);
    Assert.Equal(covered, Covered(source, error.Span));
    Assert.Equal("", output);
  }

  [Theory]
  [InlineData("1 && true", "1", "expected bool, found int")]
  [InlineData("1 || true", "1", "expected bool, found int")]
  [InlineData("\"a\" && true", "\"a\"", "expected bool, found string")]
  [InlineData("true && (1 && true)", "1", "expected bool, found int")]
  public void NonBoolLeftOperand_IsARuntimeErrorAtTheOperand(string source, string operand, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(operand, Covered(source, error.Span));
  }

  // The type checker checks the right operand too, so a non-bool there no
  // longer slips through as the result.
  [Theory]
  [InlineData("true && 5", "5", "expected bool, found int")]
  [InlineData("false || \"x\"", "\"x\"", "expected bool, found string")]
  public void NonBoolRightOperand_IsACompileError(string expression, string operand, string message)
  {
    var source = $"({expression}) >> print";
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Equal(operand, Covered(source, error.Span));
    Assert.Equal("", output);
  }

  [Fact]
  public void AndOr_WorkAsConditions()
  {
    Assert.Equal("yes\n", Run("1 -> x\nif x > 0 && x < 10 { \"yes\" } else { \"no\" } >> print"));
    Assert.Equal("0\n1\n", Run("0 -> mut i\nwhile i < 5 && i != 2 {\n  i >> print\n  i + 1 => i\n}"));
  }

  [Theory]
  [InlineData("true && false")]
  [InlineData("false || true")]
  [InlineData("true && false || true")]
  public void ManyAndOrs_DoNotGrowTheStack(string expression)
  {
    var lines = string.Join("\n", Enumerable.Repeat(expression, 300));

    Assert.Equal("done\n", Run(lines + "\n\"done\" >> print"));
  }

  [Fact]
  public void Break_StopsTheLoop()
  {
    const string source = """
      0 -> mut i
      while true {
        if i == 3 { break }
        i >> print
        i + 1 => i
      }
      "done" >> print
      """;

    Assert.Equal("0\n1\n2\ndone\n", Run(source));
  }

  [Fact]
  public void Continue_SkipsTheRestOfTheRound()
  {
    const string source = """
      0 -> mut i
      while i < 5 {
        i + 1 => i
        if i % 2 == 0 { continue }
        i >> print
      }
      """;

    Assert.Equal("1\n3\n5\n", Run(source));
  }

  // The break pops d, the body's local, and leaves base and i, the locals
  // of the block around the loop.
  [Fact]
  public void Break_KeepsTheLocalsAroundTheLoop()
  {
    const string source = """
      {
        10 -> base
        0 -> mut i
        while true {
          i * 2 -> d
          if d >= 6 { break }
          i + 1 => i
        }
        base + i
      } >> print
      """;

    Assert.Equal("13\n", Run(source));
  }

  [Fact]
  public void BreakInANestedLoop_LeavesOnlyTheInnerLoop()
  {
    const string source = """
      1 -> mut i
      while i <= 3 {
        1 -> mut j
        while true {
          if j > i { break }
          j >> print
          j + 1 => j
        }
        i + 1 => i
      }
      """;

    Assert.Equal("1\n1\n2\n1\n2\n3\n", Run(source));
  }

  [Fact]
  public void ContinueInANestedLoop_GoesToTheInnerCondition()
  {
    const string source = """
      0 -> mut i
      while i < 2 {
        i + 1 => i
        0 -> mut j
        while j < 3 {
          j + 1 => j
          if j == 2 { continue }
          i * 10 + j >> print
        }
      }
      """;

    Assert.Equal("11\n13\n21\n23\n", Run(source));
  }

  // Each continue pops a and b, two blocks deep, so a long loop doesn't
  // fill the 256 stack slots.
  [Fact]
  public void LongLoopWithContinue_DoesNotGrowTheStack()
  {
    const string source = """
      0 -> mut i
      while i < 100000 {
        i + 1 => i
        i -> a
        {
          a * 2 -> b
          if b > 0 { continue }
        }
      }
      i >> print
      """;

    Assert.Equal("100000\n", Run(source));
  }

  // The same for a break in a loop that runs many times, inside another.
  [Fact]
  public void ManyBreaks_DoNotGrowTheStack()
  {
    const string source = """
      0 -> mut i
      while i < 100000 {
        i + 1 => i
        while true {
          i -> a
          { a -> b
            break }
        }
      }
      i >> print
      """;

    Assert.Equal("100000\n", Run(source));
  }

  [Fact]
  public void BreakOutsideALoop_RunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"first\" >> print\nbreak");

    Assert.Equal("", output);
    Assert.Equal("'break' must be inside a loop", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("[1, 2, 3] >> print", "[1, 2, 3]")]
  [InlineData("[] >> print", "[]")]
  [InlineData("[\"a\", \"b, c\"] >> print", "[\"a\", \"b, c\"]")]
  [InlineData("[true, 1 < 2, false] >> print", "[true, true, false]")]
  [InlineData("[[[1]], [], [[2], [3]]] >> print", "[[[1]], [], [[2], [3]]]")]
  [InlineData("[1 + 2, 3 * 4] >> print", "[3, 12]")]
  [InlineData("[\"a\", \"b\"] >> print", "[\"a\", \"b\"]")]
  [InlineData("[1, 2] -> xs\nxs >> print", "[1, 2]")]
  [InlineData("{ 1 -> a\n[a, a + 1, a * 10] } >> print", "[1, 2, 10]")]
  [InlineData("10 + 1 -> x\n[x, { 2 -> y\ny }, x] >> print", "[11, 2, 11]")]
  public void ListLiteral_PrintsItsItems(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Theory]
  [InlineData("[1, 2] == [1, 2]", "true")]
  [InlineData("[1, 2] == [2, 1]", "false")]
  [InlineData("[1, 2] == [1, 2, 3]", "false")]
  [InlineData("[] == []", "true")]
  [InlineData("[[1]] == [[1]]", "true")]
  [InlineData("[\"a\"] != [\"b\"]", "true")]
  public void Lists_AreComparedByTheirItems(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  [Theory]
  [InlineData("[1, 2] ++ [3]", "[1, 2, 3]")]
  [InlineData("[] ++ [1]", "[1]")]
  [InlineData("[1] ++ []", "[1]")]
  [InlineData("[] ++ []", "[]")]
  [InlineData("[[1]] ++ [[2, 3]] ++ [[]]", "[[1], [2, 3], []]")]
  public void Concat_JoinsLists(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  // Value semantics: ++ makes a new list and leaves both inputs as they
  // were.
  [Fact]
  public void Concat_LeavesBothListsUnchanged()
  {
    Assert.Equal("[1, 2]\n[1]\n[2]\n", Run("[1] -> a\n[2] -> b\na ++ b >> print\na >> print\nb >> print"));
  }

  [Fact]
  public void ListBuiltInALoop_GrowsByConcat()
  {
    const string source = """
      [] -> mut xs
      0 -> mut i
      while i < 5 {
        xs ++ [i * i] => xs
        i + 1 => i
      }
      xs >> print
      """;

    Assert.Equal("[0, 1, 4, 9, 16]\n", Run(source));
  }

  // MakeList pops its elements and pushes one list, so a long loop of
  // literals doesn't fill the 256 stack slots.
  [Fact]
  public void ManyListLiterals_DoNotGrowTheStack()
  {
    const string source = """
      0 -> mut i
      while i < 100000 {
        [[i], [i, i], []] -> xs
        i + 1 => i
      }
      i >> print
      """;

    Assert.Equal("100000\n", Run(source));
  }

  // A literal with more elements than the stack holds is made in pieces.
  [Fact]
  public void HugeListLiteral_Runs()
  {
    var items = string.Join(", ", Enumerable.Range(0, 70_000));

    Assert.Equal($"[{items}]\n", Run($"[{items}] >> print"));
  }

  [Theory]
  [InlineData("[{0}] -> _m", "a map literal holds at most 16384 entries", "{0}: {0}")]
  [InlineData("({0}) -> _t", "a tuple holds at most 32768 items", "{0}")]
  public void OtherHugeLiterals_AreAnError(string template, string message, string item)
  {
    var items = string.Join(", ", Enumerable.Range(0, 40_000).Select(i => string.Format(item, i)));

    Assert.Contains(Pipeline.Compile(string.Format(template, items)).Diagnostics, d => d.Message == message);
  }

  [Fact]
  public void ListOfManyElementsThatFits_Runs()
  {
    var items = string.Join(", ", Enumerable.Range(0, 200));

    Assert.Equal($"[{items}]\n", Run($"[{items}] >> print"));
  }

  [Theory]
  [InlineData("none >> print", "none")]
  [InlineData("(none == none) >> print", "true")]
  [InlineData("(none != none) >> print", "false")]
  [InlineData("((1 >> print) == none) >> print", "1\ntrue")]
  [InlineData("(if false { 1 } == none) >> print", "true")]
  [InlineData("({} == none) >> print", "true")]
  [InlineData("none -> x\nx >> print", "none")]
  [InlineData("none -> mut x\n1 => x\nnone => x\nx >> print", "none")]
  public void None_IsAValueOfItsOwn(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Theory]
  [InlineData("none + 1", "expected int, found none")]
  [InlineData("!none", "expected bool, found none")]
  [InlineData("none ++ \"a\"", "expected string, list or bytes, found none")]
  [InlineData("if none { 1 }", "expected bool, found none")]
  public void None_IsNotAnIntBoolOrString(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Theory]
  [InlineData("[1, 2, 3] >> for n { n * n } >> print", "[1, 4, 9]")]
  [InlineData("[1, 2, 3] >> for n { n } >> print", "[1, 2, 3]")]
  [InlineData("[\"a\", \"b\"] >> for s { s ++ \"!\" } >> print", "[\"a!\", \"b!\"]")]
  [InlineData("[1, 2] >> for n { [n, n] } >> print", "[[1, 1], [2, 2]]")]
  [InlineData("[1, 2, 3] >> for n { 0 } >> print", "[0, 0, 0]")]
  [InlineData("[] >> for n { n } >> print", "[]")]
  public void For_CollectsTheBodysValues(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // A round whose body is none adds nothing, so a for can filter.
  [Theory]
  [InlineData("[1, 2, 3, 4] >> for n { if n % 2 == 0 { n } } >> print", "[2, 4]")]
  [InlineData("[1, 2, 3] >> for n { none } >> print", "[]")]
  [InlineData("[1, 2, 3] >> for n {} >> print", "[]")]
  [InlineData("[1, 2] >> for n { n -> m } >> print", "[]")]
  public void ForBodyThatIsNone_AddsNothing(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void ForBody_RunsOncePerItemInOrder()
  {
    Assert.Equal("1\n2\n3\n", Run("[1, 2, 3] >> for n { n >> print }"));
  }

  [Fact]
  public void ForOverAnEmptyList_NeverRunsTheBody()
  {
    Assert.Equal("[]\n", Run("[] >> for n { \"body\" >> print } >> print"));
  }

  [Fact]
  public void ForResult_CanBeBoundAndPipedOn()
  {
    Assert.Equal(
      "[2, 4]\n[20, 40]\n",
      Run("[1, 2] >> for n { n * 2 } -> doubled\ndoubled >> print\ndoubled >> for d { d * 10 } >> print"));
  }

  [Fact]
  public void ForInsideAnExpression_LeavesTheValuesAroundIt()
  {
    Assert.Equal("[0, 1, 2]\n", Run("[0] ++ ([1, 2] >> for n { n }) >> print"));
  }

  [Fact]
  public void ForResult_EqualsAListLiteral()
  {
    Assert.Equal("true\n", Run("([1, 2] >> for n { n + 1 } == [2, 3]) >> print"));
  }

  [Fact]
  public void ForBody_CanUseLocalsAndTheVariable()
  {
    Assert.Equal(
      "[11, 22]\n",
      Run("[1, 2] >> for n {\n  n * 10 -> tens\n  tens + n\n} >> print"));
  }

  [Fact]
  public void ForBody_CanUpdateAGlobal()
  {
    Assert.Equal("6\n", Run("0 -> mut sum\n[1, 2, 3] >> for n { sum + n => sum }\nsum >> print"));
  }

  [Fact]
  public void ForInsideABlock_ReadsTheBlocksLocals()
  {
    Assert.Equal("[11, 12]\n", Run("{\n  10 -> base\n  [1, 2] >> for n { base + n }\n} >> print"));
  }

  // The list is evaluated once, before the loop: changing the variable it
  // came from doesn't change the rounds.
  [Fact]
  public void ForIterable_IsEvaluatedOnce()
  {
    Assert.Equal(
      "[1, 2]\n[9]\n",
      Run("[1, 2] -> mut xs\nxs >> for n {\n  [9] => xs\n  n\n} >> print\nxs >> print"));
  }

  [Fact]
  public void NestedFor_GivesAListOfLists()
  {
    Assert.Equal(
      "[[10, 20], [30]]\n",
      Run("[[1, 2], [3]] >> for xs { xs >> for x { x * 10 } } >> print"));
  }

  [Fact]
  public void NestedFor_InnerBodySeesTheOuterVariable()
  {
    Assert.Equal(
      "[[11, 12], [21, 22]]\n",
      Run("[10, 20] >> for a { [1, 2] >> for b { a + b } } >> print"));
  }

  [Fact]
  public void ContinueInAFor_LeavesTheItemOut()
  {
    Assert.Equal(
      "[1, 3]\n",
      Run("[1, 2, 3] >> for n {\n  if n == 2 { continue }\n  n\n} >> print"));
  }

  [Fact]
  public void BreakInAFor_GivesWhatWasCollectedSoFar()
  {
    Assert.Equal(
      "[1]\n",
      Run("[1, 2, 3] >> for n {\n  if n == 2 { break }\n  n\n} >> print"));
  }

  // break x adds x as the last item, so the for can stop at the first match.
  [Theory]
  [InlineData("[1, 2, 3] >> for n {\n  if n == 2 { break n * 10 }\n  n\n} >> print", "[1, 20]")]
  [InlineData("[5, 8, 9] >> for n {\n  if n % 2 == 0 { break n }\n} >> print", "[8]")]
  [InlineData("[1, 3] >> for n {\n  if n % 2 == 0 { break n }\n} >> print", "[]")]
  public void BreakWithAValueInAFor_AddsItAndStops(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void BreakWithNoneInAFor_AddsNothing()
  {
    Assert.Equal("[1]\n", Run("[1, 2, 3] >> for n {\n  if n == 2 { break none }\n  n\n} >> print"));
  }

  // The body's locals are popped along with the variable before the jump.
  [Fact]
  public void BreakAndContinueInAFor_PopTheBodysLocals()
  {
    Assert.Equal(
      "[2, 6, 8]\n",
      Run(
        "[1, 2, 3, 4, 5] >> for n {\n  n * 2 -> d\n  if d == 4 { continue }\n  if d == 8 { break d }\n  d\n} >> print"));
  }

  [Fact]
  public void BreakInANestedFor_LeavesOnlyTheInnerFor()
  {
    Assert.Equal(
      "[[1], [3]]\n",
      Run("[[1, 2], [3, 4]] >> for xs {\n  xs >> for x {\n    if x % 2 == 0 { break }\n    x\n  }\n} >> print"));
  }

  [Fact]
  public void ContinueInAWhileInsideAFor_BelongsToTheWhile()
  {
    Assert.Equal(
      "[3, 3]\n",
      Run(
        "[1, 2] >> for n {\n  0 -> mut i\n  while i < 3 {\n    i + 1 => i\n    continue\n  }\n  i\n} >> print"));
  }

  [Fact]
  public void ForInsideAWhile_RunsEveryRound()
  {
    Assert.Equal(
      "[2, 3]\n[1, 3]\n[1, 2]\n",
      Run(
        "0 -> mut i\nwhile i < 3 {\n  i + 1 => i\n  [1, 2, 3] >> for n {\n    if n == i { continue }\n    n\n  } >> print\n}"));
  }

  // A for in a long while must leave the stack as it found it every round.
  [Fact]
  public void ManyFors_DoNotGrowTheStack()
  {
    Assert.Equal(
      "10000\n",
      Run(
        "0 -> mut i\n0 -> mut count\nwhile i < 10000 {\n  i + 1 => i\n  [1, 2, 3] >> for n {\n    1 -> one\n    if n == 2 { continue }\n    if n == 3 { break n }\n    one\n  } -> got\n  count + 1 => count\n}\ncount >> print"));
  }

  [Fact]
  public void ForOverALongList_Runs()
  {
    Assert.Equal(
      "1000\n",
      Run(
        "[] -> mut xs\n0 -> mut i\nwhile i < 1000 {\n  xs ++ [i] => xs\n  i + 1 => i\n}\n0 -> mut sum\nxs >> for x { sum + 1 => sum }\nsum >> print"));
  }

  [Theory]
  [InlineData("5 >> for n { n }", "5", "expected list, range, set, sequence or bytes, found int")]
  [InlineData("\"abc\" >> for c { c }", "\"abc\"", "expected list, range, set, sequence or bytes, found string")]
  [InlineData("none >> for n { n }", "none", "expected list, range, set, sequence or bytes, found none")]
  public void ForOverANonList_IsARuntimeErrorAtTheIterable(string source, string iterable, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(iterable, Covered(source, error.Span));
  }

  [Fact]
  public void ErrorInTheBody_StopsTheLoopAndKeepsEarlierOutput()
  {
    var (output, diagnostics) = RunWithDiagnostics("[1, 0, 2] >> for n {\n  n >> print\n  10 / n\n}");

    Assert.Equal("1\n0\n", output);
    Assert.Equal("division by zero", Assert.Single(diagnostics).Message);
  }

  // A range prints with an exclusive end, however it was written.
  [Theory]
  [InlineData("(1..4) >> print", "1..4")]
  [InlineData("(1..=3) >> print", "1..4")]
  [InlineData("(0..0) >> print", "0..0")]
  [InlineData("(-2..0) >> print", "-2..0")]
  [InlineData("(5..1) >> print", "5..1")]
  [InlineData("(1 + 1..2 * 3) >> print", "2..6")]
  [InlineData("[1..3, 5..=6] >> print", "[1..3, 5..7]")]
  [InlineData("1..3 -> r\nr >> print", "1..3")]
  public void Range_PrintsItsBounds(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Theory]
  [InlineData("((1..=3) == (1..4)) >> print", "true")]
  [InlineData("((1..3) == (1..3)) >> print", "true")]
  [InlineData("((1..3) != (1..4)) >> print", "true")]
  [InlineData("((5..1) == (3..0)) >> print", "false")]
  public void Ranges_AreComparedByTheirBounds(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Theory]
  [InlineData("1..4 >> for n { n } >> print", "[1, 2, 3]")]
  [InlineData("1..=3 >> for n { n } >> print", "[1, 2, 3]")]
  [InlineData("1..4 >> for n { n * n } >> print", "[1, 4, 9]")]
  [InlineData("-2..1 >> for n { n } >> print", "[-2, -1, 0]")]
  [InlineData("0..0 >> for n { n } >> print", "[]")]
  [InlineData("5..1 >> for n { n } >> print", "[]")]
  [InlineData("3..=3 >> for n { n } >> print", "[3]")]
  [InlineData("1..=10 >> for n { if n % 2 == 0 { n } } >> print", "[2, 4, 6, 8, 10]")]
  public void ForOverARange_GoesThroughItsNumbers(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // A for loops zero times when the end is at or before the start, so a
  // count of 0 or less needs no special case.
  [Theory]
  [InlineData(0, "[]")]
  [InlineData(-3, "[]")]
  [InlineData(3, "[0, 1, 2]")]
  public void ForOverZeroToN_RunsNTimes(int n, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{n} -> n\n0..n >> for i {{ i }} >> print"));
  }

  [Fact]
  public void ForOverABoundRange_CanRunTwice()
  {
    Assert.Equal(
      "[1, 2]\n[10, 20]\n",
      Run("1..3 -> r\nr >> for n { n } >> print\nr >> for n { n * 10 } >> print"));
  }

  [Fact]
  public void ForOverARange_WithBreakAndContinue()
  {
    Assert.Equal(
      "[1, 3, 50]\n",
      Run("1..=100 >> for n {\n  if n == 2 { continue }\n  if n == 5 { break n * 10 }\n  if n == 4 { continue }\n  n\n} >> print"));
  }

  [Fact]
  public void NestedForsOverRanges_GiveAListOfLists()
  {
    Assert.Equal(
      "[[0], [0, 1], [0, 1, 2]]\n",
      Run("1..=3 >> for i { 0..i >> for j { j } } >> print"));
  }

  // The bounds are evaluated once, when the range is made: changing the
  // variable afterwards doesn't change the rounds.
  [Fact]
  public void RangeBounds_AreEvaluatedOnce()
  {
    Assert.Equal(
      "[0, 1, 2]\n",
      Run("3 -> mut n\n0..n >> for i {\n  10 => n\n  i\n} >> print"));
  }

  // A range is never turned into a list, so a for over a long range does
  // not use more memory than one over a short one.
  [Fact]
  public void ForOverALongRange_Runs()
  {
    Assert.Equal(
      "100000\n",
      Run("0 -> mut count\n0..100000 >> for i { count + 1 => count }\ncount >> print"));
  }

  [Fact]
  public void FizzBuzzOverARange_Runs()
  {
    Assert.Equal(
      "[\"1\", \"2\", \"Fizz\", \"4\", \"Buzz\", \"Fizz\", \"7\", \"8\", \"Fizz\", \"Buzz\", \"11\", \"Fizz\", \"13\", \"14\", \"FizzBuzz\"]\n",
      Run(
        "1..=15 >> for i {\n  if i % 3 == 0 && i % 5 == 0 { \"FizzBuzz\" }\n  else i % 3 == 0 { \"Fizz\" }\n  else i % 5 == 0 { \"Buzz\" }\n  else { i >> string }\n} >> print"));
  }

  [Theory]
  [InlineData("(\"a\"..3) >> print", "expected int, found string")]
  [InlineData("(1..\"3\") >> print", "expected int, found string")]
  [InlineData("(1..=true) >> print", "expected int, found bool")]
  [InlineData("(none..3) >> print", "expected int, found none")]
  public void RangeOfNonInts_IsACompileErrorAtTheOperand(string source, string message)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal(message, error.Message);
    Assert.Contains(Covered(source, error.Span), new[] { "\"a\"", "\"3\"", "true", "none" });
    Assert.Equal("", output);
  }

  [Fact]
  public void InclusiveRangeToTheLargestInt_IsAnOverflow()
  {
    Assert.Equal("integer overflow", RunError("(1..=9223372036854775807) >> print").Message);
  }

  [Fact]
  public void ForOverAHugeRange_IsAnOverflowAtTheRange()
  {
    const string source = "-9000000000000000000..9000000000000000000 >> for n { n }";
    var error = RunError(source);

    Assert.Equal("integer overflow", error.Message);
    Assert.Equal("-9000000000000000000..9000000000000000000", Covered(source, error.Span));
  }

  // ForNext works out each item from the start and the index, so a range
  // at the very top of the ints loops without overflowing.
  [Fact]
  public void ForOverARangeAtTheLargestInts_Runs()
  {
    Assert.Equal(
      "[9223372036854775805, 9223372036854775806]\n",
      Run("9223372036854775805..9223372036854775807 >> for n { n } >> print"));
  }

  // A continue jumps back to ForNext, which has already counted the index
  // on, in a range and a list alike.
  [Theory]
  [InlineData("1..=6")]
  [InlineData("[1, 2, 3, 4, 5, 6]")]
  public void ContinueInAFor_GoesOnWithTheNextItem(string iterable)
  {
    Assert.Equal(
      "[1, 3, 5]\n",
      Run($"{iterable} >> for n {{ if n % 2 == 0 {{ continue }}\nn }} >> print"));
  }

  // The loop goes over the list as it was when the loop started, even when
  // the body grows the variable it came from.
  [Fact]
  public void ForOverAVariable_DoesntSeeTheBodyChangingIt()
  {
    Assert.Equal(
      "[1, 2, 3]\n[1, 2, 3, 1, 2, 3]\n",
      Run("[1, 2, 3] -> mut xs\nxs >> for x { xs >> push(x) => xs\nx } >> print\nxs >> print"));
  }

  // A body ending in a statement pushes no value, so nothing is collected,
  // in any number of rounds.
  [Fact]
  public void ForWhoseBodyEndsInAStatement_CollectsNothing()
  {
    Assert.Equal(
      "[]\n4950\n",
      Run("0 -> mut sum\n0..100 >> for i { sum + i => sum } >> print\nsum >> print"));
  }

  [Fact]
  public void RangeArithmetic_IsAnError()
  {
    Assert.Equal("expected int, found range", RunError("(1..3) + 1").Message);
  }

  private const string Double = "fn double(x: int): int { x * 2 }\n";

  [Theory]
  [InlineData("double(5) >> print", "10")]
  [InlineData("5 >> double >> print", "10")]
  [InlineData("5 >> double >> double >> print", "20")]
  [InlineData("double(double(3)) >> print", "12")]
  [InlineData("(1 + double(2) * 3) >> print", "13")]
  public void Call_GivesTheFunctionsResult(string program, string expected)
  {
    Assert.Equal(expected + "\n", Run(Double + program));
  }

  // The arguments arrive as the parameters in order, also through the pipe.
  [Theory]
  [InlineData("sub(10, 3) >> print", "7")]
  [InlineData("10 >> sub(3) >> print", "7")]
  [InlineData("3 >> sub(10) >> print", "-7")]
  public void Arguments_BecomeTheParametersInOrder(string program, string expected)
  {
    Assert.Equal(expected + "\n", Run("fn sub(a: int, b: int): int { a - b }\n" + program));
  }

  [Fact]
  public void Arguments_AreEvaluatedLeftToRight()
  {
    Assert.Equal(
      "a\nb\n",
      Run("fn two(a: none, b: none) {}\ntwo(\"a\" >> print, \"b\" >> print)"));
  }

  [Theory]
  [InlineData("fn f(x: int) { x }\n5 >> f >> print", "none")]
  [InlineData("fn f() {}\nf() >> print", "none")]
  [InlineData("fn f(): [int] { [1, 2] }\nf() >> print", "[1, 2]")]
  [InlineData("fn f(): string { \"hi\" }\nf() >> print", "hi")]
  public void Function_ReturnsItsBodysValue(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void FunctionWithoutAReturnType_StillRunsItsBody()
  {
    Assert.Equal("inside\nnone\n", Run("fn f() { \"inside\" >> print }\nf() >> print"));
  }

  [Fact]
  public void FunctionReturningNone_GivesNoneWhateverItsBodyGives()
  {
    Assert.Equal("none\n", Run("fn f(): none { 1 }\nf() >> print"));
  }

  // Using a global before it is bound is caught at compile time, so nothing
  // runs, not even the lines above the problem.
  [Fact]
  public void FunctionUsedBeforeAGlobalItReads_RunsNothing()
  {
    var (output, diagnostics) = RunWithDiagnostics(
      "\"first\" >> print\nsmall(5) >> print\n10 -> limit\nfn small(x: int): bool { x < limit }");

    Assert.Equal("", output);
    Assert.Equal("'small' uses 'limit' before it is bound", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void FunctionReadingAGlobalBoundAboveTheCall_Runs()
  {
    Assert.Equal(
      "true\nfalse\n",
      Run("fn small(x: int): bool { x < limit }\n10 -> limit\n5 >> small >> print\n50 >> small >> print"));
  }

  [Fact]
  public void Function_CanBeCalledManyTimes()
  {
    Assert.Equal("[2, 4, 6]\n", Run(Double + "[double(1), double(2), double(3)] >> print"));
  }

  [Fact]
  public void Function_CanBeDeclaredBelowItsCall()
  {
    Assert.Equal("10\n", Run("5 >> double >> print\n" + Double));
  }

  [Fact]
  public void RecursiveFunction_Runs()
  {
    Assert.Equal(
      "3628800\n",
      Run("fn fact(n: int): int {\n  if n <= 1 { 1 } else { n * fact(n - 1) }\n}\n10 >> fact >> print"));
  }

  [Fact]
  public void RecursiveFibonacci_Runs()
  {
    Assert.Equal(
      "[0, 1, 1, 2, 3, 5, 8, 13, 21, 34]\n",
      Run("fn fib(n: int): int {\n  if n < 2 { n } else { fib(n - 1) + fib(n - 2) }\n}\n0..10 >> for i { i >> fib } >> print"));
  }

  [Fact]
  public void MutuallyRecursiveFunctions_Run()
  {
    Assert.Equal(
      "true\nfalse\n",
      Run(
        "fn is_even(n: int): bool { if n == 0 { true } else { n - 1 >> is_odd } }\n" +
        "fn is_odd(n: int): bool { if n == 0 { false } else { n - 1 >> is_even } }\n" +
        "10 >> is_even >> print\n7 >> is_even >> print"));
  }

  // The callee's frame starts above whatever the caller has on the stack,
  // so the caller's locals and pending values survive the call.
  [Fact]
  public void Call_KeepsTheCallersLocals()
  {
    Assert.Equal(
      "103\n",
      Run("fn f(x: int): int {\n  x * 2 -> y\n  y + 1\n}\n{\n  100 -> a\n  1 >> f -> b\n  a + b\n} >> print"));
  }

  [Fact]
  public void Call_KeepsPendingValuesBelowIt()
  {
    Assert.Equal("[1, 10, 3]\n", Run(Double + "[1, double(5), 3] >> print"));
  }

  [Fact]
  public void CallInsideAFor_RunsEveryRound()
  {
    Assert.Equal("[1, 4, 9, 16, 25]\n", Run("fn sq(n: int): int { n * n }\n1..=5 >> for i { i >> sq } >> print"));
  }

  [Fact]
  public void ForInsideAFunction_UsesTheFunctionsOwnSlots()
  {
    Assert.Equal(
      "[2, 4]\n[6]\n",
      Run(
        "fn evens(xs: [int]): [int] { xs >> for x { if x % 2 == 0 { x } } }\n" +
        "[1, 2, 3, 4] >> evens >> print\n{\n  0 -> a\n  [5, 6] >> evens\n} >> print"));
  }

  [Fact]
  public void BreakAndContinueAroundACall_StillWork()
  {
    Assert.Equal(
      "[1, 30]\n",
      Run(
        "fn f(n: int): int { n * 10 }\n" +
        "[1, 2, 3, 4] >> for n {\n  if n == 2 { continue }\n  if n == 3 { break n >> f }\n  n\n} >> print"));
  }

  [Fact]
  public void LocalsOfAFunction_DoNotOutliveTheCall()
  {
    Assert.Equal(
      "3\n3\n",
      Run("fn f(): int {\n  1 -> a\n  2 -> b\n  a + b\n}\nf() >> print\nf() >> print"));
  }

  [Fact]
  public void Function_ReadsATopLevelVariable()
  {
    Assert.Equal("true\nfalse\n", Run("10 -> limit\nfn small(x: int): bool { x < limit }\n5 >> small >> print\n50 >> small >> print"));
  }

  [Fact]
  public void Function_CanChangeAMutableGlobal()
  {
    Assert.Equal("2\n", Run("0 -> mut count\nfn bump() { count + 1 => count }\nbump()\nbump()\ncount >> print"));
  }

  [Fact]
  public void FunctionInAVariable_CanBeCalled()
  {
    Assert.Equal("6\n", Run(Double + "double -> d\n3 >> d >> print"));
  }

  [Theory]
  [InlineData("fn f() {}\nf >> print", "<fn f>")]
  [InlineData("fn f() {}\n(f == f) >> print", "true")]
  [InlineData("fn f() {}\nfn g() {}\n(f == g) >> print", "false")]
  [InlineData("fn f() {}\nf -> g\n(f == g) >> print", "true")]
  [InlineData("fn f() {}\n[f] >> print", "[<fn f>]")]
  public void FunctionValues_PrintAndCompareByIdentity(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Theory]
  [InlineData(Double + "double(1, 2)", "'double' takes 1 argument, got 2", "double(1, 2)")]
  [InlineData(Double + "double()", "'double' takes 1 argument, got 0", "double()")]
  [InlineData("fn add(a: int, b: int): int { a + b }\nadd(1)", "'add' takes 2 arguments, got 1", "add(1)")]
  [InlineData("fn f() {}\nf(1)", "'f' takes 0 arguments, got 1", "f(1)")]
  public void WrongNumberOfArguments_IsARuntimeErrorAtTheCall(string source, string message, string call)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(call, Covered(source, error.Span));
  }

  [Theory]
  [InlineData("1 -> f\nf(2)", "expected function, found int")]
  [InlineData("\"f\" -> f\nf()", "expected function, found string")]
  [InlineData("[1] -> f\nf(0)", "expected function, found [int]")]
  // The type checker reports these before the program runs, with the
  // VM's wording.
  public void CallingANonFunction_IsAnError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // An error inside a function points into the function, and what was
  // printed before it stays.
  [Fact]
  public void ErrorInsideAFunction_PointsIntoTheFunction()
  {
    const string source = "fn f(x: int): int { 10 / x }\n\"before\" >> print\n0 >> f >> print";
    var (output, diagnostics) = RunWithDiagnostics(source);
    var error = Assert.Single(diagnostics);

    Assert.Equal("before\n", output);
    Assert.Equal("division by zero", error.Message);
    Assert.Equal("10 / x", Covered(source, error.Span));
  }

  [Fact]
  public void ErrorAfterACall_PointsIntoTheCaller()
  {
    const string source = Double + "double(1) / 0";

    Assert.Equal(Double.Length, RunError(source).Span.Start.Index);
  }

  [Fact]
  public void DeepRecursion_Runs()
  {
    Assert.Equal(
      "10000\n",
      Run("fn depth(n: int): int { if n == 0 { 0 } else { 1 + depth(n - 1) } }\n10000 >> depth >> print"));
  }

  // Recursion that has work left after the call; in tail position it is a
  // loop, and an endless one never ends.
  [Fact]
  public void EndlessRecursion_IsAStackOverflowError()
  {
    Assert.Equal("stack overflow", RunError("fn f(n: int): int { 1 + f(n + 1) }\nf(0)").Message);
  }

  [Fact]
  public void ManyCalls_DoNotGrowTheStack()
  {
    Assert.Equal(
      "100000\n",
      Run("fn one(): int { 1 }\n0 -> mut sum\n0..100000 >> for i { sum + one() => sum }\nsum >> print"));
  }
}

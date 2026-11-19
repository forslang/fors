using Fors.Cli;
using Fors.Cli.Commands;
using Fors.Syntax;

namespace Fors.Tests;

// `test "name" { … }` blocks, run by `fors test` (Pipeline.Test) without the
// file's top-level code, each on its own, and left out by `fors run`; and
// the assertions `assert` and `assert_eq`.
public class TestBlockTests
{
  private const string Digits = """
    use std.strings

    fn digits(line: string): [int] {
      line >> strings.chars >> for c { if c >> strings.is_digit { c >> int } }
    }

    """;

  private static IReadOnlyList<TestResult> Tests(string source)
  {
    var result = Pipeline.Test(source);
    Assert.Empty(result.Diagnostics);
    return result.Tests;
  }

  private static IReadOnlyList<Diagnostic> Errors(string source) => Pipeline.Test(source).Diagnostics;

  private static (string Output, IReadOnlyList<Diagnostic> Errors) Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    return (output.ToString(), errors);
  }

  // Parsing.

  [Fact]
  public void ATest_ParsesAsADeclaration()
  {
    var parsed = Pipeline.Parse("test \"adds\" {\n  1 + 1 >> assert_eq(2)\n}\n1 >> print");

    Assert.Empty(parsed.Diagnostics);
    var test = Assert.Single(parsed.Program.Tests);
    Assert.Equal("adds", test.Name);
    Assert.Equal("(test \"adds\" (block (call assert_eq (+ 1 1) 2)))\n(call print 1)", Printer.Print(parsed.Program));
  }

  // `test` is a keyword only before a text, so it stays a name.
  [Fact]
  public void Test_IsStillAName()
  {
    var (calls, callErrors) = Run("fn test(n: int): int { n + 1 }\n5 >> test >> print\ntest(1) >> print");
    var (binds, bindErrors) = Run("3 -> test\ntest >> print");

    Assert.Empty(callErrors);
    Assert.Empty(bindErrors);
    Assert.Equal(("6\n2\n", "3\n"), (calls, binds));
  }

  [Theory]
  [InlineData("fn f() {\n  test \"a\" { 1 }\n}", "tests can only be declared at the top level")]
  [InlineData("1 -> x\ntest \"a {x}\" { 1 }", "a test's name is plain text, without '{…}' in it")]
  public void AMisplacedOrMisnamedTest_IsAnError(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Pipeline.Parse(source).Diagnostics).Message);
  }

  // Checking and compiling.

  [Theory]
  [InlineData("test \"a\" { 1 + \"x\" }", "expected int, found string")]
  [InlineData("test \"a\" { 1 }\ntest \"a\" { 2 }", "there is already a test named \"a\"")]
  [InlineData("test \"  \" { 1 }", "a test needs a name, such as test \"part 1 on the sample\"")]
  [InlineData("test \"a\" { 1 >> assert_eq(\"1\") }", "expected int, found string")]
  public void ATestsBody_IsChecked(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Errors(source)).Message);
  }

  [Fact]
  public void AFunctionOnlyATestUses_IsntUnused()
  {
    var compiled = Pipeline.Compile("fn helper(): int { 1 }\nfn unused(): int { 2 }\ntest \"a\" { helper() >> assert_eq(1) }");

    Assert.Equal("'unused' is never used", Assert.Single(compiled.Warnings).Message);
  }

  // Tests run without the top-level code, so the variables it binds were
  // never set: reaching one, itself or through a function, is an error.
  [Theory]
  [InlineData("\"x\" -> sample\ntest \"a\" { sample >> assert_eq(\"x\") }")]
  [InlineData("\"x\" -> sample\nfn get(): string { sample }\ntest \"a\" { get() >> assert_eq(\"x\") }")]
  [InlineData("0 -> mut count\nfn bump() { count + 1 => count }\ntest \"a\" { bump() }")]
  public void ATestReachingATopLevelVariable_IsAnError(string source)
  {
    var error = Assert.Single(Errors(source));

    Assert.Matches("^this test uses '(sample|count)', which the top-level code binds$", error.Message);
    Assert.Matches("^'(sample|count)' is bound here$", Assert.Single(error.RelatedLabels).Text);
  }

  // Running.

  [Fact]
  public void PassingAndFailingTests_AreEachReported()
  {
    var results = Tests(Digits + """
      test "the digits of a line" {
        "a1b2c3" >> digits >> assert_eq([1, 2, 3])
      }

      test "a wrong answer" {
        [1, 2, 3] >> assert_eq([1, 2, 4])
      }

      test "a plain assert" {
        assert(1 + 1 == 3)
      }

      test "a runtime error" {
        (1 / 0) >> print
      }
      """);

    Assert.Equal(["the digits of a line", "a wrong answer", "a plain assert", "a runtime error"],
      results.Select(r => r.Name));
    Assert.Equal([true, false, false, false], results.Select(r => r.Passed));
    Assert.Equal(("assert_eq failed", "[1, 2, 4]", "[1, 2, 3]"),
      (results[1].Failure!.Message, results[1].Expected, results[1].Actual));
    Assert.Equal(("assert failed", null, null),
      (results[2].Failure!.Message, results[2].Expected, results[2].Actual));
    Assert.Equal("division by zero", results[3].Failure!.Message);
  }

  [Fact]
  public void AFailure_IsReportedAtTheAssert()
  {
    const string source = "test \"a\" {\n  1 >> print\n  2 >> assert_eq(3)\n}";

    var failure = Tests(source)[0].Failure!;

    Assert.Equal("2 >> assert_eq(3)", source[failure.Span.Start.Index..failure.Span.End.Index]);
  }

  [Fact]
  public void TheTopLevelCode_DoesntRun_AndATestsOutputIsKept()
  {
    var results = Tests("\"top level\" >> print\ntest \"a\" {\n  \"inside\" >> print\n  5 >> dbg -> _x\n}");

    Assert.True(results[0].Passed);
    Assert.Equal("inside\n4:11: 5\n", results[0].Output);
  }

  // Each test starts afresh: what one changes, the next never sees.
  [Fact]
  public void Tests_DontSeeEachOthersChanges()
  {
    var results = Tests("""
      fn fresh(): [int] { [] }
      test "first" {
        fresh() -> mut xs
        xs >> push(1) => xs
        xs >> length >> assert_eq(1)
      }

      test "second" {
        fresh() >> length >> assert_eq(0)
      }
      """);

    Assert.All(results, r => Assert.True(r.Passed));
  }

  [Fact]
  public void ModulesAndTheirValues_AreThereInATest()
  {
    var folder = Directory.CreateTempSubdirectory("fors-test-blocks");
    try
    {
      File.WriteAllText(Path.Combine(folder.FullName, "common.fors"),
        "10 -> pub limit\npub fn double(n: int): int { n * 2 }\n");
      var main = Path.Combine(folder.FullName, "main.fors");
      const string source = "use common\ntest \"a\" { common.limit >> common.double >> assert_eq(20) }\n";
      File.WriteAllText(main, source);

      var result = Pipeline.Test(source, main);

      Assert.Empty(result.Diagnostics);
      Assert.True(Assert.Single(result.Tests).Passed);
    }
    finally
    {
      folder.Delete(recursive: true);
    }
  }

  [Fact]
  public void ExitInATest_FailsIt()
  {
    var failure = Tests("test \"a\" { 3 >> exit }")[0].Failure;

    Assert.Equal("the test called exit(3)", failure!.Message);
  }

  [Fact]
  public void Run_LeavesTheTestsOut()
  {
    var (output, errors) = Run("test \"a\" { \"in the test\" >> print }\n\"program\" >> print");

    Assert.Empty(errors);
    Assert.Equal("program\n", output);
  }

  [Fact]
  public void Only_PicksTheTestsToRun()
  {
    var result = Pipeline.Test("test \"part 1\" { 1 }\ntest \"part 2\" { 2 }\ntest \"other\" { 3 }",
      only: name => name.StartsWith("part"));

    Assert.Equal(["part 1", "part 2"], result.Tests.Select(t => t.Name));
    Assert.Equal(["part 1", "part 2", "other"], Pipeline.TestNames("test \"part 1\" { 1 }\ntest \"part 2\" { 2 }\ntest \"other\" { 3 }"));
  }

  [Fact]
  public void HasTests_TellsFilesWithTestsApart()
  {
    Assert.True(Pipeline.HasTests("test \"a\" { 1 }"));
    Assert.False(Pipeline.HasTests("1 -> test\ntest >> print"));
  }

  // The assertions outside tests: a failed one stops the program.
  [Fact]
  public void AFailedAssertEq_OutsideATest_StopsTheProgram_ShowingBothValues()
  {
    var (output, errors) = Run("1 >> print\n\"a\" >> assert_eq(\"b\")\n2 >> print");

    var error = Assert.Single(errors);
    Assert.Equal("1\n", output);
    Assert.Equal("assert_eq failed", error.Message);
    Assert.Equal(["expected: \"b\"", "actual:   \"a\""], error.NoteLines);
  }

  [Fact]
  public void APassingAssert_GivesNone()
  {
    var (output, errors) = Run("assert(true) >> print\n[1] >> assert_eq([1]) >> print");

    Assert.Empty(errors);
    Assert.Equal("none\nnone\n", output);
  }

  // The CLI's mark under the first difference.

  [Theory]
  [InlineData("[1, 2, 4]", "[1, 2, 3]", "                   ^")]
  [InlineData("\"日本\"", "\"日x\"", "               ^")]
  [InlineData("12", "123", "              ^")]
  public void TheDifference_IsMarkedUnderItsFirstCharacter(string expected, string actual, string mark)
  {
    Assert.Equal($"  expected: {expected}\n  actual:   {actual}\n{mark}\n",
      TestCommand.Difference(expected, actual, color: false));
  }

  [Fact]
  public void ALongValue_IsShownAroundItsDifference()
  {
    var expected = new string('a', 300) + "b" + new string('a', 300);
    var actual = new string('a', 300) + "c" + new string('a', 300);

    var lines = TestCommand.Difference(expected, actual, color: false).Split('\n');

    Assert.StartsWith("  expected: …aaa", lines[0]);
    Assert.EndsWith("aaa…", lines[0]);
    Assert.Equal(lines[1].IndexOf('c', "  actual:   ".Length), lines[2].IndexOf('^'));
  }
}

// `fors test` on real files: its exit code. It prints the tests' list.
public sealed class TestCommandTests : IDisposable
{
  private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("fors-test-command");

  public void Dispose() => _folder.Delete(recursive: true);

  private string Write(string name, string source)
  {
    var path = Path.Combine(_folder.FullName, name);
    File.WriteAllText(path, source);
    return path;
  }

  private static int Invoke(params string[] args)
  {
    var result = new ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  [Fact]
  public void PassingTests_Succeed()
  {
    Write("a.fors", "test \"adds\" { 1 + 1 >> assert_eq(2) }");
    Write("no_tests.fors", "this isn't Fors at all");

    Assert.Equal(ExitCode.Success, Invoke("test", _folder.FullName));
  }

  [Fact]
  public void AFailingTest_Fails()
  {
    var file = Write("a.fors", "test \"adds\" { 1 + 1 >> assert_eq(3) }");

    Assert.Equal(ExitCode.Failure, Invoke("test", file));
  }

  [Fact]
  public void AFileWithErrors_Fails()
  {
    var file = Write("a.fors", "test \"adds\" { 1 + \"x\" }");

    Assert.Equal(ExitCode.Failure, Invoke("test", file));
  }

  // --filter picks tests by part of their name, ignoring case; --exact by
  // the whole name. Nothing matching isn't a failure, as in cargo test.
  [Theory]
  [InlineData(new[] { "--filter", "GOOD" }, 0)]
  [InlineData(new[] { "--filter", "good", "--exact" }, 0)]
  [InlineData(new[] { "--filter", "a good one", "--exact" }, 0)]
  [InlineData(new[] { "--filter", "bad" }, 1)]
  public void TheFilter_PicksTheTests(string[] options, int exitCode)
  {
    var file = Write("a.fors", "test \"a good one\" { 1 >> assert_eq(1) }\ntest \"a bad one\" { 1 >> assert_eq(2) }");

    Assert.Equal(exitCode == 0 ? ExitCode.Success : ExitCode.Failure, Invoke(["test", file, .. options]));
  }

  // A test that fails inside a module it uses shows the error in the
  // module's file, not the test's.
  [Fact]
  public void AFailureInAModule_ShowsTheModulesFile()
  {
    Write("lib.fors", "pub fn half(n: int): int {\n  \"half\" >> todo\n}\n");
    var file = Write("lib.tests.fors", "use lib.half\n\ntest \"halves\" {\n  4 >> half >> assert_eq(2)\n}\n");
    var source = File.ReadAllText(file);
    var test = Pipeline.Test(source, file).Tests.Single();

    var shortForm = TestCommand.Failure(test, "lib.tests.fors", source, ErrorFormat.Short, color: false);
    var frame = TestCommand.Failure(test, "lib.tests.fors", source, ErrorFormat.Frame, color: false);

    Assert.EndsWith($"lib.fors:2:3: error: not implemented yet: half\n", shortForm);
    Assert.DoesNotContain("lib.tests.fors", shortForm);
    Assert.Contains("lib.fors:2:3", frame);
    Assert.Contains("\"half\" >> todo", frame);
    Assert.DoesNotContain("lib.tests.fors", frame);
  }

  [Fact]
  public void NoTests_Succeeds()
  {
    Write("a.fors", "1 >> print");

    Assert.Equal(ExitCode.Success, Invoke("test", _folder.FullName));
  }
}

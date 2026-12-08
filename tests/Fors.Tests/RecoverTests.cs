namespace Fors.Tests;

// std.panics.recover contains a runtime error: the work's failure comes
// back as an Err(Panic(…)) with its message and place, instead of ending
// the program, and the program goes on as it was before the call.
public class RecoverTests
{
  private static string Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run("use std.panics\n" + source, output, path: path);
    Assert.Empty(errors);
    return output.ToString();
  }

  [Fact]
  public void WorkThatFinishes_GivesItsValue()
  {
    Assert.Equal("Ok(5)\nOk(none)\n", Run("fn() { 2 + 3 } >> panics.recover >> print\nfn() { } >> panics.recover >> print"));
  }

  [Theory]
  [InlineData("fn(): int { 1 / 0 }", "division by zero")]
  [InlineData("fn(): int { 9223372036854775807 + 1 }", "integer overflow")]
  [InlineData("fn(): int { [1] >> get(5) >> expect(\"no fifth\") }", "no fifth")]
  [InlineData("fn(): int { \"part 2\" >> todo }", "not implemented yet: part 2")]
  [InlineData("fn(): int { \"abc\" >> int }", "can't convert \"abc\" to int")]
  [InlineData("fn() { assert(1 > 2) }", "assert failed")]
  [InlineData("fn(): [int] { [1, 2] >> std.lists.map(fn(x: int): int { 10 / (x - 1) }) }", "division by zero")]
  public void ARuntimeError_IsTheErrsMessage(string work, string message)
  {
    var output = Run($"{work} >> panics.recover >> match {{ Ok(_) {{ \"ok\" }} Err(p) {{ p.message }} }} >> print");

    Assert.Equal(message + "\n", output);
  }

  [Fact]
  public void AStackOverflow_IsContained()
  {
    const string source = """
      fn down(n: int): int { 1 + down(n + 1) }
      fn() { down(0) } >> panics.recover >> match { Ok(_) { "ok" } Err(p) { p.message } } >> print
      "goes on" >> print
      """;

    Assert.Equal("stack overflow\ngoes on\n", Run(source));
  }

  [Fact]
  public void ThePanic_SaysWhereTheErrorHappened()
  {
    const string source = """
      fn divide(a: int, b: int): int { a / b }
      fn() { divide(1, 0) } >> panics.recover >> match {
        Ok(_) { "ok" }
        Err(p) { "{p.file}|{p.line}:{p.column}" }
      } >> print
      fn(): [int] { [1, 2] >> std.lists.map(fn(x: int): int { 10 / (x - 1) }) } >> panics.recover >> match {
        Ok(_) { "ok" }
        Err(p) { "{p.line}:{p.column}" }
      } >> print
      """;

    // without a file the file is ""; the line counts the `use` above
    Assert.Equal("|2:34\n7:57\n", Run(source));
  }

  [Fact]
  public void ThePanicsFile_IsTheProgramsPathAsGiven()
  {
    var folder = Directory.CreateTempSubdirectory("fors-recover-").FullName;
    try
    {
      var path = Path.Combine(folder, "prog.fors");
      var output = Run("fn() { 1 / 0 } >> panics.recover >> match { Ok(_) { \"\" } Err(p) { p.file } } >> print", path);

      Assert.Equal(path + "\n", output);
    }
    finally
    {
      Directory.Delete(folder, true);
    }
  }

  [Fact]
  public void TheProgram_GoesOnAsItWas()
  {
    // in a loop inside a function: the locals, the loop and the calls around
    // the failure are as they were
    const string source = """
      fn risky(n: int): int { 100 / (n - 2) }
      fn total(): int {
        10 -> base
        [0, 1, 2, 3] >> for n {
          fn() { risky(n) } >> panics.recover ?? -1
        } >> std.lists.sum >> then s { s + base }
      }
      total() >> print
      total() >> print
      """;

    Assert.Equal("-41\n-41\n", Run(source));
  }

  [Fact]
  public void RecoverInsideRecover_CatchesWhereItIs()
  {
    const string source = """
      fn() {
        fn() { 1 / 0 } >> panics.recover >> print
        "inner done" >> print
      } >> panics.recover >> print
      """;

    Assert.Equal(
      "Err(Panic(message: \"division by zero\", file: \"\", line: 3, column: 10))\ninner done\nOk(none)\n", Run(source));
  }

  [Fact]
  public void AMutGlobalChangedBeforeTheFailure_StaysChanged()
  {
    const string source = """
      0 -> mut count
      fn step() {
        count + 1 => count
        1 / 0 >> print
      }
      fn() { step() } >> panics.recover -> _r
      count >> print
      """;

    Assert.Equal("1\n", Run(source));
  }

  [Fact]
  public void Exit_StillEndsTheProgram()
  {
    var output = new StringWriter { NewLine = "\n" };
    int? code = null;

    var errors = Pipeline.Run("use std.panics\nfn() { 3 >> exit } >> panics.recover >> print\n\"after\" >> print", output,
      exited: c => code = c);

    Assert.Empty(errors);
    Assert.Equal(3, code);
    Assert.Equal("", output.ToString());
  }

  [Fact]
  public void AnErrorOutsideRecover_StillEndsTheProgram()
  {
    var output = new StringWriter { NewLine = "\n" };

    var errors = Pipeline.Run("use std.panics\nfn() { 1 } >> panics.recover >> print\n1 / 0 >> print", output);

    Assert.Equal("division by zero", Assert.Single(errors).Message);
    Assert.Equal("Ok(1)\n", output.ToString());
  }

  [Fact]
  public void TheSystemPrimitive_IsOnlyForTheStandardLibrary()
  {
    Assert.Contains(Pipeline.Compile("fn() { 1 } >> std.system.recover >> print").Diagnostics,
      d => d.Message == "'std.system' is only for the standard library");
  }

  // Natively a program using recover checks a flag after each call that
  // can fail (see LlvmTests for running it); one that doesn't is compiled
  // without the checks.
  [Fact]
  public void NativeCode_ChecksTheFlag_OnlyInAProgramUsingRecover()
  {
    var using_ = Pipeline.EmitLlvm("use std.panics\nfn f(): int { 1 }\nfn() { f() + 1 } >> panics.recover >> print", "t.fors");
    var not = Pipeline.EmitLlvm("fn f(): int { 1 }\nfn() { f() }() >> print", "t.fors");

    Assert.False(using_.Refused);
    Assert.Empty(using_.Diagnostics);
    Assert.Matches(@"%t\d+ = load i8, ptr @fors_failing", using_.Text);
    Assert.DoesNotMatch(@"%t\d+ = load i8, ptr @fors_failing", not.Text);
    Assert.Contains("@fors_fail(ptr, i64, i64, i64, i64, i64, i64) noreturn", not.Text);
  }

  // std.panics.resume: clean up, then fail again with the same message at
  // the same place, which an outer recover catches as it was, a module's
  // file included.
  [Fact]
  public void Resume_FailsAgainWithTheSameMessageAndPlace()
  {
    var folder = Directory.CreateTempSubdirectory("fors-resume-").FullName;
    try
    {
      File.WriteAllText(Path.Combine(folder, "maths.fors"), "pub fn divide(n: int): int {\n  10 / n\n}\n");
      var path = Path.Combine(folder, "main.fors");
      const string source = """
        use maths
        fn guarded(work: fn(): int): int {
          work >> panics.recover >> match {
            Ok(value) { value }
            Err(panic) {
              "cleaning up" >> print
              panic >> panics.resume
            }
          }
        }
        fn() { guarded(fn() { maths.divide(0) }) } >> panics.recover >> match {
          Ok(_) { "no error?" }
          Err(p) { "{p.message} at {p.file >> std.paths.name}:{p.line}:{p.column}" }
        } >> print
        """;
      File.WriteAllText(path, "use std.panics\n" + source);

      Assert.Equal("cleaning up\ndivision by zero at maths.fors:2:3\n", Run(source, path));

    }
    finally
    {
      Directory.Delete(folder, true);
    }
  }

  [Fact]
  public void Resume_OutsideRecover_EndsTheProgramAtTheOriginalPlace()
  {
    var output = new StringWriter { NewLine = "\n" };

    var errors = Pipeline.Run("""
      use std.panics
      fn() { 1 / 0 } >> panics.recover >> match {
        Ok(_) { }
        Err(p) { p >> panics.resume }
      }
      """, output);

    var error = Assert.Single(errors);
    Assert.Equal("division by zero", error.Message);
    Assert.Equal((2, 8), (error.Span.Start.Line, error.Span.Start.Column));
  }
}

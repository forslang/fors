namespace Fors.Tests;

// Lazy sequences (std.seqs): a Seq is a recipe of items worked out one at
// a time, when asked for; `1..` is the ints from 1 on, and a `for` reads one
// item per round.
public class SeqTests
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

  private static string Show(string expression) => Run($"use std.seqs\n{expression} >> print");

  // Making and changing sequences

  [Theory]
  [InlineData("seqs.count_from(5) >> seqs.take(3) >> seqs.to_list", "[5, 6, 7]")]
  [InlineData("[1, 2, 3] >> seqs.from >> seqs.to_list", "[1, 2, 3]")]
  [InlineData("[none, 1] >> seqs.from >> seqs.to_list", "[none, 1]")]
  [InlineData("seqs.empty() >> seqs.take(2) >> seqs.to_list -> e: [int]\ne", "[]")]
  [InlineData("seqs.repeat(\"x\") >> seqs.take(3) >> seqs.to_list", "[\"x\", \"x\", \"x\"]")]
  [InlineData("seqs.iterate(1, fn(n) { n * 3 }) >> seqs.take(4) >> seqs.to_list", "[1, 3, 9, 27]")]
  [InlineData("seqs.unfold(1, fn(n) { if n > 20 { none } else { (n, n * 2) } }) >> seqs.to_list", "[1, 2, 4, 8, 16]")]
  [InlineData("seqs.concat([1] >> seqs.from, [2, 3] >> seqs.from) >> seqs.to_list", "[1, 2, 3]")]
  [InlineData("1.. >> seqs.map(fn(n) { n * n }) >> seqs.take(4) >> seqs.to_list", "[1, 4, 9, 16]")]
  [InlineData("1.. >> seqs.filter(fn(n) { n % 3 == 0 }) >> seqs.take(3) >> seqs.to_list", "[3, 6, 9]")]
  [InlineData("[1, 2] >> seqs.from >> seqs.take(5) >> seqs.to_list", "[1, 2]")]
  [InlineData("1.. >> seqs.take(0) >> seqs.to_list", "[]")]
  [InlineData("1.. >> seqs.take_while(fn(n) { n < 4 }) >> seqs.to_list", "[1, 2, 3]")]
  [InlineData("1.. >> seqs.drop(2) >> seqs.take(2) >> seqs.to_list", "[3, 4]")]
  [InlineData("[1, 2] >> seqs.from >> seqs.drop(5) >> seqs.to_list", "[]")]
  [InlineData("1.. >> seqs.drop_while(fn(n) { n < 4 }) >> seqs.take(2) >> seqs.to_list", "[4, 5]")]
  [InlineData("[\"a\", \"b\"] >> seqs.from >> seqs.enumerate >> seqs.to_list", "[(0, \"a\"), (1, \"b\")]")]
  [InlineData("seqs.zip(1.., [\"a\", \"b\"] >> seqs.from) >> seqs.to_list", "[(1, \"a\"), (2, \"b\")]")]
  [InlineData("[1, 2, 3] >> seqs.from >> seqs.flat_map(fn(n) { seqs.repeat(n) >> seqs.take(n) }) >> seqs.to_list",
    "[1, 2, 2, 3, 3, 3]")]
  [InlineData("[1, 2, 3, 4, 5] >> seqs.from >> seqs.chunks(2) >> seqs.to_list", "[[1, 2], [3, 4], [5]]")]
  [InlineData("[1, 2, 3, 4] >> seqs.from >> seqs.windows(3) >> seqs.to_list", "[[1, 2, 3], [2, 3, 4]]")]
  [InlineData("[1, 2] >> seqs.from >> seqs.windows(3) >> seqs.to_list", "[]")]
  [InlineData("[1, 2, 3] >> seqs.from >> seqs.scan(0, fn(a, n) { a + n }) >> seqs.to_list", "[1, 3, 6]")]
  public void ASequence_GivesItsItems(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Show(expression));
  }

  // Reading it

  [Theory]
  [InlineData("1.. >> seqs.first", "1")]
  [InlineData("seqs.empty() >> seqs.first -> f: int?\nf", "none")]
  [InlineData("1.. >> seqs.find(fn(n) { n * n > 50 })", "8")]
  [InlineData("[1, 2] >> seqs.from >> seqs.find(fn(n) { n > 5 })", "none")]
  [InlineData("[1, 2, 3, 4] >> seqs.from >> seqs.count(fn(n) { n % 2 == 0 })", "2")]
  [InlineData("[1, 2, 3] >> seqs.from >> seqs.fold(10, fn(a, n) { a + n })", "16")]
  [InlineData("1.. >> seqs.take(4) >> seqs.sum", "10")]
  [InlineData("[0.5, 0.25] >> seqs.from >> seqs.sum", "0.75")]
  [InlineData("1.. >> seqs.any(fn(n) { n > 3 })", "true")]
  [InlineData("[1, 2] >> seqs.from >> seqs.any(fn(n) { n > 3 })", "false")]
  [InlineData("1.. >> seqs.all(fn(n) { n < 3 })", "false")]
  [InlineData("[1, 2] >> seqs.from >> seqs.all(fn(n) { n < 3 })", "true")]
  [InlineData("[7] >> seqs.from >> seqs.pull", "(7, Seq(pull: <native fn std.seqs.from>))")]
  public void ASequence_IsRead(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Show(expression));
  }

  // Lazy: a stage's function runs only for the items asked for, and an
  // endless sequence is fine as long as something stops reading.
  [Fact]
  public void AStage_RunsOnlyForTheItemsAskedFor()
  {
    const string source = """
      use std.seqs
      0 -> mut calls
      fn tick(n: int): int {
        calls + 1 => calls
        n * 10
      }
      1.. >> seqs.map(tick) -> tens
      calls >> print
      tens >> seqs.take(3) >> seqs.to_list >> print
      calls >> print
      """;

    Assert.Equal("0\n[10, 20, 30]\n3\n", Run(source));
  }

  // A recipe: reading it again works it out again, the same.
  [Fact]
  public void ReadingTwice_GivesTheSameItems()
  {
    const string source = """
      use std.seqs
      1.. >> seqs.map(fn(n) { n * 2 }) >> seqs.take(3) -> evens
      evens >> seqs.to_list >> print
      evens >> seqs.to_list >> print
      """;

    Assert.Equal("[2, 4, 6]\n[2, 4, 6]\n", Run(source));
  }

  [Fact]
  public void ASequence_PrintsAsTheStructItIs()
  {
    Assert.Equal("Seq(pull: <native fn std.seqs.count_from>)\n", Show("1.."));
  }

  // 100,000 items through several stages: nothing deepens the stack.
  [Fact]
  public void ALongSequence_RunsInConstantStack()
  {
    Assert.Equal("33333\n", Show("1.. >> seqs.filter(fn(n) { n % 3 == 0 }) >> seqs.map(fn(n) { n / 3 }) "
                                 + ">> seqs.take_while(fn(n) { n <= 100000 }) >> seqs.drop(66667) >> seqs.to_list >> length"));
  }

  [Theory]
  [InlineData("1.. >> seqs.take(-1)", "can't take a negative amount: -1")]
  [InlineData("1.. >> seqs.drop(-2)", "can't drop a negative amount: -2")]
  [InlineData("1.. >> seqs.chunks(0)", "a chunk's size must be at least 1, not 0")]
  [InlineData("1.. >> seqs.windows(0)", "a window's size must be at least 1, not 0")]
  public void AWrongAmount_IsAnError(string expression, string message)
  {
    var (_, errors) = RunWithErrors($"use std.seqs\n{expression} -> _");

    Assert.Equal(message, Assert.Single(errors).Message);
  }

  // The endless range

  [Theory]
  [InlineData("1.. >> print", "(call print (.. 1))")]
  [InlineData("f(n..)", "(call f (.. n))")]
  [InlineData("0.. -> s", "(-> (.. 0) s)")]
  [InlineData("[1.., 2..]", "(list (.. 1) (.. 2))")]
  [InlineData("0..\nx", "(.. 0)\nx")]
  public void AnEndlessRange_IsParsed(string source, string printed)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(printed, Syntax.Printer.Print(parsed.Program));
  }

  [Fact]
  public void AnEndlessRange_CantBeInclusive()
  {
    var error = Assert.Single(Pipeline.Parse("1..= >> print").Diagnostics);

    Assert.Equal("an endless range has no end to include: write '1..'", error.Message);
  }

  [Fact]
  public void AnEndlessRange_IsASeqOfInts_WithoutAUse()
  {
    Assert.Equal("[3, 4]\n", Run("3.. >> std.seqs.take(2) >> std.seqs.to_list >> print"));
    Assert.Equal("expected int, found string", Assert.Single(RunWithErrors("\"a\".. -> s").Errors).Message);
    Assert.Equal("expected [int], found Seq[int]", Assert.Single(RunWithErrors("1.. -> s: [int]").Errors).Message);
  }

  [Fact]
  public void TheFormatter_KeepsAnEndlessRangesSpaces()
  {
    Assert.Equal("1.. >> for n { n }\n0.. -> s\nf(1..)\n", Pipeline.Format("1..  >>  for n { n }\n0..->s\nf(1..)\n").Text);
  }

  // A for over a sequence

  [Fact]
  public void AFor_ReadsOneItemPerRound_AndStopsWithBreak()
  {
    const string source = """
      1.. >> for n {
        if n * n > 50 { break }
        n * n
      } >> print
      10.. >> for n { if n > 12 { break n } else { continue } } >> print
      """;

    Assert.Equal("[1, 4, 9, 16, 25, 36, 49]\n[13]\n", Run(source));
  }

  [Fact]
  public void AFor_OverAFiniteSequence_TakesItsItems_ApartToo()
  {
    const string source = """
      use std.seqs
      [(1, "a"), (2, "b")] >> seqs.from >> for (n, s) { "{s}{n}" } >> print
      1.. >> seqs.take(3) >> for n { if n == 2 { continue } else { n } } >> print
      seqs.empty() >> for n { n + 1 } -> e: [int]
      e >> print
      """;

    Assert.Equal("[\"a1\", \"b2\"]\n[1, 3]\n[]\n", Run(source));
  }

  [Fact]
  public void AReturn_LeavesAForOverASequence()
  {
    const string source = """
      fn first_square_over(limit: int): int {
        1.. >> for n { if n * n > limit { return n * n } }
        0
      }
      first_square_over(30) >> print
      """;

    Assert.Equal("36\n", Run(source));
  }

  [Fact]
  public void ForsOverSequences_Nest()
  {
    const string source = """
      use std.seqs
      1.. >> seqs.take(2) >> for a { 1.. >> seqs.take(2) >> for b { a * 10 + b } } >> print
      """;

    Assert.Equal("[[11, 12], [21, 22]]\n", Run(source));
  }

  [Fact]
  public void ABuiltFile_RunsSequences()
  {
    var built = Pipeline.Build("1.. >> for n { if n > 3 { break } else { n } } >> print", "seq.fors");
    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes!, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("[1, 2, 3]\n", output.ToString());
  }

  [Fact]
  public void AForOverSomethingElse_SaysSequencesToo()
  {
    Assert.Equal("expected list, range, set or sequence, found int",
      Assert.Single(RunWithErrors("5 >> for n { n } -> _").Errors).Message);
  }

  // The stages are written in C# and call the functions they are given
  // through the VM; what those functions do works as anywhere.

  [Fact]
  public void AFunctionCalledFromCSharp_CanBeAnyFunctionValue()
  {
    const string source = """
      use std.seqs
      fn triple(n: int): int { n * 3 }
      10 -> step
      [1, 2] >> seqs.from >> seqs.map(triple) >> seqs.to_list >> print
      [1, 2] >> seqs.from >> seqs.map(fn(n) { n + step }) >> seqs.to_list >> print
      [1, 2] >> seqs.from >> seqs.map(string) >> seqs.to_list >> print
      [1, 2] >> seqs.from >> seqs.map(fn(n) { n >> string }) >> seqs.to_list >> print
      """;

    Assert.Equal("[3, 6]\n[11, 12]\n[\"1\", \"2\"]\n[\"1\", \"2\"]\n", Run(source));
  }

  // A function C# calls may itself use stages that call back again.
  [Fact]
  public void CallsFromCSharp_Nest()
  {
    const string source = """
      use std.seqs
      1.. >> seqs.take(3)
        >> seqs.flat_map(fn(n) { 1.. >> seqs.take(n) >> seqs.map(fn(k) { n * 10 + k }) })
        >> seqs.to_list >> print
      """;

    Assert.Equal("[11, 21, 22, 31, 32, 33]\n", Run(source));
  }

  [Fact]
  public void AnErrorInAFunctionCalledFromCSharp_IsReportedWhereItIs()
  {
    const string source = "use std.seqs\n1.. >> seqs.map(fn(n) { 10 / (n - 3) }) >> seqs.to_list >> print";

    var (_, errors) = RunWithErrors(source);

    var error = Assert.Single(errors);
    Assert.Equal("division by zero", error.Message);
    Assert.Equal("10 / (n - 3)", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Fact]
  public void AWrongNumberOfArguments_FromCSharp_IsAnError()
  {
    var (_, errors) = RunWithErrors("use std.seqs\nnone -> mut two\nfn(a: int, b: int): int { a + b } => two\n"
                                    + "[1] >> seqs.from >> seqs.map(two) >> seqs.to_list >> print");

    Assert.Equal("'lambda' takes 2 arguments, got 1", Assert.Single(errors).Message);
  }

  [Fact]
  public void Exit_FromAFunctionCalledFromCSharp_EndsTheProgram()
  {
    var output = new StringWriter { NewLine = "\n" };
    int? code = null;
    var errors = Pipeline.Run("use std.seqs\n1.. >> seqs.map(fn(n) { if n == 3 { exit(4) }\nn }) "
                              + ">> seqs.take(5) >> for n { n >> print }", output, exited: c => code = c);

    Assert.Empty(errors);
    Assert.Equal("1\n2\n", output.ToString());
    Assert.Equal(4, code);
  }

  // Each call from C# takes the thread's own stack: recursion through one
  // ends in a runtime error, not a crash, even on a small stack.
  [Fact]
  public void RecursionThroughCSharp_IsAStackOverflow_NotACrash()
  {
    const string source = """
      use std.seqs
      fn down(n: int): int {
        if n == 0 { 0 } else { [n] >> seqs.from >> seqs.map(fn(x) { down(x - 1) }) >> seqs.to_list >> get(0) ?? 0 }
      }
      down(1000000) >> print
      """;

    IReadOnlyList<Diagnostic> errors = [];
    var thread = new Thread(() => errors = RunWithErrors(source).Errors, 1024 * 1024);
    thread.Start();
    thread.Join();

    Assert.Equal("stack overflow", Assert.Single(errors).Message);
  }

  [Fact]
  public void ShallowRecursionThroughCSharp_Works()
  {
    const string source = """
      use std.seqs
      fn down(n: int): int {
        if n == 0 { 0 } else { [n] >> seqs.from >> seqs.map(fn(x) { 1 + down(x - 1) }) >> seqs.to_list >> get(0) ?? 0 }
      }
      down(200) >> print
      """;

    // Each level goes through C# and takes the thread's real stack, so the
    // test sets the stack's size: the test runner's own threads have much
    // less on Windows than on Linux (the CLI runs on 256 MB).
    (string Output, IReadOnlyList<Diagnostic> Errors) result = ("", []);
    var thread = new Thread(() => result = RunWithErrors(source), 16 * 1024 * 1024);
    thread.Start();
    thread.Join();

    Assert.Empty(result.Errors);
    Assert.Equal("200\n", result.Output);
  }

  // windows reads on from where its first window ended, so a stage before
  // it runs once per item.
  [Fact]
  public void Windows_RunsTheStagesBeforeItOncePerItem()
  {
    const string source = """
      use std.seqs
      0 -> mut calls
      fn tick(n: int): int {
        calls + 1 => calls
        n
      }
      [1, 2, 3, 4] >> seqs.from >> seqs.map(tick) >> seqs.windows(2) >> seqs.to_list >> print
      calls >> print
      """;

    Assert.Equal("[[1, 2], [2, 3], [3, 4]]\n4\n", Run(source));
  }

  // A long run of items whose sequences are empty doesn't deepen the stack.
  [Fact]
  public void FlatMap_SkipsAnyNumberOfEmptySequences()
  {
    Assert.Equal("[100000]\n", Show("1.. >> seqs.flat_map(fn(n) { if n % 100000 == 0 { seqs.repeat(n) } "
                                     + "else { seqs.empty() } }) >> seqs.take(1) >> seqs.to_list"));
  }
}


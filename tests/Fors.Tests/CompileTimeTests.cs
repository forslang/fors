using Fors.Syntax;

namespace Fors.Tests;

// `comptime E` is worked out while compiling, on the VM in the compiler, and
// its value is a constant of the program. It may compute and read (files,
// the environment), not write or wait, and only use what exists then.
public sealed class CompileTimeTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-comptime-run-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static (string Output, IReadOnlyList<Diagnostic> Errors, IReadOnlyList<Diagnostic> Warnings) RunAll(
    string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var warnings = new List<Diagnostic>();
    var errors = Pipeline.Run(source, output, warnings: w => warnings.AddRange(w), path: path);
    return (output.ToString(), errors, warnings);
  }

  private static string Run(string source, string? path = null)
  {
    var (output, errors, _) = RunAll(source, path);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
    return output;
  }

  private static IReadOnlyList<string> Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => d.Message)];

  private const string Fib = "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n";

  [Fact]
  public void TheParser_KeepsComptime()
  {
    var parsed = Pipeline.Parse("comptime f(1) + 2 -> x");

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal("(-> (comptime (+ (call f 1) 2)) x)", Printer.Print(parsed.Program.Statements[0]));
  }

  [Fact]
  public void ValuesOfEveryKind_BecomeConstants()
  {
    Assert.Equal("""
      6765
      ["a": 1]
      [Small, Big(3)]
      ((1, "x"), Set([1, 2]), 2..5)
      P(x: 1, tags: ["t"])
      8

      """, Run(Fib + """
      enum Kind { Small, Big(int) }
      struct P { x: int, tags: [string] }
      comptime fib(20) -> answer
      comptime ["a": 1] -> table
      comptime [Small, Big(3)] -> kinds
      comptime ((1, "x"), [2, 1] >> Set, 2..5) -> mixed
      comptime P(x: 1, tags: ["t"]) -> p
      answer >> print
      table >> print
      kinds >> print
      mixed >> print
      p >> print
      (comptime fib(5)) + 3 >> print
      """));
  }

  [Fact]
  public void AComptimeValue_CanUseAnother()
  {
    Assert.Equal("[1, 4, 9]\n", Run("""
      use std.lists
      comptime [1, 2, 3] -> numbers
      comptime numbers >> lists.map(fn(n: int): int { n * n }) -> squares
      squares >> print
      """));
  }

  [Fact]
  public void AComptimeExpression_InAFunction_UsesOnlyWhatItHas()
  {
    Assert.Equal("6765\n", Run(Fib + "fn answer(): int { comptime fib(20) }\nanswer() >> print"));
  }

  private const string Functions = """
    use std.lists
    fn double(n: int): int { n * 2 }
    fn square(n: int): int { n * n }
    fn adder(k: int): fn(int): int { fn(x: int): int { x + k } }
    struct Op { name: string, run: fn(int): int }
    comptime [double, square] -> named
    comptime 10 >> adder -> add_ten
    comptime [Op(name: "inc", run: fn(x: int): int { x + 1 }), Op(name: "chain", run: fn(x: int): int { x * 3 >> double })] -> ops
    comptime ["a": adder(1), "b": square] -> table
    named >> lists.map(fn(f: fn(int): int): int { 5 >> f }) >> print
    5 >> add_ten >> print
    ops >> for op { "{op.name}: {4 >> op.run}" } >> print
    (table >> get_or("a", double))(7) >> print
    (comptime adder(100))(1) >> print
    named >> print

    """;

  [Fact]
  public void Functions_AreComptimeValues()
  {
    Assert.Equal("""
      [10, 25]
      15
      ["inc: 5", "chain: 24"]
      8
      101
      [<fn double>, <fn square>]

      """, Run(Functions));
  }

  [Fact]
  public void AFile_IsReadWhileCompiling()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"c\")");
    File.WriteAllText(Path.Combine(_folder, "words.txt"), "alpha\nbeta\n");
    var main = Path.Combine(_folder, "main.fors");
    var source = """
      use std.io.files
      use std.project
      comptime "words.txt" >> project.path >> files.read_lines ?? [] -> words
      words >> print
      """;

    Assert.Equal("[\"alpha\", \"beta\"]\n", Run(source, main));
    // baked in: the file changing later changes nothing until compiled again
    var chunkOutput = Run(source, main);
    Assert.Equal("[\"alpha\", \"beta\"]\n", chunkOutput);
  }

  // Runs the program with a cache in the test's folder, giving its output
  // and what was printed while compiling.
  private (string Output, string? Printed) Cached(string source, string path)
  {
    Pipeline.ThreadComptimeCacheFolder = Path.Combine(_folder, "cache");
    try
    {
      var (output, errors, warnings) = RunAll(source, path);
      Assert.Empty(errors);
      return (output, warnings.FirstOrDefault(w => w.Message == "printed while compiling")?.NoteLines.Single());
    }
    finally
    {
      Pipeline.ThreadComptimeCacheFolder = null;
    }
  }

  [Fact]
  public void AResult_IsKeptUntilWhatItReadChanges()
  {
    var main = Path.Combine(_folder, "main.fors");
    var data = Path.Combine(_folder, "data.txt");
    File.WriteAllText(data, "one");
    var source = """
      use std.io.files
      enum K { A(int), B }
      struct P { x: int, ks: [K] }
      comptime { files.read("DATA") ?? "missing" >> print } -> unused
      comptime files.read("DATA") ?? "missing" -> text
      comptime P(x: 1, ks: [A(2), B]) -> p
      comptime ["a": 1.5] -> m
      text >> print
      p >> print
      m >> print
      """.Replace("DATA", data.Replace("\\", "/"));

    Assert.Equal(("one\nP(x: 1, ks: [A(2), B])\n[\"a\": 1.5]\n", "one"), Cached(source, main));
    Assert.Single(Directory.GetFiles(Path.Combine(_folder, "cache")));
    // kept: the same, printed note and all
    Assert.Equal(("one\nP(x: 1, ks: [A(2), B])\n[\"a\": 1.5]\n", "one"), Cached(source, main));
    File.WriteAllText(data, "two");
    Assert.Equal(("two\nP(x: 1, ks: [A(2), B])\n[\"a\": 1.5]\n", "two"), Cached(source, main));
  }

  [Fact]
  public void AResultThatReadTheClock_IsntKept()
  {
    var main = Path.Combine(_folder, "main.fors");
    Cached("use std.time.timestamps\ncomptime timestamps.now() -> built\nbuilt >> print", main);

    Assert.False(Directory.Exists(Path.Combine(_folder, "cache")) && Directory.GetFiles(Path.Combine(_folder, "cache")).Length > 0);
  }

  [Fact]
  public void WhatItPrints_IsANoteAtTheExpression()
  {
    var (output, errors, warnings) = RunAll("comptime 1 -> a\ncomptime { \"hi\" >> print\n 2 } -> b\nb >> print");

    Assert.Empty(errors);
    Assert.Equal("2\n", output);
    var printed = Assert.Single(warnings, w => w.Message == "printed while compiling");
    Assert.Equal(2, printed.Span.Start.Line);
    Assert.Equal(["hi"], printed.NoteLines);
  }

  [Theory]
  [InlineData("fn f(n: int): int { comptime n + 1 }\n1 >> f >> print", "'n' isn't known while compiling")]
  [InlineData("5 -> x\ncomptime x + 1 -> y\ny >> print", "'x' isn't known while compiling")]
  [InlineData("comptime [1] >> bytes -> b", "a comptime value can't hold bytes (yet)")]
  [InlineData("10 -> limit\nfn g(): int { limit + 1 }\nfn f(): int { g() * 2 }\ncomptime f() -> x\nx >> print",
    "'g' reads 'limit', which only has a value when the program runs")]
  public void WhatDoesntExistWhileCompiling_IsAnError(string source, string message)
  {
    Assert.Contains(message, Errors(source));
  }

  [Theory]
  [InlineData("comptime 1 / 0 -> x\nx >> print", "division by zero")]
  [InlineData("comptime exit(3) -> x", "exit can't run while compiling")]
  [InlineData("use std.io.files\ncomptime \"x\" >> files.write(\"out.txt\") -> x",
    "only computing and reading can happen while compiling, not this (writing files, the network, tasks, waiting or the console)")]
  public void AFailureWhileCompiling_IsACompileError(string source, string message)
  {
    var errors = Errors(source);

    Assert.Contains(message, errors);
  }

  [Fact]
  public void TheEditor_DoesntRunComptimeCode()
  {
    var result = Pipeline.Compile("comptime 1 / 0 -> x\nx >> print", comptime: false);

    Assert.Empty(result.Diagnostics);
  }
}

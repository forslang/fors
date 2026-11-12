namespace Fors.Tests;

// dbg prints a value with where the call is, as "line:column: value", and
// passes the value on unchanged, so it fits anywhere in a pipe. It writes
// to the debug writer (stderr in the CLI), never to the program's output.
// The position is the end of the call: in a pipe that is just after the
// word dbg, on dbg's own line even in a pipe over several lines.
public class DbgTests
{
  private static (string Output, string Debug, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var debug = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output, debug);
    return (output.ToString(), debug.ToString(), diagnostics);
  }

  private static (string Output, string Debug) Run(string source)
  {
    var (output, debug, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return (output, debug);
  }

  [Fact]
  public void Dbg_WritesToTheDebugWriter_NotTheOutput()
  {
    var (output, debug) = Run("5 >> dbg");

    Assert.Equal("", output);
    Assert.Equal("1:9: 5\n", debug);
  }

  [Fact]
  public void Dbg_PassesTheValueOn()
  {
    var (output, debug) = Run("[3, 1, 2] >> dbg >> std.lists.sort >> dbg >> std.lists.sum >> print");

    Assert.Equal("6\n", output);
    Assert.Equal("1:17: [3, 1, 2]\n1:42: [1, 2, 3]\n", debug);
  }

  [Fact]
  public void Dbg_BeforeABind()
  {
    var (output, debug) = Run("\"hi\" >> dbg -> s\ns >> print");

    Assert.Equal("hi\n", output);
    Assert.Equal("1:12: \"hi\"\n", debug);
  }

  [Fact]
  public void Dbg_CalledDirectly_ReportsTheEndOfTheCall()
  {
    var (output, debug) = Run("dbg(5) >> print");

    Assert.Equal("5\n", output);
    Assert.Equal("1:7: 5\n", debug);
  }

  // Each value is printed as it would be inside a list: strings in quotes
  // and escaped, so "5" and 5 can be told apart.
  [Theory]
  [InlineData("5", "5")]
  [InlineData("-3", "-3")]
  [InlineData("\"5\"", "\"5\"")]
  [InlineData("\"\"", "\"\"")]
  [InlineData("\"a\\nb\"", "\"a\\nb\"")]
  [InlineData("\"say \\\"hi\\\"\"", "\"say \\\"hi\\\"\"")]
  [InlineData("true", "true")]
  [InlineData("none", "none")]
  [InlineData("[\"a\", \"b\"]", "[\"a\", \"b\"]")]
  [InlineData("[]", "[]")]
  [InlineData("[\"k\": [1]]", "[\"k\": [1]]")]
  [InlineData("[:]", "[:]")]
  [InlineData("(1..=3)", "1..4")]
  [InlineData("print", "<native fn print>")]
  [InlineData("std.lists.sort", "<native fn std.lists.sort>")]
  public void Dbg_PrintsTheValueAsWritten(string value, string printed)
  {
    var source = $"{value} >> dbg";

    var (_, debug) = Run(source);

    Assert.Equal($"1:{source.Length + 1}: {printed}\n", debug);
  }

  [Fact]
  public void Dbg_ReturnsTheSameValue()
  {
    var (output, _) = Run("[1, 2] -> xs\n((xs >> dbg) == xs) >> print\n(\"a\" >> dbg) >> print");

    Assert.Equal("true\na\n", output);
  }

  // A piped call spans the whole chain from its start, so the end of the
  // call is what lands on dbg's own line.
  [Fact]
  public void Dbg_InAPipeOverSeveralLines_ReportsItsOwnLine()
  {
    const string source = """
      [1, 2]
        >> dbg
        >> std.lists.sum
        >> dbg
        >> print
      """;

    var (output, debug) = Run(source);

    Assert.Equal("3\n", output);
    Assert.Equal("2:9: [1, 2]\n4:9: 3\n", debug);
  }

  [Fact]
  public void Dbg_InAFor_PrintsEachRound()
  {
    var (output, debug) = Run("[1, 2] >> for n { n * 10 >> dbg } >> print");

    Assert.Equal("[10, 20]\n", output);
    Assert.Equal("1:32: 10\n1:32: 20\n", debug);
  }

  [Fact]
  public void Dbg_InAFunction_ReportsTheLineInTheBody()
  {
    const string source = """
      fn twice(x: int): int {
        x * 2 >> dbg
      }
      21 >> twice >> print
      """;

    var (output, debug) = Run(source);

    Assert.Equal("42\n", output);
    Assert.Equal("2:15: 42\n", debug);
  }

  [Fact]
  public void Dbg_IsAValue()
  {
    var (output, debug) = Run("dbg -> show\n7 >> show >> print\ndbg >> print");

    Assert.Equal("7\n<native fn dbg>\n", output);
    Assert.Equal("2:10: 7\n", debug);
  }

  // Without a separate debug writer, dbg lines go to the output, in order.
  [Fact]
  public void WithoutADebugWriter_DbgWritesToTheOutput()
  {
    var output = new StringWriter { NewLine = "\n" };

    var diagnostics = Pipeline.Run("1 >> dbg >> print\n2 >> print", output);

    Assert.Empty(diagnostics);
    Assert.Equal("1:9: 1\n1\n2\n", output.ToString());
  }

  // A built file keeps its spans, so dbg reports the same positions.
  [Fact]
  public void Dbg_FromABuiltFile()
  {
    const string source = "[1, 2]\n  >> dbg\n  >> std.lists.sum\n  >> print";
    var built = Pipeline.Build(source, "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };
    var debug = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes!, output, debug);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal("3\n", output.ToString());
    Assert.Equal("2:9: [1, 2]\n", debug.ToString());
  }

  // What dbg printed before a runtime error stays, like printed output.
  [Fact]
  public void Dbg_BeforeARuntimeError_IsKept()
  {
    var (output, debug, diagnostics) = RunWithDiagnostics("fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> dbg >> std.lists.sum >> print");

    Assert.Equal("", output);
    Assert.Equal("1:53: [1, \"a\"]\n", debug);
    Assert.Equal("expected int, found string", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("dbg()", "'dbg' takes 1 argument, got 0")]
  [InlineData("1 >> dbg(2)", "'dbg' takes 1 argument, got 2")]
  public void Dbg_WithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    var (_, debug, diagnostics) = RunWithDiagnostics(source);

    Assert.Equal("", debug);
    Assert.Equal(message, Assert.Single(diagnostics).Message);
  }
}

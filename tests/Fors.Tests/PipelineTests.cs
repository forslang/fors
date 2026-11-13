namespace Fors.Tests;

// Pipeline.Compile is what --bytecode prints: the disassembly of a program
// that compiles, or the diagnostics of the first stage that failed.
public class PipelineTests
{
  // The built-ins take the first global slots in the order of their list;
  // looking print up by name keeps these tests independent of that order.
  private static readonly int PrintSlot =
    Fors.Runtime.Builtins.Functions.ToList().FindIndex(f => f.Name == "print");

  [Fact]
  public void Compile_ReturnsTheDisassembly()
  {
    var result = Pipeline.Compile("1 + 2 >> print");

    Assert.Empty(result.Diagnostics);
    Assert.Equal(
      [
        $"GetGlobal       slot {PrintSlot}",
        "Constant        0    (1)",
        "Constant        1    (2)",
        "Add",
        "Call            args 1",
        "Pop"
      ],
      result.Disassembly.Split('\n').SkipLast(1).Select(line => line[14..].TrimEnd()));
  }

  [Fact]
  public void Compile_OfAnEmptyProgram_IsEmpty()
  {
    var result = Pipeline.Compile("");

    Assert.Equal("", result.Disassembly);
    Assert.Empty(result.Diagnostics);
  }

  [Fact]
  public void Compile_ShowsGlobalSlots()
  {
    // The built-ins take the first slots, so x gets the first slot after
    // them.
    var x = Fors.Runtime.Builtins.Functions.Count;
    var lines = Pipeline.Compile("5 -> x\nx >> print").Disassembly.Split('\n');

    Assert.EndsWith($"SetGlobal       slot {x}", lines[1].TrimEnd());
    Assert.EndsWith($"GetGlobal       slot {PrintSlot}", lines[2].TrimEnd());
    Assert.EndsWith($"GetGlobal       slot {x}", lines[3].TrimEnd());
  }

  [Fact]
  public void Compile_WithAParseError_GivesNoDisassembly()
  {
    var result = Pipeline.Compile("1 +");

    Assert.Equal("", result.Disassembly);
    Assert.Contains("expected an expression", Assert.Single(result.Diagnostics).Message);
  }

  [Fact]
  public void Compile_WithACompileError_GivesNoDisassembly()
  {
    var result = Pipeline.Compile("1 >> print\nx");

    Assert.Equal("", result.Disassembly);
    Assert.Equal("'x' is not defined", Assert.Single(result.Diagnostics).Message);
  }

  // Compiling does not run the program: a runtime error is not found here.
  [Fact]
  public void Compile_DoesNotRunTheProgram()
  {
    var result = Pipeline.Compile("1 / 0 >> print");

    Assert.Empty(result.Diagnostics);
    Assert.Contains("Divide", result.Disassembly);
  }

  // Function bodies are compiled after the top-level statements, so the
  // error in the body is reported second but comes first in the result.
  [Fact]
  public void CompileErrors_ComeInFileOrder()
  {
    var result = Pipeline.Compile("fn f(): int { y }\nx");

    Assert.Equal([1, 2], result.Diagnostics.Select(d => d.Span.Start.Line));
  }

  [Fact]
  public void Run_AndCompile_AgreeOnErrors()
  {
    var output = new StringWriter();

    Assert.Equal(Pipeline.Compile("y").Diagnostics, Pipeline.Run("y", output));
  }

  // Pipeline.Build writes a program as an .istapp file's bytes, and
  // Pipeline.RunBytecode runs those bytes; together they must behave
  // exactly like Pipeline.Run on the source.

  private static byte[] Build(string source, string sourceName = "prog.fors")
  {
    var result = Pipeline.Build(source, sourceName);
    Assert.Empty(result.Diagnostics);
    return result.Bytes;
  }

  [Fact]
  public void Build_GivesBytes()
  {
    Assert.NotEmpty(Build("1 + 2 >> print"));
  }

  [Fact]
  public void Build_WithAParseError_GivesNoBytes()
  {
    var result = Pipeline.Build("1 +", "prog.fors");

    Assert.Empty(result.Bytes);
    Assert.Equal(Pipeline.Parse("1 +").Diagnostics, result.Diagnostics);
  }

  [Fact]
  public void Build_WithACompileError_GivesNoBytes()
  {
    var result = Pipeline.Build("fn f(): int { y }\nx", "prog.fors");

    Assert.Empty(result.Bytes);
    Assert.Equal(Pipeline.Compile("fn f(): int { y }\nx").Diagnostics, result.Diagnostics);
  }

  [Fact]
  public void Build_DoesNotRunTheProgram()
  {
    var result = Pipeline.Build("1 / 0 >> print", "prog.fors");

    Assert.Empty(result.Diagnostics);
    Assert.NotEmpty(result.Bytes);
  }

  public static TheoryData<string> Programs() => new(
    "",
    "1 + 2 * 3 >> print",
    "\"a\" ++ \"b\" >> print\n\"héj 👋\" >> std.strings.chars >> print",
    "[1, 2] ++ [3] >> print\n(1..=3) >> print",
    "0 -> mut i\nwhile i < 3 { i >> write\n i + 1 => i }\n\"\" >> print",
    "1..=20 >> for n { if n > 10 { break n }\n if n % 3 == 0 { continue }\n n } >> print",
    "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n15 >> fib >> print",
    "10 -> limit\nfn small(n: int): bool { n < limit }\n5 >> small >> print\nprint >> print\nsmall >> print",
    "\"-17\" >> int >> string >> length >> print\n(5..8) >> get(2) >> print");

  [Theory]
  [MemberData(nameof(Programs))]
  public void RunBytecode_PrintsWhatRunPrints(string program)
  {
    var fromSource = new StringWriter { NewLine = "\n" };
    var fromBytecode = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.Run(program, fromSource));
    var result = Pipeline.RunBytecode(Build(program), fromBytecode);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal(fromSource.ToString(), fromBytecode.ToString());
  }

  [Theory]
  [InlineData("prog.fors")]
  [InlineData("examples/fizzbuzz.fors")]
  public void RunBytecode_GivesTheSourceName(string sourceName)
  {
    var result = Pipeline.RunBytecode(Build("1 -> x", sourceName), new StringWriter());

    Assert.Equal(sourceName, result.SourceName);
  }

  // A runtime error points into the source the file was built from, at
  // the same place as when the source is run directly.
  [Theory]
  [InlineData("\"before\" >> print\n1 / 0 >> print")]
  [InlineData("fn f(n: int): int { 10 / n }\n0 >> f")]
  [InlineData("\"later\" >> todo")]
  [InlineData("fn down(n: int): int { 1 + down(n + 1) }\n0 >> down")]
  public void RunBytecode_GivesTheRuntimeErrorRunGives(string program)
  {
    var fromSource = new StringWriter { NewLine = "\n" };
    var fromBytecode = new StringWriter { NewLine = "\n" };

    var expected = Pipeline.Run(program, fromSource);
    var result = Pipeline.RunBytecode(Build(program), fromBytecode);

    Assert.Single(expected);
    Assert.Null(result.FileError);
    Assert.Equal(expected, result.Diagnostics);
    Assert.Equal(fromSource.ToString(), fromBytecode.ToString());
  }

  [Fact]
  public void RunBytecode_OfABadFile_GivesAFileErrorAndRunsNothing()
  {
    var output = new StringWriter();

    var result = Pipeline.RunBytecode("1 >> print"u8.ToArray(), output);

    Assert.Equal("not a Fors bytecode file", result.FileError);
    Assert.Null(result.SourceName);
    Assert.Empty(result.Diagnostics);
    Assert.Equal("", output.ToString());
  }

  [Fact]
  public void RunBytecode_CanRunTheSameBytesTwice()
  {
    var bytes = Build("[1, 2] ++ [3] -> xs\nxs >> print");
    var first = new StringWriter { NewLine = "\n" };
    var second = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(bytes, first);
    Pipeline.RunBytecode(bytes, second);

    Assert.Equal("[1, 2, 3]\n", first.ToString());
    Assert.Equal(first.ToString(), second.ToString());
  }

  // What the language server may know about the language, through the public
  // API.
  [Theory]
  [InlineData("print", null, 1)]
  [InlineData("get_or", null, 3)]
  [InlineData("split", "std.strings", 2)]
  [InlineData("keys", "std.maps", 1)]
  [InlineData("abs", "std.math", 1)]
  public void Builtins_ListsEachNative(string name, string? module, int arity)
  {
    Assert.Contains(Pipeline.Builtins, b => b.Name == name && b.Module == module && b.Arity == arity);
  }

  [Fact]
  public void Builtins_HasEveryNative()
  {
    foreach (var native in Fors.Runtime.Builtins.Functions)
    {
      Assert.Contains(Pipeline.Builtins, b => b.Name == native.Name && b.Module == native.Module);
    }
  }

  // The functions the standard library writes in Fors are built-ins too.
  [Theory]
  [InlineData("map", 2)]
  [InlineData("filter", 2)]
  [InlineData("all", 2)]
  [InlineData("any", 2)]
  public void Builtins_HasTheStandardLibrarysOwnFunctions(string name, int arity)
  {
    var builtin = Assert.Single(Pipeline.Builtins, b => b.Name == name && b.Module == "std.lists");

    Assert.Equal(arity, builtin.Arity);
    Assert.Single(builtin.Declarations);
  }

  [Theory]
  [InlineData("fn")]
  [InlineData("while")]
  [InlineData("then")]
  [InlineData("use")]
  [InlineData("none")]
  public void Keywords_ListsTheKeywords(string keyword)
  {
    Assert.Contains(keyword, Pipeline.Keywords);
  }
}

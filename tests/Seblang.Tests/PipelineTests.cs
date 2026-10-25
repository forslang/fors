namespace Seblang.Tests;

// Pipeline.Compile is what --bytecode prints: the disassembly of a program
// that compiles, or the diagnostics of the first stage that failed.
public class PipelineTests
{
  // The built-ins take the first global slots in the order of their list;
  // looking print up by name keeps these tests independent of that order.
  private static readonly int PrintSlot =
    Seblang.Runtime.Builtins.Functions.ToList().FindIndex(f => f.Name == "print");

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
    var x = Seblang.Runtime.Builtins.Functions.Count;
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
}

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

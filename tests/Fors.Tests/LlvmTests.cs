using System.Diagnostics;
using Fors.Cli;

namespace Fors.Tests;

// The LLVM experiment: `fors build --experimental-llvm` writes a program as LLVM IR and
// links it with the Rust runtime (runtime/). The IR is checked here as text;
// the programs are also built and run, and must print what the VM prints,
// when clang, cargo and the runtime's functions are all there (the tests
// return early otherwise).
public sealed class LlvmTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-llvm-{Guid.NewGuid():N}");

  public LlvmTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Writing the IR

  [Fact]
  public void AFunction_IsAnLlvmFunction()
  {
    var result = Pipeline.EmitLlvm("fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n"
                                   + "30 >> fib >> print", "fib.fors");

    Assert.Empty(result.Diagnostics);
    Assert.Contains("define internal i64 @fors.fib(i64 %p.n)", result.Text);
    Assert.Contains("define i32 @main()", result.Text);
    Assert.Contains("call void @fors_set_file(", result.Text);
    Assert.Contains("@llvm.ssub.with.overflow.i64", result.Text);
    Assert.Contains("call void @fors_print_int(", result.Text);
    Assert.Contains("c\"fib.fors\"", result.Text);
  }

  [Theory]
  [InlineData("\"hi\" >> print", "--experimental-llvm doesn't support text yet", "\"hi\"")]
  [InlineData("[1, 2] -> xs", "--experimental-llvm doesn't support lists yet", "[1, 2]")]
  [InlineData("fn f(s: string): int { 1 }\n1 >> print", "--experimental-llvm doesn't support types other than int, bool and none yet",
    "string")]
  [InlineData("struct P { x: int }\n1 >> print", "--experimental-llvm doesn't support structs yet", "struct P { x: int }")]
  [InlineData("fn id[T](x: T): T { x }\n1 >> print", "--experimental-llvm doesn't support generic functions yet", "id")]
  [InlineData("[1] >> for x { x } -> ys", "--experimental-llvm doesn't support a for whose list is used yet",
    "[1] >> for x { x }")]
  [InlineData("fn(x: int): int { x } -> f", "--experimental-llvm doesn't support lambdas yet", "fn(x: int): int { x }")]
  public void WhatIsntSupported_IsAnErrorWhereItIs(string source, string message, string covered)
  {
    var error = Pipeline.EmitLlvm(source, "x.fors").Diagnostics.First();

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, Text(source, error.Span));
  }

  [Fact]
  public void AProgramsOwnErrors_ComeFirst()
  {
    Assert.Equal("'y' is not defined", Assert.Single(Pipeline.EmitLlvm("y >> print", "x.fors").Diagnostics).Message);
  }

  // Building and running

  public static TheoryData<string> Programs => new()
  {
    "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n20 >> fib >> print",
    "0 -> mut i\n0 -> mut sum\nwhile i < 1000 {\n  sum + i % 7 => sum\n  i + 1 => i\n}\nsum >> print",
    "0 -> mut sum\n0..1000 >> for i { sum + i % 7 => sum }\nsum >> print",
    "fn step(sum: int, i: int): int { sum + i % 7 }\n0 -> mut sum\n0..100 >> for i { step(sum, i) => sum }\n"
    + "sum >> print",
    """
    fn is_even(n: int): bool { n % 2 == 0 }
    fn countdown(n: int) {
      n -> mut k
      while k > 0 {
        if k == 2 {
          k - 1 => k
          continue
        }
        k >> print
        k - 1 => k
      }
    }
    7 >> is_even >> print
    (is_even(4) && !is_even(3)) >> print
    (false || 1 < 2) >> print
    countdown(4)
    0 -> mut total
    1..=5 >> for i {
      if i == 4 { break }
      total + i => total
    }
    total >> print
    -(5 - 8) >> print
    (-7 / 2) >> print
    (-7 % 2) >> print
    (true < false) >> print
    """,
    "1 >> print\n9223372036854775807 + 1 >> print",
    "fn f(n: int): int { 10 / n }\n2 >> f >> print\n0 >> f >> print",
    "(-9223372036854775807 - 1) % -1 >> print",
  };

  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_PrintsWhatTheVmPrints(string source)
  {
    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere())
    {
      return;
    }

    var ir = Path.Combine(_folder, "program.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "program"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    var vmOutput = new StringWriter { NewLine = "\n" };
    var vmErrors = Pipeline.Run(source, vmOutput, path: path);
    var (exitCode, output, errors) = Execute(executable);

    Assert.Equal(vmOutput.ToString(), output);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(string.Concat(vmError), errors);
    Assert.Equal(vmErrors.Count == 0 ? 0 : 1, exitCode);
  }

  // Where `fors build --experimental-llvm` writes: as a .istapp would go,
  // without the extension (.exe on Windows), with the .ll beside it.

  private string InFolder(params string[] parts) => Path.Combine([_folder, .. parts]);

  private static int Invoke(params string[] args)
  {
    var result = new Fors.Cli.Commands.ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  private void WriteProject()
  {
    File.WriteAllText(InFolder("fors.project"), "Project(name: \"demo\")");
    File.WriteAllText(InFolder("main.fors"), "6 * 7 >> print");
  }

  [Fact]
  public void InAProject_TheMainFile_IsBuiltAsTheProjectsName()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("main.fors")));
    var executable = NativeBuild.ExecutableName(InFolder("build", "demo"));
    Assert.True(File.Exists(InFolder("build", "demo.ll")));
    Assert.Equal((0, "42\n", ""), Execute(executable));
    Assert.False(File.Exists(InFolder("main.ll")));
    Assert.False(File.Exists(NativeBuild.ExecutableName(InFolder("main"))));
  }

  [Fact]
  public void InAProject_AnotherFile_IsBuiltAtItsPathInsideTheBuildFolder()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();
    Directory.CreateDirectory(InFolder("tools"));
    File.WriteAllText(InFolder("tools", "gen.fors"), "1 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("tools", "gen.fors")));
    Assert.True(File.Exists(InFolder("build", "tools", "gen.ll")));
    Assert.Equal((0, "1\n", ""), Execute(NativeBuild.ExecutableName(InFolder("build", "tools", "gen"))));
  }

  [Fact]
  public void InAProject_AFileNamedLikeTheProject_IsRefused()
  {
    WriteProject();
    File.WriteAllText(InFolder("demo.fors"), "1 >> print");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--experimental-llvm", InFolder("demo.fors")));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void OutsideAProject_TheExecutable_IsNextToTheSource()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("alone.fors"), "2 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("alone.fors")));
    Assert.True(File.Exists(InFolder("alone.ll")));
    Assert.Equal((0, "2\n", ""), Execute(NativeBuild.ExecutableName(InFolder("alone"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void WithAnOutput_TheExecutable_IsWhereItSays()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success,
      Invoke("build", "--experimental-llvm", InFolder("main.fors"), "-o", InFolder("answer")));
    Assert.True(File.Exists(InFolder("answer.ll")));
    Assert.Equal((0, "42\n", ""), Execute(NativeBuild.ExecutableName(InFolder("answer"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  // clang, cargo and a runtime that defines what the compiled code calls.
  private static bool ToolsAreThere()
  {
    if (!NativeBuild.IsSupported || NativeBuild.FindRuntime() is not { } runtime)
    {
      return false;
    }

    try
    {
      if (Execute("clang", "--version").ExitCode != 0
          || Execute("cargo", "build", "--release", "--quiet", "--manifest-path",
            Path.Combine(runtime, "Cargo.toml")).ExitCode != 0)
      {
        return false;
      }
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return false;
    }

    var library = File.ReadAllText(NativeBuild.RuntimeLibrary(runtime));
    return new[] { "fors_set_file", "fors_print_int", "fors_print_bool", "fors_fail" }.All(library.Contains);
  }

  private static (int ExitCode, string Output, string Errors) Execute(string program, params string[] arguments)
  {
    var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.Result, errors);
  }
}

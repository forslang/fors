using System.Diagnostics;
using Fors.Cli;

namespace Fors.Tests;

// `fors build --target wasm`: every program LlvmTests compares natively is
// built as WebAssembly too, run through Node with the leak check on, and
// must print what the VM prints. Programs that need the operating system
// (files, the environment, the clock, waiting, tasks, sockets) are left
// out: WebAssembly has none of that, on purpose. Without clang, Node,
// cargo or Rust's wasm32 target, the tests return early.
public sealed class WasmTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-wasm-{Guid.NewGuid():N}");

  public WasmTests() => Directory.CreateDirectory(_folder);

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static readonly Lazy<bool> Ready = new(() =>
    NativeBuild.OnPath("clang") && NativeBuild.OnPath("node") && NativeBuild.OnPath("cargo")
    && NativeBuild.FindRuntime() is { } crate
    && NativeBuild.TryRun("cargo",
      ["build", "--release", "--quiet", "--target", "wasm32-unknown-unknown", "--manifest-path",
        Path.Combine(crate, "Cargo.toml")], out _));

  // What a program needs that WebAssembly doesn't have.
  private static readonly string[] OutsideWasm =
  [
    "std.io", "files.", "std.env", "arguments", "read_line", "read_all", "sleep", "now()", "clock", "since(",
    "project.path", "utc_offset", "today(", "to_local", "from_local", "format_local", "http", "std.net", "net.",
    "tasks", "std.system.environment",
  ];

  // What only differs by the JavaScript engine's call stack (about a
  // megabyte, which a browser can't make bigger): values thousands of
  // levels deep, which the runtime walks by recursion.
  private static readonly string[] EngineLimited = ["0..50000 >> for i { Cons(i, xs) => xs }"];

  public static TheoryData<string> Programs
  {
    get
    {
      var data = new TheoryData<string>();
      foreach (var row in LlvmTests.Programs)
      {
        var source = row;
        if (!OutsideWasm.Any(source.Contains) && !EngineLimited.Any(source.Contains))
        {
          data.Add(source);
        }
      }

      return data;
    }
  }

  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_PrintsWhatTheVmPrints_InWebAssembly(string source)
  {
    if (!Ready.Value)
    {
      return;
    }

    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    var wasm = WasmBuild.TryBuild(path, source, Path.Combine(_folder, "program"), true, ErrorFormat.Short,
      NativeConfiguration.Release);
    Assert.NotNull(wasm);

    var vmOutput = new StringWriter { NewLine = "\n" };
    var vmDebug = new StringWriter { NewLine = "\n" };
    int? vmExit = null;
    var vmErrors = Pipeline.Run(source, vmOutput, vmDebug, path: path, exited: code => vmExit = code);
    var (exitCode, output, errors) = Node(Path.ChangeExtension(wasm, ".mjs"));

    Assert.Equal(vmOutput.ToString(), output);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(vmDebug + string.Concat(vmError), errors);
    Assert.Equal(vmExit ?? (vmErrors.Count == 0 ? 0 : 1), exitCode);
  }

  [Fact]
  public void WhatNeedsAnOperatingSystem_IsRefused()
  {
    if (!Ready.Value)
    {
      return;
    }

    var path = Path.Combine(_folder, "tasks.fors");
    const string source = "use std.tasks\ntasks.both(fn() { 1 }, fn() { 2 }) >> print\n";
    File.WriteAllText(path, source);

    var emitted = Pipeline.EmitLlvm(source, path, wasm: true);

    var error = Assert.Single(emitted.Diagnostics);
    Assert.Equal("WebAssembly has no tasks and channels (std.tasks): they need an operating system", error.Message);
    Assert.Equal(1, error.Span.Start.Line);
  }

  private static (int ExitCode, string Output, string Errors) Node(string loader)
  {
    var start = new ProcessStartInfo("node")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = System.Text.Encoding.UTF8,
      StandardErrorEncoding = System.Text.Encoding.UTF8,
      Environment = { ["FORS_CHECK_LEAKS"] = "1" },
    };
    start.ArgumentList.Add(loader);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.Result.ReplaceLineEndings("\n"), errors.ReplaceLineEndings("\n"));
  }
}

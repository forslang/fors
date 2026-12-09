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
    "tasks", "std.system.environment", "sqlite", "std.crypto",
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

    LlvmTests.AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(vmDebug + string.Concat(vmError), errors);
    Assert.Equal(LlvmTests.ExitStatus(vmExit ?? (vmErrors.Count == 0 ? 0 : 1)), exitCode);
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

  [Fact]
  public void AModuleThatOnlyCouldUseSockets_IsFine()
  {
    if (!Ready.Value)
    {
      return;
    }

    // a library's server helpers next to what runs in the browser: only
    // what the program reaches is refused
    File.WriteAllText(Path.Combine(_folder, "server.fors"),
      "use std.http\npub fn hello(): http.Response { \"hi\" >> http.text }\npub fn shown(): string { \"shown\" }\n");
    var path = Path.Combine(_folder, "page.fors");
    const string source = "use server\nserver.shown() >> print\n";
    File.WriteAllText(path, source);

    Assert.Empty(Pipeline.EmitLlvm(source, path, wasm: true).Diagnostics);

    const string serving = "use server\nuse std.http\nhttp.serve(http.Server(port: 0), fn(_) { server.hello() }) -> _\n";
    // serving reaches sockets (and tasks, inside std.http)
    var error = Assert.Single(Pipeline.EmitLlvm(serving, path, wasm: true).Diagnostics,
      d => d.Message == "WebAssembly has no sockets (std.net and std.http): they need an operating system");
    Assert.Equal(2, error.Span.Start.Line);
  }

  [Fact]
  public void SQLite_IsRefused()
  {
    var error = Assert.Single(Pipeline.EmitLlvm("use std.sqlite\nsqlite.memory() >> print\n", "x.fors", wasm: true).Diagnostics);
    Assert.Equal("WebAssembly has no SQLite (std.sqlite): it needs an operating system", error.Message);
    Assert.Equal(1, error.Span.Start.Line);
  }

  // A program talking to the page: calling a page function, then serving
  // events, its state carried from one to the next.
  private const string PageProgram = """
    use std.js

    struct Counter { count: int = 0, log: [string] = [] }

    js.call("show", "started") >> print
    js.serve(Counter(), fn(state, event) {
      event >> match {
        "+" { state with(count: state.count + 1, log: state.log >> push("+")) }
        "-" { state with(count: state.count - 1, log: state.log >> push("-")) }
        _ { state }
      } -> next
      (next, "count {next.count} after {next.log >> length}")
    })
    "main done" >> print
    """;

  [Fact]
  public void AProgram_TalksToThePage_BothWays()
  {
    if (!Ready.Value)
    {
      return;
    }

    var wasm = Build(PageProgram);
    var driver = Path.Combine(_folder, "drive.mjs");
    File.WriteAllText(driver, """
      import { start } from "./program.mjs";
      const program = await start({ functions: { show: (text) => `shown: ${text}` } });
      console.log(`exit ${program.exitCode}`);
      for (const event of ["+", "+", "-", "x", "+"]) console.log(`${event} ${program.send(event)}`);
      """);

    var (exitCode, output, errors) = Node(driver);

    Assert.Equal("", errors);
    Assert.Equal(0, exitCode);
    Assert.Equal("""
      shown: started
      main done
      exit 0
      + count 1 after 1
      + count 2 after 2
      - count 1 after 3
      x count 1 after 3
      + count 2 after 4

      """.ReplaceLineEndings("\n"), output);
    Assert.NotNull(wasm);
  }

  [Fact]
  public void ServingManyEvents_DoesntGrowMemory()
  {
    if (!Ready.Value)
    {
      return;
    }

    Build("""
      use std.js
      js.serve([0], fn(state, event) {
        (state >> push(event >> length) >> std.lists.drop(1), "{state} {event}")
      })
      """);
    // memory only ever grows, a page (64 KB) at a time: a few bytes left
    // behind per event would show after 20,000 of them
    var driver = Path.Combine(_folder, "drive.mjs");
    File.WriteAllText(driver, """
      import { start } from "./program.mjs";
      const program = await start();
      for (let i = 0; i < 1000; i++) program.send("warming up");
      const before = program.memoryBytes();
      for (let i = 0; i < 20000; i++) program.send("event number " + i);
      console.log(program.send("done"));
      console.log(program.memoryBytes() === before ? "same memory" : `grew from ${before} to ${program.memoryBytes()}`);
      """);

    var (exitCode, output, errors) = Node(driver);

    Assert.Equal("", errors);
    Assert.Equal(0, exitCode);
    Assert.Equal("[18] done\nsame memory\n", output);
  }

  [Fact]
  public void StdJs_IsOnlyForWebAssembly()
  {
    var output = new StringWriter();

    var errors = Pipeline.Run("use std.js\njs.call(\"a\", \"b\") >> print\n", output);

    Assert.StartsWith("std.js only works in a WebAssembly build", Assert.Single(errors).Message);
    var path = Path.Combine(_folder, "native.fors");
    const string source = "use std.js\njs.call(\"a\", \"b\") >> print\n";
    File.WriteAllText(path, source);
    Assert.Contains(Pipeline.EmitLlvm(source, path).Diagnostics, d => d.Message == "std.js only works in a WebAssembly build");
  }

  [Fact]
  public void BuildingIntoAFolderThatIsntThere_FailsWithoutCrashing()
  {
    if (!Ready.Value)
    {
      return;
    }

    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, "1 >> print\n");

    var wasm = WasmBuild.TryBuild(path, "1 >> print\n", Path.Combine(_folder, "missing", "app"), false,
      ErrorFormat.Short, NativeConfiguration.Release);

    Assert.Null(wasm);
    Assert.False(Directory.Exists(Path.Combine(_folder, "missing")));
  }

  private string? Build(string source)
  {
    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    return WasmBuild.TryBuild(path, source, Path.Combine(_folder, "program"), true, ErrorFormat.Short,
      NativeConfiguration.Release);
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

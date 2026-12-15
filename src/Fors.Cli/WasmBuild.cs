using System.Diagnostics;

namespace Fors.Cli;

// `fors build --target wasm`: a program as a WebAssembly module, for a
// browser or Node, through the same LLVM IR as a native build, compiled for
// wasm32 by clang and linked by lld (its wasm-ld) with the runtime built for
// wasm32-unknown-unknown. Next to the .wasm goes a loader, <name>.mjs, which
// gives the module what it needs from where it runs (writing output,
// ending, the clock) and runs it: `node <name>.mjs`, or `import { start }`
// from a page. What needs an operating system (tasks, sockets) is refused
// when compiling; files, the environment and the console's input just
// aren't there.
public static class WasmBuild
{
  // The module's stack, first in memory so an overflow traps rather than
  // writing over data; the runtime's limit for the compiled code's own
  // check is the same size (runtime/src/stack.rs).
  private const int StackSize = 32 * 1024 * 1024;

  private const string Target = "wasm32-unknown-unknown";

  // The runtime's library for wasm32, in the crate's target folder.
  private static string RuntimeLibrary(string crate) =>
    Path.Combine(crate, "target", Target, "release", "libfors_runtime.a");

  // The one shipped next to fors.
  public static string PrebuiltRuntime => Path.Combine(Pipeline.InstallationFolder, "runtime", "wasm32", "libfors_runtime.a");

  // Builds to output (path.wasm next to the source when null), with its
  // loader beside it, creating the folder when asked, and says so.
  public static int Build(string path, string source, string? output, bool createFolder, ErrorFormat format,
    NativeConfiguration configuration, Stopwatch timer)
  {
    if (TryBuild(path, source, output, createFolder, format, configuration) is not { } wasm)
    {
      return ExitCode.Failure;
    }

    timer.Stop();
    ConsoleWriter.WriteBuildSuccess(path, wasm, timer.Elapsed);
    return ExitCode.Success;
  }

  // The .wasm built (its loader beside it), or null after saying why not.
  // Its IR goes beside it too, or to ir when given (a project's program,
  // whose folder is served, keeps its IR outside it). Like a native build,
  // it builds only what changed: a stamp next to the IR holds a hash of the
  // IR, the runtime library and how it is linked.
  public static string? TryBuild(string path, string source, string? output, bool createFolder, ErrorFormat format,
    NativeConfiguration configuration, string? ir = null)
  {
    if (!NativeBuild.OnPath("clang"))
    {
      ConsoleWriter.Fail("can't build for WebAssembly: clang isn't installed");
      return null;
    }

    var emitted = Pipeline.EmitLlvm(source, path, wasm: true);
    if (emitted.Warnings.Any() || emitted.Diagnostics.Any())
    {
      DiagnosticsReporter.Report([.. DiagnosticsReporter.InOrder([.. emitted.Warnings, .. emitted.Diagnostics])], path,
        source, format);
    }

    if (emitted.Diagnostics.Any())
    {
      return null;
    }

    var wasm = WasmName(output ?? Path.ChangeExtension(path, null));
    if (Directory.Exists(wasm))
    {
      ConsoleWriter.Fail($"'{wasm}' is a directory, not a file");
      return null;
    }

    ir ??= Path.ChangeExtension(wasm, ".ll");
    var objectFile = Path.ChangeExtension(wasm, ".o");
    var loader = Path.ChangeExtension(wasm, ".mjs");
    var stamp = Path.ChangeExtension(ir, ".stamp");
    if (!TryRuntimeLibrary(out var library, out var error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    var hash = Stamp(emitted.Text, library, configuration, Loader(Path.GetFileName(wasm)));
    if (!NativeBuild.Rebuild && File.Exists(wasm) && File.Exists(loader) && ReadStamp(stamp) == hash)
    {
      return wasm;
    }

    try
    {
      if (createFolder)
      {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(wasm))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ir))!);
      }

      File.Delete(stamp);
      File.WriteAllText(ir, emitted.Text);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't write to '{ir}': {ex.Message}");
      return null;
    }

    var optimize = configuration == NativeConfiguration.Release ? "-O2" : "-O0";
    if (!NativeBuild.TryRun("clang",
          // tail calls (part of WebAssembly 3.0, in current browsers and
          // Node) for Fors's own, which loop in constant stack
          [$"--target={Target}", optimize, "-mtail-call", "-Wno-override-module", "-c", ir, "-o", objectFile],
          out error)
        || !TryLink(objectFile, library, wasm, configuration, out error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    File.Delete(objectFile);
    File.WriteAllText(loader, Loader(Path.GetFileName(wasm)));
    try
    {
      File.WriteAllText(stamp, hash);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // without a stamp it is only built again next time
    }

    return wasm;
  }

  // Changes when the link options do, so a build made with the old ones is
  // linked again.
  private const string LinkOptions = "strip-debug";

  private static string Stamp(string ir, string library, NativeConfiguration configuration, string loader)
  {
    var file = new FileInfo(library);
    var linked = string.Join('\n', Target, configuration, file.FullName, file.Length, file.LastWriteTimeUtc.Ticks,
      loader, LinkOptions, "");
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
      System.Text.Encoding.UTF8.GetBytes(linked + ir)));
  }

  private static string? ReadStamp(string stamp)
  {
    try
    {
      return File.Exists(stamp) ? File.ReadAllText(stamp) : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  // The output's name with .wasm.
  private static string WasmName(string output) =>
    output.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) ? output : output + ".wasm";

  // wasm-ld when it is on the PATH, else lld next to clang in its wasm mode.
  private static bool TryLink(string objectFile, string library, string wasm, NativeConfiguration configuration,
    out string error)
  {
    string[] arguments =
    [
      objectFile, library, "--no-entry", "--export=main", "--export=fors_set_check_leaks",
      // std.js: the buffer and texts crossing to the page, and the
      // handler a program serving the page defines
      "--export=fors_js_buffer", "--export=fors_js_text", "--export=fors_js_text_release",
      "--export-if-defined=fors_js_receive", "--stack-first",
      "-z", $"stack-size={StackSize}", "--gc-sections",
      // The only debug info is the runtime's (its DWARF, most of a debug
      // build's size: 1.6 of 1.95 MB for an eddy site), which no browser
      // tool reads; the name section stays, so a trace names functions.
      "--strip-debug",
      "-o", wasm,
    ];
    if (NativeBuild.OnPath("wasm-ld"))
    {
      return NativeBuild.TryRun("wasm-ld", arguments, out error);
    }

    var lld = LldNextToClang();
    if (lld is null)
    {
      error = "can't build for WebAssembly: there is no wasm-ld, or lld next to clang, to link with";
      return false;
    }

    return NativeBuild.TryRun(lld, ["-flavor", "wasm", .. arguments], out error);
  }

  // lld next to clang, which links WebAssembly as wasm-ld does, or null.
  private static string? LldNextToClang() =>
    NativeBuild.FindOnPath("clang") is { } clang
    && Path.Combine(Path.GetDirectoryName(clang)!, OperatingSystem.IsWindows() ? "lld.exe" : "lld") is var lld
    && File.Exists(lld)
      ? lld
      : null;

  // Whether there is something to link WebAssembly with: wasm-ld, or lld
  // next to clang.
  public static bool HasLinker() => NativeBuild.OnPath("wasm-ld") || LldNextToClang() is not null;

  // The runtime for wasm32: from its crate, built with cargo, when Fors runs
  // from its repository; else the one shipped next to fors.
  private static bool TryRuntimeLibrary(out string library, out string error)
  {
    var crate = NativeBuild.FindRuntime();
    if (crate is not null && NativeBuild.OnPath("cargo"))
    {
      library = RuntimeLibrary(crate);
      if (NativeBuild.TryRun("cargo",
            ["build", "--release", "--quiet", "--target", Target, "--manifest-path", Path.Combine(crate, "Cargo.toml")],
            out error))
      {
        return true;
      }

      error = error.Contains(Target, StringComparison.Ordinal) && error.Contains("not installed", StringComparison.Ordinal)
        ? $"can't build the runtime for WebAssembly: run 'rustup target add {Target}'"
        : error;
      return false;
    }

    library = PrebuiltRuntime;
    error = File.Exists(library) ? "" : "can't find the runtime for WebAssembly next to fors";
    return File.Exists(library);
  }

  // Runs a built module through Node with the program's arguments,
  // giving its exit code (for `fors run --target wasm`).
  public static int RunInNode(string wasm, IReadOnlyList<string> arguments)
  {
    if (!NativeBuild.OnPath("node"))
    {
      return ConsoleWriter.Fail("running WebAssembly here needs Node (or open its .mjs from a page)");
    }

    var start = new ProcessStartInfo("node") { UseShellExecute = false };
    start.ArgumentList.Add(Path.ChangeExtension(wasm, ".mjs"));
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    process.WaitForExit();
    return process.ExitCode;
  }

  // The loader for the module named `wasm`.
  private static string Loader(string wasm) => LoaderTemplate.Replace("{wasm}", wasm, StringComparison.Ordinal);

  private const string LoaderTemplate = """
    // Runs {wasm}, a Fors program built with `fors build --target wasm`, in a
    // browser or in Node. `node` this file runs it; from a page or another
    // module:
    //
    //   import { start } from "./this.mjs";
    //   const program = await start({
    //     write: (stream, text) => …,         // what it prints (1) and its errors (2)
    //     functions: { name: (text) => … },   // what std.js.call can call
    //   });
    //   program.exitCode;                     // once its own code has run
    //   program.send(text);                   // a program serving the page (std.js.serve): its answer

    const wasm = new URL("./{wasm}", import.meta.url);
    const inNode = typeof process !== "undefined" && process.versions?.node !== undefined;

    class Exit {
      constructor(code) {
        this.code = code;
      }
    }

    // The console: Node's streams, or in a browser a line at a time, since
    // each console call is a line there.
    function consoleWriter() {
      if (inNode) {
        return (stream, text) => (stream === 2 ? process.stderr : process.stdout).write(text);
      }

      const pending = ["", "", ""];
      return (stream, text) => {
        const lines = (pending[stream] + text).split("\n");
        pending[stream] = lines.pop();
        for (const line of lines) {
          (stream === 2 ? console.error : console.log)(line);
        }
      };
    }

    export async function start(options = {}) {
      const bytes = inNode
        ? await (await import("node:fs/promises")).readFile(wasm)
        : await (await fetch(wasm)).arrayBuffer();
      const write = options.write ?? consoleWriter();
      const functions = options.functions ?? {};
      const decoder = new TextDecoder();
      const encoder = new TextEncoder();
      let exports;
      const read = (at, length) => decoder.decode(new Uint8Array(exports.memory.buffer, at, length));
      // text into the program's buffer, giving its length
      const put = (text) => {
        const bytes = encoder.encode(text);
        const at = exports.fors_js_buffer(bytes.length);
        new Uint8Array(exports.memory.buffer, at, bytes.length).set(bytes);
        return bytes.length;
      };
      const { instance } = await WebAssembly.instantiate(bytes, {
        fors: {
          write: (stream, at, length) => write(stream, read(at, length)),
          exit: (code) => {
            throw new Exit(code);
          },
          now: () => Date.now() * 1e6,
          monotonic: () => performance.now() * 1e6,
          utc_offset: () => -new Date().getTimezoneOffset() * 60,
          time_zone: () => put(Intl.DateTimeFormat().resolvedOptions().timeZone ?? ""),
          js_call: (nameAt, nameLength, textAt, textLength) => {
            const name = read(nameAt, nameLength);
            if (typeof functions[name] !== "function") {
              throw new Error(`the page gave no function named '${name}' (start({ functions: { ${name}: … } }))`);
            }

            return put(String(functions[name](read(textAt, textLength)) ?? ""));
          },
        },
      });
      exports = instance.exports;
      if (options.checkLeaks) {
        exports.fors_set_check_leaks();
      }

      let ended = false;
      const stopped = (error) => {
        ended = true;
        if (error instanceof Exit) {
          return error.code;
        }

        // the engine's own call stack (about a megabyte) is far smaller
        // than a native program's, and a browser can't make it bigger
        write(2, error instanceof RangeError
          ? "fors: stack overflow: the engine's call stack is too small for calls this deep\n"
          : `fors: the program stopped: ${error.message}\n`);
        return 1;
      };

      let exitCode;
      try {
        exitCode = exports.main(0, 0);
      } catch (error) {
        exitCode = stopped(error);
      }

      return {
        exitCode,
        // the module's memory, which only ever grows
        memoryBytes: () => exports.memory.buffer.byteLength,
        // the answer of a program serving the page to `text`
        send(text) {
          if (ended || !exports.fors_js_receive) {
            throw new Error(ended ? "the program has stopped" : "the program doesn't serve the page (std.js.serve)");
          }

          try {
            const answer = exports.fors_js_receive(exports.fors_js_text(put(String(text))));
            const view = new DataView(exports.memory.buffer);
            const result = read(answer + 16, Number(view.getBigInt64(answer + 8, true)));
            exports.fors_js_text_release(answer);
            return result;
          } catch (error) {
            stopped(error);
            throw new Error("the program stopped");
          }
        },
      };
    }

    if (inNode && process.argv[1] && import.meta.url === (await import("node:url")).pathToFileURL(process.argv[1]).href) {
      process.exitCode = (await start({ checkLeaks: process.env.FORS_CHECK_LEAKS !== undefined })).exitCode;
    }

    """;
}

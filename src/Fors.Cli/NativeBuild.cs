using System.ComponentModel;
using System.Diagnostics;

namespace Fors.Cli;

// The LLVM experiment's build: the program as LLVM IR (a .ll file next to
// the executable), the Rust runtime built with cargo, and both linked by
// clang into an executable. Linux only for now.
public static class NativeBuild
{
  // What clang links besides the runtime's static library: what
  // `cargo rustc --release -- --print native-static-libs` lists on Linux.
  private static readonly string[] SystemLibraries = ["-lgcc_s", "-lutil", "-lrt", "-lpthread", "-lm", "-ldl", "-lc"];

  public static int Build(string path, string source, string? output, ErrorFormat format, Stopwatch timer)
  {
    if (!OperatingSystem.IsLinux())
    {
      return ConsoleWriter.Fail("--llvm only works on Linux so far");
    }

    var emitted = Pipeline.EmitLlvm(source, path);
    if (emitted.Diagnostics.Any() || emitted.Warnings.Any())
    {
      DiagnosticsReporter.Report(
        [.. DiagnosticsReporter.InOrder(emitted.Diagnostics.Concat(emitted.Warnings))], path, source, format);
    }

    if (emitted.Diagnostics.Any())
    {
      return ExitCode.Failure;
    }

    output ??= Path.ChangeExtension(path, null);
    if (output.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase))
    {
      return ConsoleWriter.Fail($"won't write the executable over '{output}', a source file");
    }

    var ir = output + ".ll";
    try
    {
      File.WriteAllText(ir, emitted.Text);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return ConsoleWriter.Fail($"can't write to '{ir}': {ex.Message}");
    }

    if (!TryLink(ir, output, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    timer.Stop();
    ConsoleWriter.WriteBuildSuccess(path, output, timer.Elapsed);
    return ExitCode.Success;
  }

  // Builds the runtime and links the IR with it into the executable.
  public static bool TryLink(string ir, string output, out string error)
  {
    if (FindRuntime() is not { } runtime)
    {
      error = "can't find the Rust runtime (a runtime/Cargo.toml above Fors, or the FORS_RUNTIME folder)";
      return false;
    }

    if (!TryRun("cargo", ["build", "--release", "--quiet", "--manifest-path", Path.Combine(runtime, "Cargo.toml")],
          out error))
    {
      return false;
    }

    var library = Path.Combine(runtime, "target", "release", "libfors_runtime.a");
    return TryRun("clang", ["-O2", "-Wno-override-module", ir, library, .. SystemLibraries, "-o", output], out error);
  }

  // The runtime crate's folder: FORS_RUNTIME, or a runtime/ next to a folder
  // above the CLI's own (the repository it was built in).
  public static string? FindRuntime()
  {
    if (Environment.GetEnvironmentVariable("FORS_RUNTIME") is { Length: > 0 } given)
    {
      return File.Exists(Path.Combine(given, "Cargo.toml")) ? given : null;
    }

    for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
    {
      var runtime = Path.Combine(folder.FullName, "runtime");
      if (File.Exists(Path.Combine(runtime, "Cargo.toml")))
      {
        return runtime;
      }
    }

    return null;
  }

  private static bool TryRun(string program, IReadOnlyList<string> arguments, out string error)
  {
    var start = new ProcessStartInfo(program)
    {
      RedirectStandardError = true,
      RedirectStandardOutput = true,
    };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    try
    {
      using var process = Process.Start(start)!;
      var output = process.StandardOutput.ReadToEndAsync();
      var errors = process.StandardError.ReadToEnd();
      process.WaitForExit();
      output.Wait();
      error = process.ExitCode == 0 ? "" : $"{program} failed:\n{errors.TrimEnd()}{output.Result.TrimEnd()}";
      return process.ExitCode == 0;
    }
    catch (Win32Exception)
    {
      error = $"can't run {program}: is it installed?";
      return false;
    }
  }
}

using System.ComponentModel;
using System.Diagnostics;

namespace Fors.Cli;

// The LLVM experiment's build: the program as LLVM IR (a .ll file next to
// the executable), the Rust runtime built with cargo, and both linked by
// clang into an executable. Linux and Windows (with the MSVC toolchain).
// How a native executable is built: debug links faster (-O0), release
// runs faster (-O2). Debug is where debug information will go.
public enum NativeConfiguration
{
  Debug,
  Release,
}

public static class NativeBuild
{
  // What clang links besides the runtime's static library: what
  // `cargo rustc --release -- --print native-static-libs` lists. On Windows
  // it also names msvcrt, the C runtime as a DLL, which
  // -fms-runtime-lib=dll links instead of clang's default, the static one.
  private static readonly string[] LinuxLibraries = ["-lgcc_s", "-lutil", "-lrt", "-lpthread", "-lm", "-ldl", "-lc"];

  private static readonly string[] WindowsLibraries =
    ["-fms-runtime-lib=dll", "-lkernel32", "-lntdll", "-luserenv", "-lws2_32", "-ldbghelp"];

  public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

  // The runtime's static library in the crate's folder, named as cargo
  // names it on this system.
  public static string RuntimeLibrary(string runtime) => Path.Combine(runtime, "target", "release",
    OperatingSystem.IsWindows() ? "fors_runtime.lib" : "libfors_runtime.a");

  // The executable's name: on Windows it must end in .exe to run, and clang
  // writes exactly the name it is given.
  public static string ExecutableName(string output) =>
    OperatingSystem.IsWindows() && !output.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
      ? output + ".exe"
      : output;

  // Builds to output (next to the source when null), creating its folder
  // when asked (a project's build folder), and prints that it did.
  public static int Build(string path, string source, string? output, bool createFolder, ErrorFormat format,
    NativeConfiguration configuration, Stopwatch timer)
  {
    if (TryBuild(path, source, output, createFolder, format, configuration) is not { } executable)
    {
      return ExitCode.Failure;
    }

    timer.Stop();
    ConsoleWriter.WriteBuildSuccess(path, executable, timer.Elapsed);
    return ExitCode.Success;
  }

  // Builds the executable and gives its path, or null when it can't (the
  // reasons printed). Like dotnet and cargo, it builds only what changed: a
  // stamp next to the executable holds a hash of the program's IR and the
  // runtime library, and when they are the same, clang isn't run again.
  public static string? TryBuild(string path, string source, string? output, bool createFolder, ErrorFormat format,
    NativeConfiguration configuration, bool warningsFirst = false)
  {
    if (!IsSupported)
    {
      ConsoleWriter.Fail("--experimental-llvm only works on Linux and Windows so far");
      return null;
    }

    var emitted = Pipeline.EmitLlvm(source, path);
    if (warningsFirst)
    {
      // as `run` on the VM shows them: the warnings before the program
      // runs, then its errors if it doesn't compile
      if (emitted.Warnings.Any())
      {
        DiagnosticsReporter.Report([.. DiagnosticsReporter.InOrder(emitted.Warnings)], path, source, format);
        if (format == ErrorFormat.Frame)
        {
          Console.Error.Write('\n');
        }
      }

      if (emitted.Diagnostics.Any())
      {
        DiagnosticsReporter.Report([.. DiagnosticsReporter.InOrder(emitted.Diagnostics)], path, source, format);
      }
    }
    else if (emitted.Diagnostics.Any() || emitted.Warnings.Any())
    {
      DiagnosticsReporter.Report(
        [.. DiagnosticsReporter.InOrder(emitted.Diagnostics.Concat(emitted.Warnings))], path, source, format);
    }

    if (emitted.Diagnostics.Any())
    {
      return null;
    }

    return TryLinkProgram(emitted.Text, output ?? Path.ChangeExtension(path, null), createFolder, configuration);
  }

  // Links a program's IR into the executable at output (with .exe added on
  // Windows), unless the one there is up to date, and gives its path; null
  // when it can't (the reason printed).
  public static string? TryLinkProgram(string programIr, string output, bool createFolder,
    NativeConfiguration configuration)
  {
    output = ExecutableName(output);
    if (output.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase))
    {
      ConsoleWriter.Fail($"won't write the executable over '{output}', a source file");
      return null;
    }

    if (Directory.Exists(output))
    {
      ConsoleWriter.Fail($"'{output}' is a directory, not a file");
      return null;
    }

    if (!TryBuildRuntime(out var runtime, out var error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    // next to the executable, without its .exe: program.ll and
    // program.stamp for program.exe
    var stem = output.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? output[..^4] : output;
    var ir = stem + ".ll";
    var stamp = stem + ".stamp";
    var hash = Stamp(programIr, RuntimeLibrary(runtime), configuration);
    if (File.Exists(output) && ReadStamp(stamp) == hash)
    {
      return output;
    }

    try
    {
      if (createFolder)
      {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ir))!);
      }

      File.Delete(stamp);
      File.WriteAllText(ir, programIr);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't write to '{ir}': {ex.Message}");
      return null;
    }

    if (!TryRun("clang", LinkArguments(ir, runtime, output, configuration), out error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    try
    {
      File.WriteAllText(stamp, hash);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // without a stamp it is only built again next time
    }

    return output;
  }

  // Where a file outside a project is built to by `run` and `test`: a
  // folder of its own in Fors's cache, named by a hash of its path, rather
  // than next to the source.
  public static string CacheFolder(string path, NativeConfiguration configuration)
  {
    var full = Path.GetFullPath(path);
    var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
      System.Text.Encoding.UTF8.GetBytes(OperatingSystem.IsLinux() ? full : full.ToUpperInvariant())))[..16];
    return Path.Combine(CacheRoot(), "run", key, Commands.ConfigurationOption.Name(configuration));
  }

  // Fors's cache: FORS_CACHE when it is set, else where the system keeps
  // caches, as cargo and dotnet do (~/.cache/fors on Linux, honouring
  // XDG_CACHE_HOME; %LOCALAPPDATA%\fors\cache on Windows; ~/Library/Caches/fors
  // on macOS), never the temporary folder, which may be small.
  public static string CacheRoot()
  {
    if (Environment.GetEnvironmentVariable("FORS_CACHE") is { Length: > 0 } given)
    {
      return given;
    }

    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    if (OperatingSystem.IsWindows())
    {
      return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "fors", "cache");
    }

    if (OperatingSystem.IsMacOS())
    {
      return Path.Combine(home, "Library", "Caches", "fors");
    }

    var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
    return Path.Combine(xdg is { Length: > 0 } ? xdg : Path.Combine(home, ".cache"), "fors");
  }

  // What decides whether an executable is still up to date: the program
  // (its IR names every file it came from), the runtime library it was
  // linked with, and how it is linked.
  private static string Stamp(string ir, string library, NativeConfiguration configuration)
  {
    var file = new FileInfo(library);
    var linked = $"{string.Join(' ', LinkOptions(configuration))}\n{file.FullName}\n{file.Length}\n{file.LastWriteTimeUtc.Ticks}\n";
    var bytes = System.Text.Encoding.UTF8.GetBytes(linked + ir);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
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

  private static string[] LinkOptions(NativeConfiguration configuration) =>
    [configuration == NativeConfiguration.Release ? "-O2" : "-O0", "-Wno-override-module"];

  private static List<string> LinkArguments(string ir, string runtime, string output,
    NativeConfiguration configuration) =>
  [
    .. LinkOptions(configuration), ir, RuntimeLibrary(runtime),
    .. OperatingSystem.IsWindows() ? WindowsLibraries : LinuxLibraries, "-o", output,
  ];

  // The runtime, built with cargo (which does nothing, in about 10 ms, when
  // it hasn't changed).
  private static bool TryBuildRuntime(out string runtime, out string error)
  {
    if (FindRuntime() is not { } found)
    {
      runtime = "";
      error = "can't find the Rust runtime (a runtime/Cargo.toml above Fors, or the FORS_RUNTIME folder)";
      return false;
    }

    runtime = found;
    return TryRun("cargo", ["build", "--release", "--quiet", "--manifest-path", Path.Combine(runtime, "Cargo.toml")],
      out error);
  }

  // Builds the runtime and links the IR with it into the executable.
  public static bool TryLink(string ir, string output, out string error) =>
    TryBuildRuntime(out var runtime, out error)
    && TryRun("clang", LinkArguments(ir, runtime, output, NativeConfiguration.Release), out error);

  // The runtime crate's folder: FORS_RUNTIME, or a runtime/ next to a folder
  // above the CLI's own (the repository it was built in), found through a
  // link to the CLI as well.
  public static string? FindRuntime()
  {
    if (Environment.GetEnvironmentVariable("FORS_RUNTIME") is { Length: > 0 } given)
    {
      return File.Exists(Path.Combine(given, "Cargo.toml")) ? given : null;
    }

    for (var folder = new DirectoryInfo(Pipeline.InstallationFolder); folder is not null; folder = folder.Parent)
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

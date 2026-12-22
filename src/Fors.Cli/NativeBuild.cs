using System.ComponentModel;
using System.Diagnostics;

namespace Fors.Cli;

// A native build: the program as LLVM IR (a .ll file next to the
// executable), the Rust runtime (built with cargo from its crate when Fors
// runs from its repository, else the library shipped next to fors), and
// both linked by clang into an executable. Linux, macOS and Windows (with the MSVC
// toolchain).

// What a native build gave: the executable; or why the program can't be
// built natively here (clang missing, or something the native backend
// doesn't support yet), for the caller to fail with (see Unbuildable); or
// neither, when it failed with its reasons printed.
// UpToDate: the executable was already built from the same inputs.
public sealed record NativeBuildResult(string? Executable, string? Fallback, bool UpToDate = false)
{
  public static readonly NativeBuildResult Failed = new(null, null);
}

// How a native executable is built: debug links faster (-O0), release
// runs faster (-O2). Debug has debug information for a native debugger.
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
  // -fms-runtime-lib=dll links instead of clang's default, the static one;
  // and newer Rust's std waits with WaitOnAddress, from synchronization.
  // lld-link, which comes with LLVM, links there: clang may otherwise pick
  // Microsoft's link.exe, which takes the static C runtime anyway and
  // fails on the runtime's imports of the DLL's.
  // --gc-sections drops the runtime's code a program never calls (TLS for a
  // program that makes no HTTPS call): a stripped hello world is about
  // 350 KB rather than 3 MB. lld-link does the same on Windows by default,
  // and Apple's linker with -dead_strip.
  private static readonly string[] LinuxLibraries =
    ["-lgcc_s", "-lutil", "-lrt", "-lpthread", "-lm", "-ldl", "-lc", "-Wl,--gc-sections"];

  private static readonly string[] WindowsLibraries =
    ["-fuse-ld=lld", "-fms-runtime-lib=dll", "-lkernel32", "-lntdll", "-luserenv", "-lws2_32", "-ldbghelp",
      "-lbcrypt", "-ladvapi32", "-lsynchronization"];

  private static readonly string[] MacLibraries = ["-liconv", "-lSystem", "-lc", "-lm", "-Wl,-dead_strip"];

  public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

  private static string[] SystemLibraries =>
    OperatingSystem.IsWindows() ? WindowsLibraries
    : OperatingSystem.IsMacOS() ? MacLibraries
    : HasLld() ? ["-fuse-ld=lld", .. LinuxLibraries]
    : LinuxLibraries;

  // Whether LLVM's linker is there on Linux (ld.lld on the PATH or next to
  // clang), which clang then links with rather than the system's: it links
  // a large program's debug build in a quarter of the time (weatherapi's in
  // 0.08 s rather than 0.33 s), and a rebuild of one changed part links the
  // whole program again.
  private static bool HasLld() =>
    OnPath("ld.lld")
    || FindOnPath("clang") is { } clang && File.Exists(Path.Combine(Path.GetDirectoryName(clang)!, "ld.lld"));

  // The runtime's static library, named as cargo names it on this system.
  private static string LibraryName => OperatingSystem.IsWindows() ? "fors_runtime.lib" : "libfors_runtime.a";

  // The runtime's static library in the crate's folder.
  public static string RuntimeLibrary(string runtime) => Path.Combine(runtime, "target", "release", LibraryName);

  // The runtime's library shipped next to fors (published with it, see
  // Fors.Cli.csproj), for a fors that doesn't run from its repository.
  public static string PrebuiltRuntime => Path.Combine(Pipeline.InstallationFolder, "runtime", LibraryName);

  // Why programs can't be built natively here, or null when they can: a
  // look at what is installed, without running anything. What it names is
  // for a person to install; `fors setup` says how.
  public static string? Unavailable()
  {
    if (!IsSupported)
    {
      return "native builds only work on Linux, macOS and Windows so far";
    }

    UseInstalledLlvm();
    if (!OnPath("clang"))
    {
      return "clang isn't installed";
    }

    if (OperatingSystem.IsWindows() && !HasMsvcTools())
    {
      return "Visual Studio's C++ build tools aren't installed";
    }

    if ((FindRuntime() is not null && OnPath("cargo")) || File.Exists(PrebuiltRuntime))
    {
      return null;
    }

    return FindRuntime() is not null ? "cargo isn't installed (it builds the runtime)" : "the runtime isn't there";
  }

  // Fails a command for a program that can't be built natively, saying why,
  // and, when something is missing here, where to learn how to install it.
  public static int Unbuildable(string what, string reason)
  {
    ConsoleWriter.Fail($"{what}: {reason}");
    if (Unavailable() is not null)
    {
      ConsoleWriter.WriteNote("`fors setup` says how to install what native builds need");
    }

    return ExitCode.Failure;
  }

  // On Windows, LLVM's installer leaves clang off the PATH unless asked to
  // put it there (winget's always does), so clang in its usual folder is
  // used too, put on this process's PATH for the programs it starts.
  private static void UseInstalledLlvm()
  {
    if (!OperatingSystem.IsWindows() || OnPath("clang"))
    {
      return;
    }

    var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LLVM", "bin");
    if (File.Exists(Path.Combine(folder, "clang.exe")))
    {
      Environment.SetEnvironmentVariable("PATH", folder + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
    }
  }

  // Whether Visual Studio's C++ tools are installed (in any edition, the
  // Build Tools included), whose libraries clang links with on Windows: a
  // `Microsoft Visual Studio\<version>\<edition>\VC\Tools\MSVC\<version>`
  // folder under Program Files, where the installer puts them.
  public static bool HasMsvcTools()
  {
    string[] roots =
    [
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
    ];
    try
    {
      return roots.Where(root => root != "")
        .Select(root => Path.Combine(root, "Microsoft Visual Studio"))
        .Where(Directory.Exists)
        .SelectMany(Directory.EnumerateDirectories)
        .SelectMany(Directory.EnumerateDirectories)
        .Select(edition => Path.Combine(edition, "VC", "Tools", "MSVC"))
        .Any(tools => Directory.Exists(tools) && Directory.EnumerateDirectories(tools).Any());
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  // Whether a program of this name is on the PATH.
  public static bool OnPath(string program) => FindOnPath(program) is not null;

  // Where a program of this name is on the PATH, or null.
  public static string? FindOnPath(string program)
  {
    var names = OperatingSystem.IsWindows() ? [program + ".exe", program + ".cmd", program] : new[] { program };
    var path = Environment.GetEnvironmentVariable("PATH") ?? "";
    return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
      .SelectMany(folder => names.Select(name => Path.Combine(folder.Trim('"'), name)))
      .FirstOrDefault(File.Exists);
  }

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
    var built = TryBuild(path, source, output, createFolder, format, configuration, progress: true);
    if (built.Fallback is { } reason)
    {
      return Unbuildable("can't build natively", reason);
    }

    if (built.Executable is not { } executable)
    {
      return ExitCode.Failure;
    }

    timer.Stop();
    ConsoleWriter.WriteBuildSuccess(path, executable, timer.Elapsed);
    return ExitCode.Success;
  }

  // Whether builds compile everything again (`--rebuild`), using neither
  // the inputs nor the stamp kept beside an executable.
  public static bool Rebuild { get; set; }

  // Builds the executable (see NativeBuildResult). Like dotnet and cargo, it
  // builds only what changed: next to the executable, program.inputs holds
  // what the last build read (Pipeline.BuildInputs), and while all of it is
  // unchanged nothing is compiled again; else a stamp holds a hash of the
  // program's IR and the runtime library, and when they are the same,
  // clang isn't run again. A build with warnings keeps no inputs, so they
  // show each time. When the program can't be built natively here,
  // nothing is printed: the caller says why. With progress, a line says
  // when compiling starts and another when clang starts (`fors build`, whose
  // log is often a container's or CI's, where a silent clang looks hung).
  // modules, when given, keeps the modules checked between builds (see
  // Pipeline.EmitLlvm).
  public static NativeBuildResult TryBuild(string path, string source, string? output, bool createFolder,
    ErrorFormat format, NativeConfiguration configuration, bool warningsFirst = false, bool progress = false,
    bool trace = false, ModuleCache? modules = null)
  {
    if (Unavailable() is { } unavailable)
    {
      return new NativeBuildResult(null, unavailable);
    }

    var target = ExecutableName(output ?? Path.ChangeExtension(path, null));
    var inputs = Stem(target) + ".inputs";
    var key = TryRuntimeLibrary(out var library, out _)
      ? Pipeline.BuildKey(path, source, $"{Linked(library, configuration)}{trace}\n{Path.GetFullPath(target)}")
      : null;
    if (!Rebuild && key is not null && File.Exists(target) && Pipeline.BuildInputsUnchanged(inputs, key))
    {
      return new NativeBuildResult(target, null, UpToDate: true);
    }

    var started = Stopwatch.StartNew();
    if (progress)
    {
      ConsoleWriter.WriteStatus(Console.Out, "compiling",
        $"{ConsoleWriter.FormatPath(path)} ({Commands.ConfigurationOption.Name(configuration)})");
    }

    var emitted = Pipeline.EmitLlvm(source, path, trace: trace,
      debugInfo: configuration == NativeConfiguration.Debug, cache: modules);
    if (emitted.Refused)
    {
      return new NativeBuildResult(null, Refusal(path, emitted.Diagnostics[0]));
    }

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
      return NativeBuildResult.Failed;
    }

    var compiled = started.Elapsed;
    try
    {
      File.Delete(inputs);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // linking may fail to write the executable too, which says why
    }

    var linked = TryLinkProgram(emitted.Text, target, createFolder, configuration,
      progress
        ? (parts, changed) => ConsoleWriter.WriteStatus(Console.Out, "linking",
          LinkingLine(emitted.Text, compiled, configuration, parts, changed))
        : null);
    if (linked is not null && key is not null && emitted.Inputs is { } read && !emitted.Warnings.Any())
    {
      Pipeline.SaveBuildInputs(inputs, key, read);
    }

    return new NativeBuildResult(linked, null);
  }

  // `linking with clang (compiled in 1.20s, 9.1 MB of IR, optimizing)`, or
  // `..., in 14 parts` for a debug build compiled side by side, `..., 2 of
  // 14 parts changed` when the others' object files were kept.
  private static string LinkingLine(string ir, TimeSpan compiled, NativeConfiguration configuration, int parts,
    int changed)
  {
    var megabytes = ir.Length / (1024.0 * 1024.0);
    var size = megabytes >= 1 ? $"{megabytes:F1} MB" : $"{ir.Length / 1024} KB";
    var how = configuration == NativeConfiguration.Release ? ", optimizing"
      : parts <= 1 ? ""
      : changed < parts ? $", {changed} of {parts} parts changed"
      : $", in {parts} parts";
    return $"with clang (compiled in {compiled.TotalSeconds:F2}s, {size} of IR{how})";
  }

  // What the native backend refused first, with its place.
  public static string Refusal(string path, Diagnostic refused) =>
    // the refused place may be in a module, or the standard library
    $"{refused.Message} ({ConsoleWriter.FormatPath(refused.File ?? path)}:{refused.Span.Start.Line}:{refused.Span.Start.Column})";

  // Links a program's IR into the executable at output (with .exe added on
  // Windows), unless the one there is up to date, and gives its path; null
  // when it can't (the reason printed).
  public static string? TryLinkProgram(string programIr, string output, bool createFolder,
    NativeConfiguration configuration, Action<int, int>? linking = null)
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

    if (!TryRuntimeLibrary(out var library, out var error))
    {
      ConsoleWriter.Fail(error);
      return null;
    }

    // next to the executable, without its .exe: program.ll and
    // program.stamp for program.exe
    var stem = Stem(output);
    var ir = stem + ".ll";
    var stamp = stem + ".stamp";
    var hash = Stamp(programIr, library, configuration);
    if (!Rebuild && File.Exists(output) && ReadStamp(stamp) == hash)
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

    if (!TryCompileAndLink(ir, programIr, library, output, configuration, PartSizeFor(programIr, configuration),
          linking, out error))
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
    var bytes = System.Text.Encoding.UTF8.GetBytes(Linked(library, configuration) + ir);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
  }

  // How a program is linked: clang's options and which runtime library.
  private static string Linked(string library, NativeConfiguration configuration)
  {
    var file = new FileInfo(library);
    return $"{string.Join(' ', [.. LinkOptions(configuration), .. KeepDebugInfo(configuration)])}\n{file.FullName}\n{file.Length}\n{file.LastWriteTimeUtc.Ticks}\n";
  }

  // An executable's path without its .exe, which the files built beside it
  // are named after.
  private static string Stem(string executable) =>
    executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? executable[..^4] : executable;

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
    configuration == NativeConfiguration.Release ? ["-O2", "-Wno-override-module"]
    : OperatingSystem.IsWindows() ? ["-O0", "-Wno-override-module"]
    : ["-O0", "-g", "-Wno-override-module"];

  // For the linker to keep a debug build's debug information. On Windows,
  // -g would write a PDB, which is for CodeView: DWARF goes in the
  // executable, in sections with names longer than Windows's own, which
  // the linker would warn of.
  private static string[] KeepDebugInfo(NativeConfiguration configuration) =>
    configuration == NativeConfiguration.Release ? []
    : OperatingSystem.IsWindows() ? ["-Wl,/debug:dwarf", "-Wl,/ignore:longsections"]
    : ["-g"];

  private static List<string> LinkArguments(string ir, string library, string output,
    NativeConfiguration configuration) =>
  [
    .. LinkOptions(configuration), .. KeepDebugInfo(configuration), ir, library,
    .. SystemLibraries, "-o", output,
  ];

  // The runtime's library: from its crate, built with cargo (which does
  // nothing, in about 10 ms, when it hasn't changed), when Fors runs from its
  // repository (or FORS_RUNTIME names the crate) and cargo is there; else the
  // one shipped next to fors.
  private static bool TryRuntimeLibrary(out string library, out string error)
  {
    var crate = FindRuntime();
    if (crate is not null && OnPath("cargo"))
    {
      library = RuntimeLibrary(crate);
      return TryRun("cargo", ["build", "--release", "--quiet", "--manifest-path", Path.Combine(crate, "Cargo.toml")],
        out error);
    }

    library = PrebuiltRuntime;
    if (File.Exists(library))
    {
      error = "";
      return true;
    }

    error = crate is not null
      ? "can't build the runtime: cargo isn't installed"
      : $"can't find the runtime: no {LibraryName} next to fors (a runtime/Cargo.toml above it, or the FORS_RUNTIME "
        + "folder, would be built)";
    return false;
  }

  // Builds the runtime and links the IR with it into the executable,
  // optimized unless configuration says debug, compiled in parts side by
  // side when asked for more than one, or for parts of partSize bytes.
  public static bool TryLink(string ir, string output, out string error,
    NativeConfiguration configuration = NativeConfiguration.Release, int parts = 1, int partSize = 0)
  {
    if (!TryRuntimeLibrary(out var library, out error))
    {
      return false;
    }

    var programIr = parts > 1 || partSize > 0 ? File.ReadAllText(ir) : "";
    return TryCompileAndLink(ir, programIr, library, output, configuration,
      partSize > 0 ? partSize : parts > 1 ? programIr.Length / parts + 1 : 0, null, out error);
  }

  // The size of the parts a program's IR is compiled in, side by side (see
  // LlvmSplitter), on average, for a debug build of more than 1 MB of IR; 0
  // for one module. Small parts make an edit's part quick to compile again,
  // and the largest part, which the others wait for, small; a part repeats
  // only a little of the others (2% of the IR at 512 KB). An optimized
  // build is one module, so clang can inline across the whole program.
  private static int PartSizeFor(string ir, NativeConfiguration configuration) =>
    configuration == NativeConfiguration.Debug && ir.Length > 2 * PartSize ? PartSize : 0;

  private const int PartSize = 512 * 1024;

  // clang compiling the IR file and linking it, or in parts of partSize
  // bytes on average, the object file of each in a folder next to the
  // executable (program.parts for program), named by the part's IR and
  // clang's options: the parts with none yet are written there and
  // compiled, all at once, and all are linked. The others' were compiled
  // in an earlier build (unless --rebuild), and are as they would be now;
  // the object files no part has any more go. They stay otherwise: on macOS
  // the debugger reads the debug information from them. starting is told
  // how many parts there are and how many are compiled.
  private static bool TryCompileAndLink(string ir, string programIr, string library, string output,
    NativeConfiguration configuration, int partSize, Action<int, int>? starting, out string error)
  {
    if (partSize <= 0)
    {
      starting?.Invoke(1, 1);
      return TryRun("clang", LinkArguments(ir, library, output, configuration), out error);
    }

    var folder = Path.ChangeExtension(ir, ".parts");
    var texts = Llvm.LlvmSplitter.Split(programIr, partSize);
    var options = LinkOptions(configuration);
    var names = new string[texts.Count];
    Parallel.For(0, texts.Count, i => names[i] = PartName(texts[i], options));
    try
    {
      Directory.CreateDirectory(folder);
      if (Rebuild)
      {
        foreach (var kept in Directory.EnumerateFiles(folder))
        {
          File.Delete(kept);
        }
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      error = $"can't write to '{folder}': {ex.Message}";
      return false;
    }

    var objects = names.Select(n => Path.Combine(folder, n + ".o")).ToArray();
    var changed = Enumerable.Range(0, texts.Count).Where(i => !File.Exists(objects[i])).ToList();
    starting?.Invoke(texts.Count, changed.Count);

    // the parts written and compiled on a thread for each core (of their
    // own: a pool thread waiting for clang would hold up the pool), each to
    // a file of its own first, so a build stopped halfway leaves no object
    // file that isn't whole
    var errors = new string[texts.Count];
    var queue = new System.Collections.Concurrent.ConcurrentQueue<int>(changed);
    var threads = Enumerable.Range(0, Math.Min(changed.Count, Environment.ProcessorCount)).Select(_ => new Thread(() =>
    {
      while (queue.TryDequeue(out var i))
      {
        errors[i] = CompilePart(texts[i], Path.Combine(folder, names[i] + ".ll"), objects[i], options);
      }
    })).ToList();
    threads.ForEach(t => t.Start());
    threads.ForEach(t => t.Join());
    if (errors.FirstOrDefault(e => e is { Length: > 0 }) is { } failed)
    {
      error = failed;
      return false;
    }

    if (!TryRun("clang", [.. KeepDebugInfo(configuration), .. objects, library, .. SystemLibraries, "-o", output], out error))
    {
      return false;
    }

    var current = names.SelectMany(n => new[] { n + ".o", n + ".ll" }).ToHashSet();
    try
    {
      foreach (var stale in Directory.EnumerateFiles(folder)
                 .Where(f => Path.GetExtension(f) is ".o" or ".ll" && !current.Contains(Path.GetFileName(f))))
      {
        File.Delete(stale);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // left for the next build
    }

    return true;
  }

  // A part written to source and compiled to an object file; why it
  // couldn't be, or "".
  private static string CompilePart(string text, string source, string objectFile, string[] options)
  {
    var compiling = $"{objectFile}.{Environment.ProcessId}";
    try
    {
      File.WriteAllText(source, text);
      if (!TryRun("clang", [.. options, "-c", source, "-o", compiling], out var error))
      {
        return error;
      }

      File.Move(compiling, objectFile, overwrite: true);
      return "";
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return $"can't write to '{Path.GetDirectoryName(source)}': {ex.Message}";
    }
  }

  // A part's files' name: a hash of its IR and the options it is compiled
  // with.
  private static string PartName(string text, string[] options)
  {
    using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
      System.Security.Cryptography.HashAlgorithmName.SHA256);
    hash.AppendData(System.Text.Encoding.UTF8.GetBytes(string.Join(' ', options) + "\n"));
    hash.AppendData(System.Text.Encoding.UTF8.GetBytes(text));
    return Convert.ToHexStringLower(hash.GetHashAndReset())[..20];
  }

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

  public static bool TryRun(string program, IReadOnlyList<string> arguments, out string error)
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

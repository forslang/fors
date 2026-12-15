using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;

namespace Fors.Cli.Commands;

public partial class RunCommand : Command
{
  private readonly Argument<string> _file = new("file")
  {
    Description = $"the {FileExtensions.Source} file to run (the project's main file if left out)",
    Arity = ArgumentArity.ZeroOrOne,
  };

  // `fors run day1.fors input.txt`, or `fors run -- input.txt` for the
  // project's main file: what the program gets from std.env.arguments. One
  // starting with `-` goes after `--`.
  private readonly Argument<string[]> _arguments = new("arguments")
  {
    Description = "arguments for the program, after its file, or after '--' (always when one starts with '-')",
    Arity = ArgumentArity.ZeroOrMore,
  };

  private readonly Option<bool> _tokens = new("--tokens")
  {
    Description = "print the tokens instead of running"
  };

  private readonly Option<bool> _ast = new("--ast")
  {
    Description = "print the ast instead of running"
  };

  private readonly Option<bool> _bytecode = new("--bytecode")
  {
    Description = "print the bytecode instead of running"
  };

  private readonly Option<bool> _trace = new("--trace")
  {
    Description = "print every pipe stage's value as it runs (to stderr)"
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  // A program is built into a native executable first (only when it
  // changed), which is then run, as `dotnet run` and `cargo run` do; with
  // --trace, one that traces too. With --hot it runs on the VM, which that
  // is made with; --vm, hidden, runs it there too, for Fors's own
  // development and for checking a package on both.
  private readonly Option<bool> _vm = ConfigurationOption.CreateVm("run on the VM instead of building an executable");

  private readonly Option<string> _configuration = ConfigurationOption.Create(NativeConfiguration.Debug);

  private readonly Option<bool> _rebuild = RebuildOption.Create();

  // `--no-build`, as `dotnet run --no-build`: the executable the last build
  // left, run as it is, nothing checked or compiled (the project's other
  // programs neither).
  private readonly Option<bool> _noBuild = new("--no-build")
  {
    Description = "run the executable the last build left, without building"
  };

  private bool _skipBuild;

  private readonly Option<string> _target = ConfigurationOption.CreateTarget();

  private readonly Option<bool> _watch = new("--watch", "-w")
  {
    Description = "run it again whenever a file of the project (or the file's folder) changes",
  };

  private readonly Option<bool> _hot = new("--hot")
  {
    Description = "run on the VM and take changed functions while it runs, restarting for other changes",
  };

  // Variables for the program from this file, instead of the project's
  // env_files (see RunEnvironment).
  private readonly Option<string> _envFile = new("--env-file")
  {
    Description = "read environment variables for the program from this file, instead of the project's env_files",
  };

  // The variables the program would get, as a JSON object, instead of
  // running it: for the editor's debugger, which starts the built program
  // itself.
  private readonly Option<bool> _printEnv = new("--print-env") { Hidden = true };

  // `--hot`'s program: runs on the VM, taking compatible changes itself and
  // exiting for the watcher to restart it otherwise.
  private readonly Option<bool> _hotReload = new("--hot-reload") { Hidden = true };

  private bool _tracing;

  private string[] _programArguments = [];

  // What RunEnvironment added, and the files it looked at.
  private Dictionary<string, string> _environment = [];

  private IReadOnlyList<string> _environmentFiles = [];

  private readonly (Option<bool> Option, DumpKind Kind)[] _dumps;

  private ErrorFormat _format;

  public RunCommand() : base("run", $"runs a {FileExtensions.Source} file")
  {
    Add(_file);
    Add(_arguments);
    Add(_tokens);
    Add(_ast);
    Add(_bytecode);
    Add(_trace);
    Add(_errorFormat);
    Add(_vm);
    Add(_configuration);
    Add(_rebuild);
    Add(_noBuild);
    Add(_target);
    Add(_watch);
    Add(_hot);
    Add(_hotReload);
    Add(_envFile);
    Add(_printEnv);
    SetAction(Run);

    _dumps = [(_tokens, DumpKind.Tokens), (_ast, DumpKind.Ast), (_bytecode, DumpKind.Bytecode)];

    Validators.Add(FlagValidator);
  }

  private string? _envFileGiven;

  // The variables the program gets (again for each run of a watch, so an
  // edited .env counts); false after showing what's wrong.
  private bool LoadEnvironment(string path)
  {
    if (RunEnvironment.Load(path, _envFileGiven, _format) is not { } loaded)
    {
      return false;
    }

    (_environment, _environmentFiles) = loaded;
    return true;
  }

  private int Run(ParseResult result)
  {
    _format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));
    _tracing = result.GetValue(_trace);
    var (file, programArguments) = FileAndArguments(result);
    _programArguments = programArguments;

    // Without a file, the project's main file.
    var path = file;
    if (path is null)
    {
      if (ProjectCheck.FindMain(_format) is not { } main)
      {
        return ExitCode.Failure;
      }

      path = main.Path;
    }

    var dumpKind = _dumps.SingleOrDefault(dump => result.GetValue(dump.Option)).Kind;

    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    if (!ProjectCheck.IsValid(path, _format))
    {
      return ExitCode.Failure;
    }

    var configuration = ConfigurationOption.Parse(result.GetValue(_configuration));
    RebuildOption.Apply(result.GetValue(_rebuild));
    _skipBuild = result.GetValue(_noBuild);
    Pipeline.BuildConfiguration = ConfigurationOption.Name(configuration);
    _envFileGiven = result.GetValue(_envFile);
    if (dumpKind == DumpKind.None && !LoadEnvironment(path))
    {
      return ExitCode.Failure;
    }

    if (result.GetValue(_printEnv))
    {
      return PrintEnvironment();
    }

    if (result.GetValue(_hotReload))
    {
      return Source.TryRead(path, out var hotSource, out var hotError) ? RunHot(hotSource, path) : ConsoleWriter.Fail(hotError);
    }

    if (result.GetValue(_watch) || result.GetValue(_hot))
    {
      return new Watcher(this, path, result.GetValue(_vm) || result.GetValue(_hot), configuration,
        result.GetValue(_hot)).Run();
    }

    // the project's other programs first, when this is its main file
    if (dumpKind == DumpKind.None && !_skipBuild && !ProjectPrograms.BuildFor(path, configuration, _format))
    {
      return ExitCode.Failure;
    }

    return dumpKind switch
    {
      DumpKind.None when !result.GetValue(_vm) && result.GetValue(_target) == "wasm" =>
        RunWasm(source, path, configuration),
      DumpKind.None when !result.GetValue(_vm) =>
        RunNative(source, path, configuration),
      DumpKind.None => RunSource(source, path),
      DumpKind.Bytecode => DumpBytecode(source, path),
      DumpKind.Tokens => DumpTokens(Pipeline.Parse(source), path, source),
      DumpKind.Ast => DumpAst(Pipeline.Parse(source), path, source),
      _ => throw new UnreachableException($"unhandled dump kind: {dumpKind}")
    };
  }

  private int PrintEnvironment()
  {
    using var stdout = Console.OpenStandardOutput();
    using (var json = new System.Text.Json.Utf8JsonWriter(stdout))
    {
      json.WriteStartObject();
      foreach (var (name, value) in _environment)
      {
        json.WriteString(name, value);
      }

      json.WriteEndObject();
    }

    stdout.WriteByte((byte)'\n');
    return ExitCode.Success;
  }

  // Warnings are shown before the program runs, and with its errors when it
  // doesn't compile; they never make it fail.
  // `--hot`'s program (see Watcher): runs on the VM, and when a source
  // file changes, reloads what it can while it runs; a change it can't take
  // ends it with the restart file written, for the watcher to start it
  // again.
  private int RunHot(string source, string path)
  {
    var program = HotProgram.Compile(source, path, out var diagnostics, out var warnings);
    ReportWarnings(warnings, path, source);
    if (program is null)
    {
      return Finish(diagnostics, path, source);
    }

    var latest = source;
    // warnings are shown again only when they change
    string Said(IReadOnlyList<Diagnostic> found) =>
      string.Join("\n", found.Select(w => $"{w.Span.Start.File}:{w.Span.Start.Line}:{w.Span.Start.Column}:{w.Message}"));
    var warned = Said(warnings);
    var root = Path.GetFullPath(Pipeline.ModuleRoot(path));
    var changes = new SemaphoreSlim(0);
    var watcher = Watcher.Watch(root, changes, _ => { });
    var reloader = new Thread(() =>
    {
      while (true)
      {
        changes.Wait();
        Thread.Sleep(150);
        while (changes.Wait(0))
        {
        }

        if (!Source.TryRead(path, out var text, out var error))
        {
          ConsoleWriter.Fail(error);
          continue;
        }

        var reloaded = program.Reload(text);
        if (Said(reloaded.Warnings) is var said && said != warned)
        {
          warned = said;
          ReportWarnings(reloaded.Warnings, path, text);
        }

        if (reloaded.Restart is { } restart)
        {
          WatchNote($"{restart}, so it restarts");
          if (Environment.GetEnvironmentVariable(Watcher.RestartVariable) is { } marker)
          {
            File.WriteAllText(marker, "");
          }

          Console.Out.Flush();
          Environment.Exit(ExitCode.Failure);
        }

        if (reloaded.Diagnostics.Count > 0)
        {
          Finish(reloaded.Diagnostics, path, text);
          WatchNote("it doesn't compile, so the version before goes on running");
          continue;
        }

        latest = text;
        WatchNote(reloaded.Changed switch
        {
          0 => "nothing to reload",
          1 => "reloaded 1 function",
          var n => $"reloaded {n} functions",
        });
      }
    }) { IsBackground = true };
    reloader.Start();

    var exitCode = ExitCode.Success;
    var errors = program.Run(Console.Out, Console.Error, code => exitCode = code, Console.In, _programArguments,
      _environment);
    watcher.Dispose();
    return Exited(Finish(errors, path, latest), exitCode);
  }

  private void ReportWarnings(IReadOnlyList<Diagnostic> warnings, string path, string source)
  {
    if (warnings.Count == 0)
    {
      return;
    }

    DiagnosticsReporter.Report(warnings, path, source, _format);
    if (_format == ErrorFormat.Frame)
    {
      Console.Error.Write('\n');
    }
  }

  private static void WatchNote(string message)
  {
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.Error.WriteLine($"watch: {message}");
    Console.ResetColor();
  }

  private int RunSource(string source, string path)
  {
    var exitCode = ExitCode.Success;
    var errors = Pipeline.Run(source, Console.Out, Console.Error, warnings =>
    {
      DiagnosticsReporter.Report(warnings, path, source, _format);
      if (_format == ErrorFormat.Frame)
      {
        Console.Error.Write('\n');
      }
    }, path, _tracing, code => exitCode = code, Console.In, _programArguments, _environment);
    return Exited(Finish(errors, path, source), exitCode);
  }

  // Builds the executable (inside a project where `build` puts it, so the
  // two share it; otherwise in a cache folder of its own, rather than next
  // to the source) and runs it with the program's arguments and the
  // console, giving back its exit code. A runtime error comes back through
  // a report file (see the runtime's test module), shown as the VM's are.
  // A program that can't be built natively here fails, saying why.
  private int RunNative(string source, string path, NativeConfiguration configuration)
  {
    var built = BuildNative(source, path, configuration);
    if (built.Fallback is { } reason)
    {
      return NativeBuild.Unbuildable("can't build natively", reason);
    }

    if (built.Executable is not { } executable)
    {
      return ExitCode.Failure;
    }

    var report = ReportPath();
    try
    {
      int exitCode;
      using (var process = Process.Start(NativeStart(executable, report))!)
      using (PassOnSignals(process))
      {
        process.WaitForExit();
        exitCode = process.ExitCode;
      }

      return ShowReport(report, source, path) ?? exitCode;
    }
    catch (System.ComponentModel.Win32Exception ex)
    {
      return ConsoleWriter.Fail($"can't run '{executable}': {ex.Message}");
    }
    finally
    {
      File.Delete(report);
    }
  }

  // While the program runs as fors's child, a stop signal is its: SIGTERM
  // (`docker stop` on a container running `fors run`) is passed on, and
  // SIGINT, which Ctrl+C sends to both, is left to the program, so fors
  // waits for it to stop as it chooses (a server finishing its requests)
  // rather than ending first. Unix only: Windows has no such signals.
  private static IDisposable? PassOnSignals(Process process)
  {
    if (OperatingSystem.IsWindows())
    {
      return null;
    }

    var terminated = System.Runtime.InteropServices.PosixSignalRegistration.Create(
      System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
      {
        context.Cancel = true;
        _ = Kill(process.Id, 15);
      });
    var interrupted = System.Runtime.InteropServices.PosixSignalRegistration.Create(
      System.Runtime.InteropServices.PosixSignal.SIGINT, context => context.Cancel = true);
    return new Both(terminated, interrupted);
  }

  private sealed class Both(IDisposable first, IDisposable second) : IDisposable
  {
    public void Dispose()
    {
      first.Dispose();
      second.Dispose();
    }
  }

  [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill")]
  private static extern int Kill(int process, int signal);

  // The executable, built (inside a project where `build` puts it, so the
  // two share it; otherwise in a cache folder of its own), or why it runs
  // on the VM instead, or neither when it doesn't build (said already).
  // modules: the watcher's, kept between its builds (see Pipeline.EmitLlvm).
  private NativeBuildResult BuildNative(string source, string path, NativeConfiguration configuration,
    ModuleCache? modules = null)
  {
    if (!ProjectCheck.TryRead(path, _format, out var project))
    {
      return new NativeBuildResult(null, null);
    }

    string? output = null;
    if (project is { } found)
    {
      output = BuildCommand.OutputFor(path, found, configuration, out var clash);
      if (clash is not null)
      {
        output = null;
      }
    }

    output ??= Path.Combine(NativeBuild.CacheFolder(path, configuration), Path.GetFileNameWithoutExtension(path));
    if (_tracing)
    {
      // never in place of the program's own executable
      output = Path.Combine(NativeBuild.CacheFolder(path, configuration),
        Path.GetFileNameWithoutExtension(path) + "-trace");
    }

    if (_skipBuild)
    {
      var executable = NativeBuild.ExecutableName(output);
      if (File.Exists(executable))
      {
        return new NativeBuildResult(executable, null, UpToDate: true);
      }

      ConsoleWriter.Fail($"there's no {ConfigurationOption.Name(configuration)} build of "
                         + $"{ConsoleWriter.FormatPath(path)} to run: run it without --no-build");
      return NativeBuildResult.Failed;
    }

    return NativeBuild.TryBuild(path, source, output, true, _format, configuration, warningsFirst: true,
      trace: _tracing, modules: modules);
  }

  // Built as WebAssembly (where `build --target wasm` puts it in a project,
  // else in a cache folder), then run through Node.
  private int RunWasm(string source, string path, NativeConfiguration configuration)
  {
    if (!ProjectCheck.TryRead(path, _format, out var project))
    {
      return ExitCode.Failure;
    }

    string? output = null;
    if (project is { } found)
    {
      output = BuildCommand.OutputFor(path, found, configuration, out var clash);
      if (clash is not null)
      {
        output = null;
      }
    }

    output ??= Path.Combine(NativeBuild.CacheFolder(path, configuration), Path.GetFileNameWithoutExtension(path));
    return WasmBuild.TryBuild(path, source, output, true, _format, configuration) is { } wasm
      ? WasmBuild.RunInNode(wasm, _programArguments)
      : ExitCode.Failure;
  }

  private static string ReportPath() => Path.Combine(Path.GetTempPath(), $"fors-run-{Guid.NewGuid():N}");

  private ProcessStartInfo NativeStart(string executable, string report)
  {
    var start = new ProcessStartInfo(Path.GetFullPath(executable))
    {
      Environment = { ["FORS_ERROR_REPORT"] = report },
    };
    // only names the environment doesn't have: the real one wins
    foreach (var (name, value) in _environment)
    {
      start.Environment.TryAdd(name, value);
    }

    foreach (var argument in _programArguments)
    {
      start.ArgumentList.Add(argument);
    }

    return start;
  }

  // A runtime error the executable reported, shown as the VM's are: its
  // exit code then; null when there was none.
  private int? ShowReport(string report, string source, string path)
  {
    if (NativeTests.ReadReport(report) is
        ["failed", var line, var column, { } message, var expected, var actual, var file, var endLine, var endColumn])
    {
      var notes = expected is not null && actual is not null
        ? new[] { $"expected: {expected}", $"actual:   {actual}" }
        : null;
      return Finish(
        [new Diagnostic(message, NativeTests.At(source, path, line, column, file, endLine, endColumn), Notes: notes)],
        path,
        source);
    }

    return null;
  }

  // A program that ran without errors exits with the code it gave `exit`.
  private static int Exited(int finished, int exitCode) => finished == ExitCode.Success ? exitCode : finished;

  private int DumpBytecode(string source, string path)
  {
    var compiled = Pipeline.Compile(source, path: path, trace: _tracing);
    Dump.Bytecode(compiled.Disassembly);
    return Finish([.. compiled.Diagnostics, .. compiled.Warnings], path, source);
  }

  private int DumpTokens(Fors.Parsing.ParseResult parseResult, string path, string source)
  {
    Dump.Tokens(parseResult.Tokens);
    return Finish(parseResult.Diagnostics, path, source);
  }

  private int DumpAst(Fors.Parsing.ParseResult parseResult, string path, string source)
  {
    Dump.Ast(parseResult.Program);
    return Finish(parseResult.Diagnostics, path, source);
  }

  private int Finish(IReadOnlyList<Diagnostic> diagnostics, string path, string? source)
  {
    if (!diagnostics.Any())
    {
      return ExitCode.Success;
    }

    DiagnosticsReporter.Report([.. DiagnosticsReporter.InOrder(diagnostics)], path, source, _format);
    return diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? ExitCode.Failure : ExitCode.Success;
  }

  // The file and the program's arguments. Everything after `--` is for the
  // program, as with `cargo run -- …`, so `fors run -- input.txt` runs the
  // project's main file; System.CommandLine would bind the first value after
  // `--` to the file, so the values after it are counted from the tokens
  // (none of them can be an option's value).
  public (string? File, string[] Arguments) FileAndArguments(ParseResult result)
  {
    var file = result.GetValue(_file);
    string[] bound = [.. file is null ? [] : new[] { file }, .. result.GetValue(_arguments) ?? []];
    var afterDoubleDash = result.Tokens
      .SkipWhile(t => t.Type != TokenType.DoubleDash)
      .Count(t => t.Type == TokenType.Argument);
    return afterDoubleDash >= bound.Length ? (null, bound) : (bound[0], bound[1..]);
  }

  private void FlagValidator(CommandResult result)
  {
    if (ConfigurationOption.MisplacedTarget(result, _target, _vm) is { } misplacedTarget)
    {
      result.AddError(misplacedTarget);
      return;
    }

    if (ConfigurationOption.Misplaced(result, _configuration, _vm) is { } misplaced)
    {
      result.AddError(misplaced);
      return;
    }

    if (result.GetValue(_noBuild)
        && (result.GetValue(_rebuild) || result.GetValue(_vm) || result.GetValue(_watch) || result.GetValue(_hot)
            || result.GetValue(_hotReload) || result.GetValue(_target) == "wasm"
            || _dumps.Any(dump => result.GetValue(dump.Option))))
    {
      result.AddError("--no-build runs the last native build; it can't be used with --rebuild, --vm, --watch, --hot, "
                      + "--target wasm, --tokens, --ast or --bytecode");
      return;
    }

    if (_dumps.Count(dump => result.GetValue(dump.Option)) > 1)
    {
      result.AddError("use only one of --tokens, --ast and --bytecode");
      return;
    }

    if (result.GetValue(_trace) && (result.GetValue(_tokens) || result.GetValue(_ast)))
    {
      result.AddError("--trace can't be used with --tokens or --ast");
      return;
    }

    if (result.GetValue(_trace) && result.GetValue(_target) == "wasm")
    {
      result.AddError("--trace can't be used with --target wasm");
      return;
    }

    if ((result.GetValue(_watch) || result.GetValue(_hot))
        && (result.GetValue(_trace) || _dumps.Any(dump => result.GetValue(dump.Option))))
    {
      result.AddError(
        $"{(result.GetValue(_hot) ? "--hot" : "--watch")} runs the program; it can't be used with --trace, --tokens, --ast or --bytecode");
      return;
    }

    if (result.GetValue(_hot) && result.GetResult(_configuration) is { Implicit: false })
    {
      result.AddError("--configuration is for native builds, not with --hot");
      return;
    }
  }
}

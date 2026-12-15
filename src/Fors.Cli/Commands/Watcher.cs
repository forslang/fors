using System.Diagnostics;

namespace Fors.Cli.Commands;

public partial class RunCommand
{
  // `fors run --watch`: builds and runs the program as a process of its own,
  // and whenever a file of the project (or of the file's folder, outside a
  // project) changes, stops it, builds it again and runs it again, as
  // `dotnet watch` does. Build errors are shown and it waits for the next
  // change; so it does when the program ends by itself. What counts is what
  // the program is made of, its .fors files and fors.project, not every
  // file (a program writing a log or its data in its own folder would
  // restart itself for ever), and none under the build folder, bin, obj,
  // node_modules or hidden folders. Files and folders the program's comptime
  // code read while compiling count too, wherever they are. A run on the VM
  // is `fors run --vm` as the process.
  //
  // A native build here keeps what it checked for the next one, so only
  // what an edit reaches is checked again.
  //
  // With `--hot` the process is `fors run --hot-reload`, which takes a
  // change to its functions itself while it runs (see RunHot), so the
  // watcher only starts it again when it ends for a change it can't take,
  // which it says by writing the file RestartVariable names.
  private sealed class Watcher(RunCommand command, string path, bool vm, NativeConfiguration configuration,
    bool hot = false)
  {
    public const string RestartVariable = "FORS_HOT_RESTART";

    private readonly string _root = Path.GetFullPath(Pipeline.ModuleRoot(path));

    private readonly SemaphoreSlim _changed = new(0);

    private readonly CancellationTokenSource _stop = new();

    private string? _lastChange;

    // Watchers of the files and folders comptime code read in the last
    // build, which count as the program's sources too; and whether one
    // changed, which a hot program can't take by itself.
    private readonly List<FileSystemWatcher> _readWatchers = [];

    private volatile bool _readChanged;

    // The modules as the last builds checked them: a build checks again
    // only those that changed, or use or are written into by one that did
    // (see ModuleCache). The standard library's tables, read once, stay
    // read too, as the process does.
    private readonly ModuleCache _modules = new();

    private static readonly HashSet<string> Skipped = ["build", "bin", "obj", "node_modules"];

    // Releases `changes` when one of the program's source files under the
    // root changes, `changed` getting its path first.
    public static FileSystemWatcher Watch(string root, SemaphoreSlim changes, Action<string> changed)
    {
      var watcher = new FileSystemWatcher(root)
      {
        IncludeSubdirectories = true,
        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                       | NotifyFilters.Size,
      };

      void Changed(string file)
      {
        if (IsSource(root, file))
        {
          changed(file);
          changes.Release();
        }
      }

      watcher.Changed += (_, e) => Changed(e.FullPath);
      watcher.Created += (_, e) => Changed(e.FullPath);
      watcher.Deleted += (_, e) => Changed(e.FullPath);
      watcher.Renamed += (_, e) => Changed(e.FullPath);
      watcher.EnableRaisingEvents = true;
      return watcher;
    }

    public int Run()
    {
      using var watcher = Watch(_root, _changed, file => _lastChange = file);
      // Ctrl+C, or being ended (a closed terminal, a kill): the program
      // goes too
      Console.CancelKeyPress += (_, e) =>
      {
        e.Cancel = true;
        StopWatching();
      };
      using var terminated = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
          context.Cancel = true;
          StopWatching();
        });
      using var hungUp = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGHUP, context =>
        {
          context.Cancel = true;
          StopWatching();
        });

      WatchNote($"watching {ConsoleWriter.FormatPath(_root)} for changes (Ctrl+C to stop)");
      while (!_stop.IsCancellationRequested)
      {
        if (RunOnce())
        {
          // the hot program asked for it, and said why
          Drain();
          continue;
        }

        if (_stop.IsCancellationRequested)
        {
          break;
        }

        // a save is often several writes: settle, then take them as one
        Thread.Sleep(150);
        Drain();
        if (_stop.IsCancellationRequested)
        {
          break;
        }

        WatchNote($"{ConsoleWriter.FormatPath(_lastChange ?? path)} changed, restarting");
      }

      WatchReads([]);
      return ExitCode.Success;
    }

    private void Drain()
    {
      while (_changed.Wait(0))
      {
      }
    }

    // Builds and runs the program, until it ends or a file changes; whether
    // the hot program ended to be started again.
    private bool RunOnce()
    {
      if (!Source.TryRead(path, out var source, out var error))
      {
        ConsoleWriter.Fail(error);
        WaitForChange();
        return false;
      }

      // the project's other programs, which a hot program can't take in
      if (!ProjectPrograms.BuildFor(path, configuration, command._format))
      {
        WaitForChange();
        return false;
      }

      // read again each run, so an edited .env counts
      if (!command.LoadEnvironment(path))
      {
        WaitForChange();
        return false;
      }

      string? report = null;
      ProcessStartInfo? start = null;
      _readChanged = false;
      Pipeline.TakeComptimeReads();
      if (!vm)
      {
        var built = command.BuildNative(source, path, configuration, _modules);
        if (built.Executable is { } executable)
        {
          report = ReportPath();
          start = command.NativeStart(executable, report);
        }
        else if (built.Fallback is { } reason)
        {
          NativeBuild.Unbuildable("can't build natively", reason);
          WaitForChange();
          return false;
        }
        else
        {
          WaitForChange();
          return false;
        }
      }

      string? restart = null;
      if (start is null)
      {
        // the VM's process compiles it again, so compile it here to learn
        // what its comptime code reads (from the cache, after the first time)
        Pipeline.Compile(source, SourceKind.Program, path);
      }

      // the env files count as the program's sources too
      WatchReads([.. Pipeline.TakeComptimeReads(), .. command._environmentFiles.Select(file => new ComptimeRead(false, file))]);
      if (start is null)
      {
        start = VmStart();
        if (hot)
        {
          restart = Path.Combine(Path.GetTempPath(), $"fors-hot-{Guid.NewGuid():N}");
          start.Environment[RestartVariable] = restart;
        }
      }

      try
      {
        using var process = Process.Start(start)!;
        var changed = false;
        while (!process.HasExited)
        {
          if (hot)
          {
            // it takes changes itself, so it only needs stopping, or
            // starting again when a file its comptime code read changes
            if (_stop.IsCancellationRequested)
            {
              break;
            }

            if (_readChanged)
            {
              changed = true;
              break;
            }

            // the program takes its own changes; the project's other
            // programs are built again here, for it to serve or start
            if (_changed.Wait(0))
            {
              Thread.Sleep(150);
              Drain();
              ProjectPrograms.BuildFor(path, configuration, command._format);
            }

            process.WaitForExit(100);
          }
          else if (_changed.Wait(100))
          {
            changed = true;
            break;
          }
        }

        if (changed || _stop.IsCancellationRequested)
        {
          Stop(process);
          if (!_stop.IsCancellationRequested)
          {
            _changed.Release();
          }

          return false;
        }

        if (restart is not null && File.Exists(restart))
        {
          return true;
        }

        if (hot)
        {
          // changes it took while running aren't news
          Drain();
        }

        var exitCode = report is null ? null : command.ShowReport(report, source, path);
        WatchNote(exitCode is null && process.ExitCode == 0
          ? "the program ended; waiting for a change"
          : $"the program ended with exit code {exitCode ?? process.ExitCode}; waiting for a change");
        WaitForChange();
        return false;
      }
      catch (System.ComponentModel.Win32Exception ex)
      {
        ConsoleWriter.Fail($"can't run the program: {ex.Message}");
        WaitForChange();
        return false;
      }
      finally
      {
        if (report is not null)
        {
          File.Delete(report);
        }

        if (restart is not null)
        {
          File.Delete(restart);
        }
      }
    }

    // Watches what comptime code read: a file through its folder, a folder
    // itself; a change counts as a change of the program's sources.
    private void WatchReads(IReadOnlyList<ComptimeRead> reads)
    {
      foreach (var old in _readWatchers)
      {
        old.Dispose();
      }

      _readWatchers.Clear();
      foreach (var read in reads.Where(r => !IsSource(_root, r.Path)))
      {
        var folder = read.IsFolder ? read.Path : Path.GetDirectoryName(read.Path);
        if (folder is null || !Directory.Exists(folder))
        {
          continue;
        }

        var name = read.IsFolder ? null : Path.GetFileName(read.Path);
        try
        {
          var watcher = new FileSystemWatcher(folder)
          {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                           | NotifyFilters.Size,
          };

          void Changed(string file)
          {
            if (name is null || Path.GetFileName(file) == name)
            {
              _lastChange = read.Path;
              _readChanged = true;
              _changed.Release();
            }
          }

          watcher.Changed += (_, e) => Changed(e.FullPath);
          watcher.Created += (_, e) => Changed(e.FullPath);
          watcher.Deleted += (_, e) => Changed(e.FullPath);
          watcher.Renamed += (_, e) =>
          {
            Changed(e.OldFullPath);
            Changed(e.FullPath);
          };
          watcher.EnableRaisingEvents = true;
          _readWatchers.Add(watcher);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
          // a folder it can't watch: changes there need a restart by hand
        }
      }
    }

    private void StopWatching()
    {
      _stop.Cancel();
      _changed.Release();
    }

    private void WaitForChange()
    {
      _changed.Wait();
      _changed.Release();
    }

    // This `fors` running the file on the VM.
    private ProcessStartInfo VmStart()
    {
      var self = Environment.ProcessPath ?? "fors";
      var start = new ProcessStartInfo(self)
      {
        // built already, here
        Environment = { [ProjectPrograms.BuiltVariable] = "1" },
      };
      // run as `dotnet Fors.Cli.dll`: the assembly goes first
      if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
      {
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, $"{typeof(RunCommand).Assembly.GetName().Name}.dll"));
      }

      string[] envFile = command._envFileGiven is { } given ? ["--env-file", given] : [];
      foreach (var argument in (string[])["run", hot ? "--hot-reload" : "--vm", path, .. envFile, "--", .. command._programArguments])
      {
        start.ArgumentList.Add(argument);
      }

      return start;
    }

    private static void Stop(Process process)
    {
      try
      {
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
      }
      catch (InvalidOperationException)
      {
        // it ended on its own meanwhile
      }
    }

    private static bool IsSource(string root, string changed)
    {
      var parts = Path.GetRelativePath(root, changed).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      var name = parts[^1];
      return (name.EndsWith(FileExtensions.Source, StringComparison.Ordinal) || name == "fors.project")
             && !parts.Any(part => part.StartsWith('.') && part.Length > 1) && !parts.SkipLast(1).Any(Skipped.Contains);
    }
  }
}

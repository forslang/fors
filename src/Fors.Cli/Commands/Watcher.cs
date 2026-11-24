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
  // node_modules or hidden folders. A run on the VM is `fors run --vm` as
  // the process.
  private sealed class Watcher(RunCommand command, string path, bool vm, NativeConfiguration configuration)
  {
    private readonly string _root = Path.GetFullPath(Pipeline.ModuleRoot(path));

    private readonly SemaphoreSlim _changed = new(0);

    private readonly CancellationTokenSource _stop = new();

    private string? _lastChange;

    private static readonly HashSet<string> Skipped = ["build", "bin", "obj", "node_modules"];

    public int Run()
    {
      using var watcher = new FileSystemWatcher(_root)
      {
        IncludeSubdirectories = true,
        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                       | NotifyFilters.Size,
      };
      watcher.Changed += (_, e) => Changed(e.FullPath);
      watcher.Created += (_, e) => Changed(e.FullPath);
      watcher.Deleted += (_, e) => Changed(e.FullPath);
      watcher.Renamed += (_, e) => Changed(e.FullPath);
      watcher.EnableRaisingEvents = true;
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

      Note($"watching {ConsoleWriter.FormatPath(_root)} for changes (Ctrl+C to stop)");
      while (!_stop.IsCancellationRequested)
      {
        RunOnce();
        if (_stop.IsCancellationRequested)
        {
          break;
        }

        // a save is often several writes: settle, then take them as one
        Thread.Sleep(150);
        while (_changed.Wait(0))
        {
        }

        if (_stop.IsCancellationRequested)
        {
          break;
        }

        Note($"{ConsoleWriter.FormatPath(_lastChange ?? path)} changed, restarting");
      }

      return ExitCode.Success;
    }

    // Builds and runs the program, until it ends or a file changes.
    private void RunOnce()
    {
      if (!Source.TryRead(path, out var source, out var error))
      {
        ConsoleWriter.Fail(error);
        WaitForChange();
        return;
      }

      string? report = null;
      ProcessStartInfo? start = null;
      if (!vm)
      {
        var built = command.BuildNative(source, path, configuration);
        if (built.Executable is { } executable)
        {
          report = ReportPath();
          start = command.NativeStart(executable, report);
        }
        else if (built.Fallback is { } reason)
        {
          ConsoleWriter.WriteNote($"{reason}, so it runs on the VM");
        }
        else
        {
          WaitForChange();
          return;
        }
      }

      start ??= VmStart();
      try
      {
        using var process = Process.Start(start)!;
        var changed = false;
        while (!process.HasExited)
        {
          if (_changed.Wait(100))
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

          return;
        }

        var exitCode = report is null ? null : command.ShowReport(report, source, path);
        Note(exitCode is null && process.ExitCode == 0
          ? "the program ended; waiting for a change"
          : $"the program ended with exit code {exitCode ?? process.ExitCode}; waiting for a change");
        WaitForChange();
      }
      catch (System.ComponentModel.Win32Exception ex)
      {
        ConsoleWriter.Fail($"can't run the program: {ex.Message}");
        WaitForChange();
      }
      finally
      {
        if (report is not null)
        {
          File.Delete(report);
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
      var start = new ProcessStartInfo(self);
      // run as `dotnet Fors.Cli.dll`: the assembly goes first
      if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
      {
        start.ArgumentList.Add(typeof(RunCommand).Assembly.Location);
      }

      foreach (var argument in (string[])["run", "--vm", path, "--", .. command._programArguments])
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

    private void Changed(string changed)
    {
      var relative = Path.GetRelativePath(_root, changed);
      var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      var name = parts[^1];
      var source = name.EndsWith(FileExtensions.Source, StringComparison.Ordinal) || name == "fors.project";
      if (!source || parts.Any(part => part.StartsWith('.') && part.Length > 1) || parts.SkipLast(1).Any(Skipped.Contains))
      {
        return;
      }

      _lastChange = changed;
      _changed.Release();
    }

    private static void Note(string message)
    {
      Console.ForegroundColor = ConsoleColor.DarkGray;
      Console.Error.WriteLine($"watch: {message}");
      Console.ResetColor();
    }
  }
}

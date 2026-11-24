using System.Diagnostics;
using Fors.Cli;
using System.Text;

namespace Fors.Tests;

// `fors run --watch`: the program runs, and a change to a source file stops
// it, builds it again and runs it again; a change to any other file (data
// the program reads or writes) doesn't; a build error waits for the next
// change.
public sealed class WatchTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-watch-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AChangedSource_RestartsTheProgram(bool vm)
  {
    if (!vm && NativeBuild.Unavailable() is not null)
    {
      return;
    }

    var main = Path.Combine(_folder, "main.fors");
    await File.WriteAllTextAsync(Path.Combine(_folder, "fors.project"), "Project(name: \"w\")");
    await File.WriteAllTextAsync(main, "use std.time.durations\n\"version 1\" >> print\ndurations.seconds(60) >> durations.sleep\n");
    await File.WriteAllTextAsync(Path.Combine(_folder, "data.json"), "{}");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      WorkingDirectory = _folder,
    };
    foreach (var argument in (string[])[cli, "run", "--watch", .. vm ? ["--vm"] : Array.Empty<string>()])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    try
    {
      Assert.Equal("version 1", await NextLine(process));

      // not a source file: no restart
      await File.WriteAllTextAsync(Path.Combine(_folder, "data.json"), "{\"a\": 1}");
      await File.WriteAllTextAsync(main, "\"version 2\" >> printt\n");
      await File.WriteAllTextAsync(main, "use std.time.durations\n\"version 3\" >> print\ndurations.seconds(60) >> durations.sleep\n");
      Assert.Equal("version 3", await NextLine(process));
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  private static async Task<string?> NextLine(Process process)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    return await process.StandardOutput.ReadLineAsync(timeout.Token);
  }
}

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

  // An env file `fors run` reads (see RunEnvironment) restarts the program
  // when it changes, so the new values count.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AnEnvFile_RestartsTheProgramWhenItChanges(bool vm)
  {
    if (!vm && NativeBuild.Unavailable() is not null)
    {
      return;
    }

    var env = Path.Combine(_folder, ".env");
    await File.WriteAllTextAsync(Path.Combine(_folder, "fors.project"), "Project(name: \"w\")");
    await File.WriteAllTextAsync(env, "GREETING=first\n");
    await File.WriteAllTextAsync(Path.Combine(_folder, "main.fors"), """
      use std.env
      use std.time.durations
      env.get("GREETING") ?? "-" >> print
      durations.seconds(60) >> durations.sleep
      """);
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
      Assert.Equal("first", await NextLine(process));
      await File.WriteAllTextAsync(env, "GREETING=second\n");
      Assert.Equal("second", await NextLine(process));
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // A file the program's comptime code read is part of what it is made of:
  // changing it builds the program again, though it isn't a source file.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AFileComptimeCodeRead_RestartsTheProgramWhenItChanges(bool vm)
  {
    if (!vm && NativeBuild.Unavailable() is not null)
    {
      return;
    }

    var main = Path.Combine(_folder, "main.fors");
    var words = Path.Combine(_folder, "words.txt");
    await File.WriteAllTextAsync(Path.Combine(_folder, "fors.project"), "Project(name: \"w\")");
    await File.WriteAllTextAsync(words, "first");
    await File.WriteAllTextAsync(main, """
      use std.io.files
      use std.time.durations
      comptime files.read("words.txt") ?? "" -> text
      text >> print
      durations.seconds(60) >> durations.sleep

      """);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      WorkingDirectory = _folder,
    };
    start.Environment["FORS_CACHE"] = Path.Combine(_folder, "cache");
    foreach (var argument in (string[])[cli, "run", "--watch", .. vm ? ["--vm"] : Array.Empty<string>()])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    try
    {
      Assert.Equal("first", await NextLine(process));
      await File.WriteAllTextAsync(words, "second");
      Assert.Equal("second", await NextLine(process));
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // --hot: a changed function runs in the same run (the count goes on);
  // a change to the top-level code starts it again (the count starts over).
  [Fact]
  public async Task Hot_ReloadsAFunction_AndRestartsForTheRest()
  {
    var main = Path.Combine(_folder, "main.fors");
    await File.WriteAllTextAsync(Path.Combine(_folder, "fors.project"), "Project(name: \"w\")");
    const string program = """
      use std.time.durations
      fn line(n: int): string { "a{n}" }
      0 -> mut i
      while i < 100000 {
        i >> line >> print
        durations.milliseconds(50) >> durations.sleep
        i + 1 => i
      }

      """;
    await File.WriteAllTextAsync(main, program);
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      WorkingDirectory = _folder,
    };
    foreach (var argument in (string[])[typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location, "run", "--hot"])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    try
    {
      Assert.Equal("a0", await NextLine(process));
      Assert.Equal("a1", await NextLine(process));

      await File.WriteAllTextAsync(main, program.Replace("\"a{n}\"", "\"b{n}\""));
      var line = await NextLine(process);
      while (line!.StartsWith('a'))
      {
        line = await NextLine(process);
      }

      Assert.Matches("^b[1-9][0-9]*$", line);

      await File.WriteAllTextAsync(main, program.Replace("\"a{n}\"", "\"b{n}\"").Replace("0 -> mut i", "1000 -> mut i"));
      while (line!.StartsWith('b') && line != "b1000")
      {
        line = await NextLine(process);
      }

      Assert.Equal("b1000", line);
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

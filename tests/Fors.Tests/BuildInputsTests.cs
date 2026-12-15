using System.Diagnostics;
using Fors.Cli;

namespace Fors.Tests;

// A native build keeps what it read (Pipeline.BuildInputs) next to the
// executable, and the next build with all of it unchanged compiles nothing:
// not after a module's text changes, a .fors file is added beside the
// program's, or a file comptime code read changes; never when comptime code
// read the clock, or the build had warnings (shown each time). Skipped
// without clang or cargo.
public sealed class BuildInputsTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-inputs-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Write(string name, string text)
  {
    var path = Path.Combine(_folder, name);
    File.WriteAllText(path, text);
    return path;
  }

  // The build of main.fors, and what its executable prints; null without
  // what native builds need.
  private (bool UpToDate, string Output)? Build()
  {
    if (!LlvmTests.ToolsAreThere())
    {
      return null;
    }

    var main = Path.Combine(_folder, "main.fors");
    var built = NativeBuild.TryBuild(main, File.ReadAllText(main), Path.Combine(_folder, "build", "main"),
      createFolder: true, ErrorFormat.Short, NativeConfiguration.Debug);
    Assert.NotNull(built.Executable);
    using var process = Process.Start(new ProcessStartInfo(built.Executable) { RedirectStandardOutput = true })!;
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (built.UpToDate, output);
  }

  [Fact]
  public void AnUnchangedProgram_IsntBuiltAgain_AChangedModuleIs()
  {
    Write("fors.project", "Project(name: \"inputs\")");
    Write("numbers.fors", "pub fn number(): int { 1 }");
    Write("main.fors", "use numbers\nnumbers.number() >> print");
    if (Build() is not { } first)
    {
      return;
    }

    Assert.Equal((false, "1\n"), first);
    Assert.Equal((true, "1\n"), Build());
    Write("numbers.fors", "pub fn number(): int { 2 }");
    Assert.Equal((false, "2\n"), Build());
    Assert.Equal((true, "2\n"), Build());
  }

  [Fact]
  public void ANewSourceFile_BesideTheProgram_BuildsItAgain()
  {
    Write("main.fors", "1 >> print");
    if (Build() is null)
    {
      return;
    }

    // a new module could be what a `use` finds now; other files can't
    Write("notes.txt", "about the program");
    Assert.True(Build()!.Value.UpToDate);
    Write("other.fors", "pub fn other(): int { 2 }");
    Assert.False(Build()!.Value.UpToDate);
  }

  [Fact]
  public void AFileComptimeCodeRead_BuildsItAgainWhenItChanges()
  {
    var data = Write("data.txt", "one");
    Write("main.fors", $"use std.io.files\ncomptime files.read(\"{data.Replace("\\", "/")}\") ?? \"missing\" -> text\ntext >> print");
    if (Build() is null)
    {
      return;
    }

    Assert.Equal((true, "one\n"), Build());
    File.WriteAllText(data, "two");
    Assert.Equal((false, "two\n"), Build());
  }

  [Fact]
  public void AProgramWhoseComptimeCodeReadTheClock_IsAlwaysBuilt()
  {
    Write("main.fors", "use std.time.timestamps\ncomptime timestamps.now() -> built\n1 >> print");
    if (Build() is null)
    {
      return;
    }

    Assert.False(Build()!.Value.UpToDate);
  }

  [Fact]
  public void AProgramWithWarnings_IsAlwaysBuilt_SoTheyShow()
  {
    Write("main.fors", "1 -> unused\n2 >> print");
    if (Build() is null)
    {
      return;
    }

    Assert.False(Build()!.Value.UpToDate);
  }
}

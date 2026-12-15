using System.Diagnostics;
using System.Text;

namespace Fors.Tests;

// `fors run` setting environment variables from .env files and
// fors.project's run_env (see RunEnvironment), on the VM and natively: the
// real environment wins over the files, which win over fors.project.
public sealed class RunEnvironmentTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-env-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string InFolder(string name) => Path.Combine(_folder, name);

  private const string Program = """
    use std.env
    ["REAL", "FILE", "LATER", "PROJECT"] >> for name { "{name}={env.get(name) ?? "-"}" >> print }
    """;

  private void WriteProject(string fields = "")
  {
    File.WriteAllText(InFolder("fors.project"), $$"""
      Project(
        name: "envs",
        run_env: ["REAL": "project", "FILE": "project", "LATER": "project", "PROJECT": "project"],
        {{fields}}
      )
      """);
    File.WriteAllText(InFolder("main.fors"), Program);
    File.WriteAllText(InFolder(".env"), "REAL=file\nFILE=file\nLATER=file\n");
  }

  private (int ExitCode, string Output, string Errors) Run(bool vm, params string[] arguments)
  {
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
      WorkingDirectory = _folder,
      Environment = { ["REAL"] = "real", ["FORS_CACHE"] = InFolder(".cache") },
    };
    string[] backend = vm ? ["--vm"] : [];
    foreach (var argument in (string[])[typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location, "run", .. backend,
               "--error-format", "short", .. arguments])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var errors = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.ReplaceLineEndings("\n"), errors.Result.ReplaceLineEndings("\n"));
  }

  private static bool Native(bool vm) => vm || LlvmTests.ToolsAreThere();

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void TheRealEnvironment_WinsOverEnvFiles_WhichWinOverTheProject(bool vm)
  {
    if (!Native(vm))
    {
      return;
    }

    WriteProject();
    var (exitCode, output, errors) = Run(vm);
    Assert.True(exitCode == 0, errors);
    Assert.Equal("REAL=real\nFILE=file\nLATER=file\nPROJECT=project\n", output);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void ALaterEnvFile_WinsOverAnEarlierOne_AndAMissingOneIsFine(bool vm)
  {
    if (!Native(vm))
    {
      return;
    }

    WriteProject("env_files: [\".env\", \"missing.env\", \"local/later.env\"],");
    Directory.CreateDirectory(InFolder("local"));
    File.WriteAllText(InFolder("local/later.env"), "LATER=later\n");
    var (exitCode, output, errors) = Run(vm);
    Assert.True(exitCode == 0, errors);
    Assert.Equal("REAL=real\nFILE=file\nLATER=later\nPROJECT=project\n", output);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void EnvFile_ReplacesTheProjectsFiles(bool vm)
  {
    if (!Native(vm))
    {
      return;
    }

    WriteProject();
    File.WriteAllText(InFolder("other.env"), "LATER=other\n");
    var (exitCode, output, errors) = Run(vm, "--env-file", "other.env");
    Assert.True(exitCode == 0, errors);
    Assert.Equal("REAL=real\nFILE=project\nLATER=other\nPROJECT=project\n", output);
  }

  // For the editor's debugger, which starts the built program itself: what
  // the files and the project give, as JSON, the real environment left to
  // the debugger (it passes it on, and it wins).
  [Fact]
  public void PrintEnv_PrintsTheVariables_AsJson_WithoutRunning()
  {
    WriteProject();
    var (exitCode, output, errors) = Run(false, "--print-env");
    Assert.True(exitCode == 0, errors);
    Assert.Equal("{\"REAL\":\"file\",\"FILE\":\"file\",\"LATER\":\"file\",\"PROJECT\":\"project\"}\n", output);
    Assert.False(Directory.Exists(InFolder(".cache")));
  }

  [Fact]
  public void AMissingEnvFileGiven_IsAnError()
  {
    WriteProject();
    var (exitCode, output, errors) = Run(true, "--env-file", "nope.env");
    Assert.Equal(1, exitCode);
    Assert.Equal("", output);
    Assert.Contains("there is no env file at 'nope.env'", errors);
  }

  [Fact]
  public void AMalformedLine_StopsTheRun_AtItsFileAndLine()
  {
    WriteProject();
    File.WriteAllText(InFolder(".env"), "A=1\nnot a line\n");
    var (exitCode, output, errors) = Run(true);
    Assert.Equal(1, exitCode);
    Assert.Equal("", output);
    Assert.Equal(".env:2:1: error: expected '=' after 'not': each line is NAME=value\n", errors);
  }

  [Fact]
  public void WithoutAProject_TheEnvFileNextToTheProgram_IsRead()
  {
    File.WriteAllText(InFolder("main.fors"), Program);
    File.WriteAllText(InFolder(".env"), "FILE=file\n");
    var (exitCode, output, errors) = Run(true, "main.fors");
    Assert.True(exitCode == 0, errors);
    Assert.Equal("REAL=real\nFILE=file\nLATER=-\nPROJECT=-\n", output);
  }

  // A built program sees only its real environment.
  [Fact]
  public void ABuiltProgram_DoesntGetThem()
  {
    if (!LlvmTests.ToolsAreThere())
    {
      return;
    }

    WriteProject();
    var built = new Fors.Cli.Commands.ForsCommand().Parse(["build", InFolder("main.fors")]).Invoke();
    Assert.Equal(0, built);
    var executable = InFolder(Path.Combine("build", "debug", OperatingSystem.IsWindows() ? "envs.exe" : "envs"));
    var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true };
    start.Environment.Remove("REAL");
    using var process = Process.Start(start)!;
    Assert.Equal("REAL=-\nFILE=-\nLATER=-\nPROJECT=-\n", process.StandardOutput.ReadToEnd().ReplaceLineEndings("\n"));
  }

  [Fact]
  public void TheProjectFile_ReadsItsEnvironmentFields()
  {
    var project = Pipeline.ReadProject("""Project(name: "p", env_files: ["a.env", "b.env"], run_env: ["PORT": "8000"])""");
    Assert.Empty(project.Diagnostics);
    Assert.Equal(["a.env", "b.env"], project.EnvFiles);
    Assert.Equal("8000", project.RunEnv["PORT"]);

    var plain = Pipeline.ReadProject("""Project(name: "p")""");
    Assert.Equal([".env"], plain.EnvFiles);
    Assert.Empty(plain.RunEnv);
  }

  [Theory]
  [InlineData("""Project(name: "p", run_env: ["1X": "a"])""",
    "'1X' isn't a variable's name: letters, digits and '_', not starting with a digit")]
  [InlineData("""Project(name: "p", env_files: [""])""", "an env file can't be empty: name a file such as \".env\"")]
  [InlineData("""Project(name: "p", run_env: ["PORT": 8000])""", "expected [string: string], found [string: int]")]
  public void BadEnvironmentFields_AreReported(string source, string message)
  {
    Assert.Equal(message, Assert.Single(Pipeline.ReadProject(source).Diagnostics).Message);
  }
}

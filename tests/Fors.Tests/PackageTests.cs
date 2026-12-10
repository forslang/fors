using System.Diagnostics;
using Fors.Cli;
using Fors.Cli.Commands;

namespace Fors.Tests;

// Packages: dependencies in fors.project, `use pkg.<name>`, fors.lock, and
// fetching from Git (local repositories here, so nothing goes over the
// network). Each test works in a fresh folder, with its own cache.
public sealed class PackageTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-packages-{Guid.NewGuid():N}");

  public PackageTests()
  {
    Directory.CreateDirectory(_folder);
    Packages.CacheOverride = Path.Combine(_folder, "cache");
  }

  public void Dispose()
  {
    Packages.CacheOverride = null;
    foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
    {
      File.SetAttributes(file, FileAttributes.Normal);
    }

    Directory.Delete(_folder, recursive: true);
  }

  private string Write(string name, string source)
  {
    var path = Path.Combine(_folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, source);
    return path;
  }

  private string In(string name) => Path.Combine(_folder, name);

  private static string Runs(string path)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(File.ReadAllText(path), output, path: path);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string path) =>
    Pipeline.Run(File.ReadAllText(path), new StringWriter(), path: path);

  private static ProjectFile Project(string root)
  {
    var project = Pipeline.ReadProject(File.ReadAllText(Path.Combine(root, Pipeline.ProjectFileName)));
    Assert.Empty(project.Diagnostics);
    return project;
  }

  // ---- the project file ----

  [Fact]
  public void TheProjectFile_ListsDependencies()
  {
    var project = Pipeline.ReadProject("""
      Project(
        name: "app",
        lib: "app.fors",
        dependencies: [
          "png": Dependency(git: "https://example.com/png", version: "1.2.0"),
          "util": Dependency(path: "../util"),
        ],
      )
      """);

    Assert.Empty(project.Diagnostics);
    Assert.Equal("app.fors", project.Lib);
    Assert.Equal(
      [new DependencyInfo("png", "https://example.com/png", "1.2.0", null), new DependencyInfo("util", null, null, "../util")],
      project.Dependencies.OrderBy(d => d.Name));
  }

  [Fact]
  public void AProjectWithoutDependencies_HasNone()
  {
    var project = Pipeline.ReadProject("Project(name: \"app\")");
    Assert.Empty(project.Dependencies);
    Assert.Equal("lib.fors", project.Lib);
  }

  [Theory]
  [InlineData("\"my-png\": Dependency(path: \"x\")", "'my-png' can't be a package's name")]
  [InlineData("\"png\": Dependency(path: \"x\", git: \"y\")", "a dependency comes from git or from a path, not both")]
  [InlineData("\"png\": Dependency()", "a dependency needs git: or path:")]
  [InlineData("\"png\": Dependency(git: \"y\")", "a git dependency needs a version")]
  [InlineData("\"png\": Dependency(git: \"y\", version: \"one\")", "'one' isn't a version")]
  [InlineData("\"png\": Dependency(path: \"x\", version: \"1.0.0\")",
    "a path dependency is used as it is, so it takes no version")]
  [InlineData("\"png\": Dependency(path: \"\")", "a dependency's git: or path: can't be empty")]
  public void ABadDependency_IsAnError(string entry, string message)
  {
    var project = Pipeline.ReadProject($"Project(name: \"app\", dependencies: [{entry}])");
    Assert.Equal(message, Assert.Single(project.Diagnostics).Message);
  }

  [Fact]
  public void Versions_OrderByTheirNumbers()
  {
    Assert.Equal(new PackageVersion(1, 2, 0), PackageVersion.Parse("v1.2"));
    Assert.Equal(new PackageVersion(3, 0, 0), PackageVersion.Parse("3"));
    Assert.True(PackageVersion.Parse("1.10.0")!.CompareTo(PackageVersion.Parse("1.9.9")) > 0);
    Assert.Null(PackageVersion.Parse("1.x"));
    Assert.Null(PackageVersion.Parse("1.2.3.4"));
    Assert.Null(PackageVersion.Parse(""));
    Assert.Equal("1.2.0", PackageVersion.Parse("v1.2")!.ToString());
  }

  [Fact]
  public void TheLockFile_ReadsBackWhatWasWritten()
  {
    Pipeline.LockedPackage[] packages =
    [
      new("util", null, null, null, "../util"),
      new("png", "1.2.0", "https://example.com/png", "abc123", null),
    ];

    var text = Pipeline.WriteLock(packages);

    Assert.Equal(packages.OrderBy(p => p.Name), Pipeline.ReadLock(text));
    Assert.StartsWith("# Written by 'fors fetch'", text);
    Assert.Null(Pipeline.ReadLock("[png]\nnonsense\n"));
  }

  // ---- using packages ----

  // A project app/ using the package in png/ by its path, its lock written
  // by hand.
  private string PathPackage()
  {
    Write("png/fors.project", "Project(name: \"png\")\n");
    Write("png/lib.fors", "use crc\npub use crc.{mix}\npub fn checksum(n: int): int { crc.mix(n) + 1 }\n");
    Write("png/crc.fors", "pub fn mix(n: int): int { n * 31 }\n");
    Write("app/fors.project", "Project(name: \"app\", dependencies: [\"png\": Dependency(path: \"../png\")])\n");
    Write("app/fors.lock", "[png]\npath = ../png\n");
    return In("app");
  }

  [Fact]
  public void APackage_IsUsedThroughPkg()
  {
    var app = PathPackage();
    var main = Write("app/main.fors", "use pkg.png\npng.checksum(2) >> print\n");

    Assert.Equal("63\n", Runs(main));
  }

  [Fact]
  public void APackagesModules_AreApartFromTheProjectsOwn()
  {
    PathPackage();
    Write("app/crc.fors", "pub fn mix(_n: int): int { 0 }\n");
    var main = Write("app/main.fors", """
      use pkg.png
      use pkg.png.mix -> theirs
      use crc
      png.checksum(2) >> print
      theirs(3) >> print
      png.mix(3) >> print
      crc.mix(3) >> print
      """);

    Assert.Equal("63\n93\n93\n0\n", Runs(main));
  }

  [Fact]
  public void APackagesOtherModules_CantBeUsedFromOutside()
  {
    PathPackage();
    var main = Write("app/main.fors", "use pkg.png.crc\n");

    var error = Assert.Single(Errors(main));
    Assert.Equal("'pkg.png' has no member 'crc'", error.Message);
    Assert.Equal("only package png's lib file can be used from outside it: use pkg.png, and what it makes pub or passes on with pub use",
      error.Hint);
  }

  [Fact]
  public void APackagesPrivateLibNames_CantBeUsed()
  {
    PathPackage();
    Write("png/lib.fors", "pub fn checksum(n: int): int { n }\nfn helper(): int { 1 }\n");
    var main = Write("app/main.fors", "use pkg.png\npng.helper() >> print\n");

    Assert.Contains(Errors(main), e => e.Message.Contains("helper"));
  }

  [Fact]
  public void APackage_UsesItsOwnPackages()
  {
    Write("mathx/lib.fors", "pub fn triple(n: int): int { n * 3 }\n");
    Write("png/lib.fors", "use pkg.mathx\npub fn checksum(n: int): int { mathx.triple(n) }\n");
    Write("app/fors.project", "Project(name: \"app\")\n");
    Write("app/fors.lock", "[mathx]\npath = ../mathx\n\n[png]\npath = ../png\n");
    var main = Write("app/main.fors", "use pkg.png\npng.checksum(5) >> print\n");

    Assert.Equal("15\n", Runs(main));
  }

  [Fact]
  public void APackagesLib_IsWhatItsProjectFileSays()
  {
    Write("png/fors.project", "Project(name: \"png\", lib: \"png.fors\")\n");
    Write("png/png.fors", "pub fn width(): int { 4 }\n");
    Write("app/fors.project", "Project(name: \"app\")\n");
    Write("app/fors.lock", "[png]\npath = ../png\n");
    var main = Write("app/main.fors", "use pkg.png.{width}\nwidth() >> print\n");

    Assert.Equal("4\n", Runs(main));
  }

  [Fact]
  public void APackagesWarnings_AreNotTheProgramsOwn()
  {
    Write("png/lib.fors", "pub fn width(unused: int): int { 4 }\n");
    Write("app/fors.project", "Project(name: \"app\")\n");
    Write("app/fors.lock", "[png]\npath = ../png\n");
    var main = Write("app/main.fors", "use pkg.png\npng.width(1) >> print\n");

    Assert.Empty(Pipeline.Compile(File.ReadAllText(main), path: main).Warnings);
  }

  [Fact]
  public void AnUnknownPackage_SaysHowToAddIt()
  {
    Write("app/fors.project", "Project(name: \"app\")\n");
    var main = Write("app/main.fors", "use pkg.nope\n");

    var error = Assert.Single(Errors(main));
    Assert.Equal("there is no package 'nope'", error.Message);
    Assert.Equal("add 'nope' to the dependencies in fors.project; fors run and fors fetch fetch it", error.Hint);
  }

  [Fact]
  public void PkgAlone_IsNoModule()
  {
    Write("app/fors.project", "Project(name: \"app\")\n");
    var main = Write("app/main.fors", "use pkg\n");

    Assert.Contains(Errors(main), e => e.Message == "'pkg' isn't a module");
  }

  [Fact]
  public void AMissingModuleOfAPackage_IsNamed()
  {
    PathPackage();
    var main = Write("app/main.fors", "use pkg.png.nothing.here\n");

    var error = Assert.Single(Errors(main));
    Assert.Equal("only package png's lib file can be used from outside it: use pkg.png, and what it makes pub or passes on with pub use",
      error.Hint);
  }

  // A package passing on two of its modules whole, one renamed, and
  // keeping a third to itself.
  private string HttpPackage()
  {
    Write("http/lib.fors", "pub use client\npub use server -> serving\npub fn version(): string { \"1.0\" }\n");
    Write("http/client.fors",
      "use shared\npub struct Request { url: string }\npub fn get(url: string): string { \"GET {url} {shared.tag()}\" }\n");
    Write("http/server.fors", "pub fn start(): string { \"serving\" }\n");
    Write("http/shared.fors", "pub fn tag(): string { \"(shared)\" }\n");
    Write("app/fors.project", "Project(name: \"app\")\n");
    Write("app/fors.lock", "[http]\npath = ../http\n");
    return In("app");
  }

  [Fact]
  public void AModulePassedOnWhole_IsASubmodule()
  {
    HttpPackage();
    var main = Write("app/main.fors", """
      use pkg.http
      use pkg.http.client
      use pkg.http.client.get -> fetch
      use pkg.http.{serving, version}
      http.version() >> print
      http.client.get("a") >> print
      client.get("b") >> print
      fetch("c") >> print
      serving.start() >> print
      http.serving.start() >> print
      version() >> print
      http.client.Request(url: "x").url >> print
      """);

    Assert.Equal("1.0\nGET a (shared)\nGET b (shared)\nGET c (shared)\nserving\nserving\n1.0\nx\n", Runs(main));
    Assert.Empty(Pipeline.Compile(File.ReadAllText(main), path: main).Warnings);
  }

  [Fact]
  public void AModuleNotPassedOn_StaysPrivate()
  {
    HttpPackage();
    var main = Write("app/main.fors", "use pkg.http.shared\n");

    Assert.Equal("'pkg.http' has no member 'shared'", Assert.Single(Errors(main)).Message);
  }

  [Fact]
  public void TheProgramsOwnModules_PassModulesOnToo()
  {
    Write("common.fors", "pub use helpers\npub use deep.inner -> inner\npub fn n(): int { 1 }\n");
    Write("helpers.fors", "pub fn double(x: int): int { x * 2 }\n");
    Write("deep/inner.fors", "pub fn three(): int { 3 }\n");
    var main = Write("main.fors", """
      use common
      use common.helpers.double
      use common.{inner}
      common.helpers.double(common.n()) >> print
      double(5) >> print
      inner.three() >> print
      common.inner.three() >> print
      """);

    Assert.Equal("2\n10\n3\n3\n", Runs(main));
    Assert.Empty(Pipeline.Compile(File.ReadAllText(main), path: main).Warnings);
  }

  [Fact]
  public void AFilePassingOnModules_CompilesOnItsOwn()
  {
    Write("helpers.fors", "pub fn double(x: int): int { x * 2 }\n");
    var lib = Write("lib.fors", "pub use helpers\n");

    var result = Pipeline.Compile(File.ReadAllText(lib), path: lib);

    Assert.Empty(result.Diagnostics);
    Assert.Empty(result.Warnings);
  }

  [Fact]
  public void PassingOnAStandardModuleWhole_IsStillAnError()
  {
    Write("common.fors", "pub use std.strings\n");
    var main = Write("main.fors", "use common\n");

    Assert.Contains(Errors(main), e => e.Message == "'pub use' passes on names, not a whole module");
  }

  // ---- editing the project file ----

  [Theory]
  [InlineData("Project(name: \"app\")\n")]
  [InlineData("Project(name: \"app\", dependencies: [:])\n")]
  [InlineData("Project(\n  name: \"app\",\n  dependencies: [\n    \"a\": Dependency(path: \"a\"),\n  ],\n)\n")]
  [InlineData("Project(\n  name: \"app\",\n  dependencies: [\"a\": Dependency(path: \"a\")],\n)\n")]
  public void AddingADependency_KeepsTheProjectFileValid(string text)
  {
    var edited = PackageCommands.WithDependency(text, "png", "Dependency(path: \"../png\")");

    var project = Pipeline.ReadProject(edited!);
    Assert.Empty(project.Diagnostics);
    Assert.Contains(project.Dependencies, d => d is { Name: "png", Path: "../png" });
    Assert.Equal(text.Contains("\"a\""), project.Dependencies.Any(d => d.Name == "a"));
    Assert.Equal(edited, Pipeline.Format(edited!).Text);
  }

  [Fact]
  public void AOneLineProject_GetsAnArgumentPerLine()
  {
    var edited = PackageCommands.WithDependency("Project(name: \"app\")\n", "png", "Dependency(path: \"../png\")");

    Assert.Equal("""
      Project(
        name: "app",
        dependencies: [
          "png": Dependency(path: "../png"),
        ],
      )

      """.ReplaceLineEndings("\n"), edited);
  }

  [Theory]
  [InlineData("Project(\n  name: \"app\",\n  dependencies: [\n    \"a\": Dependency(path: \"a\"),\n    \"png\": Dependency(path: \"p\"),\n  ],\n)\n",
    "Project(\n  name: \"app\",\n  dependencies: [\n    \"a\": Dependency(path: \"a\"),\n  ],\n)\n")]
  [InlineData("Project(\n  name: \"app\",\n  dependencies: [\n    \"png\": Dependency(path: \"p\"),\n    \"a\": Dependency(path: \"a\"),\n  ],\n)\n",
    "Project(\n  name: \"app\",\n  dependencies: [\n    \"a\": Dependency(path: \"a\"),\n  ],\n)\n")]
  [InlineData("Project(name: \"app\", dependencies: [\"a\": Dependency(path: \"a\"), \"png\": Dependency(path: \"p\")])\n",
    "Project(name: \"app\", dependencies: [\"a\": Dependency(path: \"a\")])\n")]
  [InlineData("Project(name: \"app\", dependencies: [\"png\": Dependency(path: \"p\"), \"a\": Dependency(path: \"a\")])\n",
    "Project(name: \"app\", dependencies: [\"a\": Dependency(path: \"a\")])\n")]
  [InlineData("Project(\n  name: \"app\",\n  dependencies: [\n    \"png\": Dependency(path: \"p\"),\n  ],\n)\n",
    "Project(\n  name: \"app\",\n)\n")]
  [InlineData("Project(name: \"app\", dependencies: [\"png\": Dependency(path: \"p\")])\n",
    "Project(name: \"app\")\n")]
  [InlineData("Project(\n  dependencies: [\"png\": Dependency(path: \"p\")],\n  name: \"app\",\n)\n",
    "Project(\n  name: \"app\",\n)\n")]
  public void RemovingADependency_LeavesTheRestAsWritten(string text, string expected)
  {
    var edited = PackageCommands.WithoutDependency(text, "png");

    Assert.Equal(expected, edited);
    Assert.Empty(Pipeline.ReadProject(edited!).Diagnostics);
  }

  [Fact]
  public void RemovingAnUnknownDependency_ChangesNothing()
  {
    Assert.Null(PackageCommands.WithoutDependency("Project(name: \"app\")\n", "png"));
    var app = App("\"a\": Dependency(path: \"../a\")");
    Assert.Equal(ExitCode.Failure, RemoveCommand.Remove(app, Project(app), ["png"]));
  }

  [Fact]
  public void AVersion_IsChangedInPlace()
  {
    var text = "Project(name: \"app\", dependencies: [\"png\": Dependency(git: \"x\", version: \"1.0.0\")]) # mine\n";

    Assert.Equal(text.Replace("1.0.0", "1.2.0"), PackageCommands.WithVersion(text, "png", "1.2.0"));
    Assert.Null(PackageCommands.WithVersion(text, "other", "1.2.0"));
  }

  // ---- fetching from Git ----

  private static readonly bool HasGit = Probe();

  private static bool Probe()
  {
    try
    {
      return Git(Path.GetTempPath(), "--version").Length > 0;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static string Git(string folder, params string[] arguments)
  {
    var start = new ProcessStartInfo("git")
    {
      WorkingDirectory = folder,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
    };
    foreach (var argument in (string[])
             ["-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "core.autocrlf=false", .. arguments])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEnd();
    process.StandardError.ReadToEnd();
    process.WaitForExit();
    Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed");
    return output;
  }

  // A repository holding the files given, tagged with the version; gives
  // its URL.
  private string Repository(string name, string tag, params (string Name, string Text)[] files)
  {
    var folder = In($"repos/{name}");
    if (!Directory.Exists(Path.Combine(folder, ".git")))
    {
      Directory.CreateDirectory(folder);
      Git(folder, "init", "-q", "-b", "main");
    }

    foreach (var (file, text) in files)
    {
      Write($"repos/{name}/{file}", text);
    }

    Git(folder, "add", "-A");
    Git(folder, "commit", "-q", "-m", tag, "--allow-empty");
    Git(folder, "tag", "-f", tag);
    return new Uri(folder).AbsoluteUri;
  }

  private string App(string dependencies = "")
  {
    Write("app/fors.project", $"Project(name: \"app\"{(dependencies == "" ? "" : $", dependencies: [{dependencies}]")})\n");
    return In("app");
  }

  private static bool Fetch(string root) => Packages.Fetch(root, Project(root), new StringWriter());

  [Fact]
  public void Adding_AGitPackage_FetchesAndLocksIt()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("fors.project", "Project(name: \"fors-png\")\n"),
      ("lib.fors", "pub fn width(): int { 4 }\n"));
    var app = App();

    Assert.Equal(ExitCode.Success, AddCommand.Add(app, Project(app), url, null, null));

    // named after the package's own name, at its latest tag
    var project = Project(app);
    Assert.Equal([new DependencyInfo("fors_png", url, "1.0.0", null)], project.Dependencies);
    var locked = Assert.Single(Pipeline.ReadLock(File.ReadAllText(Path.Combine(app, Pipeline.LockFileName)))!);
    Assert.Equal(("fors_png", "1.0.0", url), (locked.Name, locked.Version, locked.Git));
    Assert.Equal(40, locked.Commit!.Length);
    var main = Write("app/main.fors", "use pkg.fors_png\nfors_png.width() >> print\n");
    Assert.Equal("4\n", Runs(main));
  }

  [Fact]
  public void DeletingDotFors_FetchesTheSameAgain()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 4 }\n"));
    var app = App($"\"png\": Dependency(git: \"{url}\", version: \"1.0.0\")");
    Assert.True(Fetch(app));
    var lockText = File.ReadAllText(Path.Combine(app, Pipeline.LockFileName));
    var main = Write("app/main.fors", "use pkg.png\npng.width() >> print\n");

    Directory.Delete(Path.Combine(app, ".fors"), recursive: true);
    Assert.False(Packages.IsUpToDate(app, Project(app)));
    // what run, build and test do before compiling
    Assert.True(ProjectCheck.TryRead(main, ErrorFormat.Short, out _));

    Assert.True(Packages.IsUpToDate(app, Project(app)));
    Assert.Equal(lockText, File.ReadAllText(Path.Combine(app, Pipeline.LockFileName)));
    Assert.Equal("4\n", Runs(main));
  }

  // A path package asking for a newer version of its own package than the
  // lock holds makes the project fetch again; one asking for a name the
  // project has by path is covered by that path.
  [Fact]
  public void APathPackageAskingForANewerVersion_IsntUpToDate()
  {
    if (!HasGit)
    {
      return;
    }

    var mathx = Repository("mathx", "v0.1.0", ("lib.fors", "pub fn n(): int { 1 }\n"));
    Write("util/fors.project", $"Project(name: \"util\", dependencies: [\"mathx\": Dependency(git: \"{mathx}\", version: \"0.1.0\")])\n");
    Write("util/lib.fors", "use pkg.mathx\npub fn n(): int { mathx.n() }\n");
    Write("local/lib.fors", "pub fn n(): int { 99 }\n");
    var app = App("\"util\": Dependency(path: \"../util\")");
    var main = Write("app/main.fors", "use pkg.util\nutil.n() >> print\n");
    Assert.True(Fetch(app));
    Assert.True(Packages.IsUpToDate(app, Project(app)));
    Assert.Equal("1\n", Runs(main));

    Repository("mathx", "v0.2.0", ("lib.fors", "pub fn n(): int { 2 }\n"));
    Write("util/fors.project", $"Project(name: \"util\", dependencies: [\"mathx\": Dependency(git: \"{mathx}\", version: \"0.2.0\")])\n");
    Assert.False(Packages.IsUpToDate(app, Project(app)));
    Assert.True(ProjectCheck.TryRead(main, ErrorFormat.Short, out _));
    Assert.True(Packages.IsUpToDate(app, Project(app)));
    Assert.Equal("2\n", Runs(main));

    App("\"util\": Dependency(path: \"../util\"), \"mathx\": Dependency(path: \"../local\")");
    Assert.True(Fetch(app));
    Assert.True(Packages.IsUpToDate(app, Project(app)));
    Assert.Equal("99\n", Runs(main));
  }

  [Fact]
  public void Updating_MovesToTheLatestVersion()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 4 }\n"));
    Repository("png", "v1.1.0", ("lib.fors", "pub fn width(): int { 8 }\n"));
    var app = App($"\"png\": Dependency(git: \"{url}\", version: \"1.0.0\")");
    var main = Write("app/main.fors", "use pkg.png\npng.width() >> print\n");
    Assert.True(Fetch(app));
    Assert.Equal("4\n", Runs(main));

    Assert.Equal(ExitCode.Success, UpdateCommand.Update(app, Project(app), []));

    Assert.Equal("1.1.0", Assert.Single(Project(app).Dependencies).Version);
    Assert.Equal("8\n", Runs(main));
  }

  [Fact]
  public void TheHighestVersionAskedFor_Wins()
  {
    if (!HasGit)
    {
      return;
    }

    var mathx = Repository("mathx", "v0.1.0", ("lib.fors", "pub fn n(): int { 1 }\n"));
    Repository("mathx", "v0.2.0", ("lib.fors", "pub fn n(): int { 2 }\n"));
    Repository("mathx", "v0.3.0", ("lib.fors", "pub fn n(): int { 3 }\n"));
    var png = Repository("png", "v1.0.0",
      ("fors.project", $"Project(name: \"png\", dependencies: [\"mathx\": Dependency(git: \"{mathx}\", version: \"0.2.0\")])\n"),
      ("lib.fors", "use pkg.mathx\npub fn n(): int { mathx.n() }\n"));
    var app = App($"\"png\": Dependency(git: \"{png}\", version: \"1.0.0\"), "
                  + $"\"mathx\": Dependency(git: \"{mathx}\", version: \"0.1.0\")");

    Assert.True(Fetch(app));

    var main = Write("app/main.fors", "use pkg.png\npng.n() >> print\n");
    Assert.Equal("2\n", Runs(main));
    Assert.Contains(Pipeline.ReadLock(File.ReadAllText(Path.Combine(app, Pipeline.LockFileName)))!,
      p => p is { Name: "mathx", Version: "0.2.0" });
  }

  [Fact]
  public void TheProjectsOwnPath_WinsOverAPackagesGit()
  {
    if (!HasGit)
    {
      return;
    }

    var mathx = Repository("mathx", "v0.1.0", ("lib.fors", "pub fn n(): int { 1 }\n"));
    var png = Repository("png", "v1.0.0",
      ("fors.project", $"Project(name: \"png\", dependencies: [\"mathx\": Dependency(git: \"{mathx}\", version: \"0.1.0\")])\n"),
      ("lib.fors", "use pkg.mathx\npub fn n(): int { mathx.n() }\n"));
    Write("local/lib.fors", "pub fn n(): int { 99 }\n");
    var app = App($"\"png\": Dependency(git: \"{png}\", version: \"1.0.0\"), "
                  + "\"mathx\": Dependency(path: \"../local\")");

    Assert.True(Fetch(app));

    var main = Write("app/main.fors", "use pkg.png\npng.n() >> print\n");
    Assert.Equal("99\n", Runs(main));
  }

  [Fact]
  public void OnePackageFromTwoRepositories_IsAnError()
  {
    if (!HasGit)
    {
      return;
    }

    var one = Repository("one", "v1.0.0", ("lib.fors", "pub fn n(): int { 1 }\n"));
    var two = Repository("two", "v1.0.0", ("lib.fors", "pub fn n(): int { 2 }\n"));
    var png = Repository("png", "v1.0.0",
      ("fors.project", $"Project(name: \"png\", dependencies: [\"mathx\": Dependency(git: \"{two}\", version: \"1.0.0\")])\n"),
      ("lib.fors", "pub fn n(): int { 0 }\n"));
    var app = App($"\"png\": Dependency(git: \"{png}\", version: \"1.0.0\"), "
                  + $"\"mathx\": Dependency(git: \"{one}\", version: \"1.0.0\")");

    Assert.False(Fetch(app));
    Assert.False(File.Exists(Path.Combine(app, Pipeline.LockFileName)));
  }

  [Fact]
  public void AGitPackagesPathDependency_IsAnError()
  {
    if (!HasGit)
    {
      return;
    }

    var png = Repository("png", "v1.0.0",
      ("fors.project", "Project(name: \"png\", dependencies: [\"x\": Dependency(path: \"../x\")])\n"),
      ("lib.fors", "pub fn n(): int { 0 }\n"));
    var app = App($"\"png\": Dependency(git: \"{png}\", version: \"1.0.0\")");

    Assert.False(Fetch(app));
  }

  [Fact]
  public void AMissingVersion_IsAnError()
  {
    if (!HasGit)
    {
      return;
    }

    var png = Repository("png", "v1.0.0", ("lib.fors", "pub fn n(): int { 0 }\n"));
    var app = App($"\"png\": Dependency(git: \"{png}\", version: \"2.0.0\")");

    Assert.False(Fetch(app));
  }

  [Fact]
  public void ALockedCommit_IsKeptWhenTheTagMoves()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 4 }\n"));
    var app = App($"\"png\": Dependency(git: \"{url}\", version: \"1.0.0\")");
    var main = Write("app/main.fors", "use pkg.png\npng.width() >> print\n");
    Assert.True(Fetch(app));

    // the tag now names another commit: what is cached still counts...
    Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 5 }\n"));
    Directory.Delete(Path.Combine(app, ".fors"), recursive: true);
    Assert.True(Fetch(app));
    Assert.Equal("4\n", Runs(main));

    // ...and without it, fetching refuses rather than take other code
    Directory.Delete(Path.Combine(app, ".fors"), recursive: true);
    foreach (var file in Directory.EnumerateFiles(Packages.CacheOverride!, "*", SearchOption.AllDirectories))
    {
      File.SetAttributes(file, FileAttributes.Normal);
    }

    Directory.Delete(Packages.CacheOverride!, recursive: true);
    Assert.False(Fetch(app));
  }

  [Fact]
  public void Removing_TakesAPackageOutOfEverything()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 4 }\n"));
    Write("util/lib.fors", "pub fn n(): int { 1 }\n");
    var app = App($"\"png\": Dependency(git: \"{url}\", version: \"1.0.0\"), \"util\": Dependency(path: \"../util\")");
    Assert.True(Fetch(app));

    Assert.Equal(ExitCode.Success, RemoveCommand.Remove(app, Project(app), ["png"]));

    Assert.Equal(["util"], Project(app).Dependencies.Select(d => d.Name));
    Assert.False(Directory.Exists(Path.Combine(app, ".fors", "packages", "png")));
    Assert.Equal(["util"], Pipeline.ReadLock(File.ReadAllText(Path.Combine(app, Pipeline.LockFileName)))!.Select(p => p.Name));

    Assert.Equal(ExitCode.Success, RemoveCommand.Remove(app, Project(app), ["util"]));
    Assert.Equal("Project(name: \"app\")\n", File.ReadAllText(Path.Combine(app, Pipeline.ProjectFileName)));
  }

  [Fact]
  public void APackageNothingAsksForAnyMore_IsRemoved()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("png", "v1.0.0", ("lib.fors", "pub fn width(): int { 4 }\n"));
    var app = App($"\"png\": Dependency(git: \"{url}\", version: \"1.0.0\")");
    Assert.True(Fetch(app));
    Assert.True(Directory.Exists(Path.Combine(app, ".fors", "packages", "png")));

    App();
    Assert.True(Fetch(app));

    Assert.False(Directory.Exists(Path.Combine(app, ".fors", "packages", "png")));
    Assert.Empty(Pipeline.ReadLock(File.ReadAllText(Path.Combine(app, Pipeline.LockFileName)))!);
  }

  // ---- templates: fors new --template ----

  // A package holding a template: a project of its own using the package by
  // a path back to it, as a package keeps a template it builds and tests.
  private (string Name, string Text)[] TemplatePackage(string template) =>
  [
    ("fors.project", "Project(name: \"greet\")\n"),
    ("lib.fors", "pub fn hello(name: string): string { \"Hello, {name}!\" }\n"),
    ($"templates/{template}/fors.project",
      "Project(\n  name: \"starter\",\n  dependencies: [\n    \"greet\": Dependency(path: \"../..\"),\n  ],\n)\n"),
    ($"templates/{template}/main.fors", "use pkg.greet\n\"you\" >> greet.hello >> print\n"),
    ($"templates/{template}/fors.lock", "# left behind\n"),
    ($"templates/{template}/build/old.txt", "left behind\n"),
  ];

  [Fact]
  public void ATemplateInAFolder_MakesAProjectUsingTheFolder()
  {
    foreach (var (file, text) in TemplatePackage("app"))
    {
      Write($"greet/{file}", text);
    }

    var made = In("work/mine");
    Assert.Equal(ExitCode.Success, Templates.Make("mine", made, In("greet")));

    var project = Project(made);
    Assert.Equal("mine", project.Name);
    Assert.Equal([new DependencyInfo("greet", null, null, "../../greet")], project.Dependencies);
    Assert.False(File.Exists(Path.Combine(made, Pipeline.LockFileName)));
    Assert.False(Directory.Exists(Path.Combine(made, "build")));
    Assert.Contains("/.fors/", File.ReadAllText(Path.Combine(made, ".gitignore")));

    Assert.True(Fetch(made));
    Assert.Equal("Hello, you!\n", Runs(Path.Combine(made, "main.fors")));
  }

  [Fact]
  public void ATemplateInARepository_UsesItAtItsLatestVersion()
  {
    if (!HasGit)
    {
      return;
    }

    var url = Repository("greet", "v1.0.0", TemplatePackage("web"));
    Repository("greet", "v1.2.0", ("templates/cli/main.fors", "\"cli\" >> print\n"));

    // two templates: one has to be picked
    Assert.Equal(ExitCode.Failure, Templates.Make("mine", In("work/none"), url));
    Assert.False(Directory.Exists(In("work/none")));
    Assert.Equal(ExitCode.Failure, Templates.Make("mine", In("work/none"), url + "#nope"));

    var made = In("work/mine");
    Assert.Equal(ExitCode.Success, Templates.Make("mine", made, url + "#web"));
    Assert.Equal([new DependencyInfo("greet", url, "1.2.0", null)], Project(made).Dependencies);
    Assert.True(Fetch(made));
    Assert.Equal("Hello, you!\n", Runs(Path.Combine(made, "main.fors")));

    // a template without a project file gets one
    var cli = In("work/cli");
    Assert.Equal(ExitCode.Success, Templates.Make("cli_tool", cli, url + "#cli"));
    Assert.Equal("cli_tool", Project(cli).Name);
  }

  [Fact]
  public void ATemplate_NeedsAnEmptyFolder()
  {
    foreach (var (file, text) in TemplatePackage("app"))
    {
      Write($"greet/{file}", text);
    }

    Write("work/taken/notes.txt", "mine\n");
    Assert.Equal(ExitCode.Failure, Templates.Make("taken", In("work/taken"), In("greet")));
    Assert.Equal(ExitCode.Failure, Templates.Make("plain", In("work/plain"), In("work")));
  }
}

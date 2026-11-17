namespace Fors.Tests;

// Where the running program is installed: through a link to its executable
// (fors in a bin folder on the PATH), the folder of the file the link points
// to, where Std and the rest of the build are.
public sealed class InstallationFolderTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-install-{Guid.NewGuid():N}");

  public InstallationFolderTests()
  {
    Directory.CreateDirectory(Path.Combine(_folder, "build"));
    Directory.CreateDirectory(Path.Combine(_folder, "bin"));
    File.WriteAllText(Path.Combine(_folder, "build", "fors.exe"), "");
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private string In(params string[] parts) => Path.Combine([_folder, .. parts]);

  // A link, or null where this system won't make one (Windows without
  // Developer Mode or an administrator).
  private string? Link(string target)
  {
    var link = In("bin", "fors.exe");
    try
    {
      File.CreateSymbolicLink(link, target);
      return link;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  [Fact]
  public void AProgramStartedThroughALink_IsInstalledWhereTheLinkPoints()
  {
    if (Link(In("build", "fors.exe")) is not { } link)
    {
      return;
    }

    var folder = Pipeline.InstallationFolderOf(link, In("bin") + Path.DirectorySeparatorChar);

    Assert.Equal(In("build"), folder);
  }

  [Fact]
  public void AProgramNotLinked_IsInstalledInItsBaseFolder()
  {
    var baseFolder = In("build") + Path.DirectorySeparatorChar;

    Assert.Equal(baseFolder, Pipeline.InstallationFolderOf(In("build", "fors.exe"), baseFolder));
  }

  // Started as `dotnet Fors.Cli.dll`, the process is dotnet, somewhere else,
  // and a link to it says nothing about where Fors is.
  [Fact]
  public void AProgramRunByAnotherExecutable_IsInstalledInItsBaseFolder()
  {
    if (Link(In("build", "fors.exe")) is not { } link)
    {
      return;
    }

    var baseFolder = In("elsewhere") + Path.DirectorySeparatorChar;

    Assert.Equal(baseFolder, Pipeline.InstallationFolderOf(link, baseFolder));
  }

  [Fact]
  public void WithoutAProcessPath_TheBaseFolderIsTheInstallation()
  {
    Assert.Equal(In("bin"), Pipeline.InstallationFolderOf(null, In("bin")));
  }

  [Fact]
  public void TheStandardLibrary_IsInTheInstallationFolder()
  {
    Assert.Equal(Path.Combine(Pipeline.InstallationFolder, "Std"), Pipeline.StandardLibraryFolder);
    Assert.True(Directory.Exists(Pipeline.StandardLibraryFolder));
  }
}

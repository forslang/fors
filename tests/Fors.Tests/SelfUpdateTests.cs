using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Fors.Cli;

namespace Fors.Tests;

// `fors self update` against a release server of its own (an HttpListener
// answering as GitHub's API does) and an installation laid out as the
// install steps lay it out, in a temporary folder: versions in share/, a
// link to fors in bin/, which is the PATH. The installations' fors are
// shell scripts that say their version, so these run where a shell does.
public sealed class SelfUpdateTests : IDisposable
{
  private readonly string _root = Path.Combine(Path.GetTempPath(), $"fors-self-{Guid.NewGuid():N}");
  private readonly HttpListener _server = new();
  private readonly string _address;
  private readonly StringWriter _output = new();

  // What the server answers, by path, and the paths asked for.
  private readonly Dictionary<string, byte[]> _answers = [];
  private readonly List<string> _asked = [];

  public SelfUpdateTests()
  {
    Directory.CreateDirectory(Share);
    Directory.CreateDirectory(Bin);
    var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    var port = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    _address = $"http://127.0.0.1:{port}";
    _server.Prefixes.Add(_address + "/");
    _server.Start();
    _ = Task.Run(Serve);
  }

  public void Dispose()
  {
    _server.Close();
    Directory.Delete(_root, recursive: true);
  }

  private string Share => Path.Combine(_root, "share");

  private string Bin => Path.Combine(_root, "bin");

  private async Task Serve()
  {
    while (_server.IsListening)
    {
      HttpListenerContext context;
      try
      {
        context = await _server.GetContextAsync();
      }
      catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
      {
        return;
      }

      var path = context.Request.Url!.AbsolutePath;
      lock (_asked)
      {
        _asked.Add(path);
      }

      if (_answers.TryGetValue(path, out var body))
      {
        context.Response.StatusCode = 200;
        await context.Response.OutputStream.WriteAsync(body);
      }
      else
      {
        context.Response.StatusCode = 404;
      }

      context.Response.Close();
    }
  }

  // An installation of that version in share/, its fors a script saying
  // the version.
  private string Installed(string version)
  {
    var folder = Path.Combine(Share, $"fors-{version}-linux-x64");
    Directory.CreateDirectory(folder);
    Script(Path.Combine(folder, "fors"), version);
    Script(Path.Combine(folder, "fors-language-server"), version);
    return folder;
  }

  private static void Script(string file, string version)
  {
    File.WriteAllText(file, $"#!/bin/sh\necho {version}\n");
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
  }

  // A release of that version on the server, latest or not, with its
  // archive for linux-x64 and SHA256SUMS (or a wrong sum).
  private void Release(string version, bool latest = true, bool wrongSum = false, bool sums = true)
  {
    var name = $"fors-{version}-linux-x64";
    var staging = Path.Combine(_root, "staging", version);
    Directory.CreateDirectory(Path.Combine(staging, name));
    Script(Path.Combine(staging, name, "fors"), version);
    Script(Path.Combine(staging, name, "fors-language-server"), version);
    using var archive = new MemoryStream();
    using (var gzip = new GZipStream(archive, CompressionLevel.Fastest, leaveOpen: true))
    {
      TarFile.CreateFromDirectory(Path.Combine(staging, name), gzip, includeBaseDirectory: true);
    }

    var bytes = archive.ToArray();
    var sum = wrongSum ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(bytes));
    _answers[$"/download/{name}.tar.gz"] = bytes;
    _answers[$"/download/{version}/SHA256SUMS"] = Encoding.UTF8.GetBytes($"{sum}  {name}.tar.gz\n");
    var sumsAsset = sums
      ? $$""", {"name": "SHA256SUMS", "size": 80, "browser_download_url": "{{_address}}/download/{{version}}/SHA256SUMS"}"""
      : "";
    var json = Encoding.UTF8.GetBytes($$"""
      {"tag_name": "v{{version}}", "assets": [
        {"name": "{{name}}.tar.gz", "size": {{bytes.Length}}, "browser_download_url": "{{_address}}/download/{{name}}.tar.gz"}{{sumsAsset}}
      ]}
      """);
    _answers[$"/releases/tags/v{version}"] = json;
    if (latest)
    {
      _answers["/releases/latest"] = json;
    }
  }

  // a home of its own, so the real one's shell profiles are never read
  private SelfUpdate Updater() => new(new HttpClient(), _address, _output) { Home = Home };

  private string Home => Path.Combine(_root, "home");

  private string LinkTarget(string link) => new FileInfo(link).LinkTarget!;

  [Fact]
  public void TheLatestRelease_IsInstalledBeside_AndTheLinksPointedAtIt()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var old = Installed("0.1.3");
    var current = Installed("0.1.5");
    File.CreateSymbolicLink(Path.Combine(Bin, "fors"), Path.Combine(current, "fors"));
    File.CreateSymbolicLink(Path.Combine(Bin, "fors-language-server"), Path.Combine(current, "fors-language-server"));
    Release("0.2.0");

    var installation = SelfUpdate.InstallationOf(Path.Combine(Bin, "fors"));
    Assert.NotNull(installation);
    Assert.Equal(new Version(0, 1, 5), installation.Version);
    Assert.Equal(0, Updater().Update(installation, null, Bin));

    var installed = Path.Combine(Share, "fors-0.2.0-linux-x64");
    Assert.Equal(Path.Combine(installed, "fors"), LinkTarget(Path.Combine(Bin, "fors")));
    Assert.Equal(Path.Combine(installed, "fors-language-server"), LinkTarget(Path.Combine(Bin, "fors-language-server")));
    // the one replaced stays, the older one goes, and nothing half made is left
    Assert.True(Directory.Exists(current));
    Assert.False(Directory.Exists(old));
    Assert.Equal(["fors-0.1.5-linux-x64", "fors-0.2.0-linux-x64"],
      Directory.EnumerateFileSystemEntries(Share).Select(Path.GetFileName).Order());
    var said = _output.ToString();
    Assert.Contains("installed fors 0.2.0", said);
    Assert.Contains("removed fors 0.1.3", said);
    Assert.Contains("`fors self update 0.1.5` goes back to it", said);

    // and back, from the folder kept, without downloading
    _asked.Clear();
    var updated = SelfUpdate.InstallationOf(Path.Combine(Bin, "fors"))!;
    Assert.Equal(0, Updater().Update(updated, new Version(0, 1, 5), Bin));
    Assert.Equal(Path.Combine(current, "fors"), LinkTarget(Path.Combine(Bin, "fors")));
    Assert.DoesNotContain(_asked, a => a.StartsWith("/download/", StringComparison.Ordinal));
  }

  [Fact]
  public void AnArchiveNotMatchingItsSum_ChangesNothing()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var current = Installed("0.1.5");
    File.CreateSymbolicLink(Path.Combine(Bin, "fors"), Path.Combine(current, "fors"));
    Release("0.2.0", wrongSum: true);

    var installation = SelfUpdate.InstallationOf(Path.Combine(Bin, "fors"))!;
    Assert.Equal(1, Updater().Update(installation, null, Bin));
    Assert.Equal(Path.Combine(current, "fors"), LinkTarget(Path.Combine(Bin, "fors")));
    Assert.Equal(["fors-0.1.5-linux-x64"], Directory.EnumerateFileSystemEntries(Share).Select(Path.GetFileName));
  }

  [Fact]
  public void AReleaseWithoutSums_IsntInstalled()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var current = Installed("0.1.5");
    Release("0.2.0", sums: false);
    Assert.Equal(1, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(current, "fors"))!, null, Bin));
    Assert.Equal(["fors-0.1.5-linux-x64"], Directory.EnumerateFileSystemEntries(Share).Select(Path.GetFileName));
  }

  [Fact]
  public void TheLatestVersion_IsLeftAsItIs()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var current = Installed("0.2.0");
    Release("0.2.0");
    Assert.Equal(0, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(current, "fors"))!, null, Bin));
    Assert.Contains("fors 0.2.0 is installed already", _output.ToString());

    // a newer one than the latest release, too, unless a version is asked for
    var newer = Installed("0.3.0");
    Assert.Equal(0, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(newer, "fors"))!, null, Bin));
    Assert.Contains("fors 0.3.0 is newer than the latest release, 0.2.0", _output.ToString());
  }

  // Without a link on the PATH to it (the folder itself on the PATH), it
  // installs and says what to change.
  [Fact]
  public void WithoutALink_ItSaysWhatToChange()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var current = Installed("0.1.5");
    Release("0.2.0");
    Assert.Equal(0, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(current, "fors"))!, null, current));
    Assert.Contains("No link on the PATH leads to this fors", _output.ToString());
    Assert.True(Directory.Exists(Path.Combine(Share, "fors-0.2.0-linux-x64")));
  }

  // As the macOS install steps leave it: the folder itself on the PATH, in
  // ~/.zprofile. The line naming it is changed, nothing else.
  [Fact]
  public void AProfilePuttingTheFolderOnThePath_IsChanged()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var current = Installed("0.1.5");
    Directory.CreateDirectory(Home);
    var profile = Path.Combine(Home, ".zprofile");
    File.WriteAllText(profile, """
      export EDITOR=vim
      export PATH="$HOME/.local/share/fors-0.1.5-linux-x64:$PATH"
      # fors-0.1.5-linux-x64 is the one before
      export PATH="$HOME/.local/share/fors-0.1.5-linux-x64-old:$PATH"

      """);
    Release("0.2.0");
    Assert.Equal(0, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(current, "fors"))!, null, current));
    Assert.Equal("""
      export EDITOR=vim
      export PATH="$HOME/.local/share/fors-0.2.0-linux-x64:$PATH"
      # fors-0.1.5-linux-x64 is the one before
      export PATH="$HOME/.local/share/fors-0.1.5-linux-x64-old:$PATH"

      """, File.ReadAllText(profile));
    Assert.Contains("terminals opened from now on run it", _output.ToString());
    Assert.DoesNotContain("No link on the PATH", _output.ToString());
  }

  // On Windows, the user's Path is switched as the registry has it, its
  // other entries' variables not filled in: here a Path of the test's own.
  [Fact]
  public void OnWindows_ThePathIsSwitched_AndItsVariablesKept()
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    var older = Installed("0.1.5");
    var current = Installed("0.2.0");
    var key = $@"Software\fors-self-{Guid.NewGuid():N}";
    try
    {
      using var variables = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key);
      variables.SetValue("Path", $@"%USERPROFILE%\bin;{current};C:\other", Microsoft.Win32.RegistryValueKind.ExpandString);
      var updater = new SelfUpdate(new HttpClient(), _address, _output) { Home = Home, UserVariables = key };
      Assert.True(updater.SwitchPath(SelfUpdate.InstallationOf(Path.Combine(current, "fors.exe"))!,
        SelfUpdate.InstallationOf(Path.Combine(older, "fors.exe"))!));

      Assert.Equal($@"%USERPROFILE%\bin;{older};C:\other",
        variables.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames));
      Assert.Equal(Microsoft.Win32.RegistryValueKind.ExpandString, variables.GetValueKind("Path"));
      Assert.Contains("your Path to it", _output.ToString());
    }
    finally
    {
      Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
    }
  }

  [Fact]
  public void ThePath_HasTheNewFolder_WhereItHadTheOldOne()
  {
    var current = SelfUpdate.InstallationOf(Path.Combine(Share, "fors-0.1.6-windows-x64", "fors"))!;
    var target = SelfUpdate.InstallationOf(Path.Combine(Share, "fors-0.1.7-windows-x64", "fors"))!;
    string? Switched(string path) => SelfUpdate.SwitchedPath(path, current, target);

    Assert.Equal($"%A%;{target.Folder};;b", Switched($"%A%;{current.Folder};;b"));
    Assert.Equal(target.Folder, Switched($"\"{current.Folder}{Path.DirectorySeparatorChar}\""));
    Assert.Null(Switched($"%A%;{current.Folder}-old;{target.Folder}"));
    Assert.Null(Switched(""));

    // named through a variable, it still is
    var name = $"FORS_TEST_{Guid.NewGuid():N}";
    Environment.SetEnvironmentVariable(name, Share);
    try
    {
      var separator = Path.DirectorySeparatorChar;
      Assert.Equal($"%{name}%{separator}fors-0.1.7-windows-x64", Switched($"%{name}%{separator}fors-0.1.6-windows-x64"));
    }
    finally
    {
      Environment.SetEnvironmentVariable(name, null);
    }
  }

  [Fact]
  public void Check_SaysWhetherThereIsANewerVersion()
  {
    Release("0.2.0");
    Assert.Equal(0, Updater().Check(new Version(0, 1, 5)));
    Assert.Contains("fors 0.2.0 is out (this is 0.1.5): `fors self update` installs it", _output.ToString());
    Assert.Equal(0, Updater().Check(new Version(0, 2, 0)));
    Assert.Contains("fors 0.2.0 is the latest version", _output.ToString());
  }

  [Fact]
  public void AVersionThatIsntReleased_IsSaidSo()
  {
    var current = Installed("0.1.5");
    Assert.Equal(1, Updater().Update(SelfUpdate.InstallationOf(Path.Combine(current, "fors"))!, new Version(9, 9, 9), Bin));
    Assert.Equal(["fors-0.1.5-linux-x64"], Directory.EnumerateFileSystemEntries(Share).Select(Path.GetFileName));
  }

  // Only a fors in a folder a release unpacks into is an installation.
  [Theory]
  [InlineData("fors-0.1.6-linux-x64", "0.1.6")]
  [InlineData("fors-12.0.3-windows-x64", "12.0.3")]
  [InlineData("publish", null)]
  [InlineData("fors", null)]
  [InlineData("fors-0.1.6-linux-x64-old", null)]
  public void AnInstallation_IsAReleaseFolder(string folder, string? version)
  {
    var installation = SelfUpdate.InstallationOf(Path.Combine(_root, folder, "fors"));
    Assert.Equal(version, installation is null ? null : SelfUpdate.Show(installation.Version));
  }

  [Fact]
  public void Sums_AreReadAsSha256sumWritesThem()
  {
    var sums = SelfUpdate.ParseSums("abc123  fors-0.1.6-linux-x64.tar.gz\ndef456 *fors-0.1.6-windows-x64.zip\n\n");
    Assert.Equal("abc123", sums["fors-0.1.6-linux-x64.tar.gz"]);
    Assert.Equal("def456", sums["fors-0.1.6-windows-x64.zip"]);
  }
}

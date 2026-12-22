using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Fors.Cli;

// `fors self update`: installs another release of fors next to the one
// running, as the install steps lay it out, and switches to it.
//
// A release's archive unpacks into a folder named for its version and
// system (fors-0.1.6-linux-x64), which the install steps put in
// ~/.local/share (macOS and Linux) or %LOCALAPPDATA%\Programs (Windows),
// with a link to fors in ~/.local/bin (Linux), the folder on the PATH in
// ~/.zprofile (macOS), or the folder on the user's Path (Windows). An
// update finds the release on GitHub, downloads its archive and checks it
// against the release's SHA256SUMS, unpacks it beside the running one's
// folder, checks that the new fors runs, then points the links on the PATH
// that lead into the running one's folder at the new one, and the shell
// profiles' PATH lines naming it (on Windows, the user's Path entry). The
// version it replaces stays,
// so going back needs no download; older ones are removed. A fors that
// isn't in such a folder (built from the repository, in the container
// image) is left alone, since it wasn't installed this way.
public sealed partial class SelfUpdate(HttpClient http, string releases, TextWriter output)
{
  // GitHub's API for Fors's releases.
  public const string Releases = "https://api.github.com/repos/forslang/fors";

  private const string SumsName = "SHA256SUMS";

  // This fors's version, without the commit a build from the repository
  // adds (0.1.5+13a0e37…).
  public static Version? OwnVersion =>
    typeof(SelfUpdate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
      is { } version && Version.TryParse(version.Split('+')[0], out var parsed)
      ? parsed
      : null;

  // The system's name in a release's archive, or null for one there is no
  // release for.
  public static string? Platform =>
    (OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(),
      System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) switch
    {
      (true, _, _, System.Runtime.InteropServices.Architecture.X64) => "linux-x64",
      (_, true, _, System.Runtime.InteropServices.Architecture.Arm64) => "macos-arm64",
      (_, _, true, System.Runtime.InteropServices.Architecture.X64) => "windows-x64",
      _ => null,
    };

  public static string FolderName(Version version, string platform) => $"fors-{Show(version)}-{platform}";

  public static string ArchiveName(Version version, string platform) =>
    FolderName(version, platform) + (platform.StartsWith("windows", StringComparison.Ordinal) ? ".zip" : ".tar.gz");

  // 0.1.6, not 0.1.6.0.
  public static string Show(Version version) => version.ToString(version.Build >= 0 ? 3 : 2);

  [GeneratedRegex(@"^fors-(\d+\.\d+\.\d+)-([a-z0-9]+-[a-z0-9]+)$")]
  private static partial Regex InstallFolder();

  // A fors installed from a release archive: its folder, the folder that
  // holds it, its version and its system.
  public sealed record Installation(string Folder, string Parent, Version Version, string Platform)
  {
    public string Executable => Path.Combine(Folder, ExecutableName);
  }

  public static string ExecutableName => OperatingSystem.IsWindows() ? "fors.exe" : "fors";

  // The installation the executable is in, or null when its folder isn't
  // one a release archive unpacks into.
  public static Installation? InstallationOf(string executable)
  {
    string real;
    try
    {
      real = new FileInfo(executable).ResolveLinkTarget(returnFinalTarget: true)?.FullName
             ?? Path.GetFullPath(executable);
    }
    catch (IOException)
    {
      real = Path.GetFullPath(executable);
    }

    var folder = Path.GetDirectoryName(real)!;
    var match = InstallFolder().Match(Path.GetFileName(folder));
    return match.Success && Path.GetDirectoryName(folder) is { } parent
      ? new Installation(folder, parent, Version.Parse(match.Groups[1].Value), match.Groups[2].Value)
      : null;
  }

  // A release: its version, and its files' download addresses and sizes by
  // name.
  public sealed record Release(Version Version, IReadOnlyDictionary<string, (Uri Url, long Size)> Assets);

  // The latest release, or the one of that version; null with why not.
  public Release? Find(Version? wanted, out string error)
  {
    var address = wanted is null ? $"{releases}/releases/latest" : $"{releases}/releases/tags/v{Show(wanted)}";
    try
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, address);
      request.Headers.Accept.ParseAdd("application/vnd.github+json");
      using var response = http.Send(request);
      if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
      {
        error = wanted is null ? "there is no release of fors yet" : $"there is no release of fors {Show(wanted)}";
        return null;
      }

      if (!response.IsSuccessStatusCode)
      {
        error = $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {address}";
        return null;
      }

      using var json = JsonDocument.Parse(response.Content.ReadAsStream());
      var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
      if (!Version.TryParse(tag.TrimStart('v'), out var version))
      {
        error = $"the latest release's tag isn't a version: {tag}";
        return null;
      }

      var assets = new Dictionary<string, (Uri, long)>();
      foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
      {
        if (asset.GetProperty("name").GetString() is { } name
            && Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url))
        {
          assets[name] = (url, asset.TryGetProperty("size", out var size) ? size.GetInt64() : 0);
        }
      }

      error = "";
      return new Release(version, assets);
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException
                                        or KeyNotFoundException or InvalidOperationException)
    {
      error = $"can't ask GitHub for fors's releases: {exception.Message}";
      return null;
    }
  }

  // `fors self update --check`: whether there is a newer release.
  public int Check(Version current)
  {
    if (Find(null, out var error) is not { } latest)
    {
      return ConsoleWriter.Fail(error);
    }

    output.WriteLine(latest.Version > current
      ? $"fors {Show(latest.Version)} is out (this is {Show(current)}): `fors self update` installs it"
      : $"fors {Show(current)} is the latest version");
    return ExitCode.Success;
  }

  // Installs the latest release (or the one wanted) beside `current` and
  // switches to it. `path` is the PATH to look for links in.
  public int Update(Installation current, Version? wanted, string path)
  {
    if (wanted == current.Version)
    {
      output.WriteLine($"fors {Show(current.Version)} is installed already");
      return ExitCode.Success;
    }

    // a version asked for that an earlier update kept beside this one is
    // used as it is, without asking GitHub
    Installation At(Version version) =>
      current with { Folder = Path.Combine(current.Parent, FolderName(version, current.Platform)), Version = version };
    var kept = wanted is not null && Runs(At(wanted));
    Release? release = null;
    if (!kept)
    {
      if (Find(wanted, out var error) is not { } found)
      {
        return ConsoleWriter.Fail(error);
      }

      release = found;
      if (found.Version == current.Version)
      {
        output.WriteLine($"fors {Show(current.Version)} is installed already");
        return ExitCode.Success;
      }

      if (wanted is null && found.Version < current.Version)
      {
        output.WriteLine($"fors {Show(current.Version)} is newer than the latest release, {Show(found.Version)}");
        return ExitCode.Success;
      }

      kept = Runs(At(found.Version));
    }

    var target = At(release?.Version ?? wanted!);
    if (kept)
    {
      ConsoleWriter.WriteStatus(output, "using",
        $"fors {Show(target.Version)}, kept in {ConsoleWriter.FormatPath(target.Folder)}");
    }
    else
    {
      if (Download(release!, current) is { } failed)
      {
        return ConsoleWriter.Fail(failed);
      }

      if (!Runs(target))
      {
        return ConsoleWriter.Fail(
          $"the fors {Show(target.Version)} unpacked in {ConsoleWriter.FormatPath(target.Folder)} doesn't run here");
      }

      ConsoleWriter.WriteStatus(output, "installed",
        $"fors {Show(target.Version)} in {ConsoleWriter.FormatPath(target.Folder)}");
    }

    var switched = OperatingSystem.IsWindows() ? SwitchPath(current, target) : SwitchLinks(current, target, path);
    if (!switched)
    {
      return ExitCode.Failure;
    }

    RemoveOlder(current, target);
    return ExitCode.Success;
  }

  // Downloads the release's archive for the installation's system, checks
  // it and unpacks it beside it; why not, or null.
  private string? Download(Release release, Installation current)
  {
    var name = ArchiveName(release.Version, current.Platform);
    if (!release.Assets.TryGetValue(name, out var archive))
    {
      return $"fors {Show(release.Version)} has no release for {current.Platform}";
    }

    if (!release.Assets.TryGetValue(SumsName, out var sums))
    {
      return $"fors {Show(release.Version)}'s release has no {SumsName} to check its archive against: "
             + "download it from https://github.com/forslang/fors/releases";
    }

    var working = Path.Combine(current.Parent, $".fors-update-{Environment.ProcessId}");
    try
    {
      Directory.CreateDirectory(working);
      ConsoleWriter.WriteStatus(output, "downloading",
        $"fors {Show(release.Version)} ({archive.Size / (1024.0 * 1024.0):F1} MB)");
      var downloaded = Path.Combine(working, name);
      using (var file = File.Create(downloaded))
      using (var stream = http.GetStreamAsync(archive.Url).GetAwaiter().GetResult())
      {
        stream.CopyTo(file);
      }

      var expected = ParseSums(http.GetStringAsync(sums.Url).GetAwaiter().GetResult()).GetValueOrDefault(name);
      string actual;
      using (var file = File.OpenRead(downloaded))
      {
        actual = Convert.ToHexStringLower(SHA256.HashData(file));
      }

      if (expected is null)
      {
        return $"fors {Show(release.Version)}'s {SumsName} doesn't list {name}";
      }

      if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
      {
        return $"the downloaded {name} isn't what {SumsName} says it is (its SHA-256 is {actual}): try again";
      }

      var unpacked = Path.Combine(working, "unpacked");
      Directory.CreateDirectory(unpacked);
      using (var file = File.OpenRead(downloaded))
      {
        if (name.EndsWith(".zip", StringComparison.Ordinal))
        {
          ZipFile.ExtractToDirectory(file, unpacked);
        }
        else
        {
          using var gzip = new GZipStream(file, CompressionMode.Decompress);
          TarFile.ExtractToDirectory(gzip, unpacked, overwriteFiles: false);
        }
      }

      var inside = Path.Combine(unpacked, FolderName(release.Version, current.Platform));
      if (!Directory.Exists(inside))
      {
        return $"{name} doesn't hold a folder {FolderName(release.Version, current.Platform)}";
      }

      // a folder of that name that doesn't run (an earlier update stopped
      // halfway) is replaced
      var folder = Path.Combine(current.Parent, FolderName(release.Version, current.Platform));
      if (Directory.Exists(folder))
      {
        Directory.Delete(folder, recursive: true);
      }

      Directory.Move(inside, folder);
      return null;
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException
                                        or UnauthorizedAccessException or InvalidDataException)
    {
      return $"can't install fors {Show(release.Version)}: {exception.Message}";
    }
    finally
    {
      try
      {
        if (Directory.Exists(working))
        {
          Directory.Delete(working, recursive: true);
        }
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      {
        // left for the next update to try
      }
    }
  }

  // SHA256SUMS as sha256sum writes it: `<hash>  <name>` a line.
  public static Dictionary<string, string> ParseSums(string text)
  {
    var sums = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
      if (parts.Length == 2)
      {
        sums[parts[1].TrimStart('*')] = parts[0];
      }
    }

    return sums;
  }

  // Whether the installation's fors runs here and says it is its version.
  private static bool Runs(Installation installation)
  {
    if (!File.Exists(installation.Executable))
    {
      return false;
    }

    try
    {
      using var process = Process.Start(new ProcessStartInfo(installation.Executable, "--version")
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
      })!;
      var said = process.StandardOutput.ReadToEnd();
      process.StandardError.ReadToEnd();
      if (!process.WaitForExit(30_000))
      {
        process.Kill();
        return false;
      }

      return process.ExitCode == 0 && said.Trim().Split('+')[0] == Show(installation.Version);
    }
    catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
    {
      return false;
    }
  }

  // The links on the PATH that lead into current's folder (fors, and
  // fors-language-server when it is linked too), pointed into target's.
  private bool SwitchLinks(Installation current, Installation target, string path)
  {
    var switched = 0;
    foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Distinct())
    {
      foreach (var name in new[] { "fors", "fors-language-server" })
      {
        var link = Path.Combine(folder, name);
        FileSystemInfo? leadsTo;
        try
        {
          var info = new FileInfo(link);
          if (info.LinkTarget is null)
          {
            continue;
          }

          leadsTo = info.ResolveLinkTarget(returnFinalTarget: true);
        }
        catch (IOException)
        {
          continue;
        }

        if (leadsTo is null || Path.GetDirectoryName(leadsTo.FullName) != current.Folder)
        {
          continue;
        }

        var replacement = Path.Combine(target.Folder, Path.GetFileName(leadsTo.FullName));
        if (!File.Exists(replacement))
        {
          continue;
        }

        // made beside it, then moved over it, so there is always a link
        var made = $"{link}.fors-update-{Environment.ProcessId}";
        try
        {
          File.Delete(made);
          File.CreateSymbolicLink(made, replacement);
          File.Move(made, link, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
          ConsoleWriter.Fail($"can't point {ConsoleWriter.FormatPath(link)} at fors {Show(target.Version)}: "
                             + exception.Message);
          return false;
        }

        ConsoleWriter.WriteStatus(output, "linked", $"{ConsoleWriter.FormatPath(link)} to it");
        switched++;
      }
    }

    switched += SwitchProfiles(current, target);
    if (switched == 0)
    {
      output.WriteLine($"No link on the PATH leads to this fors, so put {ConsoleWriter.FormatPath(target.Folder)} on "
                       + $"your PATH in place of {ConsoleWriter.FormatPath(current.Folder)}.");
      return true;
    }

    output.WriteLine($"fors {Show(current.Version)} stays in {ConsoleWriter.FormatPath(current.Folder)}: "
                     + $"`fors self update {Show(current.Version)}` goes back to it.");
    return true;
  }

  // The home folder, whose shell profiles SwitchProfiles changes.
  public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

  private static readonly string[] Profiles =
    [".zprofile", ".zshrc", ".bash_profile", ".bashrc", ".profile", Path.Combine(".config", "fish", "config.fish")];

  // The lines of the shell's profiles that put current's folder itself on
  // the PATH (as the macOS install steps do, in ~/.zprofile), changed to
  // name target's; how many files were changed. Only a line naming the
  // folder and PATH is touched.
  private int SwitchProfiles(Installation current, Installation target)
  {
    var old = "/" + Path.GetFileName(current.Folder);
    var changed = 0;
    foreach (var profile in Profiles.Select(p => Path.Combine(Home, p)))
    {
      try
      {
        if (!File.Exists(profile))
        {
          continue;
        }

        var lines = File.ReadAllText(profile).Split('\n');
        var found = false;
        for (var i = 0; i < lines.Length; i++)
        {
          if (lines[i].Contains("PATH", StringComparison.Ordinal) && NamesFolder(lines[i], old))
          {
            lines[i] = lines[i].Replace(old, "/" + Path.GetFileName(target.Folder), StringComparison.Ordinal);
            found = true;
          }
        }

        if (!found)
        {
          continue;
        }

        // written beside it, then moved over it
        var made = $"{profile}.fors-update-{Environment.ProcessId}";
        File.WriteAllText(made, string.Join('\n', lines));
        if (!OperatingSystem.IsWindows())
        {
          File.SetUnixFileMode(made, File.GetUnixFileMode(profile));
        }

        File.Move(made, profile, overwrite: true);
        ConsoleWriter.WriteStatus(output, "changed",
          $"{ConsoleWriter.FormatPath(profile)} to it: terminals opened from now on run it");
        changed++;
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      {
        ConsoleWriter.WriteNote($"can't change {ConsoleWriter.FormatPath(profile)}: {exception.Message}");
      }
    }

    return changed;
  }

  // Whether the line names the folder (`/fors-0.1.5-macos-arm64`, ending
  // there or at a separator), not one whose name merely starts so.
  private static bool NamesFolder(string line, string folder)
  {
    for (var at = line.IndexOf(folder, StringComparison.Ordinal); at >= 0;
         at = line.IndexOf(folder, at + 1, StringComparison.Ordinal))
    {
      var end = at + folder.Length;
      if (end == line.Length || line[end] is '/' or ':' or '"' or '\'' or ' ' or '\r')
      {
        return true;
      }
    }

    return false;
  }

  // Where the user's variables are in the registry, under
  // HKEY_CURRENT_USER.
  public string UserVariables { get; init; } = "Environment";

  // On Windows, current's folder in the user's Path replaced by target's.
  // The registry's own value is read and written: Environment's gives
  // entries such as %USERPROFILE%\bin with the variables filled in, and
  // would write them back so.
  [SupportedOSPlatform("windows")]
  public bool SwitchPath(Installation current, Installation target)
  {
    using var variables = Registry.CurrentUser.OpenSubKey(UserVariables, writable: true);
    var before = variables?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    if (variables is null || SwitchedPath(before, current, target) is not { } after)
    {
      output.WriteLine($"Your Path doesn't name {ConsoleWriter.FormatPath(current.Folder)}, so put "
                       + $"{ConsoleWriter.FormatPath(target.Folder)} on it in its place.");
      return true;
    }

    variables.SetValue("Path", after, variables.GetValueKind("Path"));
    // tells the programs running that the variables changed, as setting one
    // does, so terminals they open have the new Path (this one isn't there)
    Environment.SetEnvironmentVariable("FORS_SELF_UPDATE", null, EnvironmentVariableTarget.User);
    ConsoleWriter.WriteStatus(output, "changed", "your Path to it: terminals opened from now on run it");
    output.WriteLine($"fors {Show(current.Version)} stays in {ConsoleWriter.FormatPath(current.Folder)}: "
                     + $"`fors self update {Show(current.Version)}` goes back to it.");
    return true;
  }

  // The Path with target's folder in place of current's, every other entry
  // as it was, or null when none names current's. One that names it through
  // a variable (%LOCALAPPDATA%\Programs\fors-0.1.6-windows-x64) still does.
  public static string? SwitchedPath(string path, Installation current, Installation target)
  {
    var entries = path.Split(';');
    var found = false;
    for (var i = 0; i < entries.Length; i++)
    {
      var entry = Path.TrimEndingDirectorySeparator(entries[i].Trim().Trim('"'));
      if (string.Equals(Environment.ExpandEnvironmentVariables(entry), current.Folder, StringComparison.OrdinalIgnoreCase))
      {
        var name = Path.GetFileName(current.Folder);
        entries[i] = entry.EndsWith(name, StringComparison.OrdinalIgnoreCase)
          ? entry[..^name.Length] + Path.GetFileName(target.Folder)
          : target.Folder;
        found = true;
      }
    }

    return found ? string.Join(';', entries) : null;
  }

  // The other versions beside the two, removed: only the one replaced is
  // kept.
  private void RemoveOlder(Installation current, Installation target)
  {
    foreach (var folder in Directory.EnumerateDirectories(current.Parent))
    {
      var match = InstallFolder().Match(Path.GetFileName(folder));
      if (!match.Success || match.Groups[2].Value != current.Platform
                         || folder == current.Folder || folder == target.Folder
                         || !File.Exists(Path.Combine(folder, ExecutableName)))
      {
        continue;
      }

      try
      {
        Directory.Delete(folder, recursive: true);
        ConsoleWriter.WriteStatus(output, "removed", $"fors {match.Groups[1].Value}");
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      {
        // still in use (a language server running from it): the next update
        // removes it
      }
    }
  }
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Fors.Cli;

// Fetching a project's packages. Each dependency in fors.project is a Git
// repository at a version (a tag, `1.0.0` or `v1.0.0`) or a folder on this
// computer; a package's own dependencies count too. When several ask for
// one package, the highest version wins (Go's minimal version selection:
// never newer than something asks for), and a path dependency of the
// project itself wins over everything, so a package can be worked on in
// place. What was chosen is written to fors.lock, with each Git package's
// commit, and later fetches use exactly that until `fors update`. Git
// packages are cloned once into Fors's cache and copied from there into
// the project's .fors/packages/<name>.
public static class Packages
{
  private const string Marker = ".fors-commit";

  // A package as chosen: from Git (url, version, the tag it was found as,
  // its commit) or a path (its folder), with its project file read.
  private sealed record Pick(string Name, string? Git, PackageVersion? Version, string? VersionText, string? Commit,
    string Folder, ProjectFile Project, string WantedBy);

  public sealed class FetchError(string message) : Exception(message);

  // Whether everything the project needs is fetched as fors.lock says,
  // looking only at files (no network).
  public static bool IsUpToDate(string root, ProjectFile project)
  {
    if (ReadLock(root) is not { } locked)
    {
      return project.Dependencies.Count == 0;
    }

    var byName = locked.ToDictionary(p => p.Name);
    foreach (var dependency in project.Dependencies)
    {
      if (!byName.TryGetValue(dependency.Name, out var entry) || !Matches(root, root, dependency, entry))
      {
        return false;
      }
    }

    foreach (var entry in locked)
    {
      if (entry.Path is { } path)
      {
        // a path package's own dependencies may have changed since
        var folder = Path.GetFullPath(Path.Combine(root, path));
        if (!Directory.Exists(folder) || ReadPackageProject(folder) is not { } own
                                      || own.Dependencies.Any(d => !Covered(d, folder)))
        {
          return false;
        }
      }
      else if (ReadMarker(Path.Combine(Pipeline.PackagesFolder(root), entry.Name)) != entry.Commit)
      {
        return false;
      }
    }

    return true;

    // the lock holds what a path package asks for: as new a version, or the
    // project's own path for that name, which wins over anything
    bool Covered(DependencyInfo dependency, string folder) =>
      byName.TryGetValue(dependency.Name, out var entry)
      && (Matches(root, folder, dependency, entry)
          || entry.Path is not null && project.Dependencies.Any(d => d.Name == dependency.Name && d.Path is not null));
  }

  // Fetches what the project needs, as fors.lock says where it can.
  // Reports to `status` (stderr from run, build and test). False after
  // saying why when it can't.
  public static bool Fetch(string root, ProjectFile project, TextWriter status)
  {
    var watch = Stopwatch.StartNew();
    try
    {
      var locked = ReadLock(root)?.ToDictionary(p => p.Name) ?? [];
      var picks = Resolve(root, project, locked, status);
      foreach (var gone in locked.Keys.Where(n => !picks.ContainsKey(n)).Order(StringComparer.Ordinal))
      {
        ConsoleWriter.WriteStatus(status, "removed", gone);
      }

      Prune(root, picks);
      var lockText = Pipeline.WriteLock(picks.Values.Select(p => new Pipeline.LockedPackage(p.Name,
        p.VersionText, p.Git, p.Commit, p.Git is null ? Path.GetRelativePath(root, p.Folder) : null)));
      var lockFile = Path.Combine(root, Pipeline.LockFileName);
      if (!File.Exists(lockFile) || File.ReadAllText(lockFile) != lockText)
      {
        File.WriteAllText(lockFile, lockText);
      }

      WriteDone(status, root, picks.Values, watch.Elapsed);
      return true;
    }
    catch (FetchError error)
    {
      ConsoleWriter.Fail(error.Message);
      return false;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't fetch the packages: {error.Message}");
      return false;
    }
  }

  // The versions to use: the project's own dependencies, then each chosen
  // package's, again until nothing changes; a version only ever goes up,
  // so it ends.
  private static Dictionary<string, Pick> Resolve(string root, ProjectFile project,
    Dictionary<string, Pipeline.LockedPackage> locked, TextWriter status)
  {
    var picks = new Dictionary<string, Pick>();
    for (var changed = true; changed;)
    {
      changed = false;
      var wants = new List<(DependencyInfo Dependency, string From, string By)>();
      wants.AddRange(project.Dependencies.Select(d => (d, root, "this project")));
      foreach (var pick in picks.Values)
      {
        foreach (var dependency in pick.Project.Dependencies)
        {
          if (pick.Git is not null && dependency.Path is not null)
          {
            throw new FetchError($"package {pick.Name} uses '{dependency.Name}' from a path, "
                                 + "which only works on the computer it was made on");
          }

          wants.Add((dependency, pick.Folder, $"package {pick.Name}"));
        }
      }

      foreach (var group in wants.GroupBy(w => w.Dependency.Name))
      {
        var chosen = Choose(root, group.ToList());
        if (picks.TryGetValue(group.Key, out var current) && Same(current, chosen))
        {
          continue;
        }

        picks[group.Key] = Materialize(root, group.Key, chosen, locked.GetValueOrDefault(group.Key), status);
        changed = true;
      }

      // a package nothing asks for any more (a version that asked for it
      // was replaced)
      foreach (var name in picks.Keys.Where(n => wants.All(w => w.Dependency.Name != n)).ToList())
      {
        picks.Remove(name);
        changed = true;
      }
    }

    return picks;
  }

  private sealed record Choice(string? Git, PackageVersion? Version, string? VersionText, string? Folder, string By);

  // From all that ask for one package: the project's own path if it gives
  // one, else one Git repository at the highest version asked for.
  private static Choice Choose(string root, List<(DependencyInfo Dependency, string From, string By)> wants)
  {
    var name = wants[0].Dependency.Name;
    if (wants.FirstOrDefault(w => w.From == root && w.Dependency.Path is not null) is { Dependency: { } own } mine)
    {
      return new Choice(null, null, null, Path.GetFullPath(Path.Combine(root, own.Path!)), mine.By);
    }

    var paths = wants.Where(w => w.Dependency.Path is not null).ToList();
    var gits = wants.Where(w => w.Dependency.Git is not null).ToList();
    if (paths.Count > 0)
    {
      var folders = paths.Select(p => Path.GetFullPath(Path.Combine(p.From, p.Dependency.Path!))).Distinct().ToList();
      if (folders.Count > 1 || gits.Count > 0)
      {
        throw new FetchError($"{paths[0].By} and {(gits.Count > 0 ? gits[0].By : paths[1].By)} "
                             + $"want package {name} from different places");
      }

      return new Choice(null, null, null, folders[0], paths[0].By);
    }

    var urls = gits.Select(g => NormalUrl(g.Dependency.Git!)).Distinct().ToList();
    if (urls.Count > 1)
    {
      var other = gits.First(g => NormalUrl(g.Dependency.Git!) != NormalUrl(gits[0].Dependency.Git!));
      throw new FetchError($"{gits[0].By} and {other.By} want package {name} from different repositories: "
                           + $"{gits[0].Dependency.Git} and {other.Dependency.Git}");
    }

    var highest = gits.MaxBy(g => PackageVersion.Parse(g.Dependency.Version!))!;
    return new Choice(gits[0].Dependency.Git!, PackageVersion.Parse(highest.Dependency.Version!),
      PackageVersion.Parse(highest.Dependency.Version!)!.ToString(), null, highest.By);
  }

  private static bool Same(Pick pick, Choice choice) =>
    choice.Git is null
      ? pick.Git is null && string.Equals(pick.Folder, choice.Folder, StringComparison.Ordinal)
      : pick.Git is not null && NormalUrl(pick.Git) == NormalUrl(choice.Git) && pick.Version == choice.Version;

  // Makes a chosen package's files ready: a path package where it is, a
  // Git one copied into .fors/packages from the cache, cloned when needed.
  private static Pick Materialize(string root, string name, Choice choice, Pipeline.LockedPackage? locked,
    TextWriter status)
  {
    if (choice.Git is null)
    {
      var folder = choice.Folder!;
      if (!Directory.Exists(folder))
      {
        throw new FetchError($"package {name}: there is no folder {ConsoleWriter.FormatPath(folder)}");
      }

      return new Pick(name, null, null, null, null, folder, ReadOrFail(folder, name), choice.By);
    }

    var destination = Path.Combine(Pipeline.PackagesFolder(root), name);
    var commit = locked is { Git: { } lockedGit, Commit: { } lockedCommit }
                 && NormalUrl(lockedGit) == NormalUrl(choice.Git)
                 && PackageVersion.Parse(locked.Version ?? "") == choice.Version
      ? lockedCommit
      : null;

    if (commit is null || ReadMarker(destination) != commit)
    {
      if (commit is null || !Directory.Exists(CacheFolder(choice.Git, commit)))
      {
        commit = Clone(name, choice.Git, choice.Version!, commit, status);
      }

      Copy(CacheFolder(choice.Git, commit), destination);
      File.WriteAllText(Path.Combine(destination, Marker), commit);
    }

    return new Pick(name, choice.Git, choice.Version, choice.VersionText, commit, destination,
      ReadOrFail(destination, name), choice.By);
  }

  // Finds the version's tag in the repository and clones it into the
  // cache; gives its commit. With `expected`, the tag must still be that
  // commit (fors.lock's).
  private static string Clone(string? name, string url, PackageVersion version, string? expected, TextWriter status)
  {
    var tags = Git(["ls-remote", "--tags", url], $"can't reach {url}");
    var found = new Dictionary<string, string>();
    foreach (var line in tags.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
      var parts = line.Trim().Split('\t');
      if (parts.Length == 2 && parts[1].StartsWith("refs/tags/", StringComparison.Ordinal))
      {
        var tag = parts[1]["refs/tags/".Length..];
        // an annotated tag's own line, then its commit's, as `tag^{}`
        if (tag.EndsWith("^{}", StringComparison.Ordinal))
        {
          found[tag[..^3]] = parts[0];
        }
        else
        {
          found.TryAdd(tag, parts[0]);
        }
      }
    }

    var match = found.Keys.Where(t => PackageVersion.Parse(t) == version)
      .OrderBy(t => t == version.ToString() || t == $"v{version}" ? 0 : 1).FirstOrDefault();
    if (match is null)
    {
      var known = found.Keys.Select(PackageVersion.Parse).OfType<PackageVersion>().OrderDescending().Take(5).ToList();
      throw new FetchError($"{url} has no version {version}"
                           + (known.Count > 0 ? $" (its latest: {string.Join(", ", known)})" : " (it has no version tags)"));
    }

    var commit = found[match];
    if (expected is not null && commit != expected)
    {
      throw new FetchError($"package {name ?? url}: tag {match} has moved since {Pipeline.LockFileName} was written "
                           + $"(it was {expected[..Math.Min(12, expected.Length)]}, it is {commit[..Math.Min(12, commit.Length)]}); "
                           + $"'fors update {name}' takes the new one");
    }

    var cache = CacheFolder(url, commit);
    if (!Directory.Exists(cache))
    {
      ConsoleWriter.WriteStatus(status, "fetching", name is null ? $"{version} from {url}" : $"{name} {version} from {url}");
      var temporary = cache + ".partial";
      if (Directory.Exists(temporary))
      {
        DeleteFolder(temporary);
      }

      Git(["clone", "--quiet", "--depth", "1", "--branch", match, "--", url, temporary],
        $"can't clone {url} at {match}");
      DeleteFolder(Path.Combine(temporary, ".git"));
      Directory.Move(temporary, cache);
    }

    return commit;
  }

  // For `fors add` with a repository: its version (the one given, or its
  // latest tag) and the name its project file gives it, read from a clone
  // in the cache, so adding it leaves nothing to fetch again.
  public static (PackageVersion Version, string? Name) Probe(string url, PackageVersion? version, TextWriter status)
  {
    version ??= LatestVersion(url)
                ?? throw new FetchError($"{url} has no version tags (such as v1.0.0); give one with --version");
    // named by the repository until its project file says otherwise
    var commit = Clone(NameFromUrl(url), url, version, null, status);
    var name = ReadPackageProject(CacheFolder(url, commit))?.Name?.Replace('-', '_');
    return (version, name is not null && Pipeline.IsPackageName(name) ? name : null);
  }

  // A repository at its latest version tag, cloned into the cache: the
  // folder holding it and the version. For `fors new --template`.
  public static (string Folder, PackageVersion Version) Checkout(string url, TextWriter status)
  {
    var version = LatestVersion(url)
                  ?? throw new FetchError($"{url} has no version tags (such as v1.0.0) to take a template from");
    var commit = Clone(NameFromUrl(url), url, version, null, status);
    return (CacheFolder(url, commit), version);
  }

  // A name for a package from where it is: the repository's or folder's
  // last part, `-` as `_` (`fors-png` is fors_png).
  public static string NameFromUrl(string url)
  {
    var last = NormalUrl(url).Replace('\\', '/').TrimEnd('/').Split('/', ':')[^1].Replace('-', '_');
    return last;
  }

  // A package folder's name from its project file, for `fors add` with a
  // path.
  public static string? NameIn(string folder) =>
    ReadPackageProject(folder)?.Name?.Replace('-', '_') is { } name && Pipeline.IsPackageName(name) ? name : null;

  // The latest version tag of a repository, for `fors add`.
  public static PackageVersion? LatestVersion(string url) =>
    Git(["ls-remote", "--tags", url], $"can't reach {url}")
      .Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(l => l.Trim().Split('\t'))
      .Where(p => p.Length == 2 && p[1].StartsWith("refs/tags/", StringComparison.Ordinal))
      .Select(p => PackageVersion.Parse(p[1]["refs/tags/".Length..].Replace("^{}", "")))
      .OfType<PackageVersion>()
      .DefaultIfEmpty()
      .Max();

  private static string Git(IEnumerable<string> arguments, string failure)
  {
    var start = new ProcessStartInfo("git")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    // never stop to ask for a password: a private repository needs Git's
    // own credentials set up
    start.Environment["GIT_TERMINAL_PROMPT"] = "0";
    Process process;
    try
    {
      process = Process.Start(start) ?? throw new FetchError("can't run git");
    }
    catch (System.ComponentModel.Win32Exception)
    {
      throw new FetchError("git isn't installed, and fetching packages needs it");
    }

    using (process)
    {
      var error = process.StandardError.ReadToEndAsync();
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      if (process.ExitCode != 0)
      {
        // git's first `fatal:` line says what went wrong; the rest is advice
        var lines = error.Result.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var reason = lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal)) ?? lines.FirstOrDefault();
        throw new FetchError(reason is null ? failure : $"{failure}: {reason.Replace("fatal: ", "")}");
      }

      return output;
    }
  }

  // A package's project file, or the defaults without one; null when it
  // has errors.
  private static ProjectFile? ReadPackageProject(string folder)
  {
    var file = Path.Combine(folder, Pipeline.ProjectFileName);
    if (!File.Exists(file))
    {
      return new ProjectFile(null, null, []);
    }

    var project = Pipeline.ReadProject(File.ReadAllText(file));
    return project.Diagnostics.Count == 0 ? project : null;
  }

  private static ProjectFile ReadOrFail(string folder, string name) =>
    ReadPackageProject(folder)
    ?? throw new FetchError($"package {name}'s {Pipeline.ProjectFileName} has errors: "
                            + $"see {ConsoleWriter.FormatPath(Path.Combine(folder, Pipeline.ProjectFileName))}");

  private static IReadOnlyList<Pipeline.LockedPackage>? ReadLock(string root)
  {
    var file = Path.Combine(root, Pipeline.LockFileName);
    return File.Exists(file) ? Pipeline.ReadLock(File.ReadAllText(file)) : null;
  }

  private static bool Matches(string root, string from, DependencyInfo dependency, Pipeline.LockedPackage entry) =>
    dependency.Path is { } path
      ? entry.Path is { } lockedPath
        && Path.GetFullPath(Path.Combine(from, path)) == Path.GetFullPath(Path.Combine(root, lockedPath))
      : entry.Git is { } git && NormalUrl(git) == NormalUrl(dependency.Git!)
                             && PackageVersion.Parse(entry.Version ?? "") is { } locked
                             && locked.CompareTo(PackageVersion.Parse(dependency.Version!)) >= 0;

  private static string? ReadMarker(string folder)
  {
    var file = Path.Combine(folder, Marker);
    return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
  }

  // Git packages in .fors/packages that are no longer used.
  private static void Prune(string root, Dictionary<string, Pick> picks)
  {
    var folder = Pipeline.PackagesFolder(root);
    if (!Directory.Exists(folder))
    {
      return;
    }

    foreach (var stale in Directory.EnumerateDirectories(folder)
               .Where(d => !picks.TryGetValue(Path.GetFileName(d), out var pick) || pick.Git is null))
    {
      DeleteFolder(stale);
    }
  }

  // Where cloned packages are kept instead of Fors's cache, for tests.
  [ThreadStatic] public static string? CacheOverride;

  private static string CacheFolder(string url, string commit)
  {
    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(NormalUrl(url))))[..16];
    return Path.Combine(CacheOverride ?? Path.Combine(NativeBuild.CacheRoot(), "packages"), hash, commit);
  }

  // A repository's address, as compared: without a trailing slash or .git.
  private static string NormalUrl(string url)
  {
    var trimmed = url.Trim().TrimEnd('/');
    return trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
  }

  private static void Copy(string from, string to)
  {
    if (Directory.Exists(to))
    {
      DeleteFolder(to);
    }

    Directory.CreateDirectory(to);
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
      var target = Path.Combine(to, Path.GetRelativePath(from, file));
      Directory.CreateDirectory(Path.GetDirectoryName(target)!);
      File.Copy(file, target);
    }
  }

  // Git makes its files read-only on Windows, which Directory.Delete refuses.
  private static void DeleteFolder(string folder)
  {
    if (!Directory.Exists(folder))
    {
      return;
    }

    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
    {
      File.SetAttributes(file, FileAttributes.Normal);
    }

    Directory.Delete(folder, recursive: true);
  }

  // `packages ready in 0.41s: png 1.2.0, util (../util)`
  private static void WriteDone(TextWriter status, string root, IEnumerable<Pick> picks, TimeSpan elapsed)
  {
    var shown = picks.OrderBy(p => p.Name, StringComparer.Ordinal)
      .Select(p => p.Git is null
        ? $"{p.Name} ({Path.GetRelativePath(root, p.Folder).Replace(Path.DirectorySeparatorChar, '/')})"
        : $"{p.Name} {p.VersionText}")
      .ToList();
    var list = shown.Count switch
    {
      0 => "none",
      <= 6 => string.Join(", ", shown),
      _ => $"{string.Join(", ", shown.Take(5))} and {shown.Count - 5} more",
    };
    ConsoleWriter.WriteStatus(status, "packages", "ready", $"in {elapsed.TotalSeconds:F2}s: {list}");
  }
}

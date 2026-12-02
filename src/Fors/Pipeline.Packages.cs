using System.Text;
using Fors.Parsing;

namespace Fors;

// Packages: other projects a project uses, by the names in its
// `dependencies`. `use pkg.png` is the package png's lib file (lib.fors
// unless its project file says otherwise), which is all of it others can
// use: `use pkg.png.crc32` is a name the lib file makes pub or passes on
// with `pub use`, never another of its modules. Inside the package, `use
// crc` is its own crc.fors, as the module `pkg·png.crc`, a path no program
// can write.
// Which folder holds each package is in the lock file, fors.lock, next to
// fors.project, which `fors fetch` writes: a Git package is copied into
// .fors/packages/<name>, a path package is used where it is.
public static partial class Pipeline
{
  public const string LockFileName = "fors.lock";
  public const string PackageRoot = "pkg";

  // The first name of the paths of a package's own modules: `pkg·png`.
  private static string InsideRoot(string package) => $"{PackageRoot}·{package}";

  // Where Git packages are copied, from the project's root.
  public static string PackagesFolder(string root) => Path.Combine(root, ".fors", "packages");

  // What fors.lock says about a package: a Git repository at a version and
  // commit, or a folder relative to the project's root.
  public sealed record LockedPackage(string Name, string? Version, string? Git, string? Commit, string? Path);

  // The lock file's packages, or null when it can't be read as one.
  public static IReadOnlyList<LockedPackage>? ReadLock(string text)
  {
    var packages = new List<LockedPackage>();
    string? name = null;
    var fields = new Dictionary<string, string>();
    foreach (var raw in text.Split('\n'))
    {
      var line = raw.TrimEnd('\r').Trim();
      if (line.Length == 0 || line.StartsWith('#'))
      {
        continue;
      }

      if (line.StartsWith('[') && line.EndsWith(']'))
      {
        Finish();
        name = line[1..^1];
        if (!IsPackageName(name))
        {
          return null;
        }

        continue;
      }

      var equals = line.IndexOf(" = ", StringComparison.Ordinal);
      if (name is null || equals < 0)
      {
        return null;
      }

      fields[line[..equals]] = line[(equals + 3)..];
    }

    Finish();
    return packages;

    void Finish()
    {
      if (name is not null)
      {
        packages.Add(new LockedPackage(name, fields.GetValueOrDefault("version"), fields.GetValueOrDefault("git"),
          fields.GetValueOrDefault("commit"), fields.GetValueOrDefault("path")));
      }

      fields.Clear();
    }
  }

  public static string WriteLock(IEnumerable<LockedPackage> packages)
  {
    var text = new StringBuilder();
    text.Append("# Written by 'fors fetch': the exact packages this project uses.\n");
    text.Append("# Commit it with the project, and leave it to fors to change.\n");
    foreach (var package in packages.OrderBy(p => p.Name, StringComparer.Ordinal))
    {
      text.Append($"\n[{package.Name}]\n");
      Field("version", package.Version);
      Field("git", package.Git);
      Field("commit", package.Commit);
      Field("path", package.Path?.Replace('\\', '/'));
    }

    return text.ToString();

    void Field(string key, string? value)
    {
      if (value is not null)
      {
        text.Append($"{key} = {value}\n");
      }
    }
  }

  // The folder of each package the project at `root` has fetched, by name.
  // Read again only when the lock file changes.
  internal static IReadOnlyDictionary<string, string> PackageFolders(string root)
  {
    var lockFile = Path.Combine(root, LockFileName);
    DateTime written;
    try
    {
      written = File.Exists(lockFile) ? File.GetLastWriteTimeUtc(lockFile) : DateTime.MinValue;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      written = DateTime.MinValue;
    }

    lock (FoldersCache)
    {
      if (FoldersCache.TryGetValue(lockFile, out var cached) && cached.Written == written)
      {
        return cached.Folders;
      }
    }

    var folders = new Dictionary<string, string>();
    if (written != DateTime.MinValue)
    {
      try
      {
        foreach (var package in ReadLock(File.ReadAllText(lockFile)) ?? [])
        {
          folders[package.Name] = package.Path is { } path
            ? Path.GetFullPath(Path.Combine(root, path))
            : Path.Combine(PackagesFolder(root), package.Name);
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    lock (FoldersCache)
    {
      FoldersCache[lockFile] = (written, folders);
    }

    return folders;
  }

  // The names of the packages the project at `root` has fetched.
  public static IReadOnlyList<string> PackageNames(string root) =>
    [.. PackageFolders(root).Keys.Order(StringComparer.Ordinal)];

  internal static bool HasPackage(string root, string name) => PackageFolders(root).ContainsKey(name);

  internal static bool IsPackageModule(string modulePath) => PackageOfModule(modulePath) is not null;

  // The package a module belongs to: png for its lib, `pkg.png`, and for
  // its own modules, `pkg·png.crc`.
  internal static string? PackageOfModule(string modulePath)
  {
    var first = modulePath.Split('.')[0];
    if (first == PackageRoot)
    {
      return modulePath.Split('.') is [_, var package, ..] ? package : null;
    }

    return first.StartsWith($"{PackageRoot}·", StringComparison.Ordinal) ? first[(PackageRoot.Length + 1)..] : null;
  }

  private static readonly Dictionary<string, (DateTime Written, IReadOnlyDictionary<string, string> Folders)>
    FoldersCache = [];

  // The file `use pkg.<name>` loads from a package's folder: its project
  // file's lib, lib.fors without one.
  internal static string PackageLib(string folder)
  {
    var projectFile = Path.Combine(folder, ProjectFileName);
    try
    {
      if (File.Exists(projectFile) && ReadProject(File.ReadAllText(projectFile)) is { Diagnostics.Count: 0 } project)
      {
        return Path.Combine(folder, project.Lib);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    return Path.Combine(folder, "lib.fors");
  }

  // A `use` path's folder to look in and the names left to find there: a
  // package's folder for `pkg.<name>.…` (from outside it, so only its lib
  // file) and `pkg·<name>.…` (from inside), the root for anything else;
  // null for a package the lock file doesn't list.
  private static (string Folder, List<string> Names, bool Outside)? Locate(string root, List<string> names)
  {
    if (names[0] == PackageRoot)
    {
      return names.Count >= 2 && PackageFolders(root).TryGetValue(names[1], out var folder)
        ? (folder, names[2..], true)
        : null;
    }

    if (PackageOfModule(names[0]) is { } package)
    {
      return PackageFolders(root).TryGetValue(package, out var folder) ? (folder, names[1..], false) : null;
    }

    return (root, names, false);
  }

  // In a package's files, `use crc` means the package's own crc.fors, so
  // their own uses are written as `use pkg.<package>.crc` (named `crc`
  // still), which is the module's path for everything after the loader.
  private static ParseResult InPackage(ParseResult parsed, string package)
  {
    if (!parsed.Program.Uses.Any(u => IsOwnModule(u) && u.Path[0].Text != PackageRoot))
    {
      return parsed;
    }

    var uses = parsed.Program.Uses.Select(u =>
    {
      if (!IsOwnModule(u) || u.Path[0].Text == PackageRoot)
      {
        return u;
      }

      return u with { Path = [new Syntax.UseName(InsideRoot(package), Span.Empty(u.Path[0].Span.Start)), .. u.Path] };
    });
    return parsed with { Program = parsed.Program with { Uses = [.. uses] } };
  }

  // Only a package's lib file is used from outside it.
  internal static string OutsideHint(string package) =>
    $"only package {package}'s lib file can be used from outside it: use pkg.{package}, and what it makes pub or passes on with pub use";

  // The hint for a `use pkg.…` that names no module.
  internal static string PackageHint(string root, string path)
  {
    var names = path.Split('.');
    if (names.Length < 2)
    {
      return "'pkg' holds the project's packages: use pkg.<name>";
    }

    if (!PackageFolders(root).TryGetValue(names[1], out var folder))
    {
      return $"add '{names[1]}' to the dependencies in {ProjectFileName}; fors run and fors fetch fetch it";
    }

    return names.Length == 2
      ? $"package {names[1]} has no {Path.GetFileName(PackageLib(folder))}"
      : OutsideHint(names[1]);
  }
}

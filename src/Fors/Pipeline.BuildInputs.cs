using System.Text;
using Fors.Runtime;

namespace Fors;

// One thing a build read, and what it found: a source file's text (as a
// hash), the source files in a folder, or what comptime code read (a
// file, what a path is, a folder's names, an environment variable).
public sealed record BuildInput(string Kind, string Key, string Fact);

// What a native build read, so `fors build` and `fors run` can tell that
// building again would give the same program, and skip it: the program's
// files and its modules' (the standard library's are in the build's key,
// with the compiler), the .fors files in each folder they came from (a new
// one could change what a `use` finds), the project and lock files, and
// what comptime code read. A build whose comptime code read the clock
// can't be repeated, so it has none.
public static partial class Pipeline
{
  private const string BuildInputsMagic = "fors-inputs-1";

  // What comptime code read in the compile on this thread, while a build
  // records it (null otherwise); null again if it read the clock.
  [ThreadStatic] private static List<BuildInput>? _comptimeFacts;
  [ThreadStatic] private static bool _recordingBuild;

  private static void NoteBuildFacts(IEnumerable<(string Kind, string Key, string Fact)> facts, bool unrepeatable)
  {
    if (!_recordingBuild)
    {
      return;
    }

    if (unrepeatable)
    {
      _comptimeFacts = null;
      _recordingBuild = false;
      return;
    }

    _comptimeFacts?.AddRange(facts.Select(f => new BuildInput(f.Kind, f.Key, f.Fact)));
  }

  // What, besides the inputs, makes a build what it is: the compiler and its
  // standard library, the folder it runs in (which comptime code's relative
  // paths are from), the program's own text and path, and the caller's
  // settings (how it is compiled and linked, where to).
  public static string BuildKey(string path, string source, string settings) =>
    ComptimeInputs.Hash(string.Join('\0', BuildInputsMagic,
      typeof(Pipeline).Assembly.ManifestModule.ModuleVersionId, StandardLibraryHash.Value,
      Environment.CurrentDirectory, Path.GetFullPath(path), source, settings));

  // The inputs of a program loaded from path: each module's text as
  // compiled, the .fors files of each folder they came from, the project's
  // files, and comptime's reads.
  private static List<BuildInput> BuildInputsOf(string path, IEnumerable<(string File, string Source)> modules,
    List<BuildInput> comptime)
  {
    var inputs = new List<BuildInput>();
    var folders = new SortedSet<string>(StringComparer.Ordinal) { Path.GetDirectoryName(Path.GetFullPath(path))! };
    foreach (var (file, text) in modules)
    {
      inputs.Add(new BuildInput("text", file, ComptimeInputs.Hash(text)));
      folders.Add(Path.GetDirectoryName(file)!);
    }

    folders.Add(ModuleRoot(path));
    inputs.AddRange(folders.Select(folder => new BuildInput("sources", folder, InputFact("sources", folder))));
    if (FindProject(path) is { } project)
    {
      var lockFile = Path.Combine(Path.GetDirectoryName(project)!, LockFileName);
      inputs.Add(new BuildInput("file", project, InputFact("file", project)));
      inputs.Add(new BuildInput("file", lockFile, InputFact("file", lockFile)));
    }

    inputs.AddRange(comptime);
    return inputs;
  }

  // What is there now, for an input of that kind.
  private static string InputFact(string kind, string key)
  {
    try
    {
      return kind switch
      {
        "text" => File.Exists(key) ? ComptimeInputs.Hash(File.ReadAllText(key)) : "none",
        "sources" => Directory.Exists(key)
          ? string.Join('\0', Directory.EnumerateFiles(key, "*.fors").Select(Path.GetFileName)
            .Order(StringComparer.Ordinal))
          : "none",
        _ => ComptimeInputs.Fact(kind, key),
      };
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
    {
      return "unreadable";
    }
  }

  // Keeps a build's key and inputs in file, each fact as a hash (a
  // folder's names are kept apart by \0, as the fields are).
  public static void SaveBuildInputs(string file, string key, IReadOnlyList<BuildInput> inputs)
  {
    var text = new StringBuilder();
    text.Append(BuildInputsMagic).Append('\0').Append(key).Append('\0');
    foreach (var input in inputs)
    {
      text.Append(input.Kind).Append('\0').Append(input.Key).Append('\0').Append(ComptimeInputs.Hash(input.Fact))
        .Append('\0');
    }

    try
    {
      File.WriteAllText(file, text.ToString());
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      // without it the program is only built again next time
    }
  }

  // Whether the build kept in file had this key, and finds each of its
  // inputs as it was.
  public static bool BuildInputsUnchanged(string file, string key)
  {
    string[] fields;
    try
    {
      if (!File.Exists(file))
      {
        return false;
      }

      fields = File.ReadAllText(file).Split('\0');
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      return false;
    }

    if (fields.Length < 3 || fields[0] != BuildInputsMagic || fields[1] != key || (fields.Length - 3) % 3 != 0)
    {
      return false;
    }

    for (var i = 2; i + 2 < fields.Length; i += 3)
    {
      if (ComptimeInputs.Hash(InputFact(fields[i], fields[i + 1])) != fields[i + 2])
      {
        return false;
      }
    }

    return true;
  }
}

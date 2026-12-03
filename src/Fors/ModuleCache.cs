using Fors.Checking;
using Fors.Parsing;

namespace Fors;

// Checked modules kept from one check to the next, for the editor, which
// checks a file and everything it uses on every keystroke while only the
// file changes. A module is used again when its text is the same, the
// modules it uses are used again too, and so is every file that wrote into
// it (see TypeChecker.NoteWrite); anything else is checked afresh and
// kept for next time. Not for sharing between threads.
public sealed class ModuleCache
{
  // Used: the checkers of the modules it uses, as they were when it was
  // checked; it holds their types, so it is used again only with them.
  internal sealed record Entry(
    Pipeline.LoadedModule Module,
    TypeChecker Checker,
    ModuleTypes Exports,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<Diagnostic> Warnings,
    IReadOnlyDictionary<string, TypeChecker> Used);

  internal Dictionary<string, Entry> Entries { get; } = [];

  // The last tree parsed of each module file's text, and the files whose
  // tree a load took from here.
  private readonly Dictionary<string, (string Source, ParseResult Parsed)> _parses = [];

  internal HashSet<string> Hits { get; } = [];

  // A module file's tree: the one kept when its text is the same, so
  // loading what didn't change costs no parsing.
  internal ParseResult ParseOf(string file, string source)
  {
    if (_parses.TryGetValue(file, out var kept) && kept.Source == source)
    {
      Hits.Add(file);
      return kept.Parsed;
    }

    return FreshParse(file, source);
  }

  // A module file's tree parsed now, and kept.
  internal ParseResult FreshParse(string file, string source)
  {
    var parsed = Pipeline.Parse(source, file);
    _parses[file] = (source, parsed);
    return parsed;
  }

  // How many modules the last check used again and checked afresh, for
  // tests and measuring.
  public int LastReused { get; internal set; }

  public int LastChecked { get; internal set; }

  // The modules of this load that can be used as they were checked before:
  // the same text, everything they use reused too, and every file that
  // wrote into them as well (the main file never is). `excluded` are those
  // a check found would be written into.
  internal HashSet<string> Reusable(IReadOnlyList<Pipeline.LoadedModule> modules, IReadOnlySet<string> excluded)
  {
    var reusable = modules
      .Where(m => !excluded.Contains(m.Path) && Entries.TryGetValue(m.Path, out var entry)
                                             && entry.Module.File == m.File && entry.Module.Source == m.Source)
      .Select(m => m.Path)
      .ToHashSet();
    var changed = true;
    while (changed)
    {
      changed = false;
      foreach (var path in reusable.ToList())
      {
        var entry = Entries[path];
        if (entry.Checker.WrittenByMain
            || entry.Used.Any(u => !Kept(u.Key, u.Value))
            || entry.Checker.WrittenBy.Any(w => w.ModulePath is not { } writer || !Kept(writer, w)))
        {
          reusable.Remove(path);
          changed = true;
        }
      }
    }

    return reusable;

    // the module is used again, as that very checker
    bool Kept(string path, TypeChecker checker) =>
      reusable.Contains(path) && ReferenceEquals(Entries[path].Checker, checker);
  }
}

using Fors.Checking;
using Fors.Parsing;
using Fors.Syntax;

namespace Fors;

// What an editor's completion needs beyond Analyze: everything the file
// could use if it had the `use` for it (auto-import), and, after a pipe,
// which functions take the piped value first.
public static partial class Pipeline
{
  // source is the document; offset the cursor in it. path finds the file's
  // project, its own modules and its packages.
  // With a cache, the modules it holds are used again, as for
  // CompileAndAnalyze.
  public static CompletionCatalog Catalog(string source, string? path, int offset,
    Func<string, string?>? readFile = null, ModuleCache? cache = null)
  {
    var excluded = new HashSet<string>();
    while (true)
    {
      try
      {
        return CatalogInner(source, path, offset, readFile, cache, excluded);
      }
      catch (ModuleReuseConflict conflict) when (excluded.Add(conflict.Module))
      {
        // checked afresh this time
      }
      catch (InsufficientExecutionStackException)
      {
        return new CompletionCatalog(null, [], []);
      }
    }
  }

  private static CompletionCatalog CatalogInner(string source, string? path, int offset, Func<string, string?>? readFile,
    ModuleCache? cache, IReadOnlySet<string> excluded)
  {
    offset = Math.Clamp(offset, 0, source.Length);
    var probed = WithPipeProbe(source, offset);
    var parsed = ExpandNamespaceUses(Parse(probed ?? source), RootOf(path));

    // Every module the file could use, each under a name no program can
    // write, so loading them changes none of the file's own names.
    var modules = ImportableModules(path, parsed.Program)
      .Select((m, i) => (Path: m, Alias: $"·m{i}"))
      .ToList();
    var at = Span.Empty(new Position(source.Length, 0, 0));
    var extra = modules.Select(m => new UseDeclaration(
      [.. m.Path.Split('.').Select(p => new UseName(p, at))], new UseName(m.Alias, at), null, at));
    // Only a pipe's targets need the file checked; the names to import
    // need only the modules, so without a pipe they are loaded by a program
    // holding nothing but their uses, which keeps a keystroke cheap.
    parsed = parsed with
    {
      Program = probed is null
        ? new ProgramNode([.. extra], [], [], [])
        : parsed.Program with { Uses = [.. parsed.Program.Uses, .. extra] },
    };

    var (loaded, reusable) = LoadReusing(parsed, path, readFile, cache, excluded);
    if (cache is not null)
    {
      cache.LastReused = reusable.Count;
      cache.LastChecked = loaded.Modules.Count - reusable.Count;
    }

    parsed = ExpandEmbeds(loaded.Main ?? parsed, loaded.Modules);
    var types = new Dictionary<string, ModuleTypes>();
    var bag = new DiagnosticBag();
    loaded = CheckModules(types, loaded, reusable, cache, bag, [], recordTypes: false, out _);

    // What the file asks of the modules goes into forks of them, and impls
    // it adds to their traits are taken off again, so the cached modules
    // stay as they were checked.
    var checker = new TypeChecker(parsed.Program, NativeDeclarations, bag, imports: types,
      preludeEnums: PreludeEnums, prelude: PreludeProgram)
    {
      ForkWrites = cache is not null,
    };
    try
    {
      checker.Check();
      return Described(source, parsed, checker, loaded, types, modules, probed is not null);
    }
    finally
    {
      checker.UndoTraitWrites();
    }
  }

  private static CompletionCatalog Described(string source, ParseResult parsed, TypeChecker checker, LoadResult loaded,
    Dictionary<string, ModuleTypes> types, List<(string Path, string Alias)> modules, bool probed)
  {
    var byFile = loaded.Modules.ToDictionary(m => m.File, m => m);
    var mainFile = new LoadedModule("", "", source, parsed);
    LoadedModule FileOf(Span span) =>
      span.Start.File is { } file && byFile.TryGetValue(file, out var found) ? found
      : span.Start.File is not null && span.Start.File == StandardLibrary.Prelude?.File ? StandardLibrary.Prelude
      : mainFile;

    // The module each hidden name stands for, as the file would write it,
    // and as the checker knows it (a package's modules by a path no program
    // can write).
    var written = new Dictionary<string, string>();
    foreach (var (module, alias) in modules)
    {
      written[checker.ModulePathOf(alias)] = module;
    }

    var members = modules
      .SelectMany(m => ModuleMembersOf(checker.ModulePathOf(m.Alias), m.Path, types, FileOf)
        .Select(member => member with { Module = m.Path }))
      .ToList();

    // A module the file uses itself keeps its path; a package's modules
    // are known by a path no program can write, and only its lib file is
    // reachable, through the name it was loaded under.
    string? Writable(string module) =>
      written.TryGetValue(module, out var path) ? path : module.Contains('·') ? null : module;
    var targets = !probed
      ? []
      : checker.PipeTargets()
        .Select(t => (Target: t, Module: t.Module is null ? null : Writable(t.Module)))
        .Where(t => t.Target.Module is null || t.Module is not null && !IsStandardLibraryOnly(t.Module))
        .Select(t => new PipeTarget(t.Module, t.Target.Name, t.Target.Anything))
        .Where(t => !t.Name.Contains('·') && t.Name != TypeChecker.PipeProbe)
        .DistinctBy(t => (t.Module, t.Name))
        .ToList();
    var pipedType = targets.Count > 0 && checker.PipedIntoProbe is { } piped ? checker.Resolve(piped).ToString() : null;
    return new CompletionCatalog(pipedType, targets, members.DistinctBy(m => (m.Module, m.Name)).ToList());
  }

  // `xs >> tri|`: the word being typed after a pipe, replaced by the probe,
  // so the stage is a call the checker records the piped value of. null when
  // no pipe comes before the word, or the word is a path (`strings.tr`).
  private static string? WithPipeProbe(string source, int offset)
  {
    var start = offset;
    while (start > 0 && (char.IsLetterOrDigit(source[start - 1]) || source[start - 1] == '_'))
    {
      start--;
    }

    var end = offset;
    while (end < source.Length && (char.IsLetterOrDigit(source[end]) || source[end] == '_'))
    {
      end++;
    }

    var before = start;
    while (before > 0 && source[before - 1] is ' ' or '\t' or '\r' or '\n')
    {
      before--;
    }

    return before >= 2 && source[(before - 2)..before] == ">>"
      ? source[..start] + TypeChecker.PipeProbe + source[end..]
      : null;
  }

  // The modules a file could `use`: the standard library's written as
  // modules (std.time.dates, std.json; those of natives need no loading,
  // the checker knows them), the project's own .fors files, and its
  // packages. Those the file already uses whole are left out.
  private static IEnumerable<string> ImportableModules(string? path, ProgramNode program)
  {
    var used = program.Uses.Where(u => u.Items is null).Select(u => string.Join('.', u.Path.Select(p => p.Text)))
      .ToHashSet();
    var found = new List<string>();
    found.AddRange(StandardLibrary.ModuleFiles.Keys.Where(m => !IsStandardLibraryOnly(m)));
    if (path is not null)
    {
      var root = ModuleRoot(path);
      found.AddRange(OwnModules(root, Path.GetFullPath(path)));
      found.AddRange(PackageNames(root).Select(n => $"{PackageRoot}.{n}"));
    }

    return found.Where(m => !used.Contains(m)).Distinct();
  }

  // The modules of the document's project a `use` can name (its own .fors
  // files but the document), for completing a `use` line.
  public static IReadOnlyList<string> ProjectModules(string documentPath) =>
    [.. OwnModules(ModuleRoot(documentPath), Path.GetFullPath(documentPath))];

  // The .fors files under a project's root as module paths (`shared/text.fors`
  // is shared.text), except the document itself; at most 300, and no folder
  // a build or a tool keeps its files in.
  internal static IEnumerable<string> OwnModules(string root, string? except)
  {
    var found = new List<string>();
    var pending = new Stack<(string Folder, int Depth)>([(root, 0)]);
    while (pending.Count > 0 && found.Count < 300)
    {
      var (folder, depth) = pending.Pop();
      IEnumerable<string> files, folders;
      try
      {
        files = Directory.EnumerateFiles(folder, "*.fors");
        folders = depth < 6 ? Directory.EnumerateDirectories(folder) : [];
        foreach (var file in files)
        {
          if (except is not null && string.Equals(Path.GetFullPath(file), except,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
          {
            continue;
          }

          var relative = Path.GetRelativePath(root, file)[..^".fors".Length];
          var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
          if (parts.All(IsModuleName))
          {
            found.Add(string.Join('.', parts));
          }
        }

        foreach (var sub in folders)
        {
          var name = Path.GetFileName(sub);
          if (!name.StartsWith('.') && name is not ("bin" or "obj" or "build" or "node_modules")
              && !new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint))
          {
            pending.Push((sub, depth + 1));
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // a folder that can't be read offers nothing
      }
    }

    return found;
  }

  private static bool IsModuleName(string name) =>
    name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_')
    && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
    && !Lexing.Lexer.Keywords.ContainsKey(name);
}

// PipedType is the type of the value piped into the stage being typed (null
// when the cursor isn't after a pipe, or nothing is known of the value);
// PipeTargets the functions taking it first; Importable the pub names of
// every module the file could use but doesn't use whole, each with its
// module's path as the file would write it in a `use`.
public sealed record CompletionCatalog(string? PipedType, IReadOnlyList<PipeTarget> PipeTargets,
  IReadOnlyList<ModuleMemberInfo> Importable);

// Module is null for a function the file can call by its bare name;
// TakesAnything says its first parameter takes any value (`print`).
public sealed record PipeTarget(string? Module, string Name, bool TakesAnything);

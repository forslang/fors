using Fors.Parsing;
using Fors.Syntax;

namespace Fors;

// Loading a program's own modules: `use common` is the file common.fors,
// and `use shared.input` the file shared/input.fors, from the module root:
// the folder of the project file (fors.project) around the program, or
// without one the program's own folder. A path may also name a member,
// `use common.report`, whichever part is a file deciding which is meant.
// Every module is parsed once and listed before the files that use it.
public static partial class Pipeline
{
  // A module of the program's own: its path in `use` (`common`), its file,
  // and its parsed source.
  internal sealed record LoadedModule(string Path, string File, string Source, ParseResult Parsed)
  {
    // The modules it uses itself (its `use`s and std paths it names), for
    // telling whether a module checked before can be used again.
    public IReadOnlySet<string> Uses { get; init; } = new HashSet<string>();
  }

  // Main is the main file with its uses of submodules other modules pass
  // on (`pub use client`) written as uses of those modules (Exposed); null
  // when nothing was loaded.
  internal sealed record LoadResult(IReadOnlyList<LoadedModule> Modules, IReadOnlyList<Diagnostic> Diagnostics,
    string? Root)
  {
    public ParseResult? Main { get; init; }
  }

  private static readonly LoadResult NothingLoaded = new([], [], null);

  // The folder a file's `use` paths start from.
  public static string ModuleRoot(string sourcePath) =>
    FindProject(sourcePath) is { } project
      ? Path.GetDirectoryName(project)!
      : Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;

  // readFile may give a file's text (an editor's unsaved one) instead of
  // what is on disk; null falls back to the disk. A standard module written
  // as a module (std.time) is loaded the same way, when a file uses it or
  // names it by its full path.
  // The main file comes with its namespace lists expanded
  // (ExpandNamespaceUses, with the same root).
  // parse, when given, parses a module's text instead (ModuleCache keeps
  // the trees of texts it has seen).
  internal static LoadResult LoadModules(ParseResult main, string? sourcePath, Func<string, string?>? readFile,
    Func<string, string, ParseResult>? parse = null)
  {
    var ownModules = sourcePath is not null && main.Program.Uses.Any(IsOwnModule);
    if (!ownModules && !StandardModulesIn(main).Any())
    {
      return NothingLoaded;
    }

    var root = sourcePath is null ? null : ModuleRoot(sourcePath);
    var loaded = new Dictionary<string, LoadedModule>();
    var order = new List<LoadedModule>();
    var diagnostics = new List<Diagnostic>();
    var chain = new List<string>();
    if (root is not null && ModulePathOf(root, Path.GetFullPath(sourcePath!)) is { } mainPath)
    {
      chain.Add(mainPath);
    }

    // the modules each module passes on whole, by the name they are passed
    // on under: `pub use client` in pkg.http's lib is "client" →
    // "pkg·http.client"
    var passed = new Dictionary<string, Dictionary<string, string>>();
    // the modules the module being loaded uses, innermost last
    var using_ = new Stack<HashSet<string>>();
    var hidden = 0;
    Visit(main);
    return new LoadResult(order, diagnostics, root) { Main = Exposed(PassOn(chain.FirstOrDefault() ?? "", main)) };

    void Visit(ParseResult file)
    {
      foreach (var use in file.Program.Uses.Where(IsOwnModule))
      {
        if (root is not null && Resolve(use) is var (modulePath, path, length))
        {
          Load(modulePath, path, Span.Join(use.Path[0].Span, use.Path[length - 1].Span),
            PackageOfModule(modulePath));
        }
      }

      foreach (var (modulePath, span) in StandardModulesIn(file))
      {
        Load(modulePath, StandardLibrary.ModuleFiles[modulePath], span, null);
      }
    }

    // package: the package a module belongs to, whose own uses are written
    // as uses of its modules (InPackage)
    void Load(string modulePath, string file, Span span, string? package)
    {
      if (using_.TryPeek(out var uses))
      {
        uses.Add(modulePath);
      }

      if (chain.Contains(modulePath))
      {
        var cycle = chain.SkipWhile(p => p != modulePath).Append(modulePath);
        diagnostics.Add(new Diagnostic($"import cycle: {string.Join(" → ", cycle)}", span,
          Notes: ["modules can't use each other in a circle; move what they share into a module of its own"]));
        return;
      }

      if (loaded.ContainsKey(modulePath))
      {
        return;
      }

      if (Read(file) is not { } source)
      {
        diagnostics.Add(new Diagnostic($"can't read {file}", span));
        return;
      }

      var read = parse?.Invoke(file, source) ?? Parse(source, file);
      var parsed = ExpandNamespaceUses(package is null ? read : InPackage(read, package),
        IsStandardLibraryFile(file) ? null : root);
      diagnostics.AddRange(parsed.Diagnostics);
      diagnostics.AddRange(ModuleShapeErrors(parsed.Program));
      var module = new LoadedModule(modulePath, file, source, parsed);
      loaded[modulePath] = module;
      chain.Add(modulePath);
      using_.Push([]);
      Visit(parsed);
      var used = using_.Pop();
      chain.RemoveAt(chain.Count - 1);
      parsed = Exposed(PassOn(modulePath, parsed));
      // the modules it uses are in now, so the fields it copies from them
      var expanded = ExpandEmbeds(parsed, order);
      diagnostics.AddRange(expanded.Diagnostics.Skip(parsed.Diagnostics.Count));
      module = module with { Parsed = expanded, Uses = used };
      loaded[modulePath] = module;
      order.Add(module);
    }

    // Marks the module's `pub use` of whole modules it loaded as passing
    // them on, and records them.
    ParseResult PassOn(string modulePath, ParseResult parsed)
    {
      if (!parsed.Program.Uses.Any(u => u is { IsPublic: true, Items: null } && loaded.ContainsKey(Joined(u.Path))))
      {
        return parsed;
      }

      var mine = passed.GetValueOrDefault(modulePath) ?? (passed[modulePath] = []);
      var uses = parsed.Program.Uses.Select(u =>
      {
        if (u is not { IsPublic: true, Items: null } || !loaded.ContainsKey(Joined(u.Path))
                                                     || (u.Alias ?? u.Path[^1]).Text == "")
        {
          return u;
        }

        mine[(u.Alias ?? u.Path[^1]).Text] = Joined(u.Path);
        return u with { PassesOnModule = true };
      });
      return parsed with { Program = parsed.Program with { Uses = [.. uses] } };
    }

    // A file's uses that reach a module passed on, written as uses of that
    // module itself: `use pkg.http.client` is `use pkg·http.client`, an
    // item of a `{…}` list naming one becomes a use of its own, and `use
    // pkg.http` (named `http`) also gets a hidden `use pkg·http.client ->
    // http.client`, so `http.client.get` finds it.
    ParseResult Exposed(ParseResult file)
    {
      if (passed.Count == 0 || !file.Program.Uses.Any(IsOwnModule))
      {
        return file;
      }

      var uses = new List<UseDeclaration>();
      var changed = false;
      foreach (var use in file.Program.Uses)
      {
        if (!IsOwnModule(use))
        {
          uses.Add(use);
          continue;
        }

        var through = Through(use);
        changed |= !ReferenceEquals(through, use);
        var path = Joined(through.Path);
        if (through.Items is null)
        {
          uses.Add(through);
          changed |= Hidden(path, (through.Alias ?? through.Path[^1]).Text, through, uses);
          continue;
        }

        var exposed = passed.GetValueOrDefault(path);
        var kept = new List<UseItem>();
        foreach (var item in through.Items)
        {
          if (exposed?.GetValueOrDefault(item.Name.Text) is { } target)
          {
            var made = new UseDeclaration(Names(target, item.Name.Span), item.Alias ?? item.Name, null, through.Span);
            uses.Add(made);
            Hidden(target, (item.Alias ?? item.Name).Text, made, uses);
            changed = true;
          }
          else
          {
            kept.Add(item);
          }
        }

        if (kept.Count > 0)
        {
          uses.Add(kept.Count == through.Items.Count ? through : through with { Items = kept });
        }
      }

      return changed ? file with { Program = file.Program with { Uses = uses } } : file;
    }

    // The use with the start of its path that reaches a module passed on
    // written as that module's path, again for one passed on by it.
    UseDeclaration Through(UseDeclaration use)
    {
      var path = use.Path.ToList();
      var renamed = false;
      for (var steps = 0; steps < 32; steps++)
      {
        var found = false;
        for (var i = 1; i < path.Count; i++)
        {
          var prefix = Joined(path[..i]);
          if (passed.GetValueOrDefault(prefix)?.GetValueOrDefault(path[i].Text) is not { } target)
          {
            continue;
          }

          renamed |= i == path.Count - 1;
          path = [.. Names(target, path[0].Span), .. path[(i + 1)..]];
          found = true;
          break;
        }

        if (!found)
        {
          break;
        }
      }

      if (path.Count == use.Path.Count && path.Zip(use.Path).All(p => ReferenceEquals(p.First, p.Second)))
      {
        return use;
      }

      // its last name was replaced: it keeps the name it was written with
      return use with { Path = path, Alias = use.Alias ?? (renamed ? use.Path[^1] : null) };
    }

    // For a module used whole under `name`, a hidden use of each module it
    // passes on, `name.client`, and theirs in turn.
    bool Hidden(string module, string name, UseDeclaration from, List<UseDeclaration> uses)
    {
      if (name == "" || passed.GetValueOrDefault(module) is not { } exposed)
      {
        return false;
      }

      foreach (var (sub, target) in exposed)
      {
        var at = Span.Empty(from.Span.Start with { Derived = 2_000_000 + ++hidden });
        uses.Add(new UseDeclaration(Names(target, at), new UseName($"{name}.{sub}", at), null, at));
        Hidden(target, $"{name}.{sub}", uses[^1], uses);
      }

      return true;
    }

    // The module a `use` names, its file, and how many names of the path
    // it takes; null when no file fits (the compiler says so).
    (string Path, string File, int Length)? Resolve(UseDeclaration use)
    {
      var names = use.Path.Select(p => p.Text).ToList();
      if (FileFor(names) is { } whole)
      {
        return (string.Join('.', names), whole, names.Count);
      }

      if (use.Items is null && names.Count > 1 && FileFor(names[..^1]) is { } owner)
      {
        return (string.Join('.', names[..^1]), owner, names.Count - 1);
      }

      // A path through a module another passes on (`pkg.http.client.get`,
      // `common.helpers.{x}`) starts with a module that is a file: loading
      // it tells what it passes on, and Exposed writes the use again.
      for (var length = names.Count - 1; length >= 1; length--)
      {
        if (FileFor(names[..length]) is { } start)
        {
          return (string.Join('.', names[..length]), start, length);
        }
      }

      return null;
    }

    // Each folder and the file named exactly so, case included: Windows
    // and macOS find `Common.fors` for `use common` too, which would load
    // one file as two modules with two of each type.
    string? FileFor(List<string> names)
    {
      if (Locate(root!, names) is not var (folder, rest, outside) || (outside && rest.Count > 0))
      {
        return null;
      }

      if (rest.Count == 0)
      {
        // `use pkg.png`: the package's lib file
        var lib = PackageLib(folder);
        return File.Exists(lib) ? lib : null;
      }

      names = rest;
      foreach (var name in names[..^1])
      {
        if (!HasEntry(folder, name, directory: true))
        {
          return null;
        }

        folder = Path.Combine(folder, name);
      }

      var file = names[^1] + ".fors";
      return HasEntry(folder, file, directory: false) ? Path.Combine(folder, file) : null;
    }

    string? Read(string file)
    {
      if (readFile?.Invoke(file) is { } open)
      {
        return open;
      }

      try
      {
        return File.ReadAllText(file);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        return null;
      }
    }
  }

  // The folder a file's own modules are found from, or null without a file.
  private static string? RootOf(string? sourcePath) => sourcePath is null ? null : ModuleRoot(sourcePath);

  // `use std.time.{dates, times -> t}`: a list after a namespace, a folder
  // of modules (std.time, or a folder of the program's own without a file
  // of its name), uses each module in it, as `use std.time.dates` and `use
  // std.time.times -> t` on lines of their own would. The program is
  // rewritten so, before the checker and the compiler see it; the parse
  // tree as written stays for the formatter and highlighting. Derives of
  // std.json.Jsonable are written out as impls here too (DeriveJsonable).
  internal static ParseResult ExpandNamespaceUses(ParseResult parsed, string? root)
  {
    // a file copying in other structs' fields is derived once they are in
    // (ExpandEmbeds)
    var embeds = parsed.Program.Structs.Any(s => s.Embeds.Count > 0);
    if (!parsed.Program.Uses.Any(u => u.Items is not null && IsNamespacePath(u.Path, root)))
    {
      return embeds ? parsed : DeriveJsonable(parsed);
    }

    var uses = parsed.Program.Uses.SelectMany(u =>
      u.Items is not null && IsNamespacePath(u.Path, root)
        ? u.Items.Where(i => i.Name.Text != "").Select(i =>
          // The whole line's span, since each stands for that line (a fix
          // adding a `use` goes before the first one); the names keep
          // theirs, so errors still point at the name.
          new UseDeclaration([.. u.Path, i.Name], i.Alias, null, u.Span) { IsPublic = u.IsPublic })
        : [u]);
    var expanded = parsed with { Program = parsed.Program with { Uses = [.. uses] } };
    return embeds ? expanded : DeriveJsonable(expanded);
  }

  private static bool IsNamespacePath(IReadOnlyList<UseName> path, string? root)
  {
    if (path.Count == 0 || path.Any(p => p.Text == ""))
    {
      return false;
    }

    var names = path.Select(p => p.Text).ToList();
    if (names[0] == Runtime.Modules.Root)
    {
      var dotted = string.Join('.', names);
      return StandardLibrary.Modules.Any(m => m.IsNamespace && m.Path == dotted);
    }

    if (root is null || Locate(root, names) is not var (folder, rest, outside) || outside || rest.Count == 0)
    {
      return false;
    }

    return Directory.Exists(Path.Combine([folder, .. rest]))
           && !File.Exists(Path.Combine([folder, .. rest[..^1], rest[^1] + ".fors"]));
  }

  // The standard modules written as modules a file names, in a `use` or by
  // its full path anywhere, each once.
  private static IEnumerable<(string Path, Span Span)> StandardModulesIn(ParseResult file)
  {
    var modules = StandardLibrary.ModuleFiles;
    var fromUses = file.Program.Uses
      .Where(u => u.Path.Count > 0 && u.Path[0].Text == Runtime.Modules.Root)
      .Select(u => (Names: u.Path.Select(p => p.Text).ToList(), u.Span))
      .Select(u => (Path: modules.ContainsKey(string.Join('.', u.Names)) ? string.Join('.', u.Names)
        : string.Join('.', u.Names.SkipLast(1)), u.Span))
      .Where(u => modules.ContainsKey(u.Path));
    return fromUses.Concat(StandardModulesNamed(file)).DistinctBy(m => m.Path);
  }

  // The standard modules written as modules that a file names: in a `use`
  // (`use std.time`, `use std.time.Date`), or by its full path anywhere
  // (`std.time.now()`, read from the tokens), each with where it is named.
  private static IEnumerable<(string Path, Span Span)> StandardModulesNamed(ParseResult file)
  {
    var modules = StandardLibrary.ModuleFiles;
    if (modules.Count == 0)
    {
      yield break;
    }

    var tokens = file.Tokens;
    for (var i = 0; i + 2 < tokens.Count; i++)
    {
      if (tokens[i].Text != Runtime.Modules.Root || tokens[i].Kind != Lexing.TokenKind.Identifier
          || (i > 0 && tokens[i - 1].Kind == Lexing.TokenKind.Dot))
      {
        continue;
      }

      // The longest `std.a.b` that is a module file.
      var path = Runtime.Modules.Root;
      string? found = null;
      var end = tokens[i].Span;
      var foundEnd = end;
      for (var j = i + 1; j + 1 < tokens.Count && tokens[j].Kind == Lexing.TokenKind.Dot
                                               && tokens[j + 1].Kind == Lexing.TokenKind.Identifier; j += 2)
      {
        path = $"{path}.{tokens[j + 1].Text}";
        end = tokens[j + 1].Span;
        if (modules.ContainsKey(path))
        {
          found = path;
          foundEnd = end;
        }
      }

      if (found is not null)
      {
        yield return (found, Span.Join(tokens[i].Span, foundEnd));
      }
    }

    // An endless range, `1..`, is std.seqs.count_from.
    for (var i = 0; i + 1 < tokens.Count; i++)
    {
      if (tokens[i].Kind == Lexing.TokenKind.DotDot && modules.ContainsKey(Checking.TypeChecker.SeqsModule)
          && tokens[i + 1].Kind is Lexing.TokenKind.Terminator or Lexing.TokenKind.EOF or Lexing.TokenKind.Pipe
            or Lexing.TokenKind.QuestionPipe or Lexing.TokenKind.QuestionQuestion or Lexing.TokenKind.RightParen
            or Lexing.TokenKind.RightBracket or Lexing.TokenKind.RightBrace or Lexing.TokenKind.Comma
            or Lexing.TokenKind.Arrow or Lexing.TokenKind.FatArrow or Lexing.TokenKind.Colon)
      {
        yield return (Checking.TypeChecker.SeqsModule, tokens[i].Span);
        yield break;
      }
    }
  }

  private static string Joined(IEnumerable<UseName> path) => string.Join('.', path.Select(p => p.Text));

  // A module path as the names of a `use`, at one place.
  private static List<UseName> Names(string modulePath, Span at) =>
    [.. modulePath.Split('.').Select(n => new UseName(n, Span.Empty(at.Start)))];

  private static bool IsOwnModule(UseDeclaration use) =>
    use.Path.Count > 0 && use.Path[0].Text != Runtime.Modules.Root && use.Path.All(p => p.Text != "");

  // A file's path as a module (`shared.input`), or null outside the root.
  private static string? ModulePathOf(string root, string file)
  {
    var relative = Path.GetRelativePath(root, file);
    if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                                                            || !relative.EndsWith(".fors", StringComparison.Ordinal))
    {
      return null;
    }

    return relative[..^".fors".Length].Replace(Path.DirectorySeparatorChar, '.').Replace('/', '.');
  }

  // A module only declares: it is used, never run, so its top level holds
  // functions, structs, uses and values bound once with `->` (a tuple taken
  // apart too, `-> (a, b)`).
  private static IEnumerable<Diagnostic> ModuleShapeErrors(ProgramNode program)
  {
    foreach (var statement in program.Statements)
    {
      switch (statement)
      {
        case BindStatement { Mutable: false } or TupleBindStatement { Mutable: false }:
          break;
        case BindStatement or TupleBindStatement:
          yield return new Diagnostic("a module's values can't be mut", statement.Span,
            Notes: ["a module is used by other files, which can't see a value change"]);
          break;
        default:
          yield return new Diagnostic(
            "a module only declares: functions, structs, uses and values bound with '->'", statement.Span,
            Notes: ["a module's code runs when the file that uses it calls it; move this there"]);
          break;
      }
    }
  }

  // Diagnostics in the file itself first, then each module's, each by place.
  // Each once: the same message at the same place comes from one mistake
  // seen twice (a reflecting function's body is checked as written and in
  // each copy made of it).
  private static IReadOnlyList<Diagnostic> Sorted(IEnumerable<Diagnostic> diagnostics) =>
  [
    .. diagnostics
      .DistinctBy(d => (d.File, d.Span.Start.Index, d.Span.End.Index, d.Message, d.Severity))
      .OrderBy(d => d.File is null ? 0 : 1)
      .ThenBy(d => d.File, StringComparer.Ordinal)
      .ThenBy(d => d.Span.Start.Index)
  ];

  // Whether `use name` would load a module of the program's own from the
  // root: name.fors there, named exactly so.
  internal static bool IsModuleFileAt(string root, string name) =>
    name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && HasEntry(root, $"{name}.fors", directory: false);

  private static bool HasEntry(string folder, string name, bool directory)
  {
    var path = Path.Combine(folder, name);
    if (directory ? !Directory.Exists(path) : !File.Exists(path))
    {
      return false;
    }

    try
    {
      var entries = directory ? Directory.EnumerateDirectories(folder, name) : Directory.EnumerateFiles(folder, name);
      return entries.Any(e => Path.GetFileName(e) == name);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }
}

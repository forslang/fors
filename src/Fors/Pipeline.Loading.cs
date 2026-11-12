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
  internal sealed record LoadedModule(string Path, string File, string Source, ParseResult Parsed);

  internal sealed record LoadResult(IReadOnlyList<LoadedModule> Modules, IReadOnlyList<Diagnostic> Diagnostics,
    string? Root);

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
  internal static LoadResult LoadModules(ParseResult main, string? sourcePath, Func<string, string?>? readFile)
  {
    var ownModules = sourcePath is not null && main.Program.Uses.Any(IsOwnModule);
    if (!ownModules && !StandardModulesNamed(main).Any())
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

    Visit(main);
    return new LoadResult(order, diagnostics, root);

    void Visit(ParseResult file)
    {
      foreach (var use in file.Program.Uses.Where(IsOwnModule))
      {
        if (root is not null && Resolve(use) is var (modulePath, path, length))
        {
          Load(modulePath, path, Span.Join(use.Path[0].Span, use.Path[length - 1].Span));
        }
      }

      foreach (var (modulePath, span) in StandardModulesNamed(file))
      {
        Load(modulePath, StandardLibrary.ModuleFiles[modulePath], span);
      }
    }

    void Load(string modulePath, string file, Span span)
    {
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

      var parsed = Parse(source, file);
      diagnostics.AddRange(parsed.Diagnostics);
      diagnostics.AddRange(ModuleShapeErrors(parsed.Program));
      var module = new LoadedModule(modulePath, file, source, parsed);
      loaded[modulePath] = module;
      chain.Add(modulePath);
      Visit(parsed);
      chain.RemoveAt(chain.Count - 1);
      order.Add(module);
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

      return null;
    }

    string? FileFor(List<string> names)
    {
      var file = Path.Combine([root!, .. names[..^1], names[^1] + ".fors"]);
      return File.Exists(file) ? file : null;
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
  }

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
  // functions, structs, uses and values bound once with `->`.
  private static IEnumerable<Diagnostic> ModuleShapeErrors(ProgramNode program)
  {
    foreach (var statement in program.Statements)
    {
      switch (statement)
      {
        case BindStatement { Mutable: false }:
          break;
        case BindStatement bind:
          yield return new Diagnostic("a module's values can't be mut", bind.Span,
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
  private static IReadOnlyList<Diagnostic> Sorted(IEnumerable<Diagnostic> diagnostics) =>
  [
    .. diagnostics
      .OrderBy(d => d.File is null ? 0 : 1)
      .ThenBy(d => d.File, StringComparer.Ordinal)
      .ThenBy(d => d.Span.Start.Index)
  ];
}

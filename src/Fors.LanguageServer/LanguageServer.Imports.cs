using Fors.LanguageServer.Lsp;
using Fors.Syntax;
using Range = Fors.LanguageServer.Lsp.Range;

namespace Fors.LanguageServer;

// Completion of names from modules the file doesn't use yet: accepting one
// writes it as the file would (`strings.trim`) and adds the `use` it needs
// (`use std.strings`), or puts it in a `use std.strings.{…}` list the file
// already has. After a pipe only the functions taking the piped value first
// are offered, from every module, as methods are in other languages.
internal partial class LanguageServer
{
  private readonly Dictionary<(string? Path, string Text, int Offset), CompletionCatalog> _catalogs = [];

  private CompletionCatalog CatalogOnce(string text, int offset)
  {
    var path = _requestUri is null ? null : PathOf(_requestUri);
    var key = (path, text, offset);
    if (!_catalogs.TryGetValue(key, out var catalog))
    {
      catalog = Pipeline.Catalog(text, path, offset, ReadOpen, _catalogModules);
      _catalogs[key] = catalog;
    }

    return catalog;
  }

  // Every name the file could write if it used the module it comes from,
  // each written the way the file would: through a module it uses whole,
  // bare from a `{…}` list, or with a new `use`.
  private IEnumerable<CompletionItem> ImportItems(ProgramNode program, string text, CompletionCatalog catalog)
  {
    var used = UsedNames(program.Uses);
    foreach (var builtin in Pipeline.Builtins)
    {
      if (builtin.Module is { } module && !Pipeline.IsStandardLibraryOnly(module)
          && ImportedItem(BuiltinItem(builtin), module, program, text, used) is { } item)
      {
        yield return item;
      }
    }

    // the modules themselves: `lists` gives `use std.lists`
    foreach (var module in ImportableModules(catalog).Where(m => !used.ContainsKey(m.Split('.')[^1])))
    {
      var name = module.Split('.')[^1];
      yield return new CompletionItem(name, CompletionItemKind.Module,
        LabelDetails: new CompletionItemLabelDetails(Description: module), SortText: $"~{name}",
        AdditionalTextEdits: [UseEdit(program, text, module)]);
    }

    foreach (var member in catalog.Importable.Where(m => m.Kind != SymbolKind.Case))
    {
      if (ImportedItem(MemberItem(member), member.Module, program, text, used) is { } item)
      {
        yield return item;
      }
    }
  }

  // The item for a name of a module, written as the file would write it;
  // null when the file already has the name bare (its own item covers it).
  private CompletionItem? ImportedItem(CompletionItem item, string module, ProgramNode program, string text,
    Dictionary<string, string> used)
  {
    var name = item.Label;
    if (used.TryGetValue(name, out var already) && already == $"{module}.{name}")
    {
      return null;
    }

    var (insert, edits) = WriteFrom(module, name, program, text);
    return item with
    {
      InsertText = insert,
      FilterText = name,
      LabelDetails = new CompletionItemLabelDetails(Description: module),
      SortText = $"~{name}",
      AdditionalTextEdits = edits,
    };
  }

  // How a module's name is written at the cursor, and the edits to the
  // file's `use`s it needs.
  private static (string Insert, TextEdit[]? Edits) WriteFrom(string module, string name, ProgramNode program,
    string text)
  {
    // a module the file uses whole: through its name there
    if (program.Uses.FirstOrDefault(u => u.Items is null && PathText(u) == module) is { } whole)
    {
      return ($"{(whole.Alias ?? whole.Path[^1]).Text}.{name}", null);
    }

    // a `use module.{…}` list: the name goes in it
    if (program.Uses.FirstOrDefault(u => u.Items is not null && PathText(u) == module) is { } list)
    {
      var source = text[list.Span.Start.Index..list.Span.End.Index];
      var close = source.LastIndexOf('}');
      if (close >= 0)
      {
        var inside = source[..close].TrimEnd();
        var separator = inside.EndsWith('{') ? "" : inside.EndsWith(',') ? " " : ", ";
        var at = ToLspPosition(text, list.Span.Start.Index + inside.Length);
        return (name, [new TextEdit(new Range(at, at), $"{separator}{name}")]);
      }
    }

    var prefix = module.Split('.')[^1];
    return ($"{prefix}.{name}", [UseEdit(program, text, module)]);
  }

  private static string PathText(UseDeclaration use) => string.Join('.', use.Path.Select(p => p.Text));

  // `use module` added before the file's first `use`, or before its first
  // line of code with a blank line after, for fors fmt to sort, as the
  // compiler's quick fix does.
  private static TextEdit UseEdit(ProgramNode program, string text, string module)
  {
    var first = program.Uses.Select(u => u.Span)
      .DefaultIfEmpty()
      .Where(s => s is not null)
      .MinBy(s => s!.Start.Index);
    var after = "";
    if (first is null)
    {
      first = new[]
        {
          program.Functions.Select(f => f.Span), program.NativeFunctions.Select(f => f.Span),
          program.Structs.Select(d => d.Span), program.Enums.Select(d => d.Span), program.Traits.Select(d => d.Span),
          program.Impls.Select(d => d.Span), program.TypeAliases.Select(d => d.Span), program.Tests.Select(d => d.Span),
          program.Statements.Select(s => s.Span),
        }.SelectMany(spans => spans).Where(s => s.Start.Line > 0).MinBy(s => s.Start.Index);
      after = "\n";
    }

    var line = first is null ? 0 : first.Start.Line - 1;
    var at = new Lsp.Position(line, 0);
    return new TextEdit(new Range(at, at), $"use {module}\n{after}");
  }

  private static Lsp.Position ToLspPosition(string text, int index)
  {
    var line = 0;
    var start = 0;
    for (var i = 0; i < index && i < text.Length; i++)
    {
      if (text[i] == '\n')
      {
        line++;
        start = i + 1;
      }
    }

    return new Lsp.Position(line, index - start);
  }

  // After `x >> `, where the piped value's type is known: the functions
  // taking it first, those made for its type before those taking anything,
  // then `for`, `then` and `match`.
  private IEnumerable<CompletionItem> PipeItems(CompletionCatalog catalog, IReadOnlyList<CompletionItem> bare,
    ProgramNode program, string text)
  {
    var used = UsedNames(program.Uses);
    var byLabel = bare.GroupBy(i => i.Label).ToDictionary(g => g.Key, g => g.First());
    var members = catalog.Importable.ToLookup(m => (m.Module, m.Name));
    var builtins = Pipeline.Builtins.ToLookup(b => (b.Module, b.Name));
    // the module holding the functions made for the piped value's kind
    var home = catalog.PipedType switch
    {
      "string" => "std.strings",
      "int" => "std.math",
      "float" => "std.floats",
      "bytes" => "std.binary",
      { } t when t.StartsWith("Set[", StringComparison.Ordinal) => "std.sets",
      { } t when t.StartsWith("Seq[", StringComparison.Ordinal) => "std.seqs",
      { } t when t.StartsWith('[') && IsMapType(t) => "std.maps",
      { } t when t.StartsWith('[') => "std.lists",
      _ => null,
    };
    var usedModules = program.Uses.Where(u => u.Items is null).Select(PathText).ToHashSet();
    foreach (var target in catalog.PipeTargets)
    {
      // what the file has bare first, then the value's own module and the
      // modules the file uses, then any other module, then what takes any
      // value at all
      var rank = target.TakesAnything ? target.Module is not null && target.Module == home ? "2" : "3"
        : target.Module is null ? "0"
        : target.Module == home || usedModules.Contains(target.Module) ? "1"
        : "2";
      CompletionItem? item;
      if (target.Module is null)
      {
        item = byLabel.GetValueOrDefault(target.Name)
          ?? builtins[(null, target.Name)].Select(BuiltinItem).FirstOrDefault()
          ?? new CompletionItem(target.Name, CompletionItemKind.Function);
      }
      else
      {
        var found = builtins[(target.Module, target.Name)].Select(BuiltinItem).FirstOrDefault()
          ?? members[(target.Module, target.Name)].Select(MemberItem).FirstOrDefault()
          ?? new CompletionItem(target.Name, CompletionItemKind.Function);
        item = used.TryGetValue(target.Name, out var already) && already == $"{target.Module}.{target.Name}"
          ? found
          : ImportedItem(found, target.Module, program, text, used);
      }

      if (item is not null)
      {
        yield return item with { SortText = $"{rank}{target.Name}" };
      }
    }

    // a path to a function goes on after these: the modules the file
    // uses, and those it could, adding the use
    foreach (var module in bare.Where(i => i.Kind == CompletionItemKind.Module))
    {
      yield return module with { SortText = $"4{module.Label}" };
    }

    foreach (var module in ImportableModules(catalog).Where(m => !used.ContainsKey(m.Split('.')[^1])
               && bare.All(b => b.Label != m.Split('.')[^1])))
    {
      var name = module.Split('.')[^1];
      yield return new CompletionItem(name, CompletionItemKind.Module,
        LabelDetails: new CompletionItemLabelDetails(Description: module), SortText: $"5{name}",
        AdditionalTextEdits: [UseEdit(program, text, module)]);
    }

    foreach (var keyword in new[] { "for", "then", "match" })
    {
      yield return new CompletionItem(keyword, CompletionItemKind.Keyword, SortText: $"1{keyword}");
    }
  }

  // `[string: int]`: a map, a `:` outside any inner bracket.
  private static bool IsMapType(string type)
  {
    var depth = 0;
    foreach (var c in type)
    {
      depth += c switch { '[' or '(' => 1, ']' or ')' => -1, _ => 0 };
      if (c == ':' && depth == 1)
      {
        return true;
      }
    }

    return false;
  }

  // `use |`, `use sh|`, `use shared.|`: the modules and folders a `use`
  // can name from here, std, pkg and the project's own; null when the
  // cursor isn't on a `use` line's path.
  private CompletionItem[]? UseLineItems(string before)
  {
    var match = System.Text.RegularExpressions.Regex.Match(before, @"^\s*(pub\s+)?use\s+([A-Za-z0-9_.]*)$");
    if (!match.Success)
    {
      return null;
    }

    var path = match.Groups[2].Value;
    var dot = path.LastIndexOf('.');
    var own = _requestUri is not null && PathOf(_requestUri) is { } document ? Pipeline.ProjectModules(document) : [];
    if (dot < 0)
    {
      return
      [
        new CompletionItem("std", CompletionItemKind.Module, "the standard library", SortText: "0"),
        .. PackageNames().Take(1).Select(_ =>
          new CompletionItem(Pipeline.PackageRoot, CompletionItemKind.Module, "the project's packages", SortText: "0")),
        .. own.Select(m => m.Split('.')[0]).Distinct()
          .Select(m => new CompletionItem(m, CompletionItemKind.Module, SortText: $"1{m}")),
      ];
    }

    // `use std.` and `use pkg.` go on as any path does; a folder of the
    // project's own lists what is in it.
    var inside = $"{path[..dot]}.";
    var children = own.Where(m => m.StartsWith(inside, StringComparison.Ordinal))
      .Select(m => m[inside.Length..].Split('.')[0])
      .Distinct()
      .Select(m => new CompletionItem(m, CompletionItemKind.Module))
      .ToArray();
    return children.Length > 0 ? children : null;
  }

  // `Point(` or `Point(x: 1, `, where Point is a struct (or a case whose
  // values have names): its fields not named yet, as `y: `; null anywhere
  // else.
  private CompletionItem[]? FieldItems(string text, int offset, string before)
  {
    if (FindOpenCall(text, offset) is not { } call)
    {
      return null;
    }

    var word = PathBeforeCursor(before);
    var rest = before[..^word.Length].TrimEnd();
    if (word.Contains('.') || !(rest.EndsWith('(') || rest.EndsWith(',')))
    {
      return null;
    }

    var callee = PathBeforeCursor(text[..call.Open]);
    if (callee.Length == 0 || !char.IsUpper(callee.Split('.')[^1][0]))
    {
      return null;
    }

    // a struct's fields, or the named values of an enum's case
    var analysis = Analyze(text);
    var last = callee.Split('.')[^1];
    var fields = analysis.Structs.FirstOrDefault(st => st.Name == callee || st.Name == last)?.Fields
      ?? analysis.Cases.FirstOrDefault(c => c.Name == last && c.Values.Count > 0)?.Values;
    if (fields is null)
    {
      return null;
    }

    var named = System.Text.RegularExpressions.Regex.Matches(text[call.Open..offset], @"[(,]\s*([A-Za-z_][A-Za-z0-9_]*)\s*:")
      .Select(m => m.Groups[1].Value)
      .ToHashSet();
    return
    [
      .. fields.Where(f => !named.Contains(f.Name)).Select((f, i) =>
        new CompletionItem(f.Name, CompletionItemKind.Field, f.Detail, InsertText: $"{f.Name}: ",
          SortText: $"{i:D3}"))
    ];
  }

  // At the start of an arm inside a match (after its `{`, or after an arm's
  // `}`): the patterns its arms don't cover yet, each with a body to fill
  // in, and `_`; null anywhere else.
  private CompletionItem[]? MatchItems(string text, int offset, string before)
  {
    var word = PathBeforeCursor(before);
    var rest = text[..(offset - word.Length)].TrimEnd();
    if (word.Contains('.') || !(rest.EndsWith('{') || rest.EndsWith('}')))
    {
      return null;
    }

    static bool Inside(Span span, int at) => span.Start.Index < at && at < span.End.Index;
    var match = Analyze(text).Matches
      .Where(m => Inside(m.Span, offset))
      .MinBy(m => m.Span.End.Index - m.Span.Start.Index);
    if (match is null || match.Bodies.Any(b => Inside(b, offset)))
    {
      return null;
    }

    // `{` must be the match's own, not a block's around the cursor
    var brace = text.IndexOf('{', match.Span.Start.Index);
    if (brace < 0 || brace >= offset)
    {
      return null;
    }

    return
    [
      .. match.Missing.Select((pattern, i) => new CompletionItem(pattern, CompletionItemKind.EnumMember,
        "an arm for what the match doesn't cover yet",
        FilterText: pattern, InsertText: $"{SnippetText(pattern)} {{\n\t$0\n}}",
        InsertTextFormat: InsertTextFormat.Snippet, SortText: $"{i:D3}")),
      new CompletionItem("_", CompletionItemKind.Keyword, "an arm for anything else",
        InsertText: "_ {\n\t$0\n}", InsertTextFormat: InsertTextFormat.Snippet, SortText: "999"),
    ];
  }

  // A snippet's `$`, `}` and `\` are its own.
  private static string SnippetText(string text) =>
    text.Replace("\\", "\\\\").Replace("$", "\\$").Replace("}", "\\}");

  // Every module a `use` can bring in whole: the standard library's (not
  // namespaces, not std.system), the project's own and its packages'.
  private IEnumerable<string> ImportableModules(CompletionCatalog catalog) =>
    Pipeline.Modules.Where(m => !m.IsNamespace && !Pipeline.IsStandardLibraryOnly(m.Path)).Select(m => m.Path)
      .Concat(catalog.Importable.Select(m => m.Module))
      .Distinct();

  // `lists.` or `utils.` naming a module the file doesn't use: its names,
  // each adding the `use` (the module's own name is already written).
  private CompletionItem[]? UnusedModuleMembers(string prefix, ProgramNode program, string text, CompletionCatalog catalog)
  {
    // a name of the file's own (a variable called `lists`) isn't a module
    if (prefix.Contains('.') || UsedNames(program.Uses).ContainsKey(prefix) || Analyze(text).Symbols.Any(s => s.Name == prefix))
    {
      return null;
    }

    var modules = ImportableModules(catalog).Where(m => m.Split('.')[^1] == prefix).ToList();
    if (modules.Count == 0)
    {
      return null;
    }

    return
    [
      .. modules.SelectMany(module =>
        Pipeline.Builtins.Where(b => b.Module == module).Select(BuiltinItem)
          .Concat(catalog.Importable.Where(m => m.Module == module && m.Kind != SymbolKind.Case).Select(MemberItem))
          .Select(item => item with
          {
            LabelDetails = new CompletionItemLabelDetails(Description: module),
            AdditionalTextEdits = [UseEdit(program, text, module)],
          }))
    ];
  }
}

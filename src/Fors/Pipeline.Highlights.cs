using Fors.Checking;
using Fors.Lexing;
using Fors.Parsing;
using Fors.Syntax;

namespace Fors;

public static partial class Pipeline
{
  // What each name in the file is, in source order, without overlaps: the
  // program's own names as the checker resolved them, natives and standard
  // library functions, the modules in paths (`std.strings.split`,
  // `common.report`, `use` lines) and struct and enum names wherever they
  // are written, types included. Names nothing knows are left out, for the
  // grammar to colour.
  private static IReadOnlyList<Highlight> Highlights(string source, ParseResult parsed, TypeChecker checker,
    IEnumerable<string> ownModules)
  {
    // The first highlight for a place wins, so the most certain come first.
    var found = new List<Highlight>();

    foreach (var symbol in checker.Symbols)
    {
      if (NameOnly(source, symbol.Span, symbol.Name) is not { } span)
      {
        continue;
      }

      var modifiers = HighlightModifiers.None;
      if (symbol.Span == symbol.Definition)
      {
        modifiers |= HighlightModifiers.Declaration;
      }

      if (symbol.Mutable && symbol.Kind == SymbolKind.Variable)
      {
        modifiers |= HighlightModifiers.Mutable;
      }

      if (IsLibrary(symbol.Definition))
      {
        modifiers |= HighlightModifiers.Library;
      }

      found.Add(new Highlight(span, KindOf(symbol.Kind), modifiers));
    }

    foreach (var span in checker.NativeNames.Concat(checker.NativeCalls.Select(c => c.Span)))
    {
      found.Add(new Highlight(span, HighlightKind.Function, HighlightModifiers.Library));
    }

    var modules = new HashSet<string>(Modules.Select(m => m.Path));
    foreach (var module in ownModules)
    {
      var parts = module.Split('.');
      for (var i = 1; i <= parts.Length; i++)
      {
        modules.Add(string.Join('.', parts[..i]));
      }
    }

    found.AddRange(UseHighlights(parsed.Program.Uses, modules));
    found.AddRange(PathHighlights(parsed, modules));
    found.AddRange(TypeNameHighlights(parsed.Tokens, checker));

    var result = new List<Highlight>();
    var end = -1;
    foreach (var highlight in found
               .Where(h => h.Span.Start.File is null && h.Span.Start.Line == h.Span.End.Line
                                                     && h.Span.Start.Index < h.Span.End.Index)
               .OrderBy(h => h.Span.Start.Index))
    {
      if (highlight.Span.Start.Index >= end)
      {
        result.Add(highlight);
        end = highlight.Span.End.Index;
      }
    }

    return result;
  }

  private static HighlightKind KindOf(SymbolKind kind) =>
    kind switch
    {
      SymbolKind.Parameter => HighlightKind.Parameter,
      SymbolKind.Function => HighlightKind.Function,
      SymbolKind.Struct => HighlightKind.Struct,
      SymbolKind.Field => HighlightKind.Field,
      SymbolKind.Enum => HighlightKind.Enum,
      SymbolKind.Case => HighlightKind.Case,
      SymbolKind.Trait => HighlightKind.Trait,
      SymbolKind.TypeAlias => HighlightKind.TypeAlias,
      _ => HighlightKind.Variable,
    };

  private static bool IsLibrary(Span declaration) =>
    declaration.Start.File is { } file && IsStandardLibraryFile(file);

  // Just the name, when a symbol's span holds more, such as `common.Point`
  // for a struct created through its module: the last part of the path,
  // which may be another name for it (`P2` after `use lib.{Pair -> P2}`).
  private static Span? NameOnly(string source, Span span, string name) => WrittenName(source, span, name);

  // The name a symbol is written by at its span: the last part of a path.
  public static Span? WrittenName(string source, Span span, string name)
  {
    var length = span.End.Index - span.Start.Index;
    if (length == name.Length)
    {
      return span;
    }

    if (length < 1 || span.Start.Line != span.End.Line || span.End.Index > source.Length)
    {
      return null;
    }

    var text = source[span.Start.Index..span.End.Index];
    var last = text[(text.LastIndexOf('.') + 1)..];
    if (last.Length == 0 || !last.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
    {
      return null;
    }

    var start = span.End with { Index = span.End.Index - last.Length, Column = span.End.Column - last.Length };
    return new Span(start, span.End);
  }

  // A `use` line's path: each part that is a module, and the member it
  // names when that is a standard library function; the same for `{…}`
  // items and the names given with `->`.
  private static IEnumerable<Highlight> UseHighlights(IReadOnlyList<UseDeclaration> uses, HashSet<string> modules)
  {
    foreach (var use in uses)
    {
      var path = "";
      HighlightKind? last = null;
      var library = false;
      foreach (var name in use.Path)
      {
        path = path == "" ? name.Text : $"{path}.{name.Text}";
        library = path == Runtime.Modules.Root || path.StartsWith(Runtime.Modules.Root + ".", StringComparison.Ordinal);
        last = modules.Contains(path) ? HighlightKind.Namespace
          : FindLibraryFunction(path) ? HighlightKind.Function
          : null;
        if (last is { } kind)
        {
          yield return new Highlight(name.Span, kind, library ? HighlightModifiers.Library : HighlightModifiers.None);
        }
      }

      if (use.Alias is { } alias && last is { } aliasKind)
      {
        yield return new Highlight(alias.Span, aliasKind,
          HighlightModifiers.Declaration | (library ? HighlightModifiers.Library : HighlightModifiers.None));
      }

      foreach (var item in use.Items ?? [])
      {
        if (!FindLibraryFunction($"{path}.{item.Name.Text}"))
        {
          continue;
        }

        yield return new Highlight(item.Name.Span, HighlightKind.Function, HighlightModifiers.Library);
        if (item.Alias is { } itemAlias)
        {
          yield return new Highlight(itemAlias.Span, HighlightKind.Function,
            HighlightModifiers.Library | HighlightModifiers.Declaration);
        }
      }
    }
  }

  // Whether a full path, `std.strings.split`, names a standard library
  // function (a native or one written in Fors).
  private static bool FindLibraryFunction(string path)
  {
    var dot = path.LastIndexOf('.');
    if (dot < 0)
    {
      return false;
    }

    var module = path[..dot];
    var name = path[(dot + 1)..];
    return Builtins.Any(b => b.Module == module && b.Name == name);
  }

  // The modules at the start of a dotted path outside `use` lines, such as
  // `std` and `strings` in `std.strings.split`, or `common` after
  // `use common`. Read from the tokens, so types (`common.Point`) and
  // patterns count too: a name a `use` gives a module can't be anything else.
  private static IEnumerable<Highlight> PathHighlights(ParseResult parsed, HashSet<string> modules)
  {
    var aliases = new Dictionary<string, string> { [Runtime.Modules.Root] = Runtime.Modules.Root };
    foreach (var use in parsed.Program.Uses.Where(u => u.Items is null && u.Path.Count > 0))
    {
      var path = string.Join('.', use.Path.Select(n => n.Text));
      if (modules.Contains(path))
      {
        aliases[use.Alias?.Text ?? use.Path[^1].Text] = path;
      }
    }

    var uses = parsed.Program.Uses.Select(u => u.Span).ToList();
    var tokens = parsed.Tokens;
    for (var i = 0; i < tokens.Count; i++)
    {
      if (tokens[i].Kind != TokenKind.Identifier
          || i + 2 >= tokens.Count || tokens[i + 1].Kind != TokenKind.Dot
          || (i > 0 && tokens[i - 1].Kind == TokenKind.Dot)
          || uses.Any(u => u.Start.Index <= tokens[i].Span.Start.Index && tokens[i].Span.Start.Index < u.End.Index)
          || !aliases.TryGetValue(tokens[i].Text, out var path))
      {
        continue;
      }

      var library = path == Runtime.Modules.Root || path.StartsWith(Runtime.Modules.Root + ".", StringComparison.Ordinal);
      var modifiers = library ? HighlightModifiers.Library : HighlightModifiers.None;
      yield return new Highlight(tokens[i].Span, HighlightKind.Namespace, modifiers);

      for (var j = i + 2; j < tokens.Count && tokens[j].Kind == TokenKind.Identifier; j += 2)
      {
        path = $"{path}.{tokens[j].Text}";
        if (!modules.Contains(path))
        {
          break;
        }

        yield return new Highlight(tokens[j].Span, HighlightKind.Namespace, modifiers);
        if (j + 1 >= tokens.Count || tokens[j + 1].Kind != TokenKind.Dot)
        {
          break;
        }
      }
    }
  }

  // A struct's or enum's name wherever it is written, as a type
  // (`p: Point`, `Result[int, string]`) or through a module
  // (`common.Point`), when the checker knows a type by that name.
  private static IEnumerable<Highlight> TypeNameHighlights(IReadOnlyList<Token> tokens, TypeChecker checker)
  {
    var types = new Dictionary<string, (SymbolKind Kind, Span Declaration)>();
    foreach (var (name, kind, declaration) in checker.TypeNames)
    {
      types.TryAdd(name, (kind, declaration));
    }

    for (var i = 0; i < tokens.Count; i++)
    {
      var token = tokens[i];
      if (token.Kind != TokenKind.Identifier || token.Text.Length == 0 || !char.IsAsciiLetterUpper(token.Text[0]))
      {
        continue;
      }

      // The name as written: through a module when a dot and a name come before.
      var name = token.Text;
      for (var j = i; j >= 2 && tokens[j - 1].Kind == TokenKind.Dot && tokens[j - 2].Kind == TokenKind.Identifier;
           j -= 2)
      {
        name = $"{tokens[j - 2].Text}.{name}";
      }

      if (types.TryGetValue(name, out var type))
      {
        yield return new Highlight(token.Span, KindOf(type.Kind),
          IsLibrary(type.Declaration) ? HighlightModifiers.Library : HighlightModifiers.None);
      }
    }
  }
}

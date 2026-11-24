using System.Text.RegularExpressions;
using Fors.Checking;
using Fors.Syntax;

namespace Fors;

public static partial class Pipeline
{
  // The file's top-level names in source order, for an editor's outline:
  // functions (with natives in a standard library file), structs and their
  // fields, enums and their cases, tests, and variables bound at the top level,
  // with the types the checker gave them. Built from a file with parse
  // errors as far as it goes; names the parser had to make up are left out.
  private static bool Inside(Span inner, Span outer) =>
    inner.Start.File == outer.Start.File && inner.Start.Index >= outer.Start.Index && inner.End.Index <= outer.End.Index;

  private static IReadOnlyList<OutlineItem> Outline(string source, ProgramNode program,
    IReadOnlyList<CheckedSymbol> symbols)
  {
    var declared = symbols
      .Where(s => s.Span == s.Definition)
      .GroupBy(s => s.Span)
      .ToDictionary(g => g.Key, g => g.First());

    IEnumerable<OutlineItem> items =
    [
      .. program.Functions.Select(f => Item(f.Name, SymbolKind.Function,
        Between(source, f.NameSpan.End, f.Body.Span.Start), f.Span, f.NameSpan, [])),
      .. program.NativeFunctions.Select(n => NativeItem(source, n)),
      .. program.Structs.Select(s => Item(s.Name, SymbolKind.Struct, TypeParameters(s.TypeParameters), s.Span,
        s.NameSpan,
        [
          // fields copied in by `..Other` are the other struct's, written there
          .. s.Fields.Where(f => Inside(f.Span, s.Span))
            .Select(f => Item(f.Name, SymbolKind.Field, Text(source, f.Type.Span), f.Span, f.NameSpan, []))
        ])),
      .. program.Enums.Select(e => Item(e.Name, SymbolKind.Enum, TypeParameters(e.TypeParameters), e.Span,
        e.NameSpan,
        [
          .. e.Cases.Select(c => Item(c.Name, SymbolKind.Case,
            c.Types.Count == 0 ? "" : $"({string.Join(", ", c.Types.Select((t, i) =>
              (c.ValueNames is { } names ? $"{names[i].Text}: " : "") + Text(source, t.Span)))})",
            c.Span, c.NameSpan, []))
        ])),
      // `type Grid`, the type it names as its detail.
      .. program.TypeAliases.Select(a => Item(a.Name, SymbolKind.TypeAlias,
        $"{TypeParameters(a.TypeParameters)} = {Text(source, a.Type.Span)}".TrimStart(), a.Span, a.NameSpan, [])),
      .. program.Traits.Select(t => Item(t.Name, SymbolKind.Trait, "", t.Span, t.NameSpan,
        [
          .. t.Functions.Select(f => Item(f.Name, SymbolKind.Function, Between(source, f.NameSpan.End, f.Span.End),
            f.Span, f.NameSpan, []))
        ])),
      // `impl Show for Point`, its functions inside.
      .. program.Impls.Where(i => !i.IsDerived).Select(i => Item($"impl {Text(source, i.Trait.Span)} for {Text(source, i.Type.Span)}",
        SymbolKind.Trait, "", i.Span, i.Trait.Span,
        [
          .. i.Functions.Select(f => Item(f.Name, SymbolKind.Function, Between(source, f.NameSpan.End, f.Body.Span.Start),
            f.Span, f.NameSpan, []))
        ])),
      // `test "part 1"`, as a function, the nearest kind an outline has.
      .. program.Tests.Select(t => Item($"test \"{t.Name}\"", SymbolKind.Function, "", t.Span, t.NameSpan, [])),
      .. program.Statements.OfType<BindStatement>().Select(b => Item(b.Name, SymbolKind.Variable,
        VariableDetail(b, declared), b.Span, b.NameSpan, [])),
      .. program.Statements.OfType<TupleBindStatement>().SelectMany(b => PatternNames(b.Pattern)
        .Select(n => Item(n.Name, SymbolKind.Variable, PatternDetail(n.Span, b.Mutable, declared), b.Span, n.Span, []))),
    ];

    return [.. items.Where(i => i.Name != "").OrderBy(i => i.Span.Start.Index)];
  }

  // The whole declaration's span always holds its name's, as editors require.
  private static OutlineItem Item(string name, SymbolKind kind, string detail, Span span, Span nameSpan,
    IReadOnlyList<OutlineItem> children) =>
    new(name, kind, detail, Cover(span, nameSpan), nameSpan, [.. children.Where(c => c.Name != "")]);

  private static Span Cover(Span span, Span inner) =>
    new(span.Start.Index <= inner.Start.Index ? span.Start : inner.Start,
      span.End.Index >= inner.End.Index ? span.End : inner.End);

  // `mut int`, `int` or `mut`: what a top-level variable is, as far as known.
  private static string VariableDetail(BindStatement bind, Dictionary<Span, CheckedSymbol> declared)
  {
    var type = declared.TryGetValue(bind.NameSpan, out var symbol) && symbol.Type != TypeSymbol.Unknown
      ? symbol.Type.ToString()
      : "";
    return bind.Mutable ? $"mut {type}".TrimEnd() : type;
  }

  // The names a tuple bind gives, nested ones included.
  private static IEnumerable<BindingPattern> PatternNames(TuplePattern pattern) =>
    pattern.Elements.SelectMany(e => e switch
    {
      BindingPattern binding => [binding],
      TuplePattern inner => PatternNames(inner),
      _ => Enumerable.Empty<BindingPattern>(),
    });

  private static string PatternDetail(Span nameSpan, bool mutable, Dictionary<Span, CheckedSymbol> declared)
  {
    var type = declared.TryGetValue(nameSpan, out var symbol) && symbol.Type != TypeSymbol.Unknown
      ? symbol.Type.ToString()
      : "";
    return mutable ? $"mut {type}".TrimEnd() : type;
  }

  private static string TypeParameters(IReadOnlyList<TypeParameter> parameters) =>
    parameters.Count == 0 ? "" : $"[{string.Join(", ", parameters.Select(p => p.Name))}]";

  // A native's span starts at `native`; its name follows `fn`.
  private static OutlineItem NativeItem(string source, NativeFunctionDeclaration native)
  {
    var text = Text(source, native.Span);
    var match = Regex.Match(text, $@"^native\s+fn\s+{Regex.Escape(native.Name)}\b");
    if (native.Name == "" || !match.Success || text[..match.Length].Contains('\n'))
    {
      return Item(native.Name, SymbolKind.Function, "", native.Span, native.Span, []);
    }

    var start = native.Span.Start;
    var offset = match.Length - native.Name.Length;
    var nameStart = start with { Index = start.Index + offset, Column = start.Column + offset };
    var nameEnd = nameStart with { Index = nameStart.Index + native.Name.Length,
      Column = nameStart.Column + native.Name.Length };
    return Item(native.Name, SymbolKind.Function, Between(source, nameEnd, native.Span.End), native.Span,
      new Span(nameStart, nameEnd), []);
  }

  private static string Text(string source, Span span) => Between(source, span.Start, span.End);

  // The source between two places, on one line: a declaration's parameters
  // written over several lines read as if written on one, without the
  // spaces next to brackets or a trailing comma.
  private static string Between(string source, Position from, Position to)
  {
    if (from.Index >= to.Index || to.Index > source.Length)
    {
      return "";
    }

    var text = Whitespace().Replace(source[from.Index..to.Index], " ").Trim();
    text = SpaceAfterOpening().Replace(text, "$1");
    return SpaceBeforeClosing().Replace(text, "$1");
  }

  [GeneratedRegex(@"\s+")]
  private static partial Regex Whitespace();

  [GeneratedRegex(@"([(\[]) ")]
  private static partial Regex SpaceAfterOpening();

  // With a trailing comma before it: `(a: int, )`.
  [GeneratedRegex(@",? ([)\]])")]
  private static partial Regex SpaceBeforeClosing();
}

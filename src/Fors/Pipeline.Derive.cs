using Fors.Parsing;
using Fors.Syntax;

namespace Fors;

// `struct User: json.Jsonable { … }` and `enum Shape: json.Jsonable { … }`:
// the derive is written out as an ordinary `impl json.Jsonable for User`,
// in Fors, before the program is checked, so the checker, the VM and the
// native backend see nothing new. Each field's code is built from its type
// as written (lists, sets, maps with text keys, optionals and tuples by
// hand, anything else through the type's own Jsonable), and every token of
// it is placed at an empty span after the type it comes from, so an error
// in it (a field whose type isn't Jsonable) points there and nothing of it
// can be hovered or highlighted.
public static partial class Pipeline
{
  private const string JsonTrait = "std.json.Jsonable";

  private const string JsonKey = "std.json.Key";

  internal static ParseResult DeriveJsonable(ParseResult parsed)
  {
    var program = parsed.Program;
    var names = UsedPaths(program.Uses);
    bool IsJsonable(NamedType name) => ResolvedPath(name.Name, names) == JsonTrait;
    bool IsKeyAttribute(AttributeNode attribute) => ResolvedPath(attribute.Name, names) == JsonKey;

    // Any other trait but Ordered (which the checker knows) is derived as
    // an impl giving nothing, so its default bodies give every function;
    // one that reads Self while compiling is copied for the type.
    static bool IsDerivedImpl(NamedType name) => name.Name != "Ordered";
    var structs = program.Structs.Where(s => s.Derives.Any(IsJsonable)).ToList();
    var enums = program.Enums.Where(e => e.Derives.Any(IsJsonable)).ToList();
    if (!program.Structs.Any(s => s.Derives.Any(IsDerivedImpl)) && !program.Enums.Any(e => e.Derives.Any(IsDerivedImpl)))
    {
      return parsed;
    }

    var diagnostics = new List<Diagnostic>();
    var aliases = program.TypeAliases.Where(a => a.TypeParameters.Count == 0)
      .GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Type);

    // The file's own structs and enums that aren't Jsonable: neither derived
    // nor written by hand. A field of one is reported once, at its type.
    var jsonable = structs.Select(s => s.Name).Concat(enums.Select(e => e.Name))
      .Concat(program.Impls.Where(i => ResolvedPath(i.Trait.Name, names) == JsonTrait)
        .Select(i => i.Type is NamedType t ? t.Name : ""))
      .ToHashSet();
    var notJsonable = program.Structs.Select(s => s.Name).Concat(program.Enums.Select(e => e.Name))
      .Where(n => !jsonable.Contains(n)).ToHashSet();
    var impls = new List<ImplDeclaration>();
    foreach (var declaration in structs)
    {
      var derive = declaration.Derives.First(IsJsonable);
      if (Refused(declaration.TypeParameters, declaration.Name, derive, diagnostics))
      {
        continue;
      }

      // the writer only checks the fields now: Jsonable's default bodies
      // are the derive (see Std/json.fors)
      var writer = new DeriveWriter(derive.Name, aliases, notJsonable, diagnostics, IsKeyAttribute);
      if (writer.Struct(declaration))
      {
        impls.Add(DerivedImpl(derive, declaration.Name));
      }
    }

    foreach (var declaration in enums)
    {
      var derive = declaration.Derives.First(IsJsonable);
      if (Refused(declaration.TypeParameters, declaration.Name, derive, diagnostics))
      {
        continue;
      }

      var writer = new DeriveWriter(derive.Name, aliases, notJsonable, diagnostics, IsKeyAttribute);
      if (writer.Enum(declaration))
      {
        impls.Add(DerivedImpl(derive, declaration.Name));
      }
    }

    var others = program.Structs.SelectMany(s => s.Derives.Where(d => IsDerivedImpl(d) && !IsJsonable(d))
        .Select(d => (d, s.Name, s.TypeParameters)))
      .Concat(program.Enums.SelectMany(e => e.Derives.Where(d => IsDerivedImpl(d) && !IsJsonable(d))
        .Select(d => (d, e.Name, e.TypeParameters))));
    foreach (var (derive, name, typeParameters) in others)
    {
      if (!Refused(typeParameters, name, derive, diagnostics))
      {
        impls.Add(DerivedImpl(derive, name));
      }
    }

    return parsed with
    {
      Program = program with
      {
        Structs = [.. program.Structs.Select(s => s with { Derives = [.. s.Derives.Where(d => !IsDerivedImpl(d))] })],
        Enums = [.. program.Enums.Select(e => e with { Derives = [.. e.Derives.Where(d => !IsDerivedImpl(d))] })],
        Impls = [.. program.Impls, .. impls],
      },
      Diagnostics = [.. parsed.Diagnostics.Concat(diagnostics).OrderBy(d => d.Span.Start.Index)],
    };
  }

  // `struct P: Show`: `impl Show for P {}`, at the derive.
  private static ImplDeclaration DerivedImpl(NamedType derive, string name)
  {
    // the type the editor never sees (a derived span)
    var at = derive.Span.End with { Derived = 1 };
    return new ImplDeclaration(derive, new NamedType(name, new Span(at, at)), [], derive.Span) { IsDerived = true };
  }

  private static bool Refused(IReadOnlyList<TypeParameter> typeParameters, string name, NamedType derive,
    List<Diagnostic> diagnostics)
  {
    if (typeParameters.Count == 0)
    {
      return false;
    }

    var trait = derive.Name[(derive.Name.LastIndexOf('.') + 1)..];
    diagnostics.Add(new Diagnostic($"{trait} can't be derived for '{name}', which takes type parameters (yet)",
      derive.Span, Hint: $"write impl {derive.Name} for each of its types by hand"));
    return true;
  }

  // Every name a `use` brings in, with the full path it stands for:
  // `use std.json` gives json → std.json, `use std.json.{Jsonable -> J}`
  // gives J → std.json.Jsonable.
  private static Dictionary<string, string> UsedPaths(IReadOnlyList<UseDeclaration> uses)
  {
    var names = new Dictionary<string, string>();
    foreach (var use in uses)
    {
      var path = string.Join('.', use.Path.Select(p => p.Text));
      if (use.Items is null)
      {
        if (use.Path.Count > 0)
        {
          names.TryAdd((use.Alias ?? use.Path[^1]).Text, path);
        }
      }
      else
      {
        foreach (var item in use.Items)
        {
          names.TryAdd((item.Alias ?? item.Name).Text, $"{path}.{item.Name.Text}");
        }
      }
    }

    return names;
  }

  private static string ResolvedPath(string name, Dictionary<string, string> names)
  {
    var dot = name.IndexOf('.');
    var first = dot < 0 ? name : name[..dot];
    if (first == Runtime.Modules.Root || !names.TryGetValue(first, out var full))
    {
      return name;
    }

    return dot < 0 ? full : full + name[dot..];
  }

  // Checks a Jsonable derive's fields (or cases' values) and its
  // `@json.Key` attributes before the derive's impl is made, so a type that
  // can't be JSON is reported at the field rather than inside Jsonable's
  // default bodies, which write and read the value (see Std/json.fors).
  private sealed class DeriveWriter(
    string trait,
    Dictionary<string, TypeNode> aliases,
    HashSet<string> notJsonable,
    List<Diagnostic> diagnostics,
    Func<AttributeNode, bool> isKey)
  {
    // What `@json.Key(…)` before a field or case says, read from its
    // literal values (the checker checks it as a Key).
    private sealed record KeyOptions(string? Name, bool OmitDefault, bool Skip, AttributeNode? Attribute);

    private KeyOptions Options(IReadOnlyList<AttributeNode> attributes)
    {
      if (attributes.FirstOrDefault(isKey) is not { } attribute)
      {
        return new KeyOptions(null, false, false, null);
      }

      var values = attribute.Arguments.OfType<NamedArgumentExpression>().ToDictionary(a => a.Name, a => a.Value);
      return new KeyOptions(
        values.GetValueOrDefault("name") is StringLiteralExpression name ? name.Value : null,
        values.GetValueOrDefault("omit_default") is BoolLiteralExpression { Value: true },
        values.GetValueOrDefault("skip") is BoolLiteralExpression { Value: true },
        attribute);
    }

    public bool Struct(StructDeclaration declaration)
    {
      var ok = true;
      var keys = new Dictionary<string, string>();
      foreach (var field in declaration.Fields)
      {
        var option = Options(field.Attributes);
        if ((option.OmitDefault || option.Skip) && field.Default is null)
        {
          diagnostics.Add(new Diagnostic(
            option.Skip
              ? $"'{field.Name}' is skipped, so it needs a default to have a value when read back"
              : $"'{field.Name}' is left out when it equals its default, so it needs one",
            option.Attribute!.Span, Hint: $"give it a default: {field.Name}: … = …"));
          ok = false;
        }

        if (option.Skip)
        {
          continue;
        }

        var key = option.Name ?? field.Name;
        if (!keys.TryAdd(key, field.Name))
        {
          diagnostics.Add(new Diagnostic($"'{keys[key]}' and '{field.Name}' both use the JSON key \"{key}\"",
            option.Attribute?.Span ?? field.NameSpan, Hint: "give one another key: @json.Key(name: \"…\")"));
          ok = false;
        }

        ok &= Check(field.Type);
      }

      return ok;
    }

    public bool Enum(EnumDeclaration declaration)
    {
      var tags = new HashSet<string>();
      var ok = true;
      foreach (var @case in declaration.Cases)
      {
        var option = Options(@case.Attributes);
        if (option.OmitDefault || option.Skip)
        {
          diagnostics.Add(new Diagnostic("a case can only be given another name: @json.Key(name: \"…\")",
            option.Attribute!.Span));
          return false;
        }

        if (!tags.Add(option.Name ?? @case.Name))
        {
          diagnostics.Add(new Diagnostic($"two cases of {declaration.Name} are both \"{option.Name ?? @case.Name}\" in JSON",
            option.Attribute?.Span ?? @case.NameSpan));
          return false;
        }

        foreach (var type in @case.Types)
        {
          ok &= Check(type);
        }
      }

      return ok;
    }

    // Whether a field's type can be JSON, reported at it when not.
    private bool Check(TypeNode written)
    {
      var type = Resolved(written);
      switch (type)
      {
        case OptionalType t:
          return Check(t.Inner);
        case ListType t:
          return Check(t.Element);
        case NamedType { Name: "Set", Arguments: [var element] }:
          return Check(element);
        case MapType t:
          return TextKeys(t) && Check(t.Value);
        case TupleType t:
          return t.Elements.Select(Check).ToList().All(ok => ok);
        case NamedType { Arguments: null or [] } t when notJsonable.Contains(t.Name):
          diagnostics.Add(new Diagnostic($"{t.Name} isn't Jsonable", t.Span,
            Hint: $"derive it where it is declared: {t.Name}: {trait}"));
          return false;
        case NamedType t when Supported(t):
          return true;
        default:
          diagnostics.Add(new Diagnostic($"{Printer.Print(type)} can't be turned into JSON", type.Span,
            Hint: "leave it out of the type, or write impl json.Jsonable by hand"));
          return false;
      }
    }

    // A type alias of the file without type parameters stands for its type.
    private TypeNode Resolved(TypeNode type)
    {
      for (var hops = 0; hops < 50 && type is NamedType { Arguments: null or [] } named
                                    && aliases.TryGetValue(named.Name, out var aliased); hops++)
      {
        type = aliased;
      }

      return type;
    }

    private bool TextKeys(MapType map)
    {
      if (Resolved(map.Key) is NamedType { Name: "string" })
      {
        return true;
      }

      diagnostics.Add(new Diagnostic("a Jsonable map's keys must be text, since JSON's object keys are",
        map.Key.Span, Hint: "use [string: …], or a list of pairs"));
      return false;
    }

    private static bool Supported(NamedType type) =>
      type.Name is not ("range" or "bytes" or "handle" or "none" or "unknown" or "never" or "Self");
  }
}

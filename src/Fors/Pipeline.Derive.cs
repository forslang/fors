using System.Text;
using Fors.Lexing;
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

      var writer = new DeriveWriter(derive.Name, aliases, notJsonable, diagnostics, Span.Empty(derive.Span.End),
        IsKeyAttribute, parsed.Tokens);
      if (writer.Struct(declaration) && writer.Parse() is { } impl)
      {
        impls.Add(impl);
      }
    }

    foreach (var declaration in enums)
    {
      var derive = declaration.Derives.First(IsJsonable);
      if (Refused(declaration.TypeParameters, declaration.Name, derive, diagnostics))
      {
        continue;
      }

      var writer = new DeriveWriter(derive.Name, aliases, notJsonable, diagnostics, Span.Empty(derive.Span.End),
        IsKeyAttribute, parsed.Tokens);
      if (writer.Enum(declaration) && writer.Parse() is { } impl)
      {
        impls.Add(impl);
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
  private static ImplDeclaration DerivedImpl(NamedType derive, string name) =>
    new(derive, new NamedType(name, Span.Empty(derive.Span.End)), [], derive.Span) { IsDerived = true };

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

  // Writes one impl as Fors text, each piece remembering the span its
  // tokens get, and parses it.
  private sealed class DeriveWriter(
    string trait,
    Dictionary<string, TypeNode> aliases,
    HashSet<string> notJsonable,
    List<Diagnostic> diagnostics,
    Span at,
    Func<AttributeNode, bool> isKey,
    IReadOnlyList<Lexing.Token> tokens)
  {
    private const string Json = "std.json";
    private readonly StringBuilder _text = new();
    private readonly List<(int Start, Span Span)> _places = [(0, at)];
    private int _names;

    private string Fresh(string prefix) => $"_{prefix}{++_names}";

    private void Write(string text) => _text.Append(text);

    // The code written from here on goes with this span.
    private void Place(Span span) => _places.Add((_text.Length, span));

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

    // An expression's own text, from its tokens (a field's default).
    private string SourceOf(Expression expression) => string.Join(" ", tokens
      .Where(t => t.Kind is not (TokenKind.Terminator or TokenKind.Newline)
                  && t.Span.Start.Index >= expression.Span.Start.Index && t.Span.End.Index <= expression.Span.End.Index
                  && t.Span.Start.File == expression.Span.Start.File)
      .Select(t => t.Text));

    public bool Struct(StructDeclaration declaration)
    {
      var name = declaration.Name;
      var options = declaration.Fields.ToDictionary(f => f.Name, f => Options(f.Attributes));
      var ok = true;
      var keys = new Dictionary<string, string>();
      foreach (var field in declaration.Fields)
      {
        var option = options[field.Name];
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
      }

      string KeyOf(FieldDeclaration field) => Quote(options[field.Name].Name ?? field.Name);

      Write($"impl {trait} for {name} {{\n");
      var written = declaration.Fields.Where(f => !options[f.Name].Skip).ToList();
      var omitted = written.Where(f => options[f.Name].OmitDefault && f.Default is not null).ToList();
      Write($"fn to_json(_value: {name}): {Json}.Json {{\n");
      Write(omitted.Count == 0 ? $"{Json}.Object([\n" : "[\n");
      foreach (var field in written.Except(omitted))
      {
        Place(Span.Empty(field.Type.Span.End));
        var encoded = Encode(field.Type, $"_value.{field.Name}", 0);
        ok &= encoded is not null;
        Write($"{KeyOf(field)}: {encoded},\n");
        Place(at);
      }

      Write(written.Count == omitted.Count ? ":]" : "]");
      if (omitted.Count == 0)
      {
        Write(")\n}\n");
      }
      else
      {
        // a field equal to its default is left out
        Write($" -> mut _entries: [string: {Json}.Json]\n");
        foreach (var field in omitted)
        {
          Place(Span.Empty(field.Type.Span.End));
          var encoded = Encode(field.Type, $"_value.{field.Name}", 0);
          ok &= encoded is not null;
          Write($"if _value.{field.Name} != {SourceOf(field.Default!)} {{\n");
          Write($"_entries >> set({KeyOf(field)}, {encoded}) => _entries\n}}\n");
          Place(at);
        }

        Write($"{Json}.Object(_entries)\n}}\n");
      }

      if (!ok)
      {
        return false;
      }

      Write($"fn from_json(_json: {Json}.Json, _path: string): Result[{name}, {Json}.JsonError] {{\n");
      Write($"{Json}.fields_of(_json, _path)? -> _fields\n");
      var arguments = new List<string>();
      var defaults = new List<FieldDeclaration>();
      foreach (var field in declaration.Fields)
      {
        if (field.Default is not null)
        {
          defaults.Add(field);
          continue;
        }

        Place(Span.Empty(field.Type.Span.End));
        arguments.Add($"{field.Name}: {DecodeField(options[field.Name].Name ?? field.Name, field.Type)}");
        Place(at);
      }

      // a skipped field keeps its default
      defaults.RemoveAll(f => options[f.Name].Skip);
      var made = $"{name}({string.Join(", ", arguments)})";
      if (defaults.Count == 0)
      {
        Write($"Ok({made})\n}}\n}}\n");
        return true;
      }

      // A field with a default keeps it when the JSON leaves the field out.
      Write($"{made} -> mut _result\n");
      foreach (var field in defaults)
      {
        Place(Span.Empty(field.Type.Span.End));
        var (j, p, value) = (Fresh("j"), Fresh("p"), Fresh("f"));
        Write($"if {Json}.has_field(_fields, {KeyOf(field)}) {{\n");
        Write($"{Json}.field_of(_fields, {KeyOf(field)}, _path)? -> ({j}, {p})\n");
        Write($"({Decode(field.Type, j, p, 0)})? -> {value}\n");
        Write($"_result with({field.Name}: {value}) => _result\n}}\n");
        Place(at);
      }

      Write("Ok(_result)\n}\n}\n");
      return true;
    }

    public bool Enum(EnumDeclaration declaration)
    {
      var name = declaration.Name;
      var plain = declaration.Cases.All(c => c.Types.Count == 0);
      var tags = new Dictionary<string, string>();
      foreach (var @case in declaration.Cases)
      {
        var option = Options(@case.Attributes);
        if (option.OmitDefault || option.Skip)
        {
          diagnostics.Add(new Diagnostic("a case can only be given another name: @json.Key(name: \"…\")",
            option.Attribute!.Span));
          return false;
        }

        var tag = option.Name ?? @case.Name;
        if (tags.ContainsValue(tag))
        {
          diagnostics.Add(new Diagnostic($"two cases of {name} are both \"{tag}\" in JSON",
            option.Attribute?.Span ?? @case.NameSpan));
          return false;
        }

        tags[@case.Name] = tag;
      }

      Write($"impl {trait} for {name} {{\n");
      Write($"fn to_json(_value: {name}): {Json}.Json {{\n_value >> match {{\n");
      var ok = true;
      foreach (var @case in declaration.Cases)
      {
        var tag = $"{Json}.Text({Quote(tags[@case.Name])})";
        if (plain)
        {
          Write($"{@case.Name} {{ {tag} }}\n");
          continue;
        }

        var values = @case.Types.Select(_ => Fresh("v")).ToList();
        var pattern = @case.Types.Count == 0 ? @case.Name
          : @case.ValueNames is { } named
            ? $"{@case.Name}({string.Join(", ", named.Select((n, i) => $"{n.Text}: {values[i]}"))})"
            : $"{@case.Name}({string.Join(", ", values)})";
        Write($"{pattern} {{ {Json}.Object([\"type\": {tag},\n");
        if (@case.ValueNames is null && @case.Types.Count > 0)
        {
          Write($"\"values\": {Json}.Array([\n");
        }

        for (var i = 0; i < @case.Types.Count; i++)
        {
          Place(Span.Empty(@case.Types[i].Span.End));
          var one = Encode(@case.Types[i], values[i], 0);
          ok &= one is not null;
          Write(@case.ValueNames is { } names ? $"{Quote(names[i].Text)}: {one},\n" : $"{one},\n");
          Place(at);
        }

        Write(@case.ValueNames is null && @case.Types.Count > 0 ? "]),\n]) }\n" : "]) }\n");
      }

      Write("}\n}\n");
      if (!ok)
      {
        return false;
      }

      Write($"fn from_json(_json: {Json}.Json, _path: string): Result[{name}, {Json}.JsonError] {{\n");
      if (plain)
      {
        Write($"{Json}.text_of(_json, _path)? -> _name\n_name >> match {{\n");
        foreach (var @case in declaration.Cases)
        {
          Write($"{Quote(tags[@case.Name])} {{ Ok({@case.Name}) }}\n");
        }

        Write($"_ {{ Err({Json}.unknown_case(_path, _name, {Quote(name)})) }}\n}}\n}}\n}}\n");
        return true;
      }

      Write($"{Json}.fields_of(_json, _path)? -> _fields\n");
      Write($"{Json}.field_of(_fields, \"type\", _path)? -> (_tag, _tag_path)\n");
      Write($"{Json}.text_of(_tag, _tag_path)? -> _name\n_name >> match {{\n");
      foreach (var @case in declaration.Cases)
      {
        Write($"{Quote(tags[@case.Name])} {{\n");
        var arguments = new List<string>();
        if (@case.ValueNames is { } names)
        {
          for (var i = 0; i < names.Count; i++)
          {
            Place(Span.Empty(@case.Types[i].Span.End));
            arguments.Add($"{names[i].Text}: {DecodeField(names[i].Text, @case.Types[i])}");
            Place(at);
          }
        }
        else if (@case.Types.Count > 0)
        {
          var (j, p, items) = (Fresh("j"), Fresh("p"), Fresh("items"));
          Write($"{Json}.field_of(_fields, \"values\", _path)? -> ({j}, {p})\n");
          Write($"{Json}.items_exactly({j}, {p}, {@case.Types.Count})? -> {items}\n");
          for (var i = 0; i < @case.Types.Count; i++)
          {
            Place(Span.Empty(@case.Types[i].Span.End));
            var (ij, ip, value) = (Fresh("j"), Fresh("p"), Fresh("f"));
            Write($"{Json}.nth({items}, {i}) -> ({ij}, {ip})\n");
            Write($"({Decode(@case.Types[i], ij, ip, 0)})? -> {value}\n");
            arguments.Add(value);
            Place(at);
          }
        }

        Write(@case.Types.Count == 0 ? $"Ok({@case.Name})\n}}\n" : $"Ok({@case.Name}({string.Join(", ", arguments)}))\n}}\n");
      }

      Write($"_ {{ Err({Json}.unknown_case(_tag_path, _name, {Quote(name)})) }}\n}}\n}}\n}}\n");
      return true;
    }

    // Writes the statements reading a field by name and gives the name of
    // its value: a field that is optional may be left out (none), any
    // other must be there.
    private string DecodeField(string field, TypeNode type)
    {
      var (j, p, value) = (Fresh("j"), Fresh("p"), Fresh("f"));
      if (Resolved(type) is OptionalType)
      {
        var result = Fresh("r");
        Write($"(if {Json}.has_field(_fields, {Quote(field)}) {{\n");
        Write($"{Json}.field_of(_fields, {Quote(field)}, _path)? -> ({j}, {p})\n");
        Write($"{Decode(type, j, p, 0)}\n}} else {{ Ok(none) }}) -> {result}: Result[{Printer.Print(type)}, {Json}.JsonError]\n");
        Write($"{result}? -> {value}\n");
        return value;
      }

      Write($"{Json}.field_of(_fields, {Quote(field)}, _path)? -> ({j}, {p})\n");
      Write($"({Decode(type, j, p, 0)})? -> {value}\n");
      return value;
    }

    // The JSON for `value`, of the type as written, or null when the type
    // can't be JSON (reported).
    private string? Encode(TypeNode written, string value, int depth)
    {
      var type = Resolved(written);
      switch (type)
      {
        case OptionalType t:
        {
          var inner = Fresh("u");
          return Encode(t.Inner, inner, depth + 1) is { } encoded
            ? $"(if {value} -> {inner} {{ {encoded} }} else {{ {Json}.Null }})"
            : null;
        }
        case ListType t:
          return EncodeItems(t.Element, value, depth);
        case NamedType { Name: "Set", Arguments: [var element] }:
          return EncodeItems(element, value, depth);
        case MapType t:
        {
          if (!TextKeys(t))
          {
            return null;
          }

          var (key, item) = (Fresh("k"), Fresh("x"));
          return Encode(t.Value, item, depth + 1) is { } encoded
            ? $"{Json}.object_of(std.maps.entries({value}) >> for ({key}, {item}) {{ ({key}, {encoded}) }})"
            : null;
        }
        case TupleType t:
        {
          var tuple = Fresh("t");
          var items = t.Elements.Select((e, i) => Encode(e, $"{tuple}.{i}", depth + 1)).ToList();
          return items.All(i => i is not null)
            ? $"{{ {value} -> {tuple}\n{Json}.Array([{string.Join(", ", items)}]) }}"
            : null;
        }
        case NamedType { Arguments: null or [] } t when notJsonable.Contains(t.Name):
          diagnostics.Add(new Diagnostic($"{t.Name} isn't Jsonable", t.Span,
            Hint: $"derive it where it is declared: {t.Name}: {trait}"));
          return null;
        case NamedType t when Supported(t):
          return $"{Json}.to_json({value})";
        default:
          return Unsupported(written);
      }
    }

    private string? EncodeItems(TypeNode element, string value, int depth)
    {
      var item = Fresh("x");
      return Encode(element, item, depth + 1) is { } encoded
        ? $"{Json}.Array({value} >> for {item} {{ {encoded} }})"
        : null;
    }

    // A Result of the type as written, read from the JSON `json` at `path`
    // (both names). Only called for types Encode accepted.
    private string Decode(TypeNode written, string json, string path, int depth)
    {
      var type = Resolved(written);
      var text = Printer.Print(type);
      switch (type)
      {
        case OptionalType t:
        {
          var result = Fresh("o");
          return $"{{ (if {Json}.is_null({json}) {{ none }} else {{ ({Decode(t.Inner, json, path, depth + 1)})? }}) -> {result}: {text}\nOk({result}) }}";
        }
        case ListType t:
          return DecodeItems(t.Element, json, path, depth);
        case NamedType { Name: "Set", Arguments: [var element] }:
        {
          var list = Fresh("l");
          return $"{{ ({DecodeItems(element, json, path, depth)})? -> {list}\nOk(Set({list})) }}";
        }
        case MapType t:
        {
          var (entries, key, item, at) = (Fresh("es"), Fresh("k"), Fresh("j"), Fresh("p"));
          return $"{{ {Json}.entries_of({json}, {path})? -> {entries}\n"
                 + $"{Json}.all_ok_entries({entries} >> for ({key}, {item}, {at}) {{ ({key}, {Decode(t.Value, item, at, depth + 1)}) }}) }}";
        }
        case TupleType t:
        {
          var items = Fresh("items");
          var code = new StringBuilder($"{{ {Json}.items_exactly({json}, {path}, {t.Elements.Count})? -> {items}\n");
          var values = new List<string>();
          for (var i = 0; i < t.Elements.Count; i++)
          {
            var (j, p, value) = (Fresh("j"), Fresh("p"), Fresh("f"));
            code.Append($"{Json}.nth({items}, {i}) -> ({j}, {p})\n");
            code.Append($"({Decode(t.Elements[i], j, p, depth + 1)})? -> {value}\n");
            values.Add(value);
          }

          return code.Append($"Ok(({string.Join(", ", values)})) }}").ToString();
        }
        default:
        {
          var result = Fresh("r");
          return $"{{ {Json}.from_json({json}, {path}) -> {result}: Result[{text}, {Json}.JsonError]\n{result} }}";
        }
      }
    }

    private string DecodeItems(TypeNode element, string json, string path, int depth)
    {
      var (items, item, at) = (Fresh("is"), Fresh("j"), Fresh("p"));
      return $"{{ {Json}.items_of({json}, {path})? -> {items}\n"
             + $"{Json}.all_ok({items} >> for ({item}, {at}) {{ {Decode(element, item, at, depth + 1)} }}) }}";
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

    private string? Unsupported(TypeNode type)
    {
      diagnostics.Add(new Diagnostic($"{Printer.Print(type)} can't be turned into JSON", type.Span,
        Hint: "leave it out of the type, or write impl json.Jsonable by hand"));
      return null;
    }

    private static string Quote(string text) => $"\"{text}\"";

    public ImplDeclaration? Parse()
    {
      var source = _text.ToString();
      var bag = new DiagnosticBag();
      var raw = new Lexer(source, bag).Tokenize().Tokens;
      var placed = raw.Select((t, i) =>
      {
        var place = PlaceOf(t.Span.Start.Index).Start with { Derived = i + 1 };
        return t with { Span = new Span(place, place) };
      }).ToList();
      var program = new Parser(Terminators.Insert(placed), bag).Parse();
      if (bag.Any() || program.Impls.Count != 1)
      {
        throw new System.Diagnostics.UnreachableException(
          $"derived code doesn't parse: {string.Join("; ", bag.Select(d => d.Message))}\n{source}");
      }

      return program.Impls[0] with { IsDerived = true };
    }

    private Span PlaceOf(int index) => _places.Last(p => p.Start <= index).Span;
  }
}

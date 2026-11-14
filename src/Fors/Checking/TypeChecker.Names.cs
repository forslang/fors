namespace Fors.Checking;

// Types in messages. Two different types can read the same, a Point from
// one module and a Point from another (or this file's own), which would make
// `expected Point, found Point`; then each struct and enum is written with
// where it comes from: `expected common.Point, found shapes.Point`, this
// file's own types plain and the standard library's as `std.`.
internal partial class TypeChecker
{
  private (string Expected, string Actual) Shown(TypeSymbol expected, TypeSymbol actual)
  {
    var plainExpected = expected.ToString();
    var plainActual = actual.ToString();
    return plainExpected == plainActual || NamesClash(expected, actual)
      ? (Qualified(expected), Qualified(actual))
      : (plainExpected, plainActual);
  }

  // Whether the two types name one struct or enum name from two
  // declarations anywhere in them (`Result` and `Result[Date, string]`,
  // a file's own enum and the prelude's), which would read alike.
  private static bool NamesClash(TypeSymbol a, TypeSymbol b)
  {
    var declarations = new Dictionary<string, HashSet<object>>();
    Collect(a);
    Collect(b);
    return declarations.Values.Any(d => d.Count > 1);

    void Collect(TypeSymbol type)
    {
      switch (type)
      {
        case StructTypeSymbol s:
          Add(s.Name, s.Definition);
          s.TypeArguments.ToList().ForEach(Collect);
          break;
        case EnumTypeSymbol e:
          Add(e.Definition.Name, e.Definition);
          e.TypeArguments.ToList().ForEach(Collect);
          break;
        case ListTypeSymbol l:
          Collect(l.Element);
          break;
        case SetTypeSymbol l:
          Collect(l.Element);
          break;
        case MapTypeSymbol m:
          Collect(m.Key);
          Collect(m.Value);
          break;
        case OptionalTypeSymbol o:
          Collect(o.Inner);
          break;
        case TupleTypeSymbol t:
          t.Elements.ToList().ForEach(Collect);
          break;
        case FunctionTypeSymbol f:
          f.Parameters.ToList().ForEach(Collect);
          Collect(f.ReturnType);
          break;
      }
    }

    void Add(string name, object definition)
    {
      if (!declarations.TryGetValue(name, out var found))
      {
        declarations[name] = found = new HashSet<object>(ReferenceEqualityComparer.Instance);
      }

      found.Add(definition);
    }
  }

  private string Qualified(TypeSymbol type) =>
    type switch
    {
      StructTypeSymbol s => Named(Origin(s.Definition, s.Definition.Declaration.Span) + s.Name, s.TypeArguments),
      EnumTypeSymbol e => Named(Origin(e.Definition, e.Definition.Declaration.Span) + e.Definition.Name, e.TypeArguments),
      ListTypeSymbol l => $"[{Qualified(l.Element)}]",
      SetTypeSymbol l => $"Set[{Qualified(l.Element)}]",
      MapTypeSymbol m => $"[{Qualified(m.Key)}: {Qualified(m.Value)}]",
      OptionalTypeSymbol { Inner: FunctionTypeSymbol } o => $"({Qualified(o.Inner)})?",
      OptionalTypeSymbol o => $"{Qualified(o.Inner)}?",
      TupleTypeSymbol t => $"({string.Join(", ", t.Elements.Select(Qualified))})",
      FunctionTypeSymbol f => $"fn({string.Join(", ", f.Parameters.Select(Qualified))}): {Qualified(f.ReturnType)}",
      _ => type.ToString(),
    };

  private string Named(string name, IReadOnlyList<TypeSymbol> arguments) =>
    arguments.Count == 0 ? name : $"{name}[{string.Join(", ", arguments.Select(Qualified))}]";

  // `common.` for a type a used module declares (the module's path), `std.`
  // for the standard library's, nothing for this file's own; a module's
  // type no `use` names gets its file's name.
  private string Origin(object definition, Span declared)
  {
    if (declared.Start.File is not { } file)
    {
      return "";
    }

    // the standard module's path (`std.time.dates.`), the prelude's `std.`
    if (Pipeline.IsStandardLibraryFile(file))
    {
      return Pipeline.StandardModuleOf(file) is { } module ? module + "." : $"{Runtime.Modules.Root}.";
    }

    foreach (var (path, module) in _imports)
    {
      if (module.Structs.Values.Any(d => ReferenceEquals(d, definition))
          || module.Enums.Values.Any(d => ReferenceEquals(d, definition)))
      {
        return path + ".";
      }
    }

    return Path.GetFileNameWithoutExtension(file) + ".";
  }
}

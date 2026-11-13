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
    return plainExpected == plainActual ? (Qualified(expected), Qualified(actual)) : (plainExpected, plainActual);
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

    if (Pipeline.IsStandardLibraryFile(file))
    {
      return "std.";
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

using Fors.Syntax;

namespace Fors.Checking;

// Which values a match's arms cover, exactly, at any depth: Maranget's
// "usefulness" algorithm (Warnings for pattern matching, 2007), as Rust
// and OCaml use. Patterns become constructors with fields (a case, a tuple,
// true, false, none, a literal) or wildcards (`_` and names), and a row of
// patterns is useful when some value matches it and no row above. An arm
// that isn't useful is never reached; a lone `_` that would be useful after
// every arm is a value no arm covers, and the same search gives such values
// as patterns, `Rect(_, _)`, `(false, true)`, `Ok(none)`.
internal partial class TypeChecker
{
  // A pattern reduced to what matching needs: a wildcard (null Key) or a
  // constructor with a pattern for each of its fields.
  private sealed record Shape(string? Key, string Shown, IReadOnlyList<Shape> Fields)
  {
    public static readonly Shape Wild = new(null, "_", []);

    // The names of a case's values, when it has them, for writing it.
    public IReadOnlyList<string>? Names { get; init; }
  }

  // A constructor of a type: its key, how it is written, its fields' types.
  private sealed record Constructor(string Key, string Shown, IReadOnlyList<TypeSymbol> Fields)
  {
    public IReadOnlyList<string>? Names { get; init; }
  }

  // A type's constructors, and whether it has values beyond them (an int,
  // a string, or the inner values of an int?), which only a wildcard covers.
  private sealed record Signature(IReadOnlyList<Constructor> Finite, bool Infinite);

  private const string TupleKey = "tuple";

  private const string NoneKey = "none";

  // The arms' coverage of a match on a value of type: for each arm whether
  // it is reached, and the values none covers, written as patterns ("every
  // int" for a whole type only `_` could cover).
  private (bool[] Reached, List<string> Missing) MatchCoverage(TypeSymbol type, IReadOnlyList<Pattern> patterns)
  {
    var rows = new List<Shape[]>();
    var reached = new bool[patterns.Count];
    for (var i = 0; i < patterns.Count; i++)
    {
      var row = new[] { ShapeOf(patterns[i], type) };
      reached[i] = IsUseful(rows, row, [type]);
      rows.Add(row);
    }

    // A match with no arms misses each constructor of a type that has a set
    // of them (`Red and Green`), not just `_`.
    var witnesses = patterns.Count == 0 && Signatures(type) is { Infinite: false, Finite.Count: > 0 } whole
      ? [.. whole.Finite.Take(10).Select(c =>
          (Shape[])[new Shape(c.Key, c.Shown, [.. c.Fields.Select(_ => Shape.Wild)]) { Names = c.Names }])]
      : Witnesses(rows, [type], 10);
    var missing = witnesses
      .Select(w => w[0] is { Key: null } && Signatures(type) is { Infinite: true }
        ? $"every {(type is OptionalTypeSymbol optional ? optional.Inner : type)}"
        : Written(w[0]))
      .Distinct()
      .ToList();
    return (reached, missing);
  }

  // The constructors of a type, as far as they can be listed.
  private static Signature Signatures(TypeSymbol type)
  {
    if (type == TypeSymbol.Bool)
    {
      return new Signature([new Constructor("true", "true", []), new Constructor("false", "false", [])], false);
    }

    if (type == TypeSymbol.None)
    {
      return new Signature([new Constructor(NoneKey, "none", [])], false);
    }

    switch (type)
    {
      case EnumTypeSymbol enumType:
        return new Signature(
          [
            .. enumType.Definition.Cases.Select(c => new Constructor(CaseKey(c.Name), c.Name, enumType.ValueTypes(c))
            {
              Names = c.Declaration.ValueNames?.Select(n => n.Text).ToList(),
            }),
          ],
          false);
      case TupleTypeSymbol tuple:
        return new Signature([new Constructor(TupleKey, "", tuple.Elements)], false);
      case OptionalTypeSymbol optional:
      {
        var inner = Signatures(optional.Inner);
        return new Signature([new Constructor(NoneKey, "none", []), .. inner.Finite], inner.Infinite);
      }
      default:
        return new Signature([], true);
    }
  }

  private static string CaseKey(string name) => $"case:{name}";

  // A pattern as a shape, against the type of the value it matches; one the
  // checker reported (an unknown case) is a wildcard, so it adds no errors.
  private Shape ShapeOf(Pattern pattern, TypeSymbol type)
  {
    var inner = type is OptionalTypeSymbol optional ? optional.Inner : type;
    switch (pattern)
    {
      case LiteralPattern { Value: NoneLiteralExpression }:
        return new Shape(NoneKey, "none", []);
      case LiteralPattern { Value: BoolLiteralExpression b }:
        return new Shape(b.Value ? "true" : "false", b.Value ? "true" : "false", []);
      case LiteralPattern p:
      {
        var text = Printer.Print(p.Value);
        return new Shape($"literal:{text}", text, []);
      }
      case TuplePattern p:
      {
        var types = inner is TupleTypeSymbol tuple && tuple.Elements.Count == p.Elements.Count
          ? tuple.Elements
          : Enumerable.Repeat(TypeSymbol.Unknown, p.Elements.Count).ToList();
        return new Shape(TupleKey, "", [.. p.Elements.Select((e, i) => ShapeOf(e, types[i]))]);
      }
      case CasePattern p when FindCase(p.Name) is { } info:
      {
        var types = inner is EnumTypeSymbol enumType && ReferenceEquals(enumType.Definition, info.Enum)
          ? enumType.ValueTypes(info)
          : info.Types;
        var arguments = CasePatterns.ByPosition(p, info.Declaration) ?? p.Arguments ?? [];
        return new Shape(CaseKey(info.Name), info.Name,
          [.. types.Select((t, i) => i < arguments.Count ? ShapeOf(arguments[i], t) : Shape.Wild)])
        {
          Names = info.Declaration.ValueNames?.Select(n => n.Text).ToList(),
        };
      }
      default:
        return Shape.Wild;
    }
  }

  // Whether some value matches the row and none of the rows: Maranget's U.
  private static bool IsUseful(List<Shape[]> rows, Shape[] row, IReadOnlyList<TypeSymbol> types)
  {
    if (row.Length == 0)
    {
      return rows.Count == 0;
    }

    var head = row[0];
    if (head.Key is not null)
    {
      var fields = FieldTypes(head.Key, head.Fields.Count, types[0]);
      return IsUseful(Specialize(rows, head.Key, fields.Count), [.. head.Fields, .. row[1..]], [.. fields, .. types.Skip(1)]);
    }

    var signature = Signatures(types[0]);
    var used = HeadKeys(rows);
    if (!signature.Infinite && signature.Finite.All(c => used.Contains(c.Key)))
    {
      return signature.Finite.Any(c => IsUseful(Specialize(rows, c.Key, c.Fields.Count),
        [.. c.Fields.Select(_ => Shape.Wild), .. row[1..]], [.. c.Fields, .. types.Skip(1)]));
    }

    return IsUseful(Default(rows), row[1..], [.. types.Skip(1)]);
  }

  // The values no row matches, as rows of shapes, at most limit of them:
  // for each constructor of the head's type the values left inside it (one
  // no row names is left whole, as `Circle(_)`), and for a type with values
  // beyond its constructors, any value no row names (`_`) where the rows
  // with a wildcard head leave a gap. A field nothing constrains stays `_`.
  private static List<Shape[]> Witnesses(List<Shape[]> rows, IReadOnlyList<TypeSymbol> types, int limit)
  {
    if (rows.Count == 0)
    {
      return [[.. types.Select(_ => Shape.Wild)]];
    }

    // Only where some value is left: this also ends the search in a type
    // that holds itself (`Add(Expr, Expr)`), whose rows below the patterns'
    // depth are all wildcards.
    if (types.Count == 0 || limit <= 0 || !IsUseful(rows, [.. types.Select(_ => Shape.Wild)], types))
    {
      return [];
    }

    var signature = Signatures(types[0]);
    var rest = types.Skip(1).ToList();
    var found = new List<Shape[]>();
    foreach (var constructor in signature.Finite)
    {
      var arity = constructor.Fields.Count;
      foreach (var witness in Witnesses(Specialize(rows, constructor.Key, arity), [.. constructor.Fields, .. rest],
                 limit - found.Count))
      {
        found.Add([
          new Shape(constructor.Key, constructor.Shown, witness[..arity]) { Names = constructor.Names },
          .. witness[arity..],
        ]);
      }

      if (found.Count >= limit)
      {
        return found;
      }
    }

    if (signature.Infinite)
    {
      foreach (var witness in Witnesses(Default(rows), rest, limit - found.Count))
      {
        found.Add([Shape.Wild, .. witness]);
      }
    }

    return found;
  }

  // The fields' types of a constructor of the type, or unknown ones for a
  // constructor the type doesn't have (a pattern the checker reported).
  private static IReadOnlyList<TypeSymbol> FieldTypes(string key, int arity, TypeSymbol type) =>
    Signatures(type).Finite.FirstOrDefault(c => c.Key == key) is { } constructor && constructor.Fields.Count == arity
      ? constructor.Fields
      : Enumerable.Repeat(TypeSymbol.Unknown, arity).ToList();

  private static HashSet<string> HeadKeys(List<Shape[]> rows) =>
    [.. rows.Select(r => r[0].Key).OfType<string>()];

  // The rows whose head is the constructor (its fields in its place) or a
  // wildcard (as many wildcards), without their heads.
  private static List<Shape[]> Specialize(List<Shape[]> rows, string key, int arity)
  {
    var result = new List<Shape[]>();
    foreach (var row in rows)
    {
      if (row[0].Key is null)
      {
        result.Add([.. Enumerable.Repeat(Shape.Wild, arity), .. row[1..]]);
      }
      else if (row[0].Key == key && row[0].Fields.Count == arity)
      {
        result.Add([.. row[0].Fields, .. row[1..]]);
      }
    }

    return result;
  }

  // The rows whose head is a wildcard, without it.
  private static List<Shape[]> Default(List<Shape[]> rows) =>
    [.. rows.Where(r => r[0].Key is null).Select(r => r[1..])];

  private static string Written(Shape shape) =>
    shape switch
    {
      { Key: null } => "_",
      { Key: TupleKey } => $"({string.Join(", ", shape.Fields.Select(Written))})",
      { Fields.Count: 0 } => shape.Shown,
      // by name, the values nothing constrains left out: `Rect(width: 1)`
      { Names: { } names } when shape.Fields.All(f => f.Key is null) => shape.Shown,
      { Names: { } names } => $"{shape.Shown}({string.Join(", ", shape.Fields
        .Select((f, i) => (Field: f, Name: names[i])).Where(p => p.Field.Key is not null)
        .Select(p => $"{p.Name}: {Written(p.Field)}"))})",
      _ => $"{shape.Shown}({string.Join(", ", shape.Fields.Select(Written))})",
    };
}

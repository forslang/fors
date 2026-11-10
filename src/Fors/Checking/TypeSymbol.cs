using System.Diagnostics;
using Fors.Syntax;

namespace Fors.Checking;

internal abstract record TypeSymbol
{
  public static readonly TypeSymbol Int = new PrimitiveTypeSymbol("int");

  public static readonly TypeSymbol String = new PrimitiveTypeSymbol("string");

  public static readonly TypeSymbol Bool = new PrimitiveTypeSymbol("bool");

  public static readonly TypeSymbol None = new PrimitiveTypeSymbol("none");

  public static readonly TypeSymbol Range = new PrimitiveTypeSymbol("range");

  // What the checker can't tell yet; it never causes an error.
  public static readonly TypeSymbol Unknown = new PrimitiveTypeSymbol("unknown");

  // The type of code that never finishes, such as break and continue.
  public static readonly TypeSymbol Never = new PrimitiveTypeSymbol("never");

  // structs are the program's own struct types, by name.
  public static TypeSymbol FromNode(TypeNode node, IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs = null)
  {
    return node switch
    {
      NamedType named => FromName(named, typeParameters, diagnostics, structs),
      ListType list => new ListTypeSymbol(FromNode(list.Element, typeParameters, diagnostics, structs)),
      MapType map => new MapTypeSymbol(FromNode(map.Key, typeParameters, diagnostics, structs),
        FromNode(map.Value, typeParameters, diagnostics, structs)),
      FunctionType func => new FunctionTypeSymbol(
        [.. func.Parameters.Select(n => FromNode(n, typeParameters, diagnostics, structs))],
        func.ReturnType is null ? None : FromNode(func.ReturnType, typeParameters, diagnostics, structs)),
      ErrorType => Unknown,
      // Only a lambda leaves a type out, and the checker works it out from
      // the context before it gets here.
      InferredType => Unknown,
      OptionalType optional => Optional(FromNode(optional.Inner, typeParameters, diagnostics, structs)),
      _ => throw new UnreachableException("unhandled node type"),
    };
  }

  // T?, kept normalized: `T??` is `T?`, and `none?`, `unknown?` and `never?`
  // need no question mark (never? is just none).
  public static TypeSymbol Optional(TypeSymbol inner)
  {
    if (inner is OptionalTypeSymbol || inner == None || inner == Unknown)
    {
      return inner;
    }

    return inner == Never ? None : new OptionalTypeSymbol(inner);
  }

  // The type both fit: equal types, a type and none (an optional), or a type
  // and its optional; null when there is none, such as int and string.
  public static TypeSymbol? Join(TypeSymbol a, TypeSymbol b)
  {
    if (a == Never) return b;
    if (b == Never) return a;
    if (IsAssignable(a, b) && IsAssignable(b, a)) return a == Unknown ? b : a;
    if (a == None) return Optional(b);
    if (b == None) return Optional(a);
    if (a is OptionalTypeSymbol && IsAssignable(a, b)) return a;
    if (b is OptionalTypeSymbol && IsAssignable(b, a)) return b;
    if (IsAssignable(Optional(a), b) && IsAssignable(Optional(b), a)) return Optional(a == Unknown ? b : a);
    return null;
  }

  public static bool IsAssignable(TypeSymbol expected, TypeSymbol actual)
  {
    if (IsUnknown(expected) || IsUnknown(actual)) return true;
    if (IsNever(actual)) return true;

    // A T or none fits a T?; a T? only fits a T? (or unknown).
    if (expected is OptionalTypeSymbol optional)
    {
      return actual == None
             || IsAssignable(optional.Inner, actual is OptionalTypeSymbol a ? a.Inner : actual);
    }

    if (actual is OptionalTypeSymbol)
    {
      return false;
    }

    switch (expected, actual)
    {
      case (ListTypeSymbol e, ListTypeSymbol a):
        return IsAssignable(e.Element, a.Element);
      case (MapTypeSymbol e, MapTypeSymbol a):
        return IsAssignable(e.Key, a.Key) && IsAssignable(e.Value, a.Value);
      case (StructTypeSymbol e, StructTypeSymbol a):
        return ReferenceEquals(e.Definition, a.Definition) && e.TypeArguments.Count == a.TypeArguments.Count
               && e.TypeArguments.Zip(a.TypeArguments).All(p => IsAssignable(p.First, p.Second));
      case (FunctionTypeSymbol e, FunctionTypeSymbol a):
      {
        if (e.Parameters.Count != a.Parameters.Count) return false;
        if (a.Parameters.Where((t, i) => !IsAssignable(t, e.Parameters[i])).Any())
        {
          return false;
        }

        return IsAssignable(e.ReturnType, a.ReturnType);
      }
    }

    return expected == actual;
  }

  public static TypeSymbol Substitute(TypeSymbol type, IReadOnlyDictionary<string, TypeSymbol> bindings)
  {
    return type switch
    {
      TypeParameterSymbol t => bindings.GetValueOrDefault(t.Name, Unknown),
      ListTypeSymbol t => new ListTypeSymbol(Substitute(t.Element, bindings)),
      MapTypeSymbol t => new MapTypeSymbol(Substitute(t.Key, bindings), Substitute(t.Value, bindings)),
      FunctionTypeSymbol t => new FunctionTypeSymbol([.. t.Parameters.Select(p => Substitute(p, bindings))],
        Substitute(t.ReturnType, bindings)),
      OptionalTypeSymbol t => Optional(Substitute(t.Inner, bindings)),
      StructTypeSymbol { TypeArguments.Count: > 0 } t =>
        new StructTypeSymbol(t.Definition, [.. t.TypeArguments.Select(a => Substitute(a, bindings))]),
      _ => type
    };
  }

  private static TypeSymbol FromName(NamedType named, IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs)
  {
    switch (named.Name)
    {
      case "int":
        return Int;
      case "string":
        return String;
      case "bool":
        return Bool;
      case "none":
        return None;
      case "range":
        return Range;
      case "unknown":
        return Unknown;
      case "never":
        return Never;
      default:
      {
        if (typeParameters.Contains(named.Name))
        {
          return new TypeParameterSymbol(named.Name);
        }

        if (structs is not null && structs.TryGetValue(named.Name, out var definition))
        {
          return StructType(named, definition, typeParameters, diagnostics, structs);
        }

        diagnostics.Report($"unknown type '{named.Name}'", named.Span);
        return Unknown;
      }
    }
  }

  // `LogLine[int]`: a type argument for each of the struct's type
  // parameters; a wrong count is reported, and missing ones are unknown.
  private static TypeSymbol StructType(NamedType named, StructDefinition definition,
    IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics, IReadOnlyDictionary<string, StructDefinition> structs)
  {
    var arguments = (named.Arguments ?? []).Select(a => FromNode(a, typeParameters, diagnostics, structs)).ToList();
    var expected = definition.TypeParameters.Count;
    if (arguments.Count != expected)
    {
      diagnostics.Report(expected == 0
          ? $"'{definition.Name}' takes no type arguments"
          : $"'{definition.Name}' takes {expected} type argument{(expected == 1 ? "" : "s")}: "
            + $"{definition.Name}[{string.Join(", ", definition.TypeParameters)}]",
        named.Span);
    }

    return new StructTypeSymbol(definition,
      [.. Enumerable.Range(0, expected).Select(i => i < arguments.Count ? arguments[i] : Unknown)]);
  }

  private static bool IsUnknown(TypeSymbol symbol)
  {
    return symbol == Unknown;
  }

  private static bool IsNever(TypeSymbol symbol)
  {
    return symbol == Never;
  }
}

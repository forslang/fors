using System.Diagnostics;
using Fors.Syntax;

namespace Fors.Checking;

internal abstract record TypeSymbol
{
  public static readonly TypeSymbol Int = new PrimitiveTypeSymbol("int");

  public static readonly TypeSymbol Float = new PrimitiveTypeSymbol("float");

  public static readonly TypeSymbol String = new PrimitiveTypeSymbol("string");

  public static readonly TypeSymbol Bool = new PrimitiveTypeSymbol("bool");

  public static readonly TypeSymbol None = new PrimitiveTypeSymbol("none");

  public static readonly TypeSymbol Range = new PrimitiveTypeSymbol("range");

  public static readonly TypeSymbol Bytes = new PrimitiveTypeSymbol("bytes");

  // A task, a scope or a channel, which std.tasks keeps inside its own
  // structs (Task[T], Sender[T], …); nothing but std.system makes one.
  public static readonly TypeSymbol Handle = new PrimitiveTypeSymbol("handle");

  // What the checker can't tell yet; it never causes an error.
  public static readonly TypeSymbol Unknown = new PrimitiveTypeSymbol("unknown");

  // The type of code that never finishes, such as break and continue.
  public static readonly TypeSymbol Never = new PrimitiveTypeSymbol("never");

  // structs, enums and type aliases are the program's own types, by name.
  public static TypeSymbol FromNode(TypeNode node, IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs = null,
    IReadOnlyDictionary<string, EnumDefinition>? enums = null,
    IReadOnlyDictionary<string, TypeAliasDefinition>? aliases = null)
  {
    return node switch
    {
      NamedType named => FromName(named, typeParameters, diagnostics, structs, enums, aliases),
      ListType list => new ListTypeSymbol(FromNode(list.Element, typeParameters, diagnostics, structs, enums, aliases)),
      MapType map => new MapTypeSymbol(FromNode(map.Key, typeParameters, diagnostics, structs, enums, aliases),
        FromNode(map.Value, typeParameters, diagnostics, structs, enums, aliases)),
      FunctionType func => new FunctionTypeSymbol(
        [.. func.Parameters.Select(n => FromNode(n, typeParameters, diagnostics, structs, enums, aliases))],
        func.ReturnType is null ? None : FromNode(func.ReturnType, typeParameters, diagnostics, structs, enums, aliases)),
      ErrorType => Unknown,
      // Only a lambda leaves a type out, and the checker works it out from
      // the context before it gets here.
      InferredType => Unknown,
      OptionalType optional => Optional(FromNode(optional.Inner, typeParameters, diagnostics, structs, enums, aliases)),
      TupleType tuple => new TupleTypeSymbol(
        [.. tuple.Elements.Select(n => FromNode(n, typeParameters, diagnostics, structs, enums, aliases))]),
      _ => throw new UnreachableException("unhandled node type"),
    };
  }

  // T?, kept normalized: `T??` is `T?`, and `none?`, `unknown?` and `never?`
  // need no question mark (never? is just none).
  public static TypeSymbol Optional(TypeSymbol inner)
  {
    // A type the checker is still inferring (an `unknown` of its own, see
    // TypeChecker.Inference) keeps its question mark: `T?` with T not known
    // yet mustn't take a none for T.
    if (inner == Unknown && !ReferenceEquals(inner, Unknown))
    {
      return new OptionalTypeSymbol(inner);
    }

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

    // `Ok(1)` and `Err("x")` are a Result[int, unknown] and a
    // Result[unknown, string], which together are a Result[int, string].
    if (a is EnumTypeSymbol ea && b is EnumTypeSymbol eb && ReferenceEquals(ea.Definition, eb.Definition))
    {
      var arguments = new TypeSymbol[ea.TypeArguments.Count];
      for (var i = 0; i < arguments.Length; i++)
      {
        if (Join(ea.TypeArguments[i], eb.TypeArguments[i]) is not { } argument)
        {
          return null;
        }

        arguments[i] = argument;
      }

      return new EnumTypeSymbol(ea.Definition, arguments);
    }

    // Item by item, so `(1, none)` and `(none, "a")` make an `(int?, string?)`.
    if (a is TupleTypeSymbol ta && b is TupleTypeSymbol tb && ta.Elements.Count == tb.Elements.Count)
    {
      var elements = new TypeSymbol[ta.Elements.Count];
      for (var i = 0; i < elements.Length; i++)
      {
        if (Join(ta.Elements[i], tb.Elements[i]) is not { } element)
        {
          return null;
        }

        elements[i] = element;
      }

      return new TupleTypeSymbol(elements);
    }

    // Inside collections too, so `[[1], [1, none]]` is an `[[int?]]`; values
    // never change in place, so a list of ints is safely one of int?s.
    switch (a, b)
    {
      case (ListTypeSymbol la, ListTypeSymbol lb):
        return Join(la.Element, lb.Element) is { } listElement ? new ListTypeSymbol(listElement) : null;
      case (SetTypeSymbol sa, SetTypeSymbol sb):
        return Join(sa.Element, sb.Element) is { } setElement ? new SetTypeSymbol(setElement) : null;
      case (MapTypeSymbol ma, MapTypeSymbol mb):
        return Join(ma.Key, mb.Key) is { } key && Join(ma.Value, mb.Value) is { } value
          ? new MapTypeSymbol(key, value)
          : null;
    }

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
      case (SetTypeSymbol e, SetTypeSymbol a):
        return IsAssignable(e.Element, a.Element);
      case (TupleTypeSymbol e, TupleTypeSymbol a):
        return e.Elements.Count == a.Elements.Count
               && e.Elements.Zip(a.Elements).All(p => IsAssignable(p.First, p.Second));
      case (MapTypeSymbol e, MapTypeSymbol a):
        return IsAssignable(e.Key, a.Key) && IsAssignable(e.Value, a.Value);
      case (StructTypeSymbol e, StructTypeSymbol a):
        return ReferenceEquals(e.Definition, a.Definition) && e.TypeArguments.Count == a.TypeArguments.Count
               && e.TypeArguments.Zip(a.TypeArguments).All(p => IsAssignable(p.First, p.Second));
      case (EnumTypeSymbol e, EnumTypeSymbol a):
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
      SetTypeSymbol t => new SetTypeSymbol(Substitute(t.Element, bindings)),
      TupleTypeSymbol t => new TupleTypeSymbol([.. t.Elements.Select(e => Substitute(e, bindings))]),
      MapTypeSymbol t => new MapTypeSymbol(Substitute(t.Key, bindings), Substitute(t.Value, bindings)),
      FunctionTypeSymbol t => new FunctionTypeSymbol([.. t.Parameters.Select(p => Substitute(p, bindings))],
        Substitute(t.ReturnType, bindings)),
      OptionalTypeSymbol t => Optional(Substitute(t.Inner, bindings)),
      StructTypeSymbol { TypeArguments.Count: > 0 } t =>
        new StructTypeSymbol(t.Definition, [.. t.TypeArguments.Select(a => Substitute(a, bindings))]),
      EnumTypeSymbol { TypeArguments.Count: > 0 } t =>
        new EnumTypeSymbol(t.Definition, [.. t.TypeArguments.Select(a => Substitute(a, bindings))]),
      _ => type
    };
  }

  private static TypeSymbol FromName(NamedType named, IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs, IReadOnlyDictionary<string, EnumDefinition>? enums,
    IReadOnlyDictionary<string, TypeAliasDefinition>? aliases)
  {
    switch (named.Name)
    {
      case "int":
        return Int;
      case "float":
        return Float;
      case "string":
        return String;
      case "bool":
        return Bool;
      case "none":
        return None;
      case "range":
        return Range;
      case "bytes":
        return Bytes;
      case "handle":
        return Handle;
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
          var arguments = TypeArguments(named, definition.Name, definition.TypeParameters, typeParameters, diagnostics,
            structs, enums, aliases);
          return new StructTypeSymbol(definition, arguments);
        }

        if (enums is not null && enums.TryGetValue(named.Name, out var enumDefinition))
        {
          var arguments = TypeArguments(named, enumDefinition.Name, enumDefinition.TypeParameters, typeParameters,
            diagnostics, structs, enums, aliases);
          return new EnumTypeSymbol(enumDefinition, arguments);
        }

        // A type alias is the type it names, with its type arguments put in:
        // nothing of it is left, so messages show the type itself.
        if (aliases is not null && aliases.TryGetValue(named.Name, out var alias))
        {
          var arguments = TypeArguments(named, alias.Name, alias.TypeParameters, typeParameters, diagnostics,
            structs, enums, aliases);
          var bindings = new Dictionary<string, TypeSymbol>();
          for (var i = 0; i < alias.TypeParameters.Count; i++)
          {
            bindings[alias.TypeParameters[i]] = arguments[i];
          }

          return Substitute(alias.Body(named.Span, diagnostics), bindings);
        }

        // The built-in Set[T], unless the program declares a type of that name.
        if (named.Name == "Set")
        {
          var arguments = TypeArguments(named, "Set", ["T"], typeParameters, diagnostics, structs, enums, aliases);
          return new SetTypeSymbol(arguments[0]);
        }

        if (UnknownTypeElsewhere(named, diagnostics, structs, enums, aliases))
        {
          return Unknown;
        }

        if (named.Name == "type")
        {
          diagnostics.Report("unknown type 'type'", named.Span,
            hint: "'type' is only the type of a comptime parameter, as in 'comptime t: type'");
          return Unknown;
        }

        diagnostics.ReportNear($"unknown type '{named.Name}'", named.Span, named.Name,
        [
          "int", "float", "string", "bool", "none", "range", "bytes", "Set", .. typeParameters,
          .. structs?.Keys ?? [], .. enums?.Keys ?? [], .. aliases?.Keys ?? [],
        ]);
        return Unknown;
      }
    }
  }

  // A type the file could name: through a module it uses (`http.Request`
  // for `Request`), or from a standard module it doesn't use yet. Reported
  // with fixes when so.
  private static bool UnknownTypeElsewhere(NamedType named, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs, IReadOnlyDictionary<string, EnumDefinition>? enums,
    IReadOnlyDictionary<string, TypeAliasDefinition>? aliases) =>
    UnknownElsewhere("type", named.Name, named.Span, diagnostics,
      new[] { structs?.Keys, enums?.Keys, aliases?.Keys }.SelectMany(keys => keys ?? []));

  // A type or trait (`what`) the file could name through a module it uses,
  // or from a standard module it doesn't use yet; reported with fixes when
  // so. `known` is every name the file has for its kind.
  internal static bool UnknownElsewhere(string what, string name, Span span, DiagnosticBag diagnostics,
    IEnumerable<string> known)
  {
    if (name.Contains('.'))
    {
      return false;
    }

    var written = known
      .Where(k => k.EndsWith($".{name}", StringComparison.Ordinal) && !k.StartsWith($"{Runtime.Modules.Root}.", StringComparison.Ordinal))
      .Order(StringComparer.Ordinal)
      .ToList();
    if (written.Count > 0)
    {
      diagnostics.Report($"unknown {what} '{name}'", span,
        hint: $"did you mean {string.Join(" or ", written.Select(w => $"'{w}'"))}?",
        fixes: [.. written.Select(w => new DiagnosticFix($"Write '{w}'", [new TextChange(span, w)]))]);
      return true;
    }

    var homes = Pipeline.StandardModuleNames
      .Where(m => m.Value.Contains(name) && !Pipeline.IsStandardLibraryOnly(m.Key))
      .Select(m => m.Key)
      .Order(StringComparer.Ordinal)
      .ToList();
    if (homes.Count == 0)
    {
      return false;
    }

    var fixes = new List<DiagnosticFix>();
    foreach (var home in homes)
    {
      var last = home.Split('.')[^1];
      if (diagnostics.UseInsertion is { } at)
      {
        fixes.Add(new DiagnosticFix($"Add 'use {home}' and write '{last}.{name}'",
          [new TextChange(Span.Empty(at.Position), $"use {home}\n{at.After}"), new TextChange(span, $"{last}.{name}")]));
        fixes.Add(new DiagnosticFix($"Add 'use {home}.{name}'",
          [new TextChange(Span.Empty(at.Position), $"use {home}.{name}\n{at.After}")]));
      }

      fixes.Add(new DiagnosticFix($"Write '{home}.{name}'", [new TextChange(span, $"{home}.{name}")]));
    }

    diagnostics.Report($"unknown {what} '{name}'", span,
      hint: $"it is {string.Join(" or ", homes.Select(h => $"'{h}.{name}'"))}: add 'use {homes[0]}'",
      fixes: fixes);
    return true;
  }

  // `LogLine[int]`: a type argument for each of a struct's or enum's type
  // parameters; a wrong count is reported, and missing ones are unknown.
  private static TypeSymbol[] TypeArguments(NamedType named, string name, IReadOnlyList<string> declared,
    IReadOnlySet<string> typeParameters, DiagnosticBag diagnostics,
    IReadOnlyDictionary<string, StructDefinition>? structs, IReadOnlyDictionary<string, EnumDefinition>? enums,
    IReadOnlyDictionary<string, TypeAliasDefinition>? aliases)
  {
    var arguments = (named.Arguments ?? []).Select(a => FromNode(a, typeParameters, diagnostics, structs, enums, aliases)).ToList();
    var expected = declared.Count;
    if (arguments.Count != expected)
    {
      diagnostics.Report(expected == 0
          ? $"'{name}' takes no type arguments"
          : $"'{name}' takes {expected} type argument{(expected == 1 ? "" : "s")}: "
            + $"{name}[{string.Join(", ", declared)}]",
        named.Span);
    }

    return [.. Enumerable.Range(0, expected).Select(i => i < arguments.Count ? arguments[i] : Unknown)];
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

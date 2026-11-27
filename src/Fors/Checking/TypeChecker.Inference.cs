namespace Fors.Checking;

// Inferring the types the checker can't tell where they are made, from how
// the values are used later, as Rust does: `[] -> mut xs` is a list of
// something, and `xs >> push(1) => xs` says the something is an int.
//
// A type not known yet is a hole: an `unknown` of its own, made fresh where
// an empty list or map, a `none -> mut x` or a generic call nothing pins down
// leaves one. It is equal to TypeSymbol.Unknown by value, so every rule of
// the checker treats it as before, fitting anything and never an error; the
// checker tells holes apart by identity, and `Expect`, where a value is
// checked against what is wanted, fills one in (`Infer`) when the other side
// says what it is. Reading a name gives its type with what is known so far
// put in (`Resolve`), so code after the inference is checked against it, and
// at the end of a check every recorded type is resolved, for the editor's
// hovers and hints and for the native backend. A hole nothing ever fills
// stays `unknown`, as before.
internal partial class TypeChecker
{
  // Every hole made, and what it was found to be (null while open).
  private readonly Dictionary<TypeSymbol, TypeSymbol?> _holes = new(ReferenceEqualityComparer.Instance);

  private TypeSymbol NewHole()
  {
    var hole = new PrimitiveTypeSymbol("unknown");
    _holes[hole] = null;
    return hole;
  }

  // `none -> mut best`: an optional of a type the later assignments tell.
  private TypeSymbol NewOptionalHole() => new OptionalTypeSymbol(NewHole());

  private bool IsHole(TypeSymbol type) => _holes.ContainsKey(type);

  // An optional of a hole still open, as reading a value of that type gives
  // it: an `unknown` of its own, as free as the hole, standing for the
  // optional, so a name bound from it (`job >> then j`) or a recorded type
  // becomes an optional again once the hole is filled. Kept both ways, one
  // per hole, so it stays the same object.
  private readonly Dictionary<TypeSymbol, TypeSymbol> _optionalHoles = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<TypeSymbol, TypeSymbol> _optionalOfHole = new(ReferenceEqualityComparer.Instance);

  private TypeSymbol OptionalOfHole(TypeSymbol hole)
  {
    if (!_optionalOfHole.TryGetValue(hole, out var optional))
    {
      optional = new PrimitiveTypeSymbol("unknown");
      _optionalOfHole[hole] = optional;
      _optionalHoles[optional] = hole;
    }

    return optional;
  }

  // The type as an optional, when it is an optional of an open hole: for
  // what takes an optional apart (`if x -> y`, `?`, `?>>`, a match's none
  // arm, narrowing), which then sees the hole inside.
  private TypeSymbol Seen(TypeSymbol type) =>
    IsOptionalOfHole(type, out var hole) ? new OptionalTypeSymbol(hole) : type;

  // The hole an optional of an open hole stands for an optional of, when
  // the type is one.
  private bool IsOptionalOfHole(TypeSymbol type, out TypeSymbol hole) =>
    _optionalHoles.TryGetValue(type, out hole!);

  // A hole that is still open, after following what filled holes stand for.
  private bool IsOpenHole(TypeSymbol type) => IsHole(type) && _holes[type] is null;

  // The type with every filled hole replaced by what it stands for. An
  // optional of an open hole is the hole itself, as `unknown?` is `unknown`,
  // so a `none -> mut best` nothing has assigned yet stays as free as it
  // was.
  internal TypeSymbol Resolve(TypeSymbol type)
  {
    if (_holes.Count == 0)
    {
      return type;
    }

    switch (type)
    {
      case PrimitiveTypeSymbol when _holes.TryGetValue(type, out var filled):
        return filled is null ? type : Resolve(filled);
      case PrimitiveTypeSymbol when _optionalHoles.TryGetValue(type, out var of):
      {
        var inner = Resolve(of);
        return IsOpenHole(inner) ? OptionalOfHole(inner) : TypeSymbol.Optional(inner);
      }
      case OptionalTypeSymbol t:
      {
        var inner = Resolve(t.Inner);
        return IsOpenHole(inner) ? OptionalOfHole(inner) : TypeSymbol.Optional(inner);
      }
      case ListTypeSymbol t:
        return new ListTypeSymbol(Resolve(t.Element));
      case SetTypeSymbol t:
        return new SetTypeSymbol(Resolve(t.Element));
      case MapTypeSymbol t:
        return new MapTypeSymbol(Resolve(t.Key), Resolve(t.Value));
      case TupleTypeSymbol t:
        return new TupleTypeSymbol([.. t.Elements.Select(Resolve)]);
      case FunctionTypeSymbol t:
        return new FunctionTypeSymbol([.. t.Parameters.Select(Resolve)], Resolve(t.ReturnType));
      case StructTypeSymbol { TypeArguments.Count: > 0 } t:
        return new StructTypeSymbol(t.Definition, [.. t.TypeArguments.Select(Resolve)]);
      case EnumTypeSymbol { TypeArguments.Count: > 0 } t:
        return new EnumTypeSymbol(t.Definition, [.. t.TypeArguments.Select(Resolve)]);
      default:
        return type;
    }
  }

  // Fills in the open holes of either side from what the other side has in
  // the same place: a value of actual's type is going where expected's is
  // wanted. A hole is only filled with a type that says something (not
  // unknown or never), and never with one holding itself.
  private void Infer(TypeSymbol expected, TypeSymbol actual)
  {
    if (_holes.Count == 0)
    {
      return;
    }

    // An optional of an open hole: an open hole on the other side is that
    // optional; another optional, what they hold; anything else, the hole,
    // as before it was told apart.
    if (IsOptionalOfHole(Follow(expected), out var expectedHole))
    {
      InferOptionalOfHole(expectedHole, Follow(actual));
      return;
    }

    if (IsOptionalOfHole(Follow(actual), out var actualHole))
    {
      InferOptionalOfHole(actualHole, Follow(expected));
      return;
    }

    expected = Follow(expected);
    actual = Follow(actual);
    if (IsOpenHole(expected))
    {
      Fill(expected, actual);
      return;
    }

    if (IsOpenHole(actual))
    {
      Fill(actual, expected);
      return;
    }

    switch (expected, actual)
    {
      case (OptionalTypeSymbol e, OptionalTypeSymbol a):
        Infer(e.Inner, a.Inner);
        break;
      case (OptionalTypeSymbol e, _) when actual != TypeSymbol.None:
        Infer(e.Inner, actual);
        break;
      case (ListTypeSymbol e, ListTypeSymbol a):
        Infer(e.Element, a.Element);
        break;
      case (SetTypeSymbol e, SetTypeSymbol a):
        Infer(e.Element, a.Element);
        break;
      case (MapTypeSymbol e, MapTypeSymbol a):
        Infer(e.Key, a.Key);
        Infer(e.Value, a.Value);
        break;
      case (TupleTypeSymbol e, TupleTypeSymbol a) when e.Elements.Count == a.Elements.Count:
        for (var i = 0; i < e.Elements.Count; i++)
        {
          Infer(e.Elements[i], a.Elements[i]);
        }

        break;
      case (FunctionTypeSymbol e, FunctionTypeSymbol a) when e.Parameters.Count == a.Parameters.Count:
        for (var i = 0; i < e.Parameters.Count; i++)
        {
          Infer(a.Parameters[i], e.Parameters[i]);
        }

        Infer(e.ReturnType, a.ReturnType);
        break;
      case (StructTypeSymbol e, StructTypeSymbol a) when ReferenceEquals(e.Definition, a.Definition):
        InferArguments(e.TypeArguments, a.TypeArguments);
        break;
      case (EnumTypeSymbol e, EnumTypeSymbol a) when ReferenceEquals(e.Definition, a.Definition):
        InferArguments(e.TypeArguments, a.TypeArguments);
        break;
    }
  }

  // The type two values both fit (TypeSymbol.Join), with each side's holes
  // filled from it: in `[[1], []]` or `if c { [] } else { [1] }`, the empty
  // list is a list of ints too.
  private TypeSymbol? JoinInferring(TypeSymbol a, TypeSymbol b)
  {
    if (TypeSymbol.Join(a, b) is not { } joined)
    {
      return null;
    }

    Infer(joined, a);
    Infer(joined, b);
    return Resolve(joined);
  }

  private void InferArguments(IReadOnlyList<TypeSymbol> expected, IReadOnlyList<TypeSymbol> actual)
  {
    for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
    {
      Infer(expected[i], actual[i]);
    }
  }

  private void InferOptionalOfHole(TypeSymbol hole, TypeSymbol other)
  {
    if (IsOpenHole(other))
    {
      Fill(other, new OptionalTypeSymbol(hole));
    }
    else
    {
      Infer(hole, other is OptionalTypeSymbol o ? o.Inner : other);
    }
  }

  // A filled hole's type, followed until it is something else or an open
  // hole.
  private TypeSymbol Follow(TypeSymbol type)
  {
    while (_holes.TryGetValue(type, out var filled) && filled is not null)
    {
      type = filled;
    }

    return type;
  }

  private void Fill(TypeSymbol hole, TypeSymbol type)
  {
    if (ReferenceEquals(hole, type) || type == TypeSymbol.Never || type == TypeSymbol.Unknown && !IsHole(type)
        || Holds(type, hole))
    {
      return;
    }

    _holes[hole] = type;
  }

  // Whether the type has the hole somewhere inside it.
  private bool Holds(TypeSymbol type, TypeSymbol hole)
  {
    type = Follow(type);
    if (IsOptionalOfHole(type, out var of))
    {
      return Holds(of, hole);
    }

    return ReferenceEquals(type, hole) || type switch
    {
      OptionalTypeSymbol t => Holds(t.Inner, hole),
      ListTypeSymbol t => Holds(t.Element, hole),
      SetTypeSymbol t => Holds(t.Element, hole),
      MapTypeSymbol t => Holds(t.Key, hole) || Holds(t.Value, hole),
      TupleTypeSymbol t => t.Elements.Any(e => Holds(e, hole)),
      FunctionTypeSymbol t => t.Parameters.Any(p => Holds(p, hole)) || Holds(t.ReturnType, hole),
      StructTypeSymbol t => t.TypeArguments.Any(a => Holds(a, hole)),
      EnumTypeSymbol t => t.TypeArguments.Any(a => Holds(a, hole)),
      _ => false,
    };
  }

  // A generic call's bindings with a fresh hole for each of the callee's
  // type parameters the arguments didn't tell, so what the call gives can
  // still be inferred from how it is used (`fn empty[T](): [T]`, then
  // `empty() -> mut xs`). The bindings the editor and the trait dictionaries
  // read are left as they were.
  private Dictionary<string, TypeSymbol> WithHoles(Dictionary<string, TypeSymbol> bindings, TypeSymbol signature)
  {
    var withHoles = new Dictionary<string, TypeSymbol>(bindings);
    foreach (var name in TypeParametersIn(signature))
    {
      withHoles.TryAdd(name, NewHole());
    }

    return withHoles;
  }

  internal static IEnumerable<string> TypeParametersIn(TypeSymbol type) => type switch
  {
    TypeParameterSymbol t => [t.Name],
    OptionalTypeSymbol t => TypeParametersIn(t.Inner),
    ListTypeSymbol t => TypeParametersIn(t.Element),
    SetTypeSymbol t => TypeParametersIn(t.Element),
    MapTypeSymbol t => TypeParametersIn(t.Key).Concat(TypeParametersIn(t.Value)),
    TupleTypeSymbol t => t.Elements.SelectMany(TypeParametersIn),
    FunctionTypeSymbol t => t.Parameters.SelectMany(TypeParametersIn).Concat(TypeParametersIn(t.ReturnType)),
    StructTypeSymbol t => t.TypeArguments.SelectMany(TypeParametersIn),
    EnumTypeSymbol t => t.TypeArguments.SelectMany(TypeParametersIn),
    _ => [],
  };

  // `x ?? fallback` where x is an optional of a hole still open: the
  // fallback is checked against what the hole turns out to be, at the end,
  // so it doesn't decide the type itself.
  private readonly List<(TypeSymbol Hole, TypeSymbol Fallback, Span Span)> _pendingFallbacks = [];

  private void CheckPendingFallbacks()
  {
    foreach (var (hole, fallback, span) in _pendingFallbacks)
    {
      var type = Resolve(hole);
      if (!IsOpenHole(type) && !IsOptionalOfHole(type, out _))
      {
        Expect(type, Resolve(fallback), span);
      }
    }

    _pendingFallbacks.Clear();
  }

  // At the end of a check, every recorded type with what was inferred put
  // in, for hovers, hints, completion and the native backend.
  private void ResolveRecords()
  {
    if (_holes.Count == 0)
    {
      return;
    }

    for (var i = 0; i < _symbols.Count; i++)
    {
      _symbols[i] = _symbols[i] with { Type = Resolve(_symbols[i].Type) };
    }

    for (var i = 0; i < _locals.Count; i++)
    {
      _locals[i] = _locals[i] with { Type = Resolve(_locals[i].Type) };
    }

    for (var i = 0; i < _binds.Count; i++)
    {
      _binds[i] = _binds[i] with { Type = Resolve(_binds[i].Type) };
    }

    for (var i = 0; i < _stages.Count; i++)
    {
      _stages[i] = _stages[i] with { Type = Resolve(_stages[i].Type) };
    }

    foreach (var expression in _expressionTypes.Keys.ToList())
    {
      _expressionTypes[expression] = Resolve(_expressionTypes[expression]);
    }
  }
}

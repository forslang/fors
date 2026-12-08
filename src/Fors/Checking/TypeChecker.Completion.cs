using Fors.Syntax;

namespace Fors.Checking;

// What the editor asks of the checker while completing after a pipe:
// `xs >> |` is checked with a probe name standing for the stage being
// typed, whose call records the type of the value piped into it, and the
// functions able to take that value first are listed.
internal partial class TypeChecker
{
  // No program can mean this name, so a call of it is only ever the probe.
  internal const string PipeProbe = "__fors_completion_probe";

  // The type of the value piped into the probe, once the file is checked.
  internal TypeSymbol? PipedIntoProbe { get; private set; }

  // `x >> probe(…)`: the piped value is checked (and the other arguments,
  // for what they record), the call itself means nothing.
  private bool CheckedProbe(CallExpression e)
  {
    if (e is not { Callee: NameExpression { Name: PipeProbe } })
    {
      return false;
    }

    for (var i = 0; i < e.Arguments.Count; i++)
    {
      var type = CheckExpression(e.Arguments[i]);
      if (i == 0 && e.IsPiped)
      {
        PipedIntoProbe = type;
      }
    }

    return true;
  }

  // Every function the file can reach that takes a value of the type piped
  // into the probe first: by its bare name (Module null: the prelude's, the
  // file's own, those a `use` brought in) or by its module's full path.
  // Anything says its first parameter takes any value (`print[T](value: T)`),
  // which an editor ranks below those made for the type.
  internal IReadOnlyList<(string? Module, string Name, bool Anything)> PipeTargets()
  {
    if (PipedIntoProbe is not { } probe)
    {
      return [];
    }

    var piped = Resolve(probe);
    if (IsVague(piped))
    {
      return [];
    }

    var found = new List<(string?, string, bool)>();
    foreach (var (name, variable) in Globals)
    {
      if (Takes(variable, piped) is { } anything)
      {
        found.Add((null, name, anything));
      }
    }

    foreach (var (path, variable) in _moduleNatives)
    {
      var dot = path.LastIndexOf('.');
      if (dot > 0 && Takes(variable, piped) is { } anything)
      {
        found.Add((path[..dot], path[(dot + 1)..], anything));
      }
    }

    return found;
  }

  // A value nothing is known about fits every function, so nothing is
  // worth narrowing the list to.
  private static bool IsVague(TypeSymbol type) =>
    type is PrimitiveTypeSymbol { Name: "unknown" or "never" } || type == TypeSymbol.Unknown;

  // Whether the function takes the value first: null if not, otherwise
  // whether it takes any value there.
  private bool? Takes(Variable variable, TypeSymbol piped)
  {
    if (variable.TraitFunction is { } trait)
    {
      return FindImpl(trait.Trait, piped) is not null
        && trait.Trait.Declaration.Functions[trait.Index].Parameters is [{ Type: NamedType { Name: "Self" } }, ..]
          ? false
          : null;
    }

    IReadOnlyList<FunctionTypeSymbol> shapes = variable.Shapes
      ?? ((variable.Signature ?? variable.Type) is FunctionTypeSymbol single ? [single] : []);
    bool? takes = null;
    for (var i = 0; i < shapes.Count; i++)
    {
      if (shapes[i].Parameters is not [var first, ..])
      {
        continue;
      }

      var bindings = new Dictionary<string, TypeSymbol>();
      Unify(first, piped, bindings);
      if (!TypeSymbol.IsAssignable(TypeSymbol.Substitute(first, bindings), piped))
      {
        continue;
      }

      // `abs[T: Number]` takes only numbers, `sort[T: Ordered]` only lists
      // of what can be ordered.
      var typeParameters = variable.Declarations is { } declarations && i < declarations.Count
        ? declarations[i].TypeParameters
        : variable.Function?.TypeParameters ?? [];
      var constrained = typeParameters.Where(t => t.Constraints.Count > 0).ToList();
      if (constrained.Any(t => bindings.TryGetValue(t.Name, out var bound) && !Satisfies(bound, t.Constraints)))
      {
        continue;
      }

      // a bare `T`, or a `T?` taking a value that is never none
      // (`expect`), is made for no type in particular
      var anything = first is TypeParameterSymbol
        || first is OptionalTypeSymbol { Inner: TypeParameterSymbol } && piped is not OptionalTypeSymbol
        || IsVague(first);
      takes = takes is false ? false : anything;
    }

    return takes;
  }

  // The full path a module's alias stands for in this file.
  internal string ModulePathOf(string alias) => _moduleAliases.GetValueOrDefault(alias, alias);

  private bool Satisfies(TypeSymbol type, IReadOnlyList<NamedType> constraints) =>
    IsVague(type) || constraints.All(c => c.Name switch
    {
      "Ordered" => IsOrdered(type),
      "Number" => type == TypeSymbol.Int || type == TypeSymbol.Float,
      _ => LookupTrait(c) is not { } trait || FindImpl(trait, type) is not null,
    });
}

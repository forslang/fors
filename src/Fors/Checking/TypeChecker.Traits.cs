using Fors.Syntax;

namespace Fors.Checking;

// A trait: the functions a type can have, written over Self.
internal sealed class TraitDefinition(string name, TraitDeclaration declaration)
{
  public string Name { get; } = name;

  // The checker of the file declaring it, which an impl from another file
  // writes into (see TypeChecker.NoteWrite).
  public TypeChecker? Owner { get; init; }

  public TraitDeclaration Declaration { get; } = declaration;

  // Each function's signature, Self being a type parameter.
  public List<(string Name, FunctionTypeSymbol Signature)> Functions { get; } = [];

  // The impls, by the type they are for: a built-in type's name, or a
  // struct's or enum's definition, which may have one impl per set of type
  // arguments (`Box[int]` and `Box[string]`).
  public Dictionary<object, List<ImplInfo>> Impls { get; } = [];

  public void Add(object key, ImplInfo impl)
  {
    if (!Impls.TryGetValue(key, out var impls))
    {
      Impls[key] = impls = [];
    }

    impls.Add(impl);
  }

  // Takes an impl Add registered off again (see TypeChecker.UndoTraitWrites).
  public void Remove(object key, ImplInfo impl)
  {
    var impls = Impls[key];
    impls.Remove(impl);
    if (impls.Count == 0)
    {
      Impls.Remove(key);
    }
  }
}

// `impl Show for Point`: its functions in the trait's order, null for one
// it leaves out.
internal sealed record ImplInfo(TraitDefinition Trait, TypeSymbol Type, ImplDeclaration Declaration,
  IReadOnlyList<FunctionDeclaration?> Functions)
{
  // A conditional impl's type parameters' traits, in order (`T: Jsonable`
  // for `impl[T: Jsonable] Jsonable for [T]`); Ordered among them only
  // checked. Empty for an impl for one type.
  public IReadOnlyList<(string TypeParameter, TraitDefinition Trait, string Written)> Conditions { get; init; } = [];

  public bool IsConditional => Declaration.TypeParameters.Count > 0;
}

// A trait's function as a name: which trait, and its place there.
internal sealed record TraitFunctionInfo(TraitDefinition Trait, int Index);

// Traits: `trait Show { fn show(value: Self): string }` declares functions
// a type can have, `impl Show for Point { … }` gives their bodies for
// Point, and `fn f[T: Show](x: T)` may call them on its T. A call is
// resolved here: to an impl when the type is known, or, inside a generic
// function, to the dictionary of functions its caller passes for T.
internal partial class TypeChecker
{
  private readonly Dictionary<string, TraitDefinition> _traits = [];

  // The traits by the names this file uses for them, for the native
  // backend, which finds a trait call's impl from the type it is used with.
  internal IReadOnlyDictionary<string, TraitDefinition> Traits => _traits;

  // The constraints of each of the program's own generic functions, in
  // the order of their type parameters and then as written: what a call
  // must pass dictionaries for.
  private readonly Dictionary<FunctionDeclaration, List<(string TypeParameter, TraitDefinition Trait, string Written)>>
    _functionConstraints = new(ReferenceEqualityComparer.Instance);

  // While a generic function's body is checked: the traits each of its type
  // parameters has, with their names as written.
  private Dictionary<string, List<(TraitDefinition Trait, string Written)>> _constraints = [];

  private readonly Dictionary<Expression, TraitTarget> _traitTargets = new(ReferenceEqualityComparer.Instance);

  private readonly Dictionary<CallExpression, IReadOnlyList<DictionarySource>> _traitDictionaries =
    new(ReferenceEqualityComparer.Instance);

  // Where each use of a trait's function goes.
  internal IReadOnlyDictionary<Expression, TraitTarget> TraitTargets => _traitTargets;

  // The dictionaries each call to a generic function with traits passes.
  internal IReadOnlyDictionary<CallExpression, IReadOnlyList<DictionarySource>> TraitDictionaries =>
    _traitDictionaries;

  private readonly List<CheckedTraitCall> _traitCalls = [];

  // Every call to a trait's function, finished or not, for hover and
  // signature help: what it is for this call.
  internal IReadOnlyList<CheckedTraitCall> TraitCalls => [.. _traitCalls.Where(c => !c.Span.IsDerived)];

  // The traits the file can name bare, and its trait functions, for
  // completion.
  internal IEnumerable<(string Name, TraitDefinition Trait)> TraitNames =>
    _traits.Where(t => !t.Key.Contains('.')).Select(t => (t.Key, t.Value));

  internal IEnumerable<(string Name, TraitFunction Function)> TraitFunctionNames =>
    Globals.Where(g => g.Value.TraitFunction is not null)
      .Select(g => (g.Key, TraitFunctionDeclaration(g.Value.TraitFunction!)));

  private static TraitFunction TraitFunctionDeclaration(TraitFunctionInfo info) =>
    info.Trait.Declaration.Functions.First(f => f.Name == info.Trait.Functions[info.Index].Name);

  // The callee of the call being checked, so a trait's function named there
  // isn't taken as a value.
  private Expression? _callee;

  private static readonly IReadOnlySet<string> SelfOnly = new HashSet<string> { "Self" };

  // Every trait and its functions' signatures, after the types, so a
  // signature may name any of them; each function is a name of the file.
  private void RegisterTraits()
  {
    foreach (var declaration in _program.Traits)
    {
      if (declaration.Name == "")
      {
        continue;
      }

      if (_traits.ContainsKey(declaration.Name) || _structs.ContainsKey(declaration.Name)
                                                 || _enumTypes.ContainsKey(declaration.Name))
      {
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan);
        continue;
      }

      if (!IsPreludeFile && _prelude?.Traits.Any(t => t.Name == declaration.Name) == true)
      {
        _diagnostics.Report($"'{declaration.Name}' is the standard library's trait", declaration.NameSpan,
          hint: "give yours another name");
        continue;
      }

      var trait = new TraitDefinition(declaration.Name, declaration) { Owner = this };
      _traits[declaration.Name] = trait;
      Record(declaration.NameSpan, declaration.Name,
        new Variable(TypeSymbol.Unknown, false, SymbolKind.Trait, declaration.NameSpan));
      foreach (var function in declaration.Functions)
      {
        MarkTypeNames(function.ReturnType);
        foreach (var parameter in function.Parameters)
        {
          MarkTypeNames(parameter.Type);
        }

        var signature = FunctionType(function.Parameters, function.ReturnType, SelfOnly, _diagnostics, _structs,
          _enumTypes, _typeAliases);
        if (!signature.Parameters.Append(signature.ReturnType).Any(MentionsSelf))
        {
          _diagnostics.Report($"'{function.Name}' doesn't use Self, so no type could be told from it",
            function.NameSpan, hint: "give it a parameter or return type of type Self");
        }

        if (Globals.ContainsKey(function.Name) && Globals[function.Name].Declarations is null)
        {
          _diagnostics.Report($"'{function.Name}' is already defined", function.NameSpan);
          continue;
        }

        var index = trait.Functions.Count;
        trait.Functions.Add((function.Name, signature));
        var variable = new Variable((FunctionTypeSymbol)TypeSymbol.Substitute(signature, NoBindings), false,
          SymbolKind.Function, function.NameSpan, Signature: signature,
          TraitFunction: new TraitFunctionInfo(trait, index));
        Globals[function.Name] = variable;
        Record(function.NameSpan, function.Name, variable);
      }
    }
  }

  private readonly ProgramNode? _prelude = prelude;

  // The prelude's Ordered, which a type has by its kind or by deriving it,
  // never by an impl, and Number, which only ints and floats implement.
  private TraitDefinition? _ordered;

  private TraitDefinition? _number;

  // Checking the prelude file itself (parsed again, by a test or the
  // editor), whose traits are its own.
  private bool IsPreludeFile =>
    _prelude is not null && library && _prelude.Traits.Count > 0
    && _prelude.Traits.All(t => _program.Traits.Any(p => p.Name == t.Name));

  // The prelude's traits and impls, visible everywhere as its natives are; a
  // function of the program's own may take a trait function's name.
  private void RegisterPreludeTraits()
  {
    if (_prelude is null)
    {
      return;
    }

    var own = IsPreludeFile;
    foreach (var declaration in _prelude.Traits)
    {
      if (own)
      {
        _ordered = declaration.Name == "Ordered" ? _traits.GetValueOrDefault("Ordered") : _ordered;
        _number = declaration.Name == "Number" ? _traits.GetValueOrDefault("Number") : _number;
        continue;
      }

      var trait = new TraitDefinition(declaration.Name, declaration) { Owner = this };
      _traits.TryAdd(declaration.Name, trait);
      foreach (var function in declaration.Functions)
      {
        var signature = FunctionType(function.Parameters, function.ReturnType, SelfOnly, new DiagnosticBag());
        var index = trait.Functions.Count;
        trait.Functions.Add((function.Name, signature));
        Globals.TryAdd(function.Name, new Variable((FunctionTypeSymbol)TypeSymbol.Substitute(signature, NoBindings),
          false, SymbolKind.Function, function.NameSpan, Signature: signature,
          TraitFunction: new TraitFunctionInfo(trait, index)));
      }

      _ordered = declaration.Name == "Ordered" ? trait : _ordered;
      _number = declaration.Name == "Number" ? trait : _number;
    }

    if (own)
    {
      return;
    }

    foreach (var impl in _prelude.Impls)
    {
      if (!_traits.TryGetValue(impl.Trait.Name, out var trait) || !_prelude.Traits.Contains(trait.Declaration))
      {
        continue;
      }

      var type = TypeSymbol.FromNode(impl.Type, NoTypeParameters, new DiagnosticBag());
      if (ImplKey(type) is not { } key)
      {
        continue;
      }

      var functions = trait.Functions.Select(f => impl.Functions.FirstOrDefault(i => i.Name == f.Name)).ToList();
      trait.Add(key, new ImplInfo(trait, type, impl, functions));
    }
  }

  // Whether a type has an order: by its kind, as a type parameter with
  // Ordered or Number, or as a struct or enum deriving Ordered whose fields
  // or cases' values have one. Unknown never reports.
  // visiting holds the struct and enum types being looked into, with their
  // type arguments (a Pos[int] and a Pos[fn(int): int] are both checked), so
  // a type holding itself ends; one that keeps growing (`B[T]` holding a
  // `B[[T]]`) ends at a cap.
  private bool IsOrdered(TypeSymbol type) => IsOrdered(type, new HashSet<object>());

  private bool IsOrdered(TypeSymbol type, HashSet<object> visiting)
  {
    if (type == TypeSymbol.Int || type == TypeSymbol.Float || type == TypeSymbol.String || type == TypeSymbol.Bool
        || type == TypeSymbol.Bytes || type == TypeSymbol.Unknown || type == TypeSymbol.Never)
    {
      return true;
    }

    switch (type)
    {
      case TupleTypeSymbol tuple:
        return tuple.Elements.All(e => IsOrdered(e, visiting));
      case ListTypeSymbol list:
        return IsOrdered(list.Element, visiting);
      case SetTypeSymbol set:
        return IsOrdered(set.Element, visiting);
      case TypeParameterSymbol parameter:
        return HasConstraint(parameter.Name, _ordered) || HasConstraint(parameter.Name, _number);
      case StructTypeSymbol { Definition.HandOrdered: true }:
      case EnumTypeSymbol { Definition.HandOrdered: true }:
        return true;
      case StructTypeSymbol s when Derives(s.Definition.Declaration.Derives):
        return !visiting.Add(s) || visiting.Count > 64 || s.Fields.All(f => IsOrdered(f.Type, visiting));
      case EnumTypeSymbol e when Derives(e.Definition.Declaration.Derives):
        return !visiting.Add(e) || visiting.Count > 64
               || e.Definition.Cases.All(c => e.ValueTypes(c).All(t => IsOrdered(t, visiting)));
      default:
        return false;
    }
  }

  private static bool Derives(IReadOnlyList<NamedType> derives) => derives.Any(d => d.Name == "Ordered");

  // One trait: each file's checker makes its own definition of the
  // prelude's Ordered and Number, so a constraint from another module is
  // told by the declaration they share.
  private static bool SameTrait(TraitDefinition? a, TraitDefinition? b) =>
    ReferenceEquals(a, b) || (a is not null && b is not null && ReferenceEquals(a.Declaration, b.Declaration));

  private bool HasConstraint(string typeParameter, TraitDefinition? trait) =>
    trait is not null && _constraints.TryGetValue(typeParameter, out var traits)
                      && traits.Any(t => SameTrait(t.Trait, trait));

  // A type parameter whose values are numbers: arithmetic works on it.
  private bool IsNumberParameter(TypeSymbol type) =>
    type is TypeParameterSymbol parameter && HasConstraint(parameter.Name, _number);

  private void ReportUnordered(TypeSymbol type, Span span, string? needs = null)
  {
    var derives = type switch
    {
      StructTypeSymbol s => (bool?)Derives(s.Definition.Declaration.Derives),
      EnumTypeSymbol e => Derives(e.Definition.Declaration.Derives),
      _ => null,
    };
    _diagnostics.Report($"{type} isn't ordered{(needs is null ? "" : $", which '{needs}' needs")}", span,
      hint: derives switch
      {
        true => "it derives Ordered, but what it holds isn't ordered",
        false => $"derive it: {(type is StructTypeSymbol ? "struct" : "enum")} {type}: Ordered, or write impl Ordered for {type}",
        null => "ints, floats, text, bools, and tuples and lists of them are ordered",
      },
      fixes: derives == false ? OrderedFixes(type) : type is TypeParameterSymbol p ? RequireFixes(p.Name, null) : null);
  }

  private static bool MentionsSelf(TypeSymbol type) => type switch
  {
    TypeParameterSymbol { Name: "Self" } => true,
    ListTypeSymbol t => MentionsSelf(t.Element),
    SetTypeSymbol t => MentionsSelf(t.Element),
    MapTypeSymbol t => MentionsSelf(t.Key) || MentionsSelf(t.Value),
    OptionalTypeSymbol t => MentionsSelf(t.Inner),
    TupleTypeSymbol t => t.Elements.Any(MentionsSelf),
    FunctionTypeSymbol t => t.Parameters.Any(MentionsSelf) || MentionsSelf(t.ReturnType),
    StructTypeSymbol t => t.TypeArguments.Any(MentionsSelf),
    EnumTypeSymbol t => t.TypeArguments.Any(MentionsSelf),
    _ => false,
  };

  // The pub traits a `use` of a module brings in: every one under the
  // module's name (`shapes.Show`), or one by itself (`Show`, or its
  // rename), which brings its functions in too, as an enum brings its cases.
  private void UseTraits(UseDeclaration use, string path)
  {
    if (use.Items is not null)
    {
      if (_imports.TryGetValue(path, out var listed))
      {
        foreach (var item in use.Items)
        {
          UseTrait(listed, path, item.Name.Text, item.Alias ?? item.Name);
        }
      }

      return;
    }

    if (_imports.TryGetValue(path, out var whole))
    {
      var alias = (use.Alias ?? use.Path[^1]).Text;
      foreach (var (name, trait) in whole.Traits)
      {
        _traits.TryAdd($"{alias}.{name}", trait);
      }

      return;
    }

    var dot = path.LastIndexOf('.');
    if (dot > 0 && _imports.TryGetValue(path[..dot], out var module))
    {
      UseTrait(module, path[..dot], use.Path[^1].Text, use.Alias ?? use.Path[^1]);
    }
  }

  private void UseTrait(ModuleTypes module, string path, string name, UseName usedName)
  {
    var used = usedName.Text;
    if (used == "" || !module.Traits.TryGetValue(name, out var trait))
    {
      return;
    }

    // Ordered and Number are the standard library's, and only those take no
    // dictionary or every number, whatever a file calls its own.
    if (_prelude?.Traits.Any(t => t.Name == used) == true && !SameTrait(trait, _traits.GetValueOrDefault(used)))
    {
      _diagnostics.Report($"'{used}' is the standard library's trait", usedName.Span,
        hint: $"bring it in under another name: -> {name}");
      return;
    }

    _traits.TryAdd(used, trait);
    foreach (var (function, _) in trait.Functions)
    {
      if (_moduleNatives.TryGetValue($"{path}.{function}", out var variable))
      {
        Globals.TryAdd(function, variable);
      }
    }
  }

  private TraitDefinition? LookupTrait(NamedType name)
  {
    if (_traits.TryGetValue(name.Name, out var trait))
    {
      Record(name.Span, name.Name, new Variable(TypeSymbol.Unknown, false, SymbolKind.Trait,
        trait.Declaration.NameSpan));

      // the `use` that brought the trait, or its module, in is used
      var dot = name.Name.IndexOf('.');
      _usedUseNames.Add(dot < 0 ? name.Name : name.Name[..dot]);
      return trait;
    }

    if (!TypeSymbol.UnknownElsewhere("trait", name.Name, name.Span, _diagnostics, _traits.Keys))
    {
      _diagnostics.ReportNear($"unknown trait '{name.Name}'", name.Span, name.Name, _traits.Keys);
    }

    return null;
  }

  // A generic function's traits, checked to exist and kept for its calls.
  private void RegisterConstraints(FunctionDeclaration function)
  {
    var constraints = new List<(string, TraitDefinition, string)>();
    foreach (var parameter in function.TypeParameters)
    {
      foreach (var name in parameter.Constraints)
      {
        if (LookupTrait(name) is { } trait)
        {
          constraints.Add((parameter.Name, trait, name.Name));
        }
      }
    }

    if (constraints.Count > 0)
    {
      _functionConstraints[function] = constraints;
    }
  }

  // Structs and enums may only take traits on their type parameters once
  // a use for it exists; deriving comes with the standard library's traits.
  private void CheckTypeTraits()
  {
    // A hand-written order, marked before anything asks whether a type is
    // ordered (a derive below may hold the type); RegisterImpls checks it.
    foreach (var impl in _program.Impls)
    {
      if (impl.Trait.Name == "Ordered" && impl.Type is NamedType { Arguments: null or [] } named)
      {
        if (_program.Structs.FirstOrDefault(s => s.Name == named.Name) is { } structDeclaration
            && _structs.GetValueOrDefault(structDeclaration.Name) is { } structDefinition)
        {
          structDefinition.HandOrdered = true;
        }
        else if (_program.Enums.FirstOrDefault(e => e.Name == named.Name) is { } enumDeclaration
                 && _enumTable.GetValueOrDefault(enumDeclaration.Name) is { } enumDefinition)
        {
          enumDefinition.HandOrdered = true;
        }
      }
    }

    var typeParameters = _program.Structs.SelectMany(d => d.TypeParameters)
      .Concat(_program.Enums.SelectMany(d => d.TypeParameters));
    foreach (var parameter in typeParameters.Where(p => p.Constraints.Count > 0))
    {
      _diagnostics.Report("only a function's type parameters can have traits", parameter.Constraints[0].Span);
    }

    foreach (var declaration in _program.Structs)
    {
      foreach (var name in declaration.Derives)
      {
        if (CheckDerive(name) && _structs.GetValueOrDefault(declaration.Name) is { } definition)
        {
          // the struct itself counts as ordered here, so only a field that
          // isn't for another reason is blamed (`next: [R]` isn't)
          var self = new StructTypeSymbol(definition, []);
          foreach (var field in definition.Fields.Where(f =>
                     !MentionsTypeParameter(f.Type) && !IsOrdered(f.Type, new HashSet<object> { self })))
          {
            _diagnostics.Report($"{declaration.Name} can't derive Ordered: its field '{field.Name}' is {field.Type}, "
                                + "which isn't ordered", field.NameSpan);
          }
        }
      }
    }

    foreach (var declaration in _program.Enums)
    {
      foreach (var name in declaration.Derives)
      {
        if (CheckDerive(name) && _enumTable.GetValueOrDefault(declaration.Name) is { } definition)
        {
          foreach (var info in definition.Cases)
          {
            var self = new EnumTypeSymbol(definition, []);
            foreach (var type in info.Types.Where(t =>
                       !MentionsTypeParameter(t) && !IsOrdered(t, new HashSet<object> { self })))
            {
              _diagnostics.Report($"{declaration.Name} can't derive Ordered: its case '{info.Name}' holds {type}, "
                                  + "which isn't ordered", info.Declaration.NameSpan);
            }
          }
        }
      }
    }
  }

  // A function whose traits' dictionaries are passed at each call (all but
  // Ordered's) can't be a value of its own.
  private void ReportIfOnlyCallable(Variable variable, string name, Span span)
  {
    var needsDictionaries =
      (variable.Function is { } function && _functionConstraints.TryGetValue(function, out var constraints)
                                          && constraints.Any(c => !SameTrait(c.Trait, _ordered)))
      || (variable.Declarations?.Any(d => d.TypeParameters.Any(p => p.Constraints.Any(c => c.Name != "Ordered")))
          ?? false);
    if (needsDictionaries)
    {
      _diagnostics.Report($"'{name}' needs traits for its types, so it can only be called", span,
        hint: $"wrap it in a lambda: fn(x) {{ x >> {name} }}");
    }
  }

  // Only Ordered can be derived.
  private bool CheckDerive(NamedType name)
  {
    if (LookupTrait(name) is not { } trait)
    {
      return false;
    }

    if (SameTrait(trait, _ordered))
    {
      return true;
    }

    _diagnostics.Report($"'{name.Name}' can't be derived", name.Span,
      hint: $"write an impl {name.Name} for the type instead");
    return false;
  }

  private static bool MentionsTypeParameter(TypeSymbol type) => type switch
  {
    TypeParameterSymbol => true,
    ListTypeSymbol t => MentionsTypeParameter(t.Element),
    SetTypeSymbol t => MentionsTypeParameter(t.Element),
    MapTypeSymbol t => MentionsTypeParameter(t.Key) || MentionsTypeParameter(t.Value),
    OptionalTypeSymbol t => MentionsTypeParameter(t.Inner),
    TupleTypeSymbol t => t.Elements.Any(MentionsTypeParameter),
    FunctionTypeSymbol t => t.Parameters.Any(MentionsTypeParameter) || MentionsTypeParameter(t.ReturnType),
    StructTypeSymbol t => t.TypeArguments.Any(MentionsTypeParameter),
    EnumTypeSymbol t => t.TypeArguments.Any(MentionsTypeParameter),
    _ => false,
  };

  // The constraints of the function whose body is checked, by type parameter.
  private void EnterConstraints(FunctionDeclaration function)
  {
    _constrainedFunction = function;
    _constraints = [];
    if (!_functionConstraints.TryGetValue(function, out var constraints))
    {
      return;
    }

    foreach (var (typeParameter, trait, written) in constraints)
    {
      if (!_constraints.TryGetValue(typeParameter, out var list))
      {
        list = [];
        _constraints[typeParameter] = list;
      }

      list.Add((trait, written));
    }
  }

  // What an impl is keyed by: a built-in type's name, or a struct's or
  // enum's definition (whatever its type arguments); null for any other.
  // Lists, maps, sets, optionals and tuples (of each size) by their shape,
  // for impls such as `impl[T: Jsonable] Jsonable for [T]`.
  private static object? ImplKey(TypeSymbol type) => type switch
  {
    PrimitiveTypeSymbol p when p != TypeSymbol.Unknown && p != TypeSymbol.Never => p.Name,
    StructTypeSymbol s => s.Definition,
    EnumTypeSymbol e => e.Definition,
    ListTypeSymbol => "[T]",
    MapTypeSymbol => "[K: V]",
    SetTypeSymbol => "Set[T]",
    OptionalTypeSymbol => "T?",
    TupleTypeSymbol t => $"({t.Elements.Count})",
    _ => null,
  };

  // The impl of a trait for a type. Impls are keyed by a struct's or enum's
  // definition, so one for `Box[int]` is found for a `Box[string]` too, and
  // the type must fit the one the impl was written for; a conditional impl
  // fits each type of its shape (see Matches).
  internal static ImplInfo? FindImpl(TraitDefinition trait, TypeSymbol type) => FindImplMatch(trait, type)?.Impl;

  // The same, with what a conditional impl's type parameters stand for.
  internal static (ImplInfo Impl, Dictionary<string, TypeSymbol> Bindings)? FindImplMatch(TraitDefinition trait,
    TypeSymbol type)
  {
    if (ImplKey(type) is not { } key || !trait.Impls.TryGetValue(key, out var impls))
    {
      return null;
    }

    if (impls.FirstOrDefault(i => !i.IsConditional && i.Type == type) is { } exact)
    {
      return (exact, []);
    }

    foreach (var impl in impls.Where(i => i.IsConditional))
    {
      var bindings = new Dictionary<string, TypeSymbol>();
      if (Matches(impl.Type, type, bindings))
      {
        return (impl, bindings);
      }
    }

    return impls.FirstOrDefault(i => !i.IsConditional && TypeSymbol.IsAssignable(i.Type, type)) is { } fits
      ? (fits, [])
      : null;
  }

  // Whether a type is of a conditional impl's shape, its type parameters
  // standing for the parts there (`[T]` matches `[Article]`, T being
  // Article). Shapes must be the same: `T?` matches only an optional.
  private static bool Matches(TypeSymbol pattern, TypeSymbol actual, Dictionary<string, TypeSymbol> bindings)
  {
    switch (pattern, actual)
    {
      case (TypeParameterSymbol p, _):
        if (bindings.TryGetValue(p.Name, out var bound))
        {
          return bound == actual;
        }

        bindings[p.Name] = actual;
        return true;
      case (ListTypeSymbol a, ListTypeSymbol b):
        return Matches(a.Element, b.Element, bindings);
      case (SetTypeSymbol a, SetTypeSymbol b):
        return Matches(a.Element, b.Element, bindings);
      case (MapTypeSymbol a, MapTypeSymbol b):
        return Matches(a.Key, b.Key, bindings) && Matches(a.Value, b.Value, bindings);
      case (OptionalTypeSymbol a, OptionalTypeSymbol b):
        return Matches(a.Inner, b.Inner, bindings);
      case (TupleTypeSymbol a, TupleTypeSymbol b):
        return a.Elements.Count == b.Elements.Count
               && a.Elements.Zip(b.Elements).All(pair => Matches(pair.First, pair.Second, bindings));
      case (StructTypeSymbol a, StructTypeSymbol b):
        return ReferenceEquals(a.Definition, b.Definition) && a.TypeArguments.Count == b.TypeArguments.Count
               && a.TypeArguments.Zip(b.TypeArguments).All(pair => Matches(pair.First, pair.Second, bindings));
      case (EnumTypeSymbol a, EnumTypeSymbol b):
        return ReferenceEquals(a.Definition, b.Definition) && a.TypeArguments.Count == b.TypeArguments.Count
               && a.TypeArguments.Zip(b.TypeArguments).All(pair => Matches(pair.First, pair.Second, bindings));
      default:
        return pattern == actual;
    }
  }

  // The dictionaries a conditional impl's type parameters' traits get for
  // the type it was found for (`Article`'s Jsonable, for an [Article]);
  // null when one of them is missing, which is reported.
  private List<DictionarySource>? InnerDictionaries(ImplInfo impl, Dictionary<string, TypeSymbol> bindings,
    string function, Span span)
  {
    var inner = new List<DictionarySource>();
    foreach (var (typeParameter, trait, _) in impl.Conditions)
    {
      var type = bindings.GetValueOrDefault(typeParameter, TypeSymbol.Unknown);
      if (SameTrait(trait, _ordered))
      {
        if (!IsOrdered(type))
        {
          ReportUnordered(type, span, function);
          return null;
        }

        continue;
      }

      if (DictionaryFor(trait, type, typeParameter, function, span) is not { } source)
      {
        return null;
      }

      inner.Add(source);
    }

    return inner;
  }

  private readonly List<(ImplDeclaration Declaration, FunctionDeclaration Function, FunctionTypeSymbol Signature)>
    _implFunctions = [];

  private readonly List<FunctionDeclaration> _defaultImplFunctions = [];

  // The functions an impl gets from its trait's default bodies: each one
  // calls the default with the impl's own dictionary, so the default's calls
  // to the trait's functions go to this impl's. The compiler compiles them
  // as the impl's functions.
  internal IReadOnlyList<FunctionDeclaration> DefaultImplFunctions => _defaultImplFunctions;

  // `fn describe(value: Point): string { describe[Self: Show](value) }`, as
  // nodes: the call's callee is the default and its dictionary this impl's.
  private FunctionDeclaration DefaultImplFunction(ImplDeclaration impl, TraitFunction function,
    FunctionDeclaration defaultBody)
  {
    var span = impl.Trait.Span;
    var callee = new NameExpression(function.Name, span);
    var call = new CallExpression(callee,
      [.. function.Parameters.Select(p => new NameExpression(p.Name, span))], span);
    _traitTargets[callee] = new ImplTarget(defaultBody);
    var wrapper = new FunctionDeclaration(function.Name, span, [], function.Parameters, function.ReturnType,
      new BlockExpression([new ExpressionStatement(call, span)], span), span);
    _defaultImplFunctions.Add(wrapper);
    _defaultCalls[wrapper] = call;
    return wrapper;
  }

  private readonly Dictionary<FunctionDeclaration, CallExpression> _defaultCalls =
    new(ReferenceEqualityComparer.Instance);

  // Each impl: its trait and type, the orphan rule, and that it gives every
  // function of the trait with the trait's signature for that type.
  private void RegisterImpls()
  {
    foreach (var impl in _program.Impls)
    {
      MarkTypeNames(impl.Type);
      foreach (var function in impl.Functions)
      {
        MarkTypeNames(function.ReturnType);
        foreach (var parameter in function.Parameters)
        {
          MarkTypeNames(parameter.Type);
        }
      }

      var trait = LookupTrait(impl.Trait);
      // a conditional impl's type parameters, with their traits
      var typeParameters = TypeParameterNames(impl.TypeParameters);
      var conditions = new List<(string TypeParameter, TraitDefinition Trait, string Written)>();
      foreach (var parameter in impl.TypeParameters)
      {
        foreach (var constraint in parameter.Constraints)
        {
          if (LookupTrait(constraint) is { } constraintTrait)
          {
            conditions.Add((parameter.Name, constraintTrait, constraint.Name));
          }
        }
      }

      var type = TypeSymbol.FromNode(impl.Type, typeParameters, _diagnostics, _structs, _enumTypes, _typeAliases);
      // Self is the impl's type; its own type parameters stay themselves
      // (substituting leaves out none it isn't given)
      var selfBinding = new Dictionary<string, TypeSymbol> { ["Self"] = type };
      foreach (var name in typeParameters)
      {
        selfBinding[name] = new TypeParameterSymbol(name);
      }

      var inScope = new HashSet<string>(typeParameters) { "Self" };
      var signatures = impl.Functions
        .Select(f => (FunctionTypeSymbol)TypeSymbol.Substitute(
          FunctionType(f.Parameters, f.ReturnType, inScope, _diagnostics, _structs, _enumTypes, _typeAliases), selfBinding))
        .ToList();
      for (var i = 0; i < impl.Functions.Count; i++)
      {
        _implFunctions.Add((impl, impl.Functions[i], signatures[i]));
      }

      _implConditions[impl] = (typeParameters, conditions);
      _implSelfTypes[impl] = type;
      foreach (var parameter in impl.TypeParameters.Where(p => !TypeParametersIn(type).Contains(p.Name)))
      {
        _diagnostics.Report($"'{parameter.Name}' isn't in the impl's type, so nothing tells what it is", parameter.Span,
          hint: $"use it in the type, such as impl[{parameter.Name}: …] … for [{parameter.Name}]");
      }

      if (trait is null || type == TypeSymbol.Unknown)
      {
        continue;
      }

      if (SameTrait(trait, _ordered))
      {
        CheckHandOrder(impl, type, signatures);
        continue;
      }

      if (SameTrait(trait, _number) && !IsPreludeFile)
      {
        _diagnostics.Report("Number is only for int and float", impl.Trait.Span);
        continue;
      }

      if (ImplKey(type) is not { } key)
      {
        _diagnostics.Report($"an impl is for a struct, an enum, a built-in type such as int, or a list, map, set, "
                            + $"optional or tuple, not {type}",
          impl.Type.Span);
        continue;
      }

      var traitHere = _program.Traits.Contains(trait.Declaration);
      var typeHere = type switch
      {
        StructTypeSymbol s => _program.Structs.Contains(s.Definition.Declaration),
        EnumTypeSymbol e => _program.Enums.Contains(e.Definition.Declaration),
        _ => false,
      };
      if (!traitHere && !typeHere)
      {
        _diagnostics.Report($"impl {trait.Name} for {type} must be next to {trait.Name} or {type}", impl.Trait.Span,
          notes: ["an impl lives in the module that declares the trait or the type, so two modules can't give "
                  + "different ones"]);
        continue;
      }

      // Another impl for the same type, or one that overlaps it (an impl for
      // `Box` without type arguments fits every Box, one for [T] every list).
      if (trait.Impls.TryGetValue(key, out var others)
          && others.FirstOrDefault(o => impl.TypeParameters.Count > 0 || o.IsConditional
            ? Matches(o.Type, type, []) || Matches(type, o.Type, [])
            : TypeSymbol.IsAssignable(o.Type, type) || TypeSymbol.IsAssignable(type, o.Type))
            is { } earlier)
      {
        _diagnostics.Report($"{type} already implements {trait.Name}", impl.Trait.Span,
          related: [new DiagnosticLabel(earlier.Declaration.Trait.Span, "first implemented here")]);
        continue;
      }

      var functions = new FunctionDeclaration?[trait.Functions.Count];
      for (var i = 0; i < impl.Functions.Count; i++)
      {
        var function = impl.Functions[i];
        var index = trait.Functions.FindIndex(f => f.Name == function.Name);
        if (index < 0)
        {
          _diagnostics.Report($"'{function.Name}' is not a function of {trait.Name}", function.NameSpan);
          continue;
        }

        if (functions[index] is not null)
        {
          _diagnostics.Report($"'{function.Name}' is already defined", function.NameSpan);
          continue;
        }

        functions[index] = function;
        var expected = (FunctionTypeSymbol)TypeSymbol.Substitute(trait.Functions[index].Signature, selfBinding);
        if (expected != signatures[i])
        {
          _diagnostics.Report($"'{function.Name}' must be {expected} here, as {trait.Name} declares it",
            function.NameSpan,
            related: [new DiagnosticLabel(trait.Declaration.Functions[index].NameSpan, "declared here")]);
        }
      }

      // What the impl leaves out, its trait's default bodies give. A
      // conditional impl's get its type parameters' dictionaries as its own
      // functions do, as values they copy in (Ordered has none to pass).
      var passed = conditions.Where(c => !SameTrait(c.Trait, _ordered)).ToList();
      var captures = passed.Select(c => Fors.TraitNames.DictionaryParameter(c.TypeParameter, c.Written)).ToList();
      var defaultCalls = new List<CallExpression>();
      for (var i = 0; i < functions.Length; i++)
      {
        if (functions[i] is null
            && trait.Declaration.Functions.FirstOrDefault(f => f.Name == trait.Functions[i].Name) is
              { Default: { } defaultBody } traitFunction)
        {
          // a default that reads Self while compiling is copied for this
          // type, by the trait's own module, and is the impl's function
          if (ReflectsWhileCompiling(defaultBody) && OwnerOf(trait) is { } found)
          {
            var owner = WriteInto(found);
            owner.NoteWrite(this);
            functions[i] = owner.ImplCopyFor(defaultBody, trait.Functions[i].Signature, type, this, impl.Trait.Span,
              trait.Name, conditions);
            if (owner != this)
            {
              _ownersToFinish.Add(owner);
            }

            continue;
          }

          functions[i] = DefaultImplFunction(impl, traitFunction, defaultBody);
          defaultCalls.Add(_defaultCalls[functions[i]!]);
          _functionSignatures[functions[i]!] =
            (FunctionTypeSymbol)TypeSymbol.Substitute(trait.Functions[i].Signature, selfBinding);
          if (captures.Count > 0)
          {
            ImplCaptures.Set(functions[i]!, captures);
          }
        }
      }

      if (functions.All(f => f is not null))
      {
        foreach (var call in defaultCalls)
        {
          // the default gets this impl's dictionary for Self: for a
          // conditional impl, made of the dictionaries it was given
          _traitDictionaries[call] = impl.TypeParameters.Count == 0
            ? [new ImplDictionary([.. functions.Select(f => f!)])]
            : [new ConditionalImplDictionary([.. functions.Select(f => f!)],
              [.. passed.Select(c => new ParameterDictionary(c.TypeParameter, c.Written))])];
        }
      }

      var missing = trait.Functions.Where((_, i) => functions[i] is null).Select(f => $"'{f.Name}'").ToList();
      if (missing.Count > 0)
      {
        _diagnostics.Report(impl.IsDerived
            ? $"{trait.Name} can't be derived for {type}: {string.Join(" and ", missing)} "
              + (missing.Count == 1 ? "has" : "have") + " no default body"
            : $"impl {trait.Name} for {type} is missing {string.Join(" and ", missing)}", impl.Trait.Span,
          hint: impl.IsDerived ? $"write impl {impl.Trait.Name} for {type} by hand" : null,
          fixes: impl.IsDerived
            ? null
            : [MissingFunctionsFix(impl, [.. trait.Declaration.Functions.Where((_, i) => functions[i] is null)])]);
      }

      var info = new ImplInfo(trait, type, impl, functions) { Conditions = conditions };
      AddImpl(trait, key, info);
      _fileImpls.Add(info);
    }
  }

  private readonly List<ImplInfo> _fileImpls = [];

  // Each impl's type parameters and their traits (none for most).
  private readonly Dictionary<ImplDeclaration, (IReadOnlySet<string> Names,
      List<(string TypeParameter, TraitDefinition Trait, string Written)> Conditions)> _implConditions =
    new(ReferenceEqualityComparer.Instance);

  // Each impl's type, which Self in its bodies stands for.
  private readonly Dictionary<ImplDeclaration, TypeSymbol> _implSelfTypes = new(ReferenceEqualityComparer.Instance);

  // `impl Ordered for Card { fn compare(a: Card, b: Card): int { … } }`: an
  // order written by hand for a struct or enum of this file without type
  // parameters (the VM finds it by the type's name), used by `<`, sort,
  // min, max and map and set keys.
  private void CheckHandOrder(ImplDeclaration impl, TypeSymbol type, List<FunctionTypeSymbol> signatures)
  {
    var (declaration, derives, typeParameters) = type switch
    {
      StructTypeSymbol s when _program.Structs.Contains(s.Definition.Declaration) =>
        ((object?)s.Definition.Declaration, s.Definition.Declaration.Derives, s.Definition.TypeParameters.Count),
      EnumTypeSymbol e when _program.Enums.Contains(e.Definition.Declaration) =>
        (e.Definition.Declaration, e.Definition.Declaration.Derives, e.Definition.TypeParameters.Count),
      _ => (null, [], 0),
    };
    if (declaration is null)
    {
      _diagnostics.Report($"an order is written for a struct or enum of this file, not {type}", impl.Type.Span,
        hint: "sort anything else by a key with sort_by");
      return;
    }

    if (typeParameters > 0)
    {
      _diagnostics.Report($"an order can't be written for {type}, which takes type arguments (yet)", impl.Type.Span,
        hint: "derive it, or sort by a key with sort_by");
      return;
    }

    if (derives.FirstOrDefault(d => d.Name == "Ordered") is { } derived)
    {
      _diagnostics.Report($"{type} already implements Ordered", impl.Trait.Span,
        related: [new DiagnosticLabel(derived.Span, "derived here")]);
      return;
    }

    if (!_handOrders.Add(declaration))
    {
      _diagnostics.Report($"{type} already implements Ordered", impl.Trait.Span);
      return;
    }

    var expected = new FunctionTypeSymbol([type, type], TypeSymbol.Int);
    var found = false;
    for (var i = 0; i < impl.Functions.Count; i++)
    {
      var function = impl.Functions[i];
      if (function.Name != "compare")
      {
        _diagnostics.Report($"'{function.Name}' is not a function of Ordered", function.NameSpan,
          hint: "Ordered has one function: compare");
      }
      else if (found)
      {
        _diagnostics.Report("'compare' is already defined", function.NameSpan);
      }
      else
      {
        found = true;
        if (signatures[i] == expected)
        {
          _handOrderFunctions[declaration] = function;
        }
        else
        {
          _diagnostics.Report($"'compare' must be {expected} here", function.NameSpan,
            hint: "it gives a negative int when the first comes first, 0 when they are as large, and a positive "
                  + "int when the second does");
        }
      }
    }

    if (!found)
    {
      _diagnostics.Report($"impl Ordered for {type} is missing 'compare'", impl.Trait.Span,
        hint: $"fn compare(a: {type}, b: {type}): int",
        fixes: [new DiagnosticFix("Add 'compare'", [FunctionsInto(impl,
          [$"fn compare(a: {Printer.Print(impl.Type)}, b: {Printer.Print(impl.Type)}): int {{ \"compare\" >> todo }}"])])]);
    }
  }

  private readonly HashSet<object> _handOrders = new(ReferenceEqualityComparer.Instance);

  private readonly Dictionary<object, FunctionDeclaration> _handOrderFunctions =
    new(ReferenceEqualityComparer.Instance);

  // Each hand-written order's compare, by its struct's or enum's
  // declaration: an order isn't one of Ordered's impls, since Ordered has
  // no functions, so the native backend finds it here.
  internal IReadOnlyDictionary<object, FunctionDeclaration> HandOrderFunctions => _handOrderFunctions;

  // The file's own impls, registered.
  internal IReadOnlyList<ImplInfo> FileImpls => [.. _fileImpls.Where(i => !i.Declaration.IsDerived)];

  // The function an impl's name goes to: the impl's own, or its trait's
  // default body; null when it has neither.
  internal static FunctionDeclaration? ImplFunction(ImplInfo info, string name) =>
    info.Declaration.Functions.FirstOrDefault(f => f.Name == name)
    ?? info.Trait.Declaration.Functions.FirstOrDefault(f => f.Name == name)?.Default;

  // A trait's default bodies, each checked once as a generic function,
  // `fn describe[Self: Show](value: Self): string`, so its calls to the
  // trait's functions go to the dictionary it is given.
  private void CheckDefaultBodies()
  {
    foreach (var function in _program.Traits.SelectMany(t => t.Functions).Select(f => f.Default).OfType<FunctionDeclaration>())
    {
      var signature = FunctionType(function.Parameters, function.ReturnType,
        TypeParameterNames(function.TypeParameters), _diagnostics, _structs, _enumTypes, _typeAliases);
      _typeParameters = TypeParameterNames(function.TypeParameters);
      RegisterConstraints(function);
      EnterConstraints(function);
      // one reading Self while compiling is checked as written too, its
      // reflection unknown; each impl's copy of it is checked fully
      _inReflectingBody = ReflectsWhileCompiling(function);
      if (_inReflectingBody)
      {
        _reflectingDefaults.Add(function);
      }

      CheckFunctionBody(function.Parameters, signature, function.Body, function.ReturnType, $"'{function.Name}'");
      _inReflectingBody = false;
      _functionSignatures[function] = signature;
      _constraints = [];
      _typeParameters = NoTypeParameters;
    }
  }

  // The impls' bodies, checked as functions of their own.
  private void CheckImplBodies()
  {
    foreach (var (impl, function, signature) in _implFunctions)
    {
      // a conditional impl's body sees its type parameters, and calls their
      // traits' functions through the dictionaries it is made with
      _constraints = [];
      _typeParameters = NoTypeParameters;
      if (_implConditions.TryGetValue(impl, out var conditions) && conditions.Names.Count > 0)
      {
        _typeParameters = conditions.Names;
        foreach (var (typeParameter, trait, written) in conditions.Conditions)
        {
          if (!_constraints.TryGetValue(typeParameter, out var list))
          {
            list = [];
            _constraints[typeParameter] = list;
          }

          list.Add((trait, written));
        }
      }

      var variable = new Variable(signature, false, SymbolKind.Function, function.NameSpan, function,
        Signature: signature);
      Record(function.NameSpan, function.Name, variable);
      _selfType = _implSelfTypes.GetValueOrDefault(impl);
      CheckFunctionBody(function.Parameters, signature, function.Body, function.ReturnType, $"'{function.Name}'");
      _selfType = null;
      _functionSignatures[function] = signature;
      _constraints = [];
      _typeParameters = NoTypeParameters;
    }
  }

  // A call to a trait's function, `p >> show`: Self comes from the
  // arguments, or else from the type expected of the result (`zero() ->
  // total: int`), and decides which impl is called.
  private TypeSymbol CheckTraitCall(CallExpression e, Variable callee, TraitFunctionInfo info,
    List<TypeSymbol> argumentTypes, TypeSymbol? expected)
  {
    var signature = callee.Signature!;
    var name = info.Trait.Functions[info.Index].Name;
    if (e.Arguments.Count != signature.Parameters.Count)
    {
      if (CalleeNameSpan(e.Callee) is { } siteSpan)
      {
        var partial = new Dictionary<string, TypeSymbol>();
        for (var i = 0; i < argumentTypes.Count && i < signature.Parameters.Count; i++)
        {
          Unify(signature.Parameters[i], argumentTypes[i], partial);
        }

        _traitCalls.Add(new CheckedTraitCall(siteSpan, info.Trait.Name, TraitFunctionDeclaration(info), signature,
          partial, null));
      }

      var argText = signature.Parameters.Count == 1 ? "argument" : "arguments";
      _diagnostics.Report($"'{name}' takes {signature.Parameters.Count} {argText}, got {e.Arguments.Count}", e.Span);
      return TypeSymbol.Unknown;
    }

    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < argumentTypes.Count; i++)
    {
      Unify(signature.Parameters[i], argumentTypes[i], bindings);
    }

    if (!bindings.ContainsKey("Self") && expected is not null)
    {
      // `zero() -> x: int?`: a Self wanted as an optional is its inner type.
      Unify(signature.ReturnType,
        expected is OptionalTypeSymbol optional && signature.ReturnType is TypeParameterSymbol ? optional.Inner : expected,
        bindings);
    }

    for (var i = 0; i < argumentTypes.Count; i++)
    {
      Expect(TypeSymbol.Substitute(signature.Parameters[i], bindings), argumentTypes[i], e.Arguments[i].Span);
    }

    var self = bindings.GetValueOrDefault("Self", TypeSymbol.Unknown);
    if (TraitTargetFor(info, self, e.Callee.Span) is { } target)
    {
      _traitTargets[Unparenthesized(e.Callee)] = target;
    }

    if (CalleeNameSpan(e.Callee) is { } span)
    {
      var impl = FindImpl(info.Trait, self)?.Declaration;
      _traitCalls.Add(new CheckedTraitCall(span, info.Trait.Name, TraitFunctionDeclaration(info), signature, bindings,
        impl));
    }

    return TypeSymbol.Substitute(signature.ReturnType, bindings);
  }

  // A trait's function used as a value, `xs >> map(show)`: Self comes from
  // the function type expected there.
  private TypeSymbol CheckTraitFunctionValue(NameExpression e, Variable variable, TraitFunctionInfo info,
    TypeSymbol? expected)
  {
    // one a `use` brought in is that use being used
    if (_useNames.ContainsKey(e.Name) && Globals.TryGetValue(e.Name, out var global) && ReferenceEquals(global, variable))
    {
      _usedUseNames.Add(e.Name);
    }

    return CheckTraitFunctionValue(e, e.Name, e.Span, variable, info, expected);
  }

  // A trait's function used as a value through its module, `shapes.show`.
  private (Variable Variable, TraitFunctionInfo Info)? TraitFunctionAt(FieldExpression e) =>
    CalleeName(e) is { } name && _moduleNatives.TryGetValue(ResolveAlias(name), out var found)
                              && found.TraitFunction is { } info
      ? (found, info)
      : null;

  private TypeSymbol CheckTraitFunctionValue(Expression e, string name, Span span, Variable variable,
    TraitFunctionInfo info, TypeSymbol? expected)
  {
    Record(span, name, variable);
    RecordFunctionRead(variable);
    var bindings = new Dictionary<string, TypeSymbol>();
    if (expected is FunctionTypeSymbol function)
    {
      Unify(variable.Signature!, function, bindings);
    }

    if (!bindings.TryGetValue("Self", out var self) || self == TypeSymbol.Unknown)
    {
      // a reflecting body as written: each copy knows the type
      if (_inReflectingBody)
      {
        return variable.Type;
      }

      _diagnostics.Report($"can't tell which '{name}' this is", span,
        hint: $"call it in a lambda, fn(x) {{ x >> {name} }}, or where its type is known");
      return variable.Type;
    }

    if (TraitTargetFor(info, self, span) is { } target)
    {
      _traitTargets[e] = target;
    }

    return TypeSymbol.Substitute(variable.Signature!, bindings);
  }

  // Which function a use of a trait's function with this Self goes to.
  private TraitTarget? TraitTargetFor(TraitFunctionInfo info, TypeSymbol self, Span span)
  {
    var trait = info.Trait;
    var name = trait.Functions[info.Index].Name;
    if (self == TypeSymbol.Unknown || self == TypeSymbol.Never)
    {
      if (_inReflectingBody)
      {
        return null;
      }

      _diagnostics.Report($"can't tell which '{name}' this is: the type it is for isn't known", span,
        hint: "give the value a type, such as with a bind's annotation: -> x: Point");
      return null;
    }

    if (self is TypeParameterSymbol parameter)
    {
      if (_constraints.TryGetValue(parameter.Name, out var traits)
          && traits.FirstOrDefault(t => ReferenceEquals(t.Trait, trait)) is { Trait: not null } found)
      {
        return new DictionaryTarget(parameter.Name, found.Written, info.Index) { Definition = trait };
      }

      _diagnostics.Report($"'{parameter.Name}' doesn't have {trait.Name}", span,
        hint: $"write [{parameter.Name}: {trait.Name}] to require it", fixes: RequireFixes(parameter.Name, trait));
      return null;
    }

    if (FindImplMatch(trait, self) is var (impl, bindings))
    {
      if (impl.Functions[info.Index] is not { } function)
      {
        return null;
      }

      if (!impl.IsConditional)
      {
        return new ImplTarget(function);
      }

      return InnerDictionaries(impl, bindings, name, span) is { } inner ? new ConditionalImplTarget(function, inner) : null;
    }

    _diagnostics.Report($"{self} doesn't implement {trait.Name}", span, hint: ImplHint(trait, self),
      fixes: TraitFixes(self, trait));
    return null;
  }

  // What to do about a type that doesn't implement a trait: write the impl,
  // when this file may (it declares the trait or the type); otherwise, since
  // only the trait's module or the type's can, use a type that has it.
  private string ImplHint(TraitDefinition trait, TypeSymbol type)
  {
    // in a derive's copy, as the file deriving it sees it
    var program = _copyRequester?._program ?? _program;
    var mayWrite = program.Traits.Contains(trait.Declaration) || type switch
    {
      StructTypeSymbol s => program.Structs.Contains(s.Definition.Declaration),
      EnumTypeSymbol e => program.Enums.Contains(e.Definition.Declaration),
      _ => false,
    };
    if (mayWrite)
    {
      return $"write impl {trait.Name} for {type} {{ … }}";
    }

    // the types that have it, in the order their impls are written
    var having = trait.Impls.Values.SelectMany(impls => impls).Select(impl => impl.Type.ToString()).Distinct().ToList();
    var shown = having.Count == 0 ? ""
      : having.Count <= 8 ? $": {string.Join(", ", having)}"
      : $": {string.Join(", ", having.Take(8))}, …";
    return $"only the module declaring {trait.Name} or {type} can implement it, so use a type that has it{shown}";
  }

  // The dictionaries a call to a generic function with traits passes, one
  // per constraint, for the types its type parameters got.
  private void RecordDictionaries(CallExpression e, FunctionDeclaration function,
    IReadOnlyDictionary<string, TypeSymbol> bindings)
  {
    if (!_functionConstraints.TryGetValue(function, out var constraints))
    {
      return;
    }

    RecordDictionaries(e, function.Name, constraints, bindings, spanFor: typeParameter =>
      function.Parameters.Select((p, i) => (p, i))
        .FirstOrDefault(x => x.i < e.Arguments.Count && Mentions(x.p.Type, typeParameter)) is ({ } _, var index)
        ? e.Arguments[index].Span
        : null);
  }

  // Whether a type as written names the type parameter (`[T]`, `T?`).
  private static bool Mentions(TypeNode? type, string name) => type switch
  {
    NamedType t => t.Name == name || (t.Arguments ?? []).Any(a => Mentions(a, name)),
    ListType t => Mentions(t.Element, name),
    MapType t => Mentions(t.Key, name) || Mentions(t.Value, name),
    FunctionType t => t.Parameters.Any(p => Mentions(p, name)) || Mentions(t.ReturnType, name),
    OptionalType t => Mentions(t.Inner, name),
    TupleType t => t.Elements.Any(x => Mentions(x, name)),
    _ => false,
  };

  // Ordered takes no dictionary: it is only checked. A type parameter still
  // an open hole (`text >> json.decode` in a flow whose bind, further on,
  // says `Article`) waits until the file is checked and inference is done
  // (ResolvePendingDictionaries); only one nothing ever tells is an error.
  private void RecordDictionaries(CallExpression e, string function,
    IEnumerable<(string TypeParameter, TraitDefinition Trait, string Written)> constraints,
    IReadOnlyDictionary<string, TypeSymbol> bindings, bool last = false, Func<string, Span?>? spanFor = null)
  {
    // a reflecting body as written is never compiled (its copies are), and
    // its types are often only known in each copy
    if (_inReflectingBody)
    {
      return;
    }

    var list = constraints.ToList();
    if (!last && list.Any(c => IsOpenHole(Resolve(bindings.GetValueOrDefault(c.TypeParameter, TypeSymbol.Unknown)))))
    {
      _pendingDictionaries[e] = (function, list, bindings, _constraints);
      return;
    }

    _pendingDictionaries.Remove(e);
    var sources = new List<DictionarySource>();
    foreach (var (typeParameter, trait, _) in list)
    {
      var type = Resolve(bindings.GetValueOrDefault(typeParameter, TypeSymbol.Unknown));
      // the argument the type parameter comes from, as far as it can tell
      var span = spanFor?.Invoke(typeParameter) ?? (e.Arguments.Count > 0 ? e.Arguments[0].Span : e.Span);
      if (SameTrait(trait, _ordered))
      {
        if (!IsOrdered(type))
        {
          ReportUnordered(type, span, function);
        }

        continue;
      }

      if (DictionaryFor(trait, type, typeParameter, function, span) is not { } source)
      {
        return;
      }

      sources.Add(source);
    }

    if (sources.Count > 0)
    {
      _traitDictionaries[e] = sources;
    }
  }

  // Calls whose traits' types were holes when they were checked, with the
  // traits of the function around them, since a hole may turn out to be
  // one of its type parameters.
  private readonly Dictionary<CallExpression, (string Function,
    List<(string TypeParameter, TraitDefinition Trait, string Written)> Constraints,
    IReadOnlyDictionary<string, TypeSymbol> Bindings,
    Dictionary<string, List<(TraitDefinition Trait, string Written)>> Around)> _pendingDictionaries =
    new(ReferenceEqualityComparer.Instance);

  // Once the file is checked, what inference found for them; a hole still
  // open is unknown, and an error.
  private void ResolvePendingDictionaries()
  {
    var outer = _constraints;
    foreach (var (e, (function, constraints, bindings, around)) in _pendingDictionaries.ToList())
    {
      _constraints = around;
      RecordDictionaries(e, function, constraints, bindings, last: true);
    }

    _constraints = outer;
  }

  // A native's or standard function's traits: Ordered checked, and others'
  // dictionaries passed to a standard function written in Fors.
  private void RecordNativeDictionaries(CallExpression e, NativeFunctionDeclaration declaration,
    IReadOnlyDictionary<string, TypeSymbol> bindings)
  {
    var constraints = declaration.TypeParameters
      .SelectMany(p => p.Constraints.Select(c => (p.Name, Trait: _traits.GetValueOrDefault(c.Name), c.Name)))
      .Where(c => c.Trait is not null)
      .Select(c => (c.Item1, c.Trait!, c.Item3))
      .ToList();
    if (constraints.Count > 0)
    {
      RecordDictionaries(e, declaration.Name, constraints, bindings);
    }
  }

  private DictionarySource? DictionaryFor(TraitDefinition trait, TypeSymbol type, string typeParameter,
    string function, Span span)
  {
    // A number of a type nothing tells is an int, as Haskell defaults to
    // Integer: `[] -> mut xs` and pushes, then `xs >> sum`.
    if ((type == TypeSymbol.Unknown || type == TypeSymbol.Never) && SameTrait(trait, _number))
    {
      type = TypeSymbol.Int;
    }

    if (type == TypeSymbol.Unknown || type == TypeSymbol.Never)
    {
      _diagnostics.Report($"can't tell which {trait.Name} '{function}' should use: the type of its {typeParameter} "
                          + "isn't known", span, hint: "give the value a type, such as with a bind's annotation");
      return null;
    }

    if (type is TypeParameterSymbol parameter)
    {
      if (_constraints.TryGetValue(parameter.Name, out var traits)
          && traits.FirstOrDefault(t => ReferenceEquals(t.Trait, trait)) is { Trait: not null } found)
      {
        return new ParameterDictionary(parameter.Name, found.Written);
      }

      _diagnostics.Report($"'{parameter.Name}' doesn't have {trait.Name}, which '{function}' needs", span,
        hint: $"write [{parameter.Name}: {trait.Name}] to require it", fixes: RequireFixes(parameter.Name, trait));
      return null;
    }

    if (FindImplMatch(trait, type) is var (impl, bindings))
    {
      if (!impl.Functions.All(f => f is not null))
      {
        return null;
      }

      if (!impl.IsConditional)
      {
        return new ImplDictionary([.. impl.Functions!]);
      }

      return InnerDictionaries(impl, bindings, function, span) is { } inner
        ? new ConditionalImplDictionary([.. impl.Functions!], inner)
        : null;
    }

    _diagnostics.Report($"{type} doesn't implement {trait.Name}, which '{function}' needs", span,
      hint: SameTrait(trait, _number) ? "only ints and floats are numbers" : ImplHint(trait, type),
      fixes: SameTrait(trait, _number) ? null : TraitFixes(type, trait));
    return null;
  }
}

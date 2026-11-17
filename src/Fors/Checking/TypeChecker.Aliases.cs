using Fors.Syntax;

namespace Fors.Checking;

// Type aliases: `type Grid = [(int, int): string]` gives a type another
// name, and `type Pair[T] = (T, T)` one that takes type arguments. An alias
// is the type it names: wherever it is written, the checker puts that type
// in its place (TypeSymbol.FromNode), so the two mix freely and messages show
// the type itself. Its right side is worked out once, in its own file, where
// it may name that file's structs, enums and other aliases.
internal partial class TypeChecker
{
  private TypeTable<TypeAliasDefinition>? _typeAliasTable;

  // The aliases a file can name: its own, and those a `use` brought in (by
  // the name it gave them, or through the module, `common.Grid`).
  private TypeTable<TypeAliasDefinition> _typeAliases =>
    _typeAliasTable ??= new TypeTable<TypeAliasDefinition>(StructFound);

  internal IReadOnlyCollection<TypeAliasDefinition> TypeAliases => _typeAliases.Values;

  // The aliases by the names the file can write them with.
  internal IEnumerable<(string Name, TypeAliasDefinition Definition)> TypeAliasNames =>
    _typeAliases.Select(entry => (entry.Key, entry.Value));

  // Each alias by its name, before structs and enums take their fields and
  // cases, which may use them; what an alias names is worked out when it is
  // first needed, so aliases may name each other in any order.
  private void RegisterTypeAliases()
  {
    foreach (var declaration in _program.TypeAliases)
    {
      if (declaration.Name == "")
      {
        continue;
      }

      if (!char.IsUpper(declaration.Name[0]))
      {
        _diagnostics.Report($"a type's name starts with a capital letter: '{declaration.Name}'",
          declaration.NameSpan, hint: $"write '{char.ToUpperInvariant(declaration.Name[0])}{declaration.Name[1..]}'");
      }

      foreach (var parameter in declaration.TypeParameters.Where(p => p.Constraints.Count > 0))
      {
        _diagnostics.Report($"a type alias's type parameters take no traits: '{parameter.Name}'",
          Span.Join(parameter.Constraints[0].Span, parameter.Constraints[^1].Span),
          hint: "the functions that use it say which traits they need");
      }

      var typeParameters = declaration.TypeParameters.Select(p => p.Name).ToList();
      var parameterSet = typeParameters.ToHashSet();
      var definition = new TypeAliasDefinition(declaration.Name, declaration, typeParameters,
        () => TypeSymbol.FromNode(declaration.Type, parameterSet, _diagnostics, _structs, _enumTypes, _typeAliases));
      if (!_typeAliases.TryAdd(declaration.Name, definition))
      {
        var first = _typeAliases[declaration.Name];
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(
            _structUseNames.ContainsKey(declaration.Name) ? UseSpanOf(declaration.Name) : first.Declaration.NameSpan,
            "first defined here")]);
        continue;
      }
    }
  }

  // Once the file's structs and enums are known: every alias of the file is
  // worked out, so a mistake in one nobody uses is found too, and an alias
  // can't share a name with a struct or an enum, which a type's name would
  // mean instead.
  private void CheckTypeAliases()
  {
    foreach (var declaration in _program.TypeAliases)
    {
      if (declaration.Name == "" || !_typeAliases.TryGetValue(declaration.Name, out var definition)
          || definition.Declaration != declaration)
      {
        continue;
      }

      _ = definition.Body(declaration.NameSpan, _diagnostics);
      Record(declaration.NameSpan, declaration.Name, TypeAliasVariable(definition));
      MarkTypeNames(declaration.Type);
      if (((IReadOnlyDictionary<string, StructDefinition>)_structs).TryGetValue(declaration.Name, out var structType)
          && _program.Structs.Contains(structType.Declaration))
      {
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(structType.Declaration.NameSpan, "a struct of that name here")]);
      }
      else if (_enumTypes.TryGetValue(declaration.Name, out var enumType)
               && _program.Enums.Contains(enumType.Declaration))
      {
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(enumType.Declaration.NameSpan, "an enum of that name here")]);
      }
    }
  }

  // An alias as a symbol, for hover and go-to-definition; its type is what
  // it names.
  private Variable TypeAliasVariable(TypeAliasDefinition alias) =>
    new(alias.Body(alias.Declaration.NameSpan, _diagnostics), false, SymbolKind.TypeAlias,
      alias.Declaration.NameSpan);
}

// A type alias, as the checker knows it: its name, its type parameters, and
// what it names, worked out once by the file declaring it (Resolve), with its
// type parameters left as TypeParameterSymbols for each use to fill in.
internal sealed class TypeAliasDefinition(
  string name,
  TypeAliasDeclaration declaration,
  IReadOnlyList<string> typeParameters,
  Func<TypeSymbol> resolve)
{
  private TypeSymbol? _body;

  private bool _resolving;

  public string Name { get; } = name;

  public TypeAliasDeclaration Declaration { get; } = declaration;

  public IReadOnlyList<string> TypeParameters { get; } = typeParameters;

  // What it names. An alias that, through others, names itself would be an
  // endless type: that is reported where it is named again, which stands for
  // unknown.
  public TypeSymbol Body(Span usedAt, DiagnosticBag diagnostics)
  {
    if (_body is not null)
    {
      return _body;
    }

    if (_resolving)
    {
      diagnostics.Report($"the type alias '{Name}' names itself", usedAt,
        hint: "a type that holds itself needs a struct or an enum");
      return TypeSymbol.Unknown;
    }

    _resolving = true;
    try
    {
      _body = resolve();
    }
    finally
    {
      _resolving = false;
    }

    return _body;
  }
}

using Fors.Syntax;

namespace Fors.Checking;

// An enum's declaration as the checker knows it: its type parameters and
// its cases with their values' declared types, which may use the type
// parameters. Cases are filled in after every type is registered, so a case
// may hold any struct or enum, including its own.
internal sealed class EnumDefinition(string name, EnumDeclaration declaration, IReadOnlyList<string> typeParameters)
{
  public string Name { get; } = name;

  public EnumDeclaration Declaration { get; } = declaration;

  public IReadOnlyList<string> TypeParameters { get; } = typeParameters;

  public List<EnumCaseInfo> Cases { get; } = [];

  // Whether `impl Ordered for` it gives it an order written by hand.
  public bool HandOrdered { get; set; }

  // The enum with its own type parameters as arguments, `Result[T, E]`.
  public EnumTypeSymbol Generic => new(this, [.. TypeParameters.Select(p => (TypeSymbol)new TypeParameterSymbol(p))]);

  // Each type argument unknown, for a value nothing says more about.
  public EnumTypeSymbol Unspecified => new(this, [.. TypeParameters.Select(_ => TypeSymbol.Unknown)]);
}

// A case: its name, its place among the enum's cases, its values' declared
// types, and the enum it belongs to.
internal sealed record EnumCaseInfo(
  string Name,
  int Index,
  IReadOnlyList<TypeSymbol> Types,
  EnumCase Declaration,
  EnumDefinition Enum)
{
  // As a pattern that fits every value of the case: `Rect(_, _)`, `Red`,
  // and `Rect` for one whose values have names, which leaves them all out.
  public string Written => Types.Count == 0 || Declaration.ValueNames is not null
    ? Name
    : $"{Name}({string.Join(", ", Types.Select(_ => "_"))})";
}

// An enum type: a definition with a type argument for each of its type
// parameters, `Result[int, string]`. Two are the same type when they have
// the same declaration and the same arguments.
internal sealed record EnumTypeSymbol(EnumDefinition Definition, IReadOnlyList<TypeSymbol> TypeArguments)
  : TypeSymbol
{
  public string Name => Definition.Name;

  private Dictionary<string, TypeSymbol> Bindings =>
    Definition.TypeParameters.Zip(TypeArguments).ToDictionary(p => p.First, p => p.Second);

  // A case's values' types with this type's arguments put in.
  public IReadOnlyList<TypeSymbol> ValueTypes(EnumCaseInfo enumCase) =>
    TypeArguments.Count == 0 ? enumCase.Types : [.. enumCase.Types.Select(t => Substitute(t, Bindings))];

  public bool Equals(EnumTypeSymbol? other) =>
    other is not null && ReferenceEquals(Definition, other.Definition)
                      && TypeArguments.SequenceEqual(other.TypeArguments);

  public override int GetHashCode() => Name.GetHashCode();

  public override string ToString() =>
    TypeArguments.Count == 0 ? Name : $"{Name}[{string.Join(", ", TypeArguments)}]";
}

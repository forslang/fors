using Fors.Syntax;

namespace Fors.Checking;

// A struct's declaration as the checker knows it: its type parameters and
// its fields with their declared types, which may use the type parameters.
// Fields are filled in after every struct is registered, so a field may
// name any struct, including its own (through an optional).
internal sealed class StructDefinition(string name, StructDeclaration declaration, IReadOnlyList<string> typeParameters)
{
  public string Name { get; } = name;

  public StructDeclaration Declaration { get; } = declaration;

  public IReadOnlyList<string> TypeParameters { get; } = typeParameters;

  public List<StructField> Fields { get; } = [];

  // Whether `impl Ordered for` it gives it an order written by hand.
  public bool HandOrdered { get; set; }

  // The struct with its own type parameters as arguments, `LogLine[T]`.
  public StructTypeSymbol Generic => new(this, [.. TypeParameters.Select(p => (TypeSymbol)new TypeParameterSymbol(p))]);
}

// A struct type: a definition with a type argument for each of its type
// parameters (none for a plain struct), `LogLine[int]`. Two are the same
// type when they have the same declaration and the same arguments; a field's type
// is its declared one with the arguments put in.
internal sealed record StructTypeSymbol(StructDefinition Definition, IReadOnlyList<TypeSymbol> TypeArguments)
  : TypeSymbol
{
  public string Name => Definition.Name;

  public StructDeclaration Declaration => Definition.Declaration;

  public IEnumerable<StructField> Fields => Definition.Fields.Select(Instantiate);

  public StructField? Field(string name) =>
    Definition.Fields.FirstOrDefault(f => f.Name == name) is { } field ? Instantiate(field) : null;

  private StructField Instantiate(StructField field) =>
    TypeArguments.Count == 0 ? field : field with { Type = Substitute(field.Type, Bindings) };

  internal Dictionary<string, TypeSymbol> Bindings =>
    Definition.TypeParameters.Zip(TypeArguments).ToDictionary(p => p.First, p => p.Second);

  // The same declaration, not just the same name: two modules may each
  // declare a Point.
  public bool Equals(StructTypeSymbol? other) =>
    other is not null && ReferenceEquals(Definition, other.Definition)
                      && TypeArguments.SequenceEqual(other.TypeArguments);

  public override int GetHashCode() => Name.GetHashCode();

  public override string ToString() =>
    TypeArguments.Count == 0 ? Name : $"{Name}[{string.Join(", ", TypeArguments)}]";
}

internal sealed record StructField(string Name, TypeSymbol Type, bool HasDefault, Span NameSpan);

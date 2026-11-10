using Fors.Syntax;

namespace Fors.Checking;

// A struct, by name: two structs are the same type only when they are the
// same declaration. Its fields are filled in after every struct is known,
// so a field may name another struct, or its own (through an optional).
internal sealed record StructTypeSymbol(string Name, StructDeclaration Declaration) : TypeSymbol
{
  public List<StructField> Fields { get; } = [];

  public StructField? Field(string name) => Fields.FirstOrDefault(f => f.Name == name);

  public bool Equals(StructTypeSymbol? other) => other is not null && Name == other.Name;

  public override int GetHashCode() => Name.GetHashCode();

  public override string ToString() => Name;
}

internal sealed record StructField(string Name, TypeSymbol Type, bool HasDefault, Span NameSpan);

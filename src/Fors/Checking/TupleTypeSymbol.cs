namespace Fors.Checking;

// `(int, string)`: a tuple of values of these types, two or more.
internal sealed record TupleTypeSymbol(IReadOnlyList<TypeSymbol> Elements) : TypeSymbol
{
  // The generated equality would compare the lists by reference.
  public bool Equals(TupleTypeSymbol? other) => other is not null && Elements.SequenceEqual(other.Elements);

  public override int GetHashCode()
  {
    var hash = new HashCode();
    foreach (var element in Elements)
    {
      hash.Add(element);
    }

    return hash.ToHashCode();
  }

  public override string ToString() => $"({string.Join(", ", Elements)})";
}

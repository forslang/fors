namespace Fors.Checking;

internal sealed record FunctionTypeSymbol(IReadOnlyList<TypeSymbol> Parameters, TypeSymbol ReturnType) : TypeSymbol
{
  // The generated equality would compare the parameter lists by reference.
  public bool Equals(FunctionTypeSymbol? other) =>
    other is not null && ReturnType == other.ReturnType && Parameters.SequenceEqual(other.Parameters);

  public override int GetHashCode()
  {
    var hash = new HashCode();
    hash.Add(ReturnType);
    foreach (var parameter in Parameters)
    {
      hash.Add(parameter);
    }

    return hash.ToHashCode();
  }

  // The return type is always written, so `[fn(int): none: int]` reads as
  // a map, never as a list.
  public override string ToString() => $"fn({string.Join(", ", Parameters)}): {ReturnType}";
}

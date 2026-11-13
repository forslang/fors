namespace Fors.Checking;

// Set[T]: each value at most once, in the order maps keep their keys.
internal sealed record SetTypeSymbol(TypeSymbol Element) : TypeSymbol
{
  public override string ToString() => $"Set[{Element}]";
}

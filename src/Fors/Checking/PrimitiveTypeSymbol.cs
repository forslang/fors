namespace Fors.Checking;

internal sealed record PrimitiveTypeSymbol(string Name) : TypeSymbol
{
  public override string ToString() => Name;
}

namespace Fors.Checking;

internal sealed record TypeParameterSymbol(string Name) : TypeSymbol
{
  public override string ToString() => Name;
}

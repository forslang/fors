namespace Fors.Checking;

internal sealed record ListTypeSymbol(TypeSymbol Element) : TypeSymbol
{
  public override string ToString() => $"[{Element}]";
}

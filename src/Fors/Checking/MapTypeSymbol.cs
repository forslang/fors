namespace Fors.Checking;

internal sealed record MapTypeSymbol(TypeSymbol Key, TypeSymbol Value) : TypeSymbol
{
  public override string ToString() => $"[{Key}: {Value}]";
}

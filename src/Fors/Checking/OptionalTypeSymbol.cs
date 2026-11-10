namespace Fors.Checking;

// `int?`: an int or none. Made through TypeSymbol.Optional, which keeps it
// normalized: never optional twice, and never around none, unknown or never.
internal sealed record OptionalTypeSymbol(TypeSymbol Inner) : TypeSymbol
{
  // A function type is put in parentheses, since `fn(int): int?` would read
  // as a function returning an optional.
  public override string ToString() => Inner is FunctionTypeSymbol ? $"({Inner})?" : $"{Inner}?";
}
